# Performance — hot paths, baselines, budgets (bevel-zhmr)

Two-tier perf tracking for the frequently-run shell operations:

1. **`benchmarks/Bevel.Benchmarks`** — a [BenchmarkDotNet] project with precise measurements. Run manually
   for tracking; **not** in `Bevel.sln` and **not** CI-gated (BDN's absolute numbers are too machine-
   dependent to fail a build on).
2. **`PerfBudgetTests`** (in `Bevel.Taskbar.Tests`) — coarse budget tripwires that DO run in CI. Each
   asserts an average (over many warmed iterations) under a threshold set ~100–250× the measured median,
   so it survives runner variance yet still fails on a gross regression (an accidental O(n²), a per-call
   allocation blowup).

## Run the benchmarks

```
dotnet run -c Release --project benchmarks/Bevel.Benchmarks          # all
dotnet run -c Release --project benchmarks/Bevel.Benchmarks -- --filter '*Layout*'
```

Results land in `BenchmarkDotNet.Artifacts/` (git-ignored). A short-run job is pinned so a full sweep is a
few minutes, not tens.

## Baseline (Apple Silicon, .NET 10, Release, ShortRun)

Frequently-run pure-CPU paths. Times are per single call.

| Path | Case | Mean | Alloc | Notes |
|------|------|-----:|------:|-------|
| `TaskbarView.ComputeButtonLayout` | any window count | **~1.3 ns** | 0 B | O(1) width/label policy; flat across 10/50/100 |
| `TaskbarGrouping.Plan` (ungrouped) | 10 / 50 / 100 windows | 0.20 / 0.84 / **1.68 µs** | 1.0 / 4.6 / 9.0 KB | pass-through projection |
| `TaskbarGrouping.Plan` (grouping) | 10 / 50 / 100 windows | 0.79 / 3.84 / **8.32 µs** | 1.9 / 7.7 / 15.3 KB | GroupBy + fold; the part that scales with window count |
| `TrayRowsPanel.AssignRows` | 8 / 32 / 200 items × 3 rows | 18 / 53 / **418 ns** | 56 / 152 / 824 B | width-balanced row split; 200 is a stress ceiling |
| `TrayIconTint.Process` | 16px / 32px glyph | 8.6 / **16.0 µs** | 3.5 / 9.5 KB | decode + full-pixel template scan + recolour, per mirrored icon per capture |
| `SettingsService.SaveAsync` | full re-serialize + SQLite write | **~199 µs** | 4.2 KB | I/O-bound; noisy — informational, not budget-gated |

**Read:** nothing here is a bottleneck. Button layout is effectively free; the grouped plan for 100 windows
(far past any real taskbar) is ~8 µs; a tray capture tick tints each icon in ~16 µs. Settings save is
sub-millisecond even with the disk write.

## Budgets (the CI tripwires)

`PerfBudgetTests`, average over warmed iterations:

| Test | Budget | vs. median |
|------|-------:|-----------:|
| grouping `Plan(100)` | < 3000 µs | ~360× |
| `ComputeButtonLayout` | < 50 µs | huge (O(1)) |
| `AssignRows(200×3)` | < 200 µs | ~480× |
| `Tint(32px)` | < 3000 µs | ~190× |

Wide on purpose: they catch *complexity/allocation* regressions, not micro-variance. If a real optimization
lands, tighten the matching budget and update the table above.

## Filer 100k (bevel-b8t)

Benchmarks: `benchmarks/Bevel.Benchmarks/FilerListBenchmarks.cs` (Apple M2 Ultra, .NET 10, Release,
ShortRun). The tests: `tests/Bevel.FileManager.Tests/LargeFolderBudgetTests.cs` (headless, Debug).

### Spec targets and what the probe measured

Targets are from `docs/spec/06-file-manager.md` §8 (Details view, reference Mac, local SSD). The
numbers below come from `FilerWindowPerfProbe` (`--measure-filer-100k`): a real temp folder of
100k empty `.dat` files opened in the shipping `FileManagerWindow` on headless Skia at 1280x800.
The probe exists because the owner cannot take manual measurements on this machine; it covers the
actual VFS/controller/view/dispatcher and forces a rendered frame, but it is **not** a physical
display or the packaged app. Treat frame times as a UI-pipeline proxy; the follow-ups should be
confirmed on hardware.

| Spec metric | Target | Measured (headless real-window probe) | Follow-up |
|------|--------:|---------|-----------|
| 1k entries → fully painted | < 80 ms | **~114 ms** (merge 75 ms) | bevel-63g7 |
| 100k → first 200 rows painted | < 250 ms | merge **22–85 ms**; forced painted frame **111–171 ms** | within target (no bead) |
| 100k → enumeration complete, sortable | < 2.5 s | **3.6–4.0 s** | bevel-oaa3 |
| Re-sort 100k on any column | < 150 ms | **194–202 ms** through `ItemView.SortBy` | bevel-gyuc |
| Scroll 100k | 60 fps, no placeholder icons > 1 frame | median **~11 ms**, p95 **~25 ms**, max ~42 ms; 29 rows realized, 0 empty image slots | bevel-6u0h |
| Memory per 100k view | < 120 MB | **382–416 MiB managed** after load (working set 493–519 MiB; baseline measured before the window) | bevel-1du8 |

The 100k open numbers are ranges over repeated runs. The first-200 row was measured both when the
rows appeared in the bound collection and after a forced frame; completion is when all 100k rows
are merged. The memory row is the total managed heap of the probe process after the window exists
and the listing is loaded (the empty shell is ~1 MiB before the window), so it is an upper bound on
the view's own retention, not a precise per-control delta; the follow-up must profile it.

### FilerListBenchmarks (Release)

| Method | Count | Mean | Allocated | Notes |
|--------|------:|-----:|----------:|-------|
| `MergeStream` (32-row batches) | 10k | 13.72 ms | 12.6 MB | old chunk size |
| `MergeStream` (512-row batches) | 10k | 0.98 ms | 0.86 MB | **14× faster** |
| `MergeStream` (32-row batches) | 100k | 1,734 ms | 1.25 GB | old chunk size: O(n²/chunk) copying |
| `MergeStream` (512-row batches) | 100k | 119.5 ms | 79.1 MB | current chunk size |
| `OrderItems` (re-sort, size desc) | 10k | 1.38 ms | 80 KB | |
| `OrderItems` (re-sort, size desc) | 100k | 21.9 ms | 0.80 MB | within the 150 ms spec target |
| `WrapLayout.RangeFor` (viewport + 1-page buffer) | 10k | 2.46 ns | 0 B | pure arithmetic |
| `WrapLayout.RangeFor` (viewport + 1-page buffer) | 100k | 2.58 ns | 0 B | independent of item count |
| `LocalFsProvider.EnumerateAsync` (empty files) | 10k | 49.7 ms | 13.3 MB | |
| `LocalFsProvider.EnumerateAsync` (empty files) | 100k | 552 ms | 13.3 MB | within the 2.5 s spec target |

**Chunk-size decision:** `FileManagerWindow.ListBatchSize` is now **512**, matching FM-180. The
benchmark is not close: 512-row batches are 14× faster at 100k and allocate 16× less than 32-row
batches, because each merge copies the accumulated list. `FolderTreeLoader.BatchSize` stays 32 —
tree expansions are small and benefit from showing children sooner rather than from merge throughput.

### LargeFolderBudgetTests (headless Debug)

| Test | Budget | Measured |
|------|-------:|---------|
| Realized containers at 100k (bound < 400, all five views) | < 400 | Details **22**, List **338**, LargeIcons **98**, SmallIcons **153**, Thumbnails **32** |
| First 512-row batch append + layout (avg of 4 after warmup) | < 1000 ms | **0.6 ms** |
| 100k `OrderItems` resort (avg of 5 after 2 warmups) | < 500 ms | **~103 ms** (Debug; Release benchmark 21.9 ms) |

## Not covered (needs a live harness)

- **Icon geometry build** (`Glyphs`/`ToolbarIcons`) — constructing an Avalonia `Control`/`Path` requires the
  UI/dispatcher thread, which BDN's engine thread isn't; it throws "Call from invalid thread". Bitmaps
  (`TrayIconTint`) are thread-agnostic and benchmark fine. A future UI-thread harness could cover glyph
  build.
- **Taskbar reflow end-to-end** and **IPC round-trips** (taskbar↔core↔helper) — these need a live Avalonia
  app / running processes, out of scope for the pure-CPU micro-harness. Profile with `dotnet-trace` under
  real churn when they're suspected.

## Theme apply (measured on the UI thread — bevel-yd2n, bevel-vw90)

BDN can't host this (brush construction `VerifyAccess`es the UI thread, which BDN's engine thread isn't), so
`benchmarks/Bevel.Benchmarks` has a dedicated mode that times the colourway switch on the main/UI thread with
a window of 240 `DynamicResource` consumers realized:

```
dotnet run -c Release --project benchmarks/Bevel.Benchmarks -- --measure-theme-switch
```

Baselines (Apple Silicon M2 Ultra, .NET 10, Release):

- Colourway switch (Blue↔Silver, Hybrid gloss, 240 consumers realized, 30 iters after 5 warmup):
  **mean ~20 ms, median ~20 ms, p95 ~25 ms, max ~29 ms, ~4.4 MiB/op** — under the 50 ms per-switch budget,
  so the per-key direct writes stay (no merged-dictionary rewrite; bevel-yd2n closed as measured).
- Full theme round-trip (swap to Blue2001 + Purple/Hybrid variant + revert, no window realized): **~0.8 ms**
  average (30 iters after 5 warmup) — CI-gated as `Perf_theme_apply_roundtrip_under_budget` in
  `PerfBudgetTests` at a 20× budget of 16 ms (bevel-vw90).

[BenchmarkDotNet]: https://benchmarkdotnet.org

## Taskbar startup: post-paint work staggered (bevel-qf95)

`ShellModel.Start()` used to kick the installed-app enumeration (`LoadProgramsAsync`) inline, so it
competed with the taskbar window's first paint. It is now split: `Start()` wires only the window
strip (PAL window events + reconcile loop) and the new `StartProgramsAsync()` kicks the app
enumeration + subscribes to live app changes; `App.CreateTaskbarSurfaceCore` calls it from
`taskbarWin.Opened` via `Dispatcher.UIThread.Post(..., DispatcherPriority.Background)` — no timers
or sleeps. Regression test: `ShellModelTests.Start_does_not_enumerate_installed_apps`.

Icon-path audit (the bead's "never blocks on a miss during startup" check): a taskbar icon request
goes `IconLoader.LoadAsync` → cached `Task<Bitmap?>` (the returned task never blocks the caller) →
`PooledIconProvider.GetIconAsync` → process-local dict → `MmfBgraPool.TryGet` (a pure read-only scan
of the mapped pages — no locks, no writer dependency; a detached reader just misses) → on a miss the
cold render runs on the thread pool through the inner provider and only the finished bitmap is
marshalled to the UI thread. The UI thread never waits on a pool miss.

Human verify still pending: cold-boot the dev `.app`, sample taskbar CPU for 15 s
(`top -l 15 -pid <taskbar pid>`) and record before/after here. (The original 99–108 % CPU sawtooth
from t+2.5 s to ~t+13 s was measured before the core-side app cache and the pool writer landed;
whether it still reproduces is unverified.)

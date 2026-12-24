# Bevel Desktop

**Bevel Desktop** is a cross-platform desktop **shell replacement** — a themable desktop,
taskbar (window list, start menu, system tray, clock) and an integrated classic-style
file manager — all fully owner-drawn in C# / [Avalonia](https://avaloniaui.net/). It runs on
**macOS 15+** (Apple Silicon) and **Windows** (x64). A **Linux** (x64) preview has the file manager
and the Start menu, but no window list or tray icons yet. The default skin is **Bevel 1999
Industrial**, with switchable **Bevel 2001 Blue**, **Flat** and **Pastel**. Identifiers are frozen: reverse-DNS `pl.ikari.bevel`, URL scheme `bevel://`.

The full design lives in [`docs/spec/`](docs/spec/) — start with
[`00-master-plan.md`](docs/spec/00-master-plan.md) and
[`01-architecture.md`](docs/spec/01-architecture.md).

## Status

Working shell on macOS and Windows. The taskbar (window list with grouping,
Start menu, adaptive system tray, clock), the Bevel 1999 Industrial + Bevel 2001 Blue theme
engines, a multi-process split (`--role` launcher/core/taskbar + per-window Filer processes),
a macOS platform layer with a Swift helper (window/tray enumeration over gRPC/UDS), a Windows
platform layer (`Bevel.Pal.Windows`), and a classic-style file manager (navigation, tabs, streaming enumeration, drag-drop, rename,
Folder Options, selectable info panel) are all implemented. Code-signing + notarization + a
DMG release lane exist; the Windows and Linux builds are not signed yet. A `Bevel.Pal.Linux` for
windows and tray icons is still to come.

**Download:** [bevel.run](https://bevel.run/#download) or
[GitHub releases](https://github.com/ikari-software/bevel/releases).

See open work with `bd ready`; the design spec is in [`docs/spec/`](docs/spec/).

**User docs:** [Guide](docs/user/guide.md) · [Known issues](docs/user/known-issues.md) · [Uninstall](docs/user/uninstall.md)

**Site:** [bevel.run](https://bevel.run/) (canonical). Alias:
[ikari.software/bevel-desktop](https://ikari.software/bevel-desktop) → 301 to the former.
Updates are on by default and come from the GitHub releases. You do not need to set `updateFeedUrl`.

## Trademarks

Bevel Desktop is an independent, open-source software project developed by ikari.software.
Bevel Desktop is not affiliated with, endorsed by, sponsored by, or associated with Microsoft
Corporation, Apple Inc., or the Linux Foundation. Microsoft, Windows, Windows 2000, Windows XP,
Windows Vista, and the Windows logo are registered trademarks of Microsoft Corporation. Apple,
macOS, and the Apple logo are registered trademarks of Apple Inc. Linux is the registered
trademark of Linus Torvalds. Tux the penguin was created by Larry Ewing (lewing@isc.tamu.edu)
using The GIMP. All third-party marks are used strictly in a descriptive and referential
capacity.

Parked clearance / theme-licensing questions: [`docs/legal/open-questions-parked.md`](docs/legal/open-questions-parked.md).
Third-party themes: **no hosted gallery**; install from **git repositories** only. Package licensing / install disclaimers remain **TBD**.

## Layout

```
Bevel.sln
global.json / Directory.Build.props / Directory.Packages.props   # SDK pin + CPM
src/
  Bevel.Pal.Abstractions      # capability-oriented PAL interfaces + DTOs (BCL only)
  Bevel.Core                  # domain / services / settings / VFS (no Avalonia — ARCH-02)
  Bevel.Pal.Fake              # deterministic in-memory PAL (--pal=fake)
  Bevel.Pal.MacOS             # macOS PAL: AppKit interop, helper client, window/tray/icons
  Bevel.Pal.Windows           # Windows PAL: windows, taskbar, icons, session
  Bevel.Ipc                   # gRPC-over-UDS helper transport (nonce auth)
  Bevel.ShellCore.Ipc         # taskbar <-> core UDS transport
  Bevel.Interop               # ObjC interop + automation control socket (bevel:// / CLI)
  Bevel.UI                    # shared chrome (BevelWindow, Glyphs, theming services)
  Bevel.Themes.Industrial1999 # default theme (aliases Classic.Avalonia.Theme)
  Bevel.Themes.Blue2001       # Bevel 2001 Blue glossy vector ControlThemes
  Bevel.Desktop               # desktop surface window
  Bevel.Taskbar               # taskbar, Start menu, tray, background ShellModel
  Bevel.FileManager           # Explorer window + components + VFS UI — MOVING PRIVATE, see
                              #   docs/legal/open-core-boundary.md
  Bevel.App                   # executable: composition root, --role/--pal, window factories
  bevelctl                    # small CLI
tests/                        # xUnit + Avalonia.Headless (per-project test suites)
benchmarks/Bevel.Benchmarks   # BenchmarkDotNet (not in the solution)
native/helper-macos/       # Swift helper (BevelHelper): AX/CGWindowList/SCK over gRPC
packaging/macos/           # build-app.sh, dev-sign.sh, notarization
proto/                     # bevel.helper.v1.proto
```

## Build & test

```sh
dotnet build Bevel.sln
dotnet test  Bevel.sln
```

Requires the .NET 10 SDK (pinned in `global.json`). Run the app with the Fake PAL. Its windows, tray and
programs are made up, but Filer works on your real files:

```sh
dotnet run --project src/Bevel.App -- --pal=fake
```

## Licence

Bevel Desktop is developed **open-core**.

This repository is licensed under the **Apache License 2.0** — see [`LICENSE`](LICENSE) and
[`NOTICE`](NOTICE). That covers everything here: the core, the taskbar, the themes, the PAL, the
IPC transports and the tooling.

Some components — notably the **Filer** file manager and certain widgets — are developed in a
separate private repository under proprietary terms, and an official Bevel build combines the
two. The Apache-2.0 grant applies to this repository's code and confers no rights in the
proprietary parts. [`docs/legal/open-core-boundary.md`](docs/legal/open-core-boundary.md) records
exactly where the line falls, why Apache-2.0 was chosen over GPL / FSL / PolyForm, and the
constraints the seam has to satisfy — chiefly that **this repository must build, run and pass its
tests with the private half absent.**

`third_party/classic-avalonia/` is vendored [Classic.Avalonia](https://github.com/BAndysc/Classic.Avalonia)
and remains **MIT** under its own terms; see the `LICENSE` and `NOTICE.md` beside it.

"Bevel" and the Bevel mark are **not** licensed by the Apache-2.0 grant — §6 withholds trademark
rights. Fork the source freely; don't ship it as Bevel.

## Contributing

Contributions are welcome, with one requirement: sign off your commits.

```sh
git commit -s     # adds: Signed-off-by: Your Name <you@example.com>
```

Signing off indicates you agree to the [Contributor License Agreement](CLA.md). Open-core needs a
single copyright holder able to relicense open code into proprietary builds, so the CLA is asked
up front — it cannot be retrofitted once a patch is merged. You keep the copyright in your
contribution; you're granting a licence alongside it.

Please don't submit code whose provenance you can't establish, and in particular no GPL/LGPL
code — it would be incompatible with the above.

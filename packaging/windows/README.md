# Windows packaging

| Script | What it makes |
|---|---|
| `publish.sh [out]` | Self-contained `win-x64` publish: one `Bevel.App.exe` + one `bevelctl.exe` (single-file, native libs self-extract, R2R, no PDBs), stamped with `-p:Version`. Defaults to `dist/win-x64`. Cleans Release intermediates first; `CLEAN=0` skips. |
| `package.sh <version> [publish-dir]` | Staged payload `dist/Bevel-<version>-win-x64/`: app + cli + LICENSE + NOTICE + README + RESTORE-SHELL + build-info. This is the `--packDir` for Velopack. |
| `velopack.sh <version> [staged-dir] [out-dir]` | Velopack release: `BevelDesktop-win-x64-stable-Setup.exe`, `BevelDesktop-win-x64-stable-Portable.zip`, `BevelDesktop-<v>-win-x64-stable-full.nupkg`, the MSI (`--instLocation Either`) and `releases.win-x64-stable.json`. |
| `README.txt.in` | User-facing readme template, filled with the version by `package.sh`. |

The public ZIP is Velopack's `BevelDesktop-win-x64-stable-Portable.zip`; there is no hand-staged zip. The old custom
per-user WiX MSI and its `installer/` were removed (bevel-4b2v) — Velopack owns the install and
update layout, including the machine-wide MSI.

Payload gate: `packaging/verify-bundle.py` (shared with macOS) fails the publish if any Avalonia UI
assembly lost its compiled XAML (bevel-9pgv).

Single-file is a supported launch mode in `Program.cs`: `EntryAssemblyLocation()` is empty and the
role spawn/relaunch paths fall back to `Environment.ProcessPath`, so the launcher re-execs the same
exe for `--role=core/taskbar/filer/desktop`.

Signing is deferred (bevel-80h8). `velopack.sh` forwards `VPK_SIGN_PARAMS` or
`VPK_AZURE_TRUSTED_SIGN_FILE` when they are set; otherwise the release is documented as unsigned.

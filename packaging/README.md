# Packaging

One version source, one payload gate, one artifact per platform. The maintainer runs the same
scripts CI runs.

```text
packaging/
  version.sh                 # tag/arg -> validated SemVer
  verify-bundle.py           # every UI assembly must carry compiled XAML
  lib/python.sh              # python3 / python / py -3 picker
  lib/stage.sh               # build-info.json + version gate
  macos/                     # build-app, sign-app, notarize-app, make-dmg, make-velopack
  windows/                   # publish, package, velopack
  linux/                     # publish, package, velopack
  homebrew/bevel.rb
```

Dev operations live in `tools/`: `tools/dev/windows/` for LAN deploy/diagnostics,
`tools/release/setup-release-secrets.sh` for the GitHub release environment. Nothing under
`tools/` is a release step.

## Artifacts

| Platform | Primary install | Portable | Update feed |
|---|---|---|---|
| Windows x64 | `BevelDesktop-win-x64-stable-Setup.exe` (per-user) + `BevelDesktop-win-x64-stable.msi` (`--instLocation Either`) | `BevelDesktop-win-x64-stable-Portable.zip` (Velopack) | `releases.win-x64-stable.json` |
| macOS arm64 | `Bevel-<v>.dmg` (signed + notarized) | — | `releases.osx-arm64-stable.json` (pkg signed + notarized + stapled inside the packer) |
| Linux x64 | `Bevel.AppImage` | `Bevel-<v>-linux-x64.tar.gz` | `releases.linux-x64-stable.json` |

Pack identity: `BevelDesktop`. Windows installs to `%LOCALAPPDATA%\BevelDesktop` (per-user) or
`Program Files\ikari software\Bevel Desktop` (MSI, per-machine). Windows channels:
`win-x64-stable` now, `win-x64-beta` later. The old hand-rolled per-user WiX MSI was dropped in
favour of Velopack's own MSI (bevel-4b2v).

## Build order

```bash
V=$(packaging/version.sh v0.2.1)

# Windows (run on Windows for the version gate; Velopack packaging)
packaging/windows/publish.sh
packaging/windows/package.sh "$V"
packaging/windows/velopack.sh "$V"

# macOS (signed/notarized); RID=osx-arm64
VERSION=$V packaging/macos/build-app.sh
VERSION=$V packaging/macos/sign-app.sh && packaging/macos/notarize-app.sh
VERSION=$V packaging/macos/make-dmg.sh
# make-velopack needs BOTH Developer ID identities (Application + Installer) + a notary profile in
# the keychain: it signs, notarizes and staples the .pkg inside `vpk pack` — an unsigned pkg must
# not ship, since the update feed serves it to installed shells.
VERSION=$V packaging/macos/make-velopack.sh

# Linux
packaging/linux/publish.sh
packaging/linux/package.sh "$V"
packaging/linux/velopack.sh "$V"
```

## Rules

- Never ship a raw `dotnet publish` folder: single-file only (`DebugType=none`, no PDBs).
- `package.sh` stages the folder; `velopack.sh`/`make-dmg.sh` turn it into the public artifacts.
- `--version` must match the tag. `package.sh` proves it where the host can execute the binary.
- Windows signing is deliberately deferred (bevel-80h8); every artifact is unsigned until the
  Authenticode cert exists, and `README.txt` says so.
- Keep the Velopack channel per OS/RID/feature. A Windows feed must never offer an osx package.

# Windows packaging

| Script | What it makes |
|---|---|
| `publish.sh [out]` | Package-ready self-contained `win-x64` build: ONE `Bevel.App.exe` (single-file, native libs self-extract, R2R, no PDBs). Defaults to `dist/win-x64`. Cleans `Release` intermediates first; `CLEAN=0` skips. |
| `package.sh <version> [publish-dir]` | Portable release asset: stages `dist/Bevel-<version>-win-x64/` with `Bevel.App.exe`, `LICENSE`, `NOTICE`, `README.txt`, `RESTORE-SHELL.md`, then zips that one folder to `dist/Bevel-<version>-win-x64.zip`. |
| `deploy-ssh.sh`, `deploy-to-nucbox.sh` | Dev LAN deploy of the publish output (not a release artifact). |
| `RESTORE-SHELL.md` | Escape hatch if a session loses its desktop after setting Bevel as the shell. |

Both scripts share the Avalonia payload gate at `packaging/verify-bundle.py` (also used by the macOS
build). It fails the build if a UI assembly in the bundle lost its compiled XAML — the
`XamlLoadException` class of failure (bevel-9pgv).

The artifact is deliberately a single file because the previous release was a raw `dotnet publish`
dump: 291 loose files (270 DLLs, 17 PDBs, `mscordbi.dll`, `createdump.exe`) in one directory
(bevel-rixx). The launcher's `--role=` children re-exec `Environment.ProcessPath`, so a single-file
apphost is fully supported.

The *installed* product is the per-user WiX MSI under `installer/` (bevel-9oyd), not this zip. Keep
the zip as the portable/no-install option.

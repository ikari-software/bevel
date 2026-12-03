#!/usr/bin/env bash
# Assemble the portable Windows release asset (bevel-rixx).
#
# Input:  the single-file publish from packaging/windows/publish.sh (dist/win-x64/Bevel.App.exe)
# Output: dist/Bevel-<version>-win-x64/  (the folder users should see)
#         dist/Bevel-<version>-win-x64.zip
#
# The zip carries ONE top-level folder — extracting it must not spray files into Downloads. The
# download name stays Bevel-<version>-win-x64.zip because bevel.run links it (bevel-ncey).
#
# This is intentionally a portable artifact (no registry, no shortcut). The installed product is
# the per-user MSI from bevel-9oyd.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
VERSION="${1:-}"
PUB="${2:-$ROOT/dist/win-x64}"

if [ -z "$VERSION" ]; then
  echo "usage: $0 <version> [publish-dir]" >&2
  exit 2
fi
case "$VERSION" in
  *[!0-9A-Za-z._-]*) echo "error: refusing a version with path/URL metacharacters: $VERSION" >&2; exit 2 ;;
esac

EXE="$PUB/Bevel.App.exe"
[ -f "$EXE" ] || { echo "error: $EXE not found — run packaging/windows/publish.sh first" >&2; exit 1; }

# Gate: the publish must still be single-file. Re-checked here because package.sh is the last step
# before the bytes become a downloadable release asset.
EXTRA="$(find "$PUB" -mindepth 1 -maxdepth 1 ! -name 'Bevel.App.exe' ! -name '.metadata_never_index')"
if [ -n "$EXTRA" ]; then
  echo "error: $PUB is not a single-file publish; refusing to package a flat dump:" >&2
  printf '%s\n' "$EXTRA" >&2
  exit 1
fi

DIST="$ROOT/dist"
NAME="Bevel-$VERSION-win-x64"
STAGE="$DIST/$NAME"
ZIP="$DIST/$NAME.zip"

rm -rf "$STAGE" "$ZIP"
mkdir -p "$STAGE"

cp "$EXE" "$STAGE/Bevel.App.exe"
cp "$ROOT/LICENSE" "$STAGE/LICENSE"
cp "$ROOT/NOTICE" "$STAGE/NOTICE"
cp "$ROOT/packaging/windows/RESTORE-SHELL.md" "$STAGE/RESTORE-SHELL.md"

cat > "$STAGE/README.txt" <<EOF
Bevel Desktop $VERSION — Windows x64 (portable)
================================================================

Bevel is a themable desktop shell (taskbar, Start menu, file manager) in the
Windows 2000/XP visual language, built for modern Windows.

RUN
  Bevel.App.exe                 start the shell (launcher role)
  Bevel.App.exe --pal=fake      safe UI-only demo (no OS integration)
  Bevel.App.exe --role=filer --open-path "%USERPROFILE%\\Documents"

  This is a self-contained build: no .NET runtime install is required. The
  executable unpacks its native libraries to %TEMP% on first run.

SET AS YOUR SHELL
  Bevel writes the per-user HKCU Winlogon\\Shell value only, and never
  explorer.exe back. If a session ever ends up without a desktop, use
  RESTORE-SHELL.md — Ctrl+Alt+Del and Task Manager still work.

UNINSTALL
  This portable copy stores nothing next to the exe. Exit the shell, turn off
  "Run at login" / "make Bevel my shell" in Settings first, then delete this
  folder. (The per-user MSI installer is tracked as bevel-9oyd.)

This tech-preview binary is NOT code-signed yet, so SmartScreen may warn.
EOF

# Zip with Python: works on Windows Git Bash (no `zip` package) and on CI, and keeps the folder
# entry so extraction is one clean directory. Windows' `python3` is often the Store stub, so probe
# that each candidate actually runs; `py -3` is the last resort. Override with PYTHON=...
pick_python() {
  local cand
  for cand in python3 python; do
    if command -v "$cand" >/dev/null 2>&1 && "$cand" -c 'import sys' >/dev/null 2>&1; then
      printf '%s\n' "$cand"; return 0
    fi
  done
  if command -v py >/dev/null 2>&1 && py -3 -c 'import sys' >/dev/null 2>&1; then
    printf 'py -3\n'; return 0
  fi
  return 1
}
read -r -a PY <<< "${PYTHON:-$(pick_python || true)}"
[ "${#PY[@]}" -gt 0 ] || { echo "error: python is required to build the zip" >&2; exit 1; }

"${PY[@]}" - "$DIST" "$NAME" "$ZIP" <<'PY'
import os, sys, zipfile

dist, name, zp = sys.argv[1:4]
src = os.path.join(dist, name)
with zipfile.ZipFile(zp, "w", zipfile.ZIP_DEFLATED, compresslevel=9) as z:
    for root, dirs, files in os.walk(src):
        dirs.sort()
        for f in sorted(files):
            full = os.path.join(root, f)
            z.write(full, os.path.relpath(full, dist))
PY

COUNT="$(find "$STAGE" -mindepth 1 -maxdepth 1 -type f | wc -l | tr -d ' ')"
SIZE="$(wc -c < "$ZIP" | tr -d ' ')"
if [ "$COUNT" -ne 5 ]; then
  echo "error: staged artifact has $COUNT files, expected 5 (exe/LICENSE/NOTICE/README/RESTORE-SHELL)" >&2
  exit 1
fi

echo "==> $STAGE ($COUNT files)"
echo "==> $ZIP ($((SIZE / 1024 / 1024)) MB)"

#!/usr/bin/env bash
# Package-ready publish of a self-contained win-x64 Bevel (bevel-ncfp.11 / U11, bevel-rixx).
# Runs from macOS/Linux (cross-RID publish is supported) or Windows.
#
# Single-file on purpose (bevel-rixx): the old release asset was a raw `dotnet publish` dump — 291
# loose files (270 DLLs, 17 PDBs, mscordbi/clrgc/createdump) in one directory. That is not a product
# artifact. This mirrors packaging/macos/build-app.sh: managed assemblies are bundled into the
# apphost, native libraries self-extract on first run, PDBs are not produced. The output is ONE
# Bevel.App.exe.
#
# Single-file is already a supported launch mode in Program.cs: EntryAssemblyLocation() is empty
# under a bundle, and CreateRoleStartInfo/Relaunch fall back to Environment.ProcessPath, so the
# launcher re-execs the same exe for --role=core/taskbar/filer/desktop.
#
# No code-signing here (KTD-6; LAN dev target). The installer/release path signs (bevel-9oyd).
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
. "$ROOT/tools/sh/pinned-dotnet.sh"  # use the SDK global.json pins, not whatever dotnet is first on PATH
OUT="${1:-$ROOT/dist/win-x64}"
CONFIG=Release
CLEAN="${CLEAN:-1}"

# Clean-by-default, same reason as packaging/macos/build-app.sh (bevel-9pgv): Avalonia's XAML
# compiler rewrites obj/<cfg>/<proj>.dll IN PLACE after CoreCompile, so an interrupted or concurrent
# Release build can leave plain IL without compiled XAML in obj/ — and PublishReadyToRun +
# PublishSingleFile will happily bundle that. The release artifact must not inherit stale obj/.
if [ "$CLEAN" != "0" ]; then
  echo "==> Cleaning $CONFIG intermediates under src/ and third_party/ — CLEAN=0 to skip"
  find "$ROOT/src" "$ROOT/third_party" -type d \( -path "*/obj/$CONFIG" -o -path "*/bin/$CONFIG" \) -prune -exec rm -rf {} +
  rm -rf "$OUT"
fi

echo "==> Publishing self-contained win-x64 (single-file) → $OUT"
dotnet publish "$ROOT/src/Bevel.App/Bevel.App.csproj" \
  --configuration "$CONFIG" \
  --runtime win-x64 \
  --self-contained true \
  -p:BevelPackaging=true \
  -p:PublishSingleFile=true \
  -p:IncludeNativeLibrariesForSelfExtract=true \
  -p:PublishReadyToRun=true \
  -p:DebugType=none \
  -p:DebugSymbols=false \
  --output "$OUT" \
  --nologo

# Marker so Spotlight/indexers on a macOS staging copy don't churn (mirrors the mac packaging).
touch "$OUT/.metadata_never_index" 2>/dev/null || true

EXE="$OUT/Bevel.App.exe"
[ -f "$EXE" ] || { echo "error: publish produced no $EXE" >&2; exit 1; }

# Gate 1 — layout: a packed publish must be the exe and nothing else. If a future PackageReference
# forces a sidecar file this fails loudly instead of silently shipping a flat dump again.
EXTRA="$(find "$OUT" -mindepth 1 -maxdepth 1 ! -name 'Bevel.App.exe' ! -name '.metadata_never_index')"
if [ -n "$EXTRA" ]; then
  echo "error: single-file publish left unexpected files in $OUT:" >&2
  printf '%s\n' "$EXTRA" >&2
  exit 1
fi

# Gate 2 — payload: prove the bundle carries every UI assembly's compiled XAML (bevel-9pgv).
# `python3` on macOS/Linux; on Windows `python3` is often the Store stub, so probe that each
# candidate actually runs. `py -3` is the last resort. Override with PYTHON=...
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
[ "${#PY[@]}" -gt 0 ] || { echo "error: python is required to verify the bundle payload" >&2; exit 1; }
echo "==> Verifying Avalonia payloads in the single-file bundle"
"${PY[@]}" "$ROOT/packaging/verify-bundle.py" "$EXE"

echo "Done. Launch:  $EXE            (default → --role=launcher)"
echo "         or:   $EXE --pal=fake (safe UI-only demo)"
echo "Package:       packaging/windows/package.sh <version>"

#!/usr/bin/env bash
# Package-ready publish of a self-contained win-x64 Bevel (bevel-ncfp.11 / U11, bevel-rixx).
# Runs on Windows (and cross-publishes from Linux).
#
# Single-file on purpose (bevel-rixx): the old release asset was a raw `dotnet publish` dump — 291
# loose files in one directory. The output is Bevel.App.exe + bevelctl.exe; managed assemblies are
# bundled into the apphost and native libraries self-extract on first run.
#
# Program.cs handles the single-file apphost: EntryAssemblyLocation() is empty and
# CreateRoleStartInfo/Relaunch fall back to Environment.ProcessPath, so the launcher re-execs the same
# exe for --role=core/taskbar/filer/desktop.
#
# Usage:  [VERSION=x.y.z] packaging/windows/publish.sh [out]
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
. "$ROOT/tools/sh/pinned-dotnet.sh"  # use the SDK global.json pins, not whatever dotnet is first on PATH
. "$ROOT/packaging/lib/python.sh"
. "$ROOT/packaging/lib/stage.sh"

OUT="${1:-$ROOT/dist/win-x64}"
CONFIG=Release
CLEAN="${CLEAN:-1}"
VERSION="${VERSION:-$("$ROOT/packaging/version.sh")}"

# Clean-by-default, same reason as packaging/macos/build-app.sh (bevel-9pgv): Avalonia's XAML
# compiler rewrites obj/<cfg>/<proj>.dll IN PLACE after CoreCompile, so an interrupted or concurrent
# Release build can leave plain IL without compiled XAML in obj/ — and PublishReadyToRun +
# PublishSingleFile will happily bundle that. The release artifact must not inherit stale obj/.
if [ "$CLEAN" != "0" ]; then
  echo "==> Cleaning $CONFIG intermediates under src/ and third_party/ — CLEAN=0 to skip"
  find "$ROOT/src" "$ROOT/third_party" -type d \( -path "*/obj/$CONFIG" -o -path "*/bin/$CONFIG" \) -prune -exec rm -rf {} +
  rm -rf "$OUT"
fi

COMMON_ARGS=(
  --configuration "$CONFIG"
  --runtime win-x64
  --self-contained true
  -p:BevelPackaging=true
  -p:PublishSingleFile=true
  -p:IncludeNativeLibrariesForSelfExtract=true
  -p:PublishReadyToRun=true
  -p:DebugType=none
  -p:DebugSymbols=false
  -p:Version="$VERSION"
  --nologo
)

echo "==> Publishing Bevel.App $VERSION (win-x64, single-file) → $OUT"
dotnet publish "$ROOT/src/Bevel.App/Bevel.App.csproj" "${COMMON_ARGS[@]}" --output "$OUT"

echo "==> Publishing bevelctl $VERSION (win-x64, single-file)"
dotnet publish "$ROOT/src/bevelctl/bevelctl.csproj" "${COMMON_ARGS[@]}" --output "$OUT/.cli"
cp "$OUT/.cli/bevelctl.exe" "$OUT/bevelctl.exe"
rm -rf "$OUT/.cli"

# Marker so Spotlight/indexers on a macOS staging copy don't churn (mirrors the mac packaging).
touch "$OUT/.metadata_never_index" 2>/dev/null || true

# Gate 1 — layout: a packed publish must be exactly these files. A sidecar DLL fails loudly instead
# of silently shipping a flat dump again.
EXPECTED=(-name 'Bevel.App.exe' -o -name 'bevelctl.exe' -o -name '.metadata_never_index')
EXTRA="$(find "$OUT" -mindepth 1 -maxdepth 1 ! \( "${EXPECTED[@]}" \))"
if [ -n "$EXTRA" ]; then
  echo "error: single-file publish left unexpected files in $OUT:" >&2
  printf '%s\n' "$EXTRA" >&2
  exit 1
fi
[ -f "$OUT/Bevel.App.exe" ] || { echo "error: publish produced no Bevel.App.exe" >&2; exit 1; }
[ -f "$OUT/bevelctl.exe" ] || { echo "error: publish produced no bevelctl.exe" >&2; exit 1; }

# Gate 2 — payload: prove the bundle carries every UI assembly's compiled XAML (bevel-9pgv).
read -r -a PY <<< "${PYTHON:-$(pick_python || true)}"
[ "${#PY[@]}" -gt 0 ] || { echo "error: python is required to verify the bundle payload" >&2; exit 1; }
echo "==> Verifying Avalonia payloads in the single-file bundle"
"${PY[@]}" "$ROOT/packaging/verify-bundle.py" "$OUT/Bevel.App.exe"

# Gate 3 — version: a Windows host can execute the artifact; a Linux cross-publish cannot.
if [ "${OS:-}" = "Windows_NT" ] || [[ "$(uname -s 2>/dev/null)" == MINGW* || "$(uname -s 2>/dev/null)" == MSYS* || "$(uname -s 2>/dev/null)" == CYGWIN* ]]; then
  assert_app_version "$OUT/Bevel.App.exe" "$VERSION"
  echo "==> Version stamp verified: $VERSION"
fi

echo "Done. Launch:  $OUT/Bevel.App.exe            (default → --role=launcher)"
echo "         or:   $OUT/Bevel.App.exe --pal=fake (demo: made-up windows, but real files)"
echo "Stage:        packaging/windows/package.sh $VERSION"
echo "Velopack:     packaging/windows/velopack.sh $VERSION"

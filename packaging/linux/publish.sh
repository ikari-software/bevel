#!/usr/bin/env bash
# Package-ready publish of a self-contained linux-x64 Bevel.
#
# The Linux PAL is still incomplete (use --pal=fake for the UI demo), but the artifact is real:
# single-file app + bevelctl, no PDBs, the same compiled-XAML gate as Windows/macOS.
#
# Usage:  [VERSION=x.y.z] packaging/linux/publish.sh [out]
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
. "$ROOT/tools/sh/pinned-dotnet.sh"
. "$ROOT/packaging/lib/python.sh"

OUT="${1:-$ROOT/dist/linux-x64}"
CONFIG=Release
CLEAN="${CLEAN:-1}"
VERSION="${VERSION:-$("$ROOT/packaging/version.sh")}"

if [ "$CLEAN" != "0" ]; then
  echo "==> Cleaning $CONFIG intermediates under src/ and third_party/ — CLEAN=0 to skip"
  find "$ROOT/src" "$ROOT/third_party" -type d \( -path "*/obj/$CONFIG" -o -path "*/bin/$CONFIG" \) -prune -exec rm -rf {} +
  rm -rf "$OUT"
fi

COMMON_ARGS=(
  --configuration "$CONFIG"
  --runtime linux-x64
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

echo "==> Publishing Bevel.App $VERSION (linux-x64, single-file) → $OUT"
dotnet publish "$ROOT/src/Bevel.App/Bevel.App.csproj" "${COMMON_ARGS[@]}" --output "$OUT"

echo "==> Publishing bevelctl $VERSION (linux-x64, single-file)"
dotnet publish "$ROOT/src/bevelctl/bevelctl.csproj" "${COMMON_ARGS[@]}" --output "$OUT/.cli"
cp "$OUT/.cli/bevelctl" "$OUT/bevelctl"
rm -rf "$OUT/.cli"

touch "$OUT/.metadata_never_index" 2>/dev/null || true

EXTRA="$(find "$OUT" -mindepth 1 -maxdepth 1 ! \( -name 'Bevel.App' -o -name 'bevelctl' -o -name '.metadata_never_index' \))"
if [ -n "$EXTRA" ]; then
  echo "error: single-file publish left unexpected files in $OUT:" >&2
  printf '%s\n' "$EXTRA" >&2
  exit 1
fi
[ -x "$OUT/Bevel.App" ] || { echo "error: publish produced no Bevel.App" >&2; exit 1; }
[ -x "$OUT/bevelctl" ] || { echo "error: publish produced no bevelctl" >&2; exit 1; }

read -r -a PY <<< "${PYTHON:-$(pick_python || true)}"
[ "${#PY[@]}" -gt 0 ] || { echo "error: python is required to verify the bundle payload" >&2; exit 1; }
echo "==> Verifying Avalonia payloads in the single-file bundle"
"${PY[@]}" "$ROOT/packaging/verify-bundle.py" "$OUT/Bevel.App"

if [ "$(uname -s 2>/dev/null)" = "Linux" ]; then
  . "$ROOT/packaging/lib/stage.sh"
  assert_app_version "$OUT/Bevel.App" "$VERSION"
  echo "==> Version stamp verified: $VERSION"
fi

echo "Done. Run:  $OUT/Bevel.App --pal=fake"
echo "Stage:      packaging/linux/package.sh $VERSION"
echo "Velopack:   packaging/linux/velopack.sh $VERSION"

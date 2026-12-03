#!/usr/bin/env bash
# Pack the Linux release with Velopack: a self-updating AppImage + the feed JSON.
#
#   packaging/linux/velopack.sh <version> [staged-dir] [output-dir]
#
# Input: dist/Bevel-<version>-linux-x64 from packaging/linux/package.sh.
# Output: dist/velopack-linux/ — Bevel.AppImage, Bevel-<version>-full.nupkg and
#         releases.linux-x64-stable.json. There is no Linux installer; the AppImage is the package.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
VERSION="${1:-$("$ROOT/packaging/version.sh")}"
STAGE="${2:-$ROOT/dist/Bevel-$VERSION-linux-x64}"
OUT="${3:-$ROOT/dist/velopack-linux}"
CHANNEL="linux-x64-stable"
ICON="$ROOT/branding/bevel-256.png"

[ -d "$STAGE" ] || { echo "error: $STAGE missing — run packaging/linux/package.sh $VERSION" >&2; exit 1; }
[ -f "$ICON" ] || { echo "error: $ICON missing (run branding/generate-icons.sh)" >&2; exit 1; }
[ -x "$STAGE/Bevel.App" ] || { echo "error: $STAGE/Bevel.App is not executable" >&2; exit 1; }

VPK="${VPK:-$(command -v vpk || true)}"
if [ -z "$VPK" ] && [ -x "$HOME/.dotnet/tools/vpk" ]; then VPK="$HOME/.dotnet/tools/vpk"; fi
[ -n "$VPK" ] || { echo "error: vpk not found. Install: dotnet tool install --global vpk" >&2; exit 1; }

echo "==> Packing Bevel $VERSION ($CHANNEL) → $OUT"
rm -rf "$OUT"
mkdir -p "$OUT"

"$VPK" pack \
  --packId BevelDesktop \
  --packVersion "$VERSION" \
  --packDir "$STAGE" \
  --mainExe Bevel.App \
  --packTitle "Bevel Desktop" \
  --packAuthors "ikari software" \
  --icon "$ICON" \
  --channel "$CHANNEL" \
  --outputDir "$OUT"

[ -f "$OUT/releases.$CHANNEL.json" ] || { echo "error: Velopack produced no feed (releases.$CHANNEL.json)" >&2; exit 1; }
ls -1 "$OUT"

#!/usr/bin/env bash
# Pack the Windows release with Velopack (bevel-4b2v).
#
#   packaging/windows/velopack.sh <version> [staged-dir] [output-dir]
#
# Input: dist/Bevel-<version>-win-x64 from packaging/windows/package.sh.
# Output: dist/velopack/ — BevelDesktop-win-x64-stable-Setup.exe, ...-Portable.zip, ...-full.nupkg,
#         the MSI (machine-wide or per-user chosen at install), and releases.win-x64-stable.json.
#
# Decisions: packId BevelDesktop (%LOCALAPPDATA%\BevelDesktop), packTitle "Bevel Desktop", channel
# win-x64-stable, Start-menu + desktop shortcuts, MSI with --instLocation Either. Signing is
# deliberately absent until the Authenticode cert exists (bevel-80h8); pass VPK_SIGN_PARAMS /
# VPK_AZURE_TRUSTED_SIGN_FILE through the environment when it does.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
VERSION="${1:-}"
STAGE="${2:-}"
OUT="${3:-$ROOT/dist/velopack}"
CHANNEL="win-x64-stable"

if [ -z "$VERSION" ]; then
  VERSION="$("$ROOT/packaging/version.sh")"
fi
# Velopack requires SemVer2 and rejects 4-part versions.
case "$VERSION" in
  [0-9]*.[0-9]*.[0-9]*) ;;
  *) echo "error: Velopack needs SemVer x.y.z, got '$VERSION'" >&2; exit 2 ;;
esac

STAGE="${STAGE:-$ROOT/dist/Bevel-$VERSION-win-x64}"
for f in Bevel.App.exe bevelctl.exe LICENSE NOTICE README.txt RESTORE-SHELL.md build-info.json; do
  [ -f "$STAGE/$f" ] || { echo "error: $STAGE/$f missing — run packaging/windows/package.sh $VERSION" >&2; exit 1; }
done

VPK="${VPK:-$(command -v vpk || true)}"
if [ -z "$VPK" ] && [ -x "$HOME/.dotnet/tools/vpk" ]; then VPK="$HOME/.dotnet/tools/vpk"; fi
if [ -z "$VPK" ] && [ -x "$HOME/.dotnet/tools/vpk.exe" ]; then VPK="$HOME/.dotnet/tools/vpk.exe"; fi
[ -n "$VPK" ] || { echo "error: vpk not found. Install: dotnet tool install --global vpk" >&2; exit 1; }

echo "==> Packing Bevel $VERSION ($CHANNEL) → $OUT"
rm -rf "$OUT"
mkdir -p "$OUT"
TMP="$(mktemp -d)"
trap 'rm -rf "$TMP"' EXIT
cp "$STAGE/LICENSE" "$TMP/LICENSE.txt"

# Only forward signing arguments when configured; an empty --signParams would make vpk try signtool.
SIGN_ARGS=()
if [ -n "${VPK_SIGN_PARAMS:-}" ]; then
  SIGN_ARGS+=(--signParams "$VPK_SIGN_PARAMS")
elif [ -n "${VPK_AZURE_TRUSTED_SIGN_FILE:-}" ]; then
  SIGN_ARGS+=(--azureTrustedSignFile "$VPK_AZURE_TRUSTED_SIGN_FILE")
fi

"$VPK" pack \
  --packId BevelDesktop \
  --packVersion "$VERSION" \
  --packDir "$STAGE" \
  --mainExe Bevel.App.exe \
  --runtime win-x64 \
  --packTitle "Bevel Desktop" \
  --packAuthors "ikari software" \
  --icon "$ROOT/branding/bevel.ico" \
  --channel "$CHANNEL" \
  --shortcuts StartMenuRoot,Desktop \
  --msi \
  --instLocation Either \
  --instLicense "$TMP/LICENSE.txt" \
  --instReadme "$STAGE/README.txt" \
  --outputDir "$OUT" \
  "${SIGN_ARGS[@]}"

[ -f "$OUT/releases.$CHANNEL.json" ] || { echo "error: Velopack produced no feed (releases.$CHANNEL.json)" >&2; exit 1; }
ls "$OUT"/*-Setup.exe >/dev/null 2>&1 || { echo "error: Velopack produced no Setup.exe" >&2; exit 1; }
ls "$OUT"/*-Portable.zip >/dev/null 2>&1 || { echo "error: Velopack produced no Portable.zip" >&2; exit 1; }
ls "$OUT"/*-full.nupkg >/dev/null 2>&1 || { echo "error: Velopack produced no full nupkg" >&2; exit 1; }
ls -1 "$OUT"

echo "==> $OUT"
echo "Signing: $( [ ${#SIGN_ARGS[@]} -gt 0 ] && echo configured || echo 'UNSIGNED (bevel-80h8)' )"

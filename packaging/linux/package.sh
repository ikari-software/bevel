#!/usr/bin/env bash
# Stage the Linux payload and build the portable tarball.
#
# Input:  the single-file publish from packaging/linux/publish.sh (dist/linux-x64/)
# Output: dist/Bevel-<version>-linux-x64/ and dist/Bevel-<version>-linux-x64.tar.gz
#
# Velopack separately turns the staged folder into a self-updating AppImage.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
. "$ROOT/packaging/lib/stage.sh"

VERSION="${1:-}"
PUB="${2:-$ROOT/dist/linux-x64}"
[ -n "$VERSION" ] || { echo "usage: $0 <version> [publish-dir]" >&2; exit 2; }
case "$VERSION" in
  *[!0-9A-Za-z._-]*) echo "error: refusing a version with path/URL metacharacters: $VERSION" >&2; exit 2 ;;
esac

for f in Bevel.App bevelctl; do
  [ -f "$PUB/$f" ] || { echo "error: $PUB/$f not found — run packaging/linux/publish.sh first" >&2; exit 1; }
done
chmod +x "$PUB/Bevel.App" "$PUB/bevelctl"

DIST="$ROOT/dist"
NAME="Bevel-$VERSION-linux-x64"
STAGE="$DIST/$NAME"
TAR="$DIST/$NAME.tar.gz"

rm -rf "$STAGE" "$TAR"
mkdir -p "$STAGE"

cp "$PUB/Bevel.App" "$STAGE/Bevel.App"
cp "$PUB/bevelctl" "$STAGE/bevelctl"
chmod +x "$STAGE/Bevel.App" "$STAGE/bevelctl"
cp "$ROOT/LICENSE" "$STAGE/LICENSE"
cp "$ROOT/NOTICE" "$STAGE/NOTICE"
sed "s/@VERSION@/$VERSION/g" "$ROOT/packaging/linux/README.txt.in" > "$STAGE/README.txt"
write_build_info "$STAGE" "$VERSION" "linux-x64" "tar.gz"

tar -C "$DIST" -czf "$TAR" "$NAME"

COUNT="$(find "$STAGE" -mindepth 1 -maxdepth 1 -type f | wc -l | tr -d ' ')"
if [ "$COUNT" -ne 6 ]; then
  echo "error: staged folder has $COUNT files, expected 6 (app, cli, LICENSE, NOTICE, README, build-info)" >&2
  exit 1
fi

echo "==> $STAGE ($COUNT files)"
echo "==> $TAR ($(wc -c < "$TAR" | awk '{printf "%d MB", $1/1024/1024}'))"
echo "Next: packaging/linux/velopack.sh $VERSION"

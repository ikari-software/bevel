#!/usr/bin/env bash
# Stage the Windows payload that Velopack packs (bevel-4b2v / bevel-rixx).
#
# Input:  the single-file publish from packaging/windows/publish.sh (dist/win-x64/)
# Output: dist/Bevel-<version>-win-x64/
#           Bevel.App.exe  bevelctl.exe  LICENSE  NOTICE  README.txt  RESTORE-SHELL.md  build-info.json
#
# This folder is the `--packDir` for packaging/windows/velopack.sh. It is not a public zip: Velopack
# generates BevelDesktop-win-x64-stable-Portable.zip, ...-Setup.exe, the MSI and the update packages from it.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
. "$ROOT/packaging/lib/stage.sh"

VERSION="${1:-}"
PUB="${2:-$ROOT/dist/win-x64}"

if [ -z "$VERSION" ]; then
  echo "usage: $0 <version> [publish-dir]" >&2
  exit 2
fi
case "$VERSION" in
  *[!0-9A-Za-z._-]*) echo "error: refusing a version with path/URL metacharacters: $VERSION" >&2; exit 2 ;;
esac

for f in Bevel.App.exe bevelctl.exe; do
  [ -f "$PUB/$f" ] || { echo "error: $PUB/$f not found — run packaging/windows/publish.sh first" >&2; exit 1; }
done

# Gate: the publish must still be single-file. Re-checked here because this folder becomes the app.
EXTRA="$(find "$PUB" -mindepth 1 -maxdepth 1 ! \( -name 'Bevel.App.exe' -o -name 'bevelctl.exe' -o -name '.metadata_never_index' \))"
if [ -n "$EXTRA" ]; then
  echo "error: $PUB is not a single-file publish; refusing to stage a flat dump:" >&2
  printf '%s\n' "$EXTRA" >&2
  exit 1
fi

DIST="$ROOT/dist"
NAME="Bevel-$VERSION-win-x64"
STAGE="$DIST/$NAME"

rm -rf "$STAGE"
mkdir -p "$STAGE"

cp "$PUB/Bevel.App.exe" "$STAGE/Bevel.App.exe"
cp "$PUB/bevelctl.exe" "$STAGE/bevelctl.exe"
cp "$ROOT/LICENSE" "$STAGE/LICENSE"
cp "$ROOT/NOTICE" "$STAGE/NOTICE"
cp "$ROOT/docs/windows/restore-shell.md" "$STAGE/RESTORE-SHELL.md"

sed "s/@VERSION@/$VERSION/g" "$ROOT/packaging/windows/README.txt.in" > "$STAGE/README.txt"
write_build_info "$STAGE" "$VERSION" "win-x64" "velopack"

COUNT="$(find "$STAGE" -mindepth 1 -maxdepth 1 -type f | wc -l | tr -d ' ')"
if [ "$COUNT" -ne 7 ]; then
  echo "error: staged folder has $COUNT files, expected 7 (exe, cli, LICENSE, NOTICE, README, RESTORE-SHELL, build-info)" >&2
  exit 1
fi

echo "==> $STAGE ($COUNT files)"
echo "Next: packaging/windows/velopack.sh $VERSION"

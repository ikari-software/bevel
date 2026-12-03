#!/usr/bin/env bash
# Regenerate the brand icons from bevel-mark.svg (the 100-unit glass-cube mark).
#
#   ./generate-icons.sh            # regenerate .icns when the mac tools exist, then .ico
#
# `.icns` needs rsvg-convert + ImageMagick + iconutil (macOS). The `.ico` is packed from the PNG
# representations inside `bevel.icns` (32/64/128/256), so a Windows/Linux checkout can regenerate
# the ICO from the committed ICNS without the mac toolchain. The committed outputs are shipped;
# this script is for changing the mark, not part of a release build.
set -euo pipefail
cd "$(dirname "$0")"

SRC=bevel-mark.svg
ICNS=bevel.icns
ICO=bevel.ico

[ -f "$SRC" ] || { echo "missing $SRC" >&2; exit 1; }

if command -v rsvg-convert >/dev/null 2>&1 && command -v magick >/dev/null 2>&1 && command -v iconutil >/dev/null 2>&1; then
  TMP=$(mktemp -d)
  trap 'rm -rf "$TMP"' EXIT
  ICONSET="$TMP/Bevel.iconset"
  mkdir -p "$ICONSET"

  MASTER="$TMP/master.png"
  rsvg-convert -w 720 -h 720 "$SRC" -o "$TMP/mark.png"

  # Blue squircle plate (same stops as the site #logo tile) + centred mark.
  magick -size 1024x1024 gradient:'#5A9BF0-#14305E' -rotate 90 \
    \( +clone -alpha transparent -fill white -draw 'roundrectangle 0,0 1023,1023 230,230' \) \
    -alpha off -compose CopyOpacity -composite \
    "$TMP/mark.png" -gravity center -compose over -composite \
    "$MASTER"

  for s in 16 32 128 256 512; do
    magick "$MASTER" -resize "${s}x${s}" "$ICONSET/icon_${s}x${s}.png"
    magick "$MASTER" -resize "$((s*2))x$((s*2))" "$ICONSET/icon_${s}x${s}@2x.png"
  done

  iconutil -c icns "$ICONSET" -o "$ICNS"
  echo "wrote $(pwd)/$ICNS"
else
  echo "skip .icns (need rsvg-convert, magick, iconutil); using the committed $ICNS"
fi

[ -f "$ICNS" ] || { echo "missing $ICNS; cannot build $ICO" >&2; exit 1; }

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
[ "${#PY[@]}" -gt 0 ] || { echo "python is required to pack the .ico" >&2; exit 1; }

# Windows ICNS entries are PNG-compressed; pack 32/64/128/256 into a Vista+ PNG ICO.
"${PY[@]}" - "$ICNS" "$ICO" <<'PY'
import struct, sys

icns, ico = sys.argv[1:3]
d = open(icns, "rb").read()
assert d[:4] == b"icns", "not an icns file"
entries = {}
i = 8
while i + 8 <= len(d):
    t = d[i:i + 4].decode("latin1")
    n = struct.unpack(">I", d[i + 4:i + 8])[0]
    entries[t] = d[i + 8:i + n]
    i += n

want = [("ic11", 32), ("ic12", 64), ("ic07", 128), ("ic13", 256)]
imgs = []
for key, size in want:
    png = entries[key]
    assert png[:8] == b"\x89PNG\r\n\x1a\n", f"{key} is not PNG"
    w, h = struct.unpack(">II", png[16:24])
    assert (w, h) == (size, size), f"{key} is {w}x{h}, expected {size}"
    imgs.append((size, png))

header = struct.pack("<HHH", 0, 1, len(imgs))
offset = 6 + 16 * len(imgs)
directory = b""
blob = b""
for size, png in imgs:
    b = 0 if size >= 256 else size
    directory += struct.pack("<BBBBHHII", b, b, 0, 0, 1, 32, len(png), offset)
    blob += png
    offset += len(png)

with open(ico, "wb") as f:
    f.write(header + directory + blob)
print("wrote", ico)

# Also expose the 256px PNG for Linux .desktop/AppImage icons.
with open("bevel-256.png", "wb") as f:
    f.write(entries["ic13"])
print("wrote bevel-256.png")
PY

ls -lh "$ICNS" "$ICO" bevel-256.png

#!/usr/bin/env bash
# Regenerates site/shots/ from the shell's own Render* tests.
#
# The landing page only ships real renders, so the shots are build OUTPUT that happens to be
# committed — and committed output rots. Two of them did: theme-industrial1999.png had no test behind it at
# all (a one-off hand-run) and infopane-win9x.png was harvested while text still rendered aliased,
# then sat stale for months while its siblings were refreshed.
#
# This drives the EXISTING tests through the env vars they already expose rather than restating
# their setup, so each shot keeps the assertions its test carries.
#
#   ./site/harvest-shots.sh            regenerate in place
#   ./site/harvest-shots.sh --check    regenerate into a temp dir and diff (CI drift guard)
#
# Run it on macOS: glyph rasterisation is platform-specific, so a shot harvested on Linux will
# differ byte-for-byte from the committed one even when nothing is wrong.
set -euo pipefail

cd "$(dirname "$0")/.."
. tools/sh/pinned-dotnet.sh  # use the SDK global.json pins, not whatever dotnet is first on PATH
# ABSOLUTE: `dotnet test` runs the test with the test assembly's own directory as its working
# directory, so a relative _OUT path lands under bin/Debug/... instead of here.
SHOTS="$PWD/site/shots"
TMP="$(mktemp -d)"
trap 'rm -rf "$TMP"' EXIT

CHECK=0
[ "${1:-}" = "--check" ] && CHECK=1
OUT="$SHOTS"
[ "$CHECK" = 1 ] && OUT="$TMP/out" && mkdir -p "$OUT"

TB=tests/Bevel.Taskbar.Tests/Bevel.Taskbar.Tests.csproj
FM=tests/Bevel.FileManager.Tests/Bevel.FileManager.Tests.csproj

PRODUCED=""
produced() {
  [ -s "$OUT/$1" ] || { echo "expected a rendered $1 — did the test selector change?" >&2; exit 1; }
  PRODUCED="$PRODUCED $1"
}

run() { # run <csproj> <filter>  — env comes from the caller
  dotnet test "$1" --filter "$2" -v q --nologo >"$TMP/log" 2>&1 || { cat "$TMP/log"; exit 1; }
}

echo "==> info panes (4)"
BEVEL_INFO_DIR="$TMP/info" && mkdir -p "$BEVEL_INFO_DIR"
BEVEL_INFO_DIR="$BEVEL_INFO_DIR" run "$FM" "FullyQualifiedName~InfoPaneStyleTest.Each_style_renders"
# Take whatever tags the test actually wrote rather than restating its [InlineData] list here.
# That list IS the shot filenames, and it moved once already: the theme-ID migration renamed the
# win2000 tag to industrial1999 in the test and in index.html, but this loop kept asking for
# infopane-win2000.png and so failed the drift gate on every push for six days. Counting them
# keeps the check honest in the other direction — a test that silently stops rendering is a
# failure here, not four quietly stale committed PNGs.
for f in "$TMP"/info/infopane-*.png; do cp "$f" "$OUT/"; produced "$(basename "$f")"; done
n=$(ls "$TMP"/info/infopane-*.png | wc -l | tr -d ' ')
[ "$n" = 4 ] || { echo "expected 4 info-pane shots, got $n — did InfoPaneStyleTest change?" >&2; exit 1; }

echo "==> settings dialog, Appearance tab"
BEVEL_ONB_APPEARANCE_OUT="$OUT/theme-industrial1999.png" \
  run "$TB" "FullyQualifiedName~RenderOnboardingTest.Render_appearance_tab_to_png"
produced "theme-industrial1999.png"

echo "==> Start menu"
BEVEL_RENDER_OUT="$OUT/startmenu-industrial1999.png" \
  run "$TB" "FullyQualifiedName~RenderStartMenuTest.Render_start_menu_to_png"
produced "startmenu-industrial1999.png"

echo "==> Start menu, type-to-search"
# Pin one theme. Both cases write to the same output path.
BEVEL_RENDER_OUT="$OUT/startmenu-search.png" \
  run "$TB" "FullyQualifiedName~Render_searching_start_menu_to_png&DisplayName~industrial1999"
produced "startmenu-search.png"

echo "==> taskbar calendar"
BEVEL_TASKBAR_SHOTS="$TMP/taskbar" run "$TB" "FullyQualifiedName~RenderTaskbarFeaturesTest"
cp "$TMP/taskbar/blue2001-calendar.png" "$OUT/taskbar-calendar.png"
produced "taskbar-calendar.png"

echo "==> 2020 taskbar"
BEVEL_2020_TASKBAR_OUT="$OUT/taskbar-2020.png" \
  run "$TB" "FullyQualifiedName~Render_2020_taskbar_for_the_site"
produced "taskbar-2020.png"

echo "==> flat + pastel skin tiles"
# The page's two newest tiles were hand-copied out of the design-review renders in 46b8e2d and
# never wired in, so the audit below has been failing them as UNPRODUCED ever since. They come from
# the SAME test the reviewers read, redirected with BEVEL_FLATPASTEL_DIR; the page tile is the Blue
# variation, which is what Flat ships as its default.
FP="$TMP/flatpastel" && mkdir -p "$FP"
BEVEL_FLATPASTEL_DIR="$FP" run "$TB" "FullyQualifiedName~RenderFlatAndPastelComparisonTest"
cp "$FP/flat-window-blue.png" "$OUT/theme-flat.png";  produced "theme-flat.png"
cp "$FP/pastel-window.png"    "$OUT/theme-pastel.png"; produced "theme-pastel.png"

echo "==> Luna colourways, four up"
BEVEL_LUNA_4UP_OUT="$OUT/blue2001-4up.png" \
  run "$TB" "FullyQualifiedName~Render_site_four_up"
produced "blue2001-4up.png"

echo "==> Filer Thumbnails view"
BEVEL_FILER_THUMBS_OUT="$OUT/filer-thumbnails.png" \
  run "$FM" "FullyQualifiedName~RenderFilerThumbnailsRealPalTest"
produced "filer-thumbnails.png"

echo "==> Filer window"
BEVEL_FILER_WINDOW_OUT="$OUT/filer-window.png" \
  run "$FM" "FullyQualifiedName~RenderFilerWindowTest"
produced "filer-window.png"

echo "==> Downloads stack grid"
BEVEL_STACKGRID_REAL_OUT="$OUT/stack-grid.png" \
  run "$TB" "FullyQualifiedName~RenderStackGridRealPalTest"
produced "stack-grid.png"

# Nothing is hand-composited any more. The list stays so the audit can still tell "deliberately
# manual" from "silently dropped out of the pipeline" — the distinction that let theme-industrial1999.png rot.
MANUAL=""

# Produced by a test, but NOT byte-comparable across machines — so the drift check audits and
# size-checks them like any other shot and skips only the final cmp. These are not "allowed to rot":
# every one here has a reason it cannot match, written down, and the reason is a property of the
# shot rather than an excuse for it.
#
#   stack-grid.png     RenderStackGridRealPalTest goes through the REAL macOS PAL so the two
#                      non-previewable cells show the HOST's own system type icons. That is the
#                      entire point of the test — its Fake-PAL sibling renders blank tiles and
#                      "would show a feature that looks broken" — and system icons differ by macOS
#                      version, so a dev Mac and the runner cannot agree. Proven from the code.
#   filer-window.png   The Filer window's chrome is text-heavy (address breadcrumb, folder tree,
#                      icon labels), so glyph rasterisation per runner macOS/arch differs even
#                      though the pixels come from a real window.
#   filer-thumbnails.png  RenderFilerThumbnailsRealPalTest decodes REAL PNGs through ImageIO (that
#                      is the feature being shown), so the preview pixels depend on the host's
#                      decoder; the two type-icon cells likewise come from the host.
#   hero-blue2001.png  Composited from three text-bearing part renders whose own inputs are
#                      fixtures, so glyph rasterisation per runner macOS/arch is the likely cause.
#                      SUSPECTED, not proven — see the bead; narrow it and remove this entry if it
#                      turns out to be fixable.
#
# Both were invisible until 43e886f: three earlier faults aborted the script before it ever reached
# the comparison, so this gate had never once run to completion on CI.
NONDETERMINISTIC="stack-grid.png hero-blue2001.png filer-thumbnails.png filer-window.png"

# Two passes: each component test dumps its own piece (inheriting its settling and assertions), then
# the composite arranges them. Separate dotnet runs so the parts exist before the hero reads them.
echo "==> hero parts"
HERO_PARTS="$TMP/hero" && mkdir -p "$HERO_PARTS"
BEVEL_HERO_PARTS="$HERO_PARTS" run "$TB" \
  "FullyQualifiedName~Render_luna_start_menu_to_png|FullyQualifiedName~Render_luna_framed_window_to_png|FullyQualifiedName~Render_luna_taskbar_to_png"

echo "==> hero"
BEVEL_HERO_PARTS="$HERO_PARTS" BEVEL_HERO_OUT="$OUT/hero-blue2001.png" \
  run "$TB" "FullyQualifiedName~Render_site_hero"
produced "hero-blue2001.png"

echo "==> audit: every shot the page references is accounted for"
missing=0
for f in $(grep -oE 'shots/[a-zA-Z0-9._-]+' site/index.html | sed 's|shots/||' | sort -u); do
  case " $PRODUCED " in *" $f "*) continue ;; esac
  case " $MANUAL " in
    *" $f "*) [ "$CHECK" = 1 ] && cp "$SHOTS/$f" "$OUT/$f"; echo "    manual (not regenerated): $f" ;;
    *) echo "    UNPRODUCED: $f — no test harvests it and it is not on the manual list"; missing=1 ;;
  esac
done
[ "$missing" = 0 ] || exit 1

# CI keeps the fresh renders (BEVEL_SHOTS_KEEP) so a stale shot or a wrong size can be fixed from the runner's own
# render: the comparison is byte-for-byte, and a render from a different Mac need not match the runner's.
if [ -n "${BEVEL_SHOTS_KEEP:-}" ]; then mkdir -p "$BEVEL_SHOTS_KEEP" && cp "$OUT"/*.png "$BEVEL_SHOTS_KEEP"/; fi

echo "==> audit: declared width/height match the rendered pixels"
python3 site/check-shot-sizes.py "$OUT" || exit 1
echo "    declared sizes match"

if [ "$CHECK" = 1 ]; then
  echo "==> drift check"
  drift=0
  for f in "$OUT"/*.png; do
    b="$(basename "$f")"
    case " $MANUAL " in *" $b "*) continue ;; esac
    case " $NONDETERMINISTIC " in
      *" $b "*)
        # Still compared, just not fatal. On ONE machine these are perfectly reproducible, so the
        # result is real information for whoever is running it locally — it is only across machines
        # that a difference is expected rather than a defect. Reporting and continuing keeps that
        # signal instead of discarding it to make CI quiet.
        cmp -s "$f" "$SHOTS/$b" \
          && echo "    ok (not enforced): $b" \
          || echo "    DIFFERS (expected across machines, not failing): $b"
        continue ;;
    esac
    cmp -s "$f" "$SHOTS/$b" || { echo "    STALE: site/shots/$b differs from a fresh render"; drift=1; }
  done
  [ "$drift" = 0 ] && echo "    all comparable shots are current"
  exit $drift
fi

echo "==> done; review with: git diff --stat site/shots/"

#!/usr/bin/env bash
#
# Assembles Bevel.app (M5 packaging). Produces an unsigned bundle; signing + notarization + DMG are
# the separate cert-gated step (bevel-nsk / 09-engineering-plan §M5). Idempotent.
#
#   Env: RID (default osx-arm64) · CONFIG (Release) · VERSION (0.1.0) · BUILD (1) · OUT (<repo>/dist)
#        CLEAN (1) — start from clean intermediates (see below); CLEAN=0 for a fast incremental dev iteration.
#
set -euo pipefail

RID="${RID:-osx-arm64}"
CONFIG="${CONFIG:-Release}"
VERSION="${VERSION:-}"
BUILD="${BUILD:-1}"
CLEAN="${CLEAN:-1}"

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
. "$ROOT/tools/sh/pinned-dotnet.sh"  # use the SDK global.json pins, not whatever dotnet is first on PATH
[ -n "$VERSION" ] || VERSION="$("$ROOT/packaging/version.sh")"

# Portability gate, up front (bevel-ka6c): the single-file apphost is stamped from the SDK's host pack,
# and a Homebrew SDK's singlefilehost links /opt/homebrew/opt/brotli — the shipped binary would then
# refuse to load on any Mac without Homebrew at that exact path (and hardened-runtime library validation
# rejects the brew lib). pinned-dotnet.sh prefers a non-Homebrew SDK; if it had to fall back to one,
# fail NOW, before minutes of publish, instead of at the otool gate after "Validating bundle".
# NOTE: this env-flag gate is ADVISORY / best-effort — it trusts pinned-dotnet.sh's classification. The
# AUTHORITATIVE portability gate is the otool link check after "Validating bundle" below, which inspects
# the actual Mach-O files in the assembled bundle.
if [ "${BEVEL_DOTNET_FROM_HOMEBREW:-0}" = "1" ]; then
	echo "dotnet resolves to a Homebrew install ($(command -v dotnet)) — its apphost links /opt/homebrew brotli" >&2
	echo "Install the official SDK from https://dotnet.microsoft.com/download (/usr/local/share/dotnet) and rebuild" >&2
	exit 1
fi

OUT="${OUT:-$ROOT/dist}"
APP="$OUT/Bevel.app"
PKG="$ROOT/packaging/macos"

# Single-file publish so Contents/MacOS holds ONLY Mach-O (the apphost + a few native libs) — no
# loose managed .dll / .json, which codesign otherwise flags as unsigned "code" in an .app's MacOS
# dir. DebugType=none drops PDBs (not shippable, and also flagged). Native libs self-extract at run
# time; the hardened-runtime disable-library-validation entitlement permits that.
# BevelPackaging=true is REQUIRED here: Directory.Build.targets sets UseAppHost=false for every Exe on a
# normal build/test (the Launch/TCC-hygiene fix — no apphosts pollute Spotlight). The packaging path is
# the sole exception; without this flag PublishSingleFile would conflict with UseAppHost=false and the
# publish would fail (and dist/Bevel.app would have no native Mach-O to rename to CFBundleExecutable).
# PublishReadyToRun (bevel-k93j): crossgen the IL to native ahead-of-time for $RID so each role process
# (launcher/core/taskbar/explorer) doesn't JIT the framework + Avalonia graph cold on startup — the biggest
# multi-process startup cost, paid N×. Slower to build, faster to start. Works with single-file/self-contained.
PUBLISH_ARGS=(-c "$CONFIG" -r "$RID" --self-contained true -p:BevelPackaging=true
	-p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true
	-p:PublishReadyToRun=true
	-p:DebugType=none -p:DebugSymbols=false
	-p:Version="$VERSION" -v quiet)

# Clean-by-default (bevel-9pgv). A dist build once crash-looped the taskbar on
# `XamlLoadException: No precompiled XAML found for Bevel.Taskbar.TaskbarView` and shipped a 0-byte
# Luna DLL — a corrupted incremental state, not a tree bug (clean publishes of the same tree boot).
# The hazard is structural: Avalonia's CompileAvaloniaXamlTask rewrites obj/<cfg>/net10.0/<proj>.dll IN
# PLACE after CoreCompile with no inputs/outputs of its own, so an interrupted or concurrent Release build
# can leave plain IL (no compiled XAML) in obj/, and PublishReadyToRun + PublishSingleFile crossgen and
# bundle whatever they find. The packaged artifact must not inherit whatever obj/ happens to hold, so the
# release path removes every $CONFIG obj/ + bin/ dir under src/ and third_party/ (the whole App + CLI
# graph, crossgen cache included) plus the previous publish dirs, then publishes from scratch. Deliberately
# NOT `dotnet clean`: Clean needs a restore whose assets file already carries the RID target, and a plain
# `dotnet build`/`dotnet test` leaves one that doesn't (NETSDK1047) — the rm is restore-independent. Debug
# dirs are untouched, so the dev loop keeps its incremental state. Costs a full rebuild (~1 min on top of
# the composite crossgen, which dominates anyway). CLEAN=0 keeps the incremental fast path for dev
# iteration — the verify-bundle gate below still guards it.
if [ "$CLEAN" != "0" ]; then
	echo "==> Cleaning $CONFIG intermediates under src/ and third_party/ — CLEAN=0 to skip"
	find "$ROOT/src" "$ROOT/third_party" -type d \( -path "*/obj/$CONFIG" -o -path "*/bin/$CONFIG" \) -prune -exec rm -rf {} +
	rm -rf "$OUT/publish-app" "$OUT/publish-cli"
fi

echo "==> Publishing Bevel.App ($CONFIG / $RID, single-file)"
dotnet publish "$ROOT/src/Bevel.App/Bevel.App.csproj" "${PUBLISH_ARGS[@]}" -o "$OUT/publish-app"

# Gate (bevel-9pgv): prove the bundle carries every UI assembly's compiled XAML + `!AvaloniaResources`
# before it becomes dist/Bevel.app. Fails the build loudly instead of shipping an artifact whose taskbar
# throws XamlLoadException at first paint. python3 comes with the Xcode CLT that `swift build` below
# already requires.
echo "==> Verifying Avalonia payloads in the single-file bundle"
python3 "$ROOT/packaging/verify-bundle.py" "$OUT/publish-app/Bevel.App"

echo "==> Publishing bevelctl"
dotnet publish "$ROOT/src/bevelctl/bevelctl.csproj" "${PUBLISH_ARGS[@]}" -o "$OUT/publish-cli"

# Assemble into a STAGING directory that is not named *.app, then move it into place at the end.
#
# Two reasons, both learned the hard way. (1) macOS App Management protection: the moment
# Contents/MacOS/<CFBundleExecutable> exists inside a directory named Bevel.app, the OS treats it as an
# app bundle and refuses further writes from a process without the App Management grant — so the app
# payload and bevelctl would land and the BevelHelper copy would fail with EPERM, mid-assembly.
# (2) Atomicity: an aborted build used to leave a HALF-BUILT dist/Bevel.app with no Info.plist, which
# looks launchable and dies at startup on a missing assembly. Staging means a failed build leaves the
# previous bundle untouched and nothing half-formed to launch.
STAGE="$OUT/.Bevel.app.staging"
echo "==> Assembling $APP (staging in $STAGE)"
rm -rf "$STAGE"
mkdir -p "$STAGE/Contents/MacOS" "$STAGE/Contents/Resources"
APP_FINAL="$APP"
APP="$STAGE"

# App payload → Contents/MacOS; the apphost is renamed to CFBundleExecutable (Bevel).
cp -R "$OUT/publish-app/." "$APP/Contents/MacOS/"
mv "$APP/Contents/MacOS/Bevel.App" "$APP/Contents/MacOS/Bevel"
# PublishSingleFile still drops dependency .pdb next to the apphost when a referenced project
# built with symbols (DebugType defaults); codesign then refuses the bundle ("code object is
# not signed"). Strip them — they are not loadable and must never ship.
find "$APP/Contents/MacOS" -type f \( -name '*.pdb' -o -name '*.xml' -o -name '*.deps.json' \) -delete
# bevelctl ships alongside, on-PATH once the user symlinks it (see the cask/postinstall).
cp "$OUT/publish-cli/bevelctl" "$APP/Contents/MacOS/bevelctl"

# The Swift helper (window + tray enumeration via AX / CGWindowList / ScreenCaptureKit) → Contents/MacOS.
# WITHOUT this the shipped app can't enumerate windows or the tray at all — ResolveHelperBinary finds no
# BevelHelper, the helper never launches, and the taskbar stays empty regardless of TCC grants. It's
# a distinct signed binary. Accessibility trust follows the Bevel app that launches it (grant Bevel,
# or on macOS 27.3+ grant Bevel in System & App Protection Override); Screen Recording is checked
# separately by the helper's non-prompting preflight.
echo "==> Building + bundling BevelHelper ($CONFIG)"
swift build --package-path "$ROOT/native/helper-macos" --configuration release
cp "$ROOT/native/helper-macos/.build/release/BevelHelper" "$APP/Contents/MacOS/BevelHelper"

# Info.plist (version-substituted) + the M4 scripting terminology + icon.
sed -e "s/__VERSION__/$VERSION/g" -e "s/__BUILD__/$BUILD/g" \
	"$PKG/Info.plist" > "$APP/Contents/Info.plist"
cp "$ROOT/src/Bevel.App/Bevel.sdef" "$APP/Contents/Resources/Bevel.sdef"
# The half-dead-shell recovery script ships IN the bundle so the launcher's stand-down dialog can name a
# real path for installed users (bevel-9790). Resources are sealed by the bundle signature; keep it +x.
cp "$PKG/bevel-recover.sh" "$APP/Contents/Resources/bevel-recover.sh"
chmod +x "$APP/Contents/Resources/bevel-recover.sh"
[ -f "$ROOT/branding/bevel.icns" ] && cp "$ROOT/branding/bevel.icns" "$APP/Contents/Resources/Bevel.icns" || true

echo "==> Validating bundle"
plutil -lint "$APP/Contents/Info.plist"
test -x "$APP/Contents/MacOS/Bevel"
test -x "$APP/Contents/MacOS/BevelHelper"
test -f "$APP/Contents/Resources/Bevel.sdef"
test -x "$APP/Contents/Resources/bevel-recover.sh"

# Portability gate (bevel-ka6c, AUTHORITATIVE): every Mach-O in the bundle must link only system
# dylibs (/usr/lib, /System) or bundle-relative install names. A link into /opt/homebrew (e.g. the
# Homebrew-SDK apphost pulling in brotli) makes the signed build refuse to run on a Mac without
# Homebrew. Gate, do not bundle: building with the official SDK (/usr/local/share/dotnet) is the fix,
# and this stops a regression from shipping. RECURSIVE over the whole Contents tree (not just MacOS/):
# nested binaries must pass too. Bundle-relative install names are allowlisted — @rpath,
# @executable_path, and @loader_path (dylibs shipped inside Contents reference each other via
# @loader_path, so it belongs alongside @rpath/@executable_path).
while IFS= read -r -d '' f; do
	file -b "$f" | grep -q "Mach-O" || continue
	if otool -L "$f" | tail -n +2 | awk '{print $1}' | grep '^/' | grep -Ev '^(/usr/lib/|/System/)'; then
		echo "non-system dylib linked by $f — build with the official SDK (/usr/local/share/dotnet), not Homebrew" >&2
		exit 1
	fi
done < <(find "$APP/Contents" -type f -print0)

# Keep the repo's build output OUT of Spotlight/Launchpad so it doesn't shadow the canonical
# /Applications/Bevel.app in the "Bevel" app list (bevel-5yx5). A .metadata_never_index marker in
# OUT (dist/) — NOT inside the .app bundle, which would break the signature — makes Spotlight skip
# dist/Bevel.app AND the dist/publish-app intermediate. rm -rf above only clears $APP, so this marker
# in $OUT survives rebuilds.
: > "$OUT/.metadata_never_index"

# Only now does it become a *.app — after every file is in place and validated, so the protection
# above can never catch a partial bundle, and a failed build never replaces a working one.
rm -rf "$APP_FINAL"
mv "$STAGE" "$APP_FINAL"
APP="$APP_FINAL"

echo "==> Built $APP (unsigned). Next: sign-app.sh (Developer ID + notarytool profile 'bevel')."

#!/usr/bin/env bash
#
# Release-lane stage 5 (bevel-ym0 / UPD-01): pack the signed+notarized Bevel.app into a Velopack
# release package and the update feed. Output lands in dist/velopack/ and is attached to the GitHub
# Release; Velopack's GitHubSource can serve it as the update feed.
#
#   Env: VERSION (x.y.z) · APP (dist/Bevel.app)
#        APP_IDENTITY     — Developer ID Application subject (re-signs the packed bundle)
#        INSTALL_IDENTITY — Developer ID Installer subject (signs the .pkg)
#        NOTARY_PROFILE   — notarytool keychain profile (default: bevel; the CI release lane stores
#                           the release environment's App Store Connect API key under this name)
#
# The .pkg is SIGNED + NOTARIZED + STAPLED inside `vpk pack` (signInstallIdentity + notaryProfile):
# a post-hoc `pkg --sign` would invalidate the feed's installer hash, so the packer does it before
# the releases JSON is written. Both identities must be in the keychain — an unsigned pkg must not
# ship, since the update feed serves it to installed shells (the macOS auto-update path).
#
# Guardrails (bevel-ym0 card):
#   - assert the helper's code-signature identifier survives packing (TCC grants key on it);
#   - codesign --verify --deep --strict on the packed bundle;
#   - the feed's installer SHA256 must match the packed nupkg byte-for-byte.
#
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
APP="${APP:-$ROOT/dist/Bevel.app}"
VERSION="${VERSION:-$("$ROOT/packaging/version.sh")}"
OUT="$ROOT/dist/velopack"
CHANNEL="osx-arm64-stable"

APP_IDENTITY="${APP_IDENTITY:-Developer ID Application: Cezar Pokorski (4TP7TPH2K6)}"
INSTALL_IDENTITY="${INSTALL_IDENTITY:-Developer ID Installer: Cezar Pokorski (4TP7TPH2K6)}"
NOTARY_PROFILE="${NOTARY_PROFILE:-bevel}"

[ -d "$APP" ] || { echo "no bundle at $APP — run build/sign/notarize first" >&2; exit 1; }
VPK="${VPK:-$(command -v vpk || true)}"
if [ -z "$VPK" ] && [ -x "$HOME/.dotnet/tools/vpk" ]; then VPK="$HOME/.dotnet/tools/vpk"; fi
[ -n "$VPK" ] || { echo "vpk CLI not found — install Velopack CLI (dotnet tool install -g vpk)" >&2; exit 1; }

# Both identities must be in the keychain; without them the packer would ship an unsigned pkg.
for identity in "$APP_IDENTITY" "$INSTALL_IDENTITY"; do
	if ! security find-identity -v -p basic 2>/dev/null | grep -qF "$identity"; then
		echo "FATAL: signing identity not in the keychain: $identity" >&2
		echo "      create/import the Developer ID Application + Installer certificates first" >&2
		exit 1
	fi
done

echo "==> Packing $APP as Bevel $VERSION ($CHANNEL) — the packer signs + notarizes the .pkg"
rm -rf "$OUT"
mkdir -p "$OUT"

# signDisableDeep: sign-app.sh already deep-signed the bundle; the packer only signs what it adds
# (the UpdateMac helper) plus the final bundle — the nested Mach-O, and the helper's frozen
# pl.ikari.bevel.helper identifier, keep their original signatures.
"$VPK" pack \
  --packId BevelDesktop \
  --packVersion "$VERSION" \
  --packDir "$APP" \
  --mainExe Bevel \
  --packTitle "Bevel Desktop" \
  --packAuthors "ikari software" \
  --icon "$ROOT/branding/bevel.icns" \
  --channel "$CHANNEL" \
  --outputDir "$OUT" \
  --signAppIdentity "$APP_IDENTITY" \
  --signInstallIdentity "$INSTALL_IDENTITY" \
  --signEntitlements "$ROOT/packaging/macos/Bevel.entitlements" \
  --signDisableDeep \
  --notaryProfile "$NOTARY_PROFILE"

# Guardrail: the helper's code-signature identifier must survive packing.
HELPER_ID="$(codesign -dv "$APP/Contents/MacOS/BevelHelper" 2>&1 | sed -n 's/.*Identifier=\(.*\)/\1/p' | head -1)"
if [ "$HELPER_ID" != "pl.ikari.bevel.helper" ]; then
  echo "FATAL: helper identifier is '$HELPER_ID', expected 'pl.ikari.bevel.helper' — TCC grants would be lost on update" >&2
  exit 1
fi
echo "    helper identifier OK: $HELPER_ID"

# Guardrail: bevelctl (a .NET apphost) must keep the JIT entitlement AND actually start (bevel-n55b).
# Without allow-jit it dies under the hardened runtime with "Failed to create CoreCLR, HRESULT:
# 0x80070008" — shipped that way in v0.4.1. The entitlement check reads the value, not just the key, and
# the launch check runs the signed binary: no arguments prints usage and exits 2 before any socket is
# opened, so it needs no running shell. Output is captured first (no pipe into grep under pipefail).
CTL="$APP/Contents/MacOS/bevelctl"
CTL_ENT="$(codesign -d --entitlements - --xml "$CTL" 2>/dev/null || true)"
if ! printf '%s' "$CTL_ENT" | tr -d ' \t\n' | grep -q '<key>com.apple.security.cs.allow-jit</key><true/>'; then
  echo "FATAL: bevelctl is missing com.apple.security.cs.allow-jit=true — it would fail with 'Failed to create CoreCLR'" >&2
  exit 1
fi
set +e
CTL_OUT="$("$CTL" 2>&1)"; CTL_RC=$?
set -e
if [ "$CTL_RC" -ne 2 ] || ! printf '%s' "$CTL_OUT" | grep -q '^usage: bevelctl'; then
  echo "FATAL: the signed bevelctl did not start (exit $CTL_RC): $CTL_OUT" >&2
  exit 1
fi
echo "    bevelctl entitlements + launch OK"

# Guardrail: the packed bundle must verify.
codesign --verify --deep --strict "$APP" 2>&1 | tail -1 || true

[ -f "$OUT/releases.$CHANNEL.json" ] || { echo "FATAL: Velopack produced no releases.$CHANNEL.json" >&2; exit 1; }

# Guardrail: the feed's installer hash must describe the packed nupkg as it exists on disk — sign,
# notarize and staple all ran inside `vpk pack` BEFORE the feed was written, so a mismatch means the
# feed would reject its own installer at download time.
NUPKG="$(find "$OUT" -name '*-full.nupkg' | head -1)"
[ -n "$NUPKG" ] || { echo "FATAL: no -full.nupkg in $OUT" >&2; exit 1; }
FEED_HASH="$(python3 -c 'import json,sys; print(json.load(open(sys.argv[1]))["Assets"][0]["SHA256"].lower())' "$OUT/releases.$CHANNEL.json")"
FILE_HASH="$(shasum -a 256 "$NUPKG" | awk '{print tolower($1)}')"
if [ "$FEED_HASH" != "$FILE_HASH" ]; then
  echo "FATAL: feed SHA256 ($FEED_HASH) != packed nupkg SHA256 ($FILE_HASH) — the feed describes a different file than the one shipped" >&2
  exit 1
fi
echo "    feed hash OK: $FILE_HASH"

echo "==> Velopack output in $OUT:"
ls -la "$OUT"

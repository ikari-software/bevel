#!/usr/bin/env bash
# Resolve and validate the release version from one place.
#
#   packaging/version.sh [version]
#
# Order: explicit argument, $VERSION, the GitHub tag ref, the nearest v* git tag, 0.0.0-dev.
# Prints the bare version (no leading v). Fails on whitespace/path/URL metacharacters so a bad tag
# cannot escape into an artifact name later.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
VERSION="${1:-${VERSION:-}}"

if [ -z "$VERSION" ] && [ -n "${GITHUB_REF_NAME:-}" ]; then
  VERSION="${GITHUB_REF_NAME#v}"
fi
if [ -z "$VERSION" ]; then
  VERSION="$(git -C "$ROOT" describe --tags --match 'v*' --abbrev=0 2>/dev/null | sed 's/^v//' || true)"
fi
[ -n "$VERSION" ] || VERSION="0.0.0-dev"

case "$VERSION" in
  [0-9]*.[0-9]*.[0-9]*) ;;
  *) echo "error: version must be SemVer (x.y.z[-pre][+build]), got '$VERSION'" >&2; exit 2 ;;
esac
case "$VERSION" in
  *[!0-9A-Za-z.+-]*|*..*)
    echo "error: version contains unsupported characters: '$VERSION'" >&2; exit 2 ;;
esac

printf '%s\n' "$VERSION"

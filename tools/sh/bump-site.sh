#!/usr/bin/env bash
# Rewrite the versioned download links/copy in site/index.html for a release.
#
#   tools/sh/bump-site.sh [version]
#
# Versioned URLs were chosen over a server redirect, so this is the one mechanical edit per release.
# The asset NAMES are Velopack-stable (BevelDesktop-win-x64-stable-*), so only the tag segment moves.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
. "$ROOT/packaging/lib/python.sh" 2>/dev/null || true
VERSION="${1:-$("$ROOT/packaging/version.sh")}"

read -r -a PY <<< "${PYTHON:-$(pick_python || true)}"
[ "${#PY[@]}" -gt 0 ] || { echo "python is required to bump the site" >&2; exit 1; }

"${PY[@]}" - "$ROOT/site/index.html" "$VERSION" <<'PY'
import re, sys

path, version = sys.argv[1:3]
with open(path, encoding="utf-8") as f:
    html = f.read()

# every GitHub release URL
html = re.sub(r"releases/download/v[^/]+/", f"releases/download/v{version}/", html)
html = re.sub(r"releases/tag/v[^\"]+", f"releases/tag/v{version}", html)

# versioned artifact names
html = re.sub(r"Bevel-\d[\d.]*\.dmg", f"Bevel-{version}.dmg", html)
html = re.sub(r"Bevel-\d[\d.]*-linux-x64\.(?:zip|tar\.gz)",
              f"Bevel-{version}-linux-x64.tar.gz", html)

# the "vX.Y.Z —" line in the download intro
html = re.sub(r"\bv\d[\d.]* —", f"v{version} —", html)

with open(path, "w", encoding="utf-8", newline="") as f:
    f.write(html)
print(f"site/index.html -> v{version}")
PY
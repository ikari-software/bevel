# shellcheck shell=bash
# Shared staging helpers. Source after ROOT is set.
#
# Every artifact is self-describing: build-info.json carries the exact version/RID/commit, so a
# support report can name what the user is running without guessing from file names.

write_build_info() {
  local dir="$1" version="$2" rid="$3" artifact="$4"
  local commit branch built
  commit="$(git -C "$ROOT" rev-parse --short=12 HEAD 2>/dev/null || printf 'unknown')"
  branch="$(git -C "$ROOT" rev-parse --abbrev-ref HEAD 2>/dev/null || printf 'unknown')"
  built="$(date -u +%Y-%m-%dT%H:%M:%SZ)"
  printf '{\n  "version": "%s",\n  "rid": "%s",\n  "commit": "%s",\n  "branch": "%s",\n  "builtAt": "%s",\n  "artifact": "%s"\n}\n' \
    "$version" "$rid" "$commit" "$branch" "$built" "$artifact" > "$dir/build-info.json"
}

# Prove a runnable artifact reports the tag version. Only call when the host can execute the
# artifact (Windows host for a .exe, Linux host for an ELF); CI cross-publishing cannot.
assert_app_version() {
  local exe="$1" expected="$2" got
  got="$("$exe" --version 2>/dev/null | head -n 1 || true)"
  case "$got" in
    "$expected"|"$expected "*|"$expected+"*) return 0 ;;
    *) echo "error: $exe reports '$got', expected version $expected" >&2; return 1 ;;
  esac
}

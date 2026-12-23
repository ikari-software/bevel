# shellcheck shell=bash
# Source this from packaging scripts that need Python (verify-bundle, the ICO packer, staging).
#
#   read -r -a PY <<< "${PYTHON:-$(pick_python || true)}"
#   [ "${#PY[@]}" -gt 0 ] || { echo "python required" >&2; exit 1; }
#   "${PY[@]}" script.py
#
# Windows ships a `python3` App Execution Alias that resolves on PATH but errors when run, so every
# candidate is probed. `py -3` is the last resort.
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

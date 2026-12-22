#!/usr/bin/env bash
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"

candidate_pythons=()
if [[ -n "${STMCAL_PYTHON:-}" ]]; then
  candidate_pythons+=("${STMCAL_PYTHON}")
fi
if [[ -n "${CONDA_PREFIX:-}" ]]; then
  candidate_pythons+=("${CONDA_PREFIX}/bin/python" "${CONDA_PREFIX}/bin/python3")
fi
candidate_pythons+=(
  "/opt/homebrew/anaconda3/bin/python3"
  "/opt/anaconda3/bin/python3"
  "python3"
  "/usr/bin/python3"
  "/opt/homebrew/bin/python3"
)

seen=":"
for py in "${candidate_pythons[@]}"; do
  if [[ "${py}" != /* ]]; then
    py_path="$(command -v "${py}" 2>/dev/null || true)"
  else
    py_path="${py}"
  fi
  [[ -n "${py_path}" && -x "${py_path}" ]] || continue
  case "${seen}" in
    *:"${py_path}":*) continue ;;
  esac
  seen="${seen}${py_path}:"
  if "${py_path}" - <<'PY' >/dev/null 2>&1
import tkinter
import PIL
PY
  then
    exec "${py_path}" "${ROOT}/simulator/stmcal_sim.py" "$@"
  fi
done

cat >&2 <<'EOF'
No Python with both tkinter and Pillow was found.

This simulator UI needs tkinter for the window and Pillow for the Casio skin.
On this Mac, the Anaconda base Python usually works:

  STMCAL_PYTHON=/opt/homebrew/anaconda3/bin/python3 tools/run_simulator.sh

Or install the missing modules for your preferred Python.
EOF
exit 1

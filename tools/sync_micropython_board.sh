#!/usr/bin/env bash
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
BOARD="STMCAL_U575"
SRC="${ROOT}/micropython_custom/boards/${BOARD}"
DST="${ROOT}/micropython/ports/stm32/boards/${BOARD}"
PATCH_DIR="${ROOT}/micropython_custom/patches"

if [[ ! -d "${ROOT}/micropython/ports/stm32" ]]; then
  echo "micropython submodule is missing. Run: git submodule update --init micropython" >&2
  exit 1
fi

if [[ ! -d "${SRC}" ]]; then
  echo "missing board template: ${SRC}" >&2
  exit 1
fi

mkdir -p "${DST}"
rsync -a --delete "${SRC}/" "${DST}/"

for patch in "${PATCH_DIR}"/*.patch; do
  name="$(basename "${patch}")"
  if git -C "${ROOT}/micropython" apply --reverse --check "${patch}" >/dev/null 2>&1; then
    echo "${name}: already applied"
  else
    git -C "${ROOT}/micropython" apply "${patch}"
    echo "${name}: applied"
  fi
done

echo "Synced ${BOARD} board files into micropython submodule"

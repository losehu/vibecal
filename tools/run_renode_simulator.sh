#!/usr/bin/env bash
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"

if ! command -v renode >/dev/null 2>&1; then
  echo "renode not found. Install Renode 1.16.1+ and re-run this script." >&2
  echo "macOS arm64 portable DMG: https://github.com/renode/renode/releases/download/v1.16.1/renode-1.16.1-dotnet.osx-arm64-portable.dmg" >&2
  exit 1
fi

cd "${ROOT}"
python3 simulator/renode/generate_stm32u575_from_svd.py >/dev/null
exec renode --console simulator/renode/stmcal_boot.resc

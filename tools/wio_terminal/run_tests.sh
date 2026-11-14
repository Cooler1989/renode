#!/usr/bin/env bash
# Wio Terminal regression set: every SAMD5 peripheral test plus the firmware tests.
# Firmware tests need tools/wio_terminal/build_rust_firmware.sh to have been run.
#   tools/wio_terminal/run_tests.sh [extra renode-test args]
set -euo pipefail
ROOT="$(cd "$(dirname "$(readlink -f "$0")")/../.." && pwd)"
cd "$ROOT"
[ -d .venv ] && export PATH="$ROOT/.venv/bin:$PATH"
./renode-test tests/peripherals/SAMD5_*.robot tests/platforms/wio_terminal_rust.robot "$@"

#!/usr/bin/env bash
# Wio Terminal regression set: every SAMD5 peripheral test plus the firmware tests, suites in parallel.
# Firmware tests need build_rust_firmware.sh, build_cpp_firmware.sh and build_usb_example.sh (same directory) to have been run.
#   tools/wio_terminal/run_tests.sh [extra renode-test args]
# JOBS sets the number of suites run at once (default 5; each one is a Renode process).
# RESULTS sets the report directory (default output/wio_terminal/results).
set -euo pipefail
ROOT="$(cd "$(dirname "$(readlink -f "$0")")/../.." && pwd)"
cd "$ROOT"
[ -d .venv ] && export PATH="$ROOT/.venv/bin:$PATH"
if ! command -v dotnet > /dev/null && [ -x "$HOME/.dotnet/dotnet" ]; then
    export DOTNET_ROOT="$HOME/.dotnet" PATH="$HOME/.dotnet:$PATH"
fi
RESULTS="${RESULTS:-$ROOT/output/wio_terminal/results}"
# Created up front: suites that start together race to create it
mkdir -p "$RESULTS/logs"
# No snapshot on failure: the C# models cannot be serialized and trying costs a minute. Logs are still saved.
exec ./renode-test -j "${JOBS:-5}" -r "$RESULTS" --variable CREATE_SNAPSHOT_ON_FAIL:False \
    tests/peripherals/SAMD5_*.robot tests/peripherals/RTL8720_*.robot tests/platforms/wio_terminal_rust*.robot tests/platforms/wio_terminal_cpp*.robot tests/platforms/wio_terminal_usb*.robot "$@"

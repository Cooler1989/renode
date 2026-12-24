#!/usr/bin/env bash
# Pico W regression set: every RP2040 peripheral test and the firmware tests, suites in parallel.
#   tools/pico_w/run_tests.sh [suite.robot ...]
# JOBS: suites at once (default 5, each one is a Renode process). RESULTS: report directory.
set -euo pipefail
ROOT="$(cd "$(dirname "$(readlink -f "$0")")/../.." && pwd)"
cd "$ROOT"
[ -d .venv ] && export PATH="$ROOT/.venv/bin:$PATH"
if ! command -v dotnet > /dev/null && [ -x "$HOME/.dotnet/dotnet" ]; then
    export DOTNET_ROOT="$HOME/.dotnet" PATH="$HOME/.dotnet:$PATH"
fi
RESULTS="${RESULTS:-$ROOT/output/pico_w/results}"
mkdir -p "$RESULTS/logs"
if [ $# -eq 0 ]; then
    shopt -s nullglob
    set -- tests/peripherals/RP2040_*.robot tests/platforms/pico_w_*.robot
fi
# No snapshot on failure: the C# models cannot be serialized, and trying costs a minute
exec ./renode-test -j "${JOBS:-5}" -r "$RESULTS" --variable CREATE_SNAPSHOT_ON_FAIL:False "$@"

#!/usr/bin/env bash
# Run the egs probe's firmware on the emulated Wio Terminal and show its log. Ends with Ctrl-C.
#
#   tools/wio_probe/run.sh [options] FIRMWARE.elf
#
# As cargo's runner, so that `cargo run --release` in embedded_gdb_server/firmware/wio-terminal uses the emulator:
#   export CARGO_TARGET_THUMBV7EM_NONE_EABIHF_RUNNER=~/projects/renode-wio-probe/tools/wio_probe/run.sh
#
#   --board NAME    a variant of the board with something connected: platforms/boards/wio_probe_NAME.repl
#   --gdb [PORT]    wait at the reset vector for GDB on 127.0.0.1:PORT (default 3333)
#   --for SECONDS   stop after this much emulated time
#   -e COMMAND      a command for Renode's monitor, before the start; can be repeated
#   --renode-log    show Renode's own messages, too
set -euo pipefail
ROOT="$(cd "$(dirname "$(readlink -f "$0")")/../.." && pwd)"
board=wio_probe gdb="" seconds="" show="" elf="" commands=()

usage() { sed -n '2,/^set /{/^set /d;s/^# \{0,1\}//;p}' "$0"; }
while [ $# -gt 0 ]; do
    case "$1" in
        --board) board="wio_probe_$2"; shift ;;
        --gdb) gdb=3333; if [[ "${2:-}" =~ ^[0-9]+$ ]]; then gdb="$2"; shift; fi ;;
        --for) seconds="$2"; shift ;;
        -e) commands+=("$2"); shift ;;
        --renode-log) show=1 ;;
        -h|--help) usage; exit 0 ;;
        -*) echo "unknown option $1" >&2; exit 2 ;;
        *) elf="$(realpath "$1")" ;;
    esac
    shift
done
[ -n "$elf" ] || { usage >&2; exit 2; }
if ! command -v dotnet > /dev/null && [ -x "$HOME/.dotnet/dotnet" ]; then
    export DOTNET_ROOT="$HOME/.dotnet" PATH="$HOME/.dotnet:$PATH"
fi

work="$(mktemp -d "${TMPDIR:-/tmp}/wio_probe.XXXXXX")"
renode="" decoder=""
cleanup() {
    trap '' INT TERM
    trap - EXIT
    [ -z "$renode" ] || kill "$renode" 2> /dev/null || true
    # It ends by itself with its input, unless Renode has never opened that
    if [ -n "$decoder" ]; then sleep 0.2; kill "$decoder" 2> /dev/null || true; fi
    rm -rf "$work"
}
trap cleanup EXIT
trap 'exit 130' INT TERM

{
    echo "\$bin=@$elf"
    echo "\$rttlog=@$work/log.rtt"
    echo "\$board=@$ROOT/platforms/boards/$board.repl"
    echo "i @$ROOT/scripts/single-node/wio_probe.resc"
    # Its own bootloader comes first, which starts the firmware
    boot="$(dirname "$elf")/egs-boot-wio"
    [ ! -f "$boot" ] || { echo "sysbus LoadELF @$boot"; echo 'runMacro $reset'; }
    # A board that needs a second machine brings its own script
    [ "$board" = wio_probe ] || [ ! -f "$ROOT/scripts/single-node/$board.resc" ] || echo "i @$ROOT/scripts/single-node/$board.resc"
    for command in "${commands[@]+"${commands[@]}"}"; do echo "$command"; done
    [ -z "$gdb" ] || { echo "i @$ROOT/platforms/cpus/rp2040/LocalGdbServer.cs"; echo "machine StartLocalGdbServer $gdb true"; }
    echo 'echo "wio_probe: ready"'
    if [ -n "$seconds" ]; then
        echo "emulation RunFor \"$seconds\""
        echo quit
    elif [ -z "$gdb" ]; then
        echo start # Else GDB does it when it connects
    fi
} > "$work/run.resc"

mkfifo "$work/log.rtt" "$work/monitor"
defmt-print -e "$elf" < "$work/log.rtt" &
decoder=$!
exec 3<> "$work/monitor"
log="$work/renode.log"
(cd "$ROOT" && exec ./renode --disable-xwt --console --plain "$work/run.resc") < "$work/monitor" > "$log" 2>&1 &
renode=$!
[ -z "$show" ] || tail -n +1 --pid="$renode" -f "$log" >&2 &

# Renode does not end when a script fails or a model does not compile: stop here instead of running half a board.
ready() { grep -q '^wio_probe: ready' "$log"; }
failed() { grep -q 'Errors during compilation' "$log" || { grep -qE '^\((monitor|wio_probe)\) $' "$log" && ! ready; }; }
until ready || failed || ! kill -0 "$renode" 2> /dev/null; do sleep 0.1; done
if failed; then
    grep -vE '\[(INFO|WARNING)\]|^\((monitor|wio_probe)\)|^\s*$|^Renode, version' "$log" | head -20 >&2
    exit 1
fi
[ -z "$gdb" ] || echo "GDB: gdb-multiarch $elf -ex 'target remote 127.0.0.1:$gdb'" >&2
status=0
wait "$renode" || status=$?
renode=""
exit "$status"

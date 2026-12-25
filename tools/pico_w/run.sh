#!/usr/bin/env bash
# Run a firmware on the emulated Pico W and show its log. Ends with Ctrl-C.
#
#   tools/pico_w/run.sh [options] FIRMWARE.elf
#
# As cargo's runner, so that `cargo run --release` in embedded_gdb_server uses the emulator:
#   export CARGO_TARGET_THUMBV6M_NONE_EABI_RUNNER=~/projects/renode-wio-probe/tools/pico_w/run.sh
#
#   --flash IMAGE   start from this image and keep it: what the firmware writes is there next time (with the firmware put into it).
#                   Without it, the flash is empty except for the firmware.
#   --boot ELF      bootloader for a firmware that is not linked to the start of the flash (default: output/pico_w/egs-boot.elf)
#   --board NAME    a variant of the board with something connected: platforms/boards/pico_w_NAME.repl
#   --serial ID     unique ID of the flash, 16 hex digits
#   --gdb [PORT]    wait at the reset vector for GDB on 127.0.0.1:PORT (default 3333); both cores are threads
#   --for SECONDS   stop after this much emulated time
#   -e COMMAND      a command for Renode's monitor, before the start; can be repeated
#   --renode-log    show Renode's own messages, too
set -euo pipefail
ROOT="$(cd "$(dirname "$(readlink -f "$0")")/../.." && pwd)"
OUT="$ROOT/output/pico_w"
CALLER="$PWD"
image="" board=pico_w boot="$OUT/egs-boot.elf" serial="" gdb="" seconds="" show="" elf="" commands=()

usage() { sed -n '2,/^set /{/^set /d;s/^# \{0,1\}//;p}' "$0"; }
while [ $# -gt 0 ]; do
    case "$1" in
        --flash) image="$(realpath -m "$2")"; shift ;;
        --board) board="pico_w_$2"; shift ;;
        --boot) boot="$(realpath "$2")"; shift ;;
        --serial) serial="$2"; shift ;;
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
[ -f "$OUT/bootrom.bin" ] || "$ROOT/tools/pico_w/fetch_bootrom.sh" >&2
if ! command -v dotnet > /dev/null && [ -x "$HOME/.dotnet/dotnet" ]; then
    export DOTNET_ROOT="$HOME/.dotnet" PATH="$HOME/.dotnet:$PATH"
fi

work="$(mktemp -d "${TMPDIR:-/tmp}/pico_w.XXXXXX")"
renode=""
decoder=""
cleanup() {
    trap '' INT TERM
    trap - EXIT
    if [ -n "$renode" ] && kill -0 "$renode" 2> /dev/null; then
        # Asks Renode to quit, so that the flash is saved
        echo quit >&3 || true
        for _ in $(seq 50); do kill -0 "$renode" 2> /dev/null || break; sleep 0.1; done
        kill "$renode" 2> /dev/null || true
    fi
    [ -z "$decoder" ] || wait "$decoder" 2> /dev/null || true
    rm -rf "$work"
}
trap cleanup EXIT
trap 'exit 130' INT TERM

# A program linked behind the bootloader needs it; the others bring the second-stage loader themselves
files=("$elf")
first="$(python3 "$ROOT/tools/pico_w/make_flash.py" --first "$elf")"
if [ "$first" != 0x10000000 ]; then
    [ -f "$boot" ] || { echo "$elf starts at $first and needs a bootloader: tools/pico_w/build_firmware.sh egs-boot" >&2; exit 1; }
    files=("$boot" "$elf")
fi
if [ -n "$image" ] && [ -f "$image" ]; then
    python3 "$ROOT/tools/pico_w/make_flash.py" --into "$image" -o "$work/flash.bin" "${files[@]}"
else
    python3 "$ROOT/tools/pico_w/make_flash.py" -o "$work/flash.bin" "${files[@]}"
fi

script="$work/run.resc"
{
    echo "\$flash=@$work/flash.bin"
    echo "\$rttlog=@$work/log.rtt"
    echo "\$bootrom=@$OUT/bootrom.bin"
    echo "\$board=@$ROOT/platforms/boards/$board.repl"
    echo "i @$ROOT/scripts/single-node/pico_w.resc"
    # A board that needs a second machine brings its own script
    [ ! -f "$ROOT/scripts/single-node/$board.resc" ] || [ "$board" = pico_w ] || echo "i @$ROOT/scripts/single-node/$board.resc"
    echo "sysbus LoadSymbolsFrom @$elf"
    [ -z "$serial" ] || echo "sysbus.ssi UniqueId \"$serial\""
    [ -z "$image" ] || echo "sysbus.ssi SaveTo @$image"
    for command in "${commands[@]+"${commands[@]}"}"; do echo "$command"; done
    [ -z "$gdb" ] || echo "machine StartLocalGdbServer $gdb true"
    echo 'echo "pico_w: ready"'
    if [ -n "$seconds" ]; then
        echo "emulation RunFor \"$seconds\""
        echo quit
    elif [ -z "$gdb" ]; then
        echo start # Else GDB does it when it connects
    fi
} > "$script"

mkfifo "$work/log.rtt" "$work/monitor"
defmt-print -e "$elf" < "$work/log.rtt" &
decoder=$!
exec 3<> "$work/monitor"
cd "$ROOT"
./renode --disable-xwt --console --plain "$script" < "$work/monitor" > "$work/renode.log" 2>&1 &
renode=$!
cd "$CALLER"
[ -z "$show" ] || tail -n +1 --pid="$renode" -f "$work/renode.log" >&2 &

# Renode does not end when a script fails or a model does not compile: stop here instead of running half a board. After an error
# the prompt comes without the script's last line before it.
log="$work/renode.log"
ready() { grep -q '^pico_w: ready' "$log"; }
failed() { grep -q 'Errors during compilation' "$log" || { grep -qE '^\((monitor|pico_w)\) $' "$log" && ! ready; }; }
report() { grep -vE '\[(INFO|WARNING)\]|^\((monitor|pico_w)\)|^\s*$|^Renode, version' "$log" | head -20 >&2; }
until ready || failed || ! kill -0 "$renode" 2> /dev/null; do sleep 0.1; done
if failed; then
    report
    exit 1
fi
if [ -n "$gdb" ]; then
    echo "GDB: gdb-multiarch $elf -ex 'target remote 127.0.0.1:$gdb'" >&2
fi
status=0
wait "$renode" || status=$?
renode=""
if failed; then
    report
    status=1
fi
exit "$status"

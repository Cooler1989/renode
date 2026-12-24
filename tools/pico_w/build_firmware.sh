#!/usr/bin/env bash
# Builds the Pico W programs of embedded_gdb_server for the tests, into output/pico_w/<name>.elf.
#   tools/pico_w/build_firmware.sh [name ...]      egs-boot, egs-probe, ex01, ex02; default all
# Release builds of the repository as it is, with a target folder of our own: the ELF files in the repository, which decode the log
# of the probes that run them, are not touched. No Wi-Fi network is built in.
set -euo pipefail
ROOT="$(cd "$(dirname "$(readlink -f "$0")")/../.." && pwd)"
REPO="${EGS_REPO:-$HOME/projects/embedded_gdb_server}"
OUT="$ROOT/output/pico_w"
export CARGO_TARGET_DIR="$OUT/target"
unset WIFI_NETWORK WIFI_PASSWORD

[ $# -gt 0 ] || set -- egs-boot egs-probe ex01 ex02
mkdir -p "$OUT"
for name in "$@"; do
    case "$name" in
        egs-boot|egs-probe) dir="bin/$name" package="$name" ;;
        ex01) dir=examples/ex01_pio_jtag_tap package=ex01_pio_jtag_tap ;;
        ex02) dir=examples/ex02_pio_swd_idr package=ex02_pio_swd_idr ;;
        *) echo "unknown program: $name" >&2; exit 1 ;;
    esac
    echo "== $name"
    (cd "$REPO/$dir" && cargo build -q --release --locked)
    cp "$CARGO_TARGET_DIR/thumbv6m-none-eabi/release/$package" "$OUT/$name.elf"
done
git -C "$REPO" log -1 --format="built from %h %s"

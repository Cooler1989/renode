#!/usr/bin/env bash
# Builds the example usb_serial_display of the Wio Terminal's Rust BSP (atsamd_wio) into output/wio_terminal/usb_serial_display.elf.
# From a copy of one commit, the one that the egs probe uses, so other work in the checkout is neither used nor touched.
#   tools/wio_terminal/build_usb_example.sh
# ATSAMD_WIO overrides the checkout, ATSAMD_REF the commit.
set -euo pipefail

ROOT="$(cd "$(dirname "$(readlink -f "$0")")/../.." && pwd)"
SRC="${ATSAMD_WIO:-$HOME/projects/rusty_boiler_workspace/atsamd_wio}"
REF="${ATSAMD_REF:-d9c46676fcb5b5d664250c9001465afb411edd62}"
OUT="$ROOT/output/wio_terminal"
COPY="$OUT/atsamd_src"

mkdir -p "$COPY"
git -C "$SRC" archive "$REF" Cargo.toml .cargo hal atsamd-hal-macros pac boards | tar x -C "$COPY"
# The commit has no lockfile. The checkout's knows versions that work together
[ -f "$COPY/Cargo.lock" ] || cp "$SRC/Cargo.lock" "$COPY/" 2>/dev/null || true
if ! (cd "$COPY/boards/wio_terminal" && cargo build --release --target thumbv7em-none-eabihf --example usb_serial_display \
        > "$OUT/usb_serial_display.build.log" 2>&1); then
    echo "build failed, see $OUT/usb_serial_display.build.log" >&2
    exit 1
fi
cp "$COPY/target/thumbv7em-none-eabihf/release/examples/usb_serial_display" "$OUT/usb_serial_display.elf"
echo "-> $OUT/usb_serial_display.elf"

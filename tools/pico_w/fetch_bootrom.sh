#!/usr/bin/env bash
# The RP2040's boot ROM (version B2), from Raspberry Pi's release, as output/pico_w/bootrom.bin. Needed once.
# It is not in this repository because parts of it have a licence of their own (mufplib).
set -euo pipefail
ROOT="$(cd "$(dirname "$(readlink -f "$0")")/../.." && pwd)"
OUT="$ROOT/output/pico_w"
URL=https://github.com/raspberrypi/pico-bootrom-rp2040/releases/download/b2/b2.elf
SHA256=3a3c4c617d83bc9b910a6fa7bfdffa11ce26ff89370271d861507be821cc49aa

if [ -f "$OUT/bootrom.bin" ]; then
    echo "$OUT/bootrom.bin is there already"
    exit 0
fi
mkdir -p "$OUT"
tmp="$(mktemp -d)"
trap 'rm -rf "$tmp"' EXIT
curl -sfL "$URL" -o "$tmp/b2.elf"
echo "$SHA256  $tmp/b2.elf" | sha256sum --check --quiet
python3 "$ROOT/tools/pico_w/make_flash.py" --base 0 --size 0x4000 --fill 0 -o "$OUT/bootrom.bin" "$tmp/b2.elf"
echo "$OUT/bootrom.bin"

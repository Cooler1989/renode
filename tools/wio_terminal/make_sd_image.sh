#!/usr/bin/env bash
# Creates a microSD card image for the Wio Terminal board: MBR with one FAT16 partition from sector 2048.
#   tools/wio_terminal/make_sd_image.sh <file> [size in MiB, default 64]
# Look at the contents afterwards with mtools:  mdir -i <file>@@1M ::   mtype -i <file>@@1M ::BOILER0.LOG
set -euo pipefail
FILE="${1:?usage: $0 <file> [size in MiB]}"
SIZE="${2:-64}"
if [ -e "$FILE" ]; then
    echo "$FILE exists, not overwriting it" >&2
    exit 1
fi
SECTORS=$((SIZE * 2048 - 2048))
truncate -s "${SIZE}M" "$FILE"
le32() { printf '\\x%02x\\x%02x\\x%02x\\x%02x' $(($1 & 255)) $((($1 >> 8) & 255)) $((($1 >> 16) & 255)) $((($1 >> 24) & 255)); }
# partition entry 1: type 0x0E (FAT16 LBA), first sector, number of sectors; then the signature
printf "\\x00\\xfe\\xff\\xff\\x0e\\xfe\\xff\\xff$(le32 2048)$(le32 "$SECTORS")" | dd of="$FILE" bs=1 seek=446 conv=notrunc status=none
printf '\x55\xaa' | dd of="$FILE" bs=1 seek=510 conv=notrunc status=none
PATH="$PATH:/usr/sbin:/sbin" mkfs.vfat -F 16 -n WIO --offset 2048 "$FILE" $((SECTORS / 2)) > /dev/null

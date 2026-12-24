#!/usr/bin/env python3
"""Make a flash image (2 MB from 0x10000000) from ELF files, UF2 files, or binaries placed with FILE@OFFSET.

    make_flash.py -o probe.bin egs-boot egs-probe settings.bin@0x1FF000

Later files overwrite earlier ones. With --into, an existing image is changed instead of an empty one.
"""
import argparse
import struct
import sys


def elf_segments(data):
    """(physical address, bytes) of everything that is loaded."""
    if data[4] != 1 or data[5] != 1:
        sys.exit("only 32-bit little-endian ELF files")
    phoff, = struct.unpack_from("<I", data, 28)
    size, count = struct.unpack_from("<HH", data, 42)
    for i in range(count):
        kind, offset, _, address, length = struct.unpack_from("<5I", data, phoff + i * size)
        if kind == 1 and length:
            yield address, data[offset:offset + length]


def uf2_blocks(data):
    for i in range(0, len(data), 512):
        magic0, magic1, flags, address, length = struct.unpack_from("<5I", data, i)
        if (magic0, magic1) != (0x0A324655, 0x9E5D5157):
            sys.exit(f"bad UF2 block at {i}")
        if not flags & 1:
            yield address, data[i + 32:i + 32 + length]


def main():
    number = lambda text: int(text, 0)
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("files", nargs="+", metavar="FILE[@OFFSET]")
    p.add_argument("-o", "--output")
    p.add_argument("--first", action="store_true", help="only print the lowest address the files use")
    p.add_argument("--into", metavar="IMAGE", help="start from this image")
    p.add_argument("--base", type=number, default=0x10000000)
    p.add_argument("--size", type=number, default=0x200000)
    p.add_argument("--fill", type=number, default=0xFF)
    args = p.parse_args()
    if not args.first and not args.output:
        p.error("-o is needed")

    if args.into:
        with open(args.into, "rb") as f:
            image = bytearray(f.read())
        if len(image) != args.size:
            sys.exit(f"{args.into}: {len(image)} bytes instead of {args.size}")
    else:
        image = bytearray([args.fill]) * args.size

    first = args.base + args.size
    for name in args.files:
        name, _, offset = name.partition("@")
        with open(name, "rb") as f:
            data = f.read()
        if offset:
            parts = [(args.base + number(offset), data)]
        elif data[:4] == b"\x7fELF":
            parts = list(elf_segments(data))
        elif data[:4] == b"UF2\n":
            parts = list(uf2_blocks(data))
        else:
            sys.exit(f"{name}: neither ELF nor UF2; give an offset, {name}@0x...")
        for address, content in parts:
            start = address - args.base
            if start < 0 or start + len(content) > args.size:
                sys.exit(f"{name}: 0x{address:08X} (+{len(content)}) is outside the flash")
            image[start:start + len(content)] = content
            first = min(first, address)

    if args.first:
        print(f"0x{first:08x}")
        return
    with open(args.output, "wb") as f:
        f.write(image)


if __name__ == "__main__":
    main()

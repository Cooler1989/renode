"""Robot library: sets up a PIO program of tools/pico_w/pio-reference on the emulated chip, and compares what comes out."""
import json
import re

RAM_TX, RAM_RX = 0x20010000, 0x20020000
PIO1, DMA = 0x50300000, 0x50000000
CLOCK, DATA, TDI, TDO = 2, 3, 7, 8


def load_reference(path, name):
    with open(path) as f:
        return json.load(f)[name]


def setup_commands(reference, name, words_file, trace_file):
    """Monitor commands: the state machine as egs-pio-probe sets it up, fed and emptied by two DMA channels."""
    with open(words_file, "wb") as f:
        for word in reference["tx"]:
            f.write(int(word).to_bytes(4, "little"))
    jtag = name == "jtag"
    out, inputs = (TDI, TDO) if jtag else (DATA, DATA)
    pins = [CLOCK, DATA] + ([TDI] if jtag else [])
    lines = [f"sysbus LoadBinary @{words_file} {RAM_TX:#x}",
             f"machine LoadPlatformDescriptionFromString \"tester: Miscellaneous.RP2040_ShiftTester @ sysbus "
             f"{{ gpio: gpio; clockPin: {CLOCK}; dataPin: {inputs} }}\""]
    write = lambda address, value: lines.append(f"sysbus WriteDoubleWord {address:#x} {value:#x}")
    for pin in set(pins + [inputs]):
        write(0x4001C004 + 4 * pin, 0x5A if pin == inputs else 0x52)
        write(0x40014004 + 8 * pin, 7)
    for i, code in enumerate(reference["code"]):
        write(PIO1 + 0x48 + 4 * i, code)
    write(PIO1 + 0xC8, 31 << 16)
    write(PIO1 + 0xCC, 1 << 30 | reference["wrap_source"] << 12 | reference["wrap_target"] << 7)
    # Levels and directions, by instructions written to the state machine while it stands still
    for pin in pins:
        write(PIO1 + 0xDC, 1 << 26 | pin << 5)
        write(PIO1 + 0xD8, 0xE000 | (0 if jtag else 1))
        write(PIO1 + 0xD8, 0xE081)
    write(PIO1 + 0xDC, reference["side_set"] << 29 | 1 << 26 | 1 << 20 | inputs << 15 | CLOCK << 10 | DATA << 5 | out)
    lines.append(f"sysbus.pio1 TracePins @{trace_file} {sum(1 << p for p in set(pins)):#x}")
    lines.append("sysbus.tester Start 0x12345678")
    # Channel 0 to the TX FIFO (request 8), channel 1 from the RX FIFO (request 12)
    write(DMA + 0x40, PIO1 + 0x20)
    write(DMA + 0x44, RAM_RX)
    write(DMA + 0x48, len(reference["rx"]))
    write(DMA + 0x4C, 12 << 15 | 1 << 11 | 1 << 5 | 2 << 2 | 1)
    write(DMA + 0x00, RAM_TX)
    write(DMA + 0x04, PIO1 + 0x10)
    write(DMA + 0x08, len(reference["tx"]))
    write(DMA + 0x0C, 8 << 15 | 0 << 11 | 1 << 4 | 2 << 2 | 1)
    write(PIO1, 1)
    return lines


def answers_command(reference):
    return f"sysbus ReadBytes {RAM_RX:#x} {4 * len(reference['rx'])}"


def answers_should_match(reference, output):
    data = bytes(int(x, 16) for x in re.findall(r"0x([0-9A-Fa-f]{2})\b", output))
    words = [int.from_bytes(data[i:i + 4], "little") for i in range(0, len(data), 4)]
    assert words == reference["rx"], f"{len(words)} answers, first difference at {first_difference(words, reference['rx'])}"
    assert len(words) > 50


def trace_should_match(reference, name, trace_file):
    states = []
    with open(trace_file) as f:
        for line in f:
            _, _, levels, enables = line.split()
            levels, enables = int(levels, 16), int(enables, 16)
            bit = lambda value, pin: str(value >> pin & 1)
            third = bit(levels, TDI) if name == "jtag" else bit(enables, DATA)
            states.append(bit(levels, CLOCK) + bit(levels, DATA) + third)
    expected = reference["trace"]
    at = first_difference(states, expected)
    assert at is None, f"pin state {at}: {states[at:at + 5]} instead of {expected[at:at + 5]}"
    return len(states)


def first_difference(a, b):
    for i, (x, y) in enumerate(zip(a, b)):
        if x != y:
            return i
    return None if len(a) == len(b) else min(len(a), len(b))

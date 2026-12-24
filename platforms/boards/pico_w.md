# Raspberry Pi Pico W in Renode

An emulated Pico W (RP2040) for developing the firmware of the egs debug probe (`~/projects/embedded_gdb_server`) without hardware.
The firmware runs as released: from the chip's real boot ROM, out of a 2 MB flash image. The plan and what is still missing:
`pico_w_emulation_plan.md`.

## Quick start

```bash
export DOTNET_ROOT=$HOME/.dotnet PATH=$HOME/.dotnet:$PATH
tools/pico_w/fetch_bootrom.sh                     # once: boot ROM into output/pico_w/
tools/pico_w/build_firmware.sh                    # egs-boot, egs-probe, ex01, ex02 into output/pico_w/*.elf
tools/pico_w/run.sh output/pico_w/egs-probe.elf   # start it and show its log; Ctrl-C ends it

tools/pico_w/run_tests.sh                         # all tests; or name some suites
```

The log is what the firmware writes to RTT, taken out of RAM by the model `rtt` and decoded with `defmt-print`.

## Developing firmware

`run.sh` can be cargo's runner. Then `cargo run --release` in `embedded_gdb_server` builds a program and starts it here instead of on a
board, with nothing changed there:

```bash
export CARGO_TARGET_THUMBV6M_NONE_EABI_RUNNER=~/projects/renode-pico-w/tools/pico_w/run.sh
cd ~/projects/embedded_gdb_server/bin/egs-probe && cargo run --release
```

It puts the bootloader in front of a program that is linked behind it. Options (`run.sh --help`): `--flash IMAGE` keeps the flash from
one run to the next, `--serial ID`, `--board NAME`, `--for SECONDS`, `-e COMMAND` for the monitor, `--renode-log`.

**Settings** (name, network, hub, allowed hosts) are set over USB on a real probe. Here they go into the flash image, written by a tool that
uses the firmware's own `egs-settings` crate:

```bash
output/pico_w/egs-make-settings -o /tmp/settings.bin --name sim-1 --hub auto     # --help for all
tools/pico_w/make_flash.py -o /tmp/pico.bin output/pico_w/egs-boot.elf output/pico_w/egs-probe.elf /tmp/settings.bin@0x1FF000
tools/pico_w/run.sh --flash /tmp/pico.bin output/pico_w/egs-probe.elf
```

**Wi-Fi:** the chip knows the networks that are added in the monitor. The probe needs one of them in its settings:

```bash
output/pico_w/egs-make-settings -o /tmp/settings.bin --name sim-1 --ssid lab --password secret123
tools/pico_w/make_flash.py -o /tmp/pico.bin output/pico_w/egs-boot.elf output/pico_w/egs-probe.elf /tmp/settings.bin@0x1FF000
tools/pico_w/run.sh --flash /tmp/pico.bin -e 'wifi AddAccessPoint "lab" "secret123"' output/pico_w/egs-probe.elf
```

It joins, and its Ethernet frames go to whatever `wifi` is connected to in Renode; by itself that is nothing. `wifi CaptureTo @file.pcap`
records them for Wireshark. `wifi InRange false` takes all networks away, `wifi Hung true` stops the chip's firmware, `wifi Rssi -80` sets
the signal strength, `wifi MAC "02:e6:05:00:00:01"` the address (before the start). `led State` is the LED.

**A target on the SWD pins:** `run.sh --board dummy_target`. It has memory and the identification registers of a SAMD51P19A, but no
processor. `sysbus.swd InjectWait 3` and `sysbus.swd InjectFault 1` make it answer the next accesses with WAIT or a bus error; `Accepted`,
`Waits`, `Faults`, `ProtocolErrors` and `LineResets` count.

**Restarts:** `machine Reset` is the RUN pin. The flash and the RAM keep their contents, and with the RAM the probe's log. To hang core 1 as
the firmware's test hook does: `sysbus WriteByte` 1 to the address of `EGS_HANG_CORE1` (`sysbus GetSymbolAddress`).

**GDB:** `run.sh --gdb FIRMWARE.elf` waits at the reset vector. In a second terminal:

```bash
gdb-multiarch output/pico_w/egs-probe.elf -ex 'target remote 127.0.0.1:3333'
```

Each core is a thread. Use `hbreak` for code in flash. GDB complains about addresses in the boot ROM (`not in symtab`); that is harmless.
The server listens on 127.0.0.1 only (`machine StartLocalGdbServer`); Renode's own `StartGdbServer` would listen on all interfaces.

**Without `run.sh`:** make an image with `make_flash.py` and include `scripts/single-node/pico_w.resc`, as `run.sh` and the tests do.

## Files

| File | Purpose |
|---|---|
| `platforms/cpus/rp2040.repl` | the chip |
| `platforms/boards/pico_w.repl` | the board |
| `platforms/boards/pico_w_dummy_target.repl` | the board with that target connected |
| `platforms/cpus/rp2040/RP2040_Base.cs` | base class: set/clear/xor aliases, narrow writes; stub for blocks that are not modelled |
| `platforms/cpus/rp2040/RP2040_Clocks.cs` | crystal, ring oscillator (random bits), PLLs, clock generators |
| `platforms/cpus/rp2040/RP2040_System.cs` | resets, power-on state machine, chip reset reason, watchdog, timer |
| `platforms/cpus/rp2040/RP2040_GPIO.cs` | pins, IO bank and pad registers |
| `platforms/cpus/rp2040/RP2040_SIO.cs` | GPIO for the cores, FIFOs between them, spinlocks, dividers |
| `platforms/cpus/rp2040/RP2040_Flash.cs` | flash interface with the W25Q16JV behind it |
| `platforms/cpus/rp2040/RP2040_UART.cs` | UARTs with real character times |
| `platforms/cpus/rp2040/RP2040_PIO.cs` | both PIO blocks: runs the real programs, instruction by instruction |
| `platforms/cpus/rp2040/RP2040_DMA.cs` | DMA controller |
| `platforms/cpus/rp2040/CYW43439.cs` | the Wi-Fi chip, as its driver sees it: bus, firmware commands, joining, Ethernet frames, LED |
| `platforms/cpus/rp2040/RP2040_SWDPort.cs` | SWD debug port and memory access port on GP2, GP3, GP6, and a target without a processor |
| `platforms/cpus/rp2040/RP2040_ShiftTester.cs` | for tests: the other end of a serial line |
| `platforms/cpus/rp2040/RP2040_RTT.cs` | reads the RTT log, as a debug probe does |
| `platforms/cpus/rp2040/LocalGdbServer.cs` | GDB server on 127.0.0.1 |
| `scripts/single-node/pico_w.resc` | starts the board from a flash image |
| `tools/pico_w/` | runner, boot ROM, firmware builds, flash images, tests |

The models were written for this board from the RP2040 datasheet, the SVD and `embassy-rp`.
[matgla/Renode_RP2040](https://github.com/matgla/Renode_RP2040) was read for comparison; no code was taken from it.

## Useful monitor commands

| Command | |
|---|---|
| `sysbus.gpio OnGPIO 5 true`, `sysbus.gpio Release 5` | drive a pin from outside, let go of it |
| `sysbus.gpio GetLevel 5` | level of a pin |
| `sysbus.uart1 WriteString "text"`, `sysbus.uart1 CreateFileBackend @file true` | be the target's UART: send, and record what comes |
| `sysbus.uart1 LineBaudRate 57600` | send at another rate than the UART expects; 0 = the same |
| `sysbus.pio1 TracePins @file 0xC` | record GP2 and GP3 after each PIO instruction that changes them |
| `sysbus.ssi UniqueId "E660000000000001"` | the flash's unique ID, which is the probe's serial number |
| `sysbus.ssi Timing false` | erase and program in no time |
| `sysbus.rosc Seed 1` | the same random numbers at each start |
| `sysbus.clocks System` | clk_sys in Hz |
| `sysbus LogPeripheralAccess sysbus.sio true` | trace a block |

## What differs from the chip

- **Time between the cores.** The cores run one after the other in slices of 100 us (`emulation SetGlobalQuantum`). What one core tells
  the other arrives in the next slice. While core 0 runs, the time it reads stands still at the start of the slice; core 1 sees
  it move on. So time never goes backwards between the cores, but a short busy wait on core 0 takes up to 100 us.
- Instructions take 1/125 us each, whatever they are. Waiting for the flash, bus conflicts and cache misses do not exist.
- Reading through the flash window works at any time, also while the flash is being erased. Code that wrongly runs from flash then
  crashes on the chip, not here.
- A block that is held in reset or has no clock can still be used.
- USB: the port is never connected. Its registers only store values.
- UART: the bits of received characters show on the pin when a core reads it, but cause no pin interrupts. The TX pin does not move.
- Wi-Fi: no radio, no encryption; Broadcom's firmware is loaded but not run. The model gives the events and answers that the Rust driver
  `cyw43` 0.7.0 expects; other drivers were not tried. How long joining takes is made up. No Bluetooth, no access point mode, and scans
  find nothing.
- PIO and DMA take no time: a state machine runs until it has to wait. What a program puts on the pins is right in every step and in its
  order, but not in its speed: SWCLK has no frequency here. A program that never waits is slowed down to its real speed.
- Only stored, not modelled: SPI, I2C, ADC, PWM, RTC. Each first access to a register is logged as
  `Not modelled: ...`.
- A pass means "ready for the bench", not "works on the chip".

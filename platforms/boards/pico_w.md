# Raspberry Pi Pico W in Renode

An emulated Pico W (RP2040) for developing the firmware of the egs debug probe (`~/projects/embedded_gdb_server`) without hardware.
The firmware runs as released: from the chip's real boot ROM, out of a 2 MB flash image. The plan and what is still missing:
`pico_w_emulation_plan.md`.

## Quick start

```bash
export DOTNET_ROOT=$HOME/.dotnet PATH=$HOME/.dotnet:$PATH
tools/pico_w/fetch_bootrom.sh                     # once: boot ROM into output/pico_w/
tools/pico_w/build_firmware.sh                    # egs-boot, egs-probe, ex01, ex02 into output/pico_w/*.elf
tools/pico_w/make_flash.py -o /tmp/pico.bin output/pico_w/egs-boot.elf output/pico_w/egs-probe.elf

./renode --disable-xwt --console --plain -e '$flash=@/tmp/pico.bin; $rttlog=@/tmp/pico.rtt; i @scripts/single-node/pico_w.resc; start'
defmt-print -e output/pico_w/egs-probe.elf < /tmp/pico.rtt

tools/pico_w/run_tests.sh                         # all tests; or name some suites
```

The log is what the firmware writes to RTT, taken out of RAM by the model `rtt`. `defmt-print` needs the ELF file that runs.

## Files

| File | Purpose |
|---|---|
| `platforms/cpus/rp2040.repl` | the chip |
| `platforms/boards/pico_w.repl` | the board |
| `platforms/cpus/rp2040/RP2040_Base.cs` | base class: set/clear/xor aliases, narrow writes; stub for blocks that are not modelled |
| `platforms/cpus/rp2040/RP2040_Clocks.cs` | crystal, ring oscillator (random bits), PLLs, clock generators |
| `platforms/cpus/rp2040/RP2040_System.cs` | resets, power-on state machine, chip reset reason, watchdog, timer |
| `platforms/cpus/rp2040/RP2040_GPIO.cs` | pins, IO bank and pad registers |
| `platforms/cpus/rp2040/RP2040_SIO.cs` | GPIO for the cores, FIFOs between them, spinlocks, dividers |
| `platforms/cpus/rp2040/RP2040_Flash.cs` | flash interface with the W25Q16JV behind it |
| `platforms/cpus/rp2040/RP2040_RTT.cs` | reads the RTT log, as a debug probe does |
| `scripts/single-node/pico_w.resc` | starts the board from a flash image |
| `tools/pico_w/` | boot ROM, firmware builds, flash images, tests |

The models were written for this board from the RP2040 datasheet, the SVD and `embassy-rp`.
[matgla/Renode_RP2040](https://github.com/matgla/Renode_RP2040) was read for comparison; no code was taken from it.

## Useful monitor commands

| Command | |
|---|---|
| `sysbus.gpio OnGPIO 5 true`, `sysbus.gpio Release 5` | drive a pin from outside, let go of it |
| `sysbus.gpio GetLevel 5` | level of a pin |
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
- Only stored, not modelled: UART, PIO, DMA, SPI, I2C, ADC, PWM, RTC. Each first access to a register is logged as
  `Not modelled: ...`.
- A pass means "ready for the bench", not "works on the chip".

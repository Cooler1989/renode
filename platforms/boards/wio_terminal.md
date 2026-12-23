# Wio Terminal in Renode

Runs an Arduino (Seeed SAMD core) or Embassy ELF for the Wio Terminal (ATSAMD51P19A).

| File | Purpose |
|---|---|
| `platforms/boards/wio_terminal.repl` | Board: core, SysTick, flash and NVMCTRL, PORT, LED, buttons, UARTs |
| `platforms/cpus/atsamd5x/SAMD5_NVMCTRL.cs` | Flash controller and flash array model, compiled when the platform is loaded |
| `platforms/cpus/atsamd5x/SAMD5_PORT.cs` | PORT group model (SAM D5x layout, PINCFG/PMUX/WRCONFIG) |
| `platforms/cpus/atsamd5x/SAMD5_EIC.cs` | External interrupt controller |
| `platforms/cpus/atsamd5x/SAMD5_TC.cs` | Timer/counter TC0-TC7 |
| `scripts/pydev/samd5-clocks.py` | Makes clock/oscillator status registers report ready, so clock init does not spin |
| `scripts/pydev/samd5-sercom-sink.py` | SPI/I2C SERCOMs: transfers complete at once, data is discarded |
| `scripts/single-node/wio_terminal.resc` | Loads the board and your ELF |
| `tests/platforms/wio_terminal.robot` | Smoke test: waits for a line on Serial1 |
| `tests/peripherals/SAMD5_NVMCTRL.robot` | Flash controller tests (listed in `tests/tests.yaml`) |
| `tests/peripherals/SAMD5_PORT.robot` | PORT tests (listed in `tests/tests.yaml`) |
| `tests/platforms/wio_terminal_rust*.robot` | rust_ot_wio firmware tests (need `tools/wio_terminal/build_rust_firmware.sh`) |
| `tools/wio_terminal/run_tests.sh` | Runs all of the above Wio Terminal tests |

## Build the firmware

- Arduino: `arduino-cli compile -b Seeeduino:samd:seeed_wio_terminal --output-dir out <sketch>` and use `out/<sketch>.ino.elf`.
- Embassy: use the `.elf` from `target/thumbv7em-none-eabihf/...`, linked with `FLASH ORIGIN = 0x4000` (the bootloader default).
  If the image is linked at `0x0`, pass `$vtor=0x0` (and `--variable VECTOR_TABLE:0x0` for the test).

The ELF must print on **Serial1** (SERCOM2, 40-pin header), not `Serial`: USB is not modelled, so USB `Serial` output goes nowhere.
In Arduino use `Serial1.begin(115200)` and drop any `while (!Serial)`. For Embassy, use a SERCOM2 UART instead of RTT/defmt-rtt.

## Run

From the repository root, with Renode built (`./build.sh`) or installed:

```
./renode -e '$bin=@/abs/path/app.elf; i @scripts/single-node/wio_terminal.resc; start'
```

Serial1 output opens in a UART window. Use `$vtor=0x0;` before `i` for an image linked at `0x0`.

Useful monitor commands:

- `machine StartGdbServer 3333`, then `arm-none-eabi-gdb app.elf -ex "target remote :3333"`
- `sysbus.gpioC.button_a Press` / `Release`, also `button_b` and `button_c`
- 5-way switch: `sysbus.gpioD.switch_up`, `switch_left`, `switch_right`, `switch_down`, `switch_press` (same `Press` / `Release`)
- `sysbus.gpioA.user_led State` reads LED_BUILTIN (PA15)

## PORT

`SAMD5_PORT` replaces the upstream `SAMD21_GPIO`, whose register map is the SAM D21 one (no PMUX
at `0x30`) and which ignored `PMUXEN`/`PULLEN`.

- `IN` reports a pin when `PINCFG.INEN` **or** `PINCFG.PMUXEN` is set. The datasheet names only
  `INEN`; the `PMUXEN` case is an assumption taken from firmware that reads `IN` on EIC-muxed
  button pins and works on the board (rust_ot_wio `platform::buttons`).
- An input nothing is connected to reads its pull direction (`PULLEN` and `OUT`), so e.g. an
  unconnected pull-up input reads high. An output pin with `INEN` reads back `OUT`.
- `WRCONFIG` updates `PINCFG`/`PMUX`; 8/16-bit writes to it are ignored, it reads as zero.
- The GPIO outputs are the pad levels the chip drives: `OUT` for an output, the TC waveform output for a pin
  muxed to function E (GPIO inputs 32-63), the pull direction for an input with `PULLEN`, else low.
- `EVCTRL` and `CTRL.SAMPLING` are stored only. Other models can query a pin's function with
  `IsPeripheralFunction(pin, out function)`.

## EIC

`SAMD5_EIC` detects edges and levels on EXTINT0-15 and drives NVIC lines 12-27. Its event outputs
(GPIO outputs 16-31) go to the event system: with a level sense the output follows the condition,
with an edge sense it is a pulse.

- Pads are wired to lines in `wio_terminal.repl`; the PORT function is not checked. Lines in use: 3, 4, 5, 7,
  10 (5-way switch) and 11, 12 (buttons B and C). Button A (PC26) shares line 10 with PD20 and reaches only `PORT.IN`.
- Detection is immediate. Filter, debouncer and asynchronous mode are stored only, so glitches are not
  rejected. NMI is not modelled.

## TC

`SAMD5_TC` models TC0-TC7 in 8, 16 and 32-bit mode: prescaler, up/down counting, one-shot, compare with
double buffering, NFRQ/MFRQ/NPWM/MPWM outputs with `DRVCTRL` inversion, capture on the `WO[x]` pads and on
the event input (time stamp, PPW, PWP, PW). The clock is a constructor parameter (120 MHz), GCLK settings are ignored.
The decisions taken where the datasheet is ambiguous are listed at the top of the file; the important ones:

- `STOP` drives both outputs low regardless of `INVENx`. This was measured on the board by `rust_ot_wio`.
- `SYNCBUSY.CCx` stays set, and writes to `CCx`/`CCBUFx` are dropped with a warning, while `CCBUFVx` is set.
- A capture while `MCx` is still set is lost and sets `ERR`.

Not modelled: counting events, minimum/maximum capture, event outputs, the client half of a 32-bit pair.
In the board description TC2 drives PA16/PA17 and TC4 drives PB08/PB09.

## Flash

The 512 KiB flash at `0x0` is programmed through the NVMCTRL at `0x41004000` (512-byte pages, 16-byte quadwords, 8 KiB erase blocks).
It starts erased (`0xFF`) and keeps its contents across `machine Reset`; the controller registers and the page buffer are reset.

- Supported commands: `EB`, `WP`, `WQW`, `PBC`, `LR`, `UR`, `SBPDIS`, `CBPDIS`, `SWRST`, plus the `CTRLA.WMODE` automatic writes. Programming only clears bits, so erase a block before rewriting it.
- CPU writes to the flash address range, including `sysbus WriteDoubleWord` from the monitor, only fill the page buffer. `LoadELF` and `LoadBinary` write the cells directly.
- The fuse values are constructor parameters of `nvmctrl` in `wio_terminal.repl`: `bootProtection` (`BOOTPROT`, default `0xF` = no protected bootloader) and `regionLocks` (default all regions unlocked).
- Code runs from the flash array as I/O memory, which is slower than RAM, and translated code is not invalidated when firmware reprograms code that it is executing.
- Not modelled and reported with `PROGE` and `DONE` plus a warning in the log: `EP`, SmartEEPROM (`PARAM.SEE` is 0), the auxiliary/user pages, bank swap, power reduction, security bit, chip erase lock and ECC. Commands take no time.

## Test

```
./renode-test tests/platforms/wio_terminal.robot \
    --variable ELF:/abs/path/app.elf --variable EXPECTED_LINE:"Hello"
```

`renode-test` needs the packages from `tests/requirements.txt`. In this checkout they are in
`.venv` (git-ignored): `PATH=$PWD/.venv/bin:$PATH ./renode-test ...`.

### rust_ot_wio firmware

`tools/wio_terminal/build_rust_firmware.sh [variant...]` builds the firmware in
`~/projects/rusty_boiler/rust_ot_wio` (override with `RUST_OT_WIO`) and copies
each ELF to `output/wio_terminal/<variant>.elf`. Variants: `sim`
(`boiler_controller --features boiler-simulation,log-uart`), `sim_polling` (+
`buttons-polling`), `hw` (`log-uart`, real OpenTherm bus), `proxy_sim`, `proxy`.

```
tools/wio_terminal/build_rust_firmware.sh
tools/wio_terminal/run_tests.sh
```

Headless run without UART windows (Serial1 goes to a file):

```
./renode --disable-xwt --console --plain -e '$bin=@/abs/app.elf; $vtor=0x0; $uartlog=@/tmp/uart.log; i @scripts/single-node/wio_terminal_headless.resc; start'
```

The plan for extending the platform is in `wio_terminal_emulation_plan.md`.

The test is not listed in `tests/tests.yaml` because it needs your ELF. The flash controller tests need no firmware:

```
./renode-test tests/peripherals/SAMD5_NVMCTRL.robot
```

## Not modelled

- USB: `Serial` is silent and `while (!Serial)` hangs.
- ADC: `analogRead()` waits forever.
- TCC/RTC: they do not count. `analogWrite()` on a TCC pin does nothing.
- LCD, accelerometer, microSD, QSPI flash, RTL8720D Wi-Fi/BLE: the SPI/I2C transfers succeed but reads return 0 and nothing is displayed.

## If it hangs at boot

Pause, then read the PC and see which register it polls:

```
pause
cpu0 PC
sysbus LogAllPeripheralsAccess true
```

Map the register address to a block (clock registers live in `samd5-clocks.py`) and extend the matching `preset(...)` line.

# Wio Terminal in Renode — implementation plan

Goal: extend the Wio Terminal platform in this Renode checkout until the two firmwares
run **unmodified**:

- `~/projects/rusty_boiler_workspace/rust_ot_wio` (Rust/Embassy, main project), and
- `~/projects/wio-viessmann-open-therm` (C++/Arduino/FreeRTOS, production firmware).

Running both completely "as is" needs an RTL8720 Wi-Fi coprocessor model and a USB device
model. Those are the last two milestones and may never be finished. Every milestone before
them is useful by itself and has a firmware build or a `rust_ot_wio` example that tests it
alone.

Milestones are ordered from easiest to hardest. Each one says how the feature is
**stubbed until it exists**, so later milestones are never blocked by earlier ones being
imperfect.

**Status 2026-12-24:** M0 to M11 are done, M12 is done for the Rust firmware, M13 is skipped for now. Where the implementation differs from the text below:

- The models are connected by GPIO lines in `wio_terminal.repl` (EIC event -> EVSYS -> TC, requests -> DMAC), not by C# events.
- M2 uses `SAMD5_Stub.cs` instead of a Python register file.
- The firmware has a second OpenTherm driver since this plan was written (`ot-mfrq`, period/pulse-width capture). M8 to M11
  cover both. The emulated boiler and thermostat replace the loopback of M11.1; the loopback examples were not run.
- The receive queue of the USART is unlimited by default, the hardware's two characters are an option.
- The older Rust driver waits 20 s for an answer, so the missing-answer test runs with `ot-mfrq` only.
- Section 2 describes the state before this work.

**M12 step 3 (sockets), decided 2026-12-24:** the owner chose an MQTT broker in Docker on the development machine. The lwIP calls that
`rust_ot_wio` (`src/platform/network.rs`) uses, `Socket`, `Setsockopt`, `Fcntl`, `Bind`, `Connect`, `Send`, `Recv`, `Sendto`,
`Recvfrom`, `Close`, are sockets of the host on 127.0.0.1 only. Every destination is mapped there, so the emulated firmware
cannot reach the real broker or Home Assistant. This differs from the unrestricted bridge described in M12 below.

**M13 (USB):** skipped on 2026-12-24, planned on 2026-12-25 together with the egs probe's USB: `wio_terminal_usb_plan.md`, which replaces
the text of M13 below and says what is done.

---

## 1. Rules for every step

1. Read `CLAUDE.md` and `platforms/boards/wio_terminal.md` in this repo first. Do **one
   milestone step per session and one commit per step**.
2. Change only Wio Terminal files: `platforms/boards/wio_terminal*.repl`,
   `platforms/boards/wio_terminal*.md`, `platforms/cpus/atsamd5x/*`, `scripts/pydev/samd5-*`,
   `scripts/single-node/wio_terminal*.resc`, `tests/platforms/wio_terminal*.robot`,
   `tests/peripherals/SAMD5_*.robot`. Do not edit upstream Renode sources under `src/`.
   If an upstream model is almost right, **copy it** into `platforms/cpus/atsamd5x/` under
   a new class name and change the copy.
3. New C# models are loaded the way `SAMD5_NVMCTRL.cs` is: a `preinit: include @platforms/cpus/atsamd5x/<File>.cs`
   block in the `.repl`. No `./build.sh` is needed. Use `SAMD5_NVMCTRL.cs` and
   `tests/peripherals/SAMD5_NVMCTRL.robot` as the style template for model and test.
4. Register behaviour comes from the datasheet in
   `~/projects/opentherm_project_spec/samd5x_datasheet/`. Start at
   `INDEX.md`, look registers up in `REGISTER_INDEX.md`, read only the line range given
   there. **Do not guess register layouts.** Board wiring is in
   `../opentherm_project_spec/wio_terminal_board/`.
5. Do not modify the firmware repos to make them run. If a firmware change looks
   necessary, stop and report it. Building the firmware (writing to its `target/` or
   `.pio/`) is allowed. Never flash or touch real hardware for this work.
6. Firmware manifests contain access tokens in URLs. Never print or copy lines from any
   `Cargo.toml` that contain a URL. The C++ repo has `include/*.local.hpp` secrets: never
   print them.
7. Implement only the registers and modes listed in the step. For everything else in the
   block, log a warning once and return 0. Never throw from a register access.
8. Every step ends with: (a) its own robot test passing, (b) the **regression set**
   (section 3) still passing. If a "Done when" check fails for a reason you cannot explain,
   stop and report. Do not weaken the check.
9. Do not claim behaviour matches real hardware. The reference is the datasheet text. Where
   this plan says **VERIFY**, the statement was not checked; check it before relying on it.
10. Peripheral access logging of the whole bus (`sysbus LogAllPeripheralsAccess true`)
    writes millions of lines per emulated second. Send it to a file, run at most 1–3
    emulated seconds, delete the file afterwards.

---

## 2. Where things stand (measured 2026-11-14)

Run from `~/projects/renode`. Headless invocation used for all measurements:

```bash
./renode --disable-xwt --console --plain /abs/path/script.resc
```

with a script like:

```
mach create "wio"
machine LoadPlatformDescription @platforms/boards/wio_terminal.repl
sysbus LoadELF @/abs/path/firmware.elf
cpu0 VectorTableOffset 0x0
sercom2 CreateFileBackend @/abs/path/uart.log true
logLevel 3
emulation RunFor "8"
quit
```

Both firmwares' development images are linked at `0x0` (`VectorTableOffset 0x0`). The C++
production image is linked at `0x10000` behind a custom bootloader that is out of scope.

### Rust: `cargo build --bin boiler_controller --features boiler-simulation,log-uart`

- Boots, prints `Boiler controller started (boiler: SIM).` on SERCOM2, the simulated boiler
  and controller loop run, time advances correctly (SysTick, `rtic-monotonics`).
- **Bug 1:** the joystick reads as permanently pressed (log fills with
  `HEAT cmd: AdjustSetpoint(...) from LocalUi`). Cause: the HAL configures the joystick
  pins with `WRCONFIG = 0x5005xxxx` (`PMUXEN | PULLEN`, **no `INEN`**) and reads `PORT.IN`.
  `SAMD21_GPIO` gates `IN` on `INEN` only and ignores `PMUXEN`/`PULLEN`. Fixed in M1.
- Unmapped blocks touched: EIC `0x40002800`, DMAC `0x4100A000`. Nothing else, because the
  simulated bus never touches TC4.
- `sercom2` logs `Unhandled write to offset 0x29..0x2B` for every byte (32-bit write to
  `DATA`). Harmless noise, fixed in M3.

### C++: `.pio/build/wio_jtag_debug/firmware.elf` (existing build, not rebuilt)

- Runs start-up code, then ends in `errorBlink()` (`Seeed Arduino FreeRTOS/src/error_hooks.cpp`)
  within 3 emulated seconds. `errorBlink` is called from `assertBlink`, the three fault
  handlers, `vApplicationMallocFailedHook` and `vApplicationStackOverflowHook`. Which one
  fires is **not known**; finding out is step M2.3.
- Unmapped blocks touched before that: calibration area `0x00800080`, WDT `0x40002000`,
  USB `0x41000000`, DSU `0x41002000`, AC `0x42002000`, ADC0 `0x43001C00`,
  ADC1 `0x43002000`, DAC `0x43002400`.
- All its logs go to USB CDC (`SERIAL` = `SerialUSB`), so nothing is visible on any UART.

### What each firmware needs

| Block | Rust `boiler_controller` | Rust `ot_proxy` | C++ firmware |
|---|---|---|---|
| SysTick, NVMCTRL, clocks | yes (works) | yes | yes (FreeRTOS tick) |
| PORT | yes | yes | yes |
| SERCOM2 UART (header) | log sink (`log-uart`) | log sink | unused (logs on USB) |
| SERCOM7 SPI + ILI9341 LCD | yes | yes | yes (`TFT_eSPI`) |
| SERCOM6 SPI + SD card | `log-sdcard` only | – | SD images (`RawImage.h`) |
| EIC | buttons (unless `buttons-polling`) | thermostat RX + buttons | **VERIFY** |
| TC4 + DMAC | boiler bus (unless `boiler-simulation`) | boiler bus | boiler bus (TC + `Adafruit_ZeroDMA`) |
| TC2 + EIC + EVSYS + DMAC | – | thermostat bus (unless `thermostat-simulation`) | – |
| SERCOM3 UART | – | – | thermostat input (PA16/PA17) |
| WDT, RSTC, DSU | – | – | yes (supervisor, reset cause, `STATUSB.PROT`) |
| Wi-Fi coprocessor | **SERCOM0** UART (PB24/PC24), `network-wifi` | – | **SERCOM1** UART (`Serial2`, PC22/PC23), `*_wifi` envs |
| USB device | – | – | all logging |

Note the two firmwares talk to the RTL8720 over **different SERCOMs**.

---

## 3. Regression set and harness (do this first: M0)

**M0.1** Add `scripts/single-node/wio_terminal_headless.resc`: same as
`wio_terminal.resc` but without `showAnalyzer`, taking `$bin`, `$vtor`, and writing SERCOM2
to `$uartlog` with `CreateFileBackend`.

**M0.2** Add `tests/platforms/wio_terminal_rust.robot` with variable `ELF` and these cases
(use `Create Terminal Tester  sysbus.sercom2`, `Wait For Line On Uart`):

1. *boots*: waits for `Boiler controller started (boiler: SIM).`
2. *controller talks to simulated boiler*: waits for `HEAT ctrl: CH setpoint sent`.
3. *no phantom input* (expected to **fail** until M1; tag it `skipped` with a comment
   until then): within 3 s no line containing `from LocalUi`
   (`Should Not Be On Uart`-style keyword with timeout; **VERIFY** the exact keyword name in
   `tests/` of this checkout, e.g. grep for `Should Not Be On Uart`).

**M0.3** Document the build commands in `wio_terminal.md`:

```bash
cd ~/projects/rusty_boiler_workspace/rust_ot_wio
cargo build --bin boiler_controller --features boiler-simulation,log-uart
# ELF: target/thumbv7em-none-eabihf/debug/boiler_controller
```

The **regression set** from now on is:

```bash
./renode-test tests/peripherals/SAMD5_NVMCTRL.robot
./renode-test tests/platforms/wio_terminal_rust.robot --variable ELF:<abs path of the ELF above>
```

plus every `tests/peripherals/SAMD5_*.robot` added by later milestones.

Done when: both commands pass (case 3 skipped).

---

## 4. Milestones

Legend for each milestone: **Stub until done** = what the platform does today or after
M2, and which firmware build avoids the feature meanwhile.

### M1 — PORT: pin configuration and `IN` (easy)

Problem: bug 1 in section 2.

- New file `platforms/cpus/atsamd5x/SAMD5_PORT.cs`: copy of upstream
  `src/Infrastructure/src/Emulator/Peripherals/Peripherals/GPIOPort/SAMD21_GPIO.cs`,
  class `SAMD5_PORT`. Datasheet: `ch32-port-*-registers.md`.
- Changes: store `PMUXEN`, `PULLEN`, `DRVSTR` per pin (`PINCFGn`) and `PMUXn`; apply them
  also from `WRCONFIG` (`WRPINCFG`, `WRPMUX`, `HWSEL`, `PINMASK`, `PMUX`, and the
  `PMUXEN`/`INEN`/`PULLEN` bits). `IN` bit = external pin level when `INEN` **or**
  `PMUXEN` is set. Read back what was written.
- Expose `PMUXEN`/`PMUX` per pin through a public method
  (`bool IsMuxed(int pin, out int function)`); TC and SERCOM models use it later.
- An input with `PULLEN` and nothing connected reads the `OUT` bit (pull direction);
  a connected `Button` keeps driving the level.
- Switch the four `gpioX` entries in `wio_terminal.repl` to `GPIOPort.SAMD5_PORT`.

Stub until done: build the Rust firmware as is; phantom joystick events are the only
effect. Buttons A/B/C already work.

Test: `tests/peripherals/SAMD5_PORT.robot` (no firmware): write `WRCONFIG` with
`PMUXEN|PULLEN`, set the pin from the monitor, read `IN`. Then un-skip regression case 3
and add: `sysbus.gpioD.switch_up Press` → a line containing `AdjustSetpoint(Ch, 1)`.

Done when: regression set passes including case 3.

### M2 — Register-file stubs for every unmodelled block (easy)

Purpose: no "non existing peripheral" warnings, no hang on a sync-busy or ready bit, and a
defined place to grow each real model from.

**M2.1** Add `scripts/pydev/samd5-regfile.py`: generic version of
`samd5-sercom-sink.py` (bytes are stored and read back; a `fixed` table of preset bytes).
One Python peripheral per block in `wio_terminal.repl`, each with its own small preset
script or a shared one keyed by a constructor value. Blocks and presets (take addresses
and offsets from `INDEX.md` section 2 and the `-registers.md` files, **VERIFY** each):

| Block | Preset beyond "read back what was written" |
|---|---|
| PM `0x40000400` | none |
| RSTC `0x40000C00` | `RCAUSE` = `POR` |
| WDT `0x40002000` | `SYNCBUSY` = 0 |
| RTC `0x40002400` | `SYNCBUSY` = 0, `CTRLA.SWRST` self-clears |
| EIC `0x40002800` | `SYNCBUSY` = 0, `CTRLA.SWRST` self-clears |
| TC0..TC7 | `SYNCBUSY` = 0, `CTRLA.SWRST` self-clears, `STATUS` reset value |
| TCC0..TCC4 | same |
| USB `0x41000000` | `SYNCBUSY` = 0, `CTRLA.SWRST` self-clears; never signals attach |
| DSU `0x41002000` | `STATUSB.PROT` = 0 |
| DMAC `0x4100A000` | `CTRL.SWRST` self-clears |
| EVSYS `0x4100E000` | `CTRLA.SWRST` self-clears, ready/busy status = ready |
| AC `0x42002000` | `SYNCBUSY` = 0, swrst self-clears |
| TRNG `0x42002800` | data-ready flag set |
| ADC0/ADC1 | `SYNCBUSY` = 0, `INTFLAG.RESRDY` = 1, `RESULT` = 0, swrst self-clears |
| DAC `0x43002400` | `SYNCBUSY` = 0, `STATUS` ready |
| QSPI `0x42003400` | none |

**M2.2** NVM read-only areas as `Memory.ArrayMemory`/`MappedMemory` filled with `0xFF`:
software calibration + serial number + user row region around `0x00800000`–`0x00806FFF`
(**VERIFY** the exact ranges in `ch09-memories.md`; the C++ core reads `0x00800080` and
`0x00800084`). Do not overlap the `flashArray` range.

**M2.3** Find out why the C++ firmware ends in `errorBlink`. Method: start the GDB server
(`machine StartGdbServer 3333`), break on `errorBlink`, print the backtrace. Tools:
`~/.platformio/packages/toolchain-gccarmnoneeabi*/bin/arm-none-eabi-gdb`. Report the
caller and the peripheral access right before it. Fix it only if the fix is a preset in an
M2 stub; otherwise report and stop. Warning: a monitor `cpu0 AddHook` that calls
`self.Pause()` inside `emulation RunFor` hung Renode during the survey — use GDB.

**M2.4** See the C++ logs without a USB model: add a CPU hook on the Arduino core's USB
serial write function that copies the buffer to the Renode log or a file. Find the symbol
with `arm-none-eabi-nm -C firmware.elf | grep -i "Serial_::write"` (**VERIFY** the name),
read `R1` = pointer and `R2` = length (AAPCS, `this` in `R0`), read the bytes with
`self.Bus.ReadBytes`. Put it in `scripts/single-node/wio_terminal_cpp.resc`. This is a
debugging aid, not a model, and must be labelled so.

Stub until done: n/a (this milestone *is* the stub layer).

Test: `tests/platforms/wio_terminal_cpp.robot`: the C++ ELF runs 5 emulated seconds, the
log contains no `non existing peripheral`, and (after M2.3/M2.4) the firmware's start-up
banner appears in the hook output.

Done when: regression set passes; Rust run has no `non existing peripheral` line; the
M2.3 report is written into `wio_terminal.md` under a "C++ firmware status" heading.

### M3 — SERCOM USART: four interrupt lines, RX, 32-bit `DATA` (easy–medium)

- New `platforms/cpus/atsamd5x/SAMD5_SERCOM_USART.cs`, copied from upstream
  `UART/SAMD5_UART.cs`. Datasheet: `ch34-sercom-usart-registers.md`; interrupt line
  numbering in `ch10` table 10-1.
- SAM D5x has four NVIC lines per SERCOM: `n_0` = DRE, `n_1` = TXC, `n_2` = RXC,
  `n_3` = everything else. Expose four GPIO outputs and connect e.g.
  `sercom2: ... 0 -> nvic@54; 1 -> nvic@55; 2 -> nvic@56; 3 -> nvic@57` (base numbers:
  SERCOM0 46, 1 50, 2 54, 3 58, 4 62, 5 66, 6 70, 7 74 — **VERIFY** in `ch10`).
- Accept byte, word and double-word access to `DATA` (offset `0x28`).
- RX path: byte from the Renode UART side sets `RXC`, raises line 2; reading `DATA`
  clears it. Keep a small FIFO (the real one is 2 deep; overflow sets `STATUS.BUFOVF`).
- Use it for `sercom1`, `sercom2`; keep the others as sinks for now.

Stub until done: upstream `SAMD5_UART` on one IRQ line. Works for polled TX (Rust
`log-uart`). Interrupt-driven RX does not work.

Test: `tests/peripherals/SAMD5_SERCOM_USART.robot` without firmware (write `DATA`, check
terminal tester; `WriteChar` from the tester, check `INTFLAG.RXC` and `DATA`). Firmware
test: Rust `--example uart_opentherm_forwarder` (**VERIFY** it builds and which SERCOM and
log sink it uses before writing the test).

Done when: regression set passes and the Rust UART log has no `Unhandled write` warnings.

### M4 — WDT and RSTC (easy–medium, C++ only)

- `SAMD5_WDT.cs` + `SAMD5_RSTC.cs`. Datasheet `ch20`, `ch16`.
- WDT: `CTRLA.ENABLE`, `CONFIG.PER`, `CLEAR` (key `0xA5`), `SYNCBUSY` = 0. Period counted
  from the 1.024 kHz clock with a `LimitTimer`. On expiry: set `RCAUSE.WDT` in the RSTC
  model, then `machine.RequestReset()`. Wrong `CLEAR` key = immediate reset. Window mode
  and early warning: not modelled, warn.
- RSTC: `RCAUSE` = `POR` after machine creation, = `WDT`/`SYST` after those resets. It
  must survive `machine Reset` (same technique as flash contents in `SAMD5_NVMCTRL.cs`).
- SRAM must also survive a WDT reset (the C++ firmware keeps a watchdog record in a
  no-init section). **VERIFY** whether `Memory.MappedMemory` is cleared on
  `machine Reset` in this Renode version; if it is, report instead of working around.

Stub until done: M2 regfile, `RCAUSE` = POR, watchdog never fires.

Test: robot without firmware: enable, do not clear, expect reset and `RCAUSE.WDT`; clear
periodically, expect no reset.

### M5 — EIC (medium)

- `SAMD5_EIC.cs`. Datasheet `ch23`. Implements `IGPIOReceiver` with 16 inputs (EXTINT
  0..15) and 16 IRQ outputs to `nvic@12..27` (**VERIFY** numbering in `ch10`).
- Registers: `CTRLA` (`ENABLE`, `SWRST`, `CKSEL`), `SYNCBUSY` = 0, `CONFIG0/1` (`SENSEn`:
  none/rise/fall/both/high/low; `FILTENn` accepted and ignored), `INTENSET`, `INTENCLR`,
  `INTFLAG` (write-one-to-clear), `EVCTRL`, `ASYNCH`, `PINSTATE`, `DEBOUNCEN` (stored
  only). Level senses re-assert while the level holds.
- Edges are only detected while `CTRLA.ENABLE` = 1.
- Add a C# event `Action<int> EventGenerated` fired on a detected edge when the matching
  `EVCTRL` bit is set. EVSYS (M10) subscribes to it.
- Wiring in `wio_terminal.repl`: each pin that has an EXTINT function drives both its
  PORT input and the EIC line, e.g. `-> gpioC@27 | eic@11` (the `a | b` multi-destination
  syntax is used in `platforms/cpus/zynqmp.repl`). Button lines used by the Rust firmware:
  PD08→3, PD09→4, PD10→5, PD12→7, PD20→10, PC27→11, PC28→12 (PC26 shares 10 and is
  polled). Thermostat RX: PA16→0 (old driver), PA17→1 and PB09→9 (driver v2, see
  `rust_ot_wio/doc/ot_driver_v2_plan.md` §2.1). A stricter model would route by
  `PMUXEN`/`PMUX` = function A from `SAMD5_PORT`; do the fixed wiring first.

Stub until done: M2 regfile. Rust: build with `--features buttons-polling` (default
builds already work because the firmware reads `PORT.IN` after wake-ups it never gets:
with the stub, non-polled buttons simply never respond). `ot_proxy`: add
`thermostat-simulation`.

Test: robot without firmware (configure both-edge sense, press a button, check `INTFLAG`
and the NVIC line). Firmware: regression build **without** `buttons-polling`:
`switch_up Press` → `AdjustSetpoint(Ch, 1)`; and `--example button_events` (**VERIFY**
its log sink).

### M6 — SERCOM SPI master and the ILI9341 display (medium)

**M6.1** `SAMD5_SERCOM_SPI.cs`: SPI master only. Datasheet `ch35`. Implements
`SimpleContainer<ISPIPeripheral>` like other Renode SPI controllers (look at upstream
`SPI/SAM_SPI.cs` for the container pattern). Registers: `CTRLA` (`MODE` = 3 master,
`ENABLE`, `SWRST`, `DOPO`/`DIPO`/`CPOL`/`CPHA`/`DORD` stored), `CTRLB` (`RXEN`, `CHSIZE`),
`BAUD`, `INTFLAG`/`INTENSET`/`INTENCLR` (`DRE`, `TXC`, `RXC`), `SYNCBUSY` = 0, `DATA`.
A write to `DATA` calls `Transmit(byte)` on the selected child at once, stores the reply,
sets `RXC` and `TXC`. `DRE` is always 1. Four IRQ lines as in M3. Chip select is a plain
PORT pin in both firmwares: the child is selected by a GPIO input on the model
(`IGPIOReceiver`, active low), wired from the PORT pin in the `.repl`; `FinishTransmission()`
on the rising edge.

**M6.2** `ILI9341.cs`: copy upstream `Video/ST7789.cs` (an SPI `AutoRepaintingVideo`),
class `ILI9341`, 320×240 (`wio_terminal_board/03-*.md` for orientation). Commands needed:
`SWRESET 0x01`, `SLPOUT 0x11`, `DISPON 0x29`, `CASET 0x2A`, `PASET 0x2B`, `RAMWR 0x2C`,
`MADCTL 0x36`, `COLMOD 0x3A` (RGB565); all other commands: consume parameters, ignore.
Pins: `lcd_dc` PC06 (data/command GPIO input on the model), `lcd_cs` PB21, `lcd_reset`
PC07, `lcd_backlight` PC05 (attach a `Miscellaneous.LED` so tests can read it),
SERCOM7 on PB18/PB19/PB20.
The C++ firmware uses `TFT_eSPI`; it may send extra vendor init commands and may read the
panel ID. Unknown reads return 0.

Stub until done: `samd5-sercom-sink.py` on `sercom7` (today's state): every transfer
succeeds, nothing is shown. Both firmwares already get past display init this way.

Test: robot without firmware for the SPI model (loop a byte through a dummy child).
Display: Rust regression ELF; after 3 s take a frame with the video backend
(**VERIFY** the frame-buffer tester keywords in this checkout: grep `tests/` for
`FrameBufferTester`) and check it is not all black. Examples for manual checks:
`--example boiler_ui`, `--example basic_ratatui --features ui-mousefood`.

Performance note: the firmware pushes whole frames byte by byte. If emulation becomes
much slower than real time, report numbers; do not add shortcuts that skip SPI bytes.

### M7 — SD card on SERCOM6 (medium, small once M6.1 exists)

- Attach upstream `SD.SDCard` in SPI mode to the M6.1 model on `sercom6`
  (**VERIFY** the constructor parameters: look at how other `.repl` files attach
  `SD.SDCard` with `spiMode: true`). Image file path from a `$sdimage` variable; create
  images with `mkfs.vfat` on a file. Pins: `sd_cs` PC19, `sd_det` PD21 (card present =
  low, **VERIFY** polarity in `wio_terminal_board/03-*.md`), SERCOM6 on PC16/PC17/PC18.

Stub until done: sink on `sercom6`; card init fails in firmware. Rust: build without
`log-sdcard`. Check once that a failed init does not hang either firmware.

Test: Rust `--example sdcard` (**VERIFY** log sink), then
`boiler_controller --features boiler-simulation,log-uart,log-sdcard` and inspect
`BOILER0.LOG` in the image with `mtools`.

### M8 — TC timer/counter (hard)

`SAMD5_TC.cs`. Datasheet `ch48`. One class, instantiated for TC0..TC7 (addresses and IRQs
107..114 from `INDEX.md`; **VERIFY**). COUNT32 mode uses the next odd TC as slave: when
TC*n* is in COUNT32, ignore accesses to TC*n+1*. Do it in three steps, one commit each.

**M8.1 Counting and compare.** `CTRLA` (`SWRST`, `ENABLE`, `MODE` 8/16/32, `PRESCALER`,
`CAPTEN0/1`, `COPEN0/1`), `CTRLBSET/CLR` (`CMD` `RETRIGGER`/`STOP`/`READSYNC`, `DIR`,
`ONESHOT`), `SYNCBUSY` = 0, `COUNT`, `PER`/`PERBUF` (8-bit mode), `CC0/1`, `CCBUF0/1`
(buffer copied on overflow/update), `WAVE` (`NFRQ`, `MFRQ`, `NPWM`, `MPWM`), `INTFLAG`/
`INTENSET`/`INTENCLR` (`OVF`, `ERR`, `MC0`, `MC1`), `STATUS`, `DRVCTRL.INVEN0/1`.
Counter clock = constructor `frequency` (120 MHz, all TCs are on GCLK0 in both firmwares)
÷ prescaler. Implement with `LimitTimer`s like upstream `Timers/SAMD21_Timer.cs`, but
with the SAM D5x register layout. `COUNT` reads return the live value.

**M8.2 Waveform output.** A GPIO output per `WO[0]`/`WO[1]` that follows the datasheet's
waveform table for NPWM/MPWM/MFRQ, including `DRVCTRL.INVEN`. Connect in the `.repl` to a
named signal (M11 uses it); the old Rust driver transmits on TC4 `WO[1]` = PB09 and TC2
`WO[1]` = PA17, driver v2 on `WO[0]` = PB08 / PA16.

**M8.3 Capture.** Capture on `WO[n]` pin edges when `CAPTENn` (and `COPENn` selects the
pin instead of the event), edge chosen by `DRVCTRL.INVENn`; event input (`EVCTRL.TCEI`,
`EVACT`: implement `STAMP`, `PPW`, `PWP`, `RETRIGGER`; others warn) through a public
method `OnEvent()` called by EVSYS (M10). A capture stores `COUNT` into `CCn`, sets
`MCn`; a second capture before `CCn` is read sets `ERR`. Outputs for DMA (M9): C# events
`OverflowTrigger`, `MatchCaptureTrigger(int channel)`.

What the firmware does with it (read before starting):
`../rusty_boiler/atsamd_wio/hal/src/peripherals/pwm_waveform/d5x.rs`
(TX: COUNT8, prescaler 256, NPWM, DMA writes `CCBUF1` once per period) and
`.../timer_capture_waveform/d5x.rs` (RX: COUNT32, prescaler 1, `CAPTEN0`, `CC0` read by
DMA on each capture, `CC1` as moving inactivity timeout with `MC0`/`MC1` interrupts,
`READSYNC` before reading `COUNT`). C++: `lib/opentherm_samd51/src/openThermPort.cpp`.

Stub until done: M2 regfile. Rust: `--features boiler-simulation` (and
`thermostat-simulation` for `ot_proxy`): the firmware never touches TC. C++: its built-in
`BoilerSimulator` (**VERIFY** how it is selected; see that repo's README). Without those,
a bus transaction never completes and the firmware reports bus timeouts — it must not
hang or crash.

Test: `tests/peripherals/SAMD5_TC.robot` without firmware: (1) COUNT16 MFRQ, `CC0` = N,
expect `OVF` IRQ period; (2) COUNT8 NPWM, check `WO[1]` high/low times with a GPIO
tester or by sampling in virtual time; (3) COUNT32 capture: toggle the input from the
monitor at known virtual times, check `CC0` values. Firmware: Rust
`--example pwm_setup_playground` / `tx_raw_signal_analyzer` (**VERIFY** they build and
what they log).

### M9 — DMAC (hard)

`SAMD5_DMAC.cs`. Datasheet `ch22` (trigger source table at
`ch22-dmac-dma-controller-registers.md#L761-L919`). IRQs 31..35 (channels 0..3 have
their own line, 4+ share the last; **VERIFY**).

- Registers: `CTRL` (`DMAENABLE`, `SWRST`, `LVLENx`), `BASEADDR`, `WRBADDR`, `ACTIVE`,
  `BUSYCH`, `PENDCH`, `INTPEND`, `INTSTATUS`, `SWTRIGCTRL`, per channel `CHCTRLA`
  (`ENABLE`, `SWRST`, `TRIGSRC`, `TRIGACT` = BLOCK/BURST(BEAT)/TRANSACTION, `BURSTLEN`
  = single only), `CHCTRLB`, `CHPRILVL`, `CHINTENSET/CLR`, `CHINTFLAG`
  (`TERR`, `TCMPL`, `SUSP`), `CHSTATUS`.
- Descriptors (16 bytes: `BTCTRL`, `BTCNT`, `SRCADDR`, `DSTADDR`, `DESCADDR`) are read
  from guest memory at `BASEADDR + 16·channel`; the working copy is written back to
  `WRBADDR + 16·channel`. `SRCADDR`/`DSTADDR` point to the **end** of the block when the
  matching `SRCINC`/`DSTINC` is set — read the datasheet paragraph, this is the classic
  mistake. `BEATSIZE` 8/16/32, `STEPSEL`/`STEPSIZE`, linked descriptors (`DESCADDR` ≠ 0),
  `BLOCKACT`.
- Transfers use `sysbus` reads/writes, so writing `TC.CCBUF1` or reading `TC.CC0` goes
  through the TC model.
- Triggers: a public `Trigger(int trigsrc)` method. In the `.repl` /`init:` section or in
  the board C# glue, subscribe TC events to it with the right `TRIGSRC` numbers from the
  table. `SWTRIGCTRL` triggers too. One beat per trigger for `TRIGACT` = BURST, the whole
  block for BLOCK.
- Not modelled, warn: CRC, priorities/round-robin arbitration (serve lowest channel
  first), suspend/resume commands beyond setting flags.

Stub until done: M2 regfile; same firmware builds as M8.

Test: robot without firmware: descriptor in RAM copying 8 words RAM→RAM on software
trigger, check data, `TCMPL`, IRQ, write-back `BTCNT` = 0; then beat-per-trigger with
`Trigger()` called from the monitor.

### M10 — EVSYS (medium once M5 and M8 exist)

`SAMD5_EVSYS.cs`. Datasheet `ch31` (generator and user tables at
`ch31-evsys-event-system-registers.md#L446-L796`). Only what the firmware uses:
`CHANNELn` (`EVGEN`, `PATH`, `EDGSEL` stored), `USERm` (value = channel + 1), `SWEVT`,
status registers = ready. Routing: `eic.EventGenerated(line)` → generator
`EIC_EXTINT_line` → every user whose `USERm` selects a channel with that generator →
`tc.OnEvent()`. The Rust firmware uses generator 18 (`EIC_EXTINT_0`) → user 46
(`TC2_EVU`), asynchronous path (`rust_ot_wio/src/platform/eic.rs`). Generators other
than EIC EXTINT 0..15 and users other than TC0..7 `EVU`: warn.

Stub until done: M2 regfile; `ot_proxy --features thermostat-simulation`.

Test: robot without firmware: program EIC + EVSYS + TC capture by register writes, toggle
the pin, check `TC.CC0`.

### M11 — OpenTherm bus end to end (hard: integration of M5, M8, M9, M10)

**M11.1 Loopback.** `platforms/boards/wio_terminal_ot_loopback.repl` =
`using "./wio_terminal.repl"` plus a wire from the TX signal to the RX pin (PB09→PB08 for
the old driver). Run Rust `--example hardware_loopback`, then
`hardware_loopback_driver_test`, then `hardware_loopback_event_test` (**VERIFY** each
builds, its wiring comment and its log sink first). Expect the frame that was sent to be
decoded.

**M11.2 Bus peer model.** `OpenThermPeer.cs` in `platforms/cpus/atsamd5x/`: a
non-bus peripheral with one GPIO input and one GPIO output that speaks OpenTherm
Manchester at the pin level (1 ms bit, 500 µs half-bits, start bit, 32 bits, stop bit;
`../opentherm_project_spec/opentherm_spec/` and
`opentherm_design/03-frame-codec-and-timing.md`). Two roles:
*boiler* (waits for a request, answers after 20–100 ms with a canned or table-driven
response) and *thermostat* (sends a request every second). Constructor flags for idle
level and inversion on each pin — the adapter PCBs invert; get polarity from
`rust_ot_wio/src/platform/ot_hw/driver.rs` (`INVERT_SIGNAL`) and
`boiler_simulation_ot/README_signal_polarity.md`. Monitor commands to set a Data-ID
response and to inject errors (no answer, wrong parity).

**M11.3** Run `boiler_controller --features log-uart` (real bus build) against the
*boiler* peer: expect `HEAT status` lines with values from the peer. Run `ot_proxy`
between a *thermostat* peer and a *boiler* peer. Then the C++ firmware against the
*boiler* peer.

Stub until done: the `*-simulation` features (Rust) / built-in simulator (C++).

Done when: the M11.3 Rust run shows ≥ 20 consecutive successful transactions and an
injected "no answer" produces a timeout log line and recovery.

### M12 — RTL8720 Wi-Fi coprocessor (very hard, optional)

The chip speaks Seeed **eRPC** over UART at 614400 baud (the C++ library:
`UartTransport g_transport(&ble_uart, 614400)`; Rust: `WIFI_UART_BAUD`). Power/reset pin:
`rtl8720d_chip_pu` PA18.

- Model: `RTL8720_ERPC.cs`, a UART device (`IUART`) attached to SERCOM0 (Rust) or SERCOM1
  (C++) through `emulation CreateUARTHub` or as a direct UART peer (**VERIFY** how
  UART-attached device models are connected in this Renode version; look at an existing
  one, e.g. a GPS/modem model under `Peripherals/`).
- Frame format and message IDs: `~/projects/rusty_boiler_workspace/seeed-erpc-rs/src/`
  (`codec.rs`, `ids.rs`, `system_rpcs.rs`, `wifi_rpcs.rs`, `tcpip_rpcs.rs`) — use it as
  the reference, do not invent the wire format.
- Step 1: `rpc_system_version` only → Rust `--example wifi_scan` gets past the version
  check (**VERIFY** the example), C++ Wi-Fi task logs the firmware version.
- Step 2: Wi-Fi on/mode/connect/status/scan with one fake access point; DHCP result.
- Step 3: the lwIP socket RPCs the firmwares use (list them first by grepping both
  firmwares; report the list before implementing), bridged to host UDP/TCP sockets.
- Needs M3 on the right SERCOM. Add `platforms/boards/wio_terminal_rust_wifi.repl`
  (SERCOM0 = USART) and `..._cpp_wifi.repl` (SERCOM1 = USART) overlays, because the base
  board keeps SERCOM0 as a sink.

Stub until done: Rust — build without `network-wifi`, or with `network-mock` (exercises
the whole network stack and services above the radio). C++ — use the non-Wi-Fi
environment (`wio_jtag_debug`). With a Wi-Fi build and no model, the UART is silent: the
C++ side has a patched 5 s RPC timeout, the Rust side reports the radio as failed; neither
must hang (check once and record the result).

### M13 — USB device (very hard, optional, last)

**Replaced by `wio_terminal_usb_plan.md`.**

A SAM D5x USB device-controller model plus a host-side CDC-ACM enumerator, so that the
C++ firmware's `SerialUSB` output appears as a Renode UART. Datasheet `ch38`. Do not
start before everything else is done. Report a design first (how Renode's
`src/Infrastructure/src/Emulator/Main/Core/USB/` device-side classes could be used in
the host role) and wait for approval.

Stub until done: M2 regfile (bus never attaches; Arduino `Serial` writes are dropped) plus
the M2.4 write hook for visibility. The Rust firmware does not use USB.

---

## 5. Stub summary

| Feature | Stub in the platform | Firmware build that avoids it |
|---|---|---|
| PORT `PMUXEN` inputs (M1) | none (bug: joystick stuck) | – |
| WDT / RSTC (M4) | regfile, `RCAUSE` = POR | – |
| EIC (M5) | regfile | Rust `buttons-polling`, `thermostat-simulation` |
| LCD (M6) | SPI sink on SERCOM7 | – (runs blind) |
| SD card (M7) | SPI sink on SERCOM6 | Rust without `log-sdcard` |
| TC, DMAC, EVSYS (M8–M10) | regfiles | Rust `boiler-simulation` (+ `thermostat-simulation`); C++ built-in simulator |
| OT bus peer (M11) | – | same as above |
| Wi-Fi (M12) | silent UART | Rust `network-mock` or no network feature; C++ non-Wi-Fi env |
| USB (M13) | regfile + log hook | Rust: not used |
| ADC, DAC, AC, TRNG, QSPI, I2C sensors, buzzer, microphone, IR | regfile / I2C sink | not used by either firmware's control logic (**VERIFY** for C++ if a hang appears) |

## 6. Out of scope

- Bootloaders (C++ production image at `0x10000`, Rust `sd_bootloader` which does not
  compile today), the security bit (`NVMCTRL` `SSB`), SmartEEPROM, bank swap.
- Cycle-accurate timing. Timers are driven by virtual time; analog effects of the
  OpenTherm adapter (edge slew, glitches) are not modelled, so Renode cannot replace the
  **[HW]** steps of `rust_ot_wio/doc/ot_driver_v2_plan.md`.
- Changes to upstream Renode code.

# Wio Terminal in Renode

Runs an Arduino (Seeed SAMD core) or Embassy ELF for the Wio Terminal (ATSAMD51P19A).

| File | Purpose |
|---|---|
| `platforms/boards/wio_terminal.repl` | Board: core, SysTick, flash and NVMCTRL, PORT, LED, buttons, UARTs |
| `platforms/cpus/atsamd5x/SAMD5_NVMCTRL.cs` | Flash controller and flash array model, compiled when the platform is loaded |
| `platforms/cpus/atsamd5x/SAMD5_PORT.cs` | PORT group model (SAM D5x layout, PINCFG/PMUX/WRCONFIG) |
| `platforms/cpus/atsamd5x/SAMD5_EIC.cs` | External interrupt controller |
| `platforms/cpus/atsamd5x/SAMD5_TC.cs` | Timer/counter TC0-TC7 |
| `platforms/cpus/atsamd5x/SAMD5_DMAC.cs`, `SAMD5_EVSYS.cs` | DMA controller, event system |
| `platforms/cpus/atsamd5x/OpenThermPeer.cs` | OpenTherm boiler or thermostat at pin level |
| `platforms/cpus/atsamd5x/BoilerThermalModel.cs` | Burner, heating loop and hot water tank of that boiler |
| `platforms/boards/wio_terminal_ot_boiler.repl`, `wio_terminal_ot_proxy.repl` | Board with an emulated boiler, or boiler and thermostat |
| `platforms/cpus/atsamd5x/SAMD5_SERCOM_USART.cs` | SERCOM as UART (Serial1, Serial2) |
| `platforms/cpus/atsamd5x/SAMD5_WDT.cs`, `SAMD5_RSTC.cs` | Watchdog, reset controller |
| `platforms/cpus/atsamd5x/SAMD5_USB.cs`, `SAMD5_USBPort.cs` | USB device controller; its socket, for Renode's computers |
| `platforms/cpus/atsamd5x/SAMD5_SERCOM_SPI.cs` | SERCOM as SPI master (LCD, microSD, header) |
| `platforms/cpus/atsamd5x/ILI9341.cs` | Display |
| `scripts/single-node/wio_terminal_sdcard.resc` | Inserts a card image into the microSD slot |
| `platforms/cpus/atsamd5x/RTL8720_ERPC.cs` | Wi-Fi coprocessor, eRPC interface |
| `platforms/boards/wio_terminal_semihosting.repl` | Board with a semihosting console |
| `scripts/pydev/samd5-clocks.py` | Makes clock/oscillator status registers report ready, so clock init does not spin |
| `scripts/pydev/samd5-sercom-sink.py` | I2C SERCOMs: transfers complete at once, data is discarded |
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

The ELF must print on **Serial1** (SERCOM2, 40-pin header), not `Serial`: nothing is plugged into the USB port, so USB `Serial` output goes nowhere. (Or [plug a computer in](#usb).)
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
- Whole words to `DIR..`, `OUT..` and from `IN` take a short way through the model, for firmware that moves pins itself.
- Models on the same machine can follow and drive the pins without GPIO lines (`ISWDPins`: `Changed`, `Levels`, `SetExternal`), as the
  SWD target of `wio_probe_dummy.repl` does.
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

## DMAC and EVSYS

`SAMD5_DMAC` runs descriptors from SRAM for all 32 channels: block, burst and transaction triggers, linked
descriptors, step sizes, write-back, `TCMPL`/`TERR`/`SUSP` interrupts. A transfer takes no emulated time.

- `TCMPL` is set after the last block of a transaction even with `BLOCKACT = NOACT`. The register description
  does not say so, but atsamd-hal and Adafruit_ZeroDMA depend on it on the real board.
- Not modelled: CRC, event inputs/outputs, round-robin arbitration.

`SAMD5_EVSYS` routes generators to users: levels on the asynchronous path, pulses on selected edges on the
other two. Only the EIC lines (generators 18-33) and the TC event inputs (users 44-51) are connected. `USERm`
registers are 4 bytes apart, as in Microchip's device headers; the datasheet prints a spacing of 1.

## OpenTherm bus

`wio_terminal_ot_boiler.repl` adds `sysbus.boiler` to the right Grove connector (TX PB09, RX PB08),
`wio_terminal_ot_proxy.repl` also adds `sysbus.thermostat` to the left one (TX PA17, RX PA16). The firmware's real
bus drivers run against them:

```
mach create "wio"
machine LoadPlatformDescription @platforms/boards/wio_terminal_ot_boiler.repl
sysbus LoadELF @output/wio_terminal/hw_mfrq.elf
cpu0 VectorTableOffset 0x0
showAnalyzer sysbus.sercom2
start
```

- `sysbus.boiler SetValue 25 0x3780` sets the answer for a data ID (here the boiler temperature, 55.5 in f8.8),
  `GetValue 1` reads what the firmware wrote, `RemoveValue 25` makes the ID unknown.
- `sysbus.boiler IgnoreRequests 1` leaves the next request unanswered, `CorruptFrames 1` breaks the next parity bit.
- `FramesReceived`, `FramesSent`, `FrameErrors`, `Glitches`, `ShortestBit`, `LongestBit` (us) and `LastIds` tell what
  was seen on the wire; `logLevel 0 sysbus.boiler` logs every frame.
- `InputIdleHigh` and `OutputIdleHigh` set the pin levels of an idle bus, for other adapters.

### A boiler that heats

`sysbus.boiler Simulate true` (default in `wio_terminal_mqtt.resc`, `$simulate=false` before `i` turns it off) lets the boiler react: the
burner starts when the firmware enables heating and the flow is 6 degrees below the setpoint, modulates, and goes off 8 degrees
above it; hot water has priority. The firmware sees flame, CH and DHW mode, modulation (17), tap flow (19), flow (25), tank (26)
and return (28) temperature, burner starts (116) and burner hours (120, 123).

- The model is a port of `boiler_simulation_ot_lib`, whose burner start is fitted to a gas meter log of the owner's boiler. It is not
  that boiler: heating loop, tank and house are estimates, and faults, frost protection or a lost bus are not simulated.
- Heating has to be enabled: button A, or `mqtt_broker.sh pub wio_opentherm/wio_ot_02524e444501/cmd/ch_enable true`.
- `Flame`, `BurnerPhase`, `Heating`, `BurnerPower`, `BurnerStarts`, `FlowTemperature`, `ReturnTemperature`, `TankTemperature` show its state.
- `SetValue 25 0x2600` puts the heating loop at 38 degrees and lets it go on from there, `SetValue 26 ...` does so for the tank.
- `TapFlow 6` draws 6 l/min of hot water, `TapFlow 0` closes the tap.
- Waiting is shortened: the heating loop and the pause between two burns run 6 times faster than in reality, cooling of the
  tank 20 times. `UseRealTimes` turns that off.
- `SetParameter "ChPowerLimit" 20000` changes the boiler; the names are in `BoilerThermalModel.cs`.
- `InternalSetpoint 45` is the CH setpoint until the firmware writes one (default 16, as in the reference: nothing to heat).
- `ChModeFollowsEnable true` reports "CH mode" in the status as long as heating is enabled, not only while the burner heats.
- Hours in less time: `emulation SetGlobalAdvanceImmediately true` runs as fast as the PC can, without changing the results. With MQTT
  the broker and Home Assistant still use real time, so their time axis is then compressed.

#### C++ firmware

```bash
tools/wio_terminal/build_cpp_firmware.sh
./renode --disable-xwt --console -e 'i @scripts/single-node/wio_terminal_cpp_boiler.resc; start'
```

Switch heating on with the 5-way switch on the first page: one press wakes the display, `switch_up` = on, `switch_right` = one degree
more (from 16), `switch_press` = confirm. `Press` and `Release` have to be about 0.25 s apart, e.g.
`sysbus.gpioD.switch_up Press`. The script closes the room thermostat contact (PA16).

The firmware sends no setpoint before the boiler reports CH mode, and after a burn it sends 16 degrees if the boiler reports CH mode
as off. With a boiler that behaves like the reference (CH mode only while the burner heats) it therefore never starts, or heats only
once. The script sets both options above for this reason. That the real boiler does the same is an assumption: it has not been measured.
See also section 5.3 of `boiler_simulation_ot_mock/doc/ot_master_comparison/README.md`. `rust_ot_wio` needs neither option.

This checks the protocol and the timer/DMA logic. Edge slew, noise and the analog side of the adapter are not modelled.

## SERCOM USART

`SAMD5_SERCOM_USART` serves `sercom1` and `sercom2` with their four interrupt lines (DRE, TXC, RXC, other) and the
RX/TX DMA requests. Characters are sent at once whatever the baud rate. Received ones are queued without a limit, because
senders in Renode do not keep the baud rate; `receiveBufferSize: 2` gives the hardware's depth with `BUFOVF`.

## Display and SPI

`SAMD5_SERCOM_SPI` is an SPI master with one device; the chip select is the PORT pin wired to its GPIO input 0. It
supports the 32-bit extension with the `LENGTH` counter, which atsamd-hal uses.

The ILI9341 shows the picture as the user sees it (320x240). `showAnalyzer sysbus.sercom7.lcd` opens a window; without one:

- `sysbus.sercom7.lcd SaveScreenshot @/tmp/lcd.png`
- `sysbus.sercom7.lcd GetPixel 10 20` (RGB565), `LitPixels`, `PixelsWritten`, `IsOn`; `sysbus.gpioC.lcd_backlight State`

Reading from the display, 18-bit pixels and scrolling are not modelled.

## microSD card

The slot is empty by default. After the script that creates the machine:

```
$sdimage=@/abs/path/card.img
i @scripts/single-node/wio_terminal_sdcard.resc
```

`tools/wio_terminal/make_sd_image.sh card.img` creates an empty 64 MiB card. The firmware writes to the file; after `Clear` or
`quit` look at it with `mdir -i card.img@@1M ::` and `mtype -i card.img@@1M ::BOILER0.LOG`.

## Wi-Fi

`sysbus.sercom0.rtl8720` answers the eRPC calls of the coprocessor for version, MAC, scan, connect, DHCP and IP information. It
is written from the crate `seeed-erpc`. The station gets 192.168.77.2, the gateway is 192.168.77.1.

Socket calls of a TCP or UDP client (`Socket`, `Bind`, `Connect`, `Send`, `Recv`, `Sendto`, `Recvfrom`, `Fcntl`, `Setsockopt`,
`Close`) use sockets of the host, **on 127.0.0.1 only**: whatever address the firmware asks for, the traffic goes to this
machine, so the emulated firmware cannot reach a real broker or Home Assistant. The one way around this is a program on this
machine that forwards a port.

Servers work too (`Listen`, `Accept`, `Getpeername`, `Shutdown`, `Available`, `Errno`, keep-alive options): the firmware's port 4000 is
127.0.0.1:4000. Several machines can have the same port with another `ListenAddress`, which has to be a loopback address. Who
connects from 127.0.0.23 is 192.168.77.23 for the firmware.

The coprocessor does one call at a time. **`accept`, `recv` and `send` on a blocking socket hold up all other calls,** until there is a
connection, or data. An accepted socket is blocking, whatever the listening one is.

- Access points: `RENODE-AP` (password `renode-password`) and the open `RENODE-OPEN`. `ClearAccessPoints`,
  `AddAccessPoint "name" "password" 6 -50`; `DropConnection` ends the association.
- `MapPort 1883 18830` sends the firmware's traffic for port 1883 to port 18830 of this machine.
- `MapListenPort 4000 14000`: the firmware's port 4000 is at 14000. With 0 at any free one, and `HostPort 4000` tells which.
- Faults: `Hung true` (no answers until its power pin goes low), `DamageReplies 1` (the next one has a wrong bit), `ResetConnections`
  (all TCP connections end with a reset), `DropConnection` (the access point is gone).
- Time: on `wio_terminal.repl` the UART takes no time and each call 1 ms. **`wio_terminal_wifi_timing.repl` has the times measured on
  a board,** and a receiver that holds three characters. The example `wifi_bench` of our BSP fork shows there what it shows on a
  board (in brackets):

  | | Interrupts | DMA |
  |---|---|---|
  | GetVersion, average | 1003 µs (1000) | 1002 µs (1000) |
  | ScanGetAP, average | 20.00 ms (20.01) | 20.00 ms (20.03) |
  | Interrupts per call | 35 and 1028 (the same) | 0 (0) |
  | Failures of 60, others blocking 50 / 100 to 400 µs per ms | 10 / 60 (10 / 60) | 0 (0) |

  How time depends on the size of an answer is a line through these two calls. Nothing is known about calls that go to the network.
- `ConnectedTo`, `HasAddress`, `RequestsHandled`, `BadFrames`, `OpenSockets`, `BytesSent`, `BytesReceived` show its state.
- `UseInterface "eth0" "PROGRAM"`: the radio's sockets are on this network interface, its address comes from a real DHCP client (PROGRAM,
  see the model). **Refused unless in a container where it is the only interface.** `scripts/check-sim.py --probes wio` of
  embedded_gdb_server uses it.
- Credentials: run `net_provision.elf` first (on `wio_terminal_semihosting.repl` to see its output), then `machine Reset`, load `wifi.elf`
  and set the vector table again. The flash keeps the settings. `tests/platforms/wio_terminal_rust_wifi.robot` does this.

### MQTT broker in Docker

```bash
tools/wio_terminal/build_rust_firmware.sh net_provision mqtt
tools/wio_terminal/mqtt_broker.sh start                        # Mosquitto on 127.0.0.1:1883, anonymous
./renode -e 'i @scripts/single-node/wio_terminal_mqtt.resc; start'

tools/wio_terminal/mqtt_broker.sh watch                        # all messages, in another terminal
tools/wio_terminal/mqtt_broker.sh pub wio_opentherm/wio_ot_02524e444501/cmd/ch_setpoint 52
tools/wio_terminal/mqtt_broker.sh stop                         # also forgets all retained messages
```

The firmware runs its real OpenTherm driver against `sysbus.boiler`, which heats (see above): `boiler SetValue 25 0x3780` (55.5 degrees) shows up in the
`state` topic, and the setpoint command arrives in `boiler GetValue 1` (0x3400). If port 1883 is taken, use
`MQTT_PORT=18830 tools/wio_terminal/mqtt_broker.sh start` and set `$mqttport=18830` before `i`.

- The broker works in real time, the firmware in virtual time. If the emulation is paused for more than 90 s, the broker drops
  the session; the firmware connects again.
- `$mips` is 40 instead of 120, because the start-up of the radio waits in a busy loop.
- `net_provision.elf` also stores 192.168.77.1:5514 as UDP log collector: `nc -klu 127.0.0.1 5514` shows that log. Time sync goes to
  the gateway, port 123.

### Home Assistant in Docker

```bash
tools/wio_terminal/home_assistant.py start      # after mqtt_broker.sh start; about 10 s
tools/wio_terminal/home_assistant.py entities   # what it knows about the boiler
tools/wio_terminal/home_assistant.py stop       # keeps the configuration, `reset` deletes it
```

Open http://127.0.0.1:8123, login `renode` / `renode`. It listens on 127.0.0.1 only, uses the broker `renode-mqtt` and is separate from
a real installation. The device "Wio OpenTherm Boiler" appears by itself through MQTT discovery. `default_config` is left out, so
it does not search the network for devices.

The tools of `rust_ot_wio/tools/ha_sim` talk to the **real** Home Assistant by default. Always give them the local address and token:

```bash
cd ~/projects/rusty_boiler_workspace/rust_ot_wio
HA_TOKEN=$(~/projects/renode/tools/wio_terminal/home_assistant.py token) python3 tools/ha_sim/ha_dashboard.py \
    --ha http://127.0.0.1:8123 --token-cmd false --device wio_opentherm_boiler --mqtt-id wio_ot_02524e444501 \
    --url-path boiler-renode --title "Boiler (Renode)"
```

## Watchdog and reset cause

`SAMD5_WDT` runs from the 1.024 kHz clock, with early warning and window mode. It is off after every reset: the NVM User Row
that could turn it on is not modelled. `RSTC.RCAUSE` is `POR` at first, then `WDT` or `SYST` after those resets and `EXT`
after `machine Reset`. SRAM and flash keep their contents over a reset, so crash records in RAM survive as on the board.

To see the firmware handle a watchdog reset, start the watchdog behind its back:
`sysbus WriteByte 0x40002001 0; sysbus WriteByte 0x40002000 2`.

## Flash

The 512 KiB flash at `0x0` is programmed through the NVMCTRL at `0x41004000` (512-byte pages, 16-byte quadwords, 8 KiB erase blocks).
It starts erased (`0xFF`) and keeps its contents across `machine Reset`; the controller registers and the page buffer are reset.

- Supported commands: `EB`, `WP`, `WQW`, `PBC`, `LR`, `UR`, `SBPDIS`, `CBPDIS`, `SWRST`, plus the `CTRLA.WMODE` automatic writes. Programming only clears bits, so erase a block before rewriting it.
- CPU writes to the flash address range, including `sysbus WriteDoubleWord` from the monitor, only fill the page buffer. `LoadELF` and `LoadBinary` write the cells directly.
- The fuse values are constructor parameters of `nvmctrl` in `wio_terminal.repl`: `bootProtection` (`BOOTPROT`, default `0xF` = no protected bootloader) and `regionLocks` (default all regions unlocked).
- Code runs from the flash array as I/O memory, which is slower than RAM, and translated code is not invalidated when firmware reprograms code that it is executing.
- Not modelled and reported with `PROGE` and `DONE` plus a warning in the log: `EP`, SmartEEPROM (`PARAM.SEE` is 0), the auxiliary/user pages, bank swap, power reduction, security bit, chip erase lock and ECC. Commands take no time.

## USB

Nothing is plugged in at first: then USB `Serial` is silent, and `while (!Serial)` waits. A computer that opens the board's serial port:

```
machine LoadPlatformDescription @platforms/boards/wio_terminal_usb_serial.repl
usb_uart Register sysbus.usbPort 0
showAnalyzer usb_uart
```

It takes two seconds of the board's time to find the device and open the port; what is printed before is lost, as on a board. `sysbus.usb Errors` counts what the
firmware does wrong, `LastError` says what. `WriteLine` ends with a carriage return only.

Tested with two drivers that work on real boards: the Arduino core's (the C++ firmware prints the same as with the tap) and atsamd-hal's (`usb_serial_display`, built by
`tools/wio_terminal/build_usb_example.sh`). Then the egs probe's own driver was made with it. How, and what was found: `wio_terminal_usb_plan.md`.

A computer that is a script, by commands of the monitor (described in `SAMD5_USBPort.cs`):

```
machine LoadPlatformDescription @platforms/boards/wio_terminal_usb_port.repl
sysbus.usbPort Plug
sysbus.usbPort Transfer 0 "8006000100001200" "" 0 100     # a request; prints the transfer's number, from 0 on
sysbus.usbPort Result 0                                   # pending, ok and the data, stall, silent, timeout or gone
sysbus.usbPort BusReset                                   # in the middle of whatever goes on; the device is asked again from the start
```

## C++ firmware status

`wio-viessmann-open-therm` boots, stores its settings in the emulated flash, draws its screens and talks to the emulated
boiler through its real TC/DMA driver (revision f9867b0, `new_opentherm_env`). Its log goes to `SerialUSB`, where a computer can listen ([USB](#usb)); without one
`SAMD5_SerialWriteTap` hooks the write function instead.

```
tools/wio_terminal/build_cpp_firmware.sh
./renode -e '$bin=@output/wio_terminal/cpp_new_opentherm_env.elf; $board=@platforms/boards/wio_terminal_usbtap_ot_boiler.repl; i @scripts/single-node/wio_terminal_cpp.resc; start'
```

- The `errorBlink` seen before M2 no longer happens: the stubs were enough. Its cause was not determined.
- FreeRTOS's idle task never sleeps, so the emulator has to execute every cycle: about 12 s per emulated second at 120 MIPS.
  The script sets 20 MIPS, about 3 s per emulated second with the same log.
  Timers and buses keep their speed, but counted delay loops get longer: the one at the start of `main()` takes about 5 s.
- Revisions without commit f9867b0 receive one answer and then only report `Capture timeout`. That is the firmware
  bug this commit fixes (`Adafruit_ZeroDMA::abort()` clears the DMA trigger), not a fault of the emulation.

## Test

```
./renode-test tests/platforms/wio_terminal.robot \
    --variable ELF:/abs/path/app.elf --variable EXPECTED_LINE:"Hello"
```

`renode-test` needs the packages from `tests/requirements.txt`. In this checkout they are in
`.venv` (git-ignored): `PATH=$PWD/.venv/bin:$PATH ./renode-test ...`.

### rust_ot_wio firmware

`tools/wio_terminal/build_rust_firmware.sh [variant...]` builds the firmware in
`~/projects/rusty_boiler_workspace/rust_ot_wio` (override with `RUST_OT_WIO`) and copies
each ELF to `output/wio_terminal/<variant>.elf`. Variants: `sim`
(`boiler_controller --features boiler-simulation,log-uart`), `sim_polling` (+
`buttons-polling`), `sim_sdcard` (+ `log-sdcard`), `hw` (`log-uart`, real OpenTherm bus), `proxy_sim`, `proxy`, and
`hw_mfrq`, `proxy_mfrq` (the same with the timer/DMA OpenTherm driver, `ot-mfrq`);
`wifi` (`network-wifi`), `mqtt` (release build: `ot-mfrq,network-wifi,net-mqtt,net-time,net-log`) and the examples `wifi_scan` and `net_provision`.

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

- USB: host mode, isochronous endpoints, two banks for one direction, remote wake-up. Renode's own computer does only a serial port with it; a script can do all transfers.
- ADC: `analogRead()` waits forever.
- TCC/RTC: they do not count. `analogWrite()` on a TCC pin does nothing.
- Accelerometer, QSPI flash: transfers succeed but reads return 0.
- RTL8720D: Bluetooth, an access point of its own, `select`, `ioctl`, `getsockopt`, name lookups.

## If it hangs at boot

Pause, then read the PC and see which register it polls:

```
pause
cpu0 PC
sysbus LogAllPeripheralsAccess true
```

Map the register address to a block (clock registers live in `samd5-clocks.py`) and extend the matching `preset(...)` line.

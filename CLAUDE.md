# CLAUDE.md

Guidance for Claude Code when working in this checkout.

## What this is

A clone of upstream **Renode** (`github.com/renode/renode`, an open-source embedded-system
emulator, C#/.NET) carrying a few local commits that add a **Seeed Wio Terminal
(ATSAMD51P19A)** platform. This file is a local addition and is not part of upstream.

The checkout is here to run and test Wio Terminal firmware without hardware, for a
project that builds OpenTherm heating-control devices (Viessmann gas boiler, Home
Assistant as the goal):

- `~/projects/rusty_boiler_workspace/rust_ot_wio` — Rust/Embassy firmware (main development).
- `~/projects/wio-viessmann-open-therm` — C++/Arduino/FreeRTOS firmware (in production use).

The branch `pico-w`, merged into this one, adds a **Raspberry Pi Pico W (RP2040, CYW43439)** for the firmware of a debug
probe, `~/projects/embedded_gdb_server`. It is separate from the Wio Terminal: start with `platforms/boards/pico_w.md`; the plan is in
`platforms/boards/pico_w_emulation_plan.md`, the models in `platforms/cpus/rp2040/`, the tools in `tools/pico_w/`, and
`tools/pico_w/run_tests.sh` runs its tests.

Nearly everything in the tree is upstream code. Unless the task is explicitly about
Renode itself, confine changes to the Wio Terminal files below.

## Local additions

| File | Purpose |
|---|---|
| `platforms/boards/wio_terminal.repl` | board description: core, SysTick, flash + NVMCTRL, PORT, LED, buttons, UARTs, stubs for everything else |
| `platforms/boards/wio_terminal.md` | **the documentation for all of this — read it first** |
| `platforms/boards/wio_terminal_emulation_plan.md` | milestone plan (M0–M13) for extending the platform; its section 1 has the rules for every step |
| `platforms/boards/wio_terminal_usb_plan.md` | **plan for USB: the model and the egs probe's firmware (its W7), steps U0 to U6; the next work here** |
| `platforms/boards/wio_terminal_nvs_requirements.md` | requirements the NVMCTRL model was written to |
| `platforms/boards/wio_terminal_usbtap.repl`, `wio_terminal_usbtap_ot_boiler.repl` | the board plus the SerialUSB tap for the C++ firmware, without and with the emulated boiler |
| `platforms/boards/wio_terminal_semihosting.repl` | the board plus a semihosting console |
| `platforms/cpus/atsamd5x/SAMD5_NVMCTRL.cs` | flash controller + flash array model; `CutPower` for tests of bootloaders |
| `platforms/cpus/atsamd5x/SAMD5_PORT.cs` | PORT group model (PINCFG, PMUX, WRCONFIG) |
| `platforms/cpus/atsamd5x/SAMD5_EIC.cs` | external interrupt controller: edge/level sense, 16 interrupt lines, event outputs |
| `platforms/boards/wio_terminal_ot_boiler.repl`, `wio_terminal_ot_proxy.repl` | the board plus an emulated OpenTherm boiler (and room thermostat) on the Grove pins |
| `platforms/cpus/atsamd5x/SAMD5_TC.cs` | timer/counter TC0-7: counting, compare, waveform output, capture |
| `platforms/cpus/atsamd5x/SAMD5_DMAC.cs`, `SAMD5_EVSYS.cs` | DMA controller, event system |
| `platforms/cpus/atsamd5x/OpenThermPeer.cs` | the other end of an OpenTherm bus: boiler or thermostat, at pin level |
| `platforms/cpus/atsamd5x/BoilerThermalModel.cs` | burner, heating loop and tank of that boiler (`sysbus.boiler Simulate true`); port of `~/projects/rusty_boiler_workspace/boiler_simulation_ot_lib`, keep both the same |
| `platforms/cpus/atsamd5x/SAMD5_SERCOM_USART.cs` | SERCOM as UART: four interrupt lines, receive, DMA requests |
| `platforms/cpus/atsamd5x/SAMD5_WDT.cs`, `SAMD5_RSTC.cs` | watchdog, reset controller (`RCAUSE`) |
| `platforms/cpus/atsamd5x/SAMD5_USB.cs` | USB device controller; single transactions of a computer: `sysbus.usb Setup`, `Out`, `In`; `Errors` |
| `platforms/cpus/atsamd5x/SAMD5_USBPort.cs`, `platforms/boards/wio_terminal_usb_port.repl` | its socket, and a computer for scripts: `sysbus.usbPort Transfer`, `Result` |
| `platforms/boards/wio_terminal_usb_serial.repl` | a computer that opens the serial port: `usb_uart` |
| `platforms/cpus/atsamd5x/SAMD5_SERCOM_SPI.cs` | SERCOM as SPI master with one device: LCD, microSD, header |
| `platforms/cpus/atsamd5x/ILI9341.cs` | the display; `sysbus.sercom7.lcd SaveScreenshot @file.png` |
| `platforms/cpus/atsamd5x/RTL8720_ERPC.cs` | the Wi-Fi coprocessor's eRPC interface: scan, connect, DHCP, client and server sockets mapped to 127.0.0.1, faults; its times on `wio_terminal_wifi_timing.repl` |
| `platforms/cpus/atsamd5x/SAMD5_Stub.cs` | register-file stub used for every block that is not modelled |
| `platforms/cpus/atsamd5x/SAMD5_SerialWriteTap.cs` | debugging aid: shows SerialUSB output by hooking the firmware's write function |
| `scripts/pydev/samd5-clocks.py` | makes clock/oscillator status registers report ready |
| `scripts/pydev/samd5-sercom-sink.py` | SERCOMs that are not modelled (I2C): transfers complete at once, data discarded |
| `scripts/single-node/wio_terminal.resc` | loads the board and an ELF, Serial1 in a UART window |
| `scripts/single-node/wio_terminal_headless.resc` | same without windows, Serial1 goes to `$uartlog` |
| `scripts/single-node/wio_terminal_sdcard.resc` | inserts a card image (`$sdimage`) into the microSD slot |
| `scripts/single-node/wio_terminal_mqtt.resc` | `rust_ot_wio` with an emulated boiler and an MQTT broker on this machine |
| `scripts/single-node/wio_terminal_cpp.resc` | C++ firmware with the SerialUSB tap |
| `scripts/single-node/wio_terminal_cpp_boiler.resc` | the same with a boiler that heats |
| `tests/peripherals/SAMD5_*.robot` | peripheral tests, no firmware needed (listed in `tests/tests.yaml`) |
| `tests/platforms/wio_terminal_rust*.robot` | `rust_ot_wio` tests (need the built ELFs), one file per topic so they run in parallel; shared keywords in `tests/platforms/wio_terminal_common/` |
| `tests/platforms/wio_terminal_cpp*.robot` | C++ firmware: boot, reading the boiler, heating (needs the built ELF) |
| `tests/platforms/wio_terminal.robot` | smoke test: waits for a line on Serial1 (needs your ELF) |
| `tools/wio_terminal/build_rust_firmware.sh` | builds the `rust_ot_wio` variants into `output/wio_terminal/<variant>.elf` |
| `tools/wio_terminal/build_cpp_firmware.sh` | builds the C++ firmware (branch `rust-bootloader-compat`, or `CPP_REF`) into `output/wio_terminal/cpp_<env>.elf` |
| `tools/wio_terminal/build_usb_example.sh` | builds the BSP's example `usb_serial_display` from a fixed commit |
| `tools/wio_terminal/mqtt_broker.sh` | Mosquitto in Docker on 127.0.0.1: start, watch, pub, stop |
| `tools/wio_terminal/home_assistant.py` | Home Assistant in Docker on 127.0.0.1:8123 for that broker: start, stop, reset, token, entities |
| `tools/wio_terminal/make_sd_image.sh` | creates an empty card image with a FAT16 partition |
| `tools/wio_terminal/run_tests.sh` | runs the regression set |
| `platforms/cpus/atsamd5x/TargetUART.cs`, `platforms/boards/wio_probe_uart.repl` | a target on the UART of that probe: sends a file at its own rate, as characters or as levels on the pin |
| `platforms/boards/wio_probe.repl`, `wio_probe_dummy.repl`, `scripts/single-node/wio_probe.resc`, `tools/wio_probe/run.sh` | the Wio Terminal as an egs debug probe: board with the probe's clock and a reader for its log, the same with an SWD target; cargo runner. Its tests are in `~/projects/embedded_gdb_server`, `scripts/check-wio.py` |
| `tools/export-patches.sh` | exports the local commits as `git am` patches |

The `.cs` models are compiled when a platform that includes them loads, not by `build.sh`,
so a compile error only shows up at load time: load the platform after editing one.

The local commits sit on `wio-terminal` and `wio-terminal-peripherals`, ahead of `origin/master`. Don't reset or rebase without
exporting first.

Skills in `.claude/skills/`: `wio-terminal` (set up, run and evaluate firmware) and `wio-terminal-model` (add or change a
peripheral model). Update them when the way of working changes.

## Network rules

This PC runs other network applications. Emulation must not get in their way:

- Listen on **127.0.0.1 only**. Docker ports always as `-p 127.0.0.1:<port>:<port>`, never `-p <port>:<port>` or `--network host`.
- Use Docker's existing default bridge. Do not create Docker networks (each one adds an interface and a /16 route), TAP or
  bridge interfaces (`emulation CreateTap`), routes, firewall rules, DNS or `/etc/hosts` entries on this PC.
- The one exception for TAP interfaces, bridges and DHCP servers (decided 2026-12-24, may change): inside a container started with
  `--network none`, as `tools/pico_w/lab.sh` does. Never on this PC itself.
- No services that start by themselves: no `--restart` policy, no systemd units. Stop your containers when done.
- If a port is taken, use another one (`MQTT_PORT`, `HA_PORT`). Never stop the program that has it.
- No scanning or discovery in the LAN. The Home Assistant container runs without `default_config` for this reason.
- Emulated firmware reaches 127.0.0.1 only (`RTL8720_ERPC.cs`), never the real broker, Home Assistant or router.
- Upstream Renode listens on all interfaces when asked for a GDB server, socket terminal or telnet monitor (`-P`), and
  `renode-test` does so on a high port while it runs. Start these only when needed and close them afterwards.
- Anything that needs more than this: ask the owner first.

What the setup uses while it runs: 127.0.0.1:1883 (broker), 127.0.0.1:8123 (Home Assistant), containers `renode-mqtt` and
`renode-ha`, volume `renode-ha-config`.

## Commands

```bash
# Needs the .NET 10 SDK: the system's `dotnet`, or one in ~/.dotnet (then: export DOTNET_ROOT=$HOME/.dotnet PATH=$HOME/.dotnet:$PATH)
./build.sh                                   # build Renode into output/ (about 2 minutes, git-ignored)

# Run a firmware image
./renode -e '$bin=@/abs/path/app.elf; i @scripts/single-node/wio_terminal.resc; start'
# image linked at 0x0 (the Rust firmware's default layout): set $vtor=0x0 before `i`

# Same without UART windows; Serial1 is written to $uartlog
./renode --disable-xwt --console --plain -e '$bin=@/abs/app.elf; $vtor=0x0; $uartlog=@/tmp/uart.log; i @scripts/single-node/wio_terminal_headless.resc; start'

# Firmware images for the tests
tools/wio_terminal/build_rust_firmware.sh [variant ...]   # list in the script, default all
tools/wio_terminal/build_cpp_firmware.sh     # default: new_opentherm_env of the branch rust-bootloader-compat
tools/wio_terminal/build_usb_example.sh      # the BSP's usb_serial_display

# Tests
tools/wio_terminal/run_tests.sh              # regression set, suites in parallel (JOBS=5): run after every platform change
./renode-test tests/peripherals/SAMD5_PORT.robot
./renode-test tests/platforms/wio_terminal.robot \
    --variable ELF:/abs/path/app.elf --variable EXPECTED_LINE:"Hello"
```

Useful monitor commands (GDB server, button presses, LED state, tracing a boot hang) are
listed in `platforms/boards/wio_terminal.md`. `renode-test` needs the Python packages in `.venv`;
`run_tests.sh` puts it on `PATH`, for a direct call use `PATH=$PWD/.venv/bin:$PATH`.

## What the model can and cannot do

Modelled: Cortex-M4F core, SysTick, 512 KiB flash through NVMCTRL (page/quadword writes,
block erase, region locks), PORT with pin configuration and peripheral muxing, EIC, EVSYS, TC0-7, DMAC, WDT, RSTC, the user
LED, three top buttons and the 5-way switch, SERCOM UARTs and SPI masters, the ILI9341 display, the microSD card.

**Not modelled** — this decides what firmware is worth running here. Unmodelled on-chip blocks
are `SAMD5_Stub` register files: accesses succeed, ready/sync bits look ready, the first access
to each offset is logged as `Not modelled: ...`, and nothing counts, transfers or raises an
interrupt.

- TCC and RTC timers. (The OpenTherm bus drivers of both firmwares do run: TC, DMAC, EIC and EVSYS
  are modelled. Use the `wio_terminal_ot_*.repl` boards to give them a bus partner.)
- USB is modelled, but nothing is plugged in at first: then USB serial output is silent and `while (!Serial)` hangs. See "USB" in `wio_terminal.md`.
  Firmware must log on **Serial1 / SERCOM2 UART** (for `rust_ot_wio`, the `log-uart` sink
  rather than RTT or semihosting).
- ADC: conversions are always ready and read 0.
- Accelerometer: bus transfers succeed but return zeros.
- Wi-Fi: `rust_ot_wio` connects and has TCP/UDP sockets, but every destination is 127.0.0.1 of this machine, and it listens
  only on loopback addresses. Keep it that way: the real MQTT broker and Home Assistant must stay out of reach. The
  C++ firmware's Wi-Fi uses SERCOM1, where nothing is connected. No QSPI flash is attached.
- In NVMCTRL: SmartEEPROM, user/aux pages, bank swap, security bit, ECC.

Practical uses: NVS / flash-layout logic (`rust_ot_wio` `nvs-samd`, the C++ `nvs_samd51`),
boot and clock bring-up, button-driven logic, and firmware built with a simulated bus
(`rust_ot_wio --features boiler-simulation`), as long as it logs over the UART.

## Status

M0 to M12 of the plan are done: both firmwares run with their real OpenTherm drivers against an emulated boiler
(and `ot_proxy` with an emulated thermostat). Open:

- M12, Wi-Fi: done for the Rust firmware only, including MQTT with a broker in Docker.
- M13, USB: works with the C++ firmware and a Rust example, and scripts can use it (U3); the egs probe's driver is next, in its repository. `platforms/boards/wio_terminal_usb_plan.md` says what is next.
- The C++ firmware needs a slower emulated core to run at a usable speed (`$mips` in `wio_terminal_cpp.resc`): its idle
  task never sleeps.

## References

- `~/projects/opentherm_project_spec/samd5x_datasheet/` — the SAM D5x
  datasheet as Markdown with a register index; use it when extending a peripheral model
  (`INDEX.md` explains how to look registers up by line range).
- Upstream conventions for the rest of the tree: `CONTRIBUTING.md`, `README.md`.

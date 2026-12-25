---
name: wio-terminal
description: Run and evaluate Wio Terminal firmware (rust_ot_wio, wio-viessmann-open-therm) in Renode - setup, building firmware, live session with an emulated boiler, MQTT broker and Home Assistant in Docker, tests, reading the log, what a pass proves. Use when the user wants to start, test, debug or demo the emulated board, asks "is the firmware working", or a start fails (dotnet not found, no MQTT, slow start).
---

# Wio Terminal in Renode

Run everything from the repository root. Details: `platforms/boards/wio_terminal.md`. To change a peripheral model, use the skill
`wio-terminal-model`.

## Rules

- **Leave this PC's network alone.** Follow "Network rules" in `CLAUDE.md`.
- The real MQTT broker, the real Home Assistant and real boards are off limits. `rust_ot_wio/tools/ha_sim/*.py` talk to the
  **real** Home Assistant by default: always pass `--ha http://127.0.0.1:8123 --token-cmd false` and set `HA_TOKEN`.
- Do not change the firmware repositories. Building in them is fine. Never print lines of a `Cargo.toml` that contain a URL
  (access tokens) or `include/*.local.hpp`.
- The user may have a session running. Look first (`docker ps`, `pgrep -fa Renode.dll`). Stop only what you started, and test with
  containers of your own: `MQTT_CONTAINER=... MQTT_PORT=0`, `HA_CONTAINER=... HA_PORT=8124`.

## Setup

```bash
# .NET: the system's `dotnet`. The tests also need: .venv (below), mtools, defmt-print, access to Docker (MQTT only)
[ -d .venv ] || (python3 -m venv .venv && .venv/bin/pip install -r tests/requirements.txt)
[ -f output/bin/Release/Renode.dll ] || ./build.sh          # about 2 minutes
tools/wio_terminal/build_rust_firmware.sh                   # all variants, or name some: sim hw_mfrq mqtt net_provision
tools/wio_terminal/build_cpp_firmware.sh                    # branch rust-bootloader-compat, committed only
tools/wio_terminal/build_usb_example.sh                     # the BSP's usb_serial_display
```

ELFs land in `output/wio_terminal/`. Rebuild after every firmware change: the tests run whatever is there.

## Which board file, which vector table

| Firmware | Board file | `$vtor` |
|---|---|---|
| Rust, simulated bus (`sim`) | `wio_terminal.repl` | 0x0 |
| Rust, real driver (`hw`, `hw_mfrq`, `mqtt`) | `wio_terminal_ot_boiler.repl` | 0x0 |
| Rust `ot_proxy` (`proxy`, `proxy_mfrq`) | `wio_terminal_ot_proxy.repl` | 0x0 |
| C++ `new_opentherm_env` | `wio_terminal_cpp.resc` with `$board=@platforms/boards/wio_terminal_usbtap_ot_boiler.repl` before `i` | 0x10000 |
| Arduino sketch, BSP default | `wio_terminal.repl` | 0x4000 |
| Prints over the debug probe (`net_provision`) | `wio_terminal_semihosting.repl` | 0x0 |

## The board

| Part | Where |
|---|---|
| OpenTherm boiler, right Grove | TX PB09, RX PB08, TC4 |
| OpenTherm thermostat, left Grove | TX PA17, RX PA16, TC2 |
| Log UART (Serial1, 40-pin header) | `sysbus.sercom2` |
| Wi-Fi RTL8720 | `sysbus.sercom0.rtl8720`, power pin PA18. C++ uses SERCOM1: nothing is connected there |
| Display ILI9341 / microSD | `sysbus.sercom7.lcd` / `sysbus.sercom6` |
| Buttons, 5-way switch | `sysbus.gpioC.button_a` to `button_c`, `sysbus.gpioD.switch_up`, `_down`, `_left`, `_right`, `_press` |

Firmware logs on Serial1, or on USB with a computer plugged in: "USB" in `platforms/boards/wio_terminal.md`.

## Live session with MQTT and Home Assistant

```bash
tools/wio_terminal/mqtt_broker.sh start
./renode --disable-xwt --console -e 'i @scripts/single-node/wio_terminal_mqtt.resc; start'
tools/wio_terminal/home_assistant.py start      # optional; http://127.0.0.1:8123, renode / renode
tools/wio_terminal/mqtt_broker.sh watch         # in another terminal
```

Wait for `Connected to 127.0.0.1:1883` (10 to 20 s; the start-up of the radio is slower than real time). When you are done:
`home_assistant.py stop`, `mqtt_broker.sh stop`, `quit` in Renode.

| Do | Working firmware |
|---|---|
| `sysbus.boiler SetValue 25 0x3780` | `state` shows `"water_temp_c":55.5` |
| `mqtt_broker.sh pub wio_opentherm/wio_ot_02524e444501/cmd/ch_setpoint 52` | `sysbus.boiler GetValue 1` is `0x3400` |
| the same with `99` | `cmd_result` has `out_of_range`, the boiler value stays |
| `sysbus.boiler IgnoreRequests 1` | one `OT-FAIL` with `st=CTMO` or `NOEDGE`, then it goes on |
| `sysbus.boiler FrameErrors` | 0 |
| `sysbus.sercom7.lcd SaveScreenshot @/abs/lcd.png` | shows the same values |

The boiler heats in this session (`$simulate=false` before `i` for fixed values): enable heating with button A or
`cmd/ch_enable true`, then watch `sysbus.boiler Flame`, `FlowTemperature`, `BurnerStarts`; `TapFlow 6` draws hot water. After
`SetValue 25` the temperature goes on from there. `emulation SetGlobalAdvanceImmediately true` runs faster than real time.

C++ firmware with a heating boiler: `wio_terminal_cpp_boiler.resc`. It needs a boiler that reports CH mode while heating is enabled
(`ChModeFollowsEnable`), otherwise it heats once at most; whether the real boiler does that is not measured. Do not take
`wio-viessmann-open-therm/wio_logs_*.log` as evidence: they show the old simulator, not the boiler.

Values are f8.8: degrees times 256. Judge by what reached `sysbus.boiler`, not only by what the firmware reports.

Normal in the log: `OT-FAIL ... st=UNKID` (the emulated boiler does not have that ID), `Time sync failed: no reply` (no time
server), `Not modelled: ...`.

For scripted sessions pipe commands into `./renode --disable-xwt --console --plain`, and wait with `emulation RunFor "5"` or outside
Renode: the monitor's own `sleep` stops the emulation.

## Tests

```bash
tools/wio_terminal/run_tests.sh      # everything, 2 to 4 minutes, 5 suites at once (about 1.2 GB each)
PATH=$PWD/.venv/bin:$PATH ./renode-test tests/platforms/wio_terminal_rust_mqtt.robot   # one suite
```

Reports are in `output/wio_terminal/results`. The MQTT suites start their own broker on a free port and are skipped without Docker.

## What a pass proves

Boot, control logic, driver timing in virtual time, protocol, UI, reconnects. It does **not** prove electrical behaviour, real Wi-Fi,
the behaviour of the Viessmann boiler (the emulated one has a simple thermal model, no faults or safety logic) or long runs. Say so when reporting:
"ready for a bench test", never "works on the hardware".

## Problems

| Symptom | Cause |
|---|---|
| `dotnet: command not found` | no .NET 10 SDK, neither the system's nor in `~/.dotnet` |
| C++: `Capture timeout (edges: 0)`, no boiler | built from another branch, for example `ot_mfrq_design`. Why it receives nothing there is not known |
| `No such file or directory: 'mtype'` | `mtools` is not installed |
| No connection after 30 s | broker not running or on another port: `$mqttport=...` before `i`, or `MapPort 1883 <port>` |
| Firmware does nothing | wrong `$vtor`, or it waits for USB `Serial` |
| Emulation very slow | a busy loop in the firmware: lower `cpu0 PerformanceInMips` (40 for Wi-Fi, 20 for the C++ firmware) |
| MQTT build does not link | it needs the release profile (the debug build is too big for the flash); the script does that |
| Broker drops the session | the emulation was paused for more than 90 s; the firmware reconnects |

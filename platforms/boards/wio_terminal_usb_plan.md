# USB of the Wio Terminal: the model, and W7 of the egs probe

**Status 2026-12-25:** U0 to U6 done. What is left is [for a board](#later-on-a-board-for-gate-b).
**Decided by the owner on 2026-12-25:** the firmware is built with `opt-level = "z"`, [for its size](#the-size-of-the-firmware).

**Goal:** a computer on the emulated Wio Terminal's USB port, and the egs probe's firmware as a CMSIS-DAP probe with serial ports on it.
This is M13 of `wio_terminal_emulation_plan.md` and W7 of `~/projects/embedded_gdb_server/docs/plan/phases/W-wio-terminal.md`. Both were on
hold by the owner's decision of 2026-12-24; the owner asked for this plan on 2026-12-25.

| | Repo | Branch, folder |
|--|------|----------------|
| U0 to U3: the model, the computer | This one | `wio-probe`, `~/projects/renode-wio-probe` |
| U4 to U6: the firmware, its scenarios | `~/projects/embedded_gdb_server` ("egs" here) | A new branch `wio-usb` from `main` |

## Rules

Those of section 1 in `wio_terminal_emulation_plan.md` and the network rules in `CLAUDE.md` hold. The most important ones, and what is
different here:

1. One step per session, one commit per step. Each begins with a test that is seen to fail.
2. **The model first runs firmware that works on real boards** (U2), and only then ours. Who writes both sides makes the same mistake twice.
3. Nothing under `src/` changes. New files: `platforms/cpus/atsamd5x/SAMD5_USB*.cs`, `platforms/boards/wio_*usb*.repl`,
   `tests/peripherals/SAMD5_USB*.robot`, `tests/platforms/wio_terminal_*usb*.robot`.
4. **No USB/IP.** Renode's server listens on all interfaces, and the PC's side needs root and a kernel module.
5. Registers come from the datasheet, chapter 38. The text was made from a PDF: some reset values in its tables are wrong ("2" for a single
   bit). In doubt compare with the PAC and the two drivers under [Sources](#sources).
6. Do not say that something works on a board. Nothing here has run on one.

## What was found

Read in the sources on 2026-12-25. Two things were run: four scenarios of `check-wio.py` on this branch (`starts`, `swd_target`, `settings`,
`network`: all pass), and the builds for [the size](#the-size-of-the-firmware).

- **`USBDeviceCore` is not the base for this model,** though W7 says so. `USBEndpoint.cs` says it is only for devices that exist entirely
  in C#; a controller that a CPU talks to implements `IUSBPipe*` itself. **The model to learn from is `STM32_USB.cs`.** `NRF_USBD.cs` and
  `Cadence_USB.cs` answer some requests in place of the firmware: do not copy that.
- **The USB interface in our Renode has no NAK for writes, no STALL and no bus reset.** A packet written while the firmware is
  busy is lost in `STM32_USB.cs`. Upstream added NAK and STALL (`RequestResult`) on 2026-12-23; `dev/master` has it. We stay on our version:
  the update brings 384 commits and seven other submodules under all other models (tried: conflicts only in `tests/tests.yaml` and
  `.vscode/settings.json`). Its interface is asynchronous now (`Chain`), so the adapter would be written again; the rest of the design stays.
- **`SetupRead` waits for as many bytes as were asked for.** A string asked for with 255 bytes would never end. The adapter must override it: a
  packet shorter than the maximum ends the transfer.
- **`USBHost` never resets the bus,** but the Arduino core sets up endpoint 0 only in its reset interrupt. The adapter has to make that reset.
- `USB_UART.cs` is a ready computer for one serial port: it enumerates, sets DTR and passes characters on.
- egs: `egs_app::usb` runs on any `embassy_usb` driver (0.2 of the trait) and is used by two chips. **Only the driver is missing.** The HAL's driver
  is for another crate, `usb-device`. The chip has 8 endpoints each way, so the port for the probe's log fits, too.
- egs: `scripts/esp_usb.py` is a computer in Python with everything the scenarios need. Only its `transfer()` depends on the emulator.
- **The probe's 48 MHz clock is not accurate enough for USB on a board.** USB needs 0.25 %. The HAL corrects the DFLL by the computer's
  frames only with its feature `usb`, which the probe does not have. Renode cannot show this.

### The size of the firmware

Measured 2026-12-25 with `egs_app::usb` on a driver without registers, whose answers come from volatile memory. A real driver adds some KB.

| Build | Flash | RAM |
|---|---|---|
| Now, without USB | 191.1 KB | 118.4 KB |
| USB, the target's serial port | 207.1 KB | 123.8 KB |
| The same and the probe's log port | 208.9 KB | 124.5 KB |
| The same, `opt-level = "z"` for everything | **196.1 KB** | 124.5 KB |
| The same, "z" only for `embassy-usb` and `egs-app` | 209.9 KB | 124.5 KB |

**From 208 KB on the firmware reaches into the flash's second bank,** and the CPU can stand still while that is written, in updates and
settings. The most that fits is 224 KB. So with "s", as now, USB passes the first limit; without the log port, too, once the driver is real.
**Decided: "z".** It costs no speed worth mentioning ([U4](#u4--the-driver)), and with the finished driver the firmware has 200.9 KB.

## Design

```
 usb: SAMD5_USB                       usbPort: SAMD5_USBPort
 ┌───────────────────────────────┐    ┌──────────────────────────┐   one of the two:
 │ registers, 4 interrupt lines  │    │ the computer's side:     │ ┌─ usb_uart: USB_UART (upstream) ── terminal tester
 │ descriptors and data in RAM   │    │ address, toggles,        ├─┘    for known firmware, U2
 │ bus side: reset, SETUP, IN,   ├────┤ packets, NAK, time       ├─┐
 │ OUT → ACK, NAK, STALL, none   │    │ whole transfers          │ └─ Transfer, Result ── monitor ── check-wio.py
 └───────────────────────────────┘    └──────────────────────────┘      for the probe, U3 on
```

- **The bus side of the model is transactions, as on the wire:** each with address, endpoint and data toggle; the answer is ACK, NAK, STALL or
  none. The rules of the datasheet (38.6.2.6 to 38.6.2.9) are there, once. After a NAK the computer waits for an event "bank ready"
  instead of asking again and again.
- **The socket is one peripheral for both kinds of computers.** For Renode's own it is an `IUSBDevice`; for scripts it has commands for the monitor. No socket of this PC, and time is only
  the board's: the same as `Board.dap()` in `check-wio.py` does with the link in RAM.

  | Command | |
  |---------|--|
  | `Transfer endpoint setup data length ms` | Bytes in hex. Begins a control, bulk or interrupt transfer, returns its number |
  | `Result number` | `pending`, `ok <hex>`, `stall`, `timeout` (NAK until then), `silent` (no answer at all), `gone` (no device) |
  | `Plug`, `Unplug`, `BusReset`, `Connected`, `Resets` | The cable; a reset in the middle; is there a device that was reset; how many resets so far |

  It resets the bus when the device attaches, and takes the new address when the status stage of SET_ADDRESS is through, not before.
- **Time:** a transaction takes its bytes at 12 Mbit/s, at most 19 bulk packets of 64 bytes in a frame of 1 ms. The SOF interrupt comes only
  if it is enabled; `FNUM` is calculated from the time.
- **The model is strict and counts:** buffer not in RAM or not aligned to 4 bytes, a packet to another address, a wrong toggle, a SETUP while
  `RXSTP` is still set, interrupts enabled on an endpoint that is off. `Errors` shows it, and every scenario ends with 0.

## Steps

```
U0 ── U1 ── U2 ── U3 ── U4 ── U5 ── U6          later, on a board: gate B
└──── this repo ─────┘  └──── egs ────┘
```

### U0 — The worktree can run its tests

Done 2026-12-25. Nothing in the models was changed.

- [x] `defmt-print` 1.2.0 and a `.venv` from `tests/requirements.txt`. .NET is the system's (10.0.116).
- [x] The paths of the moved checkouts, in the documents, the skills and `build_rust_firmware.sh`. All firmware images built.
- [x] `run_tests.sh` of both boards and `check-wio.py`.

| Tests | Result |
|---|---|
| `tools/wio_terminal/run_tests.sh` | All pass, but for 3 tests in the two MQTT suites, which are **skipped: this user has no access to Docker** |
| `tools/pico_w/run_tests.sh` | All pass |
| egs, `scripts/check-wio.py` | All pass: 173 checks, 10 minutes with other work beside it |

What failed at first, and why:

- **The C++ firmware got no answer from the boiler:** `build_cpp_firmware.sh` took whatever branch was checked out, `ot_mfrq_design`. It takes
  `rust-bootloader-compat` now. Why the other branch receives nothing here was not looked into.
- **The SD card test needs `mtools`,** which is not installed (`sudo apt install mtools`). It passed with a copy unpacked in a temporary folder.
- **Five Pico W tests were older than the firmware** (egs `0589a55`, `9033d39`): `ex02` resets its target five times, `ex01` is bit-banged, the
  UART's counters are fields of `PORT`. The tests follow now, and the lockfile of `pio-reference`.

### U1 — The device model

Done 2026-12-25.

- [x] `tests/peripherals/SAMD5_USB.robot`, without firmware: the test writes registers and descriptors, and is the computer through the bus side.
- [x] `SAMD5_USB.cs` in place of the stub `usb` at `0x41000000`, `[0-3] -> nvic@[80-83]`: 80 everything else, 81 SOF, 82 TRCPT0, 83 TRCPT1.
- [x] Registers: `CTRLA`, `SYNCBUSY` (always 0), `QOSCTRL` and `PADCAL` (stored), `CTRLB`, `DADD`, `STATUS`, `FNUM`, `INTENCLR/SET`, `INTFLAG`,
      `EPINTSMRY`, `DESCADD`, and for each endpoint `EPCFG`, `EPSTATUSCLR/SET`, `EPSTATUS`, `EPINTFLAG`, `EPINTENCLR/SET`.
- [x] In RAM: `ADDR`, `PCKSIZE` with multi-packet transfers and `AUTO_ZLP`, `STATUS_BK`.
- [x] Bus reset clears what 38.6.2.4 lists: `EPCFG` of all endpoints but 0, `DADD`, the endpoints' interrupts and stalls. **Not in the list:** the
      toggles, `BK0RDY` and `BK1RDY`. The model keeps them, so a driver that forgets them is caught.
- [x] SETUP (38.6.2.6): sets both toggles and `BK0RDY`, clears `BK1RDY` and both stalls. OUT with a wrong toggle: ACK, and the data is dropped.
- [x] After a packet shorter than the maximum the chip writes the CRC into the buffer, too: up to 2 bytes. The model does so.
- [x] Unplugged: SUSPEND after 3 ms, as the USB specification has it. Plugged in again: WAKEUP, and a reset.

Not modelled, warned about once: host mode, low speed, isochronous, two banks for one direction, LPM, remote wake-up.

**Done when:** the test covers SETUP, IN and OUT, each with ACK, NAK and STALL; toggles; reset; all four interrupt lines. Without a computer the board behaves
as with the stub, and all tests of U0 pass.

**The tests:** 22. The suite failed before there was a model. The model was then broken in eight places, one at a time, and each was noticed. SETUP
has no NAK and no STALL: the chip takes it or, with `RXSTP` still set, does not answer.

**Beyond the plan:** the unmodified C++ firmware, on the board without the tap, was asked by hand for its descriptors. It gives them (`2886:802D`, 75 bytes of
configuration), and a STALL for an unknown one; `Errors` 0. So the interrupts arrive and the Arduino core works with the model as far as that.

**All tests of U0 pass,** but not all at the first try: with other work on this PC, two of the Pico W's and two checks of `check-wio.py` (`network`, `uart`) ran out of
their time in seconds of the real clock. Alone they pass, the two scenarios three times of three; with the old stub one of two such runs failed, too.

**Found on the way:**

- **The datasheet and the Arduino core disagree about `MULTI_PACKET_SIZE`.** After each sent packet the chip adds its length there, says 38.6.2.10. The core never clears the
  field for bulk endpoints; then each packet but the first would be empty, and it works on real boards. So the model leaves the field alone
  if the transfer is one packet. Our driver has to write 0 each time, which is right in both cases.
- **`EPSTATUSCLR` and `EPSTATUSSET` read as 0.** The core changes them with read-modify-write: if they showed the status, that would clear all of it.
- **A device that is plugged in, but not reset yet, sees a suspend,** too: no frames for 3 ms. A driver has to live with SUSPEND before the first reset.

### U2 — Known firmware

Done 2026-12-25. Both drivers work unmodified, with `Errors` 0.

- [x] The adapter, `SAMD5_USBPort.cs`: a device of its own that holds the model. It resets the bus, learns the size of endpoint 0, keeps address and toggles, waits after a NAK,
      and gives each packet its time. `wio_terminal_usb_serial.repl` adds it with `usb_uart` to any of the boards.
- [x] **The Arduino core** (`wio_terminal_cpp_usb.robot`): the C++ firmware's log over its real `SerialUSB` is, from the first character on, the same as the tap shows.
- [x] **The HAL's driver** (`wio_terminal_usb_echo.robot`): `usb_serial_display`, built by `build_usb_example.sh` from `git archive d9c46676`. Text sent to it is on the screen, pixel for pixel
      like the same words that the firmware draws itself; also text of more than one packet.
- [x] `run_tests.sh` runs both.

**What they corrected in the model:** an empty packet with an old `MULTI_PACKET_SIZE` was counted as an error. The Arduino core sends its status stages like that.

**Not covered by them:** a STALL of a data endpoint, unplugging in the middle, a device that comes back after a reboot (`USB_UART` does not enumerate it again). These are for U3's own host.

### U3 — A computer for the scenarios

Done 2026-12-25.

- [x] No `SAMD5_USBTestHost.cs`, as planned at first: `SAMD5_USBPort.cs` has the commands. Two copies of the same rules for toggles, packets and NAK would have been the
      alternative, and only one of them tried with known firmware. `wio_terminal_usb_port.repl` adds it to any of the boards, so there is no `wio_probe_usb.repl`.
- [x] Its tests: `SAMD5_USBPort.robot` without firmware (packets, timeouts, a stall, silence, a device that goes and comes back), and
      `wio_terminal_usb_host.robot` with `usb_serial_display`: enumeration, strings with 255 bytes asked for, a STALL for an unknown request.
- [x] egs, first commit of `wio-usb`: W7 off hold. `scripts/usb_host.py` has the part for all boards, `esp_usb.py` that for esp-emu.
- [x] For Renode: `WioUsb` in `wio.py` for a board that runs, `Board.usb` in `check-wio.py` for one that is a script. Both were tried with `usb_serial_display`; the
      first scenarios that use them come with the driver.

**Found on the way:** a device can refuse a string in a language that it does not have (atsamd-hal's example has only 0x0009). `string()` asks for the languages first now, as computers do.

### U4 — The driver

Done 2026-12-25. The firmware itself does not use it yet: that is U5.

- [x] **`opt-level = "z"`** ([decided](#the-size-of-the-firmware)), for all of it. By the board's own time, "z" against "s": the wire 5 % slower at 1 MHz, 28 % faster at 4 MHz, 1 % slower with the
      clock not timed; a round trip over Wi-Fi 5.06 ms instead of 5.02. Size: 179.2 KB instead of 191.1. **With the driver, USB and both serial ports, tried in a copy: 200.9 KB,** RAM 126 KB.
- [x] `firmware/wio-terminal/src/usb.rs`: `Driver`, `Bus`, `ControlPipe`, `EndpointIn`, `EndpointOut` on the PAC. Three interrupts at `priority::TASKS`, not four: nobody wants the start of each frame.
- [x] `src/bin/check-usb.rs`: the device of `egs_app::usb` with an echo instead of the engine, which can be told to be busy.
- [x] The clock, `src/dfll.rs`: our own code, not the HAL's feature `usb`, which also brings `usb-device`. In the datasheet's order: the USB comes on right after it.
      Without a computer CPU, time and both UARTs run as before: the factory's setting is put back after the multiplier was written, and stays while there are no frames.
- [x] Here: `BusReset` of the emulated computer, with a test.

What the driver has to do right, each from the datasheet or a working driver:

| | |
|--|--|
| SETUP | Copy the 8 bytes, clear `BK0RDY`, which it has set, too, or the data or status packet after it gets a NAK for ever; then `RXSTP`: until then the chip does not overwrite them |
| SET_ADDRESS | Write `DADD` only after the empty status packet has gone (`TRCPT1`) |
| Bus reset | Endpoints 1 to 7 are off: set up `EPCFG` again, then their interrupts, in this order. Also those of endpoint 0. Clear `BK0RDY`, `BK1RDY` and the toggles: an old answer must not go to the new session |
| OUT | `BK0RDY` says that there is data, not `TRCPT0`. Set `BYTE_COUNT` to 0, then clear `BK0RDY` |
| IN | `BYTE_COUNT`, `MULTI_PACKET_SIZE` 0, then `BK1RDY`. `AUTO_ZLP` off: a CMSIS-DAP answer of 64 bytes must not be followed by an empty packet |
| Toggles | To 0 when an endpoint is enabled, and when its stall ends |
| Reads and writes that are dropped | embassy cancels them: no packet may be lost or sent twice |

**Done when:** `check-usb` enumerates, echoes 1,000 packets of 0 to 64 bytes each way, survives a reset of the bus in the middle and unplugging, with `Errors` 0. **It does:** scenarios
`usb_driver` and `usb_driver_resets`, which failed without the driver. Each packet is asked for as soon as the bus is free, on both interfaces at once.

**Each line of the table was broken on purpose,** in 17 ways. 15 were noticed, two of them only after the scenarios were made sharper (all places for requests taken during a reset, a packet before an
endpoint is halted). The other two do no harm: keeping an old `SUSPEND` over a reset, as `WAKEUP` clears it, and not waking the endpoints at a reset, as they are woken when they are switched on.
**No test can see one thing:** that the 8 bytes are copied before `RXSTP` is cleared. Here nothing comes between the two.

**All other tests pass:** `check.sh`, the Wio Terminal's set here, and `check-wio.py`, where one check of the LED failed in the full run: it looked 12 times as fast as it could, which can be less than a
blink. It waits for both states now, and passes alone. Not run again: the Pico W's set and `check-esp.py`, whose code has not changed.

**Found on the way:**

- **The fine step of the DFLL has to be 10 in USB recovery mode** (table 54-68, note 1), for 0.25 % within 11 ms after a resume. The HAL and the Arduino core both write 1. We follow the datasheet;
  a board has to show it.
- **"z" showed a weakness of the target's UART:** at 3 Mbaud its reader took all of the CPU, and nothing above the engine nor the engine itself went on. It paused only when it had found nothing, and a
  look took longer than a byte. It pauses after each look that empties the ring now. So **measuring the wire and a round trip was not enough** to judge a build setting; the scenarios found it.
- **A reset can be missed.** While the engine is busy the task that reads requests waits for room. If the computer has reset the bus and chosen the configuration again before that, the endpoint is
  on again, and an answer to the old session would go to the new one. So an OUT endpoint counts how often it was switched on. The drivers of the Pico W and the S3
  do not (read in their sources, not tried): the S3's only looks whether the endpoint is on, and in the Pico W's a read does not end at all when the bus is reset. Not changed here.

### U5 — The probe on the cable

Done 2026-12-26. The firmware has 200.7 KB with it, and 126 KB of RAM.

- [x] `firmware/wio-terminal/src/cable.rs`: the device of `egs_app::usb` and both serial ports, in the executor above the engine. Not in the build with the link in RAM, whose USB half would
      take the answers: that goes in U6.
- [x] Scenario `usb`, the counterpart of the one in `check-esp.py`: a blank board, enumeration, INFO, full packets, the network by `egs wifi set`'s bytes, joining, the
      hub and the allowed hosts; the engine belongs to one link at a time.
- [x] Scenario `usb_serial`: rate and data of the target's UART both ways with `wio_probe_uart.repl`; the probe's log on the second port, each time from its start on. While the engine blocks for a
      second (`DAP_SWJ_Pins` with something that holds nRESET low), the device answers and 500 bytes go each way.
- [x] Scenario `usb_debugging`: a target debugged over USB (`wio_probe_dummy.repl`) while a client on Wi-Fi reads the log.
- [x] The screen says `Debugger  on USB`. It knew only those on the network, and would have said "nobody".

**Done when:** those pass, and all scenarios from before. **They do:** 34 scenarios with 240 checks in one run, and `check.sh`.

**Speed, by the board's time in Renode:** 56 bytes of the target's RAM in each packet, as fast as they are asked for: 140 KB/s. An echo of 63 bytes: 4,600 a second. On a board the CPU waits for
its flash, and the wire has a clock, so both will be less.

### U6 — The rest of W7

Done 2026-12-26.

- [x] `egs firmware trust` and an update over USB, by the bytes that `egs` sends: 3,545 packets, confirmed over USB. `reboot`, and `reboot --bootloader`: the answer comes first, then the computer sees
      the device go, and come back. Scenario `usb_update`. All of it worked with the firmware of U5.
- [x] Unplugged while debugging: the engine lets go of the target within 10 ms, as when a TCP client goes. Scenario `usb_unplugged`, which failed before. The device sees only that the bus is
      silent (SUSPEND), so a computer that goes to sleep looks the same: its debugger has to connect again. It is in `egs_app::usb`, so the Pico W and the ESP32-S3 have it, too.
- [x] The USB half of `ramlink.rs` is gone, and what takes a cable goes over the cable: in `settings`, `debugging` and `update_refused`. The TCP half stays: its times do not depend on the PC.
- [x] Documents, here and in egs. `egs` no longer says that this board has no USB.

**Done when:** `check.sh`, `check-wio.py`, `check-esp.py` and both sets of tests here pass. **They do:** 36 scenarios of `check-wio.py`; in its full run two checks
still expected what was so before U6, and pass since they were corrected. Here 193 and 67 tests.

**Found on the way:** `check-esp.py` sometimes gets no answer within 3 s right after the emulated S3 has started again (scenarios `update`, `power_cut`). It is not from this work: with the
firmware from before U6 it happened in 3 of 4 full runs, with the one after it in 2 of 7. **It was the check, not the probe:** it took a line from before the restart for the new one, and asked while the probe was
still booting. Corrected in egs on the same day, branch `check-esp-restart`.

**Left open:** a serial port that was open when the cable went counts as open until the next computer comes.

## Later, on a board: for gate B

- Enumerates on Linux, Windows and through a hub, with the bootloader before it. Accuracy of the clock with and without a computer.
- The real `egs` and stock probe-rs over the cable: `egs bench`, an hour without an error. In Renode only the bytes they send are tested, not the
  programs themselves.
- What `MULTI_PACKET_SIZE` holds after a packet was sent ([U1](#u1--the-device-model)): read it once with a debugger.
- Suspend, a sleeping PC, power from the header without a computer. The chip's errata for USB: not read yet.

## Risks

| Risk | What helps |
|------|------------|
| The model is right for our driver only | U2 first; `Errors`; two known drivers that work differently |
| The firmware gets too large | [Measured](#the-size-of-the-firmware): it does with "s", not with "z". Without the probe's own log port: 2 KB less |
| The clock is off on a board | Only gate B shows it. Code as in the HAL, which others use on boards |
| The C++ firmware is slow in Renode (its idle task never sleeps) | `$mips=20`, as `wio_terminal_cpp.resc` does |

## Sources

- Datasheet: `~/projects/opentherm_project_spec/samd5x_datasheet/`, `ch38-usb-*-functional.md` and `-registers.md`; interrupt lines in `ch10`; the clock in `ch28-*-functional.md`.
- Drivers that work on boards: `hal/src/peripherals/usb/d5x/bus.rs` in `~/projects/rusty_boiler_workspace/atsamd_wio`, and
  `~/.platformio/packages/framework-arduino-samd-seeed/cores/arduino/USB/` (`USBCore.cpp`, `SAMD21_USBDevice.h`).
- Renode, under `src/Infrastructure/src/Emulator/`: `Main/Peripherals/USB/IUSBDevice.cs`, `Peripherals/Peripherals/USB/` (`STM32_USB.cs`, `USBHost.cs`, `USB_UART.cs`).
- egs: `egs-app/src/usb.rs` and its tests, `scripts/esp_usb.py`, `scripts/wio.py`, the scenario `usb` in `scripts/check-esp.py`.

# Pico W board in Renode: milestone plan

**Goal:** develop and test the egs-probe firmware without hardware. The hub tests use the same board.
Each milestone ends with its own robot test, the full regression set and one commit. The release files run unchanged.

**Status 2026-12-24:** M0 to M8 and M10 done. M9 (USB) is on hold, M11 waits for a firmware that needs it. Requirements seen from outside, and what the firmware uses of each block, are in the firmware repo:
`~/projects/embedded_gdb_server/docs/plan/08-renode-requirements.md` (called "08" here).

## Rules for every step
1. One commit per step, on the branch `pico-w`. It has its own worktree, `~/projects/renode-pico-w`, because other work goes on in
   `~/projects/renode` at the same time.
2. Change only Pico W files: `platforms/cpus/rp2040/`, `platforms/boards/pico_w*`, `scripts/single-node/pico_w*`, `tools/pico_w/`,
   `tests/peripherals/RP2040_*`, `tests/platforms/pico_w_*`. Nothing under `src/`: copy an upstream model and change the copy.
3. Do not change the firmware repo to make it run. If it seems to need a change, stop and report it. Building it is allowed.
4. Registers come from the RP2040 datasheet, the SVD and working drivers (`embassy-rp`, `rp-pac`). Do not guess. Mark what was not checked.
5. Never throw from a register access: log once, return 0.
6. Do not weaken a check to make it pass, and do not claim that behaviour matches the hardware.
7. The platform loads without internet access, and nothing listens on other addresses than 127.0.0.1.
8. The rest is as in section 1 of `wio_terminal_emulation_plan.md`.

## What turned out differently
- **The `matgla` models are not used,** only read for comparison. Reading them showed too much that this firmware depends on: open-drain
  pins and changes of direction do not work, a core gets a spinlock twice, a watchdog reset clears the RAM (the log is there), timer
  interrupts cannot be switched off, and flash transfers run on a clocked thread, which their authors blame for hangs. All models
  here are written new, from the datasheet, the SVD and `embassy-rp`.

- **M10 needed no change in Renode.** The debug registers are worked out in the probe's machine and become halts, hooks and register accesses
  of the target. For single steps this reaches into private fields of Renode's cores, because the public functions pause the machine,
  which cannot be done in the middle of a time slice. If they are renamed, connecting the target fails with a message.
- **Found on the way:** Renode's `cortex-m4f` answers with the CPUID of a Cortex-M7 (`0x411FC272`). The probe gets the chip's own.
- **Real time, as 08 asks (RT1):** two probes for ten minutes, 5870 questions, none lost, at worst 1.5 % off over 10 s, on a computer that
  was busy with other things. Not kept with a target that never sleeps, see `pico_w.md`.
- **`ping` is not answered,** although 08 asks for it (RN6 and the first check of level 1): the firmware's network stack is built without
  that (`auto-icmp-echo-reply` of smoltcp), and the bench has seen the same ("the probe never answers ping", trace of 2026-12-19). The
  tests measure the discovery question instead: about 2 ms.
- **Waiting for the flash is skipped, not simulated.** The boot ROM asks for its status thousands of times during an erase, which made a
  swap of two images 80 times slower than real time. The core now gets the time of its wait at once.
- **PIO speed, measured in M5:** 2.7 million instructions per second of this PC's time, with moving pins and DMA. The Wi-Fi chip's
  firmware (3.7 million) takes 1.3 s. Virtual time stands still meanwhile, so no time limit of the driver is touched. No shortcut needed.
  With the Wi-Fi chip's model and the driver, switching the chip on takes 1.5 to 4 s of real time.

## Choices
- **Renode, not RP2040Sharp.** I found no USB access from outside, GDB on core 0 only, flash writes by hooks, and a BUSL licence. The SAMD51 target is already here.
- **Start from `matgla/Renode_RP2040`** (changed, see above; MIT, last changed 2026-12-05, so not frozen): clocks, SIO, timer, DMA, flash, UART, GPIO, watchdog. Copied at a fixed commit, then corrected.
- **Our own PIO model in C#.** Theirs is a native library, clocked as an extra CPU, with no DMA or interrupts connected. Ours runs real PIO instructions until the program blocks.
- This differs from 08, which suggests interpreting the FIFO words: PIO programs under development must run too.
- **USB stays an idle stub:** the firmware starts with nothing connected. So network and hub settings are written into the flash image by a small tool that uses the firmware's `egs-settings` crate.
- New files only: `platforms/cpus/rp2040/`, `platforms/boards/pico_w*`, `tools/pico_w/`, tests. `src/` and the firmware repo stay untouched.

## Part A: a board to develop on
- **M0 Base.** Branch `pico-w`, this plan as `pico_w_emulation_plan.md`, copied models, boot ROM fetched by script with a checksum. *Done:* `ex01` logs its first line, without internet.
- **M1 The probe starts.** `egs-boot`, then `egs-probe`: both cores, FIFO interrupt, spinlocks, timer, random bits, flash ID, idle USB. *Done:* log shows the serial number and "no network set"; core 1 is alive.
- **M2 Daily use.** `tools/pico_w/run.sh` as a cargo runner: decoded log, GDB on both cores, test keywords. *Done:* breakpoint hit on each core.
- **M3 Flash and restarts.** Erase and write as NOR flash, the settings tool, update and rollback, watchdog, RAM kept. *Done:* `EGS_HANG_CORE1` causes a reboot and the old log is still there; the firmware reads a name set by the tool.
- **M4 UART1.** Receive timeout, error flags, baud rate; bit-level signal on GP5. *Done:* driver test at several rates; autobaud is checked end to end in M7.

## Part B: probe functions
- **M5 PIO and DMA.** All nine instructions, FIFOs, interrupts, DMA requests. *Done:* `swd.pio` and `jtag.pio` give the same bits as `tools/pio-swd-sim`.
- **M6 SWD target, simple.** SW-DP and MEM-AP inside the probe's machine, with memory and ID registers, WAIT and FAULT on request. *Done:* `ex02` reads the IDs and passes its stress test.
- **M7a Wi-Fi chip.** CYW43439 at command level: chip start, LED, join, wrong password, missing network, lost link, hang. Ethernet frames go to a switch inside Renode. *Done:* a robot test sees the DHCP request with the probe's name. No TAP, no container.
- **M7b Wi-Fi network.** A TAP on that switch, only inside the container. *Done:* DHCP lease, `egs info`, UART and log over TCP.
- **M8 Launcher.** Options and control socket as in 08. *Done:* the level 1 and 2 checks of 08, with two probes for 10 minutes at real-time speed.
- **M9 USB device: on hold** until you say otherwise. Nothing else depends on it.

## Part C: complete
- **M10 Real target.** The SAMD51 machine behind SWD: halt, step, registers, breakpoints, reset, flash. *Done:* `egs flash --verify`, `egs run`, GDB (level 3 of 08).
- **M11 Rest of the board,** only when a firmware needs it: PWM, ADC, I2C, SPI, RTC, JTAG target.

## Main risks
- **Speed:** each Wi-Fi start loads 231 KB, about 3.7 million PIO instructions. Measured in M5. Fallback: a shortcut for PIO0 only.
- **M10 is the least certain:** Renode only logs halt and step requests made through the debug registers.
- Timing is not cycle-exact. SWCLK limits, signal quality, radio and throughput stay on the bench.

## Decided on 2026-12-24
1. **TAP** (left to me, may change later): only inside a container started with `--network none`, never on the PC. The container gets `/dev/net/tun` and `NET_ADMIN`, and is stopped after the test. The rule in this repo's `CLAUDE.md` gets this one exception, in M7b.
   - Easy to change: only M7b and M8 know about the TAP. The Wi-Fi model hands its frames to Renode's switch, so another end can take its place.
2. **USB/IP:** no for now.
3. **Order:** Wi-Fi first. USB on hold.

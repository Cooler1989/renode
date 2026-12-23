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

Nearly everything in the tree is upstream code. Unless the task is explicitly about
Renode itself, confine changes to the Wio Terminal files below.

## Local additions

| File | Purpose |
|---|---|
| `platforms/boards/wio_terminal.repl` | board description: core, SysTick, flash + NVMCTRL, PORT, LED, buttons, UARTs |
| `platforms/boards/wio_terminal.md` | **the documentation for all of this — read it first** |
| `platforms/boards/wio_terminal_nvs_requirements.md` | (untracked) requirements the NVMCTRL model was written to |
| `platforms/cpus/atsamd5x/SAMD5_NVMCTRL.cs` | flash controller + flash array model, compiled when the platform loads |
| `scripts/pydev/samd5-clocks.py` | makes clock/oscillator status registers report ready |
| `scripts/pydev/samd5-sercom-sink.py` | SPI/I2C SERCOMs: transfers complete at once, data discarded |
| `scripts/single-node/wio_terminal.resc` | loads the board and an ELF |
| `tests/platforms/wio_terminal.robot` | smoke test: waits for a line on Serial1 (needs your ELF) |
| `tests/peripherals/SAMD5_NVMCTRL.robot` | flash controller tests, no firmware needed |
| `tools/export-patches.sh` | exports the local commits as `git am` patches |

The local commits sit on `master`, ahead of `origin/master`; `wio_terminal.repl` also has
an uncommitted change (the `include` path of the NVMCTRL model). Don't reset or rebase
without exporting first.

## Commands

```bash
./build.sh                                   # build Renode (output/ already contains a Release build)

# Run a firmware image
./renode -e '$bin=@/abs/path/app.elf; i @scripts/single-node/wio_terminal.resc; start'
# image linked at 0x0 (the Rust firmware's default layout): set $vtor=0x0 before `i`

# Tests
./renode-test tests/peripherals/SAMD5_NVMCTRL.robot
./renode-test tests/platforms/wio_terminal.robot \
    --variable ELF:/abs/path/app.elf --variable EXPECTED_LINE:"Hello"
```

Useful monitor commands (GDB server, button presses, LED state, tracing a boot hang) are
listed in `platforms/boards/wio_terminal.md`.

## What the model can and cannot do

Modelled: Cortex-M4F core, SysTick, 512 KiB flash through NVMCTRL (page/quadword writes,
block erase, region locks), PORT GPIO with the user LED, three top buttons and the 5-way
switch, SERCOM UARTs.

**Not modelled** — this decides what firmware is worth running here:

- TC/TCC/RTC timers and the EIC. The OpenTherm bus drivers of both firmwares (timer
  capture + DMA, EIC → EVSYS routing) therefore cannot run; an Embassy time driver built
  on a TC never fires — use a SysTick-based one.
- USB. USB serial output is silent and `while (!Serial)` hangs. Firmware must log on
  **Serial1 / SERCOM2 UART** (for `rust_ot_wio`, the `log-uart` sink rather than RTT or
  semihosting).
- ADC, LCD, accelerometer, microSD, QSPI flash, the RTL8720D Wi-Fi coprocessor: bus
  transfers succeed but return zeros.
- In NVMCTRL: SmartEEPROM, user/aux pages, bank swap, security bit, ECC.

Practical uses: NVS / flash-layout logic (`rust_ot_wio` `nvs-samd`, the C++ `nvs_samd51`),
boot and clock bring-up, button-driven logic, and firmware built with a simulated bus
(`rust_ot_wio --features boiler-simulation`), as long as it logs over the UART.

## References

- `~/projects/rusty_boiler_workspace/opentherm_doc_generic/samd5x_datasheet/` — the SAM D5x
  datasheet as Markdown with a register index; use it when extending a peripheral model
  (`INDEX.md` explains how to look registers up by line range).
- Upstream conventions for the rest of the tree: `CONTRIBUTING.md`, `README.md`.

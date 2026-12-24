---
name: wio-terminal-model
description: Add or change a peripheral model of the emulated Wio Terminal (SAM D51 blocks, display, Wi-Fi coprocessor, OpenTherm peer) in Renode, with its test. Use when firmware needs a block that is still a stub ("Not modelled: ..."), a model behaves differently from the datasheet, or a new device has to be connected to the board.
---

# Changing the Wio Terminal models

Section 1 of `platforms/boards/wio_terminal_emulation_plan.md` has the rules. The most important ones:

- Never edit `src/`. Copy an upstream model into `platforms/cpus/atsamd5x/` under a new name and change the copy.
- Registers come from the datasheet in `~/projects/rusty_boiler/opentherm_project_spec/samd5x_datasheet/` (start with `INDEX.md`). Do not
  guess. Where working firmware or Microchip's headers contradict it, follow them and say so in a comment.
- Never throw from a register access: log once, return 0.
- Do not weaken a check to make it pass, and do not claim that behaviour matches the hardware.
- If the firmware seems to need a change, stop and report it. It may be a real firmware bug.

## Steps

1. Find what the firmware does: `Not modelled:` lines in the log, then the driver source.
2. Write the model in `platforms/cpus/atsamd5x/<Name>.cs`, `SAMD5_WDT.cs` is a small example.
3. Connect it in `wio_terminal.repl` with `preinit: include @platforms/cpus/atsamd5x/<Name>.cs`, and remove the stub it replaces. Blocks are
   connected by GPIO lines (EIC to EVSYS to TC, requests to DMAC by TRIGSRC number), not by C# events.
4. The file is compiled when the platform loads, not by `build.sh`. Check it at once:
   `./renode --disable-xwt --console --plain -e 'mach create; machine LoadPlatformDescription @platforms/boards/wio_terminal.repl; quit'`
5. Write `tests/peripherals/SAMD5_<Name>.robot` without firmware (`SAMD5_WDT.robot` is the template) and list it in `tests/tests.yaml`.
   If a firmware uses the block, add a firmware test as `tests/platforms/wio_terminal_rust_<topic>.robot`, one topic per file so that
   the suites run in parallel.
6. Run `tools/wio_terminal/run_tests.sh`. Update `wio_terminal.md` and the tables in `CLAUDE.md`.

## What went wrong before

- `LimitTimer` handlers run at the exact limit time, clock resolution 1 ns.
- atsamd-hal sends SPI in 32-bit words with a length counter; a chip select released between bytes must not reset the SD card.
- DMAC `TCMPL` is also set after the last block without block action INT.
- A `CCBUFx` write on a capture channel must not leave `SYNCBUSY` set.
- RX of the OpenTherm bus idles low, TX idles high, for both firmwares.
- C# models cannot be serialized: run the tests with `CREATE_SNAPSHOT_ON_FAIL:False`, as `run_tests.sh` does.
- `BoilerThermalModel.cs` follows `boiler_simulation_ot_lib/doc/sim_model_reference.py`. Change the reference first (it is the owner's
  repository: ask), then the port, and compare both step by step.
- Emulation is held to real time. For long scenarios in tests: `emulation SetGlobalAdvanceImmediately true`.
- Arguments of Robot keywords are text: `${timeout * 4}` repeats it. Convert first.
- Host sockets (`RTL8720_ERPC.cs`) go to 127.0.0.1 only, in one place (`ToHost`), and listen only on loopback addresses (`ListenAddress`). Keep it that way.

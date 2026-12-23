# ATSAMD51P19A flash controller implementation request

Implement main-array flash programming and erase support in Renode for the
ATSAMD51P19A. Follow the device datasheet for register layouts, reset values,
command encoding and access semantics; ready-status stubs are not sufficient.

## Required device behaviour

- Map NVMCTRL at `0x41004000` and connect it to the main flash backing store.
- Expose 512 KiB of flash at `0x00000000`, with 512-byte pages, 16-byte
  quadwords and 8 KiB erase blocks. Report matching geometry in `PARAM`.
- Implement `CTRLA`, `CTRLB`, `PARAM`, `STATUS`, `INTFLAG`, `ADDR` and
  `SEESTAT` fields required for main-array access. Expose consistent
  boot-protection, region-lock and disabled SmartEEPROM state.
- Validate command keys and implement `STATUS.READY`, `INTFLAG.DONE`,
  write-one-to-clear flags and address/protection/programming errors according
  to the datasheet.
- Implement page-buffer clear (PBC), CPU word writes into the page buffer,
  automatic address tracking and quadword programming (WQW). Buffered writes
  must not change committed flash until a programming command executes.
- Implement block erase (EB), restoring the selected 8 KiB block to `0xFF`.
  Programming may only change bits from 1 to 0; preserve bytes outside the
  selected programming unit and unwritten bytes within the page buffer.
- Make committed contents available through ordinary memory-mapped reads.
  Initialize flash to erased contents (`0xFF`) before loading firmware.
- Preserve committed flash across MCU resets while resetting controller
  registers and volatile buffers according to the datasheet.
- Diagnose unsupported commands explicitly rather than reporting successful
  completion without implementing their effects.

## Acceptance tests

Add automated peripheral tests covering:

- Geometry reporting, register reset values and command-key validation.
- READY/DONE transitions, flag clearing and invalid/protected address handling.
- Buffer clear, partial quadword writes and writes across programming boundaries.
- Readback before and after commit, repeated programming and erase-before-rewrite.
- Block erase alignment and preservation of neighbouring blocks.
- Flash retention and controller/buffer reset behaviour across MCU resets.

## Out of scope

SmartEEPROM operation, auxiliary/user-row programming, bank swapping,
cycle-accurate operation timing, cross-process persistence and power-loss fault
injection may be implemented separately. Unsupported features must remain
explicitly distinguishable from supported operations.

*** Comments ***
The small example programs of embedded_gdb_server on the emulated Pico W, started by the real boot ROM.

*** Settings ***
Resource                        pico_w_common/pico_w.resource
Test Teardown                   Run Keywords  Test Teardown  AND  Remove Pico Files

*** Test Cases ***
JTAG Example Should Start And Read Ones
    Start Pico                  ${BUILD}/ex01.elf
    # Bit-banged, it takes 53 ms
    Run For                     0.1
    # Nothing is connected, and TDO has a pull-up
    Log Should Contain          ex01_pio_jtag_tap: starting  no TAP answers

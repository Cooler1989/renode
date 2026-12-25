*** Comments ***
SWD at the pins: the example ex02 of embedded_gdb_server drives swd.pio on PIO1 against an emulated target.

*** Settings ***
Resource                        pico_w_common/pico_w.resource
Test Teardown                   Run Keywords  Test Teardown  AND  Remove Pico Files

*** Keywords ***
Start Example
    [Arguments]                 ${board}=pico_w_dummy_target
    Execute Command             $board=@platforms/boards/${board}.repl
    Start Pico                  ${BUILD}/ex02.elf
    Execute Command             emulation SetGlobalAdvanceImmediately true

Counter Should Be
    [Arguments]                 ${name}  ${expected}
    ${value}=                   Execute Command  sysbus.swd ${name}
    Should Be Equal As Integers  ${value.strip()}  ${expected}

*** Test Cases ***
Should Identify And Reset The Target
    Start Example
    # It resets the target five times, 40 ms each
    Run For                     0.201
    Log Should Contain          DPIDR \ \ \ = 0x2ba01477  AP0 IDR \ = 0x24770011 \ BASE = 0x41003003  CPUID \ \ \ = 0x410fc241
    ...                         DSU DID \ = 0x60060301 \ SAMD51
    Log Should Contain          line low while asserted: true, high after release: true  (S_RESET_ST true)  nRESET: OK
    # SWCLK idles high, so the core is not trapped in reset
    Log Should Not Contain      CRSTEXT
    ${resets}=                  Execute Command  sysbus.target Resets
    Should Be Equal As Integers  ${resets.strip()}  5
    Counter Should Be           ProtocolErrors  0
    Counter Should Be           Faults  0

Should Pass The Stress Test
    Start Example
    Run For                     0.21
    # A target that is busy now and then: the driver tries again
    Execute Command             sysbus.swd InjectWait 3
    Run For                     0.11
    Log Should Contain          1000 kHz: 10000 ok, 0 errors  wait_retries: 3
    Counter Should Be           Waits  3
    Counter Should Be           ProtocolErrors  0
    # One bus error: counted by kind, and over after ABORT
    Execute Command             sysbus.swd InjectFault 1
    Run For                     0.12
    Log Should Contain          2000 kHz: 9999 ok, 1 errors  fault: 1

Should Report A Missing Target
    Start Example               pico_w
    Run For                     1.5
    ${log}=                     Read Log
    Should Contain X Times      ${log}  chip ID read failed  2

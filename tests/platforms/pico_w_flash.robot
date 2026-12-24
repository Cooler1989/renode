*** Comments ***
The probe's stored settings, and its restart when a core hangs.

*** Settings ***
Resource                        pico_w_common/pico_w.resource
Test Teardown                   Run Keywords  Test Teardown  AND  Remove Pico Files

*** Variables ***
${BOOT}                         ${BUILD}/egs-boot.elf
${PROBE}                        ${BUILD}/egs-probe.elf
# egs-update/src/layout.rs
${SETTINGS_SECTOR}              0x1FF000

*** Test Cases ***
Probe Should Read Its Settings
    ${settings}=                Create Binary  b''
    ${made}=                    Run Process  ${BUILD}/egs-make-settings  -o  ${settings}  --name  sim-1  --allow  10.3.0.0/16  --allow  10.1.0.7
    Should Be Equal As Integers  ${made.rc}  0  ${made.stderr}
    Start Pico                  ${BOOT}  ${PROBE}  ${settings}@${SETTINGS_SECTOR}  log_of=${PROBE}
    Run For                     0.1
    Log Should Contain          settings: network false, 2 allowed hosts

Hung Core Should Cause A Reboot That Keeps The Log
    Start Pico                  ${BOOT}  ${PROBE}  log_of=${PROBE}
    Execute Command             emulation SetGlobalAdvanceImmediately true
    Run For                     1
    ${hook}=                    Execute Command  sysbus GetSymbolAddress "EGS_HANG_CORE1"
    Execute Command             sysbus WriteByte ${hook.strip()} 1
    Run For                     1
    Log Should Contain          core1: hanging, as told
    Resets Should Be            0
    # Core 0 stops feeding the watchdog when core 1 is silent; it bites after 8 s
    Run For                     15
    Resets Should Be            1
    Log Should Contain          egs-probe starting after: the watchdog: it had hung
    # The log in RAM has survived: it says so when it had to start a new one
    ${log}=                     Read Log
    Should Contain X Times      ${log}  log: begins here  1
    Should Contain X Times      ${log}  DAP engine ready  2

*** Comments ***
Updates of the probe with embassy-boot, which swaps two firmware images sector by sector with the boot ROM's flash functions.

*** Settings ***
Resource                        pico_w_common/pico_w.resource
Test Teardown                   Run Keywords  Test Teardown  AND  Remove Pico Files

*** Variables ***
${BOOT}                         ${BUILD}/egs-boot.elf
${PROBE}                        ${BUILD}/egs-probe.elf
# egs-update/src/layout.rs
${STATE}                        0x6000
${DFU}                          0xC7000
${END_OF_ACTIVE}                0xC6FFC
${END_OF_DFU}                   0x186FFC

*** Keywords ***
# Both images are the same program with another word at the end: OLD runs, NEW waits, and the bootloader is told to swap them
Start With Update Waiting
    ${image}=                   Create Binary  b''
    ${made}=                    Run Process  python3  ${TOOLS}/make_flash.py  --base  0x10007000  --size  0xC0000  -o  ${image}  ${PROBE}
    Should Be Equal As Integers  ${made.rc}  0
    ${old}=                     Create Binary  b'OLD!'
    ${new}=                     Create Binary  b'NEW!'
    ${swap}=                    Create Binary  b'\\xF0'
    Start Pico                  ${BOOT}  ${PROBE}  ${image}@${DFU}  ${old}@${END_OF_ACTIVE}  ${new}@${END_OF_DFU}  ${swap}@${STATE}
    ...                         log_of=${PROBE}
    Execute Command             emulation SetGlobalAdvanceImmediately true
    Execute Command             sysbus.ssi Timing false

Installed Firmware Should Be
    [Arguments]                 ${word}
    ${value}=                   Execute Command  sysbus ReadDoubleWord 0x100C6FFC
    ${text}=                    Evaluate  int('${value.strip()}', 16).to_bytes(4, 'little').decode('ascii', 'replace')
    Should Be Equal             ${text}  ${word}

*** Test Cases ***
Bootloader Should Install An Update And Take It Back
    Start With Update Waiting
    Installed Firmware Should Be  OLD!
    Run For                     3
    Installed Firmware Should Be  NEW!
    Log Should Contain          new firmware, on trial for 300 s
    Resets Should Be            0
    # Nobody confirms it: after the trial the probe restarts, and the bootloader swaps the old one in
    Run For                     300
    Resets Should Be            1
    Installed Firmware Should Be  OLD!
    Log Should Contain          nobody confirmed the new firmware: back to the previous one
    ...                         the last update was not confirmed: this is the firmware from before it

Update Should Survive A Reset In The Middle
    Start With Update Waiting
    # With real erase times the swap takes many seconds
    Execute Command             sysbus.ssi Timing true
    Run For                     0.4
    ${erased}=                  Execute Command  sysbus.ssi ErasedSectors
    Should Be True              0 < int('${erased.strip()}', 16) < 100
    Execute Command             machine Reset
    Execute Command             sysbus.ssi Timing false
    Run For                     3
    Installed Firmware Should Be  NEW!
    Log Should Contain          new firmware, on trial for 300 s

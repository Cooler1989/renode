*** Comments ***
The probe's PIO programs, swd.pio and jtag.pio: the emulated state machine must do the same as the simulator of the firmware
repository (tools/pio-swd-sim), for random commands, instruction by instruction. The words go through the DMA controller.
Needs tools/pico_w/build_firmware.sh pio.

*** Settings ***
Resource                        pico_w_common/pico_w.resource
Library                         pico_w_common/pio_compare.py

*** Keywords ***
Program Should Do The Same As In The Simulator
    [Arguments]                 ${name}
    ${reference}=               Load Reference  ${BUILD}/pio-reference.json  ${name}
    ${id}=                      Generate Random String  8  [LOWER]
    ${words}=                   Set Variable  ${TEMPDIR}/pico_w_pio_${id}.bin
    ${trace}=                   Set Variable  ${TEMPDIR}/pico_w_pio_${id}.txt
    Execute Command             mach create
    Execute Command             machine LoadPlatformDescription @platforms/boards/pico_w.repl
    Execute Command             cpu0 IsHalted true
    Execute Command             cpu1 IsHalted true
    ${commands}=                Setup Commands  ${reference}  ${name}  ${words}  ${trace}
    FOR  ${command}  IN  @{commands}
        Execute Command         ${command}
    END
    # Both channels are done, at once, and the state machine waits for the next command
    ${raised}=                  Execute Command  sysbus ReadDoubleWord 0x50000400
    Should Be Equal As Integers  ${raised.strip()}  3
    ${command}=                 Answers Command  ${reference}
    ${answers}=                 Execute Command  ${command}
    Answers Should Match        ${reference}  ${answers}
    ${states}=                  Trace Should Match  ${reference}  ${name}  ${trace}
    Should Be True              ${states} > 5000
    Remove Files                ${words}  ${trace}

*** Test Cases ***
SWD Program Should Do The Same As In The Simulator
    Program Should Do The Same As In The Simulator  swd

JTAG Program Should Do The Same As In The Simulator
    Program Should Do The Same As In The Simulator  jtag

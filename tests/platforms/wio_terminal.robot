*** Variables ***
${ELF}                        ${EMPTY}
${EXPECTED_LINE}              ${EMPTY}
${TIMEOUT}                    10
${VECTOR_TABLE}               0x4000
${UART}                       sysbus.sercom2
${PLATFORM}                   @platforms/boards/wio_terminal.repl

*** Keywords ***
Create Machine
    Should Not Be Empty       ${ELF}              Pass the firmware with --variable ELF:/abs/path/app.elf
    Should Not Be Empty       ${EXPECTED_LINE}    Pass a line the firmware prints with --variable EXPECTED_LINE:text

    Execute Command           mach create
    Execute Command           machine LoadPlatformDescription ${PLATFORM}
    Execute Command           sysbus LoadELF @${ELF}
    Execute Command           cpu0 VectorTableOffset ${VECTOR_TABLE}

*** Test Cases ***
Should Print Expected Line On Serial1
    Create Machine
    Create Terminal Tester    ${UART}  defaultPauseEmulation=True

    Start Emulation

    Wait For Line On Uart     ${EXPECTED_LINE}  timeout=${TIMEOUT}

*** Comments ***
Shared by the tests/platforms/wio_terminal_*.robot suites that run firmware. The suites are separate files so that
run_tests.sh can run them in parallel.
Build the ELFs first (tools/wio_terminal/build_rust_firmware.sh); they land in output/wio_terminal/<variant>.elf.
Override the directory with --variable ELF_DIR:/abs/dir.

*** Settings ***
Library                       OperatingSystem

*** Variables ***
${ELF_DIR}                    ${CURDIR}/../../../output/wio_terminal
${UART}                       sysbus.sercom2
${PLATFORM}                   @platforms/boards/wio_terminal.repl

*** Keywords ***
Create Wio Machine
    [Arguments]               ${variant}  ${platform}=${PLATFORM}
    ${elf}=                   Set Variable  ${ELF_DIR}/${variant}.elf
    File Should Exist         ${elf}  Build it with tools/wio_terminal/build_rust_firmware.sh ${variant}
    Execute Command           mach create
    Execute Command           machine LoadPlatformDescription ${platform}
    Execute Command           sysbus LoadELF @${elf}
    # rust_ot_wio links the application at 0x0
    Execute Command           cpu0 VectorTableOffset 0x0
    Create Terminal Tester    ${UART}  defaultPauseEmulation=True

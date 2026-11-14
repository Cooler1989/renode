*** Comments ***
Runs rust_ot_wio firmware on the Wio Terminal platform. Build the ELFs first:
    tools/wio_terminal/build_rust_firmware.sh
They land in output/wio_terminal/<variant>.elf. Override with --variable ELF_DIR:/abs/dir.
Not listed in tests/tests.yaml because it needs firmware built from another repository.

*** Variables ***
${ELF_DIR}                    ${CURDIR}/../../output/wio_terminal
${UART}                       sysbus.sercom2
${PLATFORM}                   @platforms/boards/wio_terminal.repl

*** Keywords ***
Create Wio Machine
    [Arguments]               ${variant}
    ${elf}=                   Set Variable  ${ELF_DIR}/${variant}.elf
    File Should Exist         ${elf}  Build it with tools/wio_terminal/build_rust_firmware.sh ${variant}
    Execute Command           mach create
    Execute Command           machine LoadPlatformDescription ${PLATFORM}
    Execute Command           sysbus LoadELF @${elf}
    # rust_ot_wio links the application at 0x0
    Execute Command           cpu0 VectorTableOffset 0x0
    Create Terminal Tester    ${UART}  defaultPauseEmulation=True

*** Settings ***
Library                       OperatingSystem

*** Test Cases ***
Controller Should Boot With Simulated Boiler
    Create Wio Machine        sim
    Wait For Line On Uart     Boiler controller started (boiler: SIM).  timeout=5

Controller Should Talk To Simulated Boiler
    Create Wio Machine        sim
    Wait For Line On Uart     HEAT ctrl: CH setpoint sent  timeout=10

Buttons Should Not Report Phantom Presses
    Create Wio Machine        sim
    Wait For Line On Uart     Boiler controller started  timeout=5
    Should Not Be On Uart     from LocalUi  timeout=3

Polled Buttons Should Not Report Phantom Presses
    Create Wio Machine        sim_polling
    Wait For Line On Uart     Boiler controller started  timeout=5
    Should Not Be On Uart     from LocalUi  timeout=3

Polled Joystick Should Change CH Setpoint
    Create Wio Machine        sim_polling
    Wait For Line On Uart     Boiler controller started  timeout=5
    Execute Command           sysbus.gpioD.switch_up Press
    Wait For Line On Uart     AdjustSetpoint(Ch, 1) from LocalUi  timeout=3
    Execute Command           sysbus.gpioD.switch_up Release

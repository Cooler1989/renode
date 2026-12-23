*** Comments ***
rust_ot_wio joystick and buttons, read through the EIC (default build) or polled (buttons-polling).
Not listed in tests/tests.yaml because it needs firmware built from another repository.

*** Settings ***
Resource                      ${CURDIR}/wio_terminal_common/firmware.resource

*** Test Cases ***
Joystick Should Change CH Setpoint Through EIC
    Create Wio Machine        sim
    Wait For Line On Uart     Boiler controller started  timeout=5
    Execute Command           sysbus.gpioD.switch_up Press
    Wait For Line On Uart     AdjustSetpoint(Ch, 1) from LocalUi  timeout=3
    Execute Command           sysbus.gpioD.switch_up Release

Polled Joystick Should Change CH Setpoint
    Create Wio Machine        sim_polling
    Wait For Line On Uart     Boiler controller started  timeout=5
    Execute Command           sysbus.gpioD.switch_up Press
    Wait For Line On Uart     AdjustSetpoint(Ch, 1) from LocalUi  timeout=3
    Execute Command           sysbus.gpioD.switch_up Release

*** Comments ***
rust_ot_wio draws its user interface on the ILI9341.
Not listed in tests/tests.yaml because it needs firmware built from another repository.

*** Settings ***
Resource                      ${CURDIR}/wio_terminal_common/firmware.resource

*** Keywords ***
Get Number
    [Arguments]               ${property}
    ${value}=                 Execute Command  sysbus.sercom7.lcd ${property}
    ${value}=                 Convert To Integer  ${value.strip()}
    RETURN                    ${value}

*** Test Cases ***
Firmware Should Draw And Update Its Page
    Create Wio Machine        sim
    Wait For Line On Uart     HEAT read: CH temperature  timeout=5
    ${on}=                    Execute Command  sysbus.sercom7.lcd IsOn
    Should Contain            ${on}  True
    ${backlight}=             Execute Command  sysbus.gpioC.lcd_backlight State
    Should Contain            ${backlight}  True
    # Text and frames: more than a few pixels, less than a filled screen
    ${lit}=                   Get Number  LitPixels
    Should Be True            5000 < ${lit} < 40000  ${lit} lit pixels
    # Another page after a press of button C
    ${before}=                Get Number  PixelsWritten
    Execute Command           sysbus.gpioC.button_c Press
    Execute Command           emulation RunFor "0.3"
    Execute Command           sysbus.gpioC.button_c Release
    Execute Command           emulation RunFor "0.5"
    ${after}=                 Get Number  PixelsWritten
    Should Be True            ${after} - ${before} > 5000  Only ${after} - ${before} pixels drawn

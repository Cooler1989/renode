*** Comments ***
The example usb_serial_display of the Wio Terminal's Rust BSP (atsamd-hal with usb-device): what is sent to its serial port appears on its
screen. The HAL's USB driver, which works on boards, against SAMD5_USB.cs, in the direction to the device.
Build the ELF with tools/wio_terminal/build_usb_example.sh. Not listed in tests/tests.yaml because of that.

*** Settings ***
Library                       Collections
Library                       OperatingSystem
Resource                      ${CURDIR}/wio_terminal_common/usb.resource

*** Variables ***
${USB_ELF}                    ${ELF_DIR}/usb_serial_display.elf

*** Keywords ***
# The pixels of characters in a row of text, 6 x 12 each
Row
    [Arguments]               ${row}  ${length}  ${first}=0
    ${points}=                Evaluate  [(x, y) for y in range(int($row) * 12, int($row) * 12 + 12) for x in range(int($first) * 6, (int($first) + int($length)) * 6)]
    ${pixels}=                Create List
    FOR  ${x}  ${y}  IN  @{{[n for point in $points for n in point]}}
        ${pixel}=             Execute Command  sysbus.sercom7.lcd GetPixel ${x} ${y}
        Append To List        ${pixels}  ${pixel.strip()}
    END
    RETURN                    ${pixels}

*** Test Cases ***
Text Sent Over USB Should Be On The Screen
    File Should Exist         ${USB_ELF}  Build it with tools/wio_terminal/build_usb_example.sh
    Execute Command           mach create
    Execute Command           machine LoadPlatformDescription @platforms/boards/wio_terminal.repl
    Execute Command           sysbus LoadELF @${USB_ELF}
    Execute Command           cpu0 VectorTableOffset 0x0
    Execute Command           emulation SetGlobalAdvanceImmediately true
    Plug In USB Serial
    # It draws its help, and is enumerated
    Execute Command           emulation RunFor "3.5"
    # Rows 0 and 1 have its first line, row 2 "On linux:", 3 and 4 the commands
    ${help}=                  Row  2  9
    ${empty}=                 Row  5  9
    Should Not Be Equal       ${help}  ${empty}
    Execute Command           sysbus.usb_uart WriteLine "On linux:"
    Execute Command           emulation RunFor "0.2"
    ${typed}=                 Row  5  9
    Lists Should Be Equal     ${typed}  ${help}
    # More than one packet. The firmware reads 32 bytes at each interrupt, and keeps the rest until the next one: more lines push it out
    ${text}=                  Evaluate  'On linux:' * 8
    Execute Command           sysbus.usb_uart WriteChar 0x0A
    Execute Command           sysbus.usb_uart WriteLine "${text}"
    FOR  ${i}  IN RANGE  4
        Execute Command       emulation RunFor "0.1"
        Execute Command       sysbus.usb_uart WriteChar 0x0A
    END
    Execute Command           emulation RunFor "0.1"
    # 53 characters fit into a row. The next one begins with the last character of the sixth
    ${typed}=                 Row  6  9
    Lists Should Be Equal     ${typed}  ${help}
    ${typed}=                 Row  7  9  first=1
    Lists Should Be Equal     ${typed}  ${help}
    ${typed}=                 Row  7  9  first=10
    Lists Should Be Equal     ${typed}  ${help}
    USB Should Have No Errors

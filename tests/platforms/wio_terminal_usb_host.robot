*** Comments ***
The computer that scripts use (SAMD5_USBPort.cs), with a driver that works on boards: usb_serial_display of the Wio Terminal's Rust BSP.
Its endpoint 0 has 8 bytes. Build the ELF with tools/wio_terminal/build_usb_example.sh. Not listed in tests/tests.yaml because of that.

*** Settings ***
Library                       OperatingSystem
Resource                      ${CURDIR}/wio_terminal_common/usb.resource

*** Variables ***
${USB_ELF}                    ${ELF_DIR}/usb_serial_display.elf

*** Keywords ***
Transfer
    [Arguments]               ${endpoint}  ${setup}=${EMPTY}  ${data}=${EMPTY}  ${length}=0
    ${number}=                Execute Command  sysbus.usbPort Transfer ${endpoint} "${setup}" "${data}" ${length} 50
    Execute Command           emulation RunFor "0.06"
    ${result}=                Execute Command  sysbus.usbPort Result ${number.strip()}
    RETURN                    ${result.strip()}

String Should Be
    [Arguments]               ${index}  ${expected}
    # 255 bytes asked for, as computers do: a short packet has to end it
    ${result}=                Transfer  0  setup=80060${index}03${LANGUAGE}FF00
    ${text}=                  Evaluate  bytes.fromhex($result.split()[1])[2:].decode("utf-16-le")
    Should Be Equal           ${text}  ${expected}

*** Test Cases ***
Script Should Enumerate The Firmware
    File Should Exist         ${USB_ELF}  Build it with tools/wio_terminal/build_usb_example.sh
    Execute Command           mach create
    Execute Command           machine LoadPlatformDescription @platforms/boards/wio_terminal.repl
    Execute Command           machine LoadPlatformDescription @platforms/boards/wio_terminal_usb_port.repl
    Execute Command           sysbus LoadELF @${USB_ELF}
    Execute Command           cpu0 VectorTableOffset 0x0
    Execute Command           emulation SetGlobalAdvanceImmediately true
    Execute Command           sysbus.usbPort Plug
    Execute Command           emulation RunFor "1.5"
    ${connected}=             Execute Command  sysbus.usbPort Connected
    Should Contain            ${connected}  True
    ${device}=                Transfer  0  setup=8006000100001200
    Should Start With         ${device}  ok 12011002020000
    Should Contain            ${device}  C016DD27
    ${result}=                Transfer  0  setup=0005070000000000
    Should Be Equal           ${result}  ok
    ${configuration}=         Transfer  0  setup=800600020000FF00
    Should Start With         ${configuration}  ok 0902
    ${result}=                Transfer  0  setup=0009010000000000
    Should Be Equal           ${result}  ok
    # Which languages there are, as computers ask first. This one refuses others
    ${languages}=             Transfer  0  setup=800600030000FF00
    Should Be Equal           ${languages}  ok 04030900
    Set Test Variable         ${LANGUAGE}  0900
    String Should Be          1  Fake company
    String Should Be          2  Serial port
    String Should Be          3  TEST
    # A descriptor that does not exist
    ${result}=                Transfer  0  setup=8006007700001200
    Should Be Equal           ${result}  stall
    USB Should Have No Errors

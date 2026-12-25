*** Comments ***
A computer on the USB port of the emulated Wio Terminal: platforms/boards/wio_terminal_usb_serial.repl.

*** Settings ***
Library                       String
Resource                      ${CURDIR}/firmware.resource

*** Keywords ***
Plug In USB Serial
    Execute Command           machine LoadPlatformDescription @platforms/boards/wio_terminal_usb_serial.repl
    Execute Command           sysbus.usb_uart Register sysbus.usbPort 0

USB Should Have No Errors
    ${last}=                  Execute Command  sysbus.usb LastError
    ${errors}=                Execute Command  sysbus.usb Errors
    Should Be Equal As Integers  ${errors}  0  ${last}

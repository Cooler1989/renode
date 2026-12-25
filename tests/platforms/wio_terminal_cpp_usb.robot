*** Comments ***
wio-viessmann-open-therm (C++/Arduino/FreeRTOS): its log on the real USB port of the emulated chip. The Arduino core's USB driver, which works
on boards, against SAMD5_USB.cs. SAMD5_SerialWriteTap shows what the firmware wants to print, and both have to be the same.
Build the ELF with tools/wio_terminal/build_cpp_firmware.sh. Not listed in tests/tests.yaml because of that.

*** Settings ***
Library                       OperatingSystem
Resource                      ${CURDIR}/wio_terminal_common/usb.resource

*** Variables ***
${CPP_ELF}                    ${ELF_DIR}/cpp_new_opentherm_env.elf

*** Test Cases ***
Firmware Should Print Its Log On USB
    File Should Exist         ${CPP_ELF}  Build it with tools/wio_terminal/build_cpp_firmware.sh
    Execute Command           mach create
    Execute Command           machine LoadPlatformDescription @platforms/boards/wio_terminal_usbtap_ot_boiler.repl
    # See scripts/single-node/wio_terminal_cpp.resc
    Execute Command           cpu0 PerformanceInMips 20
    Execute Command           sysbus LoadELF @${CPP_ELF}
    Execute Command           cpu0 VectorTableOffset 0x10000
    Execute Command           sysbus.usbSerialTap AttachToSymbol @${CPP_ELF} "_ZN7Serial_5writeEPKhj"
    Plug In USB Serial
    ${name}=                  Generate Random String  8  [LOWER]
    ${tapped}=                Set Variable  ${TEMPDIR}/usb_${name}_tap.txt
    ${printed}=               Set Variable  ${TEMPDIR}/usb_${name}.txt
    Execute Command           sysbus.usbSerialTap CreateFileBackend @${tapped} true
    Execute Command           sysbus.usb_uart CreateFileBackend @${printed} true
    Create Terminal Tester    sysbus.usb_uart  defaultPauseEmulation=True
    Wait For Line On Uart     Boiler Water Temperature: 42,50 C  timeout=20
    Execute Command           emulation RunFor "0.1"
    ${tapped_text}=           Get File  ${tapped}  encoding=latin-1
    ${printed_text}=          Get File  ${printed}  encoding=latin-1
    Remove Files              ${tapped}  ${printed}
    # From the first character that USB has: nothing is missing, twice or in another order. What was printed last can be on its way
    ${length}=                Get Length  ${printed_text}
    Should Be True            ${length} > 1000  Only ${length} characters over USB
    ${start}=                 Evaluate  $tapped_text.find($printed_text)
    Should Be True            ${start} >= 0  USB does not have the same text as the firmware prints
    Should Be True            len($tapped_text) - ${start} - ${length} < 256  The end is missing
    USB Should Have No Errors

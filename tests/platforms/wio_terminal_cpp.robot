*** Comments ***
wio-viessmann-open-therm (C++/Arduino/FreeRTOS) with its real OpenTherm driver and an emulated boiler. Its log goes to
SerialUSB, which SAMD5_SerialWriteTap shows. Build the ELF with tools/wio_terminal/build_cpp_firmware.sh.
Not listed in tests/tests.yaml because it needs firmware built from another repository.

*** Settings ***
Resource                      ${CURDIR}/wio_terminal_common/opentherm.resource

*** Variables ***
${CPP_ELF}                    ${ELF_DIR}/cpp_new_opentherm_env.elf

*** Test Cases ***
Firmware Should Boot And Read The Boiler
    File Should Exist         ${CPP_ELF}  Build it with tools/wio_terminal/build_cpp_firmware.sh
    Execute Command           mach create
    Execute Command           machine LoadPlatformDescription @platforms/boards/wio_terminal_usbtap_ot_boiler.repl
    # See scripts/single-node/wio_terminal_cpp.resc
    Execute Command           cpu0 PerformanceInMips 20
    Execute Command           sysbus LoadELF @${CPP_ELF}
    Execute Command           cpu0 VectorTableOffset 0x10000
    Execute Command           sysbus.usbSerialTap AttachToSymbol @${CPP_ELF} "_ZN7Serial_5writeEPKhj"
    Create Log Tester         0
    Create Terminal Tester    sysbus.usbSerialTap  defaultPauseEmulation=True
    # main() starts with a counted busy loop, which takes about 5 s at 20 MIPS
    Wait For Line On Uart     NVS initialized  timeout=10
    Wait For Line On Uart     All tasks finished second initialisation phase  timeout=5
    Wait For Line On Uart     Boiler Water Temperature: 42,50 C  timeout=10
    Execute Command           sysbus.boiler SetValue 25 0x3780
    Wait For Line On Uart     Boiler Water Temperature: 55,50 C  timeout=10
    Peer Property Should Be   boiler  FrameErrors  0
    Received Bits Should Be In Specification  boiler
    Should Not Be In Log      non existing peripheral

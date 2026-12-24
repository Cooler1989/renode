*** Comments ***
rust_ot_wio with the emulated Wi-Fi coprocessor (platforms/cpus/atsamd5x/RTL8720_ERPC.cs): scan, association, address.
Not listed in tests/tests.yaml because it needs firmware built from another repository.

*** Settings ***
Resource                      ${CURDIR}/wio_terminal_common/firmware.resource

*** Variables ***
${RADIO}                      sysbus.sercom0.rtl8720

*** Keywords ***
Radio Property Should Be
    [Arguments]               ${property}  ${expected}
    ${value}=                 Execute Command  ${RADIO} ${property}
    Should Be Equal           ${value.strip()}  ${expected}

*** Test Cases ***
Firmware Should Join The Access Point With Stored Credentials
    # net_provision stores the credentials in flash and reports over semihosting
    File Should Exist         ${ELF_DIR}/net_provision.elf  Build it with tools/wio_terminal/build_rust_firmware.sh net_provision
    Execute Command           mach create
    Execute Command           machine LoadPlatformDescription @platforms/boards/wio_terminal_semihosting.repl
    Execute Command           sysbus LoadELF @${ELF_DIR}/net_provision.elf
    Execute Command           cpu0 VectorTableOffset 0x0
    ${console}=               Create Terminal Tester  sysbus.cpu0.semihosting.console  defaultPauseEmulation=True
    ${uart}=                  Create Terminal Tester  ${UART}  defaultPauseEmulation=True
    Wait For Line On Uart     Verified: wifi=RENODE-AP(wpa2)  timeout=2  testerId=${console}
    # the flash keeps them over the change of the firmware
    Execute Command           machine Reset
    Execute Command           sysbus LoadELF @${ELF_DIR}/wifi.elf
    Execute Command           cpu0 VectorTableOffset 0x0
    Wait For Line On Uart     Network state: Connected(IpInfo { address: [192, 168, 77, 2]  timeout=5  testerId=${uart}
    Radio Property Should Be  ConnectedTo  RENODE-AP
    Radio Property Should Be  HasAddress  True
    Radio Property Should Be  BadFrames  0x00000000

Scan Example Should List Access Points
    Create Wio Machine        wifi_scan
    # the example waits in busy loops
    Execute Command           cpu0 PerformanceInMips 20
    Execute Command           emulation RunFor "2.5"
    Radio Property Should Be  BadFrames  0x00000000
    # white text on black: MAC, version, header and two networks
    ${lit}=                   Execute Command  sysbus.sercom7.lcd LitPixels
    ${lit}=                   Convert To Integer  ${lit.strip()}
    Should Be True            1000 < ${lit} < 6000  ${lit} lit pixels

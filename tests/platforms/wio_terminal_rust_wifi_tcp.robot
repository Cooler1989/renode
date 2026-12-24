*** Comments ***
The example wifi_tcp_echo of rust_ot_wio, which works on real boards, serves TCP clients of this machine through the emulated Wi-Fi
coprocessor, with the UART and the coprocessor as slow as measured on a board.
Not listed in tests/tests.yaml because it needs firmware built from another repository.

*** Settings ***
Library                       ${CURDIR}/../peripherals/rtl8720_common/erpc.py
Resource                      ${CURDIR}/wio_terminal_common/firmware.resource
Test Teardown                 Close Peers And Test Teardown

*** Variables ***
${RADIO}                      sysbus.sercom0.rtl8720

*** Keywords ***
Close Peers And Test Teardown
    Close All Peers
    Renode Test Teardown

Echo Server Should Listen
    ${elf}=                   Set Variable  ${ELF_DIR}/wifi_tcp_echo.elf
    File Should Exist         ${elf}  Build it with tools/wio_terminal/build_rust_firmware.sh wifi_tcp_echo
    Execute Command           mach create
    Execute Command           machine LoadPlatformDescription @platforms/boards/wio_terminal_wifi_timing.repl
    Execute Command           machine LoadPlatformDescriptionFromString "semihosting: CPU.SemihostingHandler @ cpu0"
    Execute Command           machine LoadPlatformDescriptionFromString "console: UART.SemihostingUart @ semihosting"
    Execute Command           sysbus LoadELF @${elf}
    # rust_ot_wio links the application at 0x0
    Execute Command           cpu0 VectorTableOffset 0x0
    # any free port of this machine
    Execute Command           ${RADIO} MapListenPort 4000 0
    Create Terminal Tester    sysbus.cpu0.semihosting.console  defaultPauseEmulation=True
    Wait For Line On Uart     Waiting for TCP client on :4000  timeout=10

*** Test Cases ***
Echo Server Should Serve Clients One After The Other
    Echo Server Should Listen
    ${port}=                  Host Port  4000
    ${peer}=                  Connect Peer  ${port}
    Wait For Line On Uart     Client connected: fd=1  timeout=2
    Echo                      ${peer}  hello
    # All values. Not more at once: a request of the crate seeed-erpc has room for 256 bytes with its headers, and the
    # example sends 256 bytes of data without noticing that they do not fit
    FOR  ${i}  IN RANGE  8
        Echo                  ${peer}  ${{bytes(range(32 * $i, 32 * $i + 32)) * 6}}
    END
    Close Peer                ${peer}
    Wait For Line On Uart     Client closed, ready for next  timeout=2
    # it waits in accept again, and the radio answers nothing else meanwhile
    ${peer}=                  Connect Peer  ${port}
    Echo                      ${peer}  again
    ${bad}=                   Execute Command  ${RADIO} BadFrames
    Should Be Equal As Integers  ${bad}  0

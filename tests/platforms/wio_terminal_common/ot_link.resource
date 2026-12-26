*** Comments ***
rust_ot_wio as the boiler end of an OpenTherm link: the thermostat is simulated by a program on this machine, which the
emulated Wi-Fi coprocessor reaches as 192.168.77.1. That program keeps real time, and so does the emulation.

*** Settings ***
Library                       ${CURDIR}/ot_link_peer.py
Resource                      ${CURDIR}/mqtt.resource

*** Variables ***
${BOILER_HOST}                ${ELF_DIR}/boiler-host

*** Keywords ***
Stop Link Test
    Log                       Thermostat end:
    ${said}=                  Get Thermostat End Output
    Log                       ${said}
    Stop Thermostat End
    Run Keyword And Ignore Error  Log File  ${UART_LOG}
    Run Keyword And Ignore Error  Remove File  ${UART_LOG}
    Stop Udp Servers
    Terminate All Processes
    Test Teardown

Start Wio With Link
    # The settings are written by an example first; the flash keeps them
    [Arguments]               ${thermostat_port}  ${broker_port}=1  ${firmware}=ot_link
    File Should Exist         ${BOILER_HOST}  Build it with tools/wio_terminal/build_rust_firmware.sh ot_link
    Create Wio Machine        net_provision_link  ${BOILER_BOARD}
    Execute Command           cpu0 PerformanceInMips 40
    Set Test Variable         ${UART_LOG}  ${TEMPDIR}/ot_link_uart_${thermostat_port}.log
    # The whole log for the results; the report of a failed test shows only parts of it
    Execute Command           ${UART} CreateFileBackend @${UART_LOG} true
    Execute Command           emulation RunFor "1"
    Restart Wio               ${firmware}
    Execute Command           sysbus.boiler SetValue 27 0
    Execute Command           sysbus.boiler SetValue 127 0
    Execute Command           sysbus.boiler Simulate true
    Execute Command           sysbus.boiler SetValue 25 0x2300
    Execute Command           ${RADIO} MapPort 5516 ${thermostat_port}
    # Its own port on this machine: suites run side by side
    Execute Command           ${RADIO} MapListenPort 5516 0
    # No broker (nothing listens on port 1), above all not one that happens to run on this machine
    Execute Command           ${RADIO} MapPort 1883 ${broker_port}
    ${log_port}=              Start Log Collector
    Execute Command           ${RADIO} MapPort 5514 ${log_port}

Restart Wio
    [Arguments]               ${firmware}=ot_link
    Execute Command           machine Reset
    Execute Command           sysbus LoadELF @${ELF_DIR}/${firmware}.elf
    Execute Command           cpu0 VectorTableOffset 0x0

Run Until
    # Runs the emulation until the keyword passes
    [Arguments]               ${seconds}  ${keyword}  @{arguments}
    FOR  ${i}  IN RANGE  ${seconds}
        ${passed}=            Run Keyword And Return Status  ${keyword}  @{arguments}
        IF  ${passed}  RETURN
        Execute Command       emulation RunFor "1"
    END
    Run Keyword               ${keyword}  @{arguments}

Setpoint On The Bus Should Be
    [Arguments]               ${celsius}
    ${raw}=                   Get Peer Number  boiler  GetValue 1
    Should Be Equal As Numbers  ${raw / 256}  ${celsius}

Flame Should Be
    [Arguments]               ${expected}
    ${flame}=                 Execute Command  sysbus.boiler Flame
    Should Be Equal           ${flame.strip()}  ${expected}

Thermostat End Should Say
    [Arguments]               @{parts}  ${since}=0
    ${said}=                  Thermostat End Said  @{parts}  since=${since}
    Should Be True            ${said}  The thermostat end did not say: ${parts}

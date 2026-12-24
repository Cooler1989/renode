*** Comments ***
Runs rust_ot_wio with its real OpenTherm driver, an emulated boiler and an MQTT broker in Docker
(tools/wio_terminal/mqtt_broker.sh, one container per suite). Everything stays on 127.0.0.1.
Suites that use this are skipped if Docker is not available.

*** Settings ***
Library                       Process
Library                       ${CURDIR}/udp_servers.py
Resource                      ${CURDIR}/opentherm.resource

*** Variables ***
${BROKER_SCRIPT}              ${CURDIR}/../../../tools/wio_terminal/mqtt_broker.sh
${RADIO}                      sysbus.sercom0.rtl8720
# from the MAC address of the emulated coprocessor
${BASE}                       wio_opentherm/wio_ot_02524e444501

*** Keywords ***
Broker
    [Arguments]               @{arguments}
    ${result}=                Run Process  ${BROKER_SCRIPT}  @{arguments}
    ...                       env:MQTT_CONTAINER=${CONTAINER}  env:MQTT_PORT=0  timeout=30s
    Should Be Equal As Integers  ${result.rc}  0  ${result.stderr}
    RETURN                    ${result.stdout}

Start Broker
    ${port}=                  Broker  start
    Set Suite Variable        ${BROKER_PORT}  ${port}

Setup With Broker
    Setup
    ${docker}=                Run Process  docker  version  timeout=10s
    Skip If                   ${docker.rc} != 0  Docker is not available: ${docker.stderr}
    ${pid}=                   Evaluate  os.getpid()  modules=os
    Set Suite Variable        ${CONTAINER}  renode-mqtt-test-${pid}
    Start Broker

Teardown With Broker
    Run Keyword And Ignore Error  Broker  stop
    Teardown

Stop Time Server And Renode Test
    Stop Udp Servers
    Terminate All Processes
    Test Teardown

Log All Messages
    # Returns when the subscription is active, so that no later message is missed
    ${log}=                   Set Variable  ${TEMPDIR}/${CONTAINER}.log
    Start Process             ${BROKER_SCRIPT}  watch  env:MQTT_CONTAINER=${CONTAINER}  stdout=${log}
    Set Test Variable         ${MESSAGES}  ${log}
    Wait Until Keyword Succeeds  10s  100ms  Subscription Should Work

Subscription Should Work
    Broker                    pub  renode/ready  2
    Message Should Match      renode/ready 2

Message Should Match
    [Arguments]               ${pattern}
    ${text}=                  Get File  ${MESSAGES}
    Should Match Regexp       ${text}  (?m)^${pattern}

Message Should Arrive
    # Runs the emulation until a message matches; the pattern starts with the topic
    [Arguments]               ${pattern}  ${seconds}=15
    FOR  ${i}  IN RANGE  ${seconds}
        ${found}=             Run Keyword And Return Status  Message Should Match  ${pattern}
        IF  ${found}  RETURN
        Execute Command       emulation RunFor "1"
        # the broker works in real time
        Sleep                 50ms
    END
    Message Should Match      ${pattern}

Start Firmware With Network Settings
    Create Wio Machine        net_provision  ${BOILER_BOARD}
    # The radio start-up waits in a busy loop; at 120 it takes much longer, with the same traffic on the bus
    Execute Command           cpu0 PerformanceInMips 40
    Execute Command           emulation RunFor "1"
    Execute Command           machine Reset
    Execute Command           sysbus LoadELF @${ELF_DIR}/mqtt.elf
    Execute Command           cpu0 VectorTableOffset 0x0
    # IDs the controller probes
    Execute Command           sysbus.boiler SetValue 27 0
    Execute Command           sysbus.boiler SetValue 127 0
    Execute Command           ${RADIO} MapPort 1883 ${BROKER_PORT}
    ${log_port}=              Start Log Collector
    Execute Command           ${RADIO} MapPort 5514 ${log_port}
    # 2026-01-02 03:04:05 UTC
    ${time_port}=             Start Time Server  1767323045
    Execute Command           ${RADIO} MapPort 123 ${time_port}

Radio Should Have No Bad Frames
    ${bad}=                   Execute Command  ${RADIO} BadFrames
    Should Be Equal As Integers  ${bad.strip()}  0

Collected Log Should Contain
    [Arguments]               ${text}
    ${log}=                   Get Collected Log
    Should Contain            ${log}  ${text}

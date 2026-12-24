*** Comments ***
rust_ot_wio loses its MQTT broker and gets it back.
Needs Docker and firmware built from another repository, so it is not listed in tests/tests.yaml.

*** Settings ***
Suite Setup                   Setup With Broker
Suite Teardown                Teardown With Broker
Test Teardown                 Stop Time Server And Renode Test
Resource                      ${CURDIR}/wio_terminal_common/mqtt.resource

*** Test Cases ***
Firmware Should Survive The Loss Of The Broker
    Start Firmware With Network Settings
    Log All Messages
    Message Should Arrive     ${BASE}/availability online
    Broker                    stop
    Wait For Line On Uart     MQTT session ended  timeout=20
    # the boiler is still controlled without a broker
    Execute Command           sysbus.boiler SetValue 25 0x3000
    Wait For Line On Uart     HEAT read: CH temperature Celsius(48.0)  timeout=10
    Start Broker
    Execute Command           ${RADIO} MapPort 1883 ${BROKER_PORT}
    Log All Messages
    Message Should Arrive     ${BASE}/availability online  60
    Message Should Arrive     ${BASE}/state .*"water_temp_c":48.0,

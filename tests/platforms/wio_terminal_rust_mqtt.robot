*** Comments ***
rust_ot_wio and an MQTT broker: boiler state out, commands in, time and log over UDP.
Needs Docker and firmware built from another repository, so it is not listed in tests/tests.yaml.

*** Settings ***
Suite Setup                   Setup With Broker
Suite Teardown                Teardown With Broker
Test Teardown                 Stop Time Server And Renode Test
Resource                      ${CURDIR}/wio_terminal_common/mqtt.resource

*** Test Cases ***
Boiler State And Commands Should Pass Through The Broker
    File Should Exist         ${ELF_DIR}/mqtt.elf  Build it with tools/wio_terminal/build_rust_firmware.sh mqtt net_provision
    Start Firmware With Network Settings
    Log All Messages
    Message Should Arrive     ${BASE}/availability online
    Message Should Arrive     homeassistant/sensor/wio_ot_02524e444501/\\S+/config \\{
    Message Should Arrive     ${BASE}/state .*"water_temp_c":42.5,
    # boiler -> broker
    Execute Command           sysbus.boiler SetValue 25 0x3780
    Message Should Arrive     ${BASE}/state .*"water_temp_c":55.5,
    # broker -> boiler
    ${setpoint}=              Get Peer Number  boiler  GetValue 1
    Should Be Equal As Integers  ${setpoint}  0x2D00
    Broker                    pub  ${BASE}/cmd/ch_setpoint  {"value":52,"request_id":"renode-1"}
    Message Should Arrive     ${BASE}/cmd_result .*"request_id":"renode-1","command":"ch_setpoint","accepted":true
    Execute Command           emulation RunFor "3"
    ${setpoint}=              Get Peer Number  boiler  GetValue 1
    Should Be Equal As Integers  ${setpoint}  0x3400
    # a value the firmware has to refuse does not get there
    Broker                    pub  ${BASE}/cmd/ch_setpoint  {"value":99,"request_id":"renode-2"}
    Message Should Arrive     ${BASE}/cmd_result .*"request_id":"renode-2",.*"accepted":false,.*"reason":"out_of_range"
    Execute Command           emulation RunFor "3"
    ${setpoint}=              Get Peer Number  boiler  GetValue 1
    Should Be Equal As Integers  ${setpoint}  0x3400
    Radio Should Have No Bad Frames

Firmware Should Set Its Clock And Send Its Log Over UDP
    Start Firmware With Network Settings
    Wait For Line On Uart     Time synced: 2026-01-02 03:04:05 UTC  timeout=12
    Execute Command           emulation RunFor "2"
    Wait Until Keyword Succeeds  3s  100ms  Collected Log Should Contain  Time synced: 2026-01-02 03:04:05 UTC
    Radio Should Have No Bad Frames

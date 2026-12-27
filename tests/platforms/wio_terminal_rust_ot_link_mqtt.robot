*** Comments ***
rust_ot_wio as the boiler end of an OpenTherm link, with MQTT and the UDP log over the same radio.
Needs Docker, firmware and a program built from another repository, so it is not listed in tests/tests.yaml.

*** Settings ***
Suite Setup                   Setup With Broker
Suite Teardown                Teardown With Broker
Test Teardown                 Stop Link Test
Resource                      ${CURDIR}/wio_terminal_common/ot_link.resource

*** Test Cases ***
Link And Broker Should Share The Radio
    ${port}=                  Start Thermostat End  ${BOILER_HOST}  41
    Start Wio With Link       ${port}  ${BROKER_PORT}
    Log All Messages
    Message Should Arrive     ${BASE}/availability online  30
    Run Until                 30  Setpoint On The Bus Should Be  65
    Message Should Arrive     homeassistant/binary_sensor/.*/ot_link/config .*"stat_t":"~/diag"
    Message Should Arrive     ${BASE}/diag .*"ot_link":true,"ot_link_role":"boiler"
    Execute Command           sysbus.boiler ResetStatistics
    # a lease goes first, as with a thermostat on this device; it too waits for the boost
    Broker                    pub  ${BASE}/cmd/ch_setpoint  {"value":52,"request_id":"link-1"}
    Message Should Arrive     ${BASE}/cmd_result .*"request_id":"link-1","command":"ch_setpoint","accepted":true
    Execute Command           emulation RunFor "5"
    Setpoint On The Bus Should Be  65
    Broker                    pub  ${BASE}/cmd/release_lease  {"request_id":"link-2"}
    Message Should Arrive     ${BASE}/cmd_result .*"request_id":"link-2",.*"accepted":true
    Run Until                 60  Setpoint On The Bus Should Be  41
    Thermostat End Should Say  linked with  flame on
    ${pause}=                 Get Peer Number  boiler  LongestPause
    Should Be True            ${pause} < 500  ${pause} ms without a request
    Peer Property Should Be   boiler  FrameErrors  0
    Radio Should Have No Bad Frames

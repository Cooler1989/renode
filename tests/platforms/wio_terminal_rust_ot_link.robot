*** Comments ***
rust_ot_wio as the boiler end of an OpenTherm link (doc/ot_link_plan.md there): the thermostat is on another device, the
boiler with the real timer/DMA driver here.
Needs firmware and a program built from another repository, so it is not listed in tests/tests.yaml.

*** Settings ***
Test Teardown                 Stop Link Test
Resource                      ${CURDIR}/wio_terminal_common/ot_link.resource

*** Test Cases ***
Thermostat On Another Device Should Heat With The Boost
    ${port}=                  Start Thermostat End  ${BOILER_HOST}  41
    Start Wio With Link       ${port}
    Wait For Line On Uart     Thermostat link up  timeout=30
    Execute Command           sysbus.boiler ResetStatistics
    Run Until                 20  Flame Should Be  True
    # the boost belongs to the boiler end: 41 + 24, right after the flame
    Run Until                 5  Setpoint On The Bus Should Be  65
    # another wish waits for the end of the boost
    Type At Thermostat End    thermostat 45
    Execute Command           emulation RunFor "15"
    Setpoint On The Bus Should Be  65
    Run Until                 40  Setpoint On The Bus Should Be  45
    Thermostat End Should Say  linked with  flame on
    Peer Property Should Be   boiler  FrameErrors  0
    Received Bits Should Be In Specification  boiler
    ${pause}=                 Get Peer Number  boiler  LongestPause
    Should Be True            ${pause} < 500  ${pause} ms without a request

Boiler Bus Should Not Notice Radio Faults
    ${port}=                  Start Thermostat End  ${BOILER_HOST}  41
    Start Wio With Link       ${port}
    Wait For Line On Uart     Thermostat link up  timeout=30
    Run Until                 20  Setpoint On The Bus Should Be  65
    Execute Command           sysbus.boiler ResetStatistics
    Execute Command           ${RADIO} DamageReplies 3
    Execute Command           emulation RunFor "5"
    Execute Command           ${RADIO} DropConnection
    Execute Command           emulation RunFor "10"
    Execute Command           ${RADIO} Hung true
    Execute Command           emulation RunFor "15"
    Setpoint On The Bus Should Be  65
    Execute Command           ${RADIO} Hung false
    ${pause}=                 Get Peer Number  boiler  LongestPause
    Should Be True            ${pause} < 500  ${pause} ms without a request
    Peer Property Should Be   boiler  FrameErrors  0
    # and the link comes back by itself
    ${before}=                Lines Of Thermostat End
    Type At Thermostat End    thermostat 47
    Run Until                 60  Setpoint On The Bus Should Be  47

Restarted Boiler End Should Go On
    ${port}=                  Start Thermostat End  ${BOILER_HOST}  41
    Start Wio With Link       ${port}
    Wait For Line On Uart     Thermostat link up  timeout=30
    Run Until                 20  Flame Should Be  True
    Restart Wio
    # another session number, or the thermostat end would take it for an old message
    Wait For Line On Uart     Thermostat link up  timeout=30
    # the setpoint of the thermostat, not the 45 of this device
    Run Until                 60  Setpoint On The Bus Should Be  41

Device With Another Key Should Not Command
    ${other}=                 Evaluate  "ab" * 32
    ${port}=                  Start Thermostat End  ${BOILER_HOST}  41  key=${other}
    Start Wio With Link       ${port}
    # Only the device that is called can tell; it does not answer a stranger
    Run Until                 40  Thermostat End Should Say  refused: Tag
    Execute Command           emulation RunFor "15"
    ${setpoint}=              Get Peer Number  boiler  GetValue 1
    Should Be True            ${setpoint} != 0x2900
    Thermostat End Should Say  NOT LINKED

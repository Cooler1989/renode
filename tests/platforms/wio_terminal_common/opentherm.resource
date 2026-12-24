*** Comments ***
Runs firmware with its real OpenTherm bus drivers against sysbus.boiler (and sysbus.thermostat), see
platforms/cpus/atsamd5x/OpenThermPeer.cs.

*** Settings ***
Resource                      ${CURDIR}/firmware.resource

*** Variables ***
${BOILER_BOARD}               @platforms/boards/wio_terminal_ot_boiler.repl
${PROXY_BOARD}                @platforms/boards/wio_terminal_ot_proxy.repl

*** Keywords ***
Get Peer Number
    [Arguments]               ${peer}  ${property}
    ${value}=                 Execute Command  sysbus.${peer} ${property}
    ${value}=                 Convert To Integer  ${value.strip()}
    RETURN                    ${value}

Peer Property Should Be
    [Arguments]               ${peer}  ${property}  ${expected}
    ${value}=                 Get Peer Number  ${peer}  ${property}
    Should Be Equal As Integers  ${value}  ${expected}  ${peer} ${property}

Received Bits Should Be In Specification
    # OpenTherm 2.2: 900..1150 us between the mid-bit transitions
    [Arguments]               ${peer}
    ${shortest}=              Get Peer Number  ${peer}  ShortestBit
    ${longest}=               Get Peer Number  ${peer}  LongestBit
    Should Be True            ${shortest} >= 900 and ${longest} <= 1150  Bit length ${shortest}..${longest} us

Controller Should Read The Boiler
    [Arguments]               ${variant}
    Create Wio Machine        ${variant}  ${BOILER_BOARD}
    # IDs the controller probes; unknown ones are logged as OT-FAIL and would hide real failures
    Execute Command           sysbus.boiler SetValue 27 0
    Execute Command           sysbus.boiler SetValue 127 0
    Wait For Line On Uart     HEAT read: CH temperature Celsius(42.5)  timeout=5
    Wait For Line On Uart     HEAT read: DHW temperature Celsius(48.0)  timeout=5
    # The setpoint the firmware logs as sent has reached the boiler
    ${setpoint}=              Get Peer Number  boiler  GetValue 1
    Should Be Equal As Integers  ${setpoint}  0x2D00
    # Another value shows up in the firmware
    Execute Command           sysbus.boiler SetValue 25 0x3780
    Wait For Line On Uart     HEAT read: CH temperature Celsius(55.5)  timeout=10
    Peer Property Should Be   boiler  FrameErrors  0
    Received Bits Should Be In Specification  boiler

Proxy Should Pass Requests And Answers
    [Arguments]               ${variant}
    Create Wio Machine        ${variant}  ${PROXY_BOARD}
    Wait For Line On Uart     OT proxy started: mode=PASS thermostat=HW  timeout=5
    Wait For Line On Uart     HEAT ctrl: CH setpoint sent Celsius(45.0)  timeout=5
    Wait For Line On Uart     HEAT read: CH temperature Celsius(42.5)  timeout=5
    ${setpoint}=              Get Peer Number  boiler  GetValue 1
    Should Be Equal As Integers  ${setpoint}  0x2D00
    Execute Command           emulation RunFor "0.3"
    Peer Property Should Be   thermostat  FramesReceived  3
    Peer Property Should Be   thermostat  AnswerTimeouts  0
    # the answer the thermostat got last: READ-ACK, ID 25, 42.5 (parity bit masked)
    ${answer}=                Get Peer Number  thermostat  LastFrame
    ${answer}=                Evaluate  ${answer} & 0x7FFFFFFF
    Should Be Equal As Integers  ${answer}  0x40192A80
    FOR  ${peer}  IN  boiler  thermostat
        Peer Property Should Be  ${peer}  FrameErrors  0
        Received Bits Should Be In Specification  ${peer}
    END

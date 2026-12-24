*** Comments ***
rust_ot_wio boiler_controller with the timer/DMA OpenTherm driver (ot-mfrq) on the emulated bus.
Not listed in tests/tests.yaml because it needs firmware built from another repository.

*** Settings ***
Resource                      ${CURDIR}/wio_terminal_common/opentherm.resource

*** Test Cases ***
Timer DMA Driver Should Read The Boiler And Survive A Missing Answer
    Controller Should Read The Boiler  hw_mfrq
    Peer Property Should Be   boiler  Glitches  0
    # at least 20 transactions in a row, all of them good
    Execute Command           emulation RunFor "1.5"
    ${sent}=                  Get Peer Number  boiler  FramesSent
    ${received}=              Get Peer Number  boiler  FramesReceived
    Should Be True            ${sent} >= 20 and ${received} - ${sent} <= 1  ${received} requests, ${sent} answers
    Execute Command           sysbus.boiler IgnoreRequests 1
    Wait For Line On Uart     OT-FAIL id=\\d+ [RW] st=(CTMO|NOEDGE)  timeout=5  treatAsRegex=true
    Execute Command           sysbus.boiler SetValue 25 0x3000
    Wait For Line On Uart     HEAT read: CH temperature Celsius(48.0)  timeout=10

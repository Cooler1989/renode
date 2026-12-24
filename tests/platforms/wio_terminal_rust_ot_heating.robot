*** Comments ***
rust_ot_wio boiler_controller with the timer/DMA OpenTherm driver against a boiler that heats: start-up boost, modulation,
cooldown after the burner went off (boiler_controller_ot_lib).
Not listed in tests/tests.yaml because it needs firmware built from another repository.

*** Settings ***
Resource                      ${CURDIR}/wio_terminal_common/opentherm.resource

*** Keywords ***
Setpoint On The Bus Should Be
    [Arguments]               ${celsius}
    ${raw}=                   Get Peer Number  boiler  GetValue 1
    Should Be Equal As Numbers  ${raw / 256}  ${celsius}

*** Test Cases ***
Controller Should Follow A Burner Cycle
    Create Wio Machine        hw_mfrq  ${BOILER_BOARD}
    Execute Command           sysbus.boiler SetValue 27 0
    Execute Command           sysbus.boiler SetValue 127 0
    Execute Command           sysbus.boiler Simulate true
    # Same traffic on the bus as at 120 and in real time, but faster
    Execute Command           cpu0 PerformanceInMips 40
    Execute Command           emulation SetGlobalAdvanceImmediately true
    Execute Command           sysbus.boiler SetValue 25 0x2600
    Wait For Line On Uart     HEAT read: CH temperature Celsius(38.0)  timeout=5
    ${flame}=                 Execute Command  sysbus.boiler Flame
    Should Be Equal           ${flame.strip()}  False
    # Button A switches heating on
    Execute Command           sysbus.gpioC.button_a Press
    Execute Command           emulation RunFor "0.2"
    Execute Command           sysbus.gpioC.button_a Release
    Wait For Line On Uart     HEAT status: flame=true ch_active=true  timeout=10
    # boost: 45 + 24 for 45 s
    Execute Command           emulation RunFor "10"
    Setpoint On The Bus Should Be  69
    Execute Command           emulation RunFor "45"
    Setpoint On The Bus Should Be  45
    ${flame}=                 Execute Command  sysbus.boiler Flame
    Should Be Equal           ${flame.strip()}  True
    # The boiler switches off at setpoint + 8, then the firmware sends 45 - 10 for 30 s. Start close to it to save time
    Execute Command           sysbus.boiler SetValue 25 0x3480
    Wait For Line On Uart     HEAT status: flame=false  timeout=20
    Execute Command           emulation RunFor "5"
    Setpoint On The Bus Should Be  35
    Execute Command           emulation RunFor "28"
    Setpoint On The Bus Should Be  45
    Peer Property Should Be   boiler  BurnerStarts  1
    Peer Property Should Be   boiler  FrameErrors  0

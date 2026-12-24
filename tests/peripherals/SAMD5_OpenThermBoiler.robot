*** Comments ***
The simulated boiler (OpenThermPeer.cs with Simulate, BoilerThermalModel.cs), driven over the bus by an OpenThermPeer as
thermostat, without a CPU. The expected numbers are those of the reference, boiler_simulation_ot_lib/doc/sim_model_reference.py;
requests arrive up to 3 s after the start, so they are compared with a tolerance.

*** Variables ***
${MODELS}                       ${CURDIR}/../../platforms/cpus/atsamd5x
${BOILER}                       sysbus.boiler
${THERMOSTAT}                   sysbus.thermostat

*** Keywords ***
Create Machine
    ${platform}=                Catenate  SEPARATOR=${\n}
    ...  """
    ...  boiler: Miscellaneous.OpenThermPeer @ sysbus
    ...  ${SPACE*4}outputIdleHigh: true
    ...  ${SPACE*4}0 -> thermostat@0
    ...  ${SPACE*4}preinit:
    ...  ${SPACE*8}include '${MODELS}/BoilerThermalModel.cs'
    ...  ${SPACE*8}include '${MODELS}/OpenThermPeer.cs'
    ...  thermostat: Miscellaneous.OpenThermPeer @ sysbus
    ...  ${SPACE*4}isThermostat: true
    ...  ${SPACE*4}outputIdleHigh: true
    ...  ${SPACE*4}0 -> boiler@0
    ...  """
    Execute Command             mach create
    Execute Command             machine LoadPlatformDescriptionFromString ${platform}

Request
    # Status (0x100 = CH enable, 0x200 = DHW enable), CH setpoint and DHW setpoint in turn
    [Arguments]                 ${status}  ${ch_setpoint}  ${dhw_setpoint}
    Execute Command             ${THERMOSTAT} SetRequest 0 0 ${status}
    ${raw}=                     Evaluate  int(${ch_setpoint} * 256)
    Execute Command             ${THERMOSTAT} AddRequest 1 1 ${raw}
    ${raw}=                     Evaluate  int(${dhw_setpoint} * 256)
    Execute Command             ${THERMOSTAT} AddRequest 1 56 ${raw}

Set Temperature
    [Arguments]                 ${id}  ${celsius}
    ${raw}=                     Evaluate  int(${celsius} * 256)
    Execute Command             ${BOILER} SetValue ${id} ${raw}

Run For
    [Arguments]                 ${seconds}
    Execute Command             emulation RunFor "${seconds}"

Number Should Be
    [Arguments]                 ${property}  ${expected}  ${tolerance}=0
    ${value}=                   Execute Command  ${BOILER} ${property}
    ${value}=                   Evaluate  float(int('${value.strip()}', 0)) if '${value.strip()}'.startswith('0x') else float('${value.strip()}')
    Should Be True              abs(${value} - ${expected}) <= ${tolerance}  ${property} is ${value}, not ${expected} +- ${tolerance}

Text Should Be
    [Arguments]                 ${property}  ${expected}
    ${value}=                   Execute Command  ${BOILER} ${property}
    Should Be Equal             ${value.strip()}  ${expected}

Wait Until Flame Is
    # Returns the seconds it took, in steps of the model
    [Arguments]                 ${expected}  ${timeout}
    ${steps}=                   Evaluate  int(${timeout}) * 4
    FOR  ${step}  IN RANGE  ${steps}
        ${flame}=               Execute Command  ${BOILER} Flame
        IF  '${flame.strip()}' == '${expected}'  RETURN  ${step / 4}
        Run For                 0.25
    END
    Fail                        Flame is not ${expected} after ${timeout} s

*** Test Cases ***
Should Keep Its Values Without Simulation
    Create Machine
    Request                     0x300  60  60
    Run For                     30
    Number Should Be            GetValue 0     0
    Number Should Be            GetValue 25    0x2A80
    Text Should Be              Flame          False

Should Stay Off Without Demand
    Create Machine
    Execute Command             ${BOILER} Simulate true
    Request                     0x0  45  50
    Run For                     600
    Text Should Be              Flame          False
    Text Should Be              Heating        None
    Number Should Be            TankTemperature  52.11  0.05
    Number Should Be            BurnerStarts   0

Should Follow The Measured Burner Start
    Create Machine
    Execute Command             ${BOILER} Simulate true
    Set Temperature             25  39
    Request                     0x100  69  50
    Wait Until Flame Is         True  5
    Run For                     12
    Number Should Be            BurnerPower      19800  0
    Number Should Be            FlowTemperature  60.55  0.5
    # The slave status goes over the bus: CH mode and flame; modulation 99 %
    Number Should Be            GetValue 0     0x0A
    Number Should Be            GetValue 17    0x6300
    # The start phase ends after 15 s, then the power falls by 800 W per second
    Run For                     17
    Text Should Be              BurnerPhase    Modulating
    Number Should Be            BurnerPower    8600  400

Should Cycle Around The Setpoint
    Create Machine
    Execute Command             ${BOILER} Simulate true
    Set Temperature             25  39
    # The controller's boost, 60 s here, keeps the burner on over its start
    Request                     0x100  69  50
    Wait Until Flame Is         True  5
    Run For                     60
    Request                     0x100  45  50
    ${burn}=                    Wait Until Flame Is  False  300
    Should Be True              abs(60 + ${burn} - 236) <= 6  Burned for 60 + ${burn} s
    Number Should Be            FlowTemperature  52.58  0.6
    ${pause}=                   Wait Until Flame Is  True  400
    Should Be True              abs(${pause} - 285) <= 6  Paused for ${pause} s
    Number Should Be            FlowTemperature  39  1.5
    Number Should Be            GetValue 116   2

Should Cycle Shortly Without Boost
    Create Machine
    Execute Command             ${BOILER} Simulate true
    Set Temperature             25  39
    Request                     0x100  45  50
    Run For                     900
    Number Should Be            BurnerStarts   19  1

Should Heat The Tank First
    Create Machine
    Execute Command             ${BOILER} Simulate true
    Set Temperature             25  39
    Request                     0x300  45  60
    Run For                     30
    Text Should Be              Heating        Dhw
    Number Should Be            GetValue 0     0x0C
    # the heating loop gets nothing meanwhile
    Number Should Be            ReturnTemperature  38.5  0.4
    Run For                     45
    Number Should Be            TankTemperature    60  0.3
    # The flow is still far above the CH setpoint, so CH follows only when it has cooled down
    Text Should Be              Heating        None
    Wait Until Flame Is         True  50
    Text Should Be              Heating        Ch

Should Cool The Tank When Water Is Drawn
    Create Machine
    Execute Command             ${BOILER} Simulate true
    Set Temperature             26  50
    Request                     0x200  45  50
    Execute Command             ${BOILER} TapFlow 6
    # 63.75 s from 50 to 45
    Run For                     60
    Text Should Be              Flame          False
    ${seconds}=                 Wait Until Flame Is  True  10
    Number Should Be            TankTemperature  45  0.6
    Number Should Be            GetValue 19    0x600
    # the burner can hold it
    Run For                     300
    Number Should Be            TankTemperature  49.4  1

Should Take Parameters And Keep Its Temperature Over A Reset
    Create Machine
    Execute Command             ${BOILER} Simulate true
    Set Temperature             26  47
    Execute Command             ${BOILER} UseRealTimes
    Execute Command             ${BOILER} SetParameter "ChPowerLimit" 12000
    Number Should Be            GetParameter "ChSpeedup"     1
    Number Should Be            GetParameter "ChPowerLimit"  12000
    Run Keyword And Expect Error  *No parameter 'Nonsense'*  Execute Command  ${BOILER} SetParameter "Nonsense" 1
    Run Keyword And Expect Error  *Only a boiler*  Execute Command  ${THERMOSTAT} Simulate true
    Execute Command             machine Reset
    Number Should Be            TankTemperature  47  0.1
    Text Should Be              Simulate       True

Should Leave A Removed Value Unknown
    Create Machine
    Execute Command             ${BOILER} Simulate true
    Execute Command             ${BOILER} RemoveValue 28
    Run For                     5
    Run Keyword And Expect Error  *No value for data ID 28*  Execute Command  ${BOILER} GetValue 28

Should Start On Its Internal Setpoint Until It Gets One
    Create Machine
    Execute Command             ${BOILER} Simulate true
    # Only the status: CH enabled, no setpoint. With the 16 degrees of the reference nothing happens
    Execute Command             ${THERMOSTAT} SetRequest 0 0 0x100
    Run For                     10
    Text Should Be              Flame          False
    Execute Command             ${BOILER} InternalSetpoint 45
    Wait Until Flame Is         True  5
    # A setpoint from the bus replaces it, also when the property is set again
    Request                     0x100  20  50
    Run For                     5
    Execute Command             ${BOILER} InternalSetpoint 60
    Run For                     5
    Text Should Be              Flame          False

Should Report CH Mode Between Burns If Told To
    Create Machine
    Execute Command             ${BOILER} Simulate true
    Set Temperature             25  50
    Request                     0x100  45  50
    Run For                     5
    Text Should Be              Flame          False
    Number Should Be            GetValue 0     0
    Execute Command             ${BOILER} ChModeFollowsEnable true
    Run For                     1
    Number Should Be            GetValue 0     2
    # Not while CH is off
    Request                     0x0  45  50
    Run For                     5
    Number Should Be            GetValue 0     0

*** Comments ***
wio-viessmann-open-therm (C++) switches a boiler on that heats, boosts at the burner start and starts a second burn.
Build the ELF with tools/wio_terminal/build_cpp_firmware.sh. Not listed in tests/tests.yaml because of that.

*** Settings ***
Resource                      ${CURDIR}/wio_terminal_common/opentherm.resource

*** Variables ***
${CPP_ELF}                    ${ELF_DIR}/cpp_new_opentherm_env.elf

*** Keywords ***
Press Switch
    [Arguments]               ${name}  ${times}=1
    FOR  ${i}  IN RANGE  ${times}
        Execute Command       sysbus.gpioD.switch_${name} Press
        Execute Command       emulation RunFor "0.25"
        Execute Command       sysbus.gpioD.switch_${name} Release
        Execute Command       emulation RunFor "0.25"
    END

Setpoint On The Bus Should Be
    [Arguments]               ${celsius}
    ${raw}=                   Get Peer Number  boiler  GetValue 1
    Should Be Equal As Numbers  ${raw / 256}  ${celsius}

*** Test Cases ***
Firmware Should Heat And Start A Second Burn
    File Should Exist         ${CPP_ELF}  Build it with tools/wio_terminal/build_cpp_firmware.sh
    Execute Command           $bin=@${CPP_ELF}
    Execute Command           emulation SetGlobalAdvanceImmediately true
    Execute Command           include @scripts/single-node/wio_terminal_cpp_boiler.resc
    # 10 s pause between two burns
    Execute Command           sysbus.boiler SetParameter "AntiCycle" 60
    Create Terminal Tester    sysbus.usbSerialTap  defaultPauseEmulation=True
    Wait For Line On Uart     All tasks finished second initialisation phase  timeout=15
    # The menu takes a moment to appear, and the first press only wakes the display
    Execute Command           emulation RunFor "2"
    Press Switch              up
    # CH on, setpoint 16 + 8, confirm
    Press Switch              up
    Wait For Line On Uart     5 Way Up  timeout=1
    Press Switch              right  8
    Press Switch              press
    Wait For Line On Uart     Got Viessmann queue CH ctrl: msg.value = 0x1  timeout=2
    Wait For Line On Uart     New setpoint: 24  timeout=10
    Wait For Line On Uart     New setpoint: 44  timeout=5
    Setpoint On The Bus Should Be  44
    Peer Property Should Be   boiler  BurnerStarts  1
    # Too hot: the burner goes off, the boost ends
    Execute Command           sysbus.boiler SetValue 25 0x3600
    Wait For Line On Uart     New setpoint: 24  timeout=5
    Setpoint On The Bus Should Be  24
    # Cooled down: the next burn, with boost
    Execute Command           sysbus.boiler SetValue 25 0x1000
    Wait For Line On Uart     New setpoint: 44  timeout=15
    Peer Property Should Be   boiler  BurnerStarts  2
    Peer Property Should Be   boiler  FrameErrors  0

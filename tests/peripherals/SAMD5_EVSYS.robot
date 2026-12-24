*** Comments ***
Event system without a CPU, with the real EIC and TC models around it: EXTINT0 -> generator 18 -> user 46 -> TC2.

*** Variables ***
${MODELS}                       ${CURDIR}/../../platforms/cpus/atsamd5x
${EIC}                          0x40002800
${EVSYS}                        0x4100E000
${TC2}                          0x4101A000

*** Keywords ***
Create Machine
    ${platform}=                Catenate  SEPARATOR=${\n}
    ...  """
    ...  eic: IRQControllers.SAMD5_EIC @ sysbus ${EIC}
    ...  ${SPACE*4}\[16-31] -> evsys@[18-33]
    ...  ${SPACE*4}preinit:
    ...  ${SPACE*8}include '${MODELS}/SAMD5_EIC.cs'
    ...  evsys: Miscellaneous.SAMD5_EVSYS @ sysbus ${EVSYS}
    ...  ${SPACE*4}46 -> tc2@0 | user@0
    ...  ${SPACE*4}preinit:
    ...  ${SPACE*8}include '${MODELS}/SAMD5_EVSYS.cs'
    ...  tc2: Timers.SAMD5_TC @ sysbus ${TC2}
    ...  ${SPACE*4}frequency: 1000000
    ...  ${SPACE*4}preinit:
    ...  ${SPACE*8}include '${MODELS}/SAMD5_TC.cs'
    ...  probe: GPIOPort.STM32_GPIOPort @ sysbus <0x50000000, +0x400>
    ...  user: Miscellaneous.LED @ probe 0
    ...  """
    Execute Command             mach create
    Execute Command             machine LoadPlatformDescriptionFromString ${platform}

Set Register
    [Arguments]                 ${width}  ${address}  ${value}
    Execute Command             sysbus Write${width} ${address} ${value}

Register Should Be
    [Arguments]                 ${width}  ${address}  ${expected}
    ${value}=                   Execute Command  sysbus Read${width} ${address}
    Should Be Equal As Integers  ${value}  ${expected}

Route EXTINT0 To TC2
    [Arguments]                 ${sense}
    Set Register                DoubleWord  0x4000281C  ${sense}
    Set Register                DoubleWord  0x40002808  0x1
    Set Register                Byte  ${EIC}  0x2
    # USER46 = channel 0 + 1; channel 0: EVGEN = 18, asynchronous path
    Set Register                DoubleWord  0x4100E1D8  0x1
    Set Register                DoubleWord  0x4100E020  0x212

User Should Be
    [Arguments]                 ${expected}
    ${state}=                   Execute Command  sysbus.probe.user State
    Should Contain              ${state}  ${expected}

*** Test Cases ***
Should Have Reset Values
    Create Machine
    Register Should Be          DoubleWord  0x4100E020  0x8000
    Register Should Be          DoubleWord  0x4100E080  0
    Register Should Be          DoubleWord  0x4100E1D8  0
    Register Should Be          DoubleWord  0x4100E018  0

Should Pass Level On Asynchronous Path
    Create Machine
    Route EXTINT0 To TC2        0x4
    User Should Be              False
    Execute Command             sysbus.eic OnGPIO 0 true
    User Should Be              True
    Execute Command             sysbus.eic OnGPIO 0 false
    User Should Be              False

Should Apply Current Level When Routed
    Create Machine
    Execute Command             sysbus.eic OnGPIO 0 true
    Route EXTINT0 To TC2        0x4
    User Should Be              True
    Set Register                DoubleWord  0x4100E1D8  0
    User Should Be              False

Should Time Stamp Both Edges Of A Pin
    Create Machine
    # as the ot_proxy thermostat input: EIC sense BOTH, TC COUNT32 | CAPTEN0, TCEI | EVACT = STAMP
    Route EXTINT0 To TC2        0x3
    Set Register                Word  0x4101A006  0x24
    Set Register                DoubleWord  ${TC2}  0x00010008
    Set Register                DoubleWord  ${TC2}  0x0001000A
    Execute Command             emulation RunFor "0.001"
    Execute Command             sysbus.eic OnGPIO 0 true
    Register Should Be          Byte  0x4101A00A  0x10
    Register Should Be          DoubleWord  0x4101A01C  1000
    Execute Command             emulation RunFor "0.0005"
    Execute Command             sysbus.eic OnGPIO 0 false
    Register Should Be          DoubleWord  0x4101A01C  1500

Should Measure Period And Width Of A Pin
    Create Machine
    # as the timer/DMA driver: EIC level sense, TC COUNT16 | CAPTEN0 | CAPTEN1, TCEI | EVACT = PPW
    Route EXTINT0 To TC2        0x4
    Set Register                Word  0x4101A006  0x25
    Set Register                DoubleWord  ${TC2}  0x00030000
    Set Register                DoubleWord  ${TC2}  0x00030002
    Execute Command             emulation RunFor "0.002"
    Execute Command             sysbus.eic OnGPIO 0 true
    Register Should Be          Word  0x4101A01C  2000
    Execute Command             emulation RunFor "0.0005"
    Execute Command             sysbus.eic OnGPIO 0 false
    Register Should Be          Word  0x4101A01E  500
    Execute Command             emulation RunFor "0.0007"
    Execute Command             sysbus.eic OnGPIO 0 true
    Register Should Be          Word  0x4101A01C  1200

Should Pulse Users On Software Event
    Create Machine
    Set Register                DoubleWord  0x4100E1D8  0x1
    # TC2: EVACT = START waits for the event
    Set Register                Word  0x4101A006  0x23
    Set Register                DoubleWord  ${TC2}  0x2
    Execute Command             emulation RunFor "0.001"
    Register Should Be          Word  0x4101A014  0
    Set Register                DoubleWord  0x4100E004  0x1
    Execute Command             emulation RunFor "0.001"
    Register Should Be          Word  0x4101A014  1000

Should Reset On SWRST
    Create Machine
    Route EXTINT0 To TC2        0x4
    Set Register                Byte  ${EVSYS}  0x1
    Register Should Be          DoubleWord  0x4100E020  0x8000
    Register Should Be          DoubleWord  0x4100E1D8  0

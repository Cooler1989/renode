*** Comments ***
Two timers without a CPU: "gen" drives waveforms, "cap" sees gen's WO[0] on its event input and its WO[0] pad.
Register offsets: CTRLA 00, CTRLBCLR 04, CTRLBSET 05, EVCTRL 06, INTENSET 09, INTFLAG 0A, STATUS 0B, WAVE 0C, DRVCTRL 0D,
SYNCBUSY 10, COUNT 14, PER 1B, CC 1C, CCBUF 30.

*** Variables ***
${SOURCE}                       ${CURDIR}/../../platforms/cpus/atsamd5x/SAMD5_TC.cs
${GEN}                          0x40003800
${CAP}                          0x40003C00
${OVF}                          0x01
${ERR}                          0x02
${MC0}                          0x10
${MC1}                          0x20

*** Keywords ***
Create Machine
    # 1 MHz timer clock: one tick is 1 us. The LEDs show line levels; "probe" hosts them.
    ${platform}=                Catenate  SEPARATOR=${\n}
    ...  """
    ...  gen: Timers.SAMD5_TC @ sysbus ${GEN}
    ...  ${SPACE*4}frequency: 1000000
    ...  ${SPACE*4}0 -> irq@0
    ...  ${SPACE*4}4 -> wo0@0 | cap@0 | cap@1
    ...  ${SPACE*4}5 -> wo1@0
    ...  ${SPACE*4}preinit:
    ...  ${SPACE*8}include '${SOURCE}'
    ...  cap: Timers.SAMD5_TC @ sysbus ${CAP}
    ...  ${SPACE*4}frequency: 1000000
    ...  probe: GPIOPort.STM32_GPIOPort @ sysbus <0x50000000, +0x400>
    ...  irq: Miscellaneous.LED @ probe 0
    ...  wo0: Miscellaneous.LED @ probe 1
    ...  wo1: Miscellaneous.LED @ probe 2
    ...  """
    Execute Command             mach create
    Execute Command             machine LoadPlatformDescriptionFromString ${platform}

Set Register
    [Arguments]                 ${width}  ${timer}  ${offset}  ${value}
    ${address}=                 Evaluate  hex(${timer} + ${offset})
    Execute Command             sysbus Write${width} ${address} ${value}

Get Register
    [Arguments]                 ${width}  ${timer}  ${offset}
    ${address}=                 Evaluate  hex(${timer} + ${offset})
    ${value}=                   Execute Command  sysbus Read${width} ${address}
    ${value}=                   Convert To Integer  ${value.strip()}
    RETURN                      ${value}

Register Should Be
    [Arguments]                 ${width}  ${timer}  ${offset}  ${expected}  ${tolerance}=0
    ${value}=                   Get Register  ${width}  ${timer}  ${offset}
    ${expected}=                Convert To Integer  ${expected}
    Should Be True              abs(${value} - ${expected}) <= ${tolerance}  Register ${offset}: ${value}, expected ${expected}

Run For
    [Arguments]                 ${seconds}
    Execute Command             emulation RunFor "${seconds}"

Line Should Be
    [Arguments]                 ${led}  ${expected}
    ${state}=                   Execute Command  sysbus.probe.${led} State
    Should Contain              ${state}  ${expected}

*** Test Cases ***
Should Have Reset Values
    Create Machine
    Register Should Be          DoubleWord  ${GEN}  0x00  0
    Register Should Be          Byte  ${GEN}  0x0B  0x01
    Register Should Be          DoubleWord  ${GEN}  0x10  0
    Set Register                DoubleWord  ${GEN}  0x00  0x4
    Register Should Be          Byte  ${GEN}  0x1B  0xFF

Should Count In 16 Bit Mode And Wrap
    Create Machine
    Set Register                DoubleWord  ${GEN}  0x00  0x2
    Register Should Be          Byte  ${GEN}  0x0B  0x00
    Run For                     0.001
    Register Should Be          Word  ${GEN}  0x14  1000
    Run For                     0.065
    Register Should Be          Word  ${GEN}  0x14  464
    Register Should Be          Byte  ${GEN}  0x0A  ${${OVF} + ${MC0} + ${MC1}}

Should Prescale
    Create Machine
    # DIV8
    Set Register                DoubleWord  ${GEN}  0x00  0x302
    Run For                     0.008
    Register Should Be          Word  ${GEN}  0x14  1000

Should Count In 32 Bit Mode
    Create Machine
    Set Register                DoubleWord  ${GEN}  0x00  0x8
    Set Register                DoubleWord  ${GEN}  0x20  100000
    Set Register                DoubleWord  ${GEN}  0x00  0xA
    Run For                     0.099
    Register Should Be          Byte  ${GEN}  0x0A  0
    Run For                     0.002
    Register Should Be          DoubleWord  ${GEN}  0x14  101000
    Register Should Be          Byte  ${GEN}  0x0A  ${MC1}

Should Raise Overflow Interrupt With Match Frequency Period
    Create Machine
    # MFRQ, CC0 = 999: period 1000 us
    Set Register                Byte  ${GEN}  0x0C  0x1
    Set Register                Word  ${GEN}  0x1C  999
    Set Register                Byte  ${GEN}  0x09  ${OVF}
    Set Register                DoubleWord  ${GEN}  0x00  0x2
    Run For                     0.0009
    Line Should Be              irq  False
    Run For                     0.0002
    Line Should Be              irq  True
    Set Register                Byte  ${GEN}  0x0A  ${OVF}
    Line Should Be              irq  False
    Run For                     0.0008
    Line Should Be              irq  False
    Run For                     0.0002
    Line Should Be              irq  True

Should Toggle Output 0 In Match Frequency Mode
    Create Machine
    # WO[0] toggles at the update, WO[1] at the CC1 match one tick later: both for 1000 us per level
    Set Register                Byte  ${GEN}  0x0C  0x1
    Set Register                Word  ${GEN}  0x1C  999
    Set Register                Word  ${GEN}  0x1E  1
    Set Register                DoubleWord  ${GEN}  0x00  0x2
    Create LED Tester           sysbus.probe.wo0  defaultTimeout=1
    Assert LED Is Blinking      testDuration=0.02  onDuration=0.001  offDuration=0.001  tolerance=0.01

Should Toggle Output 1 In Match Frequency Mode
    Create Machine
    # WO[0] toggles at the update, WO[1] at the CC1 match one tick later: both for 1000 us per level
    Set Register                Byte  ${GEN}  0x0C  0x1
    Set Register                Word  ${GEN}  0x1C  999
    Set Register                Word  ${GEN}  0x1E  1
    Set Register                DoubleWord  ${GEN}  0x00  0x2
    Create LED Tester           sysbus.probe.wo1  defaultTimeout=1
    Assert LED Is Blinking      testDuration=0.02  onDuration=0.001  offDuration=0.001  tolerance=0.01

Should Load Compare Buffer At Update
    Create Machine
    Set Register                Byte  ${GEN}  0x0C  0x1
    Set Register                Word  ${GEN}  0x1C  999
    Set Register                Word  ${GEN}  0x30  499
    # valid flag in STATUS, SYNCBUSY.CC0 set, writes to CC0 dropped
    Register Should Be          Byte  ${GEN}  0x0B  0x11
    Register Should Be          DoubleWord  ${GEN}  0x10  0x40
    Set Register                Word  ${GEN}  0x1C  5
    Register Should Be          Word  ${GEN}  0x1C  999
    Set Register                DoubleWord  ${GEN}  0x00  0x2
    Run For                     0.0009
    Register Should Be          Word  ${GEN}  0x1C  999
    Run For                     0.0002
    Register Should Be          Word  ${GEN}  0x1C  499
    Register Should Be          DoubleWord  ${GEN}  0x10  0
    Register Should Be          Word  ${GEN}  0x14  100

Should Generate Normal PWM In 8 Bit Mode
    Create Machine
    # COUNT8, NPWM, PER = 99, CC1 = 25: high 25 us of 100 us. DIV1 at 1 MHz
    Set Register                DoubleWord  ${GEN}  0x00  0x4
    Set Register                Byte  ${GEN}  0x0C  0x2
    Set Register                Byte  ${GEN}  0x1B  99
    Set Register                Byte  ${GEN}  0x1D  25
    Set Register                DoubleWord  ${GEN}  0x00  0x6
    Create LED Tester           sysbus.probe.wo1  defaultTimeout=1
    Assert LED Is Blinking      testDuration=0.002  onDuration=0.000025  offDuration=0.000075  tolerance=0.01

Should Hold PWM Output At Extreme Duty
    Create Machine
    # As the rust_ot_wio transmitter: PER = 233, CC1 = 0xFF is always high, CC1 = 0 always low
    Set Register                DoubleWord  ${GEN}  0x00  0x4
    Set Register                Byte  ${GEN}  0x0C  0x2
    Set Register                Byte  ${GEN}  0x1B  233
    Set Register                Byte  ${GEN}  0x1D  0xFF
    Set Register                DoubleWord  ${GEN}  0x00  0x6
    Create LED Tester           sysbus.probe.wo1  defaultTimeout=0
    Assert And Hold LED State   true  timeoutAssert=0  timeoutHold=0.002
    Execute Command             pause
    Set Register                Byte  ${GEN}  0x31  0
    Run For                     0.0003
    Assert And Hold LED State   false  timeoutAssert=0  timeoutHold=0.002

Should Invert Output
    Create Machine
    Set Register                Byte  ${GEN}  0x0D  0x1
    Line Should Be              wo0  True
    Set Register                Byte  ${GEN}  0x0C  0x1
    Set Register                Word  ${GEN}  0x1C  999
    Set Register                DoubleWord  ${GEN}  0x00  0x2
    Line Should Be              wo0  True
    Run For                     0.0011
    Line Should Be              wo0  False
    # STOP drives the output low although it is inverted
    Run For                     0.001
    Line Should Be              wo0  True
    Set Register                Byte  ${GEN}  0x05  0x40
    Line Should Be              wo0  False
    Register Should Be          Byte  ${GEN}  0x0B  0x01

Should Stop After One Shot
    Create Machine
    Set Register                Byte  ${GEN}  0x0C  0x1
    Set Register                Word  ${GEN}  0x1C  99
    Set Register                Byte  ${GEN}  0x05  0x4
    Set Register                DoubleWord  ${GEN}  0x00  0x2
    Run For                     0.001
    Register Should Be          Byte  ${GEN}  0x0B  0x01
    Register Should Be          Word  ${GEN}  0x14  0
    # RETRIGGER starts it again
    Set Register                Byte  ${GEN}  0x05  0x20
    Run For                     0.00005
    Register Should Be          Word  ${GEN}  0x14  50

Should Count Down
    Create Machine
    Set Register                Byte  ${GEN}  0x05  0x1
    Set Register                Word  ${GEN}  0x14  1000
    Set Register                DoubleWord  ${GEN}  0x00  0x2
    Run For                     0.0004
    Register Should Be          Word  ${GEN}  0x14  600
    Register Should Be          Byte  ${GEN}  0x0A  0
    Run For                     0.0007
    Register Should Be          Word  ${GEN}  0x14  ${65536 - 100}
    Register Should Be          Byte  ${GEN}  0x0A  ${${OVF} + ${MC0} + ${MC1}}

Should Move Compare Value While Running
    Create Machine
    # Inactivity timeout of the capture driver: CC1 is moved ahead of COUNT again and again
    Set Register                DoubleWord  ${GEN}  0x00  0x8
    Set Register                DoubleWord  ${GEN}  0x20  1000
    Set Register                DoubleWord  ${GEN}  0x00  0xA
    Run For                     0.0008
    Set Register                DoubleWord  ${GEN}  0x20  1800
    Run For                     0.0008
    Register Should Be          DoubleWord  ${GEN}  0x14  1600
    Register Should Be          Byte  ${GEN}  0x0A  0
    Run For                     0.0003
    Register Should Be          Byte  ${GEN}  0x0A  ${MC1}

Should Capture Rising Edges On Pin
    Create Machine
    # cap: COUNT32, CAPTEN0, COPEN0, EVACT = STAMP; gen: rising edges at 1000, 3000, 5000 us
    Set Register                Word  ${CAP}  0x06  0x4
    Set Register                DoubleWord  ${CAP}  0x00  0x00110008
    Set Register                DoubleWord  ${CAP}  0x00  0x0011000A
    Set Register                Byte  ${GEN}  0x0C  0x1
    Set Register                Word  ${GEN}  0x1C  999
    Set Register                DoubleWord  ${GEN}  0x00  0x2
    Run For                     0.0015
    Register Should Be          Byte  ${CAP}  0x0A  ${MC0}
    Register Should Be          DoubleWord  ${CAP}  0x1C  1000  tolerance=1
    # reading CC0 cleared the flag
    Register Should Be          Byte  ${CAP}  0x0A  0
    Run For                     0.002
    Register Should Be          DoubleWord  ${CAP}  0x1C  3000  tolerance=1

Should Not Wait For Buffer Of Capture Channel
    Create Machine
    # as wio-viessmann-open-therm: COUNT32 | CAPTEN0 | COPEN0, then CCBUF0 = 0 before the timer is enabled
    Set Register                DoubleWord  ${CAP}  0x00  0x00110008
    Set Register                DoubleWord  ${CAP}  0x30  0
    Register Should Be          DoubleWord  ${CAP}  0x10  0
    Register Should Be          Byte  ${CAP}  0x0B  0x01

Should Report Lost Capture
    Create Machine
    Set Register                Word  ${CAP}  0x06  0x4
    Set Register                DoubleWord  ${CAP}  0x00  0x00110008
    Set Register                DoubleWord  ${CAP}  0x00  0x0011000A
    Set Register                Byte  ${GEN}  0x0C  0x1
    Set Register                Word  ${GEN}  0x1C  999
    Set Register                DoubleWord  ${GEN}  0x00  0x2
    Run For                     0.0035
    Register Should Be          Byte  ${CAP}  0x0A  ${${ERR} + ${MC0}}
    Register Should Be          DoubleWord  ${CAP}  0x1C  1000  tolerance=1

Should Capture Period And Pulse Width On Events
    Create Machine
    # cap: COUNT16, CAPTEN0 | CAPTEN1, TCEI, EVACT = PPW; gen: MPWM-like signal from NPWM, 300 us high of 1000 us
    Set Register                Word  ${CAP}  0x06  0x25
    Set Register                DoubleWord  ${CAP}  0x00  0x00030000
    Set Register                DoubleWord  ${CAP}  0x00  0x00030002
    Set Register                DoubleWord  ${GEN}  0x00  0x304
    Set Register                Byte  ${GEN}  0x0C  0x2
    Set Register                Byte  ${GEN}  0x1B  124
    Set Register                Byte  ${GEN}  0x1C  50
    Set Register                DoubleWord  ${GEN}  0x00  0x306
    # ticks of 8 us: high 400 us, period 1000 us. First period is the time since the start
    Run For                     0.0005
    Get Register                Word  ${CAP}  0x1C
    Register Should Be          Word  ${CAP}  0x1E  400  tolerance=1
    Run For                     0.001
    Register Should Be          Word  ${CAP}  0x1C  1000  tolerance=1
    Register Should Be          Word  ${CAP}  0x1E  400  tolerance=1
    Register Should Be          Byte  ${CAP}  0x0A  0

Should Protect Configuration While Enabled
    Create Machine
    Set Register                DoubleWord  ${GEN}  0x00  0x2
    Set Register                DoubleWord  ${GEN}  0x00  0x306
    Register Should Be          DoubleWord  ${GEN}  0x00  0x2
    Set Register                Byte  ${GEN}  0x0C  0x1
    Register Should Be          Byte  ${GEN}  0x0C  0

Should Reset On SWRST
    Create Machine
    Set Register                Byte  ${GEN}  0x09  ${OVF}
    Set Register                Word  ${GEN}  0x1C  999
    Set Register                DoubleWord  ${GEN}  0x00  0x2
    Run For                     0.001
    Set Register                DoubleWord  ${GEN}  0x00  0x1
    Register Should Be          DoubleWord  ${GEN}  0x00  0
    Register Should Be          Word  ${GEN}  0x14  0
    Register Should Be          Word  ${GEN}  0x1C  0
    Register Should Be          Byte  ${GEN}  0x09  0
    Register Should Be          Byte  ${GEN}  0x0B  0x01

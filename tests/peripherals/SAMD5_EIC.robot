*** Variables ***
${SOURCE}                       ${CURDIR}/../../platforms/cpus/atsamd5x/SAMD5_EIC.cs
${CTRLA}                        0x40002800
${EVCTRL}                       0x40002808
${INTENCLR}                     0x4000280C
${INTENSET}                     0x40002810
${INTFLAG}                      0x40002814
${CONFIG0}                      0x4000281C
${CONFIG1}                      0x40002820
${PINSTATE}                     0x40002838

*** Keywords ***
Create Machine
    # irq3 / irq11: interrupt lines, ev3 / ev11: event outputs of EXTINT3 and EXTINT11. The LEDs only show line
    # levels; "probe" is there because an LED has to be registered at a GPIO port.
    ${platform}=                Catenate  SEPARATOR=${\n}
    ...  """
    ...  eic: IRQControllers.SAMD5_EIC @ sysbus 0x40002800
    ...  ${SPACE*4}3 -> irq3@0
    ...  ${SPACE*4}11 -> irq11@0
    ...  ${SPACE*4}19 -> ev3@0
    ...  ${SPACE*4}27 -> ev11@0
    ...  ${SPACE*4}preinit:
    ...  ${SPACE*8}include '${SOURCE}'
    ...  probe: GPIOPort.STM32_GPIOPort @ sysbus <0x50000000, +0x400>
    ...  irq3: Miscellaneous.LED @ probe 3
    ...  irq11: Miscellaneous.LED @ probe 11
    ...  ev3: Miscellaneous.LED @ probe 19
    ...  ev11: Miscellaneous.LED @ probe 27
    ...  """
    Execute Command             mach create
    Execute Command             machine LoadPlatformDescriptionFromString ${platform}

Register Should Be
    [Arguments]                 ${address}  ${expected}
    ${value}=                   Execute Command  sysbus ReadDoubleWord ${address}
    Should Be Equal As Integers  ${value}  ${expected}

Set Register
    [Arguments]                 ${address}  ${value}
    Execute Command             sysbus WriteDoubleWord ${address} ${value}

Set Pin
    [Arguments]                 ${line}  ${value}
    Execute Command             sysbus.eic OnGPIO ${line} ${value}

Line Should Be
    [Arguments]                 ${led}  ${expected}
    ${state}=                   Execute Command  sysbus.probe.${led} State
    Should Contain              ${state}  ${expected}

*** Test Cases ***
Should Have Reset Values
    Create Machine
    FOR  ${register}  IN  ${CTRLA}  ${EVCTRL}  ${INTENSET}  ${INTFLAG}  ${CONFIG0}  ${CONFIG1}  ${PINSTATE}
        Register Should Be      ${register}  0
    END

Should Detect Rising Edge Only
    Create Machine
    Set Register                ${CONFIG0}  0x1000
    Set Register                ${INTENSET}  0x8
    Set Register                ${CTRLA}  0x2
    Set Pin                     3  true
    Register Should Be          ${INTFLAG}  0x8
    Line Should Be              irq3  True
    Set Register                ${INTFLAG}  0x8
    Register Should Be          ${INTFLAG}  0
    Line Should Be              irq3  False
    Set Pin                     3  false
    Register Should Be          ${INTFLAG}  0

Should Detect Falling Edge Only
    Create Machine
    Set Pin                     11  true
    Set Register                ${CONFIG1}  0x2000
    Set Register                ${INTENSET}  0x800
    Set Register                ${CTRLA}  0x2
    Register Should Be          ${INTFLAG}  0
    Set Pin                     11  false
    Line Should Be              irq11  True
    Set Register                ${INTFLAG}  0x800
    Set Pin                     11  true
    Line Should Be              irq11  False

Should Detect Both Edges
    Create Machine
    # SENSE = BOTH with FILTEN, as rust_ot_wio configures its buttons
    Set Register                ${CONFIG0}  0xB000
    Set Register                ${INTENSET}  0x8
    Set Register                ${CTRLA}  0x2
    Set Pin                     3  true
    Register Should Be          ${INTFLAG}  0x8
    Set Register                ${INTFLAG}  0x8
    Set Pin                     3  false
    Register Should Be          ${INTFLAG}  0x8

Should Set Level Flag Again While Level Holds
    Create Machine
    Set Register                ${CONFIG0}  0x4000
    Set Register                ${CTRLA}  0x2
    Set Register                ${INTENSET}  0x8
    Set Pin                     3  true
    Set Register                ${INTFLAG}  0x8
    Register Should Be          ${INTFLAG}  0x8
    Line Should Be              irq3  True
    Set Pin                     3  false
    Line Should Be              irq3  True
    Set Register                ${INTFLAG}  0x8
    Line Should Be              irq3  False

Should Only Clear Written Flags
    Create Machine
    Set Register                ${CONFIG0}  0x1000
    Set Register                ${CONFIG1}  0x1000
    Set Register                ${CTRLA}  0x2
    Set Pin                     3  true
    Set Pin                     11  true
    Register Should Be          ${INTFLAG}  0x808
    # byte access to INTFLAG[15:8] must leave the low half alone
    Execute Command             sysbus WriteByte 0x40002815 0xFF
    Register Should Be          ${INTFLAG}  0x8

Should Not Detect While Disabled
    Create Machine
    Set Register                ${CONFIG0}  0x3000
    Set Pin                     3  true
    Register Should Be          ${INTFLAG}  0
    # enabling must not turn the old edge into a new one
    Set Register                ${CTRLA}  0x2
    Register Should Be          ${INTFLAG}  0
    Register Should Be          ${PINSTATE}  0x8

Should Mask Interrupts But Keep Flags
    Create Machine
    Set Register                ${CONFIG0}  0x3000
    Set Register                ${CTRLA}  0x2
    Set Pin                     3  true
    Register Should Be          ${INTFLAG}  0x8
    Line Should Be              irq3  False
    Set Register                ${INTENSET}  0x8
    Line Should Be              irq3  True
    Set Register                ${INTENCLR}  0x8
    Line Should Be              irq3  False
    Register Should Be          ${INTENSET}  0

Should Follow Level On Event Output
    Create Machine
    # EXTINT3 HIGH, EXTINT11 LOW
    Set Register                ${CONFIG0}  0x4000
    Set Register                ${CONFIG1}  0x5000
    Set Register                ${EVCTRL}  0x808
    Set Register                ${CTRLA}  0x2
    Line Should Be              ev3  False
    Line Should Be              ev11  True
    Set Pin                     3  true
    Set Pin                     11  true
    Line Should Be              ev3  True
    Line Should Be              ev11  False
    Set Pin                     3  false
    Line Should Be              ev3  False

Should Protect Configuration While Enabled
    Create Machine
    Set Register                ${CTRLA}  0x2
    Set Register                ${CONFIG0}  0x1000
    Set Register                ${EVCTRL}  0x8
    Register Should Be          ${CONFIG0}  0
    Register Should Be          ${EVCTRL}  0

Should Reset On SWRST
    Create Machine
    Set Register                ${CONFIG0}  0x1000
    Set Register                ${INTENSET}  0x8
    Set Register                ${CTRLA}  0x2
    Set Pin                     3  true
    Set Register                ${CTRLA}  0x1
    FOR  ${register}  IN  ${CTRLA}  ${INTENSET}  ${INTFLAG}  ${CONFIG0}
        Register Should Be      ${register}  0
    END
    Line Should Be              irq3  False

*** Comments ***
Watchdog and reset controller without a CPU. WDT: CTRLA 00, CONFIG 01, EWCTRL 02, INTENSET 05, INTFLAG 06, CLEAR 0C.
The clock is 1.024 kHz; period code n means 8 << n cycles.

*** Variables ***
${MODELS}                       ${CURDIR}/../../platforms/cpus/atsamd5x
${CTRLA}                        0x40002000
${CONFIG}                       0x40002001
${EWCTRL}                       0x40002002
${INTENSET}                     0x40002005
${INTFLAG}                      0x40002006
${CLEAR}                        0x4000200C
${RCAUSE}                       0x40000C00
${RAM}                          0x20000000

*** Keywords ***
Create Machine
    ${platform}=                Catenate  SEPARATOR=${\n}
    ...  """
    ...  rstc: Miscellaneous.SAMD5_RSTC @ sysbus ${RCAUSE}
    ...  ${SPACE*4}preinit:
    ...  ${SPACE*8}include '${MODELS}/SAMD5_RSTC.cs'
    ...  wdt: Timers.SAMD5_WDT @ sysbus ${CTRLA}
    ...  ${SPACE*4}IRQ -> irq@0
    ...  ${SPACE*4}ResetRequest -> rstc@1
    ...  ${SPACE*4}preinit:
    ...  ${SPACE*8}include '${MODELS}/SAMD5_WDT.cs'
    ...  ram: Memory.MappedMemory @ sysbus ${RAM}
    ...  ${SPACE*4}size: 0x1000
    ...  probe: GPIOPort.STM32_GPIOPort @ sysbus <0x50000000, +0x400>
    ...  irq: Miscellaneous.LED @ probe 0
    ...  """
    Execute Command             mach create
    Execute Command             machine LoadPlatformDescriptionFromString ${platform}

Set Register
    [Arguments]                 ${address}  ${value}
    Execute Command             sysbus WriteByte ${address} ${value}

Register Should Be
    [Arguments]                 ${address}  ${expected}
    ${value}=                   Execute Command  sysbus ReadByte ${address}
    Should Be Equal As Integers  ${value}  ${expected}

Run For
    [Arguments]                 ${seconds}
    Execute Command             emulation RunFor "${seconds}"

Clear Watchdog
    Set Register                ${CLEAR}  0xA5

*** Test Cases ***
Should Report Power On Reset
    Create Machine
    Register Should Be          ${RCAUSE}  0x01
    Register Should Be          ${CTRLA}  0

Should Reset When Not Cleared
    Create Machine
    Execute Command             sysbus WriteDoubleWord ${RAM} 0xC0FFEE
    # 128 cycles = 125 ms
    Set Register                ${CONFIG}  0x04
    Set Register                ${CTRLA}  0x02
    Run For                     0.12
    Register Should Be          ${RCAUSE}  0x01
    Run For                     0.02
    Register Should Be          ${RCAUSE}  0x20
    # the watchdog is off again, SRAM kept its contents
    Register Should Be          ${CTRLA}  0
    ${value}=                   Execute Command  sysbus ReadDoubleWord ${RAM}
    Should Be Equal As Integers  ${value}  0xC0FFEE

Should Not Reset While Cleared In Time
    Create Machine
    Set Register                ${CONFIG}  0x04
    Set Register                ${CTRLA}  0x02
    FOR  ${i}  IN RANGE  5
        Run For                 0.1
        Clear Watchdog
    END
    Register Should Be          ${RCAUSE}  0x01
    Register Should Be          ${CTRLA}  0x02

Should Reset On Wrong Key
    Create Machine
    Set Register                ${CONFIG}  0x0B
    Set Register                ${CTRLA}  0x02
    Set Register                ${CLEAR}  0x5A
    Run For                     0.001
    Register Should Be          ${RCAUSE}  0x20

Should Not Reset After Disable
    Create Machine
    Set Register                ${CONFIG}  0x04
    Set Register                ${CTRLA}  0x02
    Run For                     0.1
    Set Register                ${CTRLA}  0
    Run For                     0.2
    Register Should Be          ${RCAUSE}  0x01

Should Raise Early Warning
    Create Machine
    # warning after 64 cycles, reset after 128
    Set Register                ${CONFIG}  0x04
    Set Register                ${EWCTRL}  0x03
    Set Register                ${INTENSET}  0x01
    Set Register                ${CTRLA}  0x02
    Run For                     0.06
    Register Should Be          ${INTFLAG}  0
    Run For                     0.005
    Register Should Be          ${INTFLAG}  1
    ${state}=                   Execute Command  sysbus.probe.irq State
    Should Contain              ${state}  True
    Register Should Be          ${RCAUSE}  0x01

Should Reset When Cleared In Closed Window
    Create Machine
    # closed for 128 cycles, open for 128
    Set Register                ${CONFIG}  0x44
    Set Register                ${CTRLA}  0x04
    Set Register                ${CTRLA}  0x06
    Run For                     0.2
    Clear Watchdog
    Register Should Be          ${RCAUSE}  0x01
    Run For                     0.05
    Clear Watchdog
    Run For                     0.001
    Register Should Be          ${RCAUSE}  0x20

Should Protect Configuration While Enabled
    Create Machine
    Set Register                ${CONFIG}  0x04
    Set Register                ${CTRLA}  0x02
    Set Register                ${CONFIG}  0x0B
    Register Should Be          ${CONFIG}  0x04

Should Report System And External Reset
    Create Machine
    Execute Command             sysbus.rstc OnGPIO 0 true
    Run For                     0.001
    Register Should Be          ${RCAUSE}  0x40
    Execute Command             machine Reset
    Register Should Be          ${RCAUSE}  0x10

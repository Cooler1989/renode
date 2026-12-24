*** Variables ***
${SOURCE}                       ${CURDIR}/../../platforms/cpus/atsamd5x/SAMD5_PORT.cs
${INTERFACE}                    ${CURDIR}/../../platforms/cpus/rp2040/ISWDPins.cs
${BASE}                         0x41008000
${DIR}                          0x41008000
${DIRSET}                       0x41008008
${OUT}                          0x41008010
${OUTSET}                       0x41008018
${OUTCLR}                       0x41008014
${IN}                           0x41008020
${CTRL}                         0x41008024
${WRCONFIG}                     0x41008028
${EVCTRL}                       0x4100802C
${PMUX0}                        0x41008030
${PINCFG0}                      0x41008040

*** Keywords ***
Create Machine
    ${platform}=                Catenate  SEPARATOR=${\n}
    ...  """
    ...  port: GPIOPort.SAMD5_PORT @ sysbus ${BASE}
    ...  ${SPACE*4}3 -> led@0
    ...  ${SPACE*4}preinit:
    ...  ${SPACE*8}include '${INTERFACE}'
    ...  ${SPACE*8}include '${SOURCE}'
    ...  led: Miscellaneous.LED @ port 3
    ...  """
    Execute Command             mach create
    Execute Command             machine LoadPlatformDescriptionFromString ${platform}
    # Pin 5 high (an inverted button, released). Button events are deferred to emulated time,
    # which does not advance here, so the tests drive the pin with OnGPIO.
    Execute Command             sysbus.port OnGPIO 5 true

Register Should Be
    [Arguments]                 ${width}  ${address}  ${expected}
    ${value}=                   Execute Command  sysbus Read${width} ${address}
    Should Be Equal As Integers  ${value}  ${expected}

Set Register
    [Arguments]                 ${width}  ${address}  ${value}
    Execute Command             sysbus Write${width} ${address} ${value}

In Bit Should Be
    [Arguments]                 ${pin}  ${expected}
    ${value}=                   Execute Command  sysbus ReadDoubleWord ${IN}
    ${bit}=                     Evaluate  (int("""${value}""".strip(), 0) >> ${pin}) & 1
    Should Be Equal As Integers  ${bit}  ${expected}

*** Test Cases ***
Should Have Reset Values
    Create Machine
    Register Should Be          DoubleWord  ${DIR}  0
    Register Should Be          DoubleWord  ${OUT}  0
    Register Should Be          DoubleWord  ${IN}  0
    Register Should Be          Byte  ${PINCFG0}  0x40
    Register Should Be          Byte  ${PMUX0}  0

Should Drive Output Pin
    Create Machine
    Set Register                DoubleWord  ${DIRSET}  0x8
    Set Register                DoubleWord  ${OUTSET}  0x8
    ${state}=                   Execute Command  sysbus.port.led State
    Should Contain              ${state}  True
    Set Register                DoubleWord  ${OUTCLR}  0x8
    ${state}=                   Execute Command  sysbus.port.led State
    Should Contain              ${state}  False

Should Not Sample Input Without INEN Or PMUXEN
    Create Machine
    # button released = high (inverted button)
    In Bit Should Be            5  0

Should Sample Input With INEN
    Create Machine
    Set Register                Byte  0x41008045  0x02
    In Bit Should Be            5  1
    Execute Command             sysbus.port OnGPIO 5 false
    In Bit Should Be            5  0

Should Sample Input Of Peripheral Pin Configured Through WRCONFIG
    Create Machine
    # WRPINCFG | WRPMUX | PMUX=0 | PULLEN | PMUXEN, pin 5 (no INEN), as atsamd-hal into_pull_up_interrupt
    Set Register                DoubleWord  ${WRCONFIG}  0x50050020
    Register Should Be          Byte  0x41008045  0x05
    In Bit Should Be            5  1
    Execute Command             sysbus.port OnGPIO 5 false
    In Bit Should Be            5  0
    Execute Command             sysbus.port OnGPIO 5 true
    In Bit Should Be            5  1

Should Write PMUX Through WRCONFIG Upper Half
    Create Machine
    # HWSEL | WRPINCFG | WRPMUX | PMUX=E (4) | PMUXEN, pin 17
    Set Register                DoubleWord  ${WRCONFIG}  0xD4010002
    Register Should Be          Byte  0x41008051  0x01
    Register Should Be          Byte  0x41008038  0x40
    Register Should Be          DoubleWord  ${WRCONFIG}  0

Should Ignore Narrow WRCONFIG Writes
    Create Machine
    Set Register                Word  ${WRCONFIG}  0x0020
    Set Register                Word  0x4100802A  0x5005
    Register Should Be          Byte  0x41008045  0x40

Should Read Pull Direction Of Undriven Input
    Create Machine
    # pin 7: input, INEN | PULLEN, OUT = 1 -> pull-up
    Set Register                Byte  0x41008047  0x06
    In Bit Should Be            7  0
    Set Register                DoubleWord  ${OUTSET}  0x80
    In Bit Should Be            7  1

Should Read Back Output Level With INEN
    Create Machine
    Set Register                Byte  0x41008043  0x02
    Set Register                DoubleWord  ${DIRSET}  0x8
    In Bit Should Be            3  0
    Set Register                DoubleWord  ${OUTSET}  0x8
    In Bit Should Be            3  1

Should Store PMUX CTRL And EVCTRL
    Create Machine
    Set Register                Byte  ${PMUX0}  0x5A
    Register Should Be          Byte  ${PMUX0}  0x5A
    Set Register                DoubleWord  ${CTRL}  0x000000FF
    Register Should Be          DoubleWord  ${CTRL}  0x000000FF
    Set Register                DoubleWord  ${EVCTRL}  0x00000081
    Register Should Be          DoubleWord  ${EVCTRL}  0x00000081

Should Route Peripheral Output To Pad
    Create Machine
    # pin 3 to function E (TC): the pad follows peripheral input 32 + 3, not OUT
    Set Register                DoubleWord  ${OUTSET}  0x8
    Set Register                DoubleWord  ${DIRSET}  0x8
    Set Register                Byte  0x41008031  0x40
    Set Register                Byte  0x41008043  0x03
    ${state}=                   Execute Command  sysbus.port.led State
    Should Contain              ${state}  False
    Execute Command             sysbus.port OnGPIO 35 true
    ${state}=                   Execute Command  sysbus.port.led State
    Should Contain              ${state}  True
    In Bit Should Be            3  1
    Execute Command             sysbus.port OnGPIO 35 false
    # back to the PORT without touching OUT
    Set Register                Byte  0x41008043  0x02
    ${state}=                   Execute Command  sysbus.port.led State
    Should Contain              ${state}  True

Words And Bytes Should Do The Same
    # Whole words take a short way through the model, bytes go through its registers
    FOR  ${set}  ${clear}  ${toggle}  ${value}  IN
    ...  0x41008008  0x41008004  0x4100800C  0x41008000
    ...  0x41008018  0x41008014  0x4100801C  0x41008010
        Create Machine
        Set Register            DoubleWord  ${set}  0xA5C3F00F
        Register Should Be      DoubleWord  ${value}  0xA5C3F00F
        Set Register            DoubleWord  ${clear}  0x00C30001
        Set Register            DoubleWord  ${toggle}  0xFF000000
        Register Should Be      DoubleWord  ${value}  0x5A00F00E
        Register Should Be      DoubleWord  ${set}  0x5A00F00E
        Set Register            DoubleWord  ${value}  0x0
        FOR  ${i}  ${byte}  IN  0  0x0F  1  0xF0  2  0xC3  3  0xA5
            Set Register        Byte  ${{hex(${set} + ${i})}}  ${byte}
        END
        Register Should Be      DoubleWord  ${value}  0xA5C3F00F
        Set Register            Byte  ${{hex(${clear} + 2)}}  0xC3
        Set Register            Byte  ${clear}  0x01
        Set Register            Byte  ${{hex(${toggle} + 3)}}  0xFF
        Register Should Be      DoubleWord  ${value}  0x5A00F00E
        Register Should Be      Byte  ${{hex(${value} + 1)}}  0xF0
        Execute Command         Clear
    END

Should Let Others Drive A Pin And Let Go Of It
    Create Machine
    # pin 7: input with a pull-up
    Set Register                Byte  0x41008047  0x06
    Set Register                DoubleWord  ${OUTSET}  0x80
    In Bit Should Be            7  1
    Execute Command             sysbus.port OnGPIO 7 false
    In Bit Should Be            7  0
    # Nobody drives it now: the pull again. Null cannot be given in the monitor.
    Execute Command             python "self.Machine['sysbus.port'].SetExternal(7, None)"
    In Bit Should Be            7  1
    # A pull-up on the board does the same for a pin without a pull of its own
    Set Register                Byte  0x41008048  0x02
    In Bit Should Be            8  0
    Execute Command             sysbus.port SetPullFromOutside 8
    In Bit Should Be            8  1
    # The chip's output wins against both
    Set Register                DoubleWord  ${DIRSET}  0x100
    In Bit Should Be            8  0

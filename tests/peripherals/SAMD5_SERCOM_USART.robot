*** Comments ***
SERCOM USART without a CPU. Register offsets: CTRLA 00, CTRLB 04, CTRLC 08, INTENCLR 14, INTENSET 16, INTFLAG 18,
STATUS 1A, DATA 28. Interrupt lines: 0 DRE, 1 TXC, 2 RXC, 3 the rest.

*** Variables ***
${MODELS}                       ${CURDIR}/../../platforms/cpus/atsamd5x
${UART}                         0x41012000

*** Keywords ***
Create Machine
    [Arguments]                 ${buffer}=0  ${enable}=True
    ${platform}=                Catenate  SEPARATOR=${\n}
    ...  """
    ...  uart: UART.SAMD5_SERCOM_USART @ sysbus ${UART}
    ...  ${SPACE*4}receiveBufferSize: ${buffer}
    ...  ${SPACE*4}0 -> dre@0
    ...  ${SPACE*4}1 -> txc@0
    ...  ${SPACE*4}2 -> rxc@0
    ...  ${SPACE*4}3 -> other@0
    ...  ${SPACE*4}4 -> dmac@8
    ...  ${SPACE*4}5 -> dmac@9
    ...  ${SPACE*4}preinit:
    ...  ${SPACE*8}include '${MODELS}/SAMD5_SERCOM_USART.cs'
    ...  dmac: DMA.SAMD5_DMAC @ sysbus 0x4100A000
    ...  ${SPACE*4}preinit:
    ...  ${SPACE*8}include '${MODELS}/SAMD5_DMAC.cs'
    ...  ram: Memory.MappedMemory @ sysbus 0x20000000
    ...  ${SPACE*4}size: 0x10000
    ...  probe: GPIOPort.STM32_GPIOPort @ sysbus <0x50000000, +0x400>
    ...  dre: Miscellaneous.LED @ probe 0
    ...  txc: Miscellaneous.LED @ probe 1
    ...  rxc: Miscellaneous.LED @ probe 2
    ...  other: Miscellaneous.LED @ probe 3
    ...  """
    Execute Command             mach create
    Execute Command             machine LoadPlatformDescriptionFromString ${platform}
    IF  ${enable}
        # internal clock, ENABLE; TXEN | RXEN
        Set Register            DoubleWord  0x04  0x00030000
        Set Register            DoubleWord  0x00  0x40100006
    END

Set Register
    [Arguments]                 ${width}  ${offset}  ${value}
    ${address}=                 Evaluate  hex(${UART} + ${offset})
    Execute Command             sysbus Write${width} ${address} ${value}

Register Should Be
    [Arguments]                 ${width}  ${offset}  ${expected}
    ${address}=                 Evaluate  hex(${UART} + ${offset})
    ${value}=                   Execute Command  sysbus Read${width} ${address}
    Should Be Equal As Integers  ${value}  ${expected}

Line Should Be
    [Arguments]                 ${led}  ${expected}
    ${state}=                   Execute Command  sysbus.probe.${led} State
    Should Contain              ${state}  ${expected}

Receive
    [Arguments]                 @{characters}
    FOR  ${character}  IN  @{characters}
        Execute Command         sysbus.uart WriteChar ${character}
    END

*** Test Cases ***
Should Send Characters Written With Any Width
    Create Machine
    Create Terminal Tester      sysbus.uart
    Set Register                Byte  0x28  0x41
    Set Register                Word  0x28  0x42
    # upper bytes are ignored without DATA32B
    Set Register                DoubleWord  0x28  0x43
    Set Register                Byte  0x28  0x0A
    Wait For Line On Uart       ABC  timeout=0  pauseEmulation=true

Should Send Four Characters With 32 Bit Extension
    Create Machine
    Create Terminal Tester      sysbus.uart
    Set Register                DoubleWord  0x08  0x01000000
    Set Register                DoubleWord  0x28  0x0A434241
    Wait For Line On Uart       ABC  timeout=0  pauseEmulation=true

Should Raise Transmit Interrupts
    Create Machine
    Register Should Be          Byte  0x18  0x01
    Line Should Be              dre  False
    Set Register                Byte  0x16  0x03
    Line Should Be              dre  True
    Line Should Be              txc  False
    Set Register                Byte  0x28  0x41
    Line Should Be              txc  True
    Set Register                Byte  0x18  0x02
    Line Should Be              txc  False
    Set Register                Byte  0x14  0x01
    Line Should Be              dre  False
    Register Should Be          Byte  0x16  0x02

Should Receive With Interrupt
    Create Machine
    Set Register                Byte  0x16  0x04
    Receive                     0x31  0x32
    Register Should Be          Byte  0x18  0x05
    Line Should Be              rxc  True
    Line Should Be              dre  False
    Register Should Be          Word  0x28  0x31
    Line Should Be              rxc  True
    Register Should Be          Byte  0x28  0x32
    Line Should Be              rxc  False
    Register Should Be          Byte  0x18  0x01

Should Drop Characters While Receiver Is Disabled
    Create Machine              enable=False
    Receive                     0x31
    Register Should Be          Byte  0x18  0

Should Report Buffer Overflow
    Create Machine              buffer=2
    Set Register                Byte  0x16  0x80
    Receive                     0x31  0x32  0x33
    Register Should Be          Word  0x1A  0x04
    Line Should Be              other  True
    Register Should Be          Byte  0x28  0x31
    Register Should Be          Byte  0x28  0x32
    Register Should Be          Byte  0x18  0x81
    Set Register                Word  0x1A  0x04
    Set Register                Byte  0x18  0x80
    Line Should Be              other  False
    Register Should Be          Word  0x1A  0

Should Receive Through DMA
    Create Machine
    # channel 0: DATA -> RAM, three bytes, TRIGSRC = 8 (SERCOM2 RX), one beat per trigger
    Execute Command             sysbus WriteDoubleWord 0x4100A034 0x20000000
    Execute Command             sysbus WriteDoubleWord 0x4100A038 0x20000200
    Execute Command             sysbus WriteWord 0x4100A000 0x0F02
    Execute Command             sysbus WriteDoubleWord 0x20000000 0x00030801
    Execute Command             sysbus WriteDoubleWord 0x20000004 0x41012028
    Execute Command             sysbus WriteDoubleWord 0x20000008 0x20001003
    Execute Command             sysbus WriteDoubleWord 0x2000000C 0
    # one character is waiting when the channel starts
    Receive                     0x31
    Execute Command             sysbus WriteDoubleWord 0x4100A040 0x00200802
    Receive                     0x32  0x33
    ${data}=                    Execute Command  sysbus ReadDoubleWord 0x20001000
    Should Be Equal As Integers  ${data}  0x00333231

Should Send Through DMA
    Create Machine
    Create Terminal Tester      sysbus.uart
    Execute Command             sysbus WriteDoubleWord 0x4100A034 0x20000000
    Execute Command             sysbus WriteDoubleWord 0x4100A038 0x20000200
    Execute Command             sysbus WriteWord 0x4100A000 0x0F02
    Execute Command             sysbus WriteDoubleWord 0x20001000 0x0A434241
    Execute Command             sysbus WriteDoubleWord 0x20000000 0x00040401
    Execute Command             sysbus WriteDoubleWord 0x20000004 0x20001004
    Execute Command             sysbus WriteDoubleWord 0x20000008 0x41012028
    Execute Command             sysbus WriteDoubleWord 0x2000000C 0
    Execute Command             sysbus WriteDoubleWord 0x4100A040 0x00200902
    Wait For Line On Uart       ABC  timeout=0  pauseEmulation=true

Should Reset On SWRST
    Create Machine
    Receive                     0x31
    Set Register                DoubleWord  0x00  0x1
    Register Should Be          DoubleWord  0x00  0
    Register Should Be          DoubleWord  0x04  0
    Register Should Be          Byte  0x18  0

Characters Should Take Their Time With A Clock
    Create Machine              enable=False
    # 614400 baud of 120 MHz: fractional, 16 samples, BAUD = 12, FP = 2 (12.207). A character is 16.3 us
    Execute Command             sysbus.uart ClockFrequency 120000000
    Set Register                DoubleWord  0x04  0x00030000
    Set Register                Word  0x0C  0x400C
    Set Register                DoubleWord  0x00  0x40102006
    ${rate}=                    Execute Command  sysbus.uart BaudRate
    Should Be Equal As Integers  ${rate}  612245
    Create Terminal Tester      sysbus.uart
    # one in the shift register, one in DATA
    Set Register                Byte  0x28  0x41
    Register Should Be          Byte  0x18  0x01
    Set Register                Byte  0x28  0x0A
    Register Should Be          Byte  0x18  0x00
    Execute Command             emulation RunFor "0.000016"
    Register Should Be          Byte  0x18  0x00
    Execute Command             emulation RunFor "0.000001"
    Register Should Be          Byte  0x18  0x01
    Execute Command             emulation RunFor "0.000015"
    Register Should Be          Byte  0x18  0x01
    Execute Command             emulation RunFor "0.000001"
    # TXC
    Register Should Be          Byte  0x18  0x03
    Wait For Line On Uart       A  timeout=0  pauseEmulation=true

Should Hold Three Characters As The Chip Does
    Create Machine              enable=False
    Execute Command             sysbus.uart ClockFrequency 120000000
    Execute Command             sysbus.uart ReceiveBufferSize 2
    Set Register                DoubleWord  0x04  0x00030000
    Set Register                Word  0x0C  0x400C
    Set Register                DoubleWord  0x00  0x40102006
    # they are sent all at once, and arrive one after the other
    Receive                     0x31  0x32  0x33
    Register Should Be          Byte  0x18  0x01
    Execute Command             emulation RunFor "0.000017"
    Register Should Be          Byte  0x18  0x05
    Execute Command             emulation RunFor "0.0001"
    Register Should Be          Word  0x1A  0
    Register Should Be          Byte  0x28  0x31
    Register Should Be          Byte  0x28  0x32
    Register Should Be          Byte  0x28  0x33
    # a fourth one costs the third
    Receive                     0x31  0x32  0x33  0x34
    Execute Command             emulation RunFor "0.0001"
    Register Should Be          Word  0x1A  0x04
    Register Should Be          Byte  0x28  0x31
    Register Should Be          Byte  0x28  0x32
    Register Should Be          Byte  0x28  0x34

Should Not Understand Another Baud Rate
    Create Machine              enable=False
    Execute Command             sysbus.uart ClockFrequency 120000000
    Execute Command             sysbus.uart LineBaudRate 614400
    Set Register                DoubleWord  0x04  0x00030000
    # 576923
    Set Register                Word  0x0C  0x000D
    Set Register                DoubleWord  0x00  0x40102006
    Receive                     0x31
    Execute Command             emulation RunFor "0.0001"
    # FERR
    Register Should Be          Word  0x1A  0x02
    ${value}=                   Execute Command  sysbus ReadByte 0x41012028
    Should Not Be Equal As Integers  ${value}  0x31

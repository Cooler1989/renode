*** Comments ***
SERCOM SPI master and the ILI9341 display without a CPU. "dummy" is a device with prepared answers. Register offsets:
CTRLA 00, CTRLB 04, CTRLC 08, INTENSET 16, INTFLAG 18, STATUS 1A, LENGTH 22, DATA 28.

*** Variables ***
${MODELS}                       ${CURDIR}/../../platforms/cpus/atsamd5x
${SPI}                          0x43000800
${LCDSPI}                       0x43000C00

*** Keywords ***
Create Machine
    ${platform}=                Catenate  SEPARATOR=${\n}
    ...  """
    ...  spi: SPI.SAMD5_SERCOM_SPI @ sysbus ${SPI}
    ...  ${SPACE*4}2 -> rxc@0
    ...  ${SPACE*4}preinit:
    ...  ${SPACE*8}include '${MODELS}/SAMD5_SERCOM_SPI.cs'
    ...  dummy: Mocks.DummySPISlave @ spi
    ...  lcdspi: SPI.SAMD5_SERCOM_SPI @ sysbus ${LCDSPI}
    ...  lcd: Video.ILI9341 @ lcdspi
    ...  ${SPACE*4}preinit:
    ...  ${SPACE*8}include '${MODELS}/ILI9341.cs'
    ...  probe: GPIOPort.STM32_GPIOPort @ sysbus <0x50000000, +0x400>
    ...  rxc: Miscellaneous.LED @ probe 0
    ...  """
    Execute Command             mach create
    Execute Command             machine LoadPlatformDescriptionFromString ${platform}
    FOR  ${base}  IN  ${SPI}  ${LCDSPI}
        # master mode, RXEN only for the dummy
        Set Register            DoubleWord  0x00  0x0000000E  ${base}
    END
    Set Register                DoubleWord  0x04  0x00020000
    Execute Command             sysbus.lcdspi.lcd OnGPIO 1 true

Set Register
    [Arguments]                 ${width}  ${offset}  ${value}  ${base}=${SPI}
    ${address}=                 Evaluate  hex(${base} + ${offset})
    Execute Command             sysbus Write${width} ${address} ${value}

Register Should Be
    [Arguments]                 ${width}  ${offset}  ${expected}
    ${address}=                 Evaluate  hex(${SPI} + ${offset})
    ${value}=                   Execute Command  sysbus Read${width} ${address}
    Should Be Equal As Integers  ${value}  ${expected}

Prepare Answers
    [Arguments]                 @{values}
    FOR  ${value}  IN  @{values}
        Execute Command         sysbus.spi.dummy EnqueueValue ${value}
    END

Send Command
    [Arguments]                 ${command}  @{arguments}
    Execute Command             sysbus.lcdspi.lcd OnGPIO 0 false
    Set Register                Byte  0x28  ${command}  ${LCDSPI}
    Execute Command             sysbus.lcdspi.lcd OnGPIO 0 true
    FOR  ${argument}  IN  @{arguments}
        Set Register            Byte  0x28  ${argument}  ${LCDSPI}
    END

Pixel Should Be
    [Arguments]                 ${x}  ${y}  ${expected}
    ${value}=                   Execute Command  sysbus.lcdspi.lcd GetPixel ${x} ${y}
    Should Be Equal As Integers  ${value}  ${expected}

*** Test Cases ***
Should Exchange Characters
    Create Machine
    Prepare Answers             0x12  0x34
    Register Should Be          Byte  0x18  0x01
    Set Register                Byte  0x16  0x04
    Set Register                Byte  0x28  0xAA
    # DRE | TXC | RXC
    Register Should Be          Byte  0x18  0x07
    ${state}=                   Execute Command  sysbus.probe.rxc State
    Should Contain              ${state}  True
    Register Should Be          Byte  0x28  0x12
    Register Should Be          Byte  0x18  0x03
    ${state}=                   Execute Command  sysbus.probe.rxc State
    Should Contain              ${state}  False
    Set Register                Word  0x28  0xAA
    Register Should Be          Word  0x28  0x34

Should Report Receive Overflow
    Create Machine
    Prepare Answers             1  2  3
    Set Register                Byte  0x28  0
    Set Register                Byte  0x28  0
    Set Register                Byte  0x28  0
    Register Should Be          Word  0x1A  0x04
    Register Should Be          Byte  0x18  0x87
    Register Should Be          Byte  0x28  1
    Register Should Be          Byte  0x28  2
    Register Should Be          Byte  0x18  0x83

Should Not Reach Deselected Device
    Create Machine
    Prepare Answers             0x12
    Execute Command             sysbus.spi OnGPIO 0 true
    Set Register                Byte  0x28  0xAA
    Register Should Be          Byte  0x28  0xFF
    Execute Command             sysbus.spi OnGPIO 0 false
    Set Register                Byte  0x28  0xAA
    Register Should Be          Byte  0x28  0x12

Should Transfer Words With 32 Bit Extension
    Create Machine
    Prepare Answers             0x11  0x22  0x33  0x44  0x55  0x66  0x77
    Set Register                DoubleWord  0x08  0x01000000
    Set Register                DoubleWord  0x28  0
    Register Should Be          DoubleWord  0x28  0x44332211
    # LENEN, LEN = 3: a word is three characters, LEN = 1 as atsamd-hal uses it
    Set Register                Word  0x22  0x103
    Set Register                DoubleWord  0x28  0
    Register Should Be          DoubleWord  0x28  0x00776655
    Prepare Answers             0x88  0x99
    Set Register                Word  0x22  0x101
    Set Register                DoubleWord  0x28  0
    Register Should Be          DoubleWord  0x28  0x88

Should Draw Upright In Wio Terminal Orientation
    Create Machine
    Send Command                0x11
    Send Command                0x29
    # MADCTL = MX | MY | MV | BGR, RGB565, window (10,20)..(11,21)
    Send Command                0x36  0xE8
    Send Command                0x3A  0x55
    Send Command                0x2A  0  10  0  11
    Send Command                0x2B  0  20  0  21
    Send Command                0x2C  0xF8  0x00  0x07  0xE0  0x00  0x1F  0xFF  0xFF
    Pixel Should Be             10  20  0xF800
    Pixel Should Be             11  20  0x07E0
    Pixel Should Be             10  21  0x001F
    Pixel Should Be             11  21  0xFFFF
    ${lit}=                     Execute Command  sysbus.lcdspi.lcd LitPixels
    Should Be Equal As Integers  ${lit}  4
    ${on}=                      Execute Command  sysbus.lcdspi.lcd IsOn
    Should Contain              ${on}  True

Should Draw Rotated And Without BGR
    Create Machine
    # MADCTL = MV: upside down for the Wio Terminal, red and blue exchanged
    Send Command                0x36  0x20
    Send Command                0x2A  0  0  1  63
    Send Command                0x2B  0  0  0  239
    Send Command                0x2C  0xF8  0x00
    Pixel Should Be             319  239  0x001F

Should Turn Off On Hardware Reset
    Create Machine
    Send Command                0x11
    Send Command                0x29
    Execute Command             sysbus.lcdspi.lcd OnGPIO 1 false
    Execute Command             sysbus.lcdspi.lcd OnGPIO 1 true
    ${on}=                      Execute Command  sysbus.lcdspi.lcd IsOn
    Should Contain              ${on}  False

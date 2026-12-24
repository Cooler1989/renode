*** Comments ***
DMA controller without a CPU. Descriptors at RAM + 0 (BASEADDR), write-back at RAM + 0x200, data from RAM + 0x1000.
Channel n registers at 0x4100A040 + 0x10 n: CHCTRLA 0, CHCTRLB 4, CHPRILVL 5, CHINTENSET D, CHINTFLAG E, CHSTATUS F.

*** Variables ***
${SOURCE}                       ${CURDIR}/../../platforms/cpus/atsamd5x/SAMD5_DMAC.cs
${DMAC}                         0x4100A000
${CH0}                          0x4100A040
${CH5}                          0x4100A090
${RAM}                          0x20000000
${WRB}                          0x20000200
${SRC}                          0x20001000
${DST}                          0x20002000

*** Keywords ***
Create Machine
    # The LEDs show the interrupt lines; "probe" hosts them
    ${platform}=                Catenate  SEPARATOR=${\n}
    ...  """
    ...  dmac: DMA.SAMD5_DMAC @ sysbus ${DMAC}
    ...  ${SPACE*4}0 -> irq0@0
    ...  ${SPACE*4}4 -> irq4@0
    ...  ${SPACE*4}preinit:
    ...  ${SPACE*8}include '${SOURCE}'
    ...  ram: Memory.MappedMemory @ sysbus ${RAM}
    ...  ${SPACE*4}size: 0x10000
    ...  probe: GPIOPort.STM32_GPIOPort @ sysbus <0x50000000, +0x400>
    ...  irq0: Miscellaneous.LED @ probe 0
    ...  irq4: Miscellaneous.LED @ probe 4
    ...  """
    Execute Command             mach create
    Execute Command             machine LoadPlatformDescriptionFromString ${platform}
    Set Register                DoubleWord  0x4100A034  ${RAM}
    Set Register                DoubleWord  0x4100A038  ${WRB}
    # DMAENABLE, all priority levels
    Set Register                Word  ${DMAC}  0x0F02
    FOR  ${i}  IN RANGE  8
        Set Register            DoubleWord  ${${SRC} + 4 * ${i}}  ${0x11110000 + ${i}}
    END

Set Register
    [Arguments]                 ${width}  ${address}  ${value}
    ${address}=                 Evaluate  hex(${address})
    Execute Command             sysbus Write${width} ${address} ${value}

Register Should Be
    [Arguments]                 ${width}  ${address}  ${expected}
    ${address}=                 Evaluate  hex(${address})
    ${value}=                   Execute Command  sysbus Read${width} ${address}
    Should Be Equal As Integers  ${value}  ${expected}

Set Descriptor
    [Arguments]                 ${address}  ${control}  ${count}  ${source}  ${destination}  ${next}=0
    Set Register                Word  ${address}  ${control}
    Set Register                Word  ${${address} + 2}  ${count}
    Set Register                DoubleWord  ${${address} + 4}  ${source}
    Set Register                DoubleWord  ${${address} + 8}  ${destination}
    Set Register                DoubleWord  ${${address} + 12}  ${next}

Line Should Be
    [Arguments]                 ${led}  ${expected}
    ${state}=                   Execute Command  sysbus.probe.${led} State
    Should Contain              ${state}  ${expected}

Pulse Trigger
    [Arguments]                 ${number}
    Execute Command             sysbus.dmac OnGPIO ${number} true
    Execute Command             sysbus.dmac OnGPIO ${number} false

*** Test Cases ***
Should Copy Block On Software Trigger
    Create Machine
    # VALID | BLOCKACT = INT | WORD | SRCINC | DSTINC; the addresses are the end of the block
    Set Descriptor              ${RAM}  0x0E09  8  ${${SRC} + 32}  ${${DST} + 32}
    Set Register                Byte  ${${CH0} + 0x0D}  0x3
    Set Register                DoubleWord  ${CH0}  0x2
    Register Should Be          DoubleWord  ${DST}  0
    Set Register                DoubleWord  0x4100A010  0x1
    FOR  ${i}  IN RANGE  8
        Register Should Be      DoubleWord  ${${DST} + 4 * ${i}}  ${0x11110000 + ${i}}
    END
    # TCMPL, interrupt, channel disabled, write-back with BTCNT = 0 and VALID cleared
    Register Should Be          Byte  ${${CH0} + 0x0E}  0x2
    Register Should Be          DoubleWord  0x4100A024  0x1
    Register Should Be          Word  0x4100A020  0x0200
    Line Should Be              irq0  True
    Register Should Be          DoubleWord  ${CH0}  0
    Register Should Be          Word  ${WRB}  0x0E08
    Register Should Be          Word  ${${WRB} + 2}  0
    # the first descriptor itself is not changed
    Register Should Be          Word  ${RAM}  0x0E09
    Set Register                Byte  ${${CH0} + 0x0E}  0x2
    Line Should Be              irq0  False

Should Transfer One Beat Per Trigger
    Create Machine
    # channel 5, TRIGSRC = 0x38 (TC4 OVF), TRIGACT = BURST, half-words from a buffer to a fixed address
    Set Descriptor              ${${RAM} + 0x50}  0x0509  3  ${${SRC} + 6}  ${DST}
    Set Register                Byte  ${${CH5} + 0x0D}  0x2
    Set Register                DoubleWord  ${CH5}  0x00203802
    Pulse Trigger               0x37
    Register Should Be          Word  ${DST}  0
    Pulse Trigger               0x38
    Register Should Be          Word  ${DST}  0x0000
    Register Should Be          Word  ${${WRB} + 0x52}  2
    # ACTIVE: 2 beats left of channel 5
    Register Should Be          DoubleWord  0x4100A030  0x00020500
    Pulse Trigger               0x38
    Register Should Be          Word  ${DST}  0x1111
    Register Should Be          Word  ${${WRB} + 0x52}  1
    Register Should Be          DoubleWord  0x4100A030  0x00010500
    Line Should Be              irq4  False
    Pulse Trigger               0x38
    Register Should Be          Word  ${DST}  0x0001
    Register Should Be          Byte  ${${CH5} + 0x0E}  0x2
    Line Should Be              irq4  True
    Register Should Be          Word  0x4100A020  0x0205

Should Fill Buffer From Fixed Address
    Create Machine
    # as the timer capture: 32-bit register to RAM, DSTINC only
    Set Descriptor              ${RAM}  0x0A09  4  ${SRC}  ${${DST} + 16}
    Set Register                DoubleWord  ${CH0}  0x00203902
    Pulse Trigger               0x39
    Set Register                DoubleWord  ${SRC}  0xCAFE
    Pulse Trigger               0x39
    Register Should Be          DoubleWord  ${DST}  0x11110000
    Register Should Be          DoubleWord  ${${DST} + 4}  0xCAFE
    Register Should Be          DoubleWord  ${${DST} + 8}  0
    # stopping the channel drops the rest
    Set Register                DoubleWord  ${CH0}  0
    Pulse Trigger               0x39
    Register Should Be          DoubleWord  ${${DST} + 8}  0
    Register Should Be          Byte  ${${CH0} + 0x0E}  0

Should Report Completion Without Block Action
    Create Machine
    # BLOCKACT = NOACT, as atsamd-hal and Adafruit_ZeroDMA set up their transfers
    Set Descriptor              ${RAM}  0x0E01  2  ${${SRC} + 8}  ${${DST} + 8}
    Set Register                Byte  ${${CH0} + 0x0D}  0x3
    Set Register                DoubleWord  ${CH0}  0x2
    Set Register                DoubleWord  0x4100A010  0x1
    Register Should Be          Byte  ${${CH0} + 0x0E}  0x2
    Line Should Be              irq0  True

Should Follow Linked Descriptors
    Create Machine
    Set Descriptor              ${RAM}  0x0E01  2  ${${SRC} + 8}  ${${DST} + 8}  ${${RAM} + 0x400}
    Set Descriptor              ${${RAM} + 0x400}  0x0E09  2  ${${SRC} + 16}  ${${DST} + 16}
    # TRIGACT = TRANSACTION: one trigger for both blocks
    Set Register                DoubleWord  ${CH0}  0x00300002
    Set Register                DoubleWord  0x4100A010  0x1
    Register Should Be          DoubleWord  ${${DST} + 12}  0x11110003
    Register Should Be          Byte  ${${CH0} + 0x0E}  0x2
    Register Should Be          DoubleWord  ${CH0}  0x00300000

Should Wait For A Trigger Per Linked Block
    Create Machine
    Set Descriptor              ${RAM}  0x0E01  2  ${${SRC} + 8}  ${${DST} + 8}  ${${RAM} + 0x400}
    Set Descriptor              ${${RAM} + 0x400}  0x0E09  2  ${${SRC} + 16}  ${${DST} + 16}
    Set Register                DoubleWord  ${CH0}  0x2
    Set Register                DoubleWord  0x4100A010  0x1
    Register Should Be          DoubleWord  ${${DST} + 4}  0x11110001
    Register Should Be          DoubleWord  ${${DST} + 8}  0
    Register Should Be          DoubleWord  ${CH0}  0x2
    # no block action and not the last block: no completion yet
    Register Should Be          Byte  ${${CH0} + 0x0E}  0
    Set Register                DoubleWord  0x4100A010  0x1
    Register Should Be          DoubleWord  ${${DST} + 8}  0x11110002
    Register Should Be          DoubleWord  ${CH0}  0

Should Apply Step Size
    Create Machine
    # STEPSEL = SRC, STEPSIZE = X2: every second word
    Set Descriptor              ${RAM}  0x3E09  4  ${${SRC} + 32}  ${${DST} + 16}
    Set Register                DoubleWord  ${CH0}  0x2
    Set Register                DoubleWord  0x4100A010  0x1
    Register Should Be          DoubleWord  ${${DST} + 4}  0x11110002
    Register Should Be          DoubleWord  ${${DST} + 12}  0x11110006

Should Report Invalid Descriptor
    Create Machine
    Set Register                DoubleWord  ${CH0}  0x2
    Set Register                DoubleWord  0x4100A010  0x1
    # SUSP | TERR, FERR
    Register Should Be          Byte  ${${CH0} + 0x0E}  0x5
    Register Should Be          Byte  ${${CH0} + 0x0F}  0x4

Should Request At Once When Trigger Is Already High
    Create Machine
    Execute Command             sysbus.dmac OnGPIO 0x13 true
    Set Descriptor              ${RAM}  0x0409  4  ${${SRC} + 4}  ${DST}
    Set Register                DoubleWord  ${CH0}  0x00201302
    Register Should Be          Word  ${${WRB} + 2}  3

Should Hold Request Until Controller Is Enabled
    Create Machine
    Set Register                Word  ${DMAC}  0
    Set Descriptor              ${RAM}  0x0E09  1  ${${SRC} + 4}  ${${DST} + 4}
    Set Register                DoubleWord  ${CH0}  0x2
    Set Register                DoubleWord  0x4100A010  0x1
    Register Should Be          DoubleWord  ${DST}  0
    Register Should Be          DoubleWord  0x4100A02C  0x1
    Set Register                Word  ${DMAC}  0x0F02
    Register Should Be          DoubleWord  ${DST}  0x11110000

Should Reset On SWRST
    Create Machine
    Set Register                DoubleWord  ${CH0}  0x00203902
    Set Register                Byte  ${${CH0} + 0x0D}  0x7
    Set Register                Word  ${DMAC}  0
    Set Register                Word  ${DMAC}  0x1
    Register Should Be          Word  ${DMAC}  0
    Register Should Be          DoubleWord  ${CH0}  0
    Register Should Be          Byte  ${${CH0} + 0x0D}  0
    Register Should Be          DoubleWord  0x4100A034  0

*** Comments ***
USB device controller without a CPU: the test is the firmware, which writes registers and descriptors, and the computer, by the
model's bus side (Setup, Out, In: one transaction each). Registers: CTRLA 00, QOSCTRL 03, CTRLB 08, DADD 0A, STATUS 0C, FSMSTATUS 0D,
FNUM 10, INTENCLR 14, INTENSET 18, INTFLAG 1C, EPINTSMRY 20, DESCADD 24, PADCAL 28. Endpoint n at 100 + n * 20: EPCFG 0,
EPSTATUSCLR 4, EPSTATUSSET 5, EPSTATUS 6, EPINTFLAG 7, EPINTENCLR 8, EPINTENSET 9.
EPSTATUS: 80 BK1RDY, 40 BK0RDY, 20 STALLRQ1, 10 STALLRQ0, 02 DTGLIN, 01 DTGLOUT.
EPINTFLAG: 40 STALL1, 20 STALL0, 10 RXSTP, 08 TRFAIL1, 04 TRFAIL0, 02 TRCPT1, 01 TRCPT0.

*** Variables ***
${MODELS}                       ${CURDIR}/../../platforms/cpus/atsamd5x
${USB}                          0x41000000
${RAM}                          0x20000000
# Descriptors at the start of the RAM. Buffers: 0x100 for each bank, from 0x1000 on
${BUFFERS}                      0x20001000
${GET_DEVICE}                   80 06 00 01 00 00 12 00

*** Keywords ***
Create Machine
    ${platform}=                Catenate  SEPARATOR=${\n}
    ...  """
    ...  usb: USB.SAMD5_USB @ sysbus ${USB}
    ...  ${SPACE*4}0 -> other@0
    ...  ${SPACE*4}1 -> sof@0
    ...  ${SPACE*4}2 -> trcpt0@0
    ...  ${SPACE*4}3 -> trcpt1@0
    ...  ${SPACE*4}preinit:
    ...  ${SPACE*8}include '${MODELS}/SAMD5_USB.cs'
    ...  ram: Memory.MappedMemory @ sysbus ${RAM}
    ...  ${SPACE*4}size: 0x10000
    ...  probe: GPIOPort.STM32_GPIOPort @ sysbus <0x50000000, +0x400>
    ...  other: Miscellaneous.LED @ probe 0
    ...  sof: Miscellaneous.LED @ probe 1
    ...  trcpt0: Miscellaneous.LED @ probe 2
    ...  trcpt1: Miscellaneous.LED @ probe 3
    ...  """
    Execute Command             mach create
    Execute Command             machine LoadPlatformDescriptionFromString ${platform}

Set Register
    [Arguments]                 ${width}  ${offset}  ${value}
    ${address}=                 Evaluate  hex(${USB} + ${offset})
    Execute Command             sysbus Write${width} ${address} ${value}

Register Should Be
    [Arguments]                 ${width}  ${offset}  ${expected}
    ${address}=                 Evaluate  hex(${USB} + ${offset})
    ${value}=                   Execute Command  sysbus Read${width} ${address}
    Should Be Equal As Integers  ${value}  ${expected}

Set Endpoint
    [Arguments]                 ${endpoint}  ${offset}  ${value}
    ${address}=                 Evaluate  hex(${USB} + 0x100 + ${endpoint} * 0x20 + ${offset})
    Execute Command             sysbus WriteByte ${address} ${value}

Endpoint Should Be
    [Arguments]                 ${endpoint}  ${offset}  ${expected}
    ${address}=                 Evaluate  hex(${USB} + 0x100 + ${endpoint} * 0x20 + ${offset})
    ${value}=                   Execute Command  sysbus ReadByte ${address}
    Should Be Equal As Integers  ${value}  ${expected}

Buffer Of
    [Arguments]                 ${endpoint}  ${bank}
    ${address}=                 Evaluate  hex(${BUFFERS} + (${endpoint} * 2 + ${bank}) * 0x100)
    RETURN                      ${address}

# PCKSIZE, with a size of 64 unless another code is given
Set Packet Size
    [Arguments]                 ${endpoint}  ${bank}  ${count}  ${multi}=0  ${size}=3  ${zlp}=0
    ${address}=                 Evaluate  hex(${RAM} + ${endpoint} * 0x20 + ${bank} * 0x10 + 4)
    ${value}=                   Evaluate  hex(${zlp} << 31 | ${size} << 28 | ${multi} << 14 | ${count})
    Execute Command             sysbus WriteDoubleWord ${address} ${value}

Packet Size Should Be
    [Arguments]                 ${endpoint}  ${bank}  ${count}  ${multi}=0
    ${address}=                 Evaluate  hex(${RAM} + ${endpoint} * 0x20 + ${bank} * 0x10 + 4)
    ${value}=                   Execute Command  sysbus ReadDoubleWord ${address}
    ${found}=                   Evaluate  (${value.strip()} & 0x3FFF, ${value.strip()} >> 14 & 0x3FFF)
    ${expected}=                Evaluate  (${count}, ${multi})
    Should Be Equal             ${found}  ${expected}

# Both banks with their buffers; then the types
Configure Endpoint
    [Arguments]                 ${endpoint}  ${types}  ${size}=3
    FOR  ${bank}  IN  0  1
        ${address}=             Evaluate  hex(${RAM} + ${endpoint} * 0x20 + ${bank} * 0x10)
        ${buffer}=              Buffer Of  ${endpoint}  ${bank}
        Execute Command         sysbus WriteDoubleWord ${address} ${buffer}
        Set Packet Size         ${endpoint}  ${bank}  0  size=${size}
    END
    Set Endpoint                ${endpoint}  0  ${types}

# Attached, plugged in and reset by the computer; endpoint 0 for control, endpoint 1 bulk both ways
Start Device
    Create Machine
    Set Register                DoubleWord  0x24  ${RAM}
    Set Register                Byte  0x00  0x02
    Configure Endpoint          0  0x11
    Set Register                Word  0x08  0x0000
    Execute Command             sysbus.usb Plug
    Execute Command             sysbus.usb BusReset
    Set Register                Word  0x1C  0xFFFF
    Configure Endpoint          1  0x33

Fill
    [Arguments]                 ${endpoint}  ${bank}  ${hex}
    ${buffer}=                  Buffer Of  ${endpoint}  ${bank}
    ${bytes}=                   Evaluate  list(bytes.fromhex($hex))
    FOR  ${i}  ${byte}  IN ENUMERATE  @{bytes}
        ${address}=             Evaluate  hex(${buffer} + ${i})
        Execute Command         sysbus WriteByte ${address} ${byte}
    END

Buffer Should Be
    [Arguments]                 ${endpoint}  ${bank}  ${hex}  ${offset}=0
    ${buffer}=                  Buffer Of  ${endpoint}  ${bank}
    ${expected}=                Evaluate  list(bytes.fromhex($hex))
    FOR  ${i}  ${byte}  IN ENUMERATE  @{expected}
        ${address}=             Evaluate  hex(${buffer} + ${offset} + ${i})
        ${value}=               Execute Command  sysbus ReadByte ${address}
        Should Be Equal As Integers  ${value}  ${byte}
    END

Setup
    [Arguments]                 ${hex}  ${expected}  ${address}=0  ${endpoint}=0
    ${answer}=                  Execute Command  sysbus.usb Setup ${address} ${endpoint} "${hex}"
    Should Be Equal             ${answer.strip()}  ${expected}

Out
    [Arguments]                 ${toggle}  ${hex}  ${expected}  ${endpoint}=1  ${address}=0
    ${answer}=                  Execute Command  sysbus.usb Out ${address} ${endpoint} ${toggle} "${hex}"
    Should Be Equal             ${answer.strip()}  ${expected}

In
    [Arguments]                 ${expected}  ${endpoint}=1  ${address}=0
    ${answer}=                  Execute Command  sysbus.usb In ${address} ${endpoint}
    Should Be Equal             ${answer.strip()}  ${expected}

Lines Should Be
    [Arguments]                 @{expected}
    FOR  ${led}  ${state}  IN ZIP  ${{['other', 'sof', 'trcpt0', 'trcpt1']}}  ${expected}
        ${found}=               Execute Command  sysbus.probe.${led} State
        Should Contain          ${found}  ${{'True' if $state == '1' else 'False'}}  ${led}
    END

Errors Should Be
    [Arguments]                 ${expected}  ${text}=${EMPTY}
    ${errors}=                  Execute Command  sysbus.usb Errors
    Should Be Equal As Integers  ${errors}  ${expected}
    ${last}=                    Execute Command  sysbus.usb LastError
    Should Contain              ${last}  ${text}

Run For
    [Arguments]                 ${seconds}
    Execute Command             emulation RunFor "${seconds}"

*** Test Cases ***
Should Have Reset Values
    Create Machine
    Register Should Be          Byte  0x00  0x00
    Register Should Be          Byte  0x02  0x00
    Register Should Be          Byte  0x03  0x0F
    Register Should Be          Word  0x08  0x0001
    Register Should Be          Byte  0x0C  0x40
    Register Should Be          Byte  0x0D  0x01
    Set Register                Word  0x28  0x7FDF
    Register Should Be          Word  0x28  0x7FDF
    Set Register                DoubleWord  0x24  0x20000100
    Register Should Be          DoubleWord  0x24  0x20000100
    Set Register                Byte  0x00  0x02
    Register Should Be          Byte  0x00  0x02
    Set Register                Word  0x08  0x0000
    Configure Endpoint          2  0x33
    # SWRST: everything as at first
    Set Register                Byte  0x00  0x03
    Register Should Be          Byte  0x00  0x00
    Register Should Be          Word  0x08  0x0001
    Register Should Be          DoubleWord  0x24  0
    Endpoint Should Be          2  0  0
    Errors Should Be            0

Should Attach When Enabled And Not Detached
    Create Machine
    FOR  ${enable}  ${control}  ${attached}  IN
    ...  0x00  0x0000  False
    ...  0x02  0x0001  False
    ...  0x02  0x0000  True
    ...  0x00  0x0000  False
        Set Register            Byte  0x00  ${enable}
        Set Register            Word  0x08  ${control}
        ${found}=               Execute Command  sysbus.usb Attached
        Should Contain          ${found}  ${attached}
    END

Should Do Nothing Without A Computer
    Create Machine
    Set Register                Byte  0x00  0x02
    Set Register                Word  0x18  0x000C
    Set Register                Word  0x08  0x0000
    Run For                     0.01
    Lines Should Be             0  0  0  0
    Register Should Be          Word  0x10  0
    In                          none  endpoint=0
    # The bus is idle: 3 ms after the pull-up that is a suspend
    Register Should Be          Word  0x1C  0x0001

Should Suspend When Unplugged And Wake Up
    Start Device
    Set Register                Word  0x18  0x0019
    Run For                     0.01
    Register Should Be          Word  0x1C  0x0004
    Execute Command             sysbus.usb Unplug
    Run For                     0.0025
    Lines Should Be             0  0  0  0
    Run For                     0.001
    Lines Should Be             1  0  0  0
    Register Should Be          Byte  0x0D  0x04
    Set Register                Word  0x1C  0xFFFF
    Lines Should Be             0  0  0  0
    Execute Command             sysbus.usb Plug
    Execute Command             sysbus.usb BusReset
    # WAKEUP and EORST
    Register Should Be          Word  0x1C  0x0018
    Lines Should Be             1  0  0  0
    Register Should Be          Byte  0x0D  0x02

Should Count Frames
    Start Device
    Register Should Be          Word  0x10  0
    Run For                     0.0105
    # FNUM is in bits 13:3
    Register Should Be          Word  0x10  0x50
    Lines Should Be             0  0  0  0
    Register Should Be          Word  0x1C  0x0004
    Set Register                Word  0x1C  0x0004
    Register Should Be          Word  0x1C  0
    Set Register                Word  0x18  0x0004
    Run For                     0.001
    Lines Should Be             0  1  0  0
    Set Register                Word  0x1C  0x0004
    Lines Should Be             0  0  0  0
    Run For                     0.001
    Lines Should Be             0  1  0  0
    # A bus reset begins again at 0
    Execute Command             sysbus.usb BusReset
    Register Should Be          Word  0x10  0

Should Receive Setup
    Start Device
    Set Endpoint                0  9  0x10
    # What a SETUP changes: both stalls, BK1RDY
    Set Endpoint                0  5  0xB0
    Setup                       ${GET_DEVICE}  ACK
    Endpoint Should Be          0  6  0x47
    Endpoint Should Be          0  7  0x10
    Register Should Be          Word  0x20  0x0001
    Lines Should Be             1  0  0  0
    Packet Size Should Be       0  0  8
    # The CRC follows the data: 0x9 bytes E0 F4 for this request
    Buffer Should Be            0  0  ${GET_DEVICE} E0 F4
    Set Endpoint                0  7  0x10
    Lines Should Be             0  0  0  0
    Register Should Be          Word  0x20  0
    Errors Should Be            0

Should Not Overwrite A Setup That Is Not Read
    Start Device
    Setup                       ${GET_DEVICE}  ACK
    Setup                       00 05 07 00 00 00 00 00  none
    Buffer Should Be            0  0  ${GET_DEVICE}
    Errors Should Be            1  RXSTP
    Set Endpoint                0  7  0x10
    Setup                       00 05 07 00 00 00 00 00  ACK
    Buffer Should Be            0  0  00 05 07

Should Receive
    Start Device
    Set Endpoint                1  9  0x05
    Out                         0  01 02 03  ACK
    Buffer Should Be            1  0  01 02 03
    Packet Size Should Be       1  0  3
    Endpoint Should Be          1  6  0x41
    Endpoint Should Be          1  7  0x01
    Register Should Be          Word  0x20  0x0002
    Lines Should Be             0  0  1  0
    # Not read yet: NAK, TRFAIL0, and ERRORFLOW in the descriptor
    Set Endpoint                1  7  0x7F
    Out                         1  04 05  NAK
    Buffer Should Be            1  0  01 02 03
    Endpoint Should Be          1  7  0x04
    Lines Should Be             1  0  0  0
    ${status}=                  Execute Command  sysbus ReadByte 0x2000002A
    Should Be Equal As Integers  ${status}  0x02
    # Read
    Set Packet Size             1  0  0
    Set Endpoint                1  4  0x40
    Set Endpoint                1  7  0x7F
    Out                         1  04 05  ACK
    Buffer Should Be            1  0  04 05
    Endpoint Should Be          1  6  0x40
    Errors Should Be            0

Should Receive Empty And Full Packets
    Start Device
    Out                         0  ${EMPTY}  ACK
    Packet Size Should Be       1  0  0
    Endpoint Should Be          1  6  0x41
    Set Endpoint                1  4  0x40
    Fill                        1  0  ${{'EE' * 66}}
    Out                         1  ${{'55' * 64}}  ACK
    Packet Size Should Be       1  0  64
    # A full packet leaves no place for its CRC, one of 63 bytes for half of it
    Buffer Should Be            1  0  ${{'55' * 64}} EE EE
    Set Packet Size             1  0  0
    Set Endpoint                1  4  0x40
    Out                         0  ${{'66' * 63}}  ACK
    Buffer Should Be            1  0  EE EE  offset=64
    ${byte}=                    Execute Command  sysbus ReadByte 0x2000123F
    Should Not Be Equal As Integers  ${byte}  0x55
    Errors Should Be            0

Should Acknowledge And Drop A Repeated Packet
    Start Device
    Out                         0  01 02 03  ACK
    Set Packet Size             1  0  0
    Set Endpoint                1  4  0x40
    Set Endpoint                1  7  0x7F
    Out                         0  04 05 06  ACK
    Buffer Should Be            1  0  01 02 03
    Endpoint Should Be          1  6  0x01
    Endpoint Should Be          1  7  0
    Errors Should Be            1  toggle

Should Send
    Start Device
    Set Endpoint                1  9  0x0A
    # Nothing to send
    In                          NAK
    Endpoint Should Be          1  7  0x08
    Lines Should Be             1  0  0  0
    Set Endpoint                1  7  0x7F
    Fill                        1  1  0A 0B 0C
    Set Packet Size             1  1  3
    Set Endpoint                1  5  0x80
    In                          DATA0 0A 0B 0C
    Endpoint Should Be          1  6  0x02
    Endpoint Should Be          1  7  0x02
    Lines Should Be             0  0  0  1
    In                          NAK
    # An empty one, and the other toggle
    Set Packet Size             1  1  0
    Set Endpoint                1  5  0x80
    In                          DATA1
    Endpoint Should Be          1  6  0x00
    Errors Should Be            0

Should Send Single Packets Without A New Multi Packet Size
    # As the Arduino core does, on real boards: it writes only BYTE_COUNT
    Start Device
    Fill                        1  1  0A 0B 0C
    FOR  ${toggle}  IN  0  1  0
        ${address}=             Evaluate  hex(${RAM} + 0x34)
        ${value}=               Execute Command  sysbus ReadDoubleWord ${address}
        ${value}=               Evaluate  hex(${value.strip()} & ~0x3FFF | 3)
        Execute Command         sysbus WriteDoubleWord ${address} ${value}
        Set Endpoint            1  5  0x80
        In                      DATA${toggle} 0A 0B 0C
    END
    Errors Should Be            0

Should Stall
    Start Device
    Set Endpoint                1  9  0x60
    Set Endpoint                1  5  0x30
    Out                         0  01 02  STALL
    Endpoint Should Be          1  7  0x20
    Lines Should Be             1  0  0  0
    In                          STALL
    Endpoint Should Be          1  7  0x60
    # The stall ends when the firmware says so
    Set Endpoint                1  4  0x30
    Out                         0  01 02  ACK
    In                          NAK

Should Send Several Packets
    Start Device
    Configure Endpoint          1  0x33  size=0
    Fill                        1  1  ${{bytes(range(20)).hex()}}
    Set Packet Size             1  1  20  size=0
    Set Endpoint                1  5  0x80
    In                          DATA0 00 01 02 03 04 05 06 07
    Endpoint Should Be          1  7  0x00
    Packet Size Should Be       1  1  20  multi=8
    In                          DATA1 08 09 0A 0B 0C 0D 0E 0F
    In                          DATA0 10 11 12 13
    Endpoint Should Be          1  6  0x02
    Endpoint Should Be          1  7  0x02
    Packet Size Should Be       1  1  20  multi=20
    In                          NAK
    Errors Should Be            0
    # What is sent already has to be written to 0 for the next one
    Set Endpoint                1  5  0x80
    In                          DATA1
    Errors Should Be            1  MULTI_PACKET_SIZE

Should Send An Empty Packet Whatever The Multi Packet Size
    # As the Arduino core does in a status stage, after a descriptor of 75 bytes
    Start Device
    Set Packet Size             1  1  0  multi=75
    Set Endpoint                1  5  0x80
    In                          DATA0
    Endpoint Should Be          1  7  0x02
    Errors Should Be            0

Should End With An Empty Packet If Told
    Start Device
    Configure Endpoint          1  0x33  size=0
    Fill                        1  1  ${{bytes(range(16)).hex()}}
    FOR  ${zlp}  IN  0  1
        Set Packet Size         1  1  16  size=0  zlp=${zlp}
        Set Endpoint            1  4  0x02
        Set Endpoint            1  7  0x7F
        Set Endpoint            1  5  0x80
        In                      DATA0 00 01 02 03 04 05 06 07
        In                      DATA1 08 09 0A 0B 0C 0D 0E 0F
        IF  ${zlp}
            Endpoint Should Be  1  7  0x00
            In                  DATA0
        END
        Endpoint Should Be      1  7  0x02
        In                      NAK
    END
    Errors Should Be            0

Should Receive Several Packets
    Start Device
    Configure Endpoint          1  0x33  size=0
    Set Packet Size             1  0  0  multi=24  size=0
    Out                         0  00 01 02 03 04 05 06 07  ACK
    Endpoint Should Be          1  6  0x01
    Endpoint Should Be          1  7  0x00
    Out                         1  08 09 0A 0B 0C 0D 0E 0F  ACK
    # A short packet ends it
    Out                         0  10 11  ACK
    Endpoint Should Be          1  6  0x41
    Endpoint Should Be          1  7  0x01
    Packet Size Should Be       1  0  18  multi=24
    Buffer Should Be            1  0  ${{bytes(range(18)).hex()}}
    # and so does the last byte that was expected
    Set Packet Size             1  0  0  multi=8  size=0
    Set Endpoint                1  7  0x7F
    Set Endpoint                1  4  0x40
    Out                         1  00 01 02 03 04 05 06 07  ACK
    Endpoint Should Be          1  7  0x01
    Errors Should Be            0

Should Answer Only To Its Address
    Start Device
    Set Endpoint                0  5  0x80
    Set Register                Byte  0x0A  0x85
    In                          none  endpoint=0  address=0
    Errors Should Be            1  address
    In                          DATA0  endpoint=0  address=5
    Setup                       ${GET_DEVICE}  ACK  address=5
    # Without ADDEN it is 0
    Set Register                Byte  0x0A  0x05
    In                          NAK  endpoint=0  address=0

Should Answer Only On Endpoints In Use
    Start Device
    Out                         0  01  none  endpoint=2
    In                          none  endpoint=2
    Setup                       ${GET_DEVICE}  none  endpoint=1
    # In one direction only
    Configure Endpoint          2  0x30
    Out                         0  01  none  endpoint=2
    In                          NAK  endpoint=2

Should Clear What A Bus Reset Clears
    Start Device
    Set Register                Word  0x18  0x0008
    Set Register                Byte  0x0A  0x85
    Set Endpoint                0  9  0x13
    Set Endpoint                1  9  0x03
    Out                         0  01 02  ACK  address=5
    Set Endpoint                0  5  0xB2
    Set Endpoint                1  5  0xB2
    Execute Command             sysbus.usb BusReset
    Register Should Be          Word  0x1C  0x0008
    Lines Should Be             1  0  0  0
    Register Should Be          Byte  0x0A  0
    Endpoint Should Be          0  0  0x11
    Endpoint Should Be          1  0  0x00
    FOR  ${endpoint}  IN  0  1
        Endpoint Should Be      ${endpoint}  7  0
        Endpoint Should Be      ${endpoint}  9  0
    END
    # Not in the datasheet's list (38.6.2.4), so they stay: toggles and both ready bits
    Endpoint Should Be          0  6  0x82
    Endpoint Should Be          1  6  0xC3

Should Drop The Interrupts Of An Endpoint That Is Off
    Start Device
    Set Endpoint                3  9  0x03
    Endpoint Should Be          3  9  0
    Errors Should Be            1  EPINTENSET
    Configure Endpoint          3  0x33
    Set Endpoint                3  9  0x03
    Endpoint Should Be          3  9  0x03
    Endpoint Should Be          3  8  0x03
    Set Endpoint                3  8  0x01
    Endpoint Should Be          3  9  0x02
    Set Endpoint                3  5  0x30
    Set Endpoint                3  0  0x00
    Endpoint Should Be          3  9  0
    Endpoint Should Be          3  6  0

Should Count Bad Buffers
    Start Device
    # Not aligned
    Execute Command             sysbus WriteDoubleWord 0x20000020 0x20001201
    Out                         0  01 02  none
    Errors Should Be            1  aligned
    # Not in RAM
    Execute Command             sysbus WriteDoubleWord 0x20000020 0x00004000
    Out                         0  01 02  none
    Errors Should Be            2  RAM
    # The status registers cannot be read where they are written: a read-modify-write must not clear them all
    Set Endpoint                1  5  0x03
    Endpoint Should Be          1  4  0
    Endpoint Should Be          1  5  0

Should Tell The Computer When A Bank Is Ready
    Start Device
    Create Log Tester           0  defaultPauseEmulation=True
    Execute Command             logLevel 0
    Set Endpoint                1  5  0x80
    Wait For Log Entry          Endpoint 1 IN: ready
    Out                         0  01  ACK
    Set Endpoint                1  4  0x40
    Wait For Log Entry          Endpoint 1 OUT: ready
    Set Endpoint                1  5  0x20
    Wait For Log Entry          Endpoint 1 IN: ready

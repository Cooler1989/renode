*** Comments ***
The computer on the USB port, without a CPU: the test is the firmware, by the registers of SAMD5_USB (see SAMD5_USB.robot), and the
script that uses the computer. Endpoint 0 has 64 bytes, endpoint 1 is bulk both ways with packets of 8 bytes in the descriptor.

*** Variables ***
${MODELS}                       ${CURDIR}/../../platforms/cpus/atsamd5x
${RAM}                          0x20000000
${GET_CONFIGURATION}            8006000200000900
# Only what the computer reads of it: the size of endpoint 1, 8 bytes both ways
${CONFIGURATION}                0705810208000007050102080000

*** Keywords ***
Create Machine
    ${platform}=                Catenate  SEPARATOR=${\n}
    ...  """
    ...  usb: USB.SAMD5_USB @ sysbus 0x41000000
    ...  ${SPACE*4}preinit:
    ...  ${SPACE*8}include '${MODELS}/SAMD5_USB.cs'
    ...  usbPort: USB.SAMD5_USBPort @ sysbus
    ...  ${SPACE*4}usb: usb
    ...  ${SPACE*4}preinit:
    ...  ${SPACE*8}include '${MODELS}/SAMD5_USBPort.cs'
    ...  ram: Memory.MappedMemory @ sysbus ${RAM}
    ...  ${SPACE*4}size: 0x10000
    ...  """
    Execute Command             mach create
    Execute Command             machine LoadPlatformDescriptionFromString ${platform}
    FOR  ${i}  IN RANGE  4
        ${descriptor}=          Evaluate  hex(${RAM} + ${i} * 0x10)
        ${buffer}=              Evaluate  hex(${RAM} + 0x1000 + ${i} * 0x100)
        Execute Command         sysbus WriteDoubleWord ${descriptor} ${buffer}
    END
    Execute Command             sysbus WriteDoubleWord 0x41000024 ${RAM}
    Execute Command             sysbus WriteByte 0x41000000 0x02
    Execute Command             sysbus WriteByte 0x41000100 0x11
    Release                     0
    Execute Command             sysbus WriteWord 0x41000008 0

Run For
    [Arguments]                 ${seconds}
    Execute Command             emulation RunFor "${seconds}"

# Firmware: endpoint `n` can receive
Release
    [Arguments]                 ${n}
    ${size}=                    Evaluate  hex(${RAM} + ${n} * 0x20 + 4)
    ${clear}=                   Evaluate  hex(0x41000104 + ${n} * 0x20)
    Execute Command             sysbus WriteDoubleWord ${size} 0x30000000
    Execute Command             sysbus WriteByte ${clear} 0x40

# Firmware: endpoint `n` sends, with bytes in hex
Send
    [Arguments]                 ${n}  ${hex}
    ${bytes}=                   Evaluate  list(bytes.fromhex($hex))
    FOR  ${i}  ${byte}  IN ENUMERATE  @{bytes}
        ${address}=             Evaluate  hex(${RAM} + 0x1100 + ${n} * 0x200 + ${i})
        Execute Command         sysbus WriteByte ${address} ${byte}
    END
    ${size}=                    Evaluate  hex(${RAM} + ${n} * 0x20 + 0x14)
    ${set}=                     Evaluate  hex(0x41000105 + ${n} * 0x20)
    Execute Command             sysbus WriteDoubleWord ${size} ${{hex(0x30000000 | len($bytes))}}
    Execute Command             sysbus WriteByte ${set} 0x80

Received Should Be
    [Arguments]                 ${n}  ${hex}
    ${bytes}=                   Evaluate  list(bytes.fromhex($hex))
    FOR  ${i}  ${byte}  IN ENUMERATE  @{bytes}
        ${address}=             Evaluate  hex(${RAM} + 0x1000 + ${n} * 0x200 + ${i})
        ${value}=               Execute Command  sysbus ReadByte ${address}
        Should Be Equal As Integers  ${value}  ${byte}
    END

# Firmware: takes the request that has come, answers it, and takes the empty packet at the end
Answer Request
    [Arguments]                 ${request}  ${answer}
    Received Should Be          0  ${request}
    Release                     0
    Execute Command             sysbus WriteByte 0x41000107 0x7F
    Send                        0  ${answer}
    Run For                     0.001
    Release                     0

Connect Device
    Create Machine
    Execute Command             sysbus.usbPort Plug
    Run For                     0.0205
    Property Should Be          Connected  False
    Answer Request              8006000100000800  1201000200000040
    Property Should Be          Connected  True
    Property Should Be          Resets  0x00000001
    Execute Command             sysbus WriteByte 0x41000120 0x33
    Release                     1

Property Should Be
    [Arguments]                 ${name}  ${expected}
    ${value}=                   Execute Command  sysbus.usbPort ${name}
    Should Be Equal             ${value.strip()}  ${expected}

Transfer
    [Arguments]                 ${endpoint}  ${setup}=${EMPTY}  ${data}=${EMPTY}  ${length}=0  ${ms}=100
    ${number}=                  Execute Command  sysbus.usbPort Transfer ${endpoint} "${setup}" "${data}" ${length} ${ms}
    RETURN                      ${number.strip()}

Result Should Be
    [Arguments]                 ${number}  ${expected}
    ${result}=                  Execute Command  sysbus.usbPort Result ${number}
    Should Be Equal             ${result.strip()}  ${expected}

Errors Should Be
    [Arguments]                 ${expected}
    ${errors}=                  Execute Command  sysbus.usb Errors
    ${last}=                    Execute Command  sysbus.usb LastError
    Should Be Equal As Integers  ${errors}  ${expected}  ${last}

*** Test Cases ***
Should Have Nothing To Ask Without A Device
    Create Machine
    ${number}=                  Transfer  0  setup=8006000100001200
    Result Should Be            ${number}  gone
    Result Should Be            77  no such transfer
    Property Should Be          Resets  0x00000000

Should Connect And Read
    Connect Device
    ${number}=                  Transfer  0x81  length=64
    Run For                     0.001
    # NAK until there is something
    Result Should Be            ${number}  pending
    Send                        1  0A0B0C
    Run For                     0.001
    Result Should Be            ${number}  ok 0A0B0C
    # A packet that is full by the descriptor's size does not end it, a short one does
    ${request}=                 Transfer  0  setup=${GET_CONFIGURATION}
    Run For                     0.001
    # As much as was asked for is enough
    Answer Request              ${GET_CONFIGURATION}  ${CONFIGURATION[:18]}
    Result Should Be            ${request}  ok ${CONFIGURATION[:18]}
    ${number}=                  Transfer  0x81  length=64
    Send                        1  0001020304050607
    Run For                     0.001
    Result Should Be            ${number}  pending
    Send                        1  08
    Run For                     0.001
    Result Should Be            ${number}  ok 000102030405060708
    Errors Should Be            0

Should Write In Packets
    Connect Device
    ${data}=                    Evaluate  bytes(range(70)).hex()
    ${number}=                  Transfer  1  data=${data}
    Run For                     0.001
    # 64 fit into the first; the second waits for the firmware
    Result Should Be            ${number}  pending
    Received Should Be          1  ${data[:128]}
    Release                     1
    Run For                     0.001
    Result Should Be            ${number}  ok
    Received Should Be          1  ${data[128:]}
    # An empty one is a packet, too
    ${number}=                  Transfer  1
    Run For                     0.001
    Result Should Be            ${number}  pending
    Release                     1
    Run For                     0.001
    Result Should Be            ${number}  ok
    Errors Should Be            0

Should Give Up After The Time
    Connect Device
    ${number}=                  Transfer  0x81  length=64  ms=5
    Run For                     0.004
    Result Should Be            ${number}  pending
    Run For                     0.002
    Result Should Be            ${number}  timeout
    # What comes then belongs to the next one, with the right toggle
    Send                        1  55
    Run For                     0.001
    ${number}=                  Transfer  0x81  length=64  ms=5
    Run For                     0.001
    Result Should Be            ${number}  ok 55
    # One that waits behind another ends in its own time
    ${first}=                   Transfer  0x81  length=64  ms=20
    ${second}=                  Transfer  0x81  length=64  ms=5
    Run For                     0.006
    Result Should Be            ${first}  pending
    Result Should Be            ${second}  timeout
    Send                        1  66
    Run For                     0.001
    Result Should Be            ${first}  ok 66
    Errors Should Be            0

Should Report A Stall And Silence
    Connect Device
    Execute Command             sysbus WriteByte 0x41000125 0x30
    ${in}=                      Transfer  0x81  length=64
    ${out}=                     Transfer  1  data=01
    ${off}=                     Transfer  0x82  length=64
    Run For                     0.001
    Result Should Be            ${in}  stall
    Result Should Be            ${out}  stall
    Result Should Be            ${off}  silent
    # A refused request, and the next one works
    ${request}=                 Transfer  0  setup=8006007700001200
    Run For                     0.0001
    Execute Command             sysbus WriteByte 0x41000107 0x7F
    Release                     0
    Execute Command             sysbus WriteByte 0x41000105 0x20
    Run For                     0.001
    Result Should Be            ${request}  stall
    ${request}=                 Transfer  0  setup=${GET_CONFIGURATION}
    Run For                     0.0001
    Answer Request              ${GET_CONFIGURATION}  ${CONFIGURATION[:18]}
    Result Should Be            ${request}  ok ${CONFIGURATION[:18]}

Should End Everything When The Device Goes
    Connect Device
    ${in}=                      Transfer  0x81  length=64
    ${waiting}=                 Transfer  0x81  length=64
    Run For                     0.001
    # It reboots
    Execute Command             sysbus WriteWord 0x41000008 1
    Property Should Be          Connected  False
    Result Should Be            ${in}  gone
    Result Should Be            ${waiting}  gone
    ${late}=                    Transfer  0x81  length=64
    Result Should Be            ${late}  gone
    # and comes back: a new reset, and address and toggles from the beginning
    Execute Command             sysbus WriteWord 0x41000008 0
    Run For                     0.0205
    Property Should Be          Resets  0x00000002
    Answer Request              8006000100000800  1201000200000040
    Property Should Be          Connected  True
    # The cable
    Execute Command             sysbus WriteByte 0x41000120 0x33
    ${in}=                      Transfer  0x81  length=64
    Execute Command             sysbus.usbPort Unplug
    Result Should Be            ${in}  gone
    Run For                     0.05
    Property Should Be          Connected  False
    Execute Command             sysbus.usbPort Plug
    Run For                     0.0205
    Property Should Be          Resets  0x00000003
    Errors Should Be            0

Should Reset The Bus In The Middle
    Connect Device
    ${lost}=                    Transfer  0x81  length=64
    Run For                     0.001
    Execute Command             sysbus.usbPort BusReset
    Result Should Be            ${lost}  gone
    Property Should Be          Connected  False
    Run For                     0.0205
    Answer Request              8006000100000800  1201000200000040
    Property Should Be          Connected  True
    Property Should Be          Resets  0x00000002
    # The device has to switch endpoint 1 on again
    ${number}=                  Transfer  0x81  length=64
    Run For                     0.005
    Result Should Be            ${number}  silent
    Errors Should Be            0

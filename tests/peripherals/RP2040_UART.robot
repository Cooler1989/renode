*** Comments ***
RP2040 UART1 without firmware, on GP4 (TX) and GP5 (RX). What the other side sends comes from WriteChar and WriteString.

*** Settings ***
Resource                        rp2040_common/rp2040.resource
Library                         OperatingSystem

*** Variables ***
${DR}                           0x40038000
${FR}                           0x40038018
${RIS}                          0x4003803C
${ICR}                          0x40038044
${RXRIS}                        0x10
${TXRIS}                        0x20
${RTRIS}                        0x40

*** Keywords ***
# 8N1 with FIFOs, clk_peri 125 MHz. Interrupts at half full FIFOs.
Start UART
    [Arguments]                 ${baud}
    Create Chip
    Start Clocks
    Write                       0x40008048  0x800
    Write                       0x40014024  2
    Write                       0x4001402C  2
    ${divider}=                 Evaluate  round(4 * 125e6 / ${baud})
    ${integer}=                 Evaluate  ${divider} // 64
    ${fraction}=                Evaluate  ${divider} % 64
    Write                       0x40038024  ${integer}
    Write                       0x40038028  ${fraction}
    Write                       0x4003802C  0x70
    Write                       0x40038030  0x301
    ${actual}=                  Evaluate  int(4 * 125e6 / ${divider})
    Set Test Variable           ${BIT}  ${{1.0 / ${actual}}}

Run For Bits
    [Arguments]                 ${bits}
    ${seconds}=                 Evaluate  '%.9f' % (${bits} * ${BIT})
    Run For                     ${seconds}

Receiving Should Take As Long As On The Wire
    [Arguments]                 ${baud}
    Start UART                  ${baud}
    Execute Command             sysbus.uart1 WriteString "0123456789ABCDEF"
    Run For Bits                159
    Bits Should Be              ${RIS}  ${RXRIS}  0
    Run For Bits                2
    Bits Should Be              ${RIS}  ${RXRIS}  ${RXRIS}
    FOR  ${i}  IN RANGE  16
        ${expected}=            Evaluate  ord('0123456789ABCDEF'[${i}])
        Should Read             ${DR}  ${expected}
    END
    Bits Should Be              ${FR}  0x10  0x10
    Bits Should Be              ${RIS}  ${RXRIS}  0

*** Test Cases ***
Should Receive At Any Rate
    [Template]                  Receiving Should Take As Long As On The Wire
    1200
    115200
    1500000
    3000000

Should Send In Order And Report The FIFO Level Once
    Start UART                  115200
    ${file}=                    Set Variable  ${TEMPDIR}/rp2040_uart_${{random.randint(0, 10**9)}}.txt
    Execute Command             sysbus.uart1 CreateFileBackend @${file} true
    FOR  ${i}  IN RANGE  20
        ${code}=                Evaluate  65 + ${i}
        Write                   ${DR}  ${code}
    END
    # One is in the shift register, 19 wait
    Bits Should Be              ${FR}  0x88  0x08
    Bits Should Be              ${RIS}  ${TXRIS}  0
    Run For Bits                29
    Bits Should Be              ${RIS}  ${TXRIS}  0
    Run For Bits                2
    Bits Should Be              ${RIS}  ${TXRIS}  ${TXRIS}
    Write                       ${ICR}  ${TXRIS}
    Run For Bits                200
    # Passing the level is an event: it does not come back while the FIFO is empty
    Bits Should Be              ${RIS}  ${TXRIS}  0
    Bits Should Be              ${FR}  0x88  0x80
    ${sent}=                    Get File  ${file}
    Should Be Equal             ${sent}  ABCDEFGHIJKLMNOPQRST
    Remove File                 ${file}

Few Characters Should Cause A Receive Timeout
    Start UART                  115200
    Write                       0x40038038  0x50
    Execute Command             sysbus.uart1 WriteString "ab"
    Run For Bits                50
    Property Should Be          sysbus.uart1 IRQ  GPIO: unset
    Run For Bits                3
    Bits Should Be              ${RIS}  0x50  ${RTRIS}
    Property Should Be          sysbus.uart1 IRQ  GPIO: set
    Should Read                 ${DR}  0x61
    Property Should Be          sysbus.uart1 IRQ  GPIO: set
    Should Read                 ${DR}  0x62
    Property Should Be          sysbus.uart1 IRQ  GPIO: unset

Overrun Should Be Reported With The Next Character
    Start UART                  115200
    Execute Command             sysbus.uart1 WriteString "0123456789012345678901234567890123"
    Run For Bits                345
    Bits Should Be              ${RIS}  0x400  0x400
    Property Should Be          sysbus.uart1 Overruns  0x0000000000000002
    FOR  ${i}  IN RANGE  32
        ${expected}=            Evaluate  48 + ${i} % 10
        Should Read             ${DR}  ${expected}
    END
    Execute Command             sysbus.uart1 WriteChar 0x5A
    Run For Bits                11
    Should Read                 ${DR}  0x85A

Another Rate Should Garble Characters
    Start UART                  115200
    Execute Command             sysbus.uart1 LineBaudRate 57600
    Execute Command             sysbus.uart1 WriteChar 0x55
    Run For Bits                25
    # Each bit on the wire is seen twice, and there is a 0 where the stop bit should be
    Should Read                 ${DR}  0x166
    Property Should Be          sysbus.uart1 FramingErrors  0x0000000000000001
    # A small difference does no harm
    Execute Command             sysbus.uart1 LineBaudRate 118000
    Execute Command             sysbus.uart1 WriteChar 0x55
    Run For Bits                11
    Should Read                 ${DR}  0x55

Bits Should Show On The Pin
    Start UART                  115200
    Execute Command             sysbus.uart1 LineBaudRate 9600
    Execute Command             sysbus.uart1 WriteString "5"
    Set Test Variable           ${BIT}  ${{1.0 / 9600}}
    ${seen}=                    Set Variable  ${EMPTY}
    Run For Bits                0.5
    FOR  ${i}  IN RANGE  11
        ${pins}=                Read  0xD0000004
        ${seen}=                Evaluate  $seen + str((${pins} >> 5) & 1)
        Run For Bits            1
    END
    # Start bit, 0x35 with the lowest bit first, stop bit, idle
    Should Be Equal             ${seen}  01010110011

Unselected Pin Should Receive Nothing
    Start UART                  115200
    Write                       0x4001402C  5
    Execute Command             sysbus.uart1 WriteString "x"
    Run For Bits                50
    Bits Should Be              ${FR}  0x10  0x10

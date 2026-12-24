*** Comments ***
RP2040 PIO0 with small programs, without firmware. The probe's own programs are compared with their simulator in
tests/platforms/pico_w_pio.robot.

*** Settings ***
Resource                        rp2040_common/rp2040.resource

*** Variables ***
${CTRL}                         0x50200000
${FSTAT}                        0x50200004
${FDEBUG}                       0x50200008
${TXF0}                         0x50200010
${RXF0}                         0x50200020
${FLAGS}                        0x50200030

*** Keywords ***
Load Program
    [Arguments]                 @{instructions}
    FOR  ${i}  ${instruction}  IN ENUMERATE  @{instructions}
        ${address}=             Evaluate  hex(0x50200048 + 4 * ${i})
        Write                   ${address}  ${instruction}
    END

Set Wrap
    [Arguments]                 ${machine}  ${bottom}  ${top}
    ${address}=                 Evaluate  hex(0x502000CC + 0x18 * ${machine})
    ${value}=                   Evaluate  hex(${top} << 12 | ${bottom} << 7)
    Write                       ${address}  ${value}

*** Test Cases ***
Autopull And Autopush Should Move Words
    Create Chip
    # out x, 8; in x, 8; both shift to the left
    Load Program                0x6028  0x4028
    Set Wrap                    0  0  1
    Write                       0x502000D0  0x00030000
    Write                       ${CTRL}  1
    Write                       ${TXF0}  0x11223344
    Write                       ${TXF0}  0x55667788
    Should Read                 0x5020000C  0x20
    Should Read                 ${RXF0}  0x11223344
    Should Read                 ${RXF0}  0x55667788
    # It waits at the OUT
    Bits Should Be              ${FDEBUG}  0x0F000000  0x01000000
    Bits Should Be              ${FSTAT}  0x0F000F00  0x0F000F00

Full FIFO Should Stop The Program Without Loss
    Create Chip
    # out x, 32; in x, 32 with autopull and autopush: 4 words fit into each FIFO, one is in the shift register
    Load Program                0x6020  0x4020
    Set Wrap                    0  0  1
    Write                       0x502000D0  0x00030000
    Write                       ${CTRL}  1
    FOR  ${i}  IN RANGE  1  9
        Write                   ${TXF0}  ${i}
    END
    Bits Should Be              ${FSTAT}  0x1  0x1
    Bits Should Be              ${FDEBUG}  0x1  0x1
    FOR  ${i}  IN RANGE  1  9
        Should Read             ${RXF0}  ${i}
    END

State Machines Should Signal Each Other
    Create Chip
    # 0: wait 1 irq 4; in null, 32 (autopush); 2: pull block; irq 4
    Load Program                0x20C4  0x4060  0x80A0  0xC004
    Set Wrap                    0  0  1
    Write                       0x502000D0  0x00010000
    Set Wrap                    1  2  3
    Write                       0x502000F0  0x2
    # Interrupt 0 when machine 0 has data
    Write                       0x5020012C  1
    Write                       ${CTRL}  3
    Property Should Be          sysbus.pio0 IRQ0  GPIO: unset
    Write                       0x50200014  0
    Property Should Be          sysbus.pio0 IRQ0  GPIO: set
    # The WAIT has taken the flag
    Should Read                 ${FLAGS}  0
    Should Read                 ${RXF0}  0
    Property Should Be          sysbus.pio0 IRQ0  GPIO: unset

Pin Should Wake A Waiting Program
    Create Chip
    # wait 1 pin 0 with IN_BASE 12; irq 0
    Load Program                0x20A0  0xC000
    Set Wrap                    0  0  1
    Write                       0x502000DC  0x60000
    Write                       0x5020012C  0x100
    Write                       ${CTRL}  1
    Should Read                 ${FLAGS}  0
    Execute Command             sysbus.gpio OnGPIO 12 false
    Should Read                 ${FLAGS}  0
    Execute Command             sysbus.gpio OnGPIO 12 true
    # Set again and again while the pin is high, which would never end: from then on at its real speed
    Should Read                 ${FLAGS}  1
    Property Should Be          sysbus.pio0 IRQ0  GPIO: set

Program Without Waiting Should Run At Its Speed
    Create Chip
    Start Clocks
    # jmp 0 at 125 MHz / 125
    Load Program                0x0000
    Write                       0x502000C8  0x7D0000
    Write                       ${CTRL}  1
    ${start}=                   Execute Command  sysbus.pio0 Instructions
    Run For                     0.1
    ${end}=                     Execute Command  sysbus.pio0 Instructions
    ${executed}=                Evaluate  int('${end.strip()}', 16) - int('${start.strip()}', 16)
    Should Be True              99000 <= ${executed} <= 101000
    Write                       ${CTRL}  0
    ${start}=                   Execute Command  sysbus.pio0 Instructions
    Run For                     0.1
    ${end}=                     Execute Command  sysbus.pio0 Instructions
    Should Be Equal             ${start}  ${end}

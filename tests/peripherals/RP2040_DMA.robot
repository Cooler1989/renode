*** Comments ***
RP2040 DMA controller without firmware. Transfers paced by the PIO are tested in tests/platforms/pico_w_pio.robot.

*** Settings ***
Resource                        rp2040_common/rp2040.resource

*** Variables ***
${CH0}                          0x50000000
${CH1}                          0x50000040
${INTR}                         0x50000400

*** Keywords ***
Start Channel
    [Arguments]                 ${channel}  ${from}  ${to}  ${count}  ${control}
    ${base}=                    Evaluate  0x50000000 + 0x40 * ${channel}
    FOR  ${i}  ${value}  IN ENUMERATE  ${from}  ${to}  ${count}  ${control}
        ${address}=             Evaluate  hex(${base} + 4 * ${i})
        Write                   ${address}  ${value}
    END

*** Test Cases ***
Should Copy Memory And Report It
    Create Chip
    Write                       0x50000404  1
    Write                       0x20000000  0x03020100
    Write                       0x20000004  0x07060504
    # Words, both addresses count, no request to wait for
    Start Channel               0  0x20000000  0x20000100  2  0x1F8039
    Should Read                 0x20000100  0x03020100
    Should Read                 0x20000104  0x07060504
    Should Read                 0x50000008  0
    Bits Should Be              0x5000000C  0x1000000  0
    Should Read                 0x5000040C  1
    Property Should Be          sysbus.dma IRQ0  GPIO: set
    Property Should Be          sysbus.dma IRQ1  GPIO: unset
    Write                       0x5000040C  1
    Property Should Be          sysbus.dma IRQ0  GPIO: unset

Should Copy Bytes And Swap Words
    Create Chip
    Write                       0x20000000  0x03020100
    Start Channel               0  0x20000001  0x20000100  2  0x1F8031
    Bits Should Be              0x20000100  0xFFFF  0x0201
    Start Channel               0  0x20000000  0x20000100  1  0x5F8039
    Should Read                 0x20000100  0x00010203

Should Start The Next Channel
    Create Chip
    Write                       0x20000000  0x11111111
    Write                       0x20000010  0x22222222
    Write                       0x50000040  0x20000010
    Write                       0x50000044  0x20000110
    Write                       0x50000048  1
    # Without trigger: AL1_CTRL
    Write                       0x50000050  0x1F8839
    Should Read                 0x20000110  0
    Start Channel               0  0x20000000  0x20000100  1  0x1F8839
    Should Read                 0x20000100  0x11111111
    Should Read                 0x20000110  0x22222222
    Should Read                 ${INTR}  3

Should Wrap The Ring
    Create Chip
    FOR  ${i}  IN RANGE  4
        ${address}=             Evaluate  hex(0x20000000 + 4 * ${i})
        Write                   ${address}  ${i}
    END
    # The read address wraps every 8 bytes
    Start Channel               0  0x20000000  0x20000100  4  0x1F80F9
    Should Read                 0x20000108  0
    Should Read                 0x2000010C  1
    Should Read                 ${CH0}  0x20000000

Should Wait For Its Request
    Create Chip
    # Request 20, room in UART0's FIFO: its DMA is off
    Start Channel               0  0x20000000  0x40034000  1  0xA0011
    Bits Should Be              0x5000000C  0x1000000  0x1000000
    Should Read                 0x50000008  1
    Should Read                 ${INTR}  0
    # Aborted
    Write                       0x50000444  1
    Bits Should Be              0x5000000C  0x1000000  0

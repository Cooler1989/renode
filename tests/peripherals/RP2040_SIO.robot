*** Comments ***
RP2040 SIO without firmware, seen from core 0: spinlocks, dividers, FIFO towards core 1.

*** Settings ***
Resource                        rp2040_common/rp2040.resource

*** Test Cases ***
Spinlock Should Be Given Once
    Create Chip
    Should Read                 0xD000017C  0x80000000
    # Not a second time, even to the same core
    Should Read                 0xD000017C  0
    Should Read                 0xD000005C  0x80000000
    Write                       0xD000017C  1
    Should Read                 0xD000017C  0x80000000

Dividers Should Work
    Create Chip
    Write                       0xD0000060  1000
    Write                       0xD0000064  7
    Should Read                 0xD0000074  6
    Should Read                 0xD0000070  142
    # Signed: -1000 / 7
    Write                       0xD0000068  0xFFFFFC18
    Write                       0xD000006C  7
    Should Read                 0xD0000074  0xFFFFFFFA
    Should Read                 0xD0000070  0xFFFFFF72
    # By zero
    Write                       0xD0000060  5
    Write                       0xD0000064  0
    Should Read                 0xD0000070  0xFFFFFFFF
    Should Read                 0xD0000074  5

FIFO Should Fill Up
    Create Chip
    Should Read                 0xD0000050  2
    FOR  ${i}  IN RANGE  8
        Property Should Be      sysbus.sio IRQ1  ${{'GPIO: set' if ${i} else 'GPIO: unset'}}
        Write                   0xD0000054  ${i}
    END
    # Full, then too much
    Should Read                 0xD0000050  0
    Write                       0xD0000054  9
    Should Read                 0xD0000050  4
    Property Should Be          sysbus.sio IRQ0  GPIO: set
    Write                       0xD0000050  4
    Should Read                 0xD0000050  0
    Property Should Be          sysbus.sio IRQ0  GPIO: unset

Reading An Empty FIFO Should Be Noticed
    Create Chip
    Should Read                 0xD0000058  0
    Should Read                 0xD0000050  0xA
    Property Should Be          sysbus.sio IRQ0  GPIO: set
    # Any write clears the flags: embassy-rp writes 0
    Write                       0xD0000050  0
    Should Read                 0xD0000050  2
    Property Should Be          sysbus.sio IRQ0  GPIO: unset

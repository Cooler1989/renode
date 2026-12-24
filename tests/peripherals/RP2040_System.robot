*** Comments ***
RP2040 without firmware: register aliases, clocks, resets, timer and watchdog.

*** Settings ***
Resource                        rp2040_common/rp2040.resource

*** Variables ***
${TIMER}                        0x40054000
${WATCHDOG}                     0x40058000

*** Test Cases ***
Should Set Clear And Toggle Bits Through The Aliases
    Create Chip
    Write                       0x40058010  0xF0
    Write                       0x4005A010  0x0F
    Should Read                 0x40058010  0xFF
    Write                       0x4005B010  0x3C
    Should Read                 0x40058010  0xC3
    Write                       0x40059010  0xFF
    Should Read                 0x40058010  0x3C
    Should Read                 0x4005A010  0x3C

Should Replicate Narrow Writes
    Create Chip
    Execute Command             sysbus WriteByte 0x40058010 0xA5
    Should Read                 0x40058010  0xA5A5A5A5
    Execute Command             sysbus WriteWord 0x40058012 0x1234
    Should Read                 0x40058010  0x12341234

Should Derive The Clocks
    Create Chip
    Property Should Be          sysbus.clocks System  0x00632EA0
    Start Clocks
    Bits Should Be              0x40028000  0x80000000  0x80000000
    Should Read                 0x40008038  4
    Should Read                 0x40008044  2
    Property Should Be          sysbus.clocks Reference  0x00B71B00
    Property Should Be          sysbus.clocks System  0x07735940
    # clk_peri is off until it is enabled, then it follows clk_sys
    Property Should Be          sysbus.clocks Peripheral  0x00000000
    Write                       0x40008048  0x800
    Property Should Be          sysbus.clocks Peripheral  0x07735940

Should Reset A Block
    Create Chip
    Should Read                 0x4000C008  0
    Write                       0x4000C000  0
    Should Read                 0x4000C008  0x1FFFFFF
    Start Clocks
    Write                       0x4000E000  0x1000
    Should Read                 0x4000C008  0x1FFEFFF
    Bits Should Be              0x40028000  0x80000000  0
    Should Read                 0x40028008  0

Timer Should Wait For The Tick
    Create Chip
    Run For                     0.001
    Should Read                 0x40054028  0
    Start Clocks
    Run For                     0.001
    Should Read                 0x40054028  1000
    # Reading the low half latches the high one
    Should Read                 0x4005400C  1000
    Should Read                 0x40054008  0

Alarm Should Go Off Once
    Create Chip
    Start Clocks
    Write                       0x40054038  1
    Write                       0x40054010  500
    Should Read                 0x40054020  1
    Run For                     0.0004
    Should Read                 0x40054040  0
    Run For                     0.0002
    Should Read                 0x40054040  1
    Should Read                 0x40054020  0
    Property Should Be          sysbus.timer Now  0x0000000000000258
    # Acknowledged through the "clear" alias, as the Pico SDK does
    Write                       0x40057034  1
    Should Read                 0x40054040  0
    Run For                     0.002
    Should Read                 0x40054034  0

Alarm Should Be Disarmed
    Create Chip
    Start Clocks
    Write                       0x40054038  2
    Write                       0x40054014  500
    Write                       0x40054020  2
    Run For                     0.001
    Should Read                 0x40054034  0

Alarm Without Its Interrupt Enabled Should Only Be Raw
    Create Chip
    Start Clocks
    Write                       0x40054018  100
    Run For                     0.001
    Should Read                 0x40054034  4
    Should Read                 0x40054040  0

Watchdog Should Reset The Chip And Keep RAM
    Create Chip
    Start Clocks
    Write                       0x20001000  0xC0FFEE
    Write                       0x4005800C  0x1234
    # All but the oscillators
    Write                       0x40010008  0x1FFFC
    # 1 ms: the counter goes down by 2 each microsecond (RP2040-E1)
    Write                       0x40058004  2000
    Write                       0x40058000  0x40000000
    Run For                     0.0005
    # Feeding it starts the time again
    Write                       0x40058004  2000
    Run For                     0.0009
    Property Should Be          sysbus.watchdog Resets  0x00000000
    Run For                     0.0003
    Property Should Be          sysbus.watchdog Resets  0x00000001
    Should Read                 0x40058008  1
    Should Read                 0x4005800C  0x1234
    Should Read                 0x20001000  0xC0FFEE
    Should Read                 0x40028008  0
    Bits Should Be              0x40058000  0x40000000  0

Forced Reset Should Be Told Apart
    Create Chip
    Write                       0x40010008  0x1FFFC
    Write                       0x40058000  0x80000000
    Run For                     0.001
    Should Read                 0x40058008  2
    Property Should Be          sysbus.watchdog Resets  0x00000001

Watchdog Without Selected Cores Should Reset Nothing
    Create Chip
    Write                       0x40028008  125
    Write                       0x40058000  0x80000000
    Run For                     0.001
    Property Should Be          sysbus.watchdog Resets  0x00000000
    Should Read                 0x40028008  125

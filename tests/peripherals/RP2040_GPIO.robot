*** Comments ***
RP2040 pins without firmware: IO_BANK0, pads, and GPIO through SIO.

*** Settings ***
Resource                        rp2040_common/rp2040.resource

*** Variables ***
${IN}                           0xD0000004
${OUT_SET}                      0xD0000014
${OUT_CLR}                      0xD0000018
${OE_SET}                       0xD0000024
${OE_CLR}                       0xD0000028

*** Keywords ***
Use Pin For SIO
    [Arguments]                 ${pin}
    ${address}=                 Evaluate  hex(0x40014004 + 8 * ${pin})
    Write                       ${address}  5

Set Pad
    [Arguments]                 ${pin}  ${value}
    ${address}=                 Evaluate  hex(0x4001C004 + 4 * ${pin})
    Write                       ${address}  ${value}

Pin Should Be
    [Arguments]                 ${pin}  ${level}
    ${value}=                   Execute Command  sysbus.gpio GetLevel ${pin}
    Should Be Equal             ${value.strip()}  ${level}

*** Test Cases ***
Should Drive A Pin
    Create Chip
    Use Pin For SIO             3
    Pin Should Be               3  False
    Write                       ${OUT_SET}  0x8
    # Not enabled yet: the pull-down wins
    Pin Should Be               3  False
    Write                       ${OE_SET}  0x8
    Pin Should Be               3  True
    Bits Should Be              ${IN}  0x8  0x8
    Write                       0xD000001C  0x8
    Pin Should Be               3  False

Pin Of Another Function Should Not Follow SIO
    Create Chip
    Write                       ${OUT_SET}  0x8
    Write                       ${OE_SET}  0x8
    Pin Should Be               3  False
    # The value was kept, and shows once the pin is given to SIO
    Use Pin For SIO             3
    Pin Should Be               3  True

Open Drain Should Work
    Create Chip
    Use Pin For SIO             6
    Set Pad                     6  0x5A
    Pin Should Be               6  True
    Write                       ${OE_SET}  0x40
    Pin Should Be               6  False
    # The other side cannot pull it up now, but hold it down after the release
    Execute Command             sysbus.gpio OnGPIO 6 false
    Write                       ${OE_CLR}  0x40
    Pin Should Be               6  False
    Execute Command             sysbus.gpio Release 6
    Pin Should Be               6  True

Should Read What Is Connected
    Create Chip
    Execute Command             sysbus.gpio OnGPIO 5 true
    Bits Should Be              ${IN}  0x20  0x20
    # Input disabled
    Set Pad                     5  0x16
    Bits Should Be              ${IN}  0x20  0
    Pin Should Be               5  True

Overrides Should Work
    Create Chip
    # OUTOVER high, OEOVER enable, without a function
    Write                       0x4001403C  0x331F
    Pin Should Be               7  True
    # INOVER invert
    Write                       0x4001403C  0x1331F
    Bits Should Be              ${IN}  0x80  0

Edge And Level Interrupts Should Reach The Right Core
    Create Chip
    # Core 0: rising edge of pin 9; core 1: high level of pin 9
    Write                       0x40014104  0x80
    Write                       0x40014134  0x20
    Property Should Be          sysbus.gpio IRQ0  GPIO: unset
    Execute Command             sysbus.gpio OnGPIO 9 true
    Bits Should Be              0x40014124  0xF0  0x80
    Bits Should Be              0x40014154  0xF0  0x20
    Property Should Be          sysbus.gpio IRQ0  GPIO: set
    Property Should Be          sysbus.gpio IRQ1  GPIO: set
    Execute Command             sysbus.gpio OnGPIO 9 false
    Property Should Be          sysbus.gpio IRQ0  GPIO: set
    Property Should Be          sysbus.gpio IRQ1  GPIO: unset
    # The edge is acknowledged
    Write                       0x400140F4  0x80
    Property Should Be          sysbus.gpio IRQ0  GPIO: unset

*** Comments ***
Shared by the RP2040_*.robot suites: the chip without firmware, both cores halted. Registers are written from the monitor, which
counts as core 0.

*** Keywords ***
Create Chip
    Execute Command             mach create
    Execute Command             machine LoadPlatformDescription @platforms/cpus/rp2040.repl
    Execute Command             cpu0 IsHalted true
    Execute Command             cpu1 IsHalted true

Write
    [Arguments]                 ${address}  ${value}
    Execute Command             sysbus WriteDoubleWord ${address} ${value}

Read
    [Arguments]                 ${address}
    ${value}=                   Execute Command  sysbus ReadDoubleWord ${address}
    ${value}=                   Convert To Integer  ${value.strip()}
    RETURN                      ${value}

Should Read
    [Arguments]                 ${address}  ${expected}
    ${value}=                   Read  ${address}
    ${expected}=                Convert To Integer  ${expected}
    Should Be Equal As Integers  ${value}  ${expected}  ${address}

Bits Should Be
    [Arguments]                 ${address}  ${mask}  ${expected}
    ${value}=                   Read  ${address}
    ${masked}=                  Evaluate  ${value} & ${mask}
    ${expected}=                Convert To Integer  ${expected}
    Should Be Equal As Integers  ${masked}  ${expected}  ${address}

Property Should Be
    [Arguments]                 ${property}  ${expected}
    ${value}=                   Execute Command  ${property}
    Should Be Equal             ${value.strip()}  ${expected}

Run For
    [Arguments]                 ${seconds}
    Execute Command             emulation RunFor "${seconds}"

# clk_ref from the 12 MHz crystal, clk_sys 125 MHz from the PLL, a tick each microsecond: what every firmware does first
Start Clocks
    Write                       0x40024000  0xFABAA0
    Write                       0x40028008  125
    Write                       0x4002800C  0x62000
    Write                       0x40028004  0
    Write                       0x40008030  2
    Write                       0x4000803C  1
    Write                       0x4005802C  0x20C

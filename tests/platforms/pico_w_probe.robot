*** Comments ***
The released firmware of the egs debug probe: bootloader and egs-probe, without a network, a target or a host on USB.

*** Settings ***
Resource                        pico_w_common/pico_w.resource
Test Teardown                   Run Keywords  Test Teardown  AND  Remove Pico Files

*** Keywords ***
Start Probe
    Start Pico                  ${BUILD}/egs-boot.elf  ${BUILD}/egs-probe.elf  log_of=${BUILD}/egs-probe.elf
    # Virtual time need not keep to real time here
    Execute Command             emulation SetGlobalAdvanceImmediately true

# Of a counter in the UART's `Port`: the symbol has its address, the debug information the field's place in it
Address Of Port Field
    [Arguments]                 ${field}
    ${found}=                   Run Process
    ...                         port\=0x$(nm -C ${BUILD}/egs-probe.elf | grep -E ' egs_probe::uart::PORT$' | cut -c1-8) && gdb-multiarch -batch -ex 'set language c++' -ex "output/x (unsigned)&(('egs_app::bridge::Port' *)$port)->${field}" ${BUILD}/egs-probe.elf
    ...                         shell=True
    Should Match Regexp         ${found.stdout}  ^0x[0-9a-f]{8}$  ${found.stderr}
    RETURN                      ${found.stdout}

*** Test Cases ***
Probe Should Start On Both Cores
    Start Probe
    Execute Command             sysbus.ssi UniqueId "E660000000000001"
    Run For                     0.5
    Log Should Contain          egs-probe starting after: power-on  serial E660000000000001  settings: none stored
    ...                         Wi-Fi: no network set  board pico-w
    # These two come from core 1
    Log Should Contain          DAP engine ready  UART: rate finder times to
    Log Should Not Contain      ERROR  panicked

Probe Should Feed Its Watchdog
    # The limit is 8 s, and it is fed only while both cores show signs of life
    Start Probe
    Run For                     20
    ${resets}=                  Execute Command  sysbus.watchdog Resets
    Should Be Equal As Integers  ${resets}  0
    ${log}=                     Read Log
    Should Contain X Times      ${log}  egs-probe starting after  1

Probe Should Take Every Character From The Target
    Start Probe
    Run For                     0.3
    ${received}=                Address Of Port Field  received
    ${dropped}=                 Address Of Port Field  dropped
    ${text}=                    Evaluate  'boot: 0123456789 ' * 177
    Execute Command             sysbus.uart1 WriteString "${text}"
    # 3009 characters at 115200 baud take 0.261 s
    Run For                     0.3
    ${count}=                   Execute Command  sysbus ReadDoubleWord ${received}
    Should Be Equal As Integers  ${count.strip()}  3009
    ${count}=                   Execute Command  sysbus ReadDoubleWord ${dropped}
    Should Be Equal As Integers  ${count.strip()}  0
    Log Should Not Contain      Overrun  Framing

Bootloader Without Firmware Should Go To The USB Bootloader
    Start Pico                  ${BUILD}/egs-boot.elf
    Run For                     0.5
    # The boot ROM's USB bootloader, reached through a watchdog reset by the ROM itself
    ${resets}=                  Execute Command  sysbus.watchdog Resets
    Should Be Equal As Integers  ${resets}  1
    ${pc}=                      Execute Command  cpu0 PC
    ${pc}=                      Convert To Integer  ${pc.strip()}
    Should Be True              ${pc} < 0x4000 or 0x20000000 <= ${pc} < 0x20042000

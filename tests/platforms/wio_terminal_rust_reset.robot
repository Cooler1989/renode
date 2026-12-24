*** Comments ***
rust_ot_wio reboots after a watchdog and a system reset and reports the reason.
The resets are caused from the monitor, so the ordinary firmware build can be used.
Not listed in tests/tests.yaml because it needs firmware built from another repository.

*** Settings ***
Resource                      ${CURDIR}/wio_terminal_common/firmware.resource

*** Test Cases ***
Firmware Should Report Reset Reasons
    Create Wio Machine        sim
    Wait For Line On Uart     Boot: reset=POR  timeout=5
    # watchdog with the shortest period, which nobody clears
    Execute Command           sysbus WriteByte 0x40002001 0x00
    Execute Command           sysbus WriteByte 0x40002000 0x02
    Wait For Line On Uart     Boot: reset=WDT  timeout=5
    # AIRCR.SYSRESETREQ
    Execute Command           sysbus WriteDoubleWord 0xE000ED0C 0x05FA0004
    Wait For Line On Uart     Boot: reset=SW  timeout=5
    Wait For Line On Uart     Boiler controller started  timeout=5

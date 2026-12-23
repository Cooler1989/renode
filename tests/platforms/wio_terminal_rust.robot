*** Comments ***
rust_ot_wio boiler_controller with its in-process boiler: boot and control loop.
Not listed in tests/tests.yaml because it needs firmware built from another repository.

*** Settings ***
Resource                      ${CURDIR}/wio_terminal_common/firmware.resource

*** Test Cases ***
Controller Should Boot With Simulated Boiler
    Create Wio Machine        sim
    Wait For Line On Uart     Boiler controller started (boiler: SIM  timeout=5

Controller Should Talk To Simulated Boiler
    Create Wio Machine        sim
    Wait For Line On Uart     HEAT ctrl: CH setpoint sent  timeout=10

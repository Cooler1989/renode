*** Comments ***
rust_ot_wio must not see button events that nobody made.
Not listed in tests/tests.yaml because it needs firmware built from another repository.

*** Settings ***
Resource                      ${CURDIR}/wio_terminal_common/firmware.resource

*** Test Cases ***
Buttons Should Not Report Phantom Presses
    Create Wio Machine        sim
    Wait For Line On Uart     Boiler controller started  timeout=5
    Should Not Be On Uart     from LocalUi  timeout=3

Polled Buttons Should Not Report Phantom Presses
    Create Wio Machine        sim_polling
    Wait For Line On Uart     Boiler controller started  timeout=5
    Should Not Be On Uart     from LocalUi  timeout=3

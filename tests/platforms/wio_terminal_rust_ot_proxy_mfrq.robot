*** Comments ***
rust_ot_wio ot_proxy with the timer/DMA OpenTherm driver between an emulated thermostat and boiler.
Not listed in tests/tests.yaml because it needs firmware built from another repository.

*** Settings ***
Resource                      ${CURDIR}/wio_terminal_common/opentherm.resource

*** Test Cases ***
Timer DMA Proxy Should Pass Requests And Answers
    Proxy Should Pass Requests And Answers  proxy_mfrq

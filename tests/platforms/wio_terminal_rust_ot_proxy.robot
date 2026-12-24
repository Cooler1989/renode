*** Comments ***
rust_ot_wio ot_proxy with the older OpenTherm driver (thermostat input through EIC and EVSYS).
Not listed in tests/tests.yaml because it needs firmware built from another repository.

*** Settings ***
Resource                      ${CURDIR}/wio_terminal_common/opentherm.resource

*** Test Cases ***
Capture Proxy Should Pass Requests And Answers
    Proxy Should Pass Requests And Answers  proxy

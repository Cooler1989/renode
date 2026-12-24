*** Comments ***
rust_ot_wio boiler_controller with the older capture/PWM OpenTherm driver on the emulated bus.
No test of a missing answer: this driver waits 20 s for the first edge.
Not listed in tests/tests.yaml because it needs firmware built from another repository.

*** Settings ***
Resource                      ${CURDIR}/wio_terminal_common/opentherm.resource

*** Test Cases ***
Capture Driver Should Read The Boiler
    Controller Should Read The Boiler  hw

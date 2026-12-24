*** Comments ***
The probe when its Wi-Fi network is missing or goes away, and when the Wi-Fi chip hangs.

*** Settings ***
Resource                        pico_w_common/wifi.resource
Test Teardown                   Run Keywords  Test Teardown  AND  Remove Pico Files

*** Test Cases ***
Should Find A Network That Comes Later
    Start Probe With Network    later  secret123
    Run For                     4
    Log Should Contain          Wi-Fi: network not found, retrying
    Execute Command             sysbus.wifi AddAccessPoint "later" "secret123"
    Run For                     3.5
    Wifi Property Should Be     JoinedNetwork  later

Should Come Back After A Lost Link
    Start Probe With Network
    Bring The Network Up
    Execute Command             sysbus.wifi InRange false
    Run For                     3
    Log Should Contain          network not found
    Execute Command             sysbus.wifi InRange true
    Run For                     4
    Wifi Property Should Be     JoinedNetwork  lab
    # Without power-cycling the chip
    ${cycles}=                  Execute Command  sysbus.wifi PowerCycles
    Should Be Equal As Integers  ${cycles.strip()}  1

Should Power-Cycle A Hung Chip
    Start Probe With Network
    Bring The Network Up
    Execute Command             sysbus.wifi Hung true
    Run For                     8
    Log Should Contain          Wi-Fi: the chip stopped answering: power-cycling it (reset 1)
    Wifi Property Should Be     JoinedNetwork  lab
    # The probe itself was not restarted
    Resets Should Be            0

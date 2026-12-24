*** Comments ***
The probe on Wi-Fi: the released firmware with its real driver on the emulated CYW43439. There is no network behind it: the test itself
plays the DHCP server and one neighbour (net_peer.py).

*** Settings ***
Resource                        pico_w.resource
Library                         net_peer.py

*** Variables ***
${MAC}                          02:e6:05:00:00:01

*** Keywords ***
Start Probe With Network
    [Arguments]                 ${ssid}=lab  ${password}=secret123
    ${settings}=                Create Binary  b''
    @{secret}=                  Create List  --password  ${password}
    IF  '${password}' == ''     Set Test Variable  @{secret}  @{EMPTY}
    ${made}=                    Run Process  ${BUILD}/egs-make-settings  -o  ${settings}  --name  sim-1  --ssid  ${ssid}  @{secret}
    Should Be Equal As Integers  ${made.rc}  0  ${made.stderr}
    Start Pico                  ${BUILD}/egs-boot.elf  ${BUILD}/egs-probe.elf  ${settings}@0x1FF000  log_of=${BUILD}/egs-probe.elf
    ${capture}=                 Create Binary  b''
    Set Test Variable           ${CAPTURE}  ${capture}
    Execute Command             emulation SetGlobalAdvanceImmediately true
    Execute Command             sysbus.wifi MAC "${MAC}"
    Execute Command             sysbus.wifi CaptureTo @${CAPTURE}
    Execute Command             sysbus.wifi AddAccessPoint "lab" "secret123" -47
    Execute Command             sysbus.wifi AddAccessPoint "open"
    Create Network Interface Tester  sysbus.wifi

Answer DHCP
    ${message}=                 Last DHCP Message  ${CAPTURE}
    ${frame}=                   DHCP Answer  ${message}  10.3.0.100
    Send Frame  ${frame}
    RETURN                      ${message}

Bring The Network Up
    Run For                     2
    ${discover}=                Answer DHCP
    Should Be Equal As Integers  ${discover}[type]  1
    Run For                     0.1
    ${request}=                 Answer DHCP
    Should Be Equal As Integers  ${request}[type]  3
    Run For                     0.5
    Log Should Contain          Wi-Fi: up, IP 10.3.0.100/24
    RETURN                      ${discover}

Wifi Property Should Be
    [Arguments]                 ${property}  ${expected}
    ${value}=                   Execute Command  sysbus.wifi ${property}
    Should Be Equal             ${value.strip()}  ${expected}

*** Comments ***
The probe joins a Wi-Fi network, or not, and gets an address.

*** Settings ***
Resource                        pico_w_common/wifi.resource
Test Teardown                   Run Keywords  Test Teardown  AND  Remove Pico Files

*** Test Cases ***
Should Join And Ask For An Address Under Its Name
    Start Probe With Network
    ${discover}=                Bring The Network Up
    Should Be Equal             ${discover}[name]  sim-1
    Should Be Equal             ${discover}[mac]  ${MAC}
    Should Be Equal             ${discover}[source]  ${MAC}
    Should Be Equal             ${discover}[destination]  ff:ff:ff:ff:ff:ff
    # The LED is on the Wi-Fi chip: it is on when the probe has an address
    ${led}=                     Execute Command  sysbus.led State
    Should Be Equal             ${led.strip()}  True
    # A question from the network: the probe asks for our address first, then answers
    ${question}=                UDP Request  ${MAC}  10.3.0.100  4440  EGS?
    Send Frame  ${question}
    Run For                     0.1
    ${arp}=                     ARP Answer  ${CAPTURE}
    IF  '${arp}' != ''
        Send Frame  ${arp}
        Send Frame  ${question}
        Run For                 1.2
    END
    ${answers}=                 UDP Answers  ${CAPTURE}  4440
    Should Start With           ${answers}[0]  EGS1 name=sim-1
    Log Should Not Contain      ERROR  panicked
    Resets Should Be            0

Should Join An Open Network
    Start Probe With Network    open  ${EMPTY}
    Run For                     2
    Wifi Property Should Be     JoinedNetwork  open
    ${discover}=                Last DHCP Message  ${CAPTURE}
    Should Be Equal             ${discover}[name]  sim-1

Should Notice A Wrong Password
    Start Probe With Network    lab  not-the-password
    Run For                     3
    Log Should Contain          Wi-Fi: join refused  power-cycling the chip before the next join
    Wifi Property Should Be     JoinedNetwork  ${EMPTY}
    ${sent}=                    Execute Command  sysbus.wifi FramesSent
    Should Be Equal As Integers  ${sent.strip()}  0

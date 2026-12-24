*** Comments ***
The Wi-Fi coprocessor's sockets, call by call, with real peers on 127.0.0.1. No firmware: rtl8720_common/erpc.py.
errno: 9 no such socket, 11 would block, 98 port in use, 104 reset, 107 not connected.

*** Settings ***
Library                         ${CURDIR}/rtl8720_common/erpc.py
Test Teardown                   Close Peers And Test Teardown

*** Variables ***
${MODELS}                       ${CURDIR}/../../platforms/cpus/atsamd5x
${RADIO}                        sysbus.sercom0.rtl8720

*** Keywords ***
Close Peers And Test Teardown
    Close All Peers
    Renode Test Teardown

Create Machine
    ${platform}=                Catenate  SEPARATOR=${\n}
    ...  """
    ...  sercom0: UART.SAMD5_SERCOM_USART @ sysbus 0x40003000
    ...  ${SPACE*4}preinit:
    ...  ${SPACE*8}include '${MODELS}/SAMD5_SERCOM_USART.cs'
    ...  rtl8720: Wireless.RTL8720_ERPC @ sercom0
    ...  ${SPACE*4}preinit:
    ...  ${SPACE*8}include '${MODELS}/RTL8720_ERPC.cs'
    ...  """
    Execute Command             mach create
    Execute Command             machine LoadPlatformDescriptionFromString ${platform}
    # TXEN | RXEN; fractional baud rate, internal clock, ENABLE
    Execute Command             sysbus WriteDoubleWord 0x40003004 0x00030000
    Execute Command             sysbus WriteDoubleWord 0x40003000 0x40102006
    Execute Command             ${RADIO} OnGPIO 0 true

Create Joined Machine
    Create Machine
    ${status}=                  Join
    Should Be Equal As Integers  ${status}  0
    # a free port of this machine: tests run in parallel
    Execute Command             ${RADIO} MapListenPort 4000 0

Failure Should Be
    [Arguments]                 ${result}  ${errno}
    Should Be Equal As Integers  ${result}  -1
    ${error}=                   Errno
    Should Be Equal As Integers  ${error}  ${errno}

*** Test Cases ***
Should Accept And Serve A Connection
    Create Joined Machine
    ${listener}=                Listen On  4000
    ${port}=                    Host Port  4000
    ${none}=                    Accept  ${listener}
    Failure Should Be           ${none}  11
    ${peer}=                    Connect Peer  ${port}
    ${s}=                       Accept  ${listener}
    Should Be True              ${s} >= 0 and ${s} != ${listener}
    Set Non Blocking            ${s}
    ${nothing}=                 Receive  ${s}
    Failure Should Be           ${nothing}  11
    Peer Sends                  ${peer}  hello
    ${available}=               Available  ${s}
    Should Be Equal As Integers  ${available}  5
    ${data}=                    Receive  ${s}  3
    Should Be Equal             ${data}  ${{b"hel"}}
    ${data}=                    Receive  ${s}
    Should Be Equal             ${data}  ${{b"lo"}}
    ${sent}=                    Send  ${s}  back
    Should Be Equal As Integers  ${sent}  4
    ${text}=                    Peer Receives  ${peer}
    Should Be Equal             ${text}  back
    Close Peer                  ${peer}
    ${end}=                     Receive  ${s}
    Should Be Equal As Integers  ${end}  0
    Close Socket                ${s}
    ${closed}=                  Receive  ${s}
    Failure Should Be           ${closed}  9

Should Serve Several Connections And Know Who They Are
    Create Joined Machine
    ${listener}=                Listen On  4000
    ${port}=                    Host Port  4000
    ${one}=                     Connect Peer  ${port}
    ${two}=                     Connect Peer  ${port}  source=127.0.0.23
    ${s1}=                      Accept  ${listener}
    ${s2}=                      Accept  ${listener}
    ${port1}=                   Peer Port  ${one}
    ${port2}=                   Peer Port  ${two}
    ${name}=                    Peer Name  ${s1}
    Should Be Equal             ${name}  ${{("192.168.77.1:" + str($port1), 0)}}
    ${name}=                    Peer Name  ${s2}
    Should Be Equal             ${name}  ${{("192.168.77.23:" + str($port2), 0)}}
    ${name}=                    Socket Name  ${s2}
    Should Be Equal             ${name}  ${{("192.168.77.2:4000", 0)}}
    Send                        ${s2}  for two
    Send                        ${s1}  for one
    ${text}=                    Peer Receives  ${one}
    Should Be Equal             ${text}  for one
    ${text}=                    Peer Receives  ${two}
    Should Be Equal             ${text}  for two
    ${unconnected}=             Peer Name  ${listener}
    Failure Should Be           ${unconnected}[1]  107

A Blocking Accept Should Keep Other Calls Waiting
    Create Joined Machine
    ${listener}=                Listen On  4000  blocking=True
    ${port}=                    Host Port  4000
    Request Accept              ${listener}
    Send Request                1  1
    Execute Command             emulation RunFor "0.5"
    ${reply}=                   Read Reply
    Should Be Equal             ${reply}  ${None}
    ${peer}=                    Connect Peer  ${port}
    Execute Command             emulation RunFor "0.01"
    ${reply}=                   Read Reply
    # the listening socket is 0
    Should Be Equal             ${reply}  ${{b"\x10\0\0\0\x01\0\0\0"}}
    ${version}=                 Read Reply
    Should Be Equal             ${version}  ${{b"\x05\0\0\x002.1.3"}}

A Blocking Receive Should Wait As Long As It Is Told
    Create Joined Machine
    ${listener}=                Listen On  4000
    ${port}=                    Host Port  4000
    ${peer}=                    Connect Peer  ${port}
    # it does not inherit that the listening socket is non-blocking
    ${s}=                       Accept  ${listener}
    Request Receive             ${s}  timeout=100
    Execute Command             emulation RunFor "0.09"
    ${reply}=                   Read Reply
    Should Be Equal             ${reply}  ${None}
    Execute Command             emulation RunFor "0.02"
    ${reply}=                   Read Reply
    Should Be Equal             ${reply}  ${{bytes(4) + b"\xff\xff\xff\xff"}}
    Request Receive             ${s}
    Execute Command             emulation RunFor "0.5"
    Peer Sends                  ${peer}  late
    Execute Command             emulation RunFor "0.01"
    ${reply}=                   Read Reply
    Should Be Equal             ${reply}  ${{b"\x04\0\0\0late\x04\0\0\0"}}

Should End Connections In Both Ways
    Create Joined Machine
    ${listener}=                Listen On  4000
    ${port}=                    Host Port  4000
    ${peer}=                    Connect Peer  ${port}
    ${s}=                       Accept  ${listener}
    Shut Down                   ${s}
    ${text}=                    Peer Receives  ${peer}
    Should Be Empty             ${text}
    # the other direction is still open
    Peer Sends                  ${peer}  more
    ${data}=                    Receive  ${s}
    Should Be Equal             ${data}  ${{b"more"}}
    ${peer}=                    Connect Peer  ${port}
    ${s}=                       Accept  ${listener}
    Execute Command             ${RADIO} ResetConnections
    ${lost}=                    Receive  ${s}
    Failure Should Be           ${lost}  104
    ${text}=                    Peer Receives  ${peer}
    Should Be Equal             ${text}  reset
    # and the next one is served
    ${peer}=                    Connect Peer  ${port}
    ${s2}=                      Accept  ${listener}
    Should Be True              ${s2} >= 0
    Execute Command             ${RADIO} DropConnection
    ${lost}=                    Receive  ${s2}
    Failure Should Be           ${lost}  9

Should Take A Network Interface Only In A Container
    # Else the firmware would be in this computer's network. Where it works: embedded_gdb_server, scripts/check-sim.py --probes wio
    Create Machine
    FOR  ${interface}  IN  eth0  lo  nothing
        Run Keyword And Expect Error  *Only in a container*  Execute Command  ${RADIO} UseInterface "${interface}" "/bin/false"
    END

Should Stay On The Loopback Interface
    Create Joined Machine
    Run Keyword And Expect Error  *loopback*  Execute Command  ${RADIO} ListenAddress "0.0.0.0"
    Run Keyword And Expect Error  *loopback*  Execute Command  ${RADIO} ListenAddress "192.168.1.187"
    # two machines with the same port
    ${listener}=                Listen On  4000
    ${port}=                    Host Port  4000
    ${same}=                    Open Socket
    Execute Command             ${RADIO} MapListenPort 4001 ${port}
    ${status}=                  Bind  ${same}  4001
    Failure Should Be           ${status}  98
    Execute Command             ${RADIO} ListenAddress "127.0.0.5"
    Listen On                   4001
    ${peer}=                    Connect Peer  ${port}  address=127.0.0.5

Should Pass On Keep Alive
    Create Joined Machine
    ${listener}=                Listen On  4000
    ${port}=                    Host Port  4000
    ${peer}=                    Connect Peer  ${port}
    ${s}=                       Accept  ${listener}
    ${timer}=                   Keep Alive Timer  ${port}
    Should Be Equal             ${timer}  ${None}
    # TCP_KEEPIDLE, TCP_KEEPINTVL, TCP_KEEPCNT, SO_KEEPALIVE
    Set Option                  ${s}  ${6}  ${3}  ${20}
    Set Option                  ${s}  ${6}  ${4}  ${5}
    Set Option                  ${s}  ${6}  ${5}  ${3}
    Set Option                  ${s}  ${0xFFF}  ${8}  ${1}
    ${timer}=                   Keep Alive Timer  ${port}
    Should Be Equal             ${timer}[0]  keepalive
    Should Match Regexp         ${timer}[1]  ^(19|20)

Should Answer Datagrams From Strangers
    Create Joined Machine
    ${s}=                       Open Socket  udp
    Bind                        ${s}  4000
    ${port}=                    Host Port  4000
    ${peer}=                    Udp Peer  127.0.0.9
    Peer Sends                  ${peer}  who?  ${port}
    ${data}=                    Receive From  ${s}
    ${from}=                    Peer Port  ${peer}
    Should Be Equal             ${data}  ${{(b"who?", "192.168.77.9", int($from))}}
    Send To                     ${s}  me  192.168.77.9  ${from}
    ${text}=                    Peer Receives  ${peer}
    Should Be Equal             ${text}  me

Should Know Signal Strength, Host Name And Why It Did Not Join
    Create Machine
    ${strength}=                Signal Strength
    Should Be Equal             ${strength}  ${{(0, -1)}}
    ${status}=                  Join  password=wrong
    Should Be Equal As Integers  ${status}  -1
    ${reason}=                  Last Error
    Should Be Equal As Integers  ${reason}  3
    Join
    ${strength}=                Signal Strength
    Should Be Equal             ${strength}  ${{(-48, 0)}}
    Set Host Name               bench-3
    ${name}=                    Get Host Name
    Should Be Equal             ${name}  bench-3
    ${name}=                    Execute Command  ${RADIO} HostName
    Should Be Equal             ${name.strip()}  bench-3

Should Fail On Request
    Create Machine
    Execute Command             ${RADIO} DamageReplies 1
    ${reply}=                   Call  1  1
    Should Be Equal             ${reply}  damaged
    ${version}=                 Version
    Should Be Equal             ${version}  2.1.3
    Execute Command             ${RADIO} Hung true
    Send Request                1  1
    Execute Command             emulation RunFor "1"
    ${reply}=                   Read Reply
    Should Be Equal             ${reply}  ${None}
    # CHIP_EN
    Execute Command             ${RADIO} OnGPIO 0 false
    Execute Command             ${RADIO} OnGPIO 0 true
    ${version}=                 Version
    Should Be Equal             ${version}  2.1.3
    # a request that arrives damaged gets no answer, and the next one does
    Send Request                1  1  damaged=True
    Execute Command             emulation RunFor "0.1"
    ${reply}=                   Read Reply
    Should Be Equal             ${reply}  ${None}
    ${version}=                 Version
    Should Be Equal             ${version}  2.1.3

Should Take The Time It Is Given
    Create Machine
    Execute Command             ${RADIO} ReplyTime 400
    Execute Command             ${RADIO} ReplyTimePerByte 2000
    # 400 us, and 21 bytes of 2 us
    Send Request                1  1
    Execute Command             emulation RunFor "0.00044"
    ${reply}=                   Read Reply
    Should Be Equal             ${reply}  ${None}
    Execute Command             emulation RunFor "0.000005"
    ${reply}=                   Read Reply
    Should Not Be Equal         ${reply}  ${None}

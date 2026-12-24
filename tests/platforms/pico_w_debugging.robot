*** Comments ***
What a firmware developer uses: GDB on both cores, and tools/pico_w/run.sh. Needs gdb-multiarch.

*** Settings ***
Resource                        pico_w_common/pico_w.resource
Test Teardown                   Run Keywords  Test Teardown  AND  Terminate All Processes  AND  Remove Pico Files

*** Variables ***
${PROBE}                        ${BUILD}/egs-probe.elf
${RUN}                          ${TOOLS}/run.sh

*** Keywords ***
Run GDB
    [Arguments]                 ${port}  @{commands}
    @{arguments}=               Create List
    FOR  ${command}  IN  @{commands}
        Append To List          ${arguments}  -ex  ${command}
    END
    ${gdb}=                     Run Process  gdb-multiarch  -q  -batch  -ex  set pagination off  -ex  target remote 127.0.0.1:${port}
    ...                         @{arguments}  ${PROBE}  timeout=30s  stderr=DEVNULL
    RETURN                      ${gdb.stdout}

*** Settings ***
Library                         Collections

*** Test Cases ***
GDB Should Stop Both Cores
    Start Pico                  ${BUILD}/egs-boot.elf  ${PROBE}  log_of=${PROBE}
    ${port}=                    Evaluate  random.randint(20000, 30000)  random
    Execute Command             machine StartLocalGdbServer ${port} true
    # Only this computer can connect
    ${listening}=               Run Process  ss -ltnH 'sport \= :${port}'  shell=True
    Should Match Regexp         ${listening.stdout}  ^LISTEN\\s+\\S+\\s+\\S+\\s+127\\.0\\.0\\.1:${port}\\s
    Should Not Contain          ${listening.stdout}  \n
    ${gdb}=                     Run GDB  ${port}  print/x $pc  hbreak embassy_rp::init  hbreak egs_probe::autobaud::time_edges
    ...                         continue  info threads  delete 1  continue  info threads  detach
    # From the reset vector in the boot ROM
    Should Match Regexp         ${gdb}  \\$1 = 0xe[ab]
    Should Contain              ${gdb}  "pico_w.cpu0" hit Breakpoint 1, embassy_rp::init
    Should Contain              ${gdb}  "pico_w.cpu1" hit Breakpoint 2, egs_probe::autobaud::time_edges
    # And once more
    ${gdb}=                     Run GDB  ${port}  info threads  detach
    Should Contain              ${gdb}  pico_w.cpu1

Runner Should Show The Log And Keep The Flash
    ${id}=                      Generate Random String  8  [LOWER]
    Set Test Variable           ${FLASH}  ${TEMPDIR}/pico_w_run_${id}.bin
    Set Test Variable           ${RTT}  ${EMPTY}
    ${run}=                     Run Process  ${RUN}  --for  0.2  --serial  E6600000000000AB  --flash  ${FLASH}  ${PROBE}  timeout=40s
    Should Be Equal As Integers  ${run.rc}  0  ${run.stderr}
    Should Contain              ${run.stdout}  serial E6600000000000AB
    Should Contain              ${run.stdout}  DAP engine ready
    File Should Exist           ${FLASH}

Runner Should Stop At An Error
    Set Test Variable           ${FLASH}  ${EMPTY}
    Set Test Variable           ${RTT}  ${EMPTY}
    ${run}=                     Run Process  ${RUN}  -e  sysbus.nothing Here  ${PROBE}  timeout=40s
    Should Be Equal As Integers  ${run.rc}  1
    Should Contain              ${run.stderr}  No such command or device: sysbus.nothing

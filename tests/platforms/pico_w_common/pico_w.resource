*** Comments ***
Shared by the pico_w_*.robot suites. They need tools/pico_w/fetch_bootrom.sh and tools/pico_w/build_firmware.sh to have been run.

*** Settings ***
Library                         Process
Library                         OperatingSystem
Library                         String

*** Variables ***
${BUILD}                        ${CURDIR}/../../../output/pico_w
${TOOLS}                        ${CURDIR}/../../../tools/pico_w

*** Keywords ***
# Files: what goes into the flash, see make_flash.py. The first one's log is read, unless ${log_of} names another ELF.
Start Pico
    [Arguments]                 @{files}  ${log_of}=${EMPTY}
    ${id}=                      Generate Random String  8  [LOWER]
    Set Test Variable           ${FLASH}  ${TEMPDIR}/pico_w_${id}.bin
    Set Test Variable           ${RTT}  ${TEMPDIR}/pico_w_${id}.rtt
    Set Test Variable           ${LOG_ELF}  ${{$log_of or $files[0]}}
    ${made}=                    Run Process  python3  ${TOOLS}/make_flash.py  -o  ${FLASH}  @{files}
    Should Be Equal As Integers  ${made.rc}  0  ${made.stderr}
    Execute Command             $flash=@${FLASH}
    Execute Command             $rttlog=@${RTT}
    Execute Command             $bootrom=@${BUILD}/bootrom.bin
    Execute Command             include @scripts/single-node/pico_w.resc
    Execute Command             sysbus LoadSymbolsFrom @${LOG_ELF}

Remove Pico Files
    Run Keyword And Ignore Error  Remove Files  ${FLASH}  ${RTT}
    ${parts}=                   Get Variable Value  ${PARTS}  ${{[]}}
    Remove Files                @{parts}

# The firmware's log so far, decoded
Read Log
    ${decoded}=                 Run Process  defmt-print -e "${LOG_ELF}" < "${RTT}"  shell=True
    RETURN                      ${decoded.stdout}

Log Should Contain
    [Arguments]                 @{lines}
    ${log}=                     Read Log
    FOR  ${line}  IN  @{lines}
        Should Contain          ${log}  ${line}
    END

Log Should Not Contain
    [Arguments]                 @{lines}
    ${log}=                     Read Log
    FOR  ${line}  IN  @{lines}
        Should Not Contain      ${log}  ${line}
    END

Run For
    [Arguments]                 ${seconds}
    Execute Command             emulation RunFor "${seconds}"

# A file in the flash of the next Start Pico: contents as Python bytes, for example b'\\xF0'
Create Binary
    [Arguments]                 ${contents}
    ${id}=                      Generate Random String  8  [LOWER]
    ${path}=                    Set Variable  ${TEMPDIR}/pico_w_part_${id}.bin
    Create Binary File          ${path}  ${{${contents}}}
    ${parts}=                   Get Variable Value  ${PARTS}  ${{[]}}
    Set Test Variable           ${PARTS}  ${{$parts + [$path]}}
    RETURN                      ${path}

Resets Should Be
    [Arguments]                 ${expected}
    ${resets}=                  Execute Command  sysbus.watchdog Resets
    Should Be Equal As Integers  ${resets}  ${expected}

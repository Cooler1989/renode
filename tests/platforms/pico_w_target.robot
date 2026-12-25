*** Comments ***
An emulated SAMD51 as the probe's target, seen by the example ex02 through SWD at the pins. The debugger's side, with probe-rs and GDB,
is tested by tools/pico_w/lab.sh (target, target_gdb).

*** Settings ***
Resource                        pico_w_common/pico_w.resource
Test Teardown                   Run Keywords  Test Teardown  AND  Remove Pico Files

*** Keywords ***
Start With Target
    [Arguments]                 ${program}=${EMPTY}
    Execute Command             $board=@platforms/boards/pico_w_wio_target.repl
    Start Pico                  ${BUILD}/ex02.elf
    Execute Command             include @scripts/single-node/pico_w_wio_target.resc
    IF  '${program}' != ''
        Execute Command         mach set "target"
        Execute Command         sysbus LoadELF @${program}
        Execute Command         mach set "pico_w"
        # Its program was put there after the connection
        Execute Command         sysbus.target Connect "target"
    END
    Execute Command             emulation SetGlobalAdvanceImmediately true

Target Counter
    ${nm}=                      Run Process  arm-none-eabi-nm ${BUILD}/target.elf | grep -E ' counter$' | cut -c1-8  shell=True
    Execute Command             mach set "target"
    ${value}=                   Execute Command  sysbus ReadDoubleWord 0x${nm.stdout}
    Execute Command             mach set "pico_w"
    ${value}=                   Convert To Integer  ${value.strip()}
    RETURN                      ${value}

*** Test Cases ***
Should Identify An Erased Chip
    Start With Target
    Run For                     0.041
    Log Should Contain          DPIDR \ \ \ = 0x2ba01477  CPUID \ \ \ = 0x410fc241 \ Cortex-M4 r0p1  DSU DID \ = 0x60060301 \ SAMD51
    Log Should Contain          (S_RESET_ST true)  nRESET: OK

Should Halt And Reset A Running Program
    Start With Target           ${BUILD}/target.elf
    Run For                     0.02
    ${before}=                  Target Counter
    Should Be True              ${before} > 0
    # ex02 resets the target with nRESET at first, five times in 0.2 s, and halts it for each part of its stress test
    Run For                     0.22
    ${halted}=                  Execute Command  sysbus.target IsHalted
    Should Be Equal             ${halted.strip()}  True
    ${counter}=                 Target Counter
    Run For                     0.03
    ${later}=                   Target Counter
    Should Be Equal As Integers  ${counter}  ${later}
    Log Should Contain          nRESET: OK

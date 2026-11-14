*** Variables ***
${SOURCE}                       ${CURDIR}/../../platforms/cpus/atsamd5x/SAMD5_NVMCTRL.cs

${CTRLA}                        0x41004000
${CTRLB}                        0x41004004
${PARAM}                        0x41004008
${INTENCLR}                     0x4100400C
${INTENSET}                     0x4100400E
${INTFLAG}                      0x41004010
${STATUS}                       0x41004012
${ADDR}                         0x41004014
${RUNLOCK}                      0x41004018
${PBLDATA0}                     0x4100401C
${PBLDATA1}                     0x41004020
${ECCERR}                       0x41004024
${DBGCTRL}                      0x41004028
${SEECFG}                       0x4100402A
${SEESTAT}                      0x4100402C

# CTRLB values: command in bits 6:0 and the execution key 0xA5 in bits 15:8
${EP}                           0xA500
${EB}                           0xA501
${RESERVED}                     0xA502
${WP}                           0xA503
${WQW}                          0xA504
${SWRST}                        0xA510
${LR}                           0xA511
${UR}                           0xA512
${SPRM}                         0xA513
${PBC}                          0xA515
${SSB}                          0xA516
${BKSWRST}                      0xA517
${CELCK}                        0xA518
${CEULCK}                       0xA519
${SBPDIS}                       0xA51A
${CBPDIS}                       0xA51B
${ASEES0}                       0xA530
${INVALID}                      0xA57F
${PBC_WITHOUT_KEY}              0x0015

*** Keywords ***
Create Machine
    [Arguments]                 ${boot_protection}=15  ${region_locks}=0xFFFFFFFF
    ${platform}=                Catenate  SEPARATOR=${\n}
    ...  """
    ...  flash: Memory.ArrayMemory @ sysbus 0x70000000
    ...  ${SPACE*4}size: 0x80000
    ...  ${SPACE*4}initialValue: 0xFF
    ...  gpio: GPIOPort.SAMD21_GPIO @ sysbus 0x70100000
    ...  led: Miscellaneous.LED @ gpio 0
    ...  nvmctrl: MTD.SAMD5_NVMCTRL @ sysbus 0x41004000
    ...  ${SPACE*4}flash: flash
    ...  ${SPACE*4}bootProtection: ${boot_protection}
    ...  ${SPACE*4}regionLocks: ${region_locks}
    ...  ${SPACE*4}IRQ -> led@0
    ...  ${SPACE*4}preinit:
    ...  ${SPACE*8}include '${SOURCE}'
    ...  flashArray: MTD.SAMD5_FlashArray @ sysbus 0x0
    ...  ${SPACE*4}controller: nvmctrl
    ...  """
    Execute Command             mach create
    Execute Command             machine LoadPlatformDescriptionFromString ${platform}

Register Should Be
    [Arguments]                 ${width}  ${address}  ${expected}
    ${value}=                   Execute Command  sysbus Read${width} ${address}
    Should Be Equal As Integers  ${value}  ${expected}

Set Register
    [Arguments]                 ${width}  ${address}  ${value}
    Execute Command             sysbus Write${width} ${address} ${value}

Issue Command
    [Arguments]                 ${command}
    Set Register                Word  ${CTRLB}  ${command}

Clear Interrupt Flags
    Set Register                Word  ${INTFLAG}  0xFFFF

Interrupt Flags Should Be
    [Arguments]                 ${expected}
    Register Should Be          Word  ${INTFLAG}  ${expected}

Status Should Be
    [Arguments]                 ${expected}
    Register Should Be          Word  ${STATUS}  ${expected}

Set Address
    [Arguments]                 ${address}
    Set Register                DoubleWord  ${ADDR}  ${address}

# A CPU write to the flash address range; it only reaches the page buffer
Write Buffer Word
    [Arguments]                 ${address}  ${value}
    Set Register                DoubleWord  ${address}  ${value}

Write Buffer Pattern
    [Arguments]                 ${base}  ${pattern}  ${count}
    FOR  ${i}  IN RANGE  ${count}
        ${address}=             Evaluate  hex(${base} + 4 * ${i})
        ${value}=               Evaluate  hex(${pattern} + ${i})
        Write Buffer Word       ${address}  ${value}
    END

Flash Should Contain
    [Arguments]                 ${address}  ${expected}
    Register Should Be          DoubleWord  ${address}  ${expected}

# Writes the flash cells directly through the backing store (mapped away from the flash array), bypassing the controller
Preload Flash
    [Arguments]                 ${address}  ${value}
    Execute Command             flash WriteDoubleWord ${address} ${value}

LED Should Be
    [Arguments]                 ${expected}
    ${state}=                   Execute Command  gpio.led State
    Should Contain              ${state}  ${expected}

*** Test Cases ***
Should Report Geometry In PARAM
    Create Machine
    Register Should Be          DoubleWord  ${PARAM}  0x00060400
    ${param}=                   Execute Command  sysbus ReadDoubleWord ${PARAM}
    ${param}=                   Evaluate  int("""${param}""".strip(), 0)
    ${pages}=                   Evaluate  ${param} & 0xFFFF
    ${page_size_code}=          Evaluate  (${param} >> 16) & 0x7
    ${smart_eeprom}=            Evaluate  (${param} >> 31) & 0x1
    Should Be Equal As Integers  ${pages}  1024
    Should Be Equal As Integers  ${page_size_code}  6
    Should Be Equal As Integers  ${smart_eeprom}  0

Should Start With Erased Flash
    Create Machine
    Flash Should Contain        0x0  0xFFFFFFFF
    Flash Should Contain        0x7FFFC  0xFFFFFFFF
    Register Should Be          Word  0x7FFFE  0xFFFF
    Register Should Be          Byte  0x40000  0xFF

Should Have Datasheet Reset Values
    Create Machine
    Register Should Be          Word  ${CTRLA}  0x0004
    Register Should Be          Word  ${CTRLB}  0x0000
    Register Should Be          Word  ${INTENCLR}  0x0000
    Register Should Be          Word  ${INTENSET}  0x0000
    Register Should Be          Word  ${INTFLAG}  0x0000
    # READY, AFIRST and BOOTPROT = 0xF (no bootloader protection)
    Status Should Be            0x0F11
    Register Should Be          DoubleWord  ${INTFLAG}  0x0F110000
    Register Should Be          DoubleWord  ${ADDR}  0x00000000
    Register Should Be          DoubleWord  ${RUNLOCK}  0xFFFFFFFF
    Register Should Be          DoubleWord  ${PBLDATA0}  0xFFFFFFFF
    Register Should Be          DoubleWord  ${PBLDATA1}  0xFFFFFFFF
    Register Should Be          DoubleWord  ${ECCERR}  0x00000000
    Register Should Be          Byte  ${DBGCTRL}  0x00
    Register Should Be          Byte  ${SEECFG}  0x00
    # SmartEEPROM is disabled
    Register Should Be          DoubleWord  ${SEESTAT}  0x00000000

Should Mask Writable Register Bits
    Create Machine
    Set Register                Word  ${CTRLA}  0xFFFF
    Register Should Be          Word  ${CTRLA}  0xFFFC
    Set Register                DoubleWord  ${ADDR}  0xFFFFFFFF
    Register Should Be          DoubleWord  ${ADDR}  0x00FFFFFF
    Set Register                Byte  ${DBGCTRL}  0xFF
    Register Should Be          Byte  ${DBGCTRL}  0x03
    Set Register                DoubleWord  ${PARAM}  0x0
    Register Should Be          DoubleWord  ${PARAM}  0x00060400
    Set Register                DoubleWord  ${SEESTAT}  0xFFFFFFFF
    Register Should Be          DoubleWord  ${SEESTAT}  0x00000000

Should Validate Command Key
    Create Machine
    Write Buffer Word           0x0  0x12345678
    # LOAD is set by the write to the page buffer
    Status Should Be            0x0F15

    Issue Command               ${PBC_WITHOUT_KEY}
    Interrupt Flags Should Be   0x4
    Status Should Be            0x0F15

    Issue Command               0xA415
    Interrupt Flags Should Be   0x4
    Status Should Be            0x0F15

    Clear Interrupt Flags
    Interrupt Flags Should Be   0x0
    Issue Command               ${PBC}
    Interrupt Flags Should Be   0x1
    Status Should Be            0x0F11

Should Set And Clear READY And DONE
    Create Machine
    Status Should Be            0x0F11
    Issue Command               ${PBC}
    Status Should Be            0x0F11
    Interrupt Flags Should Be   0x1

    # writing zeros or other bits does not clear DONE
    Set Register                Word  ${INTFLAG}  0x0000
    Interrupt Flags Should Be   0x1
    Set Register                Word  ${INTFLAG}  0x0006
    Interrupt Flags Should Be   0x1
    Set Register                Byte  ${INTFLAG}  0x01
    Interrupt Flags Should Be   0x0

    Issue Command               ${PBC}
    Set Register                DoubleWord  ${INTFLAG}  0x0001
    Interrupt Flags Should Be   0x0

Should Report Address Errors
    Create Machine
    Create Log Tester           1
    Preload Flash               0x2000  0x11223344

    # DONE | ADDRE for an address beyond the 512 KiB main address space
    Set Address                 0x80000
    Issue Command               ${EB}
    Interrupt Flags Should Be   0x3

    # commands needing an address are discarded while ADDRE is set (PROGE)
    Set Address                 0x2000
    Issue Command               ${EB}
    Interrupt Flags Should Be   0x7
    Flash Should Contain        0x2000  0x11223344

    Clear Interrupt Flags
    Issue Command               ${EB}
    Interrupt Flags Should Be   0x1
    Flash Should Contain        0x2000  0xFFFFFFFF

    # the auxiliary space is valid on hardware but not modelled
    Clear Interrupt Flags
    Set Address                 0x804000
    Issue Command               ${EB}
    Interrupt Flags Should Be   0x5
    Wait For Log Entry          auxiliary space address 0x804000 is not supported  level=Warning  timeout=0

    Clear Interrupt Flags
    Set Address                 0x900000
    Issue Command               ${WQW}
    Interrupt Flags Should Be   0x3

Should Reject Unsupported Commands Explicitly
    Create Machine
    Create Log Tester           1

    # PROGE | DONE for each command
    FOR  ${command}  IN  ${EP}  ${SPRM}  ${SSB}  ${BKSWRST}  ${CELCK}  ${CEULCK}  ${ASEES0}  ${RESERVED}  ${INVALID}
        Clear Interrupt Flags
        Issue Command           ${command}
        Interrupt Flags Should Be  0x5
    END

    Wait For Log Entry          Command SetPowerReductionMode (0x13) is not supported by this model  level=Warning  timeout=0
    Wait For Log Entry          Command ActivateSmartEepromSector0 (0x30) is not supported by this model  level=Warning  timeout=0
    Wait For Log Entry          Invalid command 0x7F  level=Warning  timeout=0

Should Enforce Region Locks
    Create Machine
    Preload Flash               0x5000  0x0

    # regions are 16 KiB: 0x4000 - 0x7FFF is region 1
    Set Address                 0x4000
    Issue Command               ${LR}
    Register Should Be          DoubleWord  ${RUNLOCK}  0xFFFFFFFD

    Clear Interrupt Flags
    Set Address                 0x5000
    Issue Command               ${EB}
    # DONE | PROGE | LOCKE
    Interrupt Flags Should Be   0xD
    Flash Should Contain        0x5000  0x0

    Clear Interrupt Flags
    Write Buffer Word           0x5010  0x1
    Issue Command               ${WQW}
    Interrupt Flags Should Be   0xD
    Flash Should Contain        0x5010  0xFFFFFFFF

    Clear Interrupt Flags
    Set Address                 0x2000
    Issue Command               ${EB}
    Interrupt Flags Should Be   0x1

    Clear Interrupt Flags
    Set Address                 0x7FFF
    Issue Command               ${UR}
    Register Should Be          DoubleWord  ${RUNLOCK}  0xFFFFFFFF

    Clear Interrupt Flags
    Set Address                 0x5000
    Issue Command               ${EB}
    Interrupt Flags Should Be   0x1
    Flash Should Contain        0x5000  0xFFFFFFFF

    Clear Interrupt Flags
    Set Address                 0x7C000
    Issue Command               ${LR}
    Register Should Be          DoubleWord  ${RUNLOCK}  0x7FFFFFFF

Should Load Region Locks From Fuses And Restore Them On Reset Command
    Create Machine              region_locks=0xFFFFFFFE
    Register Should Be          DoubleWord  ${RUNLOCK}  0xFFFFFFFE
    Preload Flash               0x100  0x0
    Set Address                 0x100
    Issue Command               ${EB}
    Interrupt Flags Should Be   0xD
    Flash Should Contain        0x100  0x0

    Clear Interrupt Flags
    Set Address                 0x0
    Issue Command               ${UR}
    Register Should Be          DoubleWord  ${RUNLOCK}  0xFFFFFFFF
    Issue Command               ${SWRST}
    Register Should Be          DoubleWord  ${RUNLOCK}  0xFFFFFFFE

Should Enforce Bootloader Protection
    # (15 - BOOTPROT) * 8 KiB = the first 8 KiB
    Create Machine              boot_protection=14
    Status Should Be            0x0E11
    Preload Flash               0x1000  0x0

    Set Address                 0x1000
    Issue Command               ${EB}
    Interrupt Flags Should Be   0xD
    Flash Should Contain        0x1000  0x0

    Clear Interrupt Flags
    Set Address                 0x2000
    Issue Command               ${EB}
    Interrupt Flags Should Be   0x1

    # SBPDIS lifts the protection until CBPDIS
    Clear Interrupt Flags
    Issue Command               ${SBPDIS}
    Status Should Be            0x0E31
    Clear Interrupt Flags
    Set Address                 0x1000
    Issue Command               ${EB}
    Interrupt Flags Should Be   0x1
    Flash Should Contain        0x1000  0xFFFFFFFF

    Clear Interrupt Flags
    Issue Command               ${CBPDIS}
    Status Should Be            0x0E11
    Clear Interrupt Flags
    Write Buffer Word           0x0  0x0
    Issue Command               ${WQW}
    Interrupt Flags Should Be   0xD
    Flash Should Contain        0x0  0xFFFFFFFF

Should Clear Page Buffer
    Create Machine
    Write Buffer Word           0x20  0xDEADBEEF
    Write Buffer Word           0x24  0x01234567
    Status Should Be            0x0F15
    # ADDR follows the last write to the page buffer
    Register Should Be          DoubleWord  ${ADDR}  0x24
    Register Should Be          DoubleWord  ${PBLDATA0}  0xDEADBEEF
    Register Should Be          DoubleWord  ${PBLDATA1}  0x01234567
    Flash Should Contain        0x20  0xFFFFFFFF
    Flash Should Contain        0x24  0xFFFFFFFF

    Issue Command               ${PBC}
    Status Should Be            0x0F11
    Register Should Be          DoubleWord  ${PBLDATA0}  0xFFFFFFFF
    Register Should Be          DoubleWord  ${PBLDATA1}  0xFFFFFFFF
    Issue Command               ${WQW}
    Flash Should Contain        0x20  0xFFFFFFFF
    Flash Should Contain        0x24  0xFFFFFFFF

Should Preserve Unwritten Bytes Of A Partial Quadword
    Create Machine
    Preload Flash               0x104  0x12345678
    Write Buffer Word           0x100  0xAAAA5555
    Write Buffer Word           0x108  0x0F0F0F0F
    Flash Should Contain        0x100  0xFFFFFFFF

    Issue Command               ${WQW}
    Interrupt Flags Should Be   0x1
    Flash Should Contain        0x100  0xAAAA5555
    Flash Should Contain        0x104  0x12345678
    Flash Should Contain        0x108  0x0F0F0F0F
    Flash Should Contain        0x10C  0xFFFFFFFF
    Flash Should Contain        0xFC   0xFFFFFFFF
    Flash Should Contain        0x110  0xFFFFFFFF
    Status Should Be            0x0F11

Should Program Only The Addressed Quadword And Clear The Buffer
    Create Machine
    Write Buffer Pattern        0x200  0xA0000000  8
    Register Should Be          DoubleWord  ${ADDR}  0x21C

    Issue Command               ${WQW}
    Flash Should Contain        0x210  0xA0000004
    Flash Should Contain        0x21C  0xA0000007
    Flash Should Contain        0x200  0xFFFFFFFF

    # the page buffer is cleared by every write command
    Set Address                 0x200
    Issue Command               ${WQW}
    Flash Should Contain        0x200  0xFFFFFFFF

    Write Buffer Pattern        0x200  0xB0000000  4
    Issue Command               ${WQW}
    Flash Should Contain        0x200  0xB0000000
    Flash Should Contain        0x20C  0xB0000003
    Flash Should Contain        0x210  0xA0000004

Should Write A Whole Page
    Create Machine
    Write Buffer Pattern        0x400  0xC0000000  128
    Flash Should Contain        0x400  0xFFFFFFFF
    Register Should Be          DoubleWord  ${ADDR}  0x5FC

    Issue Command               ${WP}
    Interrupt Flags Should Be   0x1
    Flash Should Contain        0x400  0xC0000000
    Flash Should Contain        0x500  0xC0000040
    Flash Should Contain        0x5FC  0xC000007F
    Flash Should Contain        0x3FC  0xFFFFFFFF
    Flash Should Contain        0x600  0xFFFFFFFF
    Status Should Be            0x0F11

Should Support Automatic Write Modes
    Create Machine

    # AQW: the quadword is written with its fourth word
    Set Register                Word  ${CTRLA}  0x0024
    Write Buffer Pattern        0x300  0x10  3
    Interrupt Flags Should Be   0x0
    Flash Should Contain        0x300  0xFFFFFFFF
    Write Buffer Word           0x30C  0x13
    Interrupt Flags Should Be   0x1
    Flash Should Contain        0x300  0x10
    Flash Should Contain        0x30C  0x13
    Status Should Be            0x0F11

    # ADW: the quadword is written with the second word of a double word
    Clear Interrupt Flags
    Set Register                Word  ${CTRLA}  0x0014
    Write Buffer Word           0x340  0x20
    Interrupt Flags Should Be   0x0
    Write Buffer Word           0x344  0x21
    Interrupt Flags Should Be   0x1
    Flash Should Contain        0x340  0x20
    Flash Should Contain        0x344  0x21
    Flash Should Contain        0x348  0xFFFFFFFF

    # AP: the page is written with its last word
    Clear Interrupt Flags
    Set Register                Word  ${CTRLA}  0x0034
    Write Buffer Pattern        0x800  0x30  127
    Interrupt Flags Should Be   0x0
    Write Buffer Word           0x9FC  0xFF
    Interrupt Flags Should Be   0x1
    Flash Should Contain        0x800  0x30
    Flash Should Contain        0x9FC  0xFF

    # MAN: nothing is written automatically
    Clear Interrupt Flags
    Set Register                Word  ${CTRLA}  0x0004
    Write Buffer Pattern        0xA00  0x1  4
    Interrupt Flags Should Be   0x0
    Flash Should Contain        0xA00  0xFFFFFFFF

Should Emulate The PBLDATA Holding Register
    Create Machine
    # the example from the datasheet: 64-bit sections are written through PBLDATA
    Write Buffer Word           0x8  0x1
    Register Should Be          DoubleWord  ${PBLDATA0}  0x1
    Register Should Be          DoubleWord  ${PBLDATA1}  0xFFFFFFFF
    Write Buffer Word           0x4  0x2
    Register Should Be          DoubleWord  ${PBLDATA0}  0xFFFFFFFF
    Register Should Be          DoubleWord  ${PBLDATA1}  0x2
    # moving back to another 64-bit section overwrites the opposite word with ones
    Write Buffer Word           0xC  0x3
    Register Should Be          DoubleWord  ${PBLDATA0}  0xFFFFFFFF
    Register Should Be          DoubleWord  ${PBLDATA1}  0x3

    Issue Command               ${WQW}
    Flash Should Contain        0x0  0xFFFFFFFF
    Flash Should Contain        0x4  0x2
    Flash Should Contain        0x8  0xFFFFFFFF
    Flash Should Contain        0xC  0x3

Should Keep Both Words Written Out Of Order In One 64-bit Section
    Create Machine
    Write Buffer Word           0x8  0x1
    Write Buffer Word           0xC  0x3
    Write Buffer Word           0x4  0x2
    Write Buffer Word           0x0  0x0
    Issue Command               ${WQW}
    Flash Should Contain        0x0  0x0
    Flash Should Contain        0x4  0x2
    Flash Should Contain        0x8  0x1
    Flash Should Contain        0xC  0x3

Should Only Change Flash When A Command Is Executed And Only Clear Bits
    Create Machine
    Write Buffer Word           0x1000  0xFFFF0F0F
    Flash Should Contain        0x1000  0xFFFFFFFF
    Issue Command               ${WQW}
    Flash Should Contain        0x1000  0xFFFF0F0F

    # programming only changes bits from 1 to 0
    Clear Interrupt Flags
    Write Buffer Word           0x1000  0x0FFFFFFF
    Issue Command               ${WQW}
    Flash Should Contain        0x1000  0x0FFF0F0F

    Clear Interrupt Flags
    Write Buffer Word           0x1000  0xFFFFFFFF
    Issue Command               ${WQW}
    Flash Should Contain        0x1000  0x0FFF0F0F

    Clear Interrupt Flags
    Write Buffer Word           0x1000  0xF0F0F0F0
    Issue Command               ${WQW}
    Flash Should Contain        0x1000  0x00F00000

    # erasing allows to program the location again
    Clear Interrupt Flags
    Set Address                 0x1000
    Issue Command               ${EB}
    Flash Should Contain        0x1000  0xFFFFFFFF
    Write Buffer Word           0x1000  0x12345678
    Issue Command               ${WQW}
    Flash Should Contain        0x1000  0x12345678

Should Erase Only The Addressed Block
    Create Machine
    Preload Flash               0x0  0x1000
    Preload Flash               0x1FFC  0x1001
    Preload Flash               0x2000  0x2000
    Preload Flash               0x2ABC  0x2001
    Preload Flash               0x3FFC  0x2002
    Preload Flash               0x4000  0x3000
    Preload Flash               0x6000  0x4000

    # any address inside of the 8 KiB block selects it
    Set Address                 0x2ABC
    Issue Command               ${EB}
    Interrupt Flags Should Be   0x1
    Flash Should Contain        0x2000  0xFFFFFFFF
    Flash Should Contain        0x2ABC  0xFFFFFFFF
    Flash Should Contain        0x3FFC  0xFFFFFFFF
    Flash Should Contain        0x1FFC  0x1001
    Flash Should Contain        0x4000  0x3000
    Flash Should Contain        0x6000  0x4000

    # the last block
    Clear Interrupt Flags
    Preload Flash               0x7DFFC  0x77
    Preload Flash               0x7E000  0x78
    Preload Flash               0x7FFFC  0x79
    Set Address                 0x7FFFC
    Issue Command               ${EB}
    Flash Should Contain        0x7E000  0xFFFFFFFF
    Flash Should Contain        0x7FFFC  0xFFFFFFFF
    Flash Should Contain        0x7DFFC  0x77

    # the first block; its neighbour keeps its contents
    Clear Interrupt Flags
    Preload Flash               0x2000  0x2222
    Set Address                 0x0
    Issue Command               ${EB}
    Flash Should Contain        0x0  0xFFFFFFFF
    Flash Should Contain        0x1FFC  0xFFFFFFFF
    Flash Should Contain        0x2000  0x2222
    Flash Should Contain        0x4000  0x3000

Should Keep Flash And Reset Controller State On Machine Reset
    Create Machine
    Write Buffer Word           0x100  0xAAAA0000
    Issue Command               ${WQW}
    Clear Interrupt Flags

    # volatile state: page buffer, ADDR, region lock, interrupt enables, CTRLA, DBGCTRL, BPDIS
    Write Buffer Word           0x200  0x12345678
    Set Address                 0x4000
    Issue Command               ${LR}
    Set Register                Word  ${INTENSET}  0x7
    Set Register                Word  ${CTRLA}  0x00F4
    Set Register                Byte  ${DBGCTRL}  0x3
    Issue Command               ${SBPDIS}

    # resetting a machine requires it to be started
    Execute Command             start
    Execute Command             machine Reset
    Execute Command             pause

    Flash Should Contain        0x100  0xAAAA0000
    Register Should Be          Word  ${CTRLA}  0x0004
    Register Should Be          Word  ${INTENSET}  0x0000
    Interrupt Flags Should Be   0x0
    Status Should Be            0x0F11
    Register Should Be          DoubleWord  ${ADDR}  0x0
    Register Should Be          DoubleWord  ${RUNLOCK}  0xFFFFFFFF
    Register Should Be          DoubleWord  ${PBLDATA0}  0xFFFFFFFF
    Register Should Be          Byte  ${DBGCTRL}  0x00
    LED Should Be               False

    # the buffered word was at page buffer offset 0 and is gone, so quadword 0 stays erased
    Issue Command               ${WQW}
    Flash Should Contain        0x0  0xFFFFFFFF
    Flash Should Contain        0x100  0xAAAA0000

Should Drive The Interrupt Line
    Create Machine
    Issue Command               ${PBC}
    LED Should Be               False

    # a pending flag raises the line as soon as it is enabled
    Set Register                Word  ${INTENSET}  0x1
    LED Should Be               True
    Register Should Be          Word  ${INTENSET}  0x1
    Register Should Be          Word  ${INTENCLR}  0x1

    Set Register                Word  ${INTFLAG}  0x1
    LED Should Be               False
    Issue Command               ${PBC}
    LED Should Be               True

    Set Register                Word  ${INTENCLR}  0x1
    LED Should Be               False
    Register Should Be          Word  ${INTENSET}  0x0

    Clear Interrupt Flags
    Set Register                Word  ${INTENSET}  0x4
    Issue Command               ${PBC_WITHOUT_KEY}
    LED Should Be               True
    Set Register                Word  ${INTENSET}  0x1
    Register Should Be          Word  ${INTENSET}  0x5

Should Ignore Narrow Page Buffer Writes
    Create Machine
    Create Log Tester           1
    Execute Command             sysbus WriteByte 0x10 0x12
    Execute Command             sysbus WriteWord 0x10 0x1234
    Status Should Be            0x0F11
    Register Should Be          DoubleWord  ${ADDR}  0x0
    Flash Should Contain        0x10  0xFFFFFFFF
    Wait For Log Entry          the page buffer only accepts 32-bit writes  level=Error  timeout=0

Should Load Binary Directly Into Flash
    Create Machine
    ${binary}=                  Set Variable  ${TEMPDIR}/samd5_nvmctrl_loader.bin
    Create Binary File          ${binary}  \x01\x02\x03\x04\x05\x06\x07\x08
    Execute Command             sysbus LoadBinary @${binary} 0x4000
    Flash Should Contain        0x4000  0x04030201
    Flash Should Contain        0x4004  0x08070605
    # loading is not a CPU write: the page buffer and ADDR are not touched
    Status Should Be            0x0F11
    Register Should Be          DoubleWord  ${ADDR}  0x0
    Remove File                 ${binary}

Should Execute Software Reset Command
    Create Machine
    Set Register                Word  ${INTENSET}  0x1
    Set Register                Word  ${CTRLA}  0x00F4
    Write Buffer Word           0x100  0x1
    Issue Command               ${SWRST}
    # the command completes after the registers were reset
    Interrupt Flags Should Be   0x1
    Register Should Be          Word  ${CTRLA}  0x0004
    Register Should Be          Word  ${INTENSET}  0x0000
    Status Should Be            0x0F11

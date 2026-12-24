*** Comments ***
RP2040 flash interface with the W25Q16JV behind it, without firmware. Commands are sent as the boot ROM sends them: 8-bit frames with
the chip select forced through the pin override.

*** Settings ***
Resource                        rp2040_common/rp2040.resource

*** Variables ***
${SR}                           0x18000028
${DR}                           0x18000060
${SS_CTRL}                      0x4001800C

*** Keywords ***
Create Flash
    Create Chip
    Write                       0x18000000  0x70000
    Write                       0x18000010  1
    Write                       0x18000008  1

Exchange
    [Arguments]                 @{bytes}
    Write                       ${SS_CTRL}  0x3200
    @{answer}=                  Create List
    FOR  ${byte}  IN  @{bytes}
        Write                   ${DR}  ${byte}
        ${value}=               Read  ${DR}
        Append To List          ${answer}  ${value}
    END
    Write                       ${SS_CTRL}  0x3300
    RETURN                      ${answer}

Status Should Be
    [Arguments]                 ${expected}
    ${answer}=                  Exchange  0x05  0
    Should Be Equal As Integers  ${answer}[1]  ${expected}

*** Settings ***
Library                         Collections

*** Test Cases ***
Should Identify Itself
    Create Flash
    ${answer}=                  Exchange  0x9F  0  0  0
    ${id}=                      Evaluate  bytes(${answer}[1:]).hex()
    Should Be Equal             ${id}  ef4015
    Execute Command             sysbus.ssi UniqueId "E660000000000001"
    ${answer}=                  Exchange  0x4B  0  0  0  0  0  0  0  0  0  0  0  0
    ${id}=                      Evaluate  bytes(${answer}[5:]).hex()
    Should Be Equal             ${id}  e660000000000001

Should Receive In EEPROM Mode
    Create Flash
    # embassy-rp reads the unique ID like this: chip select by the SSI, 4 dummy and 8 data bytes after the command
    Write                       ${SS_CTRL}  0
    Write                       0x18000008  0
    Write                       0x18000000  0x70300
    Write                       0x18000004  11
    Write                       0x18000008  1
    Write                       ${DR}  0x4B
    Bits Should Be              ${SR}  0x8  0x8
    Should Read                 0x18000024  12
    FOR  ${i}  IN RANGE  4
        Read                    ${DR}
    END
    Should Read                 ${DR}  0xE6
    Should Read                 ${DR}  0x61

Should Erase And Program
    Create Flash
    Should Read                 0x10001000  0xFFFFFFFF
    # Without write enable nothing happens
    Exchange                    0x02  0x00  0x10  0x00  0x12
    Should Read                 0x10001000  0xFFFFFFFF
    Exchange                    0x06
    Status Should Be            2
    Exchange                    0x02  0x00  0x10  0x00  0x12  0x34
    # Busy for 0.4 ms, and write enable is gone
    Status Should Be            1
    Run For                     0.0005
    Status Should Be            0
    Should Read                 0x10001000  0xFFFF3412
    # Programming again only clears bits
    Exchange                    0x06
    Exchange                    0x02  0x00  0x10  0x00  0xF0
    Run For                     0.0005
    Should Read                 0x10001000  0xFFFF3410
    # The same memory without cache
    Should Read                 0x13001000  0xFFFF3410
    # A sector, 45 ms
    Exchange                    0x06
    Exchange                    0x20  0x00  0x1F  0xFF
    Run For                     0.040
    Status Should Be            1
    Run For                     0.006
    Status Should Be            0
    Should Read                 0x10001000  0xFFFFFFFF

Program Should Wrap Inside The Page
    Create Flash
    Execute Command             sysbus.ssi Timing false
    Exchange                    0x06
    Exchange                    0x02  0x00  0x10  0xFE  0x01  0x02  0x03  0x04
    Should Read                 0x100010FC  0x0201FFFF
    Should Read                 0x10001000  0xFFFF0403
    Should Read                 0x10001100  0xFFFFFFFF

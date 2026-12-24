*** Comments ***
rust_ot_wio writes its log to a FAT file system on the microSD card. Needs mkfs.vfat and mtools on the host.
Not listed in tests/tests.yaml because it needs firmware built from another repository.

*** Settings ***
Library                       Process
Resource                      ${CURDIR}/wio_terminal_common/firmware.resource

*** Test Cases ***
Firmware Should Write Its Log To The Card
    ${directory}=             Evaluate  __import__('tempfile').mkdtemp(prefix='wio_sd_')
    ${image}=                 Set Variable  ${directory}/card.img
    ${result}=                Run Process  ${CURDIR}/../../tools/wio_terminal/make_sd_image.sh  ${image}
    Should Be Equal As Integers  ${result.rc}  0  ${result.stderr}
    Create Wio Machine        sim_sdcard
    Execute Command           $sdimage=@${image}
    Execute Command           include @scripts/single-node/wio_terminal_sdcard.resc
    Wait For Line On Uart     HEAT read: CH temperature  timeout=5
    Execute Command           emulation RunFor "1"
    # closes the image file
    Execute Command           Clear
    ${log}=                   Run Process  mtype  -i  ${image}@@1M  ::BOILER0.LOG
    Should Contain            ${log.stdout}  Boiler controller started (boiler: SIM
    [Teardown]                Remove Directory  ${directory}  recursive=True

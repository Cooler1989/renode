#!/usr/bin/env bash
# Builds the rust_ot_wio firmware variants used by the Wio Terminal tests and copies
# each ELF to output/wio_terminal/<variant>.elf (cargo reuses one path for every
# feature set, so the copies keep the variants apart).
#
#   tools/wio_terminal/build_rust_firmware.sh            # all variants
#   tools/wio_terminal/build_rust_firmware.sh sim hw     # selected variants
#
# RUST_OT_WIO overrides the firmware checkout location.
set -euo pipefail

ROOT="$(cd "$(dirname "$(readlink -f "$0")")/../.." && pwd)"
FW="${RUST_OT_WIO:-$HOME/projects/rusty_boiler_workspace/rust_ot_wio}"
OUT="$ROOT/output/wio_terminal"
TARGET_DIR="$FW/target/thumbv7em-none-eabihf"

# variant | kind (bin/example) | name | features | profile (default debug)
VARIANTS="
sim|bin|boiler_controller|boiler-simulation,log-uart
sim_polling|bin|boiler_controller|boiler-simulation,log-uart,buttons-polling
hw|bin|boiler_controller|log-uart
hw_mfrq|bin|boiler_controller|log-uart,ot-mfrq
sim_sdcard|bin|boiler_controller|boiler-simulation,log-uart,log-sdcard
proxy_sim|bin|ot_proxy|boiler-simulation,thermostat-simulation,log-uart
proxy|bin|ot_proxy|log-uart
proxy_mfrq|bin|ot_proxy|log-uart,ot-mfrq
wifi|bin|boiler_controller|boiler-simulation,log-uart,network-wifi
mqtt|bin|boiler_controller|log-uart,ot-mfrq,network-wifi,net-mqtt,net-time,net-log|release
wifi_scan|example|wifi_scan|
net_provision|example|net_provision|nvs-samd
wifi_tcp_echo|example|wifi_tcp_echo|
"

# Settings that net_provision writes: the access point of the emulated Wi-Fi coprocessor (RTL8720_ERPC.cs)
# and an MQTT broker on its gateway, which the model turns into 127.0.0.1 of this machine.
export WIFI_SSID=RENODE-AP WIFI_PASS=renode-password NET_ENABLED=1
export MQTT_BROKER_IP=192.168.77.1 MQTT_PORT=1883 NET_MQTT_CONTROL=1 LOG_UDP_IP=192.168.77.1 LOG_UDP_PORT=5514
# Lines of the UDP log (default: warnings only)
export LOG_UDP=warn,time=info
# Not taken from the caller's environment: they could hold values of the real installation
unset MQTT_USER MQTT_PASS NET_DIAG_PORT NET_DEVICE_ID NET_DISCOVERY_PREFIX NET_MQTT_ADMIN \
    FILE_SERVER_IP FILE_SERVER_PORT TIME_SERVER_IP TIME_SERVER_PORT NET_CLEAR

mkdir -p "$OUT"
failed=0
selected=("$@")

while IFS='|' read -r variant kind name features profile; do
    [ -z "$variant" ] && continue
    if [ ${#selected[@]} -gt 0 ] && [[ ! " ${selected[*]} " =~ " $variant " ]]; then
        continue
    fi
    profile="${profile:-debug}"
    echo "== $variant: $kind $name [$features] $profile"
    args=(build "--$kind" "$name")
    [ -n "$features" ] && args+=(--features "$features")
    # the debug build with MQTT does not fit the flash
    [ "$profile" = release ] && args+=(--release)
    if ! (cd "$FW" && cargo "${args[@]}" > "$OUT/$variant.build.log" 2>&1); then
        echo "   build failed, see $OUT/$variant.build.log" >&2
        rm -f "$OUT/$variant.elf"
        failed=1
        continue
    fi
    if [ "$kind" = "example" ]; then
        src="$TARGET_DIR/$profile/examples/$name"
    else
        src="$TARGET_DIR/$profile/$name"
    fi
    cp "$src" "$OUT/$variant.elf"
    echo "   -> $OUT/$variant.elf"
done <<< "$VARIANTS"
exit $failed

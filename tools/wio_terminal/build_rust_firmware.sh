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
FW="${RUST_OT_WIO:-$HOME/projects/rusty_boiler/rust_ot_wio}"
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
ot_link|bin|boiler_controller|log-uart,ot-mfrq,network-wifi,net-mqtt,net-log,net-ot-link|release
wifi_scan|example|wifi_scan|
net_provision|example|net_provision|nvs-samd
net_provision_link|example|net_provision|nvs-samd,net-ot-link
wifi_tcp_echo|example|wifi_tcp_echo|
"

# Settings that net_provision writes: the access point of the emulated Wi-Fi coprocessor (RTL8720_ERPC.cs)
# and an MQTT broker on its gateway, which the model turns into 127.0.0.1 of this machine.
export WIFI_SSID=RENODE-AP WIFI_PASS=renode-password NET_ENABLED=1
export MQTT_BROKER_IP=192.168.77.1 MQTT_PORT=1883 NET_MQTT_CONTROL=1 LOG_UDP_IP=192.168.77.1 LOG_UDP_PORT=5514
# OpenTherm link to a thermostat on another device: a program on this machine. The key of the tests, nobody's secret
export OT_LINK_KEY=0102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f20 OT_LINK_PEER_IP=192.168.77.1
# Lines of the UDP log (default: warnings only)
export LOG_UDP=warn,time=info
# Not taken from the caller's environment: they could hold values of the real installation
unset MQTT_USER MQTT_PASS NET_DIAG_PORT NET_DEVICE_ID NET_DISCOVERY_PREFIX NET_MQTT_ADMIN \
    FILE_SERVER_IP FILE_SERVER_PORT TIME_SERVER_IP TIME_SERVER_PORT NET_CLEAR OT_LINK_PORT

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
    if [ "$variant" = ot_link ]; then
        # The other device of the link, a program for this machine
        host="$(rustc -vV | sed -n 's/^host: //p')"
        if (cd "$FW/crates" && cargo build --target "$host" -p boiler-testkit --bin boiler-host > "$OUT/boiler-host.build.log" 2>&1); then
            cp "$FW/crates/target/$host/debug/boiler-host" "$OUT/boiler-host"
        else
            echo "   build failed, see $OUT/boiler-host.build.log" >&2
            failed=1
        fi
    fi
    echo "   -> $OUT/$variant.elf"
done <<< "$VARIANTS"
exit $failed

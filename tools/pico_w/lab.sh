#!/usr/bin/env bash
# A small network with emulated probes, in a container that has no network of its own: TAPs, a bridge and a DHCP server exist only
# in there. Nothing on this computer or its network is touched or reachable.
#
#   tools/pico_w/lab.sh test [NAME ...]    run the tests of lab_test.py, all or some
#   tools/pico_w/lab.sh soak [MINUTES]     two probes side by side, asked all the time (default 10)
#   tools/pico_w/lab.sh shell              start one probe, sim-1, and a shell beside it (needs a terminal)
#
# Uses this computer's programs in /usr, the .NET runtime, this repository and embedded_gdb_server, all read-only. Results are in
# output/pico_w/lab. Needs: boot ROM, firmware (build_firmware.sh), and egs, built in embedded_gdb_server/host.
set -euo pipefail
ROOT="$(cd "$(dirname "$(readlink -f "$0")")/../.." && pwd)"
REPO="${EGS_REPO:-$HOME/projects/embedded_gdb_server}"
DOTNET="$(dirname "$(readlink -f "$(command -v dotnet || echo "$HOME/.dotnet/dotnet")")")"
LAB="$ROOT/output/pico_w/lab"
# The newer one of the two builds
EGS="$(ls -t "$REPO"/host/target/{release,debug}/egs 2> /dev/null | head -1)"
[ -n "$EGS" ] || { echo "build egs first: (cd $REPO/host && cargo build --release)" >&2; exit 1; }
DEFMT="$(command -v defmt-print || echo "$HOME/.cargo/bin/defmt-print")"
[ -x "$DEFMT" ] || { echo "defmt-print is missing: cargo install defmt-print" >&2; exit 1; }
[ $# -gt 0 ] || { sed -n '2,/^set /{/^set /d;s/^# \{0,1\}//;p}' "$0"; exit 2; }
# A folder for each run, so that several can go on at the same time. The newest ones are kept.
mkdir -p "$LAB"
find "$LAB" -mindepth 1 -maxdepth 1 -type d -printf '%T@ %p\n' | sort -nr | tail -n +10 | cut -d' ' -f2- | xargs -r -d '\n' rm -rf 2> /dev/null || true
LAB="$(mktemp -d "$LAB/$(date +%H%M%S)-$1.XXX")"
echo "logs: $LAB"

terminal=(-i)
[ "$1" != shell ] || terminal=(-it)
exec docker run --rm "${terminal[@]}" --network none --device /dev/net/tun --cap-drop ALL --cap-add NET_ADMIN --cap-add NET_RAW \
    --cap-add NET_BIND_SERVICE --cap-add CHOWN --cap-add SETUID --cap-add SETGID --cap-add DAC_OVERRIDE --cap-add KILL \
    --cpus "${LAB_CPUS:-4}" --memory 4g --stop-timeout 10 \
    -e HOME=/tmp -e DOTNET_ROOT="$DOTNET" -e ROOT="$ROOT" -e EGS="$EGS" -e OWNER="$(id -u):$(id -g)" \
    -v /usr:/usr:ro -v "$DOTNET:$DOTNET:ro" -v "$ROOT:$ROOT:ro" -v "$REPO:$REPO:ro" -v "$LAB:/lab" \
    -v "$(readlink -f "$DEFMT"):/tools/defmt-print:ro" \
    --tmpfs /run --tmpfs /tmp:exec --entrypoint python3 "${LAB_IMAGE:-ubuntu:24.04}" -B "$ROOT/tools/pico_w/lab_test.py" "$@"

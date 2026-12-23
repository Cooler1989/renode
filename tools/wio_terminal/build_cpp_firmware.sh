#!/usr/bin/env bash
# Builds the C++ firmware (wio-viessmann-open-therm) from a local clone of its committed HEAD,
# so uncommitted work in the original checkout is neither used nor touched, and copies the ELF
# to output/wio_terminal/cpp_<env>.elf.
#
#   tools/wio_terminal/build_cpp_firmware.sh [env...]     # default: wio_jtag_debug
#
# CPP_FW overrides the source checkout, CPP_REF the revision (default HEAD).
# Only environments linked at 0x0 (wio_jtag_debug, wio_jtag_debug_wifi) run on the
# Renode platform. Wi-Fi environments need include/*.local.hpp, which a clone does not have.
set -euo pipefail

ROOT="$(cd "$(dirname "$(readlink -f "$0")")/../.." && pwd)"
SRC="${CPP_FW:-$HOME/projects/wio-viessmann-open-therm}"
REF="${CPP_REF:-HEAD}"
OUT="$ROOT/output/wio_terminal"
CLONE="$OUT/cpp_src"
export PATH="$HOME/.local/bin:$HOME/.platformio/penv/bin:$PATH"

envs=("$@")
[ ${#envs[@]} -eq 0 ] && envs=(wio_jtag_debug)

mkdir -p "$OUT"
if [ ! -d "$CLONE/.git" ]; then
    git clone -q --no-checkout "$SRC" "$CLONE"
fi
git -C "$CLONE" fetch -q "$SRC" "$REF"
git -C "$CLONE" checkout -q --force FETCH_HEAD
echo "== source: $(git -C "$CLONE" log --oneline -1)"

for env in "${envs[@]}"; do
    echo "== $env"
    if ! (cd "$CLONE" && pio run -e "$env" > "$OUT/cpp_$env.build.log" 2>&1); then
        echo "   build failed, see $OUT/cpp_$env.build.log" >&2
        rm -f "$OUT/cpp_$env.elf"
        continue
    fi
    cp "$CLONE/.pio/build/$env/firmware.elf" "$OUT/cpp_$env.elf"
    echo "   -> $OUT/cpp_$env.elf"
done

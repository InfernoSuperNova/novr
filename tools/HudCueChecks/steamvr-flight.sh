#!/usr/bin/env bash
# Run during a cockpit flight. This observer does not submit frames.
set -euo pipefail
here=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)
mkdir -p "$here/../../build-output"
out=$(mktemp -d "$here/../../build-output/novr-steamvr.XXXXXXXX")
echo "SteamVR capture: $(realpath "$out")"
g++ -std=c++17 -O2 "$here/steamvr-times.cpp" -lopenvr_api -o "$out/observer"
if ! "$out/observer" --flight > "$out/frames.csv" 2> "$out/status.txt"; then
    cat "$out/status.txt" >&2
    exit 1
fi
python3 "$here/steamvr-times.py" --flight "$out" | tee "$out/report.txt"

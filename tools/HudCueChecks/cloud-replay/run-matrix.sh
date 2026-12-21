#!/usr/bin/env bash
# Run only after the game exits to keep the GPU timings isolated.
set -euo pipefail
src=$(cd -- "$(dirname -- "$0")" && pwd)
results=${1:?expected a cloudcapture results directory}
replay=${2:?expected the path to the compiled replay executable}
for view in flight turn transition overcast mist haze; do
    echo "Capture $view"
    grep -E '^(weather=|haze=|eye=|forward=)' "$results/$view/cloud-support.txt"
    for scenario in depth transmitting; do
        "$replay" "$src/support.comp" "$results/$view/support.bin" "$scenario"
    done
done

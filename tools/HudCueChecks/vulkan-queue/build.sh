#!/usr/bin/env bash
set -euo pipefail
out=${1:?Specify output directory}
mkdir -p "$out"
g++ -std=c++20 -O2 -Wall -Wextra -fPIC -shared "$(dirname "$0")/queue.cpp" -o "$out/queue.so"
cat > "$out/queue.json" <<'JSON'
{
    "file_format_version": "1.2.0",
    "layer": {
        "name": "VK_LAYER_NOVR_queue",
        "type": "GLOBAL",
        "library_path": "./queue.so",
        "api_version": "1.3.0",
        "implementation_version": "1",
        "description": "NOVR isolated DXVK queue timing"
    }
}
JSON

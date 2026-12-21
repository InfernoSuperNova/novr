#!/usr/bin/env bash
set -euo pipefail
src=$(cd -- "$(dirname -- "$0")" && pwd)
mesh=$(realpath -e "${1:?path to meshoptimizer source directory}")
mkdir -p "${2:?output directory}"
out=$(realpath "$2")
export ZIG_LOCAL_CACHE_DIR="$out/local" ZIG_GLOBAL_CACHE_DIR="$out/global"
zig c++ -target x86_64-windows-gnu -O3 -DNDEBUG -shared -I"$mesh" \
    "$src/Reduce.cpp" "$mesh/simplifier.cpp" -o "$out/TerrainLod.dll"
cp "$mesh/LICENSE.md" "$out/meshoptimizer-LICENSE.md"

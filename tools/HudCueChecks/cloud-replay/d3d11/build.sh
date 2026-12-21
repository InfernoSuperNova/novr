#!/usr/bin/env bash
set -euo pipefail
src=$(cd -- "$(dirname -- "$0")" && pwd)
out="${1:?output directory required}"
mkdir -p "$out"
out=$(realpath "$out")
export ZIG_LOCAL_CACHE_DIR="$out/local" ZIG_GLOBAL_CACHE_DIR="$out/global"
cc=(zig cc -target x86_64-windows-gnu -O2)
if [[ ${NOVR_GPU_STOCK:-0} == 1 ]]; then
    "${cc[@]}" -DNOVR_TIMERS_ONLY -shared "$src/replay.c" -o "$out/CloudReplay.dll"
    exit 0
fi
# Keep compiler tooling and Wine state outside the player and its prefix.
tools="$out/compiler"
mkdir -p "$tools"
ln -sfn "$(realpath -e "${NOVR_D3DCOMPILER:?Set NOVR_D3DCOMPILER to a local D3DCompiler_47.dll}")" "$tools/d3dcompiler_47.dll"
"${cc[@]}" "$src/compile.c" -ld3dcompiler_47 -o "$tools/compile.exe"
for shader in Reconstruct Interleave Adaptive; do
    env -u DISPLAY -u WAYLAND_DISPLAY WINEPREFIX="$tools/prefix" WINEDEBUG=-all \
        WINEDLLOVERRIDES='d3dcompiler_47=n;mscoree,mshtml=' wine "$tools/compile.exe" \
        < "$src/$shader.hlsl" > "$tools/$shader.inc"
    grep -q '^0x44,0x58,0x42,0x43,' "$tools/$shader.inc"
done
"${cc[@]}" -shared -I"$tools" "$src/replay.c" -o "$out/CloudReplay.dll"

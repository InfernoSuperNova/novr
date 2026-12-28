#!/usr/bin/env bash
set -euo pipefail

repo=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/../.." && pwd)
game=${NUCLEAR_OPTION_GAME_DIR:-"$HOME/.steam/steam/steamapps/common/Nuclear Option"}
plugin="$repo/build-output/plugins/NOVR.dll"
test -f "$plugin"
if [[ ${1:-} == mission-perf && ${NOVR_CLEAR_AIR:-0} != 1 &&
      ( -n ${NOVR_LOW_INLAND:-} || -n ${NOVR_LOW_SEA:-} || ${NOVR_WORLD_COPY:-0} == 1 ) ]]; then
    echo 'Low clearance probes and world depth copy require NOVR_CLEAR_AIR=1. For stock AO, unset NOVR_LOW_INLAND, NOVR_LOW_SEA and NOVR_WORLD_COPY.' >&2
    exit 2
fi
if [[ -n ${NOVR_JOB_WORKERS:-} ]]; then
    [[ ${NOVR_CPU_THREADS:-0} == 1 && $NOVR_JOB_WORKERS =~ ^[1-9]$ ]] || exit 2
fi
if [[ -n ${NOVR_PLAYER_CPUS:-} ]]; then
    [[ ${NOVR_CPU_THREADS:-0} == 1 && ( $NOVR_PLAYER_CPUS == all || $NOVR_PLAYER_CPUS =~ ^[0-9]+(,[0-9]+)*$ ) ]] || exit 2
fi
test -f "$game/NuclearOption.exe"
# Even on a private display the simulation competes for the same GPU.
if pgrep -ix 'NuclearOption.e|NuclearOption.exe|NuclearOption' >/dev/null; then
    echo "Nuclear Option is already running. Skipping the isolated player." >&2
    exit 2
fi
if [[ -n ${NOVR_TEST_FAR_SUN:-} ]]; then
    [[ ${NOVR_TEST_FAR_SUN} =~ ^(stock|omit)$ && ${NOVR_CLOUD_RUNTIME:-} == active &&
       ${NOVR_TEST_CLOUD_SPACING:-} == 30 && ${NOVR_SIMULATED_MOTION:-0} == 1 ]] || exit 2
fi
if [[ ${NOVR_CLOUD_ADAPTIVE:-0} == 1 && ( ( ${NOVR_REBUILD_LIVE:-} != active && ${NOVR_PERF_SURVEY:-} != cloudrebuild ) ||
      ${NOVR_INTERLEAVE:-0} != 1 || ${NOVR_CLOUD_SHARE:-0} != 1 || ${NOVR_CLOUD_DIRECT:-0} != 1 ||
      ${NOVR_SIMULATED_EYE_SIZE:-3036} != 3036 || ${NOVR_CLOUD_VOLUME:-0} == 1 ) ]]; then
    echo "Adaptive trial needs the active 3036 direct shared-sky baseline without volume sharing." >&2
    exit 2
fi
if [[ ${NOVR_TEST_SUBMISSION:-0} == 1 ]]; then
    [[ ${NOVR_CPU_THREADS:-0} == 1 && ${NOVR_CPU_LOOP:-0} == 1 && ${NOVR_TERRAIN_PRIME:-0} == 1 ]] || exit 2
fi
if [[ ${NOVR_TEST_ALL_PRIMES:-0} == 1 && ${NOVR_TERRAIN_PRIME:-0} != 1 ]]; then
    echo "NOVR_TEST_ALL_PRIMES requires NOVR_TERRAIN_PRIME=1." >&2
    exit 2
fi
if [[ ${NOVR_TERRAIN_PRIME:-0} == 1 ]]; then
    [[ ${NOVR_TERRAIN_CACHE:-} == active && ( -z ${NOVR_WORLD_COSTS:-} || ${NOVR_WORLD_COSTS:-} == combined ) && -z ${NOVR_PERF_SURVEY:-} ]] || exit 2
fi
if [[ -n ${NOVR_SOLAR_RUNTIME:-} || ${NOVR_PERF_SURVEY:-} == solartiles ]]; then
    [[ ${NOVR_SOLAR_RUNTIME:-} =~ ^(reference|active)$ && ${NOVR_TERRAIN_RUNTIME:-} == startup &&
       ${NOVR_INLAND:-} == 1 && ( -z ${NOVR_WORLD_COSTS:-} || ${NOVR_WORLD_COSTS:-} =~ ^(depth|combined)$ ) ]] || exit 2
fi
if [[ ${NOVR_WORLD_COSTS:-} == combined ]]; then
    [[ ${NOVR_SOLAR_RUNTIME:-} == active && ${NOVR_TERRAIN_PRIME:-} == 1 && ${NOVR_TERRAIN_NORMALS:-} == 1 &&
       ${NOVR_COCKPIT_COVERAGE:-} == 1 && ${NOVR_LOW_INLAND:-} == bounds && ${NOVR_INLAND_CLOSE:-} == 1 ]] || exit 2
fi
if [[ ${NOVR_WORLD_COSTS:-0} =~ ^(1|solar|depth|combined)$ ]]; then
    [[ ${NOVR_GPU_TIMERS:-0} == 1 && ${NOVR_GPU_CADENCE:-0} == 0 && ${NOVR_GPU_COVERAGE:-0} == 0 &&
       ${NOVR_TERRAIN_CACHE:-} == active && ${NOVR_SCENERY_RUNTIME:-} == startup &&
       ${NOVR_SIMULATED_MOTION:-0} == 1 && -z ${NOVR_PERF_SURVEY:-} && -z ${NOVR_TREE_COSTS:-} ]] || exit 2
fi
if [[ ${NOVR_AO_DEPTH:-0} == 1 ]]; then
    [[ ${NOVR_SUSTAINED:-0} == 1 && ${NOVR_MATCH_ROUTE:-0} == 1 &&
       ${NOVR_COCKPIT_COVERAGE:-0} == 1 && ${NOVR_LOW_INLAND:-} == bounds &&
       ${NOVR_CLEAR_AIR:-0} == 1 && -z ${NOVR_GPU_TIMERS:-} &&
       -z ${NOVR_CLOUD_MASK_LIVE:-} && -n ${NOVR_MONADO_JSON:-} ]] || exit 2
fi
if [[ ${NOVR_GPU_STOCK:-0} == 1 ]]; then
    [[ ${NOVR_SUSTAINED:-0} == 1 && ${NOVR_MATCH_ROUTE:-0} == 1 &&
       ${NOVR_GPU_TIMERS:-0} == 1 && ${NOVR_GPU_CADENCE:-0} == 0 &&
       ${NOVR_SIMULATED_LOOK_DOWN:-} =~ ^[01]$ && -f ${NOVR_REBUILD_DLL:-} &&
       -z ${NOVR_CLOUD_RUNTIME:-} && -z ${NOVR_REBUILD_LIVE:-} && -z ${NOVR_WORLD_COSTS:-} ]] || exit 2
fi
if [[ ${NOVR_GPU_FOCUS:-0} == 1 ]]; then
    [[ ${NOVR_SUSTAINED:-0} == 1 && ${NOVR_MATCH_ROUTE:-0} == 1 &&
       ${NOVR_GPU_TIMERS:-0} == 1 && ${NOVR_GPU_CADENCE:-0} == 0 &&
       ${NOVR_GPU_COVERAGE:-0} == 0 && ${NOVR_SIMULATED_HZ:-0} == 120 ]] || exit 2
fi
if [[ ${NOVR_SUSTAINED:-0} == 1 ]]; then
    # 60 seconds at 120 Hz fits 128 blocks of 64 stereo query pairs.
    [[ ${1:-fixture} == mission-perf && ${NOVR_SIMULATED_MOTION:-0} == 1 &&
       -z ${NOVR_NGFX:-} && -z ${NOVR_PERF_SURVEY:-} ]] || exit 2
    if [[ -z ${NOVR_GPU_TIMERS:-} ]]; then
        # Timer-free delivery comparison, including the stock cloud renderer.
        [[ -z ${NOVR_GPU_CADENCE:-} && -z ${NOVR_GPU_COVERAGE:-} &&
           -z ${NOVR_WORLD_COSTS:-} && ${NOVR_INLAND:-0} == 1 &&
           ${NOVR_INLAND_CLOSE:-0} == 1 && ( ${NOVR_SIMULATED_LOOK_DOWN:-} == 1 ||
           ( ${NOVR_SIMULATED_LOOK_DOWN:-} == 0 && ${NOVR_MATCH_ROUTE:-0} == 1 ) ) &&
           ${NOVR_TEST_FRAME_PROFILE:-0} == 1 ]] || exit 2
    elif [[ ${NOVR_GPU_TIMERS:-0} != 1 || ( ${NOVR_REBUILD_LIVE:-} != active && ${NOVR_CLOUD_RUNTIME:-} != active && ${NOVR_GPU_STOCK:-0} != 1 ) ]]; then
        echo "Sustained GPU queries need cloud reconstruction. Unset timers for stock clouds." >&2
        exit 2
    elif [[ ${NOVR_GPU_CADENCE:-0} != 1 ]]; then
        [[ ${NOVR_GPU_CADENCE:-0} == 0 && ${NOVR_GPU_COVERAGE:-0} == 0 &&
           -z ${NOVR_WORLD_COSTS:-} && ${NOVR_LOW_INLAND:-} == bounds &&
           ${NOVR_COCKPIT_COVERAGE:-0} == 1 && ${NOVR_TERRAIN_PRIME:-0} == 1 ]] || exit 2
    fi
fi
if [[ ${NOVR_GPU_CADENCE:-0} == 1 && ( ${NOVR_GPU_TIMERS:-0} != 1 || ${NOVR_GPU_COVERAGE:-0} == 1 ||
      ${NOVR_TERRAIN_SHADING:-0} == 1 || ${NOVR_TERRAIN_DISTANCE:-0} == 1 ) ]]; then
    echo "Cadence requires GPU timers and a separate run from coverage or terrain probes." >&2
    exit 2
fi
if [[ ${NOVR_GPU_COVERAGE:-0} == 1 && ( ${NOVR_GPU_TIMERS:-0} != 1 || ${NOVR_REBUILD_LIVE:-} != active || ${NOVR_SIMULATED_EYE_SIZE:-3036} != 3036 ) ]]; then
    echo "Coverage probe requires active reconstruction, GPU timers and 3036-square simulated eyes." >&2
    exit 2
fi
if [[ ${NOVR_CLOUD_VOLUME:-0} == 1 ]]; then
    if [[ ${NOVR_INTERLEAVE:-0} != 1 || ${NOVR_CLOUD_SHARE:-0} != 1 || ${NOVR_CLOUD_DIRECT:-0} != 1 ||
          ( ${NOVR_PERF_SURVEY:-} != cloudrebuild && -z ${NOVR_REBUILD_LIVE:-} ) ]]; then
        echo "Volume comparison requires interleaved shared sky with direct depth and cloudrebuild or a live comparison." >&2
        exit 2
    fi
fi
moving_cloud_survey=0
case ${NOVR_PERF_SURVEY:-} in
    cloudhistory|cloudorigins|terrainorigins|terrainvisibility|scenerycost|scenerytiles)
        moving_cloud_survey=1 ;;
esac
if [[ ${NOVR_SIMULATED_MOTION:-0} == 1 ]]; then
    for flag in NOVR_COLOR_TRIAL NOVR_POST_TRIAL NOVR_DECAL_TRIAL NOVR_DEPTH_TRIAL NOVR_STACK_TRIAL NOVR_PERF_SURVEY; do
        if [[ $flag == NOVR_PERF_SURVEY && ( $moving_cloud_survey == 1 ||
            ${NOVR_PERF_SURVEY:-} == worldpair || ${NOVR_PERF_SURVEY:-} == cloudcapture ) ]]; then continue; fi
        if [[ ${!flag:-0} != 0 ]]; then
            echo "Unset NOVR_SIMULATED_MOTION for frozen comparisons ($flag)." >&2
            exit 2
        fi
    done
fi
work=$(mktemp -d "${NOVR_HUD_WORK_BASE:-${TMPDIR:-/tmp}}/novr-hud-unity.XXXXXXXX")
mkdir -p "$work/player/BepInEx/plugins/NOVR" "$work/results"
for file in NuclearOption.exe UnityPlayer.dll winhttp.dll doorstop_config.ini steam_appid.txt; do
    cp "$game/$file" "$work/player/"
done
export NOVR_HUD_TEST_PROFILE="${1:-fixture}"
export NOVR_PERF_XR=0
if [[ $NOVR_HUD_TEST_PROFILE == mission-replay ]]; then
    cp "$NOVR_REPLAY_INPUT" "$work/results/replay.bin"
    mkdir -p "$work/player/BepInEx/config"
    cp "$HOME/.steam/steam/steamapps/common/Proton - Experimental/files/lib/wine/dxvk/x86_64-windows/"{dxgi,d3d11}.dll "$work/player/"
    cp "$game/BepInEx/config/deltawing.novr.cfg" "$work/player/BepInEx/config/" 2>/dev/null || true
fi
if [[ $NOVR_HUD_TEST_PROFILE == mission-perf && -n ${NOVR_MONADO_JSON:-} ]]; then
    if [[ -n ${NOVR_NGFX:-} ]]; then
        [[ ${NOVR_GPU_TIMERS:-0} == 1 && -x $NOVR_NGFX && ${NOVR_NGFX_SUBMITS:-32000} =~ ^[0-9]+$ && -z ${NOVR_CPU_THREADS:-} && -z ${NOVR_QUEUE_LAYER:-} ]] || exit 2
    fi
    test -f "$NOVR_MONADO_JSON"
    export NOVR_SIMULATED_EYE_SIZE="${NOVR_SIMULATED_EYE_SIZE:-3036}"
    [[ $NOVR_SIMULATED_EYE_SIZE =~ ^[1-9][0-9]{3}$ && $NOVR_SIMULATED_EYE_SIZE -le 8192 ]] || exit 2
    if [[ -n ${NOVR_TEST_URP_SCALE:-} || -n ${NOVR_EXPECT_EYE_SIZE:-} ]]; then
        [[ ${NOVR_TEST_URP_SCALE:-} =~ ^(0\.[5-9][0-9]{0,5}|1(\.([01][0-9]{0,5}|2))?)$ &&
           ${NOVR_EXPECT_EYE_SIZE:-} =~ ^[1-9][0-9]{2,3}$ ]] || exit 2
    fi
    [[ ${NOVR_SIMULATED_HZ:-120} =~ ^(90|120)$ ]] || exit 2
    if [[ ${NOVR_SIMULATED_LOOK_DOWN:-0} == 1 && ${NOVR_SIMULATED_MOTION:-0} != 1 ]]; then
        echo "The downward sweep requires simulated motion." >&2
        exit 2
    fi
    if [[ ${NOVR_SIMULATED_LOOK_DOWN:-0} == 1 && ${NOVR_MATCH_ROUTE:-0} == 1 ]]; then
        [[ ${NOVR_SUSTAINED:-0} == 1 && ${NOVR_INLAND_CLOSE:-0} == 1 && ${NOVR_INLAND:-0} == 1 ]] || exit 2
    fi
    if [[ ${NOVR_SIMULATED_STEAM_LINK:-0} == 1 && ${NOVR_SIMULATED_WIDE_RIGHT:-0} == 1 ]]; then
        echo "Use either measured Steam Link projections or the asymmetric stress test" >&2
        exit 2
    fi
    # Only record benchmark knobs. Keep unrelated host environment private.
    for knob in NOVR_GPU_STOCK NOVR_PIPELINE_TRACE NOVR_STEREO_SEAMS NOVR_GPU_FOCUS NOVR_AO_DEPTH NOVR_JOB_WORKERS NOVR_PLAYER_CPUS NOVR_RAM_METRICS NOVR_AO_MARGINS NOVR_SUSTAINED NOVR_DXVK_SEED NOVR_SIMULATED_SKY_SWEEP NOVR_TEST_DEPTH_STORAGE NOVR_TEST_SKY_ANGLE NOVR_TEST_SINGLE_SKY NOVR_SIMULATED_HZ NOVR_SIMULATED_STEAM_LINK NOVR_TEST_CLOUD_MIRROR NOVR_TEST_URP_SCALE NOVR_EXPECT_EYE_SIZE NOVR_SIMULATED_GPU_POLL U_PACING_APP_USE_MIN_FRAME_PERIOD U_PACING_APP_MIN_MARGIN_MS \
        NOVR_TEST_FRAME_PROFILE NOVR_TEST_ALL_PRIMES NOVR_TERRAIN_PACK NOVR_NEAR_MATERIAL NOVR_TERRAIN_NORMALS NOVR_NORMAL_TRIAL NOVR_NORMAL_DESCENT NOVR_HIDDEN_AREA NOVR_DETAIL_FILTER NOVR_MATCH_ROUTE NOVR_SIMULATED_LOOK_DOWN NOVR_LOW_INLAND NOVR_INLAND_CLOSE U_PACING_APP_IMMEDIATE_WAIT_FRAME_RETURN U_PACING_APP_IMMEDIATE_WAIT_FRAME_RETURN_BELOW_REFRESH \
        U_PACING_APP_MIN_TIME_MS U_PACING_APP_ALIGN_PREDICTED_DISPLAY_TIME_TO_APP_PERIOD \
        NOVR_SIMULATED_EYE_SIZE NOVR_SIMULATED_MOTION NOVR_SIMULATED_WIDE_RIGHT NOVR_TEST_HORIZONTAL_SKY NOVR_MONO_CLOUDS NOVR_FIXED_CLOUDS NOVR_CLOUD_FULL_GRID NOVR_ALIGNED_DEPTH NOVR_CLOUD_RUNTIME NOVR_HISTORY_OVERCAST NOVR_PERF_OVERCAST NOVR_CLOUD_ADAPTIVE NOVR_TEST_INPUT_WAIT NOVR_TEST_TILES NOVR_TEST_ALL_TERRAIN NOVR_TERRAIN_SHADING NOVR_TERRAIN_DISTANCE NOVR_TERRAIN_MIPS NOVR_TERRAIN_BAKE NOVR_TERRAIN_CACHE NOVR_CACHE_RECOVERY NOVR_TERRAIN_CROSSING NOVR_BAKE_COMPACT NOVR_BAKE_BC1 NOVR_BAKE_LIVE NOVR_CPU_THREADS NOVR_TEST_SUBMISSION NOVR_SURFACE_SURVEY NOVR_CPU_CANVAS NOVR_TEST_PITCH_LINES NOVR_GPU_LOAD NOVR_TEST_CANVAS_POSE NOVR_TEST_EARLY_CANVAS NOVR_CPU_LOOP NOVR_TERRAIN_ORDER NOVR_LATE_TERRAIN NOVR_TERRAIN_RUNTIME NOVR_TEST_FULL_CLOUDS NOVR_PERF_REFERENCE \
        NOVR_SCENERY_RUNTIME NOVR_SCENERY_SMALL NOVR_PERF_WATER NOVR_LOW_SEA NOVR_INLAND NOVR_TERRAIN_PLACEBO NOVR_DETAIL_SURVEY NOVR_STEREO_DETAIL NOVR_TREE_COSTS NOVR_TEST_CLOUD_SPACING NOVR_TEST_FAR_SUN NOVR_AMBIENT_COSTS NOVR_CLEAR_AIR NOVR_WORLD_COPY NOVR_PERF_AIRCRAFT NOVR_PANEL_PREPASS NOVR_EXPECT_NO_PANEL NOVR_COCKPIT_COVERAGE NOVR_COCKPIT_OCCLUSION NOVR_CLOUD_MASK_LIVE NOVR_CLOUD_MASK_DIRECT NOVR_REBUILD_LIVE NOVR_INTERLEAVE NOVR_CLOUD_SHARE NOVR_CLOUD_DIRECT NOVR_CLOUD_VOLUME NOVR_TERRAIN_PRIME NOVR_SOLAR_RUNTIME NOVR_WORLD_COSTS NOVR_WORLD_RANGES NOVR_LOD_RANGE NOVR_LOD_RUNTIME NOVR_INDEX_LOD NOVR_LOD_EDGE NOVR_DISTANT_LOD NOVR_GPU_TIMERS NOVR_GPU_CADENCE NOVR_GPU_COVERAGE NOVR_TREE_EARLY NOVR_SKIP_COCKPIT_DEPTH NOVR_PERF_GROUND NOVR_TEST_QUEUE_ONE NOVR_TEST_DXGI_ONE; do
        printf '%s=%s\n' "$knob" "${!knob:-default}"
    done > "$work/results/xr-policy.txt"
    if [[ -n ${NOVR_CLOUD_RUNTIME:-} ]]; then
        [[ ${NOVR_CLOUD_RUNTIME} =~ ^(active|restart|missing|loss|unsupported)$ && -z ${NOVR_REBUILD_LIVE:-} &&
           ( -z ${NOVR_PERF_SURVEY:-} || ( $NOVR_CLOUD_RUNTIME == active && $moving_cloud_survey == 1 &&
             ( ${NOVR_SIMULATED_MOTION:-} == 1 || ${NOVR_PERF_SURVEY:-} == scenerytiles ) ) || ( $NOVR_CLOUD_RUNTIME == active && ${NOVR_PERF_SURVEY:-} =~ ^(xrmesh|terrainnormals|terraindepth|solartiles|terrainfilter|terrainfar|terraincache|worldcopy|clearair|cloudquality)$ && ${NOVR_SIMULATED_MOTION:-0} != 1 ) ) &&
           ( -z ${NOVR_TEST_CLOUD_SPACING:-} || ( $NOVR_CLOUD_RUNTIME == active && ${NOVR_SIMULATED_EYE_SIZE:-3036} == 3036 && ${NOVR_TEST_CLOUD_SPACING} =~ ^(30|40)$ ) ) ]] || exit 2
        if [[ $NOVR_CLOUD_RUNTIME != missing ]]; then
            native="$work/player/BepInEx/plugins/NOVR/CloudReplay.dll"
            cp "${NOVR_REBUILD_DLL:?Build the cloud module first}" "$native"
            sha256sum "$native" > "$work/results/rebuild-inputs.txt"
        fi
    fi
    if [[ ${NOVR_TEST_FRAME_PROFILE:-0} == 1 || -n ${NOVR_TEST_URP_SCALE:-} || ${NOVR_WORLD_COPY:-} == 1 || ${NOVR_MONO_CLOUDS:-} == 1 || ${NOVR_TERRAIN_RUNTIME:-} == startup || ${NOVR_STEREO_DETAIL:-} == 1 || -n ${NOVR_CLOUD_RUNTIME:-} ]]; then
        mkdir -p "$work/player/BepInEx/config"
        {
            if [[ ${NOVR_TEST_FRAME_PROFILE:-0} == 1 ]]; then
                echo '[Diagnostics]'
                echo 'Frame Profiling = true'
            fi
            echo '[Performance]'
            if [[ -n ${NOVR_TEST_URP_SCALE:-} ]]; then echo "URP Render Scale = $NOVR_TEST_URP_SCALE"; fi
            if [[ ${NOVR_WORLD_COPY:-} == 1 ]]; then echo 'Experimental World Depth Copy = true'; fi
            if [[ ${NOVR_MONO_CLOUDS:-} == 1 ]]; then echo 'Experimental Mono Clouds = true'; fi
            if [[ ${NOVR_FIXED_CLOUDS:-} == 1 ]]; then echo 'Experimental Fixed Cloud Samples = true'; fi
            if [[ -n ${NOVR_CLOUD_RUNTIME:-} ]]; then
                echo 'Experimental Cloud Reconstruction = true'
                if [[ -n ${NOVR_TEST_HORIZONTAL_SKY:-} ]]; then echo 'Experimental Horizontal Cloud Sharing = true'; fi
                # Preserve the original sparse baseline for historical surveys.
                if [[ ${NOVR_CLOUD_FULL_GRID:-0} != 1 ]]; then echo 'Experimental Sparse Cloud Samples = true'; fi
            fi
            if [[ ${NOVR_TERRAIN_RUNTIME:-} == startup ]]; then echo 'Experimental Terrain Tiles = true'; fi
            if [[ -n ${NOVR_LOD_RUNTIME:-} ]]; then
                echo 'Experimental Distant Terrain Cache = true'
                if [[ $NOVR_LOD_RUNTIME != off ]]; then echo 'Experimental Distant Terrain Geometry = true'; fi
            fi
            if [[ ${NOVR_TERRAIN_NORMALS:-0} == 1 ]]; then echo 'Experimental Terrain Normals = true'; fi
            if [[ ${NOVR_TERRAIN_PRIME:-0} == 1 ]]; then echo 'Experimental Terrain Depth = true'; fi
            if [[ -n ${NOVR_SOLAR_RUNTIME:-} ]]; then echo 'Experimental Solar Tiles = true'; fi
            if [[ ${NOVR_SCENERY_RUNTIME:-} == startup ]]; then echo 'Experimental Scenery Tiles = true'; fi
            if [[ ${NOVR_LATE_TERRAIN:-} == 1 ]]; then echo 'Experimental Late Terrain = true'; fi
            if [[ ${NOVR_STEREO_DETAIL:-} == 1 ]]; then echo 'Stereo Vegetation = true'; fi
        } > "$work/player/BepInEx/config/deltawing.novr.cfg"
    fi
    if [[ ${NOVR_PERF_SURVEY:-} == cloudrebuild || ${NOVR_PERF_SURVEY:-} == optimizedbreakdown || -n ${NOVR_REBUILD_LIVE:-} || ${NOVR_GPU_STOCK:-0} == 1 ]]; then
        cp "${NOVR_REBUILD_DLL:?Build the cloud replay module first}" "$work/player/CloudReplay.dll"
        sha256sum "$work/player/CloudReplay.dll" > "$work/results/rebuild-inputs.txt"
    fi
    if [[ ${NOVR_PERF_SURVEY:-} == stereopreview ]]; then
        [[ -z ${NOVR_LOD_RUNTIME:-} && -z ${NOVR_TERRAIN_RUNTIME:-} && -z ${NOVR_CLOUD_RUNTIME:-} &&
           ${NOVR_STEREO_DETAIL:-} == 1 && ${NOVR_SIMULATED_MOTION:-0} == 0 && ${NOVR_INLAND:-} == 1 ]] || exit 2
        lod="$work/player/BepInEx/plugins/NOVR/TerrainLod.dll"
        cp "${NOVR_LOD_DLL:?Build the terrain simplifier first}" "$lod"
        sha256sum "$lod" > "$work/results/lod-inputs.txt"
    elif [[ -n ${NOVR_LOD_RUNTIME:-} ]]; then
        [[ $NOVR_LOD_RUNTIME =~ ^(active|missing|off)$ && ${NOVR_TERRAIN_RUNTIME:-} == startup &&
            ${NOVR_TERRAIN_CACHE:-} == active && ${NOVR_LATE_TERRAIN:-} == 1 &&
            -z ${NOVR_TERRAIN_PACK:-} && -z ${NOVR_DISTANT_LOD:-} && -z ${NOVR_WORLD_RANGES:-} ]] || exit 2
        if [[ $NOVR_LOD_RUNTIME != missing ]]; then
            lod="$work/player/BepInEx/plugins/NOVR/TerrainLod.dll"
            cp "${NOVR_LOD_DLL:?Build the terrain simplifier first}" "$lod"
            sha256sum "$lod" > "$work/results/lod-inputs.txt"
        fi
    fi
    if [[ ${NOVR_WORLD_RANGES:-} == lod || -n ${NOVR_DISTANT_LOD:-} ]]; then
        [[ -z ${NOVR_TERRAIN_PACK:-} && ( ${NOVR_WORLD_COSTS:-} == combined ||
            ( -z ${NOVR_WORLD_COSTS:-} && ${NOVR_DISTANT_LOD:-} =~ ^(active|control|tracking|verify)$ ) ) ]] || exit 2
        cp "${NOVR_LOD_DLL:?Build the terrain simplifier first}" "$work/player/TerrainLod.dll"
        sha256sum "$work/player/TerrainLod.dll" > "$work/results/lod-inputs.txt"
    fi
    export NOVR_PERF_XR=1
    export NOVR_PERF_STEREO=0
    export NOVR_PROTON_FILES="${NOVR_PROTON_FILES:-$HOME/.steam/steam/steamapps/common/Proton - Experimental/files}"
    # Isolate Steam data and exclude every legacy NOVR XR dependency.
    data="$work/player/NuclearOption_Data"
    mkdir -p "$data" "$work/player/BepInEx/patchers" "$work/xr-config/openxr/1"
    for file in "$game/NuclearOption_Data/"*; do
        case ${file##*/} in
            boot.config|Managed|Plugins|StreamingAssets|UnitySubsystems|globalgamemanagers*) cp -rL "$file" "$data/" ;;
            *) ln -s "$file" "$data/" ;;
        esac
    done
    mkdir "$work/player/excluded"
    for legacy in "$data"/Managed/Unity.XR.{Management,OpenXR}.dll "$data"/Plugins/{UnityOpenXR,openxr_loader}.dll "$data"/UnitySubsystems "$data"/StreamingAssets/SteamVR; do
        if [[ -e $legacy ]]; then mv "$legacy" "$work/player/excluded/"; fi
    done
    local_xr="$work/player/BepInEx/plugins/NOVR"
    stage="$repo/build-output/game/BepInEx/plugins/NOVR"
    cp "$stage"/{NOVR.XR.Management,NOVR.XR.OpenXR,UnityOpenXR,openxr_loader}.dll "$local_xr/"
    cp -r "$stage/UnitySubsystems" "$local_xr/"
    sha256sum "$local_xr"/*.dll > "$work/results/xr-assemblies.txt"
    if [[ ${NOVR_TEST_VULKAN:-0} == 1 && ${NOVR_TEST_PREINIT:-1} == 1 ]]; then
        # Explicit legacy Vulkan pre-init experiment, isolated player only.
        cp "$local_xr"/{UnityOpenXR,openxr_loader}.dll "$data/Plugins/"
        sed -i '/^xrsdk-pre-init-library=/d' "$data/boot.config"
        printf '\nxrsdk-pre-init-library=UnityOpenXR\n' >> "$data/boot.config"
    fi
    # Capture the private data tree before startup. Don't follow links to the
    # immutable Steam assets. Hash real files so same-size writes are detected.
    snapshot_data() {
        (cd "$data" && find . -type f -print0 | sort -z | xargs -0 -r sha256sum)
    }
    snapshot_data > "$work/results/data-before.sha256"
    ln -s "$(realpath "$NOVR_MONADO_JSON")" "$work/xr-config/openxr/1/active_runtime.json"
    # A development manifest can point at a runtime rebuilt in place.
    # Record the binary as well as the requested runtime policy.
    python3 - "$NOVR_MONADO_JSON" > "$work/results/runtime-sha256.txt" <<'PY'
import hashlib, json, pathlib, sys
manifest = pathlib.Path(sys.argv[1]).resolve()
library = manifest.parent / json.loads(manifest.read_text())["runtime"]["library_path"]
print(hashlib.sha256(library.read_bytes()).hexdigest(), library.name)
PY
    cp -rL "$NOVR_PROTON_FILES/share/default_pfx" "$work/prefix"
    dxvk_cache="$work/prefix/drive_c/users/steamuser/AppData/Local/dxvk"
    if [[ -n ${NOVR_DXVK_SEED:-} ]]; then
        [[ $NOVR_DXVK_SEED =~ ^[a-zA-Z0-9]{8}$ ]] || exit 2
        seed="$(dirname "$work")/novr-hud-unity.$NOVR_DXVK_SEED/results"
        [[ $(cat "$seed/exit-code.txt") == 0 ]] || exit 2
        mkdir -p "$dxvk_cache"
        cp "$seed/dxvk-cache/"*.dxvk.{bin,lut} "$dxvk_cache/"
        sha256sum "$dxvk_cache/"*.dxvk.{bin,lut} > "$work/results/dxvk-inputs.txt"
    fi
    # Standalone Proton skips VR initialization without an OpenVR installation.
    # Supply the null compositor's Vulkan requirements only in this disposable prefix.
    gpu=$(lspci -Dn | awk '$2 ~ /^03(00|02):/ {print $3}')
    [[ $gpu =~ ^[0-9a-f]{4}:[0-9a-f]{4}$ ]] || { echo 'Expected a single GPU for simulated XR.' >&2; exit 2; }
    cat >> "$work/prefix/user.reg" <<XRREG

[Software\\\\Wine\\\\VR]
"state"=dword:00000001
"openxr_vulkan_device_vid"=dword:0000${gpu%:*}
"openxr_vulkan_device_pid"=dword:0000${gpu#*:}
"openxr_vulkan_instance_extensions"="VK_KHR_external_fence_capabilities VK_KHR_external_memory_capabilities VK_KHR_external_semaphore_capabilities VK_KHR_get_physical_device_properties2"
"openxr_vulkan_device_extensions"="VK_KHR_dedicated_allocation VK_KHR_external_fence VK_KHR_external_memory VK_KHR_external_semaphore VK_KHR_get_memory_requirements2 VK_KHR_image_format_list VK_KHR_external_memory_fd VK_KHR_external_semaphore_fd VK_KHR_external_fence_fd"
XRREG
    ln -s ../drive_c "$work/prefix/dosdevices/c:"
    ln -s / "$work/prefix/dosdevices/z:"
    cp -r "$NOVR_PROTON_FILES/share/openxr" "$work/prefix/drive_c/"
    cp "$NOVR_PROTON_FILES/lib/wine/dxvk/x86_64-windows/"{dxgi,d3d11}.dll "$work/player/"
else
    ln -s "$game/NuclearOption_Data" "$work/player/NuclearOption_Data"
fi
for directory in MonoBleedingEdge D3D12; do
    ln -s "$game/$directory" "$work/player/$directory"
done
cp -r "$game/BepInEx/core" "$work/player/BepInEx/"
cp "$plugin" "$work/player/BepInEx/plugins/NOVR/"
sha256sum "$work/player/BepInEx/plugins/NOVR/NOVR.dll" \
    "$game/NuclearOption_Data/Managed/Assembly-CSharp.dll" > "$work/results/input-sha256.txt"
printf 'Unity HUD run %s\n' "$work/results"
export NOVR_THREAD_PROBE="$repo/tools/HudCueChecks/thread-times.py"
export NOVR_PLAYER_GUARD="$repo/tools/HudCueChecks/guard-player.py"
cd "$work/player"
# Keep production game files, the normal Wine prefix, and Steam launch options untouched.
cat > "$work/run-player" <<'PLAYER'
#!/usr/bin/env bash
cd "$NOVR_TEST_WORK/player" || exit 1
# Only the private Wine player inherits this silent output. Do not change
# desktop volume or mute the user's copy of NuclearOption.exe.
sink="novr_test_${NOVR_TEST_WORK##*.}"
if command -v pactl >/dev/null && module=$(pactl load-module module-null-sink \
    "sink_name=$sink" 'sink_properties=device.description=NOVR-test priority.session=1 node.virtual=true'); then
    audio_config_home=${XDG_CONFIG_HOME:-$HOME/.config}
    trap 'XDG_CONFIG_HOME="$audio_config_home" pactl unload-module "$module" || true' EXIT
    export PULSE_SINK="$sink"
    printf '%s\n' "$sink" > "$NOVR_TEST_WORK/results/audio.txt"
else
    if [[ $NOVR_HUD_TEST_PROFILE == mission-replay || ${NOVR_MUSIC_TRACE:-0} == 1 ]]; then exit 2; fi
    # The Unity test listener remains muted even without PulseAudio.
    printf 'Unity listener only\n' > "$NOVR_TEST_WORK/results/audio.txt"
fi
api=-force-d3d11
if [[ ${NOVR_TEST_VULKAN:-0} == 1 ]]; then api=-force-vulkan; fi
player=(wine)
overrides='winhttp=n,b;mscoree,mshtml='
if [[ $NOVR_HUD_TEST_PROFILE == mission-replay ]]; then overrides="$overrides;dxgi,d3d11=n,b"; fi
if [[ $NOVR_PERF_XR == 1 ]]; then
    player=("$NOVR_PROTON_FILES/bin/wine")
    export XDG_CONFIG_HOME="$NOVR_TEST_WORK/xr-config" SIMULATED_ENABLE=1 XRT_COMPOSITOR_NULL=1
    export XRT_METRICS_FILE="$NOVR_TEST_WORK/results/monado.pb"
    if [[ ${NOVR_RAM_METRICS:-0} == 1 ]]; then
        [[ $(stat -f -c %T /dev/shm) == tmpfs ]] || exit 2
        XRT_METRICS_FILE=$(mktemp /dev/shm/novr-metrics.XXXXXXXX) || exit 2
        printf '%s\n' "$XRT_METRICS_FILE" > "$NOVR_TEST_WORK/results/metrics-ram-path.txt"
    fi
    export XRT_METRICS_EARLY_FLUSH=1
    python3 -c "import time; print(time.time_ns()-time.monotonic_ns())" > "$NOVR_TEST_WORK/results/clock-offset-ns.txt"
    unset XR_RUNTIME_JSON
    export XR_LOADER_DEBUG=warn
    export NOVR_WINE_LOG=-all,err+openxr,warn+openxr
    export DXVK_CONFIG="dxgi.hideNvidiaGpu = False"
    if [[ ${NOVR_TEST_DXGI_ONE:-0} == 1 ]]; then DXVK_CONFIG+="; dxgi.maxFrameLatency = 1"; fi
    overrides+=';dxgi,d3d11=n'
fi
if [[ ${NOVR_CPU_THREADS:-0} == 1 ]]; then
    player=(python3 "$NOVR_THREAD_PROBE" "${player[@]}")
fi
if [[ -n ${NOVR_QUEUE_LAYER:-} && $NOVR_PERF_XR == 1 ]]; then
    export VK_ADD_LAYER_PATH="$NOVR_QUEUE_LAYER" VK_INSTANCE_LAYERS=VK_LAYER_NOVR_queue
    export NOVR_QUEUE_DIR="$NOVR_TEST_WORK/results"
fi
game_args=(NuclearOption.exe -screen-fullscreen 0 -screen-width "$NOVR_WINDOW_WIDTH" -screen-height "$NOVR_WINDOW_HEIGHT"
    "$api" -logFile "Z:$NOVR_TEST_WORK/results/Player.log")
if [[ -n ${NOVR_JOB_WORKERS:-} ]]; then
    game_args+=(-job-worker-count "$NOVR_JOB_WORKERS")
fi
if [[ -n ${NOVR_NGFX:-} && $NOVR_PERF_XR == 1 ]]; then
    export NV_AGORA_FORCE_BREAKPAD=-1 DXVK_DEBUG=markers
    export DXVK_CONFIG="$DXVK_CONFIG; dxvk.enableDebugUtils = True"
    mkdir -p "$NOVR_TEST_WORK/results/ngfx"
    player=("$NOVR_NGFX" --activity="GPU Trace Profiler" --exe="${player[0]}" --dir="$PWD"
        --output-dir="$NOVR_TEST_WORK/results/ngfx" --start-after-submits="${NOVR_NGFX_SUBMITS:-32000}"
        --max-duration-ms=150 --limit-to-submits=100 --collect-screenshot=0 --disable-collect-shader-pipelines
        --architecture=Ada --metric-set-name="Throughput Metrics"
        --set-gpu-clocks=unaltered --auto-export --trace-timeout=90 --verbose
        --args="${game_args[*]}")
else
    player+=("${game_args[@]}")
fi
python3 "$NOVR_PLAYER_GUARD" timeout --kill-after=5s "$NOVR_TEST_TIMEOUT" env \
    WINEPREFIX="$NOVR_TEST_WORK/prefix" WINEDLLOVERRIDES="$overrides" WINEDEBUG="${NOVR_WINE_LOG:--all}" \
    NOVR_HUD_RENDER_TEST="Z:$NOVR_TEST_WORK/results" SteamAppId=2168680 SteamGameId=2168680 \
    "${player[@]}" \
    > "$NOVR_TEST_WORK/results/wine.log" 2>&1
code=$?
if [[ $NOVR_PERF_XR == 1 && ${NOVR_RAM_METRICS:-0} == 1 ]]; then
    mv -- "$XRT_METRICS_FILE" "$NOVR_TEST_WORK/results/monado.pb" || exit 2
fi
printf '%s\n' "$code" > "$NOVR_TEST_WORK/results/exit-code.txt"
exit "$code"
PLAYER
chmod +x "$work/run-player"
export NOVR_TEST_WORK="$work"
export NOVR_WINDOW_WIDTH=640 NOVR_WINDOW_HEIGHT=480
display_args=()
xvfb_args=()
if [[ $NOVR_HUD_TEST_PROFILE == mission-gear ]]; then
    NOVR_PERF_WIDTH=${NOVR_PERF_WIDTH:-1920}
    NOVR_PERF_HEIGHT=${NOVR_PERF_HEIGHT:-1080}
fi
if [[ $NOVR_HUD_TEST_PROFILE == mission-perf || $NOVR_HUD_TEST_PROFILE == mission-replay || $NOVR_HUD_TEST_PROFILE == mission-gear ]]; then
    export NOVR_WINDOW_WIDTH="${NOVR_PERF_WIDTH:-3036}" NOVR_WINDOW_HEIGHT="${NOVR_PERF_HEIGHT:-3036}"
    for dimension in "$NOVR_WINDOW_WIDTH" "$NOVR_WINDOW_HEIGHT"; do
        [[ $dimension =~ ^[1-9][0-9]{2,3}$ && $dimension -le 8192 ]] || exit 2
    done
    width=$((NOVR_WINDOW_WIDTH + 128))
    height=$((NOVR_WINDOW_HEIGHT + 128))
    display_args=(--width "$width" --height "$height")
    xvfb_args=(-s "-screen 0 ${width}x${height}x24")
fi
export NOVR_TEST_TIMEOUT=90
if [[ $NOVR_HUD_TEST_PROFILE == mission-replay ]]; then NOVR_TEST_TIMEOUT=2400; fi
if [[ $NOVR_HUD_TEST_PROFILE == mission-perf || $NOVR_HUD_TEST_PROFILE == mission-hud || $NOVR_HUD_TEST_PROFILE == mission-mesh ||
      $NOVR_HUD_TEST_PROFILE == mission-instruments-mesh || $NOVR_HUD_TEST_PROFILE == mission-canvas-emission ||
      $NOVR_HUD_TEST_PROFILE == mission-canvas-style || $NOVR_HUD_TEST_PROFILE == mission-gear ]]; then
    NOVR_TEST_TIMEOUT=180
    if [[ ${NOVR_PERF_SURVEY:-} == *breakdown ]]; then NOVR_TEST_TIMEOUT=270; fi
fi
if [[ ${NOVR_GPU_LOAD:-0} == 1 ]]; then
    command -v nvidia-smi >/dev/null
    TZ=UTC stdbuf -oL nvidia-smi pmon -i 0 -s u -o DT -c "$((NOVR_TEST_TIMEOUT + 20))" > "$work/results/gpu-load.txt" &
    monitor=$!
    trap 'kill "$monitor" 2>/dev/null || true' EXIT
fi
if command -v xvfb-run >/dev/null; then
    xvfb-run -a "${xvfb_args[@]}" "$work/run-player" || true
elif command -v kwin_wayland >/dev/null && command -v dbus-run-session >/dev/null; then
    mkdir -p "$work/kwin-config"
    timeout --kill-after=5s "$((NOVR_TEST_TIMEOUT + 20))" env -u DISPLAY -u WAYLAND_DISPLAY \
        XDG_CONFIG_HOME="$work/kwin-config" dbus-run-session -- \
        kwin_wayland --virtual "${display_args[@]}" --xwayland --no-lockscreen --no-global-shortcuts --no-kactivities \
        --socket "novr-${work##*.}" --exit-with-session "$work/run-player" \
        > "$work/results/display.log" 2>&1 || true
else
    printf 'The fixture requires xvfb-run or kwin_wayland with a virtual display.\n' >&2
    exit 2
fi
code=1
if [[ -f "$work/results/interrupted.txt" ]]; then cat "$work/results/interrupted.txt" >&2; exit 2; fi
if [[ -f "$work/results/exit-code.txt" ]]; then
    read -r code < "$work/results/exit-code.txt"
fi
if [[ -d "$work/results/ngfx" ]]; then
    # ngfx ends the player on export, before normal delivery files are written.
    [[ $code == 0 ]] || exit "$code"
    python3 "$repo/tools/HudCueChecks/ngfx-report.py" "$work/results"
    exit 0
fi
if [[ ${NOVR_CPU_THREADS:-0} == 1 && $code == 0 ]]; then
    grep -q ',UnityGfxDeviceW,' "$work/results/thread-times.csv" || {
        echo "No render worker CPU data. Check the thread probe in wine.log." >&2
        exit 1
    }
fi
if [[ ${NOVR_GPU_LOAD:-0} == 1 && $code == 0 ]]; then
    python3 "$repo/tools/HudCueChecks/gpu-load.py" "$work/results"
fi
if [[ ${NOVR_TEST_FRAME_PROFILE:-0} == 1 && $code == 0 ]]; then
    grep -Eq '\[NOVR.Perf\].*D3D11 cockpit L/R=[1-9][0-9]*/[1-9][0-9]*, .*interval down=' "$work/results/Player.log" || {
        echo "Missing cockpit profiling window with both eye views." >&2
        exit 1
    }
fi
if [[ $NOVR_PERF_XR == 1 && $code == 0 ]]; then
    snapshot_data > "$work/results/data-after.sha256"
    diff -u "$work/results/data-before.sha256" "$work/results/data-after.sha256"
    grep -Fq '[NOVR] Local XR descriptors 1/1' "$work/results/Player.log"
    grep -Fq 'plugins/NOVR/UnitySubsystems/UnityOpenXR/UnitySubsystemsManifest.json' "$work/results/Player.log"
fi
if [[ -f "$work/results/result.txt" ]]; then
    if [[ ${NOVR_CAPTURE_DXVK:-0} == 1 && $code == 0 && $NOVR_PERF_XR == 1 ]]; then
        mkdir "$work/results/dxvk-cache"
        cp "$dxvk_cache/"*.dxvk.{bin,lut} "$work/results/dxvk-cache/"
    fi
    # Keep every capture and log. Only discard runtime files created in this
    # invocation, and only once the isolated Wine player has reported exit.
    if [[ -f "$work/results/exit-code.txt" && ${NOVR_KEEP_TEST_RUNTIME:-0} != 1 ]]; then
        rm -rf -- "${work:?}/prefix" "${work:?}/player" "${work:?}/kwin-config"
    fi
    cat "$work/results/result.txt"
    printf '\n'
else
    printf 'Unity did not report a result. Check Player.log and wine.log in %s.\n' "$work/results" >&2
    exit 1
fi
if [[ $code == 0 && $NOVR_HUD_TEST_PROFILE == mission-perf && ${NOVR_MUSIC_TRACE:-0} == 1 ]]; then
    python3 "$repo/tools/HudCueChecks/check-music.py" "$work/results/Player.log" || exit 1
fi
exit "$code"

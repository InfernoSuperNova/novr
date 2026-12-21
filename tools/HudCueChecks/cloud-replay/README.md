# Cloud sharing trial

This is a private D3D11 multipass diagnostic for simulated eyes (3036 × 3036 by default) with matching projection and rotation. It needs a Release NOVR build, the isolated mission harness, Zig, Wine and a simulated Monado runtime. Set NOVR_MONADO_JSON to the local runtime manifest. For the build only, set NOVR_D3DCOMPILER to a local x64 D3DCompiler_47.dll. The helper compiles the three NOVR shaders in a private Wine prefix and embeds their bytecode in CloudReplay.dll. Only stage CloudReplay.dll. Keep the compiler directory and its DLL symlink out of any package.

Run from the repository root. Rebuild the native module after editing any HLSL file. Rebuild NOVR.dll with the matching native interface.

```bash
bash tools/HudCueChecks/cloud-replay/d3d11/build.sh "$PWD/build-output/cloud-trial"
unset NOVR_D3DCOMPILER
export NOVR_REBUILD_DLL="$PWD/build-output/cloud-trial/CloudReplay.dll"
export NOVR_HUD_WORK_BASE="$PWD/build-output"
export NOVR_STEREO_DETAIL=1 NOVR_TERRAIN_RUNTIME=startup NOVR_CLEAR_AIR=1
export NOVR_COCKPIT_OCCLUSION=1 NOVR_PERF_WIDTH=1920 NOVR_PERF_HEIGHT=1080
export U_PACING_APP_USE_MIN_FRAME_PERIOD=1 NOVR_INTERLEAVE=1 NOVR_CLOUD_SHARE=1
NOVR_PERF_SURVEY=cloudrebuild bash tools/HudCueChecks/run-unity.sh mission-perf
for arm in reference active; do
    NOVR_SIMULATED_MOTION=1 NOVR_REBUILD_LIVE="$arm" bash tools/HudCueChecks/run-unity.sh mission-perf
done
```

Both arms trace 380 × 380 rays on a rotating four-phase grid and reconstruct a 759 × 759 cloud texture. The active arm ends right-eye rays early only for sky shared with the left eye. It uses the current left sample at that phase, with negative history alpha indicating invalid coverage. The right eye retains its own history and original depth for reconstruction and composition. The temporary trace depth contains valid values only at the stock ray shader's Load coordinates. Recheck that shader and the viewport before using another game build or resolution.

Run `python3 tools/HudCueChecks/check-color-trial.py --review RESULTS` for the frozen comparison. Check the pass sequence, dispatch counts, right-only sky and both eye images. The review option allows differences for visual inspection. For the moving runs, compare input hashes, XR policies, GPU means, and `python3 tools/HudCueChecks/monado-frames.py RESULTS` for each arm. The initial frozen-run summary precedes the actual A/B windows in cloudrebuild-costs.txt.

Unset NOVR_CLOUD_SHARE to compare stock against interleaved reconstruction instead. The two comparisons have different baselines. No test here establishes quality during cloud entry or with asymmetric headset projections.

## Direct depth comparison

Set `NOVR_CLOUD_DIRECT=1` alongside both sharing and interleaving to compare staged depth against a native shader resource view of the same depth attachment. Both arms share sky. The checked builds use the same native module for reference and active runs. Rebuild the DLL after changes to the command payload.

For this diagnostic, the graph owns the source texture and declares a read in each consuming pass. The plugin retains the view until readback drains the command queue. The cache assumes that a pooled RenderTexture keeps its backing store throughout a fixed-resolution trial. Before using this outside the harness, handle recreation, resize and device lifecycle explicitly. Check `rebuild.txt` for dispatch counts and view churn. A successful moving active run should have three direct dispatches per shared frame. A reference run should have zero. Compare raw alpha at the same phase with the frozen checker, since counters alone cannot detect a stale texture.

### Full-grid depth storage trial

For a matched 3036² sky sweep with sharing always active, set
`NOVR_TEST_SKY_ANGLE=0` and compare `NOVR_TEST_DEPTH_STORAGE=0` with
`NOVR_TEST_DEPTH_STORAGE=1`. The latter requires the isolated mission-perf
profile and unpadded full-grid textures. Each plugin command checks the
current native resource address. The cache holds a D3D11 view per resource
until teardown, so a pooled Unity wrapper changing backing storage cannot
silently reuse an old binding. More than 16 resources fails the trial.
This path still incurs Unity native pointer queries and requires an SRV-compatible
depth attachment. It has no in-game setting.

Use `gpu-passes.py` with `NOVR_GPU_TIMERS=1` to inspect stereo cloud pass
costs by elevation. Sharing includes both reconstruction passes and mask
preparation. The stock cloud depth pass is separate. Use timer-free runs
with `compare-flights.py` for delivery. To check visibility run a separate
moving `NOVR_PERF_SURVEY=cloudhistory` on Heartland with cockpit coverage,
overcast and `NOVR_TEST_CLOUD_MIRROR=1` for exact shader depth capture.
Run `motion.py --check-coverage RESULTS` to check eye-exclusive samples,
reconstruction and right-eye terrain protection.

## Adaptive overcast experiment

Use the direct depth setup above with NOVR_PERF_OVERCAST=1. In moving
active mode, compare NOVR_CLOUD_ADAPTIVE=0 and 1 with NOVR_GPU_TIMERS=1.
Run gpu-passes.py on both directories. The control is the shared-sky
interleaved path. The adaptive arm replaces it with independent 190² traces,
a luminance, opacity and depth classifier, a masked 759² stock trace and a
merge per eye. The second trace still launches over the full viewport.
Do not treat the comparison as the isolated cost of the classifier.

For a frozen stock comparison, unset NOVR_REBUILD_LIVE, NOVR_SIMULATED_MOTION
and NOVR_GPU_TIMERS and run NOVR_PERF_SURVEY=cloudrebuild with the adaptive
flag on. Use check-color-trial.py --review and inspect both eye captures.
The direct trial needs the updated native module including Adaptive.hlsl.

## Opt-in NOVR runtime

Build the cloud DLL using the command above and the Release plugin from the same checkout. The native module is optional. Stage only CloudReplay.dll beside NOVR.dll in BepInEx/plugins/NOVR. The configuration switch is Experimental Cloud Reconstruction in Performance. The plugin uses separate private staging textures and does not retain native pointers to Unity's transient scene depth. The full High path supports 2160, 2480 and 3036 square eyes with matching RTHandle extents. The 2160² and 2480² full grids also accept a 2560-wide allocation from a 1440p desktop mirror at the same height as the eye. Sparse mode excludes 2480. Build 27560655 can request an extra transmittance texture. The mask cannot reconstruct that texture, so NOVR keeps per-eye raymarching when it is present. Different projections get independent per-eye traces by default. Experimental Horizontal Cloud Sharing requires a module exporting horizontal_sky_version 3 (explicit FLOAT texture views) and the full grid. It handles parallel views differing only in horizontal scale or center, with a scale ratio from 0.5 to 2. The shader interpolates two left samples only when both are clear and the right sample is sky. The first test used 3036² with a wider right eye. Canted views, incompatible layouts and older modules retain separate traces. The adaptive shader, direct pooled views and extinction sharing remain diagnostic only.

The experimental full High trial uses a single same-frame sky texture with modules exporting
`shared_grid_init`. Unity composites the original left cloud image. The first
dispatch stores visible sky for the second eye. The mask and the right eye
read that texture, and the second eye writes only its own output. Sparse
reconstruction and older modules retain the two histories and staging texture.
At 3036² this removes two 759² RGBA16F native textures (8.79 MiB total before
alignment). Use `NOVR_TEST_SINGLE_SKY=0` for the old path with a new module,
or `1` to enable and require the new path in mission-perf. Leave it unset for normal gameplay until the long frame intervals in the trial are understood. Check `single sky` in result.txt.

For a moving simulated runtime test use the following after setting NOVR_REBUILD_DLL, NOVR_MONADO_JSON and the performance flags above.

```bash
unset NOVR_PERF_SURVEY NOVR_REBUILD_LIVE NOVR_TEST_CLOUD_SPACING
unset NOVR_INTERLEAVE NOVR_CLOUD_SHARE NOVR_CLOUD_DIRECT
export NOVR_SIMULATED_MOTION=1
for mode in missing active restart loss; do
    NOVR_CLOUD_RUNTIME="$mode" bash tools/HudCueChecks/run-unity.sh mission-perf
done
```

The launcher writes the actual config to its isolated prefix and places the native module in the plugin directory. Missing omits the DLL and checks for stock rendering. Restart toggles the config off then on, while loss releases the private depth texture. Both disruptions happen before measurement. The probe checks for recovery and verifies both eyes during measurement and the native dispatch count after a readback fence. Set NOVR_SIMULATED_WIDE_RIGHT=1 to require zero cross-eye reuse or NOVR_SIMULATED_EYE_SIZE=2400 with NOVR_CLOUD_RUNTIME=unsupported to require stock fallback.

### Sky-to-ground performance trial

Rebuild the private simulated runtime with `build-simulated-xr.sh`. For a
60-second matched forward flight use `NOVR_SIMULATED_SKY_SWEEP=1`,
`NOVR_SIMULATED_LOOK_DOWN=0`, `NOVR_SIMULATED_MOTION=1`, `NOVR_MATCH_ROUTE=1`
and `NOVR_SUSTAINED=1`. Keep all other scene, performance, timing and headset
settings identical. The six-second yaw cycle now includes one pitch cycle
from +50° to −50°. Use the timer-free flight profile.

Run these three arms sequentially in isolated players.

1. Stock stereo clouds. Unset `NOVR_CLOUD_RUNTIME` and `NOVR_CLOUD_FULL_GRID`.
2. Always share eligible sky. Use `NOVR_CLOUD_RUNTIME=active`,
   `NOVR_CLOUD_FULL_GRID=1`, `NOVR_TEST_SKY_ANGLE=0` and the native module.
3. Keep those settings and set `NOVR_TEST_SKY_ANGLE=1`. The first eye
   selects stock stereo for both eyes below about −27° and restores
   sharing above about −17°. The module stays allocated across transitions.

Run `python3 tools/HudCueChecks/compare-flights.py CONTROL_RESULTS TRIAL_RESULTS`.
The analyzer checks the actual sweep, paired command counts, and agreement
with the expected time in each mode. It reports Unity frame intervals around
the 20 threshold crossings separately from unique compositor FPS. This
trial measures delivery and cannot establish visual stability in a headset.

### Testing queued command lifetime without a GPU

With the generated shader includes from the D3D11 build in
`$CLOUD_BUILD_DIR/compiler`, compile the CPU test from the repository root.
It includes the same callback source as the module and substitutes a
mock D3D11 context. It never creates a graphics device.

```sh
zig cc -target x86_64-windows-gnu -O2 -I"$CLOUD_BUILD_DIR/compiler" \
  tools/HudCueChecks/cloud-replay/d3d11/check-lifetime.c \
  -o "$CLOUD_BUILD_DIR/check-lifetime.exe"
env -u DISPLAY -u WAYLAND_DISPLAY WINEDEBUG=-all \
  WINEPREFIX="$(realpath "$CLOUD_BUILD_DIR")/test-prefix" \
  WINEDLLOVERRIDES='mscoree,mshtml,d3d11,dxgi,vulkan-1=' \
  wine "$CLOUD_BUILD_DIR/check-lifetime.exe"
```

The test queues three commands, closes the renderer, reopens it and
delivers the old left, right and mask callbacks. Expect zero stale draws.
It also tests current draws, depth-view reference counts and a close
that overlaps a paused dispatch. The runtime still needs the Unity
readback fence before releasing render textures. These checks cannot
establish safe live XR resizing or validate driver behaviour.

### Checking D3D11 texture interpretation

Build the small standalone test from the repository root with
`zig cc -target x86_64-windows-gnu -O2 tools/HudCueChecks/cloud-replay/d3d11/check-views.c -ld3d11 -o check-views.exe`.
Run `check-views.exe CloudReplay.dll` with the DLL beside it. It dispatches
the actual embedded shader for typeless and FLOAT surfaces with both initialization paths when available. The captured
2480² example interpolates opacity 0.409912 toward zero at fraction 0.418533.
Expect about 0.23835, HDR red about 1.163 and protected alpha 0.5.
A straight copy alone cannot detect an inferred UNORM view.

Use `check-views.exe CloudReplay.dll --restart` for a delayed delivery
test against the compiled module. This queues three poses, closes and
reopens the renderer on the same textures, then delivers the old callbacks.
It requires zero stale dispatches and three fresh ones before checking
the resulting pixels. On Linux, place Proton's x64 DXVK dxgi.dll and
d3d11.dll beside the test executable. For a CPU-only run, set both
`VK_DRIVER_FILES` and `VK_ICD_FILENAMES` to the local Mesa lvp ICD JSON,
`DXVK_FILTER_DEVICE_NAME=llvmpipe`, `LIBGL_ALWAYS_SOFTWARE=1` and
`WINEDLLOVERRIDES='mscoree,mshtml=;dxgi,d3d11=n'` in the isolated Wine
process. Verify the selected driver in the DXVK log. This is a functional
test with no frame-time comparison.

For moving horizontal sharing captures with shader depth run
`python3 tools/HudCueChecks/cloud-replay/motion.py --check-coverage --check-interpolation RESULTS`.
The interpolation check compares each shared opacity against its two
independent left-eye samples. It also reports how many mismatches match
interpolation of the encoded half bits. Both checks must pass.

For a 2560×1440 mirror with 3036² runtime recommendation use
`NOVR_TEST_URP_SCALE=0.71146 NOVR_EXPECT_EYE_SIZE=2160 NOVR_PERF_WIDTH=2560 NOVR_PERF_HEIGHT=1440`.
Use the full High grid with matching projections. The default path supports
a 2560×2160 RTHandle. For 2480² use `NOVR_TEST_URP_SCALE=0.81686 NOVR_EXPECT_EYE_SIZE=2480` with the same mirror. For a negative control set
`NOVR_TEST_CLOUD_MIRROR=0 NOVR_CLOUD_RUNTIME=unsupported` with native timers off.
For the motion capture set `NOVR_TEST_CLOUD_MIRROR=1 NOVR_CLOUD_RUNTIME=active`
with `NOVR_PERF_SURVEY=cloudhistory` and run motion.py --check-coverage.
This comparison requires exact GPU depth and checks that protected pixels
retain the right trace and shared sky receives the matching left texel.

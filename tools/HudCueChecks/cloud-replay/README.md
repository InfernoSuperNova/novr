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

Build the cloud DLL using the command above and the Release plugin from the same checkout. The native module is optional. Stage only CloudReplay.dll beside NOVR.dll in BepInEx/plugins/NOVR. The configuration switch is Experimental Cloud Reconstruction in Performance. The plugin uses separate private staging textures and does not retain native pointers to Unity's transient scene depth. The full High path supports 2160, 2480 and 3036 square eyes with matching RTHandle extents. The 2160² full grid also accepts a 2560×2160 allocation from a 1440p desktop mirror. Sparse mode excludes 2480. Build 27560655 can request an extra transmittance texture. The mask cannot reconstruct that texture, so NOVR keeps per-eye raymarching when it is present. Different projections get independent per-eye traces by default. Experimental Horizontal Cloud Sharing requires a module exporting horizontal_sky_version 3 (explicit FLOAT texture views) and the full grid. It handles parallel views differing only in horizontal scale or center, with a scale ratio from 0.5 to 2. The shader interpolates two left samples only when both are clear and the right sample is sky. The first test used 3036² with a wider right eye. Canted views, incompatible layouts and older modules retain separate traces. The adaptive shader, direct pooled views and extinction sharing remain diagnostic only.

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

### Checking D3D11 texture interpretation

Build the small standalone test from the repository root with
`zig cc -target x86_64-windows-gnu -O2 tools/HudCueChecks/cloud-replay/d3d11/check-views.c -ld3d11 -o check-views.exe`.
Run `check-views.exe CloudReplay.dll` with the DLL beside it. It dispatches
the actual embedded shader for typeless and FLOAT surfaces. The captured
2480² example interpolates opacity 0.409912 toward zero at fraction 0.418533.
Expect about 0.23835, HDR red about 1.163 and protected alpha 0.5.
A straight copy alone cannot detect an inferred UNORM view.

For moving horizontal sharing captures with shader depth run
`python3 tools/HudCueChecks/cloud-replay/motion.py --check-coverage --check-interpolation RESULTS`.
The interpolation check compares each shared opacity against its two
independent left-eye samples. It also reports how many mismatches match
interpolation of the encoded half bits. Both checks must pass.

For a 2560×1440 mirror with 3036² runtime recommendation use
`NOVR_TEST_URP_SCALE=0.71146 NOVR_EXPECT_EYE_SIZE=2160 NOVR_PERF_WIDTH=2560 NOVR_PERF_HEIGHT=1440`.
Use the full High grid with matching projections. The default path supports
a 2560×2160 RTHandle. For a negative control set
`NOVR_TEST_CLOUD_MIRROR=0 NOVR_CLOUD_RUNTIME=unsupported` with native timers off.
For the motion capture set `NOVR_TEST_CLOUD_MIRROR=1 NOVR_CLOUD_RUNTIME=active`
with `NOVR_PERF_SURVEY=cloudhistory` and run motion.py --check-coverage.
This comparison requires exact GPU depth and checks that protected pixels
retain the right trace and shared sky receives the matching left texel.

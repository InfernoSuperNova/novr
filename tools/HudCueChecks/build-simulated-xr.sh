#!/usr/bin/env bash
# Build a process-local Monado runtime. No installation or changes to active_runtime.json.
set -euo pipefail
source_repo=${1:?Pass a local Monado Git repository}
script_dir=$(cd -- "$(dirname -- "$0")" && pwd)
revision=81e02d336aa70578f3479dc5ecf2d567d5157a31
work=$(mktemp -d "${TMPDIR:-/tmp}/novr-monado.XXXXXXXX")
echo "Building Monado in $work" >&2
git -C "$source_repo" archive "$revision" | tar -xf - -C "$work"
cd "$work"
# Optional diagnostic for delayed GPU completion notifications. Preserve
# the signal requirement and original path when the switch is absent.
multi=src/xrt/compositor/multi/comp_multi_compositor.c
test "$(grep -c 'int64_t timeout_ns = 100 \* U_TIME_1MS_IN_NS;' "$multi")" = 2
test "$(grep -c 'U_LOG_W("Waiting on client .*timed out > 100ms!' "$multi")" = 2
sed -i '/int64_t timeout_ns = 100 \* U_TIME_1MS_IN_NS;/a\
        const char *poll = getenv("NOVR_SIMULATED_GPU_POLL");\
        if (poll && strcmp(poll, "1") == 0) { timeout_ns = 0; }
        /U_LOG_W("Waiting on client .*timed out > 100ms!/i\
        if (timeout_ns == 0) { os_nanosleep(250000); continue; }
        /mc->wait_thread.alive = true;/i\
        const char *poll = getenv("NOVR_SIMULATED_GPU_POLL");\
        if (poll && strcmp(poll, "1") == 0) { U_LOG_W("NOVR simulated GPU polling enabled"); }' "$multi"
# The null compositor defaults to 320x240 at 20 Hz. Model the observed swapchain
# dimensions and allow a 120 Hz ceiling for benchmarks above 90 Hz.
sed -i -E 's/(MAX_VIEW_(WIDTH|HEIGHT) = )[0-9]+/\18192/;s@U_TIME_1S_IN_NS / 20;.*@U_TIME_1S_IN_NS / 120;@' src/xrt/compositor/null/null_compositor.c
# A square eye target independent of the mirror window.
sed -i '/^static const uint64_t RECOMMENDED_VIEW_WIDTH =/c DEBUG_GET_ONCE_NUM_OPTION(novr_eye, "NOVR_SIMULATED_EYE_SIZE", 3036)
         /^static const uint64_t RECOMMENDED_VIEW_HEIGHT =/d
         s/RECOMMENDED_VIEW_WIDTH;/debug_get_num_option_novr_eye();/
         s/RECOMMENDED_VIEW_HEIGHT;/debug_get_num_option_novr_eye();/' src/xrt/compositor/null/null_compositor.c
sed -i 's/SIMULATED_MOVEMENT_WOBBLE/SIMULATED_MOVEMENT_STATIONARY/' src/xrt/targets/common/target_builder_simulated.c
# Optional six-second sweep, sampled at the predicted view timestamp.
sed -i '/#include <stdio.h>/a #include <stdlib.h>\n#include <string.h>
/hmd->pose = hmd->center;/a\
        const char *motion = getenv("NOVR_SIMULATED_MOTION");\
        if (motion && strcmp(motion, "1") == 0) {\
            struct xrt_pose sweep = XRT_POSE_IDENTITY;\
            const struct xrt_vec3 up = {0, 1, 0}, right = {1, 0, 0};\
            const double phase = time_s * M_PI / 3;\
            struct xrt_quat yaw, pitch;\
            const char *ground = getenv("NOVR_SIMULATED_LOOK_DOWN");\
            const bool down = ground && strcmp(ground, "1") == 0;\
            math_quat_from_angle_vector((down ? M_PI / 2 : 0) + 0.6981317 * sin(phase), &up, &yaw);\
            const char *sky = getenv("NOVR_SIMULATED_SKY_SWEEP");\
            const bool crossing = !down && sky && strcmp(sky, "1") == 0;\
            math_quat_from_angle_vector(crossing ? 0.8726646 * sin(phase) : (down ? -M_PI / 4 : 0) + 0.2094395 * sin(phase * 2), &right, &pitch);\
            math_quat_rotate(&yaw, &pitch, &sweep.orientation);\
            sweep.position.x = 0.05 * sin(phase);\
            math_pose_transform(&hmd->center, &sweep, &hmd->pose);\
        }' src/xrt/drivers/simulated/simulated_hmd.c
# Deliberately widen only the second eye to catch first-eye-only culling.
sed -i '/ret = u_device_setup_split_side_by_side/a\
        const char *wide = getenv("NOVR_SIMULATED_WIDE_RIGHT");\
        if (wide && strcmp(wide, "1") == 0)\
            hmd->base.hmd->distortion.fov[1].angle_right = 70.0f * (M_PI / 180.0f);' src/xrt/drivers/simulated/simulated_hmd.c
# NOVR_SIMULATED_STEAM_LINK uses the 90 Hz headset's measured OpenVR
# tangents, independently of the runtime clock selected for headroom tests.
sed -i '/ret = u_device_setup_split_side_by_side/a\
        const char *link = getenv("NOVR_SIMULATED_STEAM_LINK");\
        if (link && strcmp(link, "1") == 0) {\
            const float angle = atanf(1.2795274f);\
            const struct xrt_fov fov = {-angle, angle, angle, -angle};\
            hmd->base.hmd->distortion.fov[0] = hmd->base.hmd->distortion.fov[1] = fov;\
        }' src/xrt/drivers/simulated/simulated_hmd.c
sed -i '/^DEBUG_GET_ONCE_NUM_OPTION(novr_eye/a DEBUG_GET_ONCE_NUM_OPTION(novr_hz, "NOVR_SIMULATED_HZ", 120)
        s@U_TIME_1S_IN_NS / 120;@U_TIME_1S_IN_NS / (debug_get_num_option_novr_hz() == 90 ? 90 : 120);@' src/xrt/compositor/null/null_compositor.c
# Unlike a real display the null compositor never reports vblank back to
# the fake pacer. An early wake can otherwise latch the same slot repeatedly.
sed -i '/int64_t desired_present_time_ns = predict_next_frame_present_time(ft, now_ns);/a ft->last_present_time_ns = desired_present_time_ns;' src/xrt/auxiliary/util/u_pacing_compositor_fake.c
# The in-process runtime has no service main to open Monado's metrics writer.
sed -i -e '/#include "util\/u_misc.h"/a #include "util/u_metrics.h"' \
    -e '/return comp_multi_create_system_compositor/i u_metrics_init();' \
    -e '/u_pc_destroy(\&c->upc);/a u_metrics_close();' src/xrt/compositor/null/null_compositor.c
# This revision links comp_main unconditionally in the in-process runtime.
sed -i '/^[[:space:]]*comp_main$/d' src/xrt/targets/openxr/CMakeLists.txt
mapfile -t flags < <(grep -oE 'option(_with_deps)?\(XRT_BUILD_DRIVER_[A-Z_0-9]+' CMakeLists.txt |
    cut -d '(' -f2 | grep -v SIMULATED | sed 's/^/-D/;s/$/=OFF/')
if [[ ${NOVR_TRACE_COMPOSITOR:-0} == 1 ]]; then
    python3 "$script_dir/trace-compositor.py"
fi
cmake -GNinja -B build -DCMAKE_BUILD_TYPE=Release -DCMAKE_INSTALL_PREFIX="$PWD/install" \
    -DXRT_HAVE_SYSTEM_CJSON=OFF -DXRT_HAVE_OPENCV=OFF -DXRT_FEATURE_SERVICE=OFF \
    -DXRT_MODULE_COMPOSITOR_MAIN=OFF -DXRT_MODULE_COMPOSITOR_NULL=ON \
    -DXRT_BUILD_SAMPLES=OFF -DXRT_FEATURE_STEAMVR_PLUGIN=OFF -DBUILD_TESTING=OFF \
    "${flags[@]}" >&2
ninja -C build -j4 openxr_monado >&2
echo "$PWD/build/openxr_monado-dev.json"

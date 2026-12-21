// Background observer only. No overlay, pose polling or graphics submission.
#include <openvr/openvr.h>
#include <chrono>
#include <cstdio>
#include <thread>
#include <initializer_list>

// Report coarse headset elevation only. The game may rotate the aircraft
// or apply a head-turn multiplier, so this is not world-camera pitch.
static const char *elevation(const vr::TrackedDevicePose_t &pose) {
    if (!pose.bPoseIsValid || !pose.bDeviceIsConnected) return "unknown";
    const auto &m=pose.mDeviceToAbsoluteTracking.m;
    const float y=-m[1][2]; // OpenVR forward is -Z
    if (!(y>=-1.001f && y<=1.001f)) return "unknown";
    constexpr float sin15=0.258819f;
    return y>sin15 ? "up" : y< -sin15 ? "down" : "level";
}

int main() {
    vr::EVRInitError err = vr::VRInitError_None;
    auto system = vr::VR_Init(&err, vr::VRApplication_Background);
    if (!system) {
        std::fprintf(stderr, "%s\n", vr::VR_GetVRInitErrorAsEnglishDescription(err));
        return 1;
    }
    auto compositor = vr::VRCompositor();
    if (!compositor || !compositor->GetCurrentSceneFocusProcess()) {
        std::fprintf(stderr, "No active compositor scene\n");
        vr::VR_Shutdown();
        return 2;
    }
    auto pid = compositor->GetCurrentSceneFocusProcess();
    auto hz = system->GetFloatTrackedDeviceProperty(vr::k_unTrackedDeviceIndex_Hmd, vr::Prop_DisplayFrequency_Float);
    std::fprintf(stderr,"scene pid=%u refresh=%.2f Hz\n", pid, hz);
    for (auto eye : {vr::Eye_Left, vr::Eye_Right}) {
        float left, right, top, bottom;
        system->GetProjectionRaw(eye,&left,&right,&top,&bottom);
        auto m = system->GetEyeToHeadTransform(eye);
        std::fprintf(stderr,"eye=%d raw=%.7f %.7f %.7f %.7f forward=%.7f %.7f %.7f\n",
                     int(eye),left,right,top,bottom,m.m[0][2],m.m[1][2],m.m[2][2]);
    }
    std::puts("index,vsync_s,presents,missed,dropped,flags,pre_ms,post_ms,total_ms,compositor_ms,client_ms,elevation");
    uint32_t last=0;
    for (int pass=0; pass<=120; pass++) {
        if (pass) std::this_thread::sleep_for(std::chrono::milliseconds(100));
        if (compositor->GetCurrentSceneFocusProcess()!=pid) break;
        vr::Compositor_FrameTiming frames[48]{};
        frames[0].m_nSize=sizeof(frames[0]);
        auto n=compositor->GetFrameTimings(frames,48);
        // Leave a few entries for the compositor to finalize presentation counts.
        for (uint32_t i=0; i+4<n; ++i) {
            const auto &f=frames[i];
            if (f.m_nFrameIndex<=last) continue;
            last=f.m_nFrameIndex;
            if (!pass) continue;
            std::printf("%u,%.9f,%u,%u,%u,%u,%.4f,%.4f,%.4f,%.4f,%.4f,%s\n", last,
                f.m_flSystemTimeInSeconds,f.m_nNumFramePresents,f.m_nNumMisPresented,
                f.m_nNumDroppedFrames,f.m_nReprojectionFlags,f.m_flPreSubmitGpuMs,
                f.m_flPostSubmitGpuMs,f.m_flTotalRenderGpuMs,f.m_flCompositorRenderGpuMs,
                f.m_flClientFrameIntervalMs,elevation(f.m_HmdPose));
        }
    }
    vr::VR_Shutdown();
    return last ? 0 : 3;
}

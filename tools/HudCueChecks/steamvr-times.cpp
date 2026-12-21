// Background observer only. No overlay, pose polling or graphics submission.
#include <openvr/openvr.h>
#include <chrono>
#include <cstdio>
#include <thread>
#include <initializer_list>
#include <cmath>
#include <cstring>
#include <fstream>
#include <string>
#include <strings.h>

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

static bool gameScene(uint32_t pid) {
    std::ifstream comm("/proc/"+std::to_string(pid)+"/comm");
    std::string name;
    return std::getline(comm,name) && (!strcasecmp(name.c_str(),"NuclearOption.e") ||
        !strcasecmp(name.c_str(),"NuclearOption") || !strcasecmp(name.c_str(),"NuclearOption.exe"));
}

int main(int argc, char **argv) {
    const bool flight = argc == 2 && !std::strcmp(argv[1],"--flight");
    if (argc != 1 && !flight) return 64;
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
    if (flight) {
        std::fprintf(stderr,"flight requested=60s\n");
        if (!gameScene(pid) || !std::isfinite(hz) || hz<=0) {
            std::fprintf(stderr,"Expected Nuclear Option as active scene with known refresh\n");
            vr::VR_Shutdown();
            return 2;
        }
    }
    for (auto eye : {vr::Eye_Left, vr::Eye_Right}) {
        float left, right, top, bottom;
        system->GetProjectionRaw(eye,&left,&right,&top,&bottom);
        auto m = system->GetEyeToHeadTransform(eye);
        std::fprintf(stderr,"eye=%d raw=%.7f %.7f %.7f %.7f forward=%.7f %.7f %.7f\n",
                     int(eye),left,right,top,bottom,m.m[0][2],m.m[1][2],m.m[2][2]);
    }
    std::puts("index,vsync_s,presents,missed,dropped,flags,pre_ms,post_ms,total_ms,compositor_ms,client_ms,elevation");
    uint32_t last=0;
    bool complete=false;
    double first=0;
    unsigned count=0;
    auto deadline=std::chrono::steady_clock::now()+std::chrono::seconds(flight ? 70 : 22);
    while (!complete && std::chrono::steady_clock::now()<deadline) {
        if (last) std::this_thread::sleep_for(std::chrono::milliseconds(100));
        if (compositor->GetCurrentSceneFocusProcess()!=pid) break;
        if (flight && system->GetFloatTrackedDeviceProperty(vr::k_unTrackedDeviceIndex_Hmd,
                vr::Prop_DisplayFrequency_Float)!=hz) break;
        vr::Compositor_FrameTiming frames[48]{};
        frames[0].m_nSize=sizeof(frames[0]);
        auto n=compositor->GetFrameTimings(frames,48);
        if (!last) {
            if (n) last=frames[n-1].m_nFrameIndex;
            if (!last) std::this_thread::sleep_for(std::chrono::milliseconds(100));
            continue;
        }
        // Leave a few entries for the compositor to finalize presentation counts.
        for (uint32_t i=0; i+4<n; ++i) {
            const auto &f=frames[i];
            if (f.m_nFrameIndex<=last) continue;
            if (f.m_nFrameIndex!=last+1) {
                std::fprintf(stderr,"Missed record after %u\n",last);
                vr::VR_Shutdown();
                return 3;
            }
            last=f.m_nFrameIndex;
            if (!count++) first=f.m_flSystemTimeInSeconds;
            std::printf("%u,%.9f,%u,%u,%u,%u,%.4f,%.4f,%.4f,%.4f,%.4f,%s\n", last,
                f.m_flSystemTimeInSeconds,f.m_nNumFramePresents,f.m_nNumMisPresented,
                f.m_nNumDroppedFrames,f.m_nReprojectionFlags,f.m_flPreSubmitGpuMs,
                f.m_flPostSubmitGpuMs,f.m_flTotalRenderGpuMs,f.m_flCompositorRenderGpuMs,
                f.m_flClientFrameIntervalMs,elevation(f.m_HmdPose));
            if (f.m_flSystemTimeInSeconds-first >= (flight ? 60. : 12.)) {
                complete=true;
                break;
            }
        }
    }
    complete=complete && compositor->GetCurrentSceneFocusProcess()==pid &&
        (!flight || gameScene(pid)) && !std::fflush(stdout) && !std::ferror(stdout);
    std::fprintf(stderr,"%s records=%u\n",complete ? "complete" : "interrupted",count);
    vr::VR_Shutdown();
    return complete ? 0 : 3;
}

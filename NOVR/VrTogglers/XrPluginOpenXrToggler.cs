using UnityEngine;
using UnityEngine.XR.Management;
using UnityEngine.XR.OpenXR;

namespace NOVR.VrTogglers;

public class XrPluginOpenXrToggler : XrPluginToggler
{
    // Controller profile bootstrap now always runs via the
    // OpenXRLoaderBase.RequestOpenXRFeatures prefix in
    // OpenXRInteractionProfilePatches, so SetUp needs no special handling.

    protected override XRLoader CreateLoader()
    {
        OpenXrControllerProfileBootstrap.ConfigureVulkanCompatibility();
        if (System.Environment.GetEnvironmentVariable("NOVR_TEST_INPUT_WAIT") == "1" &&
            !string.IsNullOrEmpty(System.Environment.GetEnvironmentVariable("NOVR_HUD_RENDER_TEST")) &&
            OpenXRSettings.Instance is { } settings)
            settings.latencyOptimization = OpenXRSettings.LatencyOptimization.PrioritizeInputPolling;
        var xrLoader = ScriptableObject.CreateInstance<OpenXRLoader>();
        return xrLoader;
    }
}

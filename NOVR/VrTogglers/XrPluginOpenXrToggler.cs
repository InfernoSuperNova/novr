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
        var xrLoader = ScriptableObject.CreateInstance<OpenXRLoader>();
        return xrLoader;
    }
}

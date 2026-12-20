using System.Reflection;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.Universal;

namespace NOVR.VrCamera;

/// <summary>
/// Fixes a Unity 6 URP 17 RTHandle pool hash-mismatch bug in stereo VR:
/// stacked cameras (<c>NOVR Main Camera</c> and <c>TargetCamera(Clone)</c>/<c>LandingCam</c>
/// with <c>targetCamUICamera</c>) share static <c>UniversalRenderer.m_RenderGraphCameraColorHandles</c>
/// and <c>m_RenderGraphCameraDepthHandle</c>. When <c>RenderingUtils.ReAllocateHandleIfNeeded</c>
/// evicts a VR render target into <c>RTHandleResourcePool</c>, it computes the pool key via
/// <c>RTHandleResourcePool.CreateTextureDesc</c>, which hardcodes <c>vrUsage = VRTextureUsage.None</c>;
/// subsequent lookups use <c>UniversalRenderer.GetTextureDesc</c>, which preserves <c>desc.vrUsage</c>.
/// The mismatch causes 100% pool misses and full-resolution MSAA VR render-target reallocation
/// every time <c>TargetCamera</c> renders. Preserving <c>desc.vrUsage</c> restores pool hits.
/// </summary>
[HarmonyPatch]
internal static class RTHandlePoolVrUsagePatch
{
    private static readonly MethodBase? CachedTargetMethod = ResolveTargetMethod();
    private static bool _loggedMissingTarget;

    private static MethodBase? ResolveTargetMethod()
    {
        var poolType = typeof(UniversalRenderPipeline).Assembly.GetType(
            "UnityEngine.Rendering.Universal.RTHandleResourcePool");
        if (poolType == null)
            return null;

        return AccessTools.Method(
            poolType,
            "CreateTextureDesc",
            new[]
            {
                typeof(RenderTextureDescriptor),
                typeof(TextureSizeMode),
                typeof(int),
                typeof(float),
                typeof(FilterMode),
                typeof(TextureWrapMode),
                typeof(string),
            });
    }

    [HarmonyPrepare]
    private static bool Prepare()
    {
        if (CachedTargetMethod != null)
            return true;

        if (!_loggedMissingTarget)
        {
            _loggedMissingTarget = true;
            Debug.LogWarning("[NOVR.Perf] Skipping RTHandlePoolVrUsagePatch: UnityEngine.Rendering.Universal.RTHandleResourcePool.CreateTextureDesc not found.");
        }

        return false;
    }

    [HarmonyTargetMethod]
    private static MethodBase? TargetMethod() => CachedTargetMethod;

    [HarmonyPostfix]
    private static void Postfix(RenderTextureDescriptor desc, ref TextureDesc __result)
    {
        __result.vrUsage = desc.vrUsage;
    }
}

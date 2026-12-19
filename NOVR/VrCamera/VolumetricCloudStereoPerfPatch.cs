using System;
using System.Reflection;
using HarmonyLib;
using NuclearOption.Effects.VolumetricClouds;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.Universal;
using UnityEngine.XR;

namespace NOVR.VrCamera;

// In multi-pass stereo VR, URP invokes VolumetricCloudFeature.OnCameraPreCull and
// CloudPass.RecordRenderGraph once per eye for the same main camera. Two sub-passes write
// solely to shared world-space textures (independent of eye view/projection matrices):
//   1. VolumetricCloudFeature.RefreshShadowCameraHole — dispatches BuildShadowCameraHole and
//      executes a synchronous Graphics.ExecuteCommandBuffer() stall on the shared Light.cookie.
//   2. CloudPass.RecordHazeMaskPass — dispatches a 64x64 world-space compute pass into the
//      shared persistent RTHandle (owner.hazeMaskHandle) snapped to ~2.5 km grid cells.
// Skip both on the right eye (xr.multipassId > 0) when already computed on the left eye of
// the same frame, while leaving all per-eye cloud depth, raymarch, and composite passes intact.
internal static class VolumetricCloudStereoPerfPatch
{
    private static readonly Type? CloudPassType =
        AccessTools.Inner(typeof(VolumetricCloudFeature), "CloudPass");

    private static class CloudPassFields
    {
        internal static readonly AccessTools.FieldRef<object, Vector2>? HazeMaskCenterRef = CreateHazeMaskCenterRef();

        private static AccessTools.FieldRef<object, Vector2>? CreateHazeMaskCenterRef()
        {
            var field = CloudPassType != null ? AccessTools.Field(CloudPassType, "hazeMaskCenter") : null;
            return field != null ? AccessTools.FieldRefAccess<object, Vector2>(field) : null;
        }
    }

    private static bool _inRightEyePreCull;
    private static int _lastShadowHoleFrame = -1;
    private static VolumetricCloudFeature? _lastShadowHoleFeature;

    private static bool _inRightEyeCloudPass;
    private static int _lastHazeMaskFrame = -1;
    private static object? _lastHazeMaskPass;
    private static Vector2 _lastHazeMaskCenter;

    [HarmonyPatch(typeof(VolumetricCloudFeature), nameof(VolumetricCloudFeature.OnCameraPreCull))]
    private static class OnCameraPreCullPatch
    {
        [HarmonyPrefix]
        private static void Prefix(in CameraData cameraData)
        {
            _inRightEyePreCull = XRSettings.enabled && cameraData.xr.enabled && cameraData.xr.multipassId > 0;
        }

        [HarmonyFinalizer]
        private static void Finalizer()
        {
            _inRightEyePreCull = false;
        }
    }

    [HarmonyPatch(typeof(VolumetricCloudFeature), "DispatchShadow")]
    private static class DispatchShadowPatch
    {
        [HarmonyPostfix]
        private static void Postfix(VolumetricCloudFeature __instance)
        {
            if (!XRSettings.enabled || _inRightEyePreCull)
                return;

            // DispatchShadow already computed the shadow hole on the left eye this frame,
            // so skip the right eye's redundant RefreshShadowCameraHole stall.
            _lastShadowHoleFrame = Time.frameCount;
            _lastShadowHoleFeature = __instance;
        }
    }

    [HarmonyPatch(typeof(VolumetricCloudFeature), "RefreshShadowCameraHole")]
    private static class RefreshShadowCameraHolePatch
    {
        [HarmonyPrefix]
        private static bool Prefix(VolumetricCloudFeature __instance)
        {
            if (!XRSettings.enabled)
                return true;

            var frame = Time.frameCount;
            if (_inRightEyePreCull &&
                _lastShadowHoleFrame == frame &&
                ReferenceEquals(_lastShadowHoleFeature, __instance))
            {
                return false;
            }

            if (!_inRightEyePreCull)
            {
                _lastShadowHoleFrame = frame;
                _lastShadowHoleFeature = __instance;
            }

            return true;
        }
    }

    [HarmonyPatch]
    private static class CloudPassRecordRenderGraphPatch
    {
        private static MethodBase? TargetMethod() =>
            CloudPassType != null
                ? AccessTools.Method(CloudPassType, "RecordRenderGraph", new[] { typeof(RenderGraph), typeof(ContextContainer) })
                : null;

        [HarmonyPrefix]
        private static void Prefix(ContextContainer frameContext)
        {
            if (!XRSettings.enabled || frameContext == null)
            {
                _inRightEyeCloudPass = false;
                return;
            }

            var camData = frameContext.Get<UniversalCameraData>();
            _inRightEyeCloudPass = camData != null && camData.xr.enabled && camData.xr.multipassId > 0;
        }

        [HarmonyFinalizer]
        private static void Finalizer()
        {
            _inRightEyeCloudPass = false;
        }
    }

    [HarmonyPatch]
    private static class CloudPassRecordHazeMaskPatch
    {
        private static MethodBase? TargetMethod() =>
            CloudPassType != null
                ? AccessTools.Method(CloudPassType, "RecordHazeMaskPass")
                : null;

        [HarmonyPrefix]
        private static bool Prefix(object __instance)
        {
            var hazeMaskCenterRef = CloudPassFields.HazeMaskCenterRef;
            if (!XRSettings.enabled || hazeMaskCenterRef == null)
                return true;

            var center = hazeMaskCenterRef(__instance);
            var frame = Time.frameCount;
            if (_inRightEyeCloudPass &&
                _lastHazeMaskFrame == frame &&
                ReferenceEquals(_lastHazeMaskPass, __instance) &&
                _lastHazeMaskCenter == center)
            {
                return false;
            }

            if (!_inRightEyeCloudPass)
            {
                _lastHazeMaskFrame = frame;
                _lastHazeMaskPass = __instance;
                _lastHazeMaskCenter = center;
            }

            return true;
        }
    }
}

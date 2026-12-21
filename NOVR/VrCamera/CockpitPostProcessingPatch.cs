using System.Collections.Generic;
using HarmonyLib;
using NOVR.VrUi;
using UnityEngine;
using UnityEngine.XR;
using UnityEngine.Rendering.Universal;

namespace NOVR.VrCamera;

// The stock PP layer contains the PostProcessing and NightVision volumes.
// Run their effects after cockpit geometry and clipped UI, before the visor.
// Keep both cameras enabled and scope changes to this one stack invocation.
[HarmonyPatch(typeof(UniversalRenderPipeline), "RenderCameraStack")]
internal static class CockpitPostProcessingPatch
{
    private const int PostLayer = 1 << 7;
    internal static Camera? MergedCockpit { get; private set; }
    internal static int MergedStacks { get; private set; }
    internal static int DepthOverrides { get; private set; }
    private static Camera? _knownPost;

    private struct Restore
    {
        internal List<Camera> Stack;
        internal Camera Post;
        internal UniversalAdditionalCameraData Destination;
        internal bool RestoreDepth;
        internal LayerMask Mask;
        internal Transform? Trigger;
    }

    private static void Prefix(Camera baseCamera, out Restore __state)
    {
        __state = default;
        if (MergedCockpit != null || baseCamera != APIBus.MainCamera || baseCamera.targetTexture != null ||
            ModConfiguration.Instance?.MergeCockpitPostProcessing.Value != true ||
            CameraStateManager.cameraMode != CameraMode.cockpit || !HudLayerRendering.Active ||
            !baseCamera.TryGetComponent<UniversalAdditionalCameraData>(out var data) ||
            !data.allowXRRendering || data.renderPostProcessing) return;

        var stack = data.cameraStack;
        if (stack == null || stack.Count != 2) return;
        var cockpit = stack[0];
        var post = stack[1];
        var manager = SceneSingleton<CameraStateManager>.i;
        if (manager == null || cockpit == null || manager.cockpitCamRender != cockpit ||
            !cockpit.isActiveAndEnabled || post == null || !post.isActiveAndEnabled ||
            post.cullingMask != PostLayer || post.targetTexture != null ||
            !cockpit.TryGetComponent<UniversalAdditionalCameraData>(out var dest) ||
            !post.TryGetComponent<UniversalAdditionalCameraData>(out var source) ||
            source.renderType != CameraRenderType.Overlay || dest.renderType != CameraRenderType.Overlay ||
            !source.renderPostProcessing || dest.renderPostProcessing || source.volumeLayerMask.value != PostLayer ||
            source.antialiasing != dest.antialiasing || source.dithering != dest.dithering ||
            source.stopNaN != dest.stopNaN) return;
        if (_knownPost != post)
        {
            if (post.name != "postProcessingRenderer") return;
            _knownPost = post;
        }

        __state = new Restore { Stack = stack, Post = post, Destination = dest,
            Mask = dest.volumeLayerMask, Trigger = dest.volumeTrigger };
        stack.RemoveAt(1);
        MergedCockpit = cockpit;
        dest.volumeLayerMask = source.volumeLayerMask;
        dest.volumeTrigger = source.volumeTrigger != null ? source.volumeTrigger : post.transform;
        dest.renderPostProcessing = true;
        // Drop only the inherited request before URP combines it with depth
        // requests from effects, occlusion culling and renderer features.
        if (ModConfiguration.Instance.SkipCockpitDepthCopy.Value &&
            cockpit.cullingMask == 0x4008 && cockpit.targetTexture == null && dest.allowXRRendering &&
            dest.requiresDepthOption == CameraOverrideOption.UsePipelineSettings &&
            XRSettings.enabled && XRSettings.stereoRenderingMode == XRSettings.StereoRenderingMode.MultiPass)
        {
            __state.RestoreDepth = true;
            dest.requiresDepthOption = CameraOverrideOption.Off;
            DepthOverrides++;
        }
        MergedStacks++;
    }

    private static void Finalizer(Restore __state)
    {
        if (__state.Stack == null) return;
        MergedCockpit = null;
        if (__state.Post != null && !__state.Stack.Contains(__state.Post))
            __state.Stack.Insert(System.Math.Min(1, __state.Stack.Count), __state.Post);
        if (__state.Destination == null) return;
        if (__state.RestoreDepth && __state.Destination.requiresDepthOption == CameraOverrideOption.Off)
            __state.Destination.requiresDepthOption = CameraOverrideOption.UsePipelineSettings;
        __state.Destination.renderPostProcessing = false;
        __state.Destination.volumeLayerMask = __state.Mask;
        __state.Destination.volumeTrigger = __state.Trigger;
    }
}

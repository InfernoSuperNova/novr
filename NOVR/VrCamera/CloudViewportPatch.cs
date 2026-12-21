using System;
using System.Reflection;
using HarmonyLib;
using NuclearOption.Effects.VolumetricClouds;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.Universal;

namespace NOVR.VrCamera;

// The cloud texture follows the RTHandle high-water mark (e.g. a larger
// desktop mirror). Its procedural triangle can shade the entire allocation.
// Keep the stock projection, viewport, uniforms and composite sampling.
internal static class CloudViewportPatch
{
    private static Vector2Int _eye;
    internal static int CroppedViews;
    internal static Func<RasterGraphContext, Rect, Rect>? Diagnostic;

    [HarmonyPatch(typeof(UniversalRenderPipeline), "RenderSingleCamera",
        typeof(ScriptableRenderContext), typeof(UniversalCameraData))]
    private static class CameraScope
    {
        private static void Prefix(UniversalCameraData __1, out Vector2Int __state)
        {
            __state = _eye;
            _eye = default;
            if (!__1.xr.enabled || __1.xr.singlePassEnabled || __1.camera != APIBus.MainCamera ||
                CameraStateManager.cameraMode != CameraMode.cockpit ||
                SystemInfo.graphicsDeviceType != GraphicsDeviceType.Direct3D11) return;

            XrPerformanceController.ActiveProfile?.Observe(__1);
            var desc = __1.cameraTargetDescriptor;
            if (ModConfiguration.Instance?.ReconstructClouds.Value == true)
                CloudController.Observe(__1);
            if (ModConfiguration.Instance?.CropCloudViewport.Value != true) return;
            // The XR descriptor advertises dynamic scaling even at 100%.
            if (ScalableBufferManager.widthScaleFactor == 1f && ScalableBufferManager.heightScaleFactor == 1f &&
                __1.camera.rect == new Rect(0, 0, 1, 1))
                _eye = new Vector2Int(desc.width, desc.height);
        }

        private static void Finalizer(Vector2Int __state) => _eye = __state;
    }

    [HarmonyPatch]
    private static class Raymarch
    {
        private static MethodInfo? _method;
        private static AccessTools.FieldRef<object, TextureHandle>? _texture;

        [HarmonyPrepare]
        private static bool Prepare()
        {
            var pass = AccessTools.Inner(typeof(VolumetricCloudFeature), "CloudPass");
            var data = pass == null ? null : AccessTools.Inner(pass, "RasterPassData");
            var field = data == null ? null : AccessTools.Field(data, "cloudTexture");
            if (field == null || field.FieldType != typeof(TextureHandle)) return false;
            _method = AccessTools.Method(pass, "ExecuteRaymarch", new[] { data!, typeof(RasterGraphContext) });
            if (_method == null) return false;
            _texture = AccessTools.FieldRefAccess<object, TextureHandle>(field);
            return true;
        }

        private static MethodBase? TargetMethod() => _method;

        private static void Prefix(object __0, RasterGraphContext __1, out bool __state)
        {
            __state = false;
            if (_eye.x <= 0 || _eye.y <= 0 || _texture == null) return;
            RTHandle handle = _texture(__0);
            if (handle == null || !handle.useScaling || handle.rtHandleProperties.currentViewportSize != _eye) return;
            var target = handle.rt;
            if (!target || target.dimension != TextureDimension.Tex2D || target.useDynamicScale ||
                target.filterMode != FilterMode.Point || target.wrapMode != TextureWrapMode.Clamp) return;
            var size = handle.GetScaledSize(_eye);
            if (size.x <= 0 || size.y <= 0 || size.x > target.width || size.y > target.height) return;
            // Keep a border for depth-aware reconstruction and rounding.
            int w = Mathf.Min(size.x + 2, target.width);
            int h = Mathf.Min(size.y + 2, target.height);
            if (w == target.width && h == target.height) return;
            var rect = new Rect(0, 0, w, h);
            if (Diagnostic != null) rect = Diagnostic(__1, rect);
            __1.cmd.EnableScissorRect(rect);
            __state = true;
            CroppedViews++;
        }

        private static void Finalizer(RasterGraphContext __1, bool __state)
        {
            if (__state) __1.cmd.DisableScissorRect();
        }
    }
}

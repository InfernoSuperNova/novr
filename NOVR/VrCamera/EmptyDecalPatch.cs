using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace NOVR.VrCamera;

// The camera's opaque renderer list and the projector entity manager are
// independent sources of decals. Only skip when BOTH are empty for this eye.
internal static class EmptyDecalPatch
{
    private static readonly List<RendererList> Lists = new(1);
    private static readonly ShaderTagId Mesh = new("DBufferMesh");
    private static readonly ShaderTagId Vfx = new("DBufferProjectorVFX");
    private static readonly ShaderTagId Emissive = new("DecalMeshForwardEmissive");
    private static readonly ShaderTagId Projector = new("DecalProjectorForwardEmissive");
    private static readonly Func<DecalRendererFeature, bool> IsDBuffer =
        AccessTools.MethodDelegate<Func<DecalRendererFeature, bool>>(
            AccessTools.PropertyGetter(typeof(DecalRendererFeature), "intermediateRendering"));
    private static readonly AccessTools.FieldRef<object, int> ChunkCount = AccessTools.FieldRefAccess<object, int>(
        AccessTools.Field(AccessTools.Field(typeof(DecalRendererFeature), "m_DecalEntityManager").FieldType, "chunkCount"));

    internal static int Empty, MeshOrPending, Projectors;
    private static ScriptableRenderContext _context;
    private static Camera? _camera;
    private static DecalRendererFeature? _skipped;

    [HarmonyPatch(typeof(UniversalRenderPipeline), "RenderSingleCamera",
        typeof(ScriptableRenderContext), typeof(UniversalCameraData))]
    private static class CameraScope
    {
        private static void Prefix(ScriptableRenderContext __0, UniversalCameraData __1)
        {
            _skipped = null;
            _camera = null;
            if (!__1.xr.enabled || __1.camera != APIBus.MainCamera ||
                ModConfiguration.Instance?.SkipEmptyDecals.Value != true ||
                CameraStateManager.cameraMode != CameraMode.cockpit) return;
            _camera = __1.camera;
            _context = __0;
        }

        private static void Finalizer()
        {
            _camera = null;
            _skipped = null;
        }
    }

    [HarmonyPatch(typeof(DecalRendererFeature), nameof(DecalRendererFeature.AddRenderPasses))]
    private static class AddDecals
    {
        private static bool Prefix(DecalRendererFeature __instance, ref RenderingData renderingData, object ___m_DecalEntityManager)
        {
            if (_camera == null || renderingData.cameraData.camera != _camera ||
                ___m_DecalEntityManager == null || !IsDBuffer(__instance)) return true;
            if (ChunkCount(___m_DecalEntityManager) != 0)
            {
                Projectors++;
                return true;
            }

            var drawing = new DrawingSettings(Mesh, new SortingSettings(_camera));
            drawing.SetShaderPassName(1, Vfx);
            drawing.SetShaderPassName(2, Emissive);
            drawing.SetShaderPassName(3, Projector);
            var args = new RendererListParams(renderingData.cullResults, drawing, new FilteringSettings(RenderQueueRange.opaque));
            var list = _context.CreateRendererList(ref args);
            Lists.Clear();
            Lists.Add(list);
            _context.PrepareRendererListsAsync(Lists);
            if (_context.QueryRendererListStatus(list) != RendererListStatus.kRendererListEmpty)
            {
                MeshOrPending++;
                return true;
            }
            Empty++;
            _skipped = __instance;
            return false;
        }
    }

    // Keep the feature enabled globally. Other cameras and features can
    // independently request their own rendering layers in this frame.
    [HarmonyPatch(typeof(DecalRendererFeature), "RequireRenderingLayers")]
    private static class DecalLayers
    {
        private static void Postfix(DecalRendererFeature __instance, ref bool __result)
        {
            if (ReferenceEquals(__instance, _skipped)) __result = false;
        }
    }
}

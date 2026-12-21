using System;
using System.Collections.Generic;
using NOVR.VrCamera;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.Universal;
using UnityEngine.XR;

namespace NOVR.VrUi;

/// <summary>
/// Draws NOVR's two HUD layers (the clipped HUD and the cockpit HUD) in a single Unity 6 URP
/// Render Graph pass without rendering <see cref="NOUIManager.ClippedHudCamera"/> and
/// <see cref="NOUIManager.CockpitHudCamera"/> as URP overlay cameras. Each overlay camera costs a
/// full URP camera setup per eye (multi-pass stereo), which in a busy mission was ~17% of the
/// frame rate. The cameras stay enabled (pose, near/far, culling, pointer raycasts) but out of
/// the main camera's stack, so URP never renders them; this pass reproduces what URP did for
/// them, at the same points in the stack: per eye, the HUD camera's view, projection and culling
/// from the XR display (as XRSystem.ReconfigurePass does for overlay cameras), NOVR's zoom on the
/// projection (as <see cref="XRPassZoomPatch"/> does), the clipped layer drawn on the existing
/// depth, then a depth clear and the cockpit HUD layer.
/// </summary>
internal static class HudLayerRendering
{
    internal static bool ShareSplitCull = true;
    internal static int SplitCullHits { get; private set; }

    private static readonly HudLayersPass PrePostClippedPass = new("NOVR Clipped HUD")
        { renderPassEvent = RenderPassEvent.BeforeRenderingPostProcessing };
    private static readonly HudLayersPass ClippedPass = new("NOVR Clipped HUD");
    private static readonly HudLayersPass HudPass = new("NOVR HUD");
    private static readonly HudLayersPass BothPass = new("NOVR HUD (both layers)");

    private static Camera? _cachedMainCamera;
    private static UniversalAdditionalCameraData? _cachedMainCameraData;
    private static XRDisplaySubsystem? _cachedDisplay;
    private static readonly List<XRDisplaySubsystem> DisplayQueryBuffer = new();
    private static Camera? _clippedAnchor;
    private static Camera? _hudAnchor;
    private static bool _installed;
    private static bool? _override;

    /// <summary>
    /// True when the HUD is drawn by this pass instead of the two overlay cameras.
    /// Automatically yields to URP's native overlay cameras when Single-Pass Instanced stereo
    /// (Texture2DArray) is active so URP sets stereo instancing matrices for both eyes cleanly.
    /// </summary>
    public static bool Active =>
        (_override ?? (ModConfiguration.Instance != null && ModConfiguration.Instance.SinglePassHud.Value)) &&
        XRSettings.enabled &&
        !IsSinglePassStereoActive();

    internal static XRDisplaySubsystem? GetRunningDisplay()
    {
        if (_cachedDisplay != null && _cachedDisplay.running)
        {
            return _cachedDisplay;
        }

        _cachedDisplay = null;
        SubsystemManager.GetSubsystems(DisplayQueryBuffer);
        for (var i = 0; i < DisplayQueryBuffer.Count; i++)
        {
            if (DisplayQueryBuffer[i].running)
            {
                _cachedDisplay = DisplayQueryBuffer[i];
                break;
            }
        }

        return _cachedDisplay;
    }

    // What the XR display gives URP for an overlay camera in this eye's pass.
    internal static bool TryGetView(Camera camera, XRPass xr, out Matrix4x4 view, out Matrix4x4 projection, out ScriptableCullingParameters culling, bool needCull = true)
    {
        view = default;
        projection = default;
        culling = default;
        if (!xr.enabled)
        {
            view = camera.worldToCameraMatrix;
            projection = camera.projectionMatrix;
            return camera.TryGetCullingParameters(out culling);
        }

        var display = GetRunningDisplay();
        if (display == null || xr.multipassId >= display.GetRenderPassCount()) return false;

        display.GetRenderPass(xr.multipassId, out var renderPass);
        if (renderPass.GetRenderParameterCount() < 1) return false;

        renderPass.GetRenderParameter(camera, 0, out var parameter);
        if (needCull) display.GetCullingParameters(camera, renderPass.cullingPassIndex, out culling);
        view = parameter.view;
        projection = parameter.projection;

        var magnification = VrZoomController.Magnification;
        if (magnification > 1f)
        {
            projection.m00 *= magnification;
            projection.m11 *= magnification;
        }

        return true;
    }

    private static bool IsSinglePassStereoActive()
    {
        if (XRSettings.stereoRenderingMode == XRSettings.StereoRenderingMode.SinglePassInstanced)
        {
            return true;
        }

        var display = GetRunningDisplay();
        if (display != null && display.GetRenderPassCount() == 1)
        {
            display.GetRenderPass(0, out var pass);
            return pass.GetRenderParameterCount() >= 2;
        }

        return false;
    }

    /// <summary>
    /// For A/B comparisons on the test rig (tools/vr-test, via the bridge's invoke_method):
    /// "pass", "cameras" or anything else for the config setting. Not saved anywhere.
    /// </summary>
    public static string SetTestOverride(string mode)
    {
        _override = mode == "pass" ? true : mode == "cameras" ? false : null;
        return $"HUD drawn by {(Active ? "the HUD pass" : "overlay cameras")}";
    }

    public static void Install()
    {
        if (_installed) return;
        _installed = true;
        RenderPipelineManager.beginCameraRendering += OnBeginCameraRendering;
    }

    private static void OnBeginCameraRendering(ScriptableRenderContext context, Camera camera)
    {
        var mainCamera = APIBus.MainCamera;
        if (mainCamera == null || (camera != mainCamera && camera != _clippedAnchor && camera != _hudAnchor))
        {
            return;
        }

        if (!Active) return;

        var ui = NOUIManager.I;
        if (ui == null) return;

        // The base camera starts every stack (once per eye in multi-pass): work out where the HUD
        // cameras would have rendered. NOUIManager keeps the cockpit HUD camera last and the clipped
        // one right after the game's cockpitRenderer (whose depth it tests against), or just before
        // the cockpit HUD camera when there is no cockpitRenderer.
        if (camera == mainCamera)
        {
            if (_cachedMainCamera != mainCamera)
            {
                _cachedMainCamera = mainCamera;
                _cachedMainCameraData = mainCamera.GetComponent<UniversalAdditionalCameraData>();
            }

            if (_cachedMainCameraData != null && ModConfiguration.Instance.CockpitCoverage.Value)
                CockpitCoveragePass.Instance.Enqueue(context, mainCamera, _cachedMainCameraData);

            var stack = _cachedMainCameraData != null ? _cachedMainCameraData.cameraStack : null;
            _hudAnchor = LastEnabled(stack) ?? mainCamera;
            _clippedAnchor = FindEnabled(stack, NOUIManager.CockpitRendererCameraName) ?? _hudAnchor;
        }

        var drawClipped = camera == _clippedAnchor;
        var drawHud = camera == _hudAnchor;
        if (!drawClipped && !drawHud) return;

        var cameraData = camera == _cachedMainCamera
            ? _cachedMainCameraData
            : camera.GetComponent<UniversalAdditionalCameraData>();
        var renderer = cameraData != null ? cameraData.scriptableRenderer : null;
        if (renderer == null) return;

        if (drawClipped && drawHud && camera == CockpitPostProcessingPatch.MergedCockpit)
        {
            PrePostClippedPass.Setup(context, ui.ClippedHudCamera, null);
            renderer.EnqueuePass(PrePostClippedPass);
            HudPass.Setup(context, null, ui.CockpitHudCamera);
            renderer.EnqueuePass(HudPass);
        }
        else if (drawClipped && drawHud)
        {
            BothPass.Setup(context, ui.ClippedHudCamera, ui.CockpitHudCamera);
            renderer.EnqueuePass(BothPass);
        }
        else if (drawClipped)
        {
            ClippedPass.Setup(context, ui.ClippedHudCamera, null);
            renderer.EnqueuePass(ClippedPass);
        }
        else
        {
            HudPass.Setup(context, null, ui.CockpitHudCamera);
            renderer.EnqueuePass(HudPass);
        }
    }

    internal static void EnqueueDiagnosticPass(ScriptableRenderContext context, Camera anchor,
        Camera? hudCamera, Action<string>? trace = null, Camera? clippedCamera = null)
    {
        var renderer = anchor.GetUniversalAdditionalCameraData().scriptableRenderer;
        var pass = clippedCamera == null ? HudPass : hudCamera == null ? ClippedPass : BothPass;
        pass.Setup(context, clippedCamera, hudCamera, trace);
        renderer.EnqueuePass(pass);
    }

    private static Camera? LastEnabled(List<Camera>? stack)
    {
        if (stack == null) return null;
        for (var i = stack.Count - 1; i >= 0; i--)
        {
            if (stack[i] != null && stack[i].isActiveAndEnabled) return stack[i];
        }

        return null;
    }

    private static Camera? FindEnabled(List<Camera>? stack, string name)
    {
        if (stack == null) return null;
        for (var i = 0; i < stack.Count; i++)
        {
            var candidate = stack[i];
            if (candidate != null && candidate.isActiveAndEnabled && candidate.name == name) return candidate;
        }

        return null;
    }

    private sealed class HudLayersPass : ScriptableRenderPass
    {
        private static readonly ShaderTagId[] ShaderTags =
        {
            new("SRPDefaultUnlit"), new("UniversalForward"), new("UniversalForwardOnly"),
        };

        private static readonly int WorldSpaceCameraPos = Shader.PropertyToID("_WorldSpaceCameraPos");
        private static readonly int ProjectionParams = Shader.PropertyToID("_ProjectionParams");
        private static readonly int ZBufferParams = Shader.PropertyToID("_ZBufferParams");
        private static readonly int WorldToCamera = Shader.PropertyToID("unity_WorldToCamera");
        private static readonly int CameraToWorld = Shader.PropertyToID("unity_CameraToWorld");
        private static readonly int InverseView = Shader.PropertyToID("unity_MatrixInvV");
        private static readonly int InverseProjection = Shader.PropertyToID("unity_MatrixInvP");
        private static readonly int InverseViewProjection = Shader.PropertyToID("unity_MatrixInvVP");

        private struct LayerData
        {
            public bool Valid;
            public Matrix4x4 View;
            public Matrix4x4 Proj;
            public float Near;
            public float Far;
            public RendererListHandle Opaque;
            public RendererListHandle Transparent;
        }

        // Unity resets the camera context between render graphs. Keep the
        // visibility result here, never on a camera or across stereo views.
        private sealed class SplitCull : ContextItem
        {
            public CullingResults Results;
            public Camera? Camera;
            public int Eye, Mask;
            public override void Reset()
            {
                Results = default;
                Camera = null;
            }
        }

        private sealed class PassData
        {
            public LayerData Clipped;
            public LayerData Hud;

            public Matrix4x4 AnchorView;
            public Matrix4x4 AnchorProj;
            public float AnchorNear;
            public float AnchorFar;
            public bool IsTargetFlipped;
            public Action<string>? Trace;
        }

        private readonly string _passName;
        private readonly ProfilingSampler _sampler;
        private ScriptableRenderContext _renderContext;
        private Camera? _clippedCamera;
        private Camera? _hudCamera;
        private Action<string>? _trace;

        public HudLayersPass(string name)
        {
            _passName = name;
            _sampler = new ProfilingSampler(name);
            // After the anchor camera's own post-processing, as a following overlay camera would be.
            renderPassEvent = RenderPassEvent.AfterRenderingPostProcessing;
        }

        public void Setup(ScriptableRenderContext context, Camera? clippedCamera, Camera? hudCamera, Action<string>? trace = null)
        {
            _renderContext = context;
            _clippedCamera = clippedCamera;
            _hudCamera = hudCamera;
            _trace = trace;
        }

        public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
        {
            if (_clippedCamera == null && _hudCamera == null) return;

            var resourceData = frameData.Get<UniversalResourceData>();
            var cameraData = frameData.Get<UniversalCameraData>();
            var renderingData = frameData.Get<UniversalRenderingData>();

            _trace?.Invoke($"Record {cameraData.camera.name}: color={resourceData.activeColorTexture.IsValid()}, " +
                           $"depth={resourceData.activeDepthTexture.IsValid()}, backbuffer={resourceData.isActiveTargetBackBuffer}.");
            if (!resourceData.activeColorTexture.IsValid() || !resourceData.activeDepthTexture.IsValid())
            {
                return;
            }

            // Both HUD cameras are driven to the same pose with the same planes, so when both
            // layers draw here one cull serves both, as long as that still holds.
            var split = ShareSplitCull && cameraData.xr.enabled &&
                        cameraData.camera == CockpitPostProcessingPatch.MergedCockpit;
            var partner = split && this == PrePostClippedPass ? HudPass._hudCamera : _hudCamera;
            var sameView = _clippedCamera != null && partner != null && SameView(_clippedCamera, partner);
            CullingResults? sharedCull = null;
            if (sameView && TryGetView(partner!, cameraData.xr, out _, out _, out var bothCulling))
            {
                bothCulling.cullingMask = (uint)(_clippedCamera!.cullingMask | partner!.cullingMask);
                sharedCull = _renderContext.Cull(ref bothCulling);
                if (split && this == PrePostClippedPass)
                {
                    var saved = frameData.GetOrCreate<SplitCull>();
                    saved.Camera = partner;
                    saved.Mask = partner.cullingMask;
                    saved.Eye = cameraData.xr.multipassId;
                    saved.Results = sharedCull.Value;
                }
            }
            else if (split && this == HudPass && _hudCamera != null && frameData.Contains<SplitCull>())
            {
                var saved = frameData.Get<SplitCull>();
                if (saved.Camera == _hudCamera && saved.Mask == _hudCamera.cullingMask &&
                    saved.Eye == cameraData.xr.multipassId)
                {
                    sharedCull = saved.Results;
                    SplitCullHits++;
                }
            }

            TryPrepareLayer(renderGraph, renderingData, cameraData.xr, _clippedCamera, sharedCull, out var clipped);
            TryPrepareLayer(renderGraph, renderingData, cameraData.xr, _hudCamera, sharedCull, out var hud);
            _trace?.Invoke($"Renderer lists: clipped={clipped.Valid}, HUD={hud.Valid}.");
            if (!clipped.Valid && !hud.Valid) return;

            using var builder = renderGraph.AddRasterRenderPass<PassData>(_passName, out var passData, _sampler);
            passData.Clipped = clipped;
            passData.Hud = hud;
            passData.Trace = _trace;

            // In URP Render Graph, never call cameraData.IsCameraProjectionMatrixFlipped() or
            // cameraData.GetGPUProjectionMatrix() (both read renderer.cameraColorTargetHandle,
            // which throws in RenderGraph mode). Compute Y-flip directly from resourceData.
            passData.AnchorView = cameraData.GetViewMatrix();
            passData.AnchorProj = cameraData.GetProjectionMatrix();
            passData.AnchorNear = cameraData.camera.nearClipPlane;
            passData.AnchorFar = cameraData.camera.farClipPlane;
            passData.IsTargetFlipped = SystemInfo.graphicsUVStartsAtTop &&
                                       (!resourceData.isActiveTargetBackBuffer || cameraData.targetTexture != null);

            builder.SetRenderAttachment(resourceData.activeColorTexture, 0, AccessFlags.Write);
            builder.SetRenderAttachmentDepth(resourceData.activeDepthTexture, AccessFlags.ReadWrite);

            if (clipped.Valid)
            {
                builder.UseRendererList(clipped.Opaque);
                builder.UseRendererList(clipped.Transparent);
            }

            if (hud.Valid)
            {
                builder.UseRendererList(hud.Opaque);
                builder.UseRendererList(hud.Transparent);
            }

            builder.AllowGlobalStateModification(true);
            builder.AllowPassCulling(false);

            builder.SetRenderFunc(static (PassData data, RasterGraphContext context) =>
            {
                data.Trace?.Invoke("Raster callback executed.");
                var cmd = context.cmd;

                if (data.Clipped.Valid)
                {
                    SetCameraGlobals(cmd, data.Clipped.View, data.Clipped.Proj, data.Clipped.Near, data.Clipped.Far, data.IsTargetFlipped);
                    cmd.DrawRendererList(data.Clipped.Opaque);
                    cmd.DrawRendererList(data.Clipped.Transparent);
                }

                if (data.Hud.Valid)
                {
                    // CameraClearFlags.Depth on the overlay camera.
                    cmd.ClearRenderTarget(true, false, Color.clear);
                    SetCameraGlobals(cmd, data.Hud.View, data.Hud.Proj, data.Hud.Near, data.Hud.Far, data.IsTargetFlipped);
                    cmd.DrawRendererList(data.Hud.Opaque);
                    cmd.DrawRendererList(data.Hud.Transparent);
                }

                // Restore the anchor camera's matrices and clip planes for any pass after this one.
                SetCameraGlobals(cmd, data.AnchorView, data.AnchorProj, data.AnchorNear, data.AnchorFar, data.IsTargetFlipped);
            });
        }

        private bool TryPrepareLayer(
            RenderGraph renderGraph,
            UniversalRenderingData renderingData,
            XRPass xr,
            Camera? camera,
            CullingResults? sharedCull,
            out LayerData layer)
        {
            layer = default;
            if (camera == null || !TryGetView(camera, xr, out var view, out var proj, out var cullingParams, !sharedCull.HasValue))
            {
                return false;
            }

            var cull = sharedCull ?? _renderContext.Cull(ref cullingParams);
            CreateLayerRendererLists(renderGraph, cull, renderingData, camera, out var opaque, out var transparent);
            layer = new LayerData
            {
                Valid = true,
                View = view,
                Proj = proj,
                Near = camera.nearClipPlane,
                Far = camera.farClipPlane,
                Opaque = opaque,
                Transparent = transparent,
            };
            return true;
        }

        private static void CreateLayerRendererLists(
            RenderGraph renderGraph,
            CullingResults culling,
            UniversalRenderingData renderingData,
            Camera camera,
            out RendererListHandle opaqueList,
            out RendererListHandle transparentList)
        {
            var mask = camera.cullingMask;

            var opaqueDrawing = CreateDrawingSettings(renderingData.perObjectData, renderingData.supportsDynamicBatching, camera, SortingCriteria.CommonOpaque);
            var opaqueFiltering = new FilteringSettings(RenderQueueRange.opaque, mask);
            var opaqueParams = new RendererListParams(culling, opaqueDrawing, opaqueFiltering);
            opaqueList = renderGraph.CreateRendererList(in opaqueParams);

            var transparentDrawing = CreateDrawingSettings(renderingData.perObjectData, renderingData.supportsDynamicBatching, camera, SortingCriteria.CommonTransparent);
            var transparentFiltering = new FilteringSettings(RenderQueueRange.transparent, mask);
            var transparentParams = new RendererListParams(culling, transparentDrawing, transparentFiltering);
            transparentList = renderGraph.CreateRendererList(in transparentParams);
        }

        private static DrawingSettings CreateDrawingSettings(
            PerObjectData perObjectData,
            bool supportsDynamicBatching,
            Camera camera,
            SortingCriteria criteria)
        {
            var drawing = new DrawingSettings(ShaderTags[0], new SortingSettings(camera) { criteria = criteria })
            {
                perObjectData = perObjectData,
                enableDynamicBatching = supportsDynamicBatching,
                enableInstancing = true,
            };
            for (var i = 1; i < ShaderTags.Length; i++)
            {
                drawing.SetShaderPassName(i, ShaderTags[i]);
            }

            return drawing;
        }

        private static void SetCameraGlobals(RasterCommandBuffer cmd, Matrix4x4 view, Matrix4x4 projection, float near, float far, bool isTargetFlipped)
        {
            cmd.SetViewProjectionMatrices(view, projection);
            var inverseView = Matrix4x4.Inverse(view);
            cmd.SetGlobalVector(WorldSpaceCameraPos, inverseView.GetColumn(3));
            var gpuProjection = GL.GetGPUProjectionMatrix(projection, isTargetFlipped);
            var inverseProjection = Matrix4x4.Inverse(gpuProjection);
            var worldToCamera = Matrix4x4.Scale(new Vector3(1f, 1f, -1f)) * view;
            cmd.SetGlobalMatrix(WorldToCamera, worldToCamera);
            cmd.SetGlobalMatrix(CameraToWorld, worldToCamera.inverse);
            cmd.SetGlobalMatrix(InverseView, inverseView);
            cmd.SetGlobalMatrix(InverseProjection, inverseProjection);
            cmd.SetGlobalMatrix(InverseViewProjection, inverseView * inverseProjection);
            SetClipPlaneParams(cmd, near, far, isTargetFlipped);
        }

        // _ProjectionParams and _ZBufferParams as ScriptableRenderer.SetPerCameraShaderVariables.
        private static void SetClipPlaneParams(RasterCommandBuffer cmd, float near, float far, bool isTargetFlipped)
        {
            var invNear = Mathf.Approximately(near, 0f) ? 0f : 1f / near;
            var invFar = Mathf.Approximately(far, 0f) ? 0f : 1f / far;
            var zc0 = 1f - far * invNear;
            var zc1 = far * invNear;
            var zBufferParams = new Vector4(zc0, zc1, zc0 * invFar, zc1 * invFar);
            if (SystemInfo.usesReversedZBuffer)
            {
                zBufferParams.y += zBufferParams.x;
                zBufferParams.x = -zBufferParams.x;
                zBufferParams.w += zBufferParams.z;
                zBufferParams.z = -zBufferParams.z;
            }

            cmd.SetGlobalVector(ProjectionParams, new Vector4(isTargetFlipped ? -1f : 1f, near, far, invFar));
            cmd.SetGlobalVector(ZBufferParams, zBufferParams);
        }

        private static bool SameView(Camera a, Camera b)
        {
            var ta = a.transform;
            var tb = b.transform;
            return ta.position == tb.position && ta.rotation == tb.rotation &&
                   a.nearClipPlane == b.nearClipPlane && a.farClipPlane == b.farClipPlane;
        }
    }
}

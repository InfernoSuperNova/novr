using NOVR.VrUi;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.Universal;
using UnityEngine.XR;

namespace NOVR.VrCamera;

// Rasterize coverage at the eye's MSAA sample
// positions. The world can then fail early depth without an extra color texture.
// Keep the real cockpit lighting, glass and post effects in their original order.
internal sealed class CockpitCoveragePass : ScriptableRenderPass
{
    internal static readonly CockpitCoveragePass Instance = new();
    // The Vortex's main cockpit mesh is on layer 14. Masking just its
    // layer 3 canopy frame cost more than the world shading it saved.
    internal static bool Enabled => ModConfiguration.Instance.CockpitCoverage.Value &&
                                    Core.CurrentAircraftId != "SmallFighter1";
    private ScriptableRenderContext _context;
    private int _frame, _eyes;
    private bool _reported;
    internal int Views { get; private set; }
    internal bool Valid => _frame == Time.frameCount && _eyes == 3;
    internal string Status { get; private set; } = "inactive";

    private CockpitCoveragePass() => renderPassEvent = RenderPassEvent.BeforeRenderingOpaques - 1;

    internal void Enqueue(ScriptableRenderContext context, Camera camera, UniversalAdditionalCameraData main)
    {
        Status = "camera stack";
        var cockpit = CockpitPostProcessingPatch.MergedCockpit;
        if (cockpit == null || ModConfiguration.Instance.CockpitOcclusion.Value ||
            SystemInfo.graphicsDeviceType != GraphicsDeviceType.Direct3D11 ||
            XRSettings.stereoRenderingMode != XRSettings.StereoRenderingMode.MultiPass ||
            camera.orthographic || cockpit.orthographic || camera.rect != cockpit.rect ||
            camera.targetTexture != null || cockpit.targetTexture != null || cockpit.cullingMask != 0x4008 ||
            !cockpit.TryGetComponent<UniversalAdditionalCameraData>(out var overlay) ||
            !overlay.clearDepth || !overlay.allowXRRendering || overlay.renderType != CameraRenderType.Overlay)
            return;
        _context = context;
        main.scriptableRenderer.EnqueuePass(this);
    }

    internal static System.Action<RenderGraph, Coverage, RendererListParams>? Diagnostic;
    internal static int? DiagnosticLayerMask;
    // Layer 14 depth covered samples visible through cockpit seams on COIN.
    // Restrict only the early depth pass. The real cockpit still draws both layers.
    private const int Interior = 1 << 3;

    internal sealed class Coverage
    {
        internal RendererListHandle Opaque;
        internal Matrix4x4 View, Projection, Close;
        internal int Eye;
    }

    public override void RecordRenderGraph(RenderGraph graph, ContextContainer frameData)
    {
        var data = frameData.Get<UniversalCameraData>();
        var cockpit = CockpitPostProcessingPatch.MergedCockpit;
        if (!cockpit || !data.xr.enabled || data.xr.singlePassEnabled || data.camera != APIBus.MainCamera) return;
        int eye = data.xr.multipassId;
        Status = "XR view";
        if (eye is < 0 or > 1 || data.renderType != CameraRenderType.Base ||
            !HudLayerRendering.TryGetView(cockpit!, data.xr, out var view, out var projection, out var culling)) return;
        var worldView = data.GetViewMatrix();
        var worldProjection = data.GetProjectionMatrix();
        // The two cameras may have different near and far planes, but a
        // different viewing ray could hide scenery outside the cockpit.
        Status = "misaligned";
        for (int row = 0; row < 4; row++)
        {
            if ((view.GetRow(row) - worldView.GetRow(row)).sqrMagnitude > 1e-8f ||
                (row != 2 && (projection.GetRow(row) - worldProjection.GetRow(row)).sqrMagnitude > 1e-8f))
                return;
        }
        Status = "depth target";
        var depth = frameData.Get<UniversalResourceData>().activeDepthTexture;
        if (!depth.IsValid()) return;
        int mask = cockpit!.cullingMask & (DiagnosticLayerMask ?? Interior);
        culling.cullingMask = (uint)mask;
        culling.cullingOptions &= ~(CullingOptions.ShadowCasters | CullingOptions.NeedsLighting);
        var visible = _context.Cull(ref culling);
        var drawing = new DrawingSettings(new ShaderTagId("DepthOnly"),
            new SortingSettings(cockpit) { criteria = SortingCriteria.CommonOpaque }) { enableInstancing = true };
        var filter = new FilteringSettings(RenderQueueRange.opaque, mask);
        var parameters = new RendererListParams(visible, drawing, filter);
        var list = graph.CreateRendererList(parameters);
        using var builder = graph.AddRasterRenderPass<Coverage>("NOVR Cockpit Coverage", out var p);
        p.Opaque = list;
        p.Eye = eye;
        p.View = worldView;
        p.Projection = worldProjection;
        p.Close = p.Projection;
        // Match the cockpit clip interval, including the far cutoff on the
        // shared exterior layer. Don't let a distant mesh hide the scenery.
        float near = cockpit.nearClipPlane, far = cockpit.farClipPlane;
        p.Close.m22 = -(far + near) / (far - near);
        p.Close.m23 = -2 * near * far / (far - near);
        Diagnostic?.Invoke(graph, p, parameters);
        builder.UseRendererList(list);
        builder.SetRenderAttachmentDepth(depth, AccessFlags.ReadWrite);
        builder.AllowGlobalStateModification(true);
        builder.AllowPassCulling(false);
        builder.SetRenderFunc((Coverage input, RasterGraphContext ctx) =>
        {
            ctx.cmd.SetViewProjectionMatrices(input.View, input.Close);
            ctx.cmd.DrawRendererList(input.Opaque);
            ctx.cmd.SetViewProjectionMatrices(input.View, input.Projection);
            if (_frame != Time.frameCount) { _frame = Time.frameCount; _eyes = 0; }
            _eyes |= 1 << input.Eye;
            if (!_reported && _eyes == 3)
            {
                _reported = true;
                Debug.Log("[NOVR.Perf] Cockpit coverage active in both eyes.");
            }
            Status = "rendered";
            Views++;
        });
    }
}

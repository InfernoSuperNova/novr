using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.Universal;

namespace NOVR.VrCamera;

// Only suppress the main XR view's feature enqueue. Camera stacks can
// share renderer assets, so never toggle the asset or the feature itself.
[HarmonyPatch(typeof(ScreenSpaceAmbientOcclusion), nameof(ScreenSpaceAmbientOcclusion.AddRenderPasses))]
internal static class ClearAirOcclusionPatch
{
    private sealed class DepthRequest : ScriptableRenderPass
    {
        internal DepthRequest(RenderPassEvent when)
        {
            renderPassEvent = when;
            ConfigureInput(ScriptableRenderPassInput.Depth);
        }

        // URP schedules the prepass or copy from the first depth request. No draw is required.
        public override void RecordRenderGraph(RenderGraph graph, ContextContainer frameData) { }
    }

    private static readonly Collider[] Nearby = new Collider[128];
    private static ScriptableRenderPass? _depth, _copy;
    internal static int CopyRequests;
    private static int _frame = -1;
    private static bool _skip;
    private static float _clearAfter;
    private static Aircraft? _lastAircraft;
    internal static bool SkippingThisFrame => _frame == Time.frameCount && _skip;
    internal static int SkippedViews;
    internal static int CheckedViews;
    internal static string Status = "inactive";

    private static readonly AccessTools.FieldRef<object, float>? Falloff = FindFalloff();

    private static AccessTools.FieldRef<object, float>? FindFalloff()
    {
        var settings = AccessTools.Field(typeof(ScreenSpaceAmbientOcclusion), "m_Settings");
        var field = settings == null ? null : AccessTools.Field(settings.FieldType, "Falloff");
        return field?.FieldType == typeof(float) ? AccessTools.FieldRefAccess<object, float>(field) : null;
    }

    private static bool Prepare() => Falloff != null;

    private static bool Prefix(ScriptableRenderer renderer, ref RenderingData renderingData, object ___m_Settings)
    {
        if (ModConfiguration.Instance?.ClearAirOcclusion.Value != true ||
            !renderingData.cameraData.xrRendering || CameraStateManager.cameraMode != CameraMode.cockpit ||
            Falloff == null || ___m_Settings == null) return true;
        var camera = renderingData.cameraData.camera;
        if (!camera || camera != APIBus.MainCamera || camera.targetTexture != null ||
            renderingData.cameraData.renderType != CameraRenderType.Base) return true;

        CheckedViews++;
        // Decide once for both eyes. A nearby collider restores AO immediately.
        int frame = Time.frameCount;
        if (frame != _frame)
        {
            float now = Time.unscaledTime;
            if (_frame != frame - 1) _clearAfter = now + .5f;
            _frame = frame;
            Status = Check(camera, Falloff(___m_Settings));
            if (Status != "clear") _clearAfter = now + .5f;
            _skip = Status == "clear" && now >= _clearAfter;
        }
        if (!_skip) return true;
        // Cockpit masking writes panel depth into the world attachment.
        // Keep that out of the texture consumed by clouds and water.
        if (ModConfiguration.Instance.CopyWorldDepth.Value &&
            SystemInfo.graphicsDeviceType == GraphicsDeviceType.Direct3D11 &&
            renderingData.cameraData.cameraTargetDescriptor.msaaSamples == 2 &&
            !CockpitCoveragePass.Enabled &&
            (!ModConfiguration.Instance.CockpitOcclusion.Value || !CockpitOcclusionPatch.PanelReady(camera)))
        {
            renderer.EnqueuePass(_copy ??= new DepthRequest(RenderPassEvent.AfterRenderingOpaques));
            CopyRequests++;
        }
        else renderer.EnqueuePass(_depth ??= new DepthRequest(RenderPassEvent.AfterRenderingPrePasses));
        SkippedViews++;
        return false;
    }

    internal static float Clearance { get; private set; }
    internal static float SeaClearance { get; private set; }
    internal static bool ForceRadialSeaForTest;
    internal static bool ForceSphereForTest;
    internal static Bounds ViewBounds { get; private set; }
    internal static Vector3[]? ProbeCorners;

    // Falloff is forward depth. At that depth a wide asymmetric eye can
    // see a surface more than 250 m away. Bound both eyes before either draws.
    private static bool TryClearance(Camera camera, float range, out float radius)
    {
        radius = 250f;
        float vertical = 75f;
        var display = VrUi.HudLayerRendering.GetRunningDisplay();
        if (display == null || display.GetRenderPassCount() != 2) return false;
        var center = camera.transform.position;
        var bounds = new Bounds(center, Vector3.zero);
        for (int eye = 0; eye < 2; eye++)
        {
            display.GetRenderPass(eye, out var pass);
            if (pass.GetRenderParameterCount() != 1) return false;
            pass.GetRenderParameter(camera, 0, out var parameter);
            var projection = parameter.projection;
            if (projection.m33 != 0 || projection.m32 == 0) return false;
            var inverse = projection.inverse;
            var eyeToWorld = parameter.view.inverse;
            float offset = Vector3.Distance(center, eyeToWorld.GetColumn(3));
            bounds.Encapsulate((Vector3)eyeToWorld.GetColumn(3));
            for (int i = 0; i < 4; i++)
            {
                var ray = inverse.MultiplyPoint(new Vector3((i & 1) * 2 - 1, (i & 2) - 1, 0));
                float depth = -ray.z;
                if (!(depth > 0)) return false;
                // Preserve the existing margin for vegetation and pose changes.
                float reach = range * (ray.magnitude / depth) + offset + 75f;
                if (!(reach > 0 && reach < 1000f)) return false;
                radius = Mathf.Max(radius, reach);
                // Project all four corners at the SSAO cutoff onto world down.
                // Bound the entire frustum, including bank, eye offset and the
                // same 75 m pose/vegetation allowance as the radial test.
                float down = -eyeToWorld.MultiplyVector(ray).y * (range / depth);
                var corner = eyeToWorld.MultiplyPoint3x4(ray * (range / depth));
                bounds.Encapsulate(corner);
                if (ProbeCorners != null) ProbeCorners[eye * 4 + i] = corner;
                if (!(Mathf.Abs(down) <= reach)) return false;
                vertical = Mathf.Max(vertical, Mathf.Max(0,down) + offset + 75f);
            }
        }
        SeaClearance = Mathf.Min(radius, vertical);
        // The convex hull of both eye origins and the eight far corners
        // fits in this box. Expand by 75 m on every face for the same
        // pose and vegetation margin as the sphere.
        bounds.Expand(150f);
        ViewBounds = bounds;
        return true;
    }

    private static string Check(Camera camera, float range)
    {
        if (!(range > 0 && range <= 100)) return "settings";
        if (!GameManager.GetLocalAircraft(out var aircraft) || !aircraft || aircraft.disabled ||
            aircraft.gearDeployed) return "aircraft";
        if (_lastAircraft != aircraft)
        {
            _lastAircraft = aircraft;
            return "changed aircraft";
        }
        if (!TryClearance(camera, range, out var clearance)) return "projection";
        Clearance = clearance;
        if (!(camera.transform.GlobalPosition().AsVector3().y > (ForceRadialSeaForTest ? clearance : SeaClearance))) return "sea level";
        int count = Physics.OverlapSphereNonAlloc(camera.transform.position, clearance, Nearby,
            camera.cullingMask, QueryTriggerInteraction.Ignore);
        string status = CheckHits(aircraft, count);
        // Retain the original result on overflow. Only refine a positive hit.
        if (status != "nearby" || ForceSphereForTest) return status;
        count = Physics.OverlapBoxNonAlloc(ViewBounds.center, ViewBounds.extents, Nearby,
            Quaternion.identity, camera.cullingMask, QueryTriggerInteraction.Ignore);
        return CheckHits(aircraft, count);
    }

    // Diagnostic only. Repeat the box query after rendering without affecting either eye.
    internal static string ProbeBox(Camera camera, float margin, int mask = ~0)
    {
        if (!GameManager.GetLocalAircraft(out var aircraft) || !aircraft) return "missing";
        var extent = ViewBounds.extents - Vector3.one * (75f - margin);
        return CheckHits(aircraft, Physics.OverlapBoxNonAlloc(ViewBounds.center, extent, Nearby,
            Quaternion.identity, camera.cullingMask & mask, QueryTriggerInteraction.Ignore));
    }

    // A hit within the padding of any actual corner rules out every tighter
    // enclosing shape with the same padding. A miss alone cannot prove clearance.
    internal static string ProbeCornerPadding(Camera camera)
    {
        if (ProbeCorners == null || !GameManager.GetLocalAircraft(out var aircraft) || !aircraft) return "missing";
        foreach (var corner in ProbeCorners)
        {
            var status = CheckHits(aircraft, Physics.OverlapSphereNonAlloc(corner, 74.9f, Nearby,
                camera.cullingMask, QueryTriggerInteraction.Ignore));
            if (status != "clear") return status;
        }
        return "clear";
    }

    private static string CheckHits(Aircraft aircraft, int count)
    {
        try
        {
            if (count == Nearby.Length) return "crowded";
            var own = aircraft.transform;
            for (int i = 0; i < count; i++)
            {
                var hit = Nearby[i];
                if (!hit) return "nearby";
                if (hit.transform.IsChildOf(own)) continue;
                // Physics parts can be separate scene roots even in intact aircraft.
                var part = hit.GetComponentInParent<UnitPart>();
                if (!part || part.parentUnit != aircraft) return "nearby";
            }
            return "clear";
        }
        finally
        {
            System.Array.Clear(Nearby, 0, count);
        }
    }
}

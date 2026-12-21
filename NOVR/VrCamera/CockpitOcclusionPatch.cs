using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UnityEngine.Rendering.Universal.Internal;

namespace NOVR.VrCamera;

// Reuse the opaque panel's depth passes on the world color attachment.
// The sampled prepass texture (clouds, water) remains untouched. World
// near clipping can reduce the mask but must never enlarge it.
[HarmonyPatch(typeof(DrawObjectsPass), "ExecutePass")]
internal static class CockpitOcclusionPatch
{
    private static AccessTools.FieldRef<object, UniversalCameraData>? _cameraData;
    private static AccessTools.FieldRef<object, bool>? _opaque;
    private static readonly List<Material> Materials = new(2);
    private static readonly List<MeshRenderer> Renderers = new();
    private static Aircraft? _aircraft;
    private static MeshRenderer? _panel;
    private static MeshFilter? _filter;
    private static Shader? _lit;
    private static LODGroup? _group;
    private static float _threshold;
    private static string _missing = "no panel";
    private static int _retryFrame;
    private static int _frame = -1;
    private static bool _ready;
    private static readonly int[] Passes = new int[2];
    internal static bool TestPanelProjection;
    internal static int Views;
    internal static string Status = "inactive";
    internal static System.Func<RasterCommandBuffer,UniversalCameraData,bool>? Diagnostic;

    private static bool Prepare()
    {
        var type = AccessTools.Inner(typeof(DrawObjectsPass), "PassData");
        if (type == null) return false;
        var camera = AccessTools.Field(type, "cameraData");
        var opaque = AccessTools.Field(type, "isOpaque");
        if (camera?.FieldType != typeof(UniversalCameraData) || opaque?.FieldType != typeof(bool)) return false;
        _cameraData = AccessTools.FieldRefAccess<object, UniversalCameraData>(camera);
        _opaque = AccessTools.FieldRefAccess<object, bool>(opaque);
        return true;
    }

    private static bool Prefix(RasterCommandBuffer __0, object __1)
    {
        bool enabled = ModConfiguration.Instance?.CockpitOcclusion.Value == true;
        if ((!enabled && Diagnostic == null && TerrainDepth.Active == null) || !_opaque!(__1)) return true;
        var data = _cameraData!(__1);
        if (!data.xr.enabled || data.xr.singlePassEnabled) return true;
        if (Diagnostic != null && !Diagnostic(__0,data)) return false;
        if (enabled && DrawPanel(__0, data)) Views++;
        TerrainDepth.Active?.Draw(__0,data);
        return true;
    }

    // Decide before URP chooses a depth pass. The draw must use the same
    // decision for both eyes or the copy could include cockpit geometry.
    internal static bool PanelReady(Camera world)
    {
        if (_frame != Time.frameCount)
        {
            _frame = Time.frameCount;
            var cockpit = CockpitPostProcessingPatch.MergedCockpit;
            Status = cockpit ? Check(world,cockpit!) : "no merged cockpit";
            _ready = Status == "ready";
        }
        return _ready;
    }

    internal static bool DrawPanel(RasterCommandBuffer cmd, UniversalCameraData data)
    {
        var cockpit = CockpitPostProcessingPatch.MergedCockpit;
        if (!cockpit || data.camera != APIBus.MainCamera || data.renderType != CameraRenderType.Base ||
            SystemInfo.graphicsDeviceType != GraphicsDeviceType.Direct3D11) return false;
        if (!PanelReady(data.camera) || !_panel) return false;
        var projection = data.GetProjectionMatrix();
        if (TestPanelProjection)
        {
            // Preserve the asymmetric eye frustum. Use the cockpit clip distance
            // with a margin and compress depth toward the world near plane.
            var close = projection;
            float near = cockpit!.nearClipPlane * 1.25f;
            float far = cockpit.farClipPlane;
            close.m22 = 1 - .1f * far / (far - near);
            close.m23 = -.1f * near * far / (far - near);
            cmd.SetViewProjectionMatrices(data.GetViewMatrix(), close);
        }
        for (int i=0; i<2; i++) cmd.DrawRenderer(_panel,Materials[i],i,Passes[i]);
        if (TestPanelProjection) cmd.SetViewProjectionMatrices(data.GetViewMatrix(), projection);
        return true;
    }

    private static bool FindInteriorLod(Renderer renderer)
    {
        _group = null;
        foreach (var group in renderer.GetComponentsInParent<LODGroup>())
        {
            var levels = group.GetLODs();
            for (int level = 0; level < levels.Length; level++)
            {
                if (System.Array.IndexOf(levels[level].renderers, renderer) < 0) continue;
                if (level != 0 || _group) return false;
                _group = group;
                _threshold = levels[level].screenRelativeTransitionHeight;
            }
        }
        return _group != null;
    }

    private static string Check(Camera world, Camera cockpit)
    {
        if (cockpit.targetTexture != null || (cockpit.cullingMask & 8) == 0 || (world.cullingMask & 8) != 0 ||
            world.rect != cockpit.rect || world.nearClipPlane < cockpit.nearClipPlane ||
            !cockpit.TryGetComponent<UniversalAdditionalCameraData>(out var overlay) ||
            !overlay.clearDepth || !overlay.allowXRRendering) return "camera";
        if (!GameManager.GetLocalAircraft(out var aircraft) || !aircraft || aircraft.disabled || !aircraft.cockpit)
            return "no cockpit";
        var root = aircraft.cockpit.transform;
        if (_aircraft != aircraft || !_panel || !_panel!.transform.IsChildOf(root))
        {
            if (_aircraft == aircraft && _frame < _retryFrame) return _missing;
            _aircraft = aircraft;
            _retryFrame = _frame + 120;
            _missing = "no panel";
            _panel = null;
            _filter = null;
            root.GetComponentsInChildren(false,Renderers);
            foreach (var r in Renderers)
            {
                if (r.gameObject.layer != 3 || r.name != "cockpit_int") continue;
                if (r.isPartOfStaticBatch) { _missing = "batched"; continue; }
                if (!FindInteriorLod(r)) { _missing = "switchable LOD"; continue; }
                _panel = r;
                _filter = r.GetComponent<MeshFilter>();
                break;
            }
            Renderers.Clear();
            _lit = Shader.Find("Universal Render Pipeline/Lit");
        }
        if (!_panel || !_filter || !_filter!.sharedMesh || _filter.sharedMesh.subMeshCount != 2) return "mesh";
        var panel = _panel!;
        if (!panel.enabled || !panel.gameObject.activeInHierarchy || !panel.isVisible || panel.forceRenderingOff ||
            panel.shadowCastingMode == ShadowCastingMode.ShadowsOnly || panel.gameObject.layer != 3 ||
            panel.HasPropertyBlock()) return "visibility";
        // Require the visible, highest detail interior comfortably above
        // the LOD transition for both eyes. Fall back near the boundary.
        if (!_group || QualitySettings.maximumLODLevel != 0) return "lod";
        var transform = _group!.transform;
        var center = transform.TransformPoint(_group.localReferencePoint);
        float distance = Vector3.Distance(cockpit.transform.position,center) + .25f;
        float diameter = _group.size * Mathf.Abs(transform.lossyScale.x);
        float span = 2 * distance * Mathf.Tan(cockpit.fieldOfView * Mathf.Deg2Rad * .5f);
        if (diameter * QualitySettings.lodBias < 3 * _threshold * span) return "lod margin";
        var bounds = panel.bounds;
        if ((bounds.center-cockpit.transform.position).magnitude+bounds.extents.magnitude >= cockpit.farClipPlane)
            return "range";
        panel.GetSharedMaterials(Materials);
        if (Materials.Count != 2) return "materials";
        for (int i=0;i<2;i++)
        {
            var m = Materials[i];
            if (!m || m.renderQueue != 2000 || !_lit || m.shader != _lit ||
                m.GetFloat("_ZWrite") != 1 || m.GetFloat("_Surface") != 0 || m.GetFloat("_AlphaClip") != 0 ||
                !m.GetShaderPassEnabled("DepthOnly") || (Passes[i] = m.FindPass("DepthOnly")) < 0)
                return "material";
        }
        return "ready";
    }
}

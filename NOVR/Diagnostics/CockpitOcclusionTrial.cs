using System;
using System.IO;
using NOVR.VrCamera;
using HarmonyLib;
using UnityEngine.Rendering.Universal.Internal;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace NOVR.Diagnostics;

internal sealed class CockpitOcclusionTrial : IDisposable
{
    private readonly Matrix4x4[] _views = new Matrix4x4[2], _projections = new Matrix4x4[2];
    private readonly bool _original = ModConfiguration.Instance.CockpitOcclusion.Value;
    internal static bool Control;
    private int _frame, _world, _cockpit, _start;
    private float _error;
    private readonly string _path;

    private readonly bool _originalCoverage = ModConfiguration.Instance.CockpitCoverage.Value;
    private readonly CockpitCoveragePass? _coverage;
    private readonly Harmony? _prepass;
    private static UniversalCameraData? _current;
    private static int _depthFrame, _depthEyes;

    private static void Enter(UniversalCameraData __1, out UniversalCameraData? __state)
    {
        __state = _current;
        _current = __1;
    }

    private static void Leave(UniversalCameraData? __state) => _current = __state;

    private static void Depth(RasterCommandBuffer __0)
    {
        var data = _current;
        if (data == null || !data.xr.enabled || data.xr.singlePassEnabled || data.camera != APIBus.MainCamera) return;
        if (_depthFrame != Time.frameCount)
        {
            _depthFrame = Time.frameCount;
            _depthEyes = 0;
        }
        if (ModConfiguration.Instance.CockpitOcclusion.Value && CockpitOcclusionPatch.DrawPanel(__0, data))
            _depthEyes |= 1 << data.xr.multipassId;
    }

    internal CockpitOcclusionTrial(string directory)
    {
        _path = Path.Combine(directory,"occluders.txt");
        if (Environment.GetEnvironmentVariable("NOVR_COCKPIT_COVERAGE") == "1")
            _coverage = CockpitCoveragePass.Instance;
        else if (Environment.GetEnvironmentVariable("NOVR_PANEL_PREPASS") == "1")
        {
            _prepass = new Harmony("novr.diagnostics.panel-depth");
            _prepass.Patch(AccessTools.Method(typeof(UniversalRenderPipeline), "RenderSingleCamera",
                new[] { typeof(ScriptableRenderContext), typeof(UniversalCameraData) }),
                prefix: new HarmonyMethod(typeof(CockpitOcclusionTrial), nameof(Enter)),
                finalizer: new HarmonyMethod(typeof(CockpitOcclusionTrial), nameof(Leave)));
            _prepass.Patch(AccessTools.Method(typeof(DepthOnlyPass), "ExecutePass"),
                prefix: new HarmonyMethod(typeof(CockpitOcclusionTrial), nameof(Depth)));
        }
        CockpitOcclusionPatch.TestPanelProjection = true;
        CockpitOcclusionPatch.Diagnostic = Observe;
    }

    // Prefab inventory is only a structural check. Runtime visibility, LOD
    // and material overrides must still be checked in the active cockpit.
    internal static AircraftDefinition? InspectFleet(string directory,
        System.Collections.Generic.List<AircraftDefinition>? menu, Func<AircraftDefinition, bool> canSpawn, string requested)
    {
        using var log = File.CreateText(Path.Combine(directory, "fleet.txt"));
        AircraftDefinition? choice = null;
        foreach (var type in Resources.FindObjectsOfTypeAll<AircraftDefinition>())
        {
            if (!type.unitPrefab || !type.unitPrefab.TryGetComponent<Aircraft>(out var aircraft) || !aircraft.cockpit) continue;
            bool available = menu?.Contains(type) == true && canSpawn(type);
            log.WriteLine($"{type.name} {type.unitName} available={available}");
            bool pair = false;
            foreach (var renderer in aircraft.cockpit.GetComponentsInChildren<MeshRenderer>(true))
            {
                if (renderer.name != "cockpit_int" && renderer.gameObject.layer != 3) continue;
                int count = renderer.GetComponent<MeshFilter>()?.sharedMesh?.subMeshCount ?? 0;
                var materials = renderer.sharedMaterials;
                log.WriteLine($"  {renderer.name} layer={renderer.gameObject.layer} mesh={count} materials={materials.Length}");
                if (renderer.name == "cockpit_int" && count == 2 && materials.Length == 2 && renderer.gameObject.layer == 3)
                    pair = true;
            }
            if (!available) continue;
            if (requested == "alternate")
            {
                if (!type.name.Contains("Multirole1") && pair && (choice == null ||
                    string.CompareOrdinal(type.name, choice.name) < 0)) choice = type;
            }
            else if (string.Equals(type.name, requested, StringComparison.OrdinalIgnoreCase)) choice = type;
        }
        log.WriteLine($"Selected {choice?.name}");
        return choice;
    }

    internal static void Inspect(string directory, Aircraft aircraft)
    {
        using var log = File.CreateText(Path.Combine(directory, "panel.txt"));
        foreach (var r in UnityEngine.Object.FindObjectsByType<Renderer>(FindObjectsSortMode.None))
        {
            if ((r.gameObject.layer != 3 && r.gameObject.layer != 14) || !r.isVisible) continue;
            log.WriteLine($"{r.name} layer={r.gameObject.layer} type={r.GetType().Name} root={r.transform.root.name} inCockpit={r.transform.IsChildOf(aircraft.cockpit.transform)} " +
                $"batch={r.isPartOfStaticBatch} properties={r.HasPropertyBlock()} mesh={r.GetComponent<MeshFilter>()?.sharedMesh?.subMeshCount}");
            foreach (var g in r.GetComponentsInParent<LODGroup>())
            foreach (var l in g.GetLODs())
                log.WriteLine($"LOD {g.name} threshold={l.screenRelativeTransitionHeight} contains={Array.IndexOf(l.renderers,r)>=0}");
            foreach (var m in r.sharedMaterials)
                if (m != null && !m.HasProperty("_ZWrite")) log.WriteLine($"  {m.name} {m.shader.name} queue={m.renderQueue} depth={m.FindPass("DepthOnly")}");
                else if (m != null)
                    log.WriteLine($"  {m.name} write={m.GetFloat("_ZWrite")} surface={m.GetFloat("_Surface")} clip={m.GetFloat("_AlphaClip")}");
        }
    }

    internal void Apply(bool enabled)
    {
        ModConfiguration.Instance.CockpitOcclusion.Value = enabled && _coverage == null;
        ModConfiguration.Instance.CockpitCoverage.Value = enabled && _coverage != null;
    }
    internal bool Valid(bool enabled) => _frame == Time.frameCount && _world == 3 && _cockpit == 3 &&
        (_prepass == null || (_depthFrame == Time.frameCount && _depthEyes == (enabled ? 3 : 0))) &&
        (_coverage == null ? CockpitOcclusionPatch.Views - _start == (enabled ? 2 : 0) :
            ModConfiguration.Instance.CockpitCoverage.Value == enabled && _coverage.Valid == enabled && CockpitOcclusionPatch.Views == _start);

    private bool Observe(RasterCommandBuffer cmd, UniversalCameraData data)
    {
        int eye = data.xr.multipassId;
        if (eye is <0 or >1) return true;
        if (_frame != Time.frameCount)
        {
            _frame = Time.frameCount;
            _start = CockpitOcclusionPatch.Views;
            _world = _cockpit = 0;
        }
        if (data.camera == APIBus.MainCamera)
        {
            _views[eye] = data.GetViewMatrix();
            _projections[eye] = data.GetProjectionMatrix();
            _world |= 1<<eye;
            if (Control) cmd.ClearRenderTarget(RTClearFlags.Color,Color.magenta,1,0);
        }
        else if (data.camera == CockpitPostProcessingPatch.MergedCockpit)
        {
            _cockpit |= 1<<eye;
            var view = data.GetViewMatrix();
            var projection = data.GetProjectionMatrix();
            for (int row=0; row<4; row++)
            {
                _error = Mathf.Max(_error,(view.GetRow(row)-_views[eye].GetRow(row)).magnitude);
                if (row!=2) _error = Mathf.Max(_error,(projection.GetRow(row)-_projections[eye].GetRow(row)).magnitude);
            }
            if (Control) return false;
        }
        return true;
    }

    public void Dispose()
    {
        _prepass?.UnpatchSelf();
        CockpitOcclusionPatch.TestPanelProjection = false;
        CockpitOcclusionPatch.Diagnostic = null;
        Control = false;
        ModConfiguration.Instance.CockpitCoverage.Value = _originalCoverage;
        ModConfiguration.Instance.CockpitOcclusion.Value = _original;
        File.WriteAllText(_path,$"maxViewOrProjectionDifference={_error} world={_world} cockpit={_cockpit} status={CockpitOcclusionPatch.Status} prepass={_prepass != null} coverage={_coverage != null}\n");
    }
}

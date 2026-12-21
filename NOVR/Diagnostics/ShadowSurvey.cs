using System;
using System.Collections.Generic;
using System.IO;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UnityEngine.Rendering.Universal.Internal;

namespace NOVR.Diagnostics;

// Compare exact cascade inputs in the isolated player before deciding if a
// directional shadow atlas can be shared between the two multipass views.
internal sealed class ShadowSurvey : IDisposable
{
    private readonly Harmony _patch = new("novr.diagnostics.shadow-survey");
    private static readonly Dictionary<Camera, ShadowSurvey> Views = new();
    private readonly ShadowSliceData[] _left = new ShadowSliceData[4];
    private readonly ShadowSliceData[] _right = new ShadowSliceData[4];
    private static ScriptableRenderContext _context;
    private static ShadowSurvey? _active;
    private static bool _directional;
    internal int Omit = -1;
    internal int Skipped;
    internal int NearEmpty => _emptySlices[0];
    internal int LastSkipped = -1;
    private readonly int[] _emptySlices = new int[4], _populated = new int[4], _unknown = new int[4];
    private readonly int[] _sameXY = new int[4];
    private readonly float[] _maxShift = new float[4];
    private readonly int[] _matching = new int[4];
    private int _frame = -1, _cascades, _size, _pairs, _same, _empty, _sameSplit, _leftCount;

    internal ShadowSurvey(Camera camera)
    {
        Views.Add(camera, this);
        foreach (var overlay in camera.GetUniversalAdditionalCameraData().cameraStack)
            if (overlay != null) Views[overlay] = new ShadowSurvey();
        RenderPipelineManager.beginCameraRendering += BeginCamera;
        RenderPipelineManager.endCameraRendering += EndCamera;
        _patch.Patch(AccessTools.Method(typeof(MainLightShadowCasterPass), "RenderMainLightCascadeShadowmap"),
            prefix: new HarmonyMethod(typeof(ShadowSurvey), nameof(BeginDirectional)),
            finalizer: new HarmonyMethod(typeof(ShadowSurvey), nameof(EndDirectional)));
        _patch.Patch(AccessTools.Method(typeof(ShadowUtils), "RenderShadowSlice", new[] {
            typeof(RasterCommandBuffer), typeof(ShadowSliceData).MakeByRefType(),
            typeof(RendererList).MakeByRefType(), typeof(Matrix4x4), typeof(Matrix4x4) }),
            prefix: new HarmonyMethod(typeof(ShadowSurvey), nameof(ObserveSlice)));
        _patch.Patch(AccessTools.Method(typeof(MainLightShadowCasterPass), "Render"),
            prefix: new HarmonyMethod(typeof(ShadowSurvey), nameof(Observe)));
    }

    private ShadowSurvey() { }

    private static void BeginCamera(ScriptableRenderContext context, Camera camera)
    {
        _context = context;
        _active = null;
    }

    private static void EndCamera(ScriptableRenderContext context, Camera camera) => _active = null;

    private static void BeginDirectional() => _directional = true;
    private static void EndDirectional() => _directional = false;

    private static bool ObserveSlice(ref ShadowSliceData __1, ref RendererList __2)
    {
        var v = _active;
        if (!_directional || v == null || __1.resolution <= 0) return true;
        var i = (__1.offsetX + 2 * __1.offsetY) / __1.resolution;
        if ((uint)i >= 4) return true;
        if (!__2.isValid) { v._unknown[i]++; return true; }
        switch (_context.QueryRendererListStatus(__2))
        {
            case RendererListStatus.kRendererListEmpty: v._emptySlices[i]++; break;
            case RendererListStatus.kRendererListPopulated: v._populated[i]++; break;
            default: v._unknown[i]++; break;
        }
        // Diagnostic omission only in a frozen comparison. Never change the live sample.
        if (v.Omit != i) return true;
        v.LastSkipped = Time.frameCount;
        v.Skipped++;
        return false;
    }

    private static void Observe(ContextContainer frameData, bool ___m_CreateEmptyShadowmap,
        int ___m_ShadowCasterCascadesCount, ShadowSliceData[] ___m_CascadeSlices)
    {
        var data = frameData.Get<UniversalCameraData>();
        if (!data.xr.enabled || !Views.TryGetValue(data.camera, out var v)) return;
        if (___m_CreateEmptyShadowmap) { v._empty++; return; }
        _active = v;
        var n = ___m_ShadowCasterCascadesCount;
        if (data.xr.multipassId == 0)
        {
            v._leftCount++;
            v._frame = Time.frameCount;
            v._cascades = n;
            v._size = ___m_CascadeSlices[0].resolution;
            Array.Copy(___m_CascadeSlices, v._left, n);
            return;
        }
        if (v._frame != Time.frameCount || n != v._cascades) return;
        Array.Copy(___m_CascadeSlices,v._right,n);
        v._pairs++;
        bool same = true, split = true;
        for (var i = 0; i < n; i++)
        {
            ref var a = ref v._left[i];
            ref var b = ref ___m_CascadeSlices[i];
            // Measure atlas displacement at the left cascade centre in texels.
            var centre = (Vector3)a.splitData.cullingSphere;
            var delta = a.shadowTransform.MultiplyPoint3x4(centre) - b.shadowTransform.MultiplyPoint3x4(centre);
            v._maxShift[i] = Mathf.Max(v._maxShift[i], new Vector2(delta.x, delta.y).magnitude * a.resolution * (n > 1 ? 2 : 1));
            if (a.shadowTransform.GetRow(0).Equals(b.shadowTransform.GetRow(0)) &&
                a.shadowTransform.GetRow(1).Equals(b.shadowTransform.GetRow(1))) v._sameXY[i]++;
            var matrices = a.viewMatrix.Equals(b.viewMatrix) && a.projectionMatrix.Equals(b.projectionMatrix)
                && a.shadowTransform.Equals(b.shadowTransform) && a.resolution == b.resolution &&
                a.offsetX == b.offsetX && a.offsetY == b.offsetY;
            var splits = a.splitData.Equals(b.splitData);
            if (matrices && splits) v._matching[i]++;
            same &= matrices;
            split &= splits;
        }
        if (same) v._same++;
        if (same && split) v._sameSplit++;
    }

    internal Matrix4x4[] TreeMatrices()
    {
        if (_frame != Time.frameCount || _pairs == 0 || _cascades != 3)
            throw new InvalidOperationException("Missing three-cascade shadow pair");
        var result = new Matrix4x4[2*_cascades];
        for (int i=0;i<_cascades;i++)
        {
            result[i] = _left[i].projectionMatrix * _left[i].viewMatrix;
            result[i+_cascades] = _right[i].projectionMatrix * _right[i].viewMatrix;
        }
        return result;
    }

    internal void TreeCoverage(string directory, Vector3 eye)
    {
        var detail = NuclearOption.Effects.DetailRenderer.i;
        var trees = (NuclearOption.Effects.TreeRenderer[])AccessTools.Field(detail.GetType(),"treeRenderers").GetValue(detail);
        var helper = (NuclearOption.Effects.DetailRenderer.ArgBuffer)AccessTools.Field(detail.GetType(),"argHelper").GetValue(detail);
        if (_frame != Time.frameCount || _pairs == 0) throw new InvalidOperationException("Missing shadow pair");
        using var output = new BinaryWriter(File.Create(Path.Combine(directory,"tree-splits.bin")));
        void Point(Vector3 p) { output.Write(p.x); output.Write(p.y); output.Write(p.z); }
        Point(eye);
        Point(Datum.originPosition);
        output.Write(_cascades);
        foreach (var views in new[]{ _left, _right })
        for (int i=0; i<_cascades; i++)
        {
            var m = views[i].projectionMatrix * views[i].viewMatrix;
            for (int row=0;row<4;row++)
            for (int col=0;col<4;col++) output.Write(m[row,col]);
        }
        foreach (var tree in trees)
        {
            var draw = helper.GetRenderer(tree.ArgIndex).DrawArgs();
            var count = checked((int)ClusterSurvey.Read<uint>(draw.Buffer)[draw.InstanceCount().Uint]);
            var buffer = (GraphicsBuffer)AccessTools.Field(tree.GetType(),"visiblePositionBuffer").GetValue(tree);
            var positions = ClusterSurvey.Read<Vector3>(buffer);
            if (count <= 0 || count > positions.Length) throw new InvalidOperationException("Invalid visible tree count");
            for (int i=0;i<count;i++) Point(positions[i]);
        }
    }

    internal void Save(string directory)
    {
        using var log = File.CreateText(Path.Combine(directory, "shadows.txt"));
        foreach (var pair in Views)
        {
            var v = pair.Value;
            log.WriteLine($"{pair.Key.name}: cascades={v._cascades} size={v._size} left={v._leftCount} " +
                $"pairs={v._pairs} sameMatrices={v._same} sameMatricesAndSplits={v._sameSplit} emptyViews={v._empty} exactSlices={string.Join(",", v._matching)}");
            log.WriteLine($"  empty={string.Join(",", v._emptySlices)} populated={string.Join(",", v._populated)} " +
                $"unknown={string.Join(",", v._unknown)} sameXY={string.Join(",", v._sameXY)} maxShiftTexels={string.Join(",", v._maxShift)}");
        }
    }

    public void Dispose()
    {
        RenderPipelineManager.beginCameraRendering -= BeginCamera;
        RenderPipelineManager.endCameraRendering -= EndCamera;
        _active = null;
        _patch.UnpatchSelf();
        Views.Clear();
    }
}

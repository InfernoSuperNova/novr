using System;
using System.IO;
using HarmonyLib;
using NuclearOption.Effects;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UnityEngine.Rendering.Universal.Internal;

namespace NOVR.Diagnostics;

// Render the same indirect tree batch into the world's MSAA depth buffer.
// The camera's sampled prepass is separate and stays untouched.
internal sealed class TreeDepthTrial : IDisposable
{
    private static readonly Type Payload=AccessTools.Inner(typeof(DrawObjectsPass),"PassData");
    private static readonly AccessTools.FieldRef<object,UniversalCameraData> CameraData=
        AccessTools.FieldRefAccess<object,UniversalCameraData>(AccessTools.Field(Payload,"cameraData"));
    private static readonly AccessTools.FieldRef<object,bool> Opaque=
        AccessTools.FieldRefAccess<object,bool>(AccessTools.Field(Payload,"isOpaque"));
    private readonly Harmony _patch=new("novr.diagnostics.tree-depth");
    private static TreeDepthTrial? _current;
    private readonly Mesh _mesh;
    private readonly Material _material;
    private readonly MaterialPropertyBlock _properties;
    private readonly DetailRenderer.DrawArgsOffsets _draw;
    private readonly int _pass;
    private readonly string _path;
    private bool _enabled;
    private int _frame=-1, _eyes, _draws;

    internal TreeDepthTrial(string output)
    {
        var detail=DetailRenderer.i;
        var trees=(TreeRenderer[])AccessTools.Field(typeof(DetailRenderer),"treeRenderers").GetValue(detail);
        if (trees.Length!=1) throw new InvalidOperationException("Expected one tree batch");
        T Field<T>(string name) => (T)AccessTools.Field(typeof(TreeRenderer),name).GetValue(trees[0]);
        _mesh=Field<Mesh>("mesh");
        _material=Field<Material>("material");
        _properties=Field<MaterialPropertyBlock>("treeMaterialProps");
        var helper=(DetailRenderer.ArgBuffer)AccessTools.Field(typeof(DetailRenderer),"argHelper").GetValue(detail);
        _draw=helper.GetRenderer(trees[0].ArgIndex).DrawArgs();
        _pass=_material.FindPass("DepthOnly");
        _path=Path.Combine(output,"tree-depth.txt");
        File.WriteAllText(_path,$"shader={_material.shader.name} pass={_pass} instancing={_material.enableInstancing}\n");
        if (_pass<0 || !_material.enableInstancing) throw new InvalidOperationException("Missing instanced depth shader");
        _patch.Patch(AccessTools.Method(typeof(DrawObjectsPass),"ExecutePass"),
            prefix:new HarmonyMethod(typeof(TreeDepthTrial),nameof(Draw)) {priority=Priority.Last});
        _current=this;
    }

    private static void Draw(RasterCommandBuffer __0, object __1)
    {
        var t=_current;
        if (t==null || !t._enabled || !Opaque(__1)) return;
        var data=CameraData(__1);
        if (data.camera!=APIBus.MainCamera || !data.xr.enabled || data.xr.singlePassEnabled) return;
        if (t._frame!=Time.frameCount) { t._frame=Time.frameCount; t._eyes=0; }
        __0.DrawMeshInstancedIndirect(t._mesh,0,t._material,t._pass,t._draw.Buffer,checked((int)t._draw.Byte),t._properties);
        t._eyes|=1<<data.xr.multipassId;
        t._draws++;
    }

    internal void Apply(bool value) => _enabled=value;
    internal bool Valid(bool value) => _enabled==value && (value ? _frame==Time.frameCount && _eyes==3 : _frame!=Time.frameCount);

    public void Dispose()
    {
        _current=null;
        _patch.UnpatchSelf();
        File.AppendAllText(_path,$"draws={_draws}\n");
    }
}

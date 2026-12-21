using System;
using System.Collections.Generic;
using System.IO;
using HarmonyLib;
using NuclearOption.Effects;
using UnityEngine;
using UnityEngine.Rendering;

namespace NOVR.Diagnostics;

// Upper-bound trial only. The aircraft, light and observer must stay frozen.
// Excludes the cost of rebuilding a moving shadow-caster list.
internal sealed class TreeCasterTrial : IDisposable
{
    private readonly Harmony _patch = new("novr.diagnostics.tree-casters");
    private readonly ShadowSurvey _survey;
    private readonly Matrix4x4[] _maps;
    private readonly TreeRenderer _tree;
    private readonly Mesh _mesh;
    private readonly GraphicsBuffer _positions, _colors, _args;
    private readonly Vector3 _origin = Datum.originPosition;
    private RenderParams _shadow, _visible;
    private static TreeCasterTrial? _current;
    private int _drawFrame=-1;
    private bool _enabled;

    internal TreeCasterTrial(string output, ShadowSurvey survey)
    {
        _survey=survey;
        _maps=survey.TreeMatrices();
        var detail = DetailRenderer.i;
        var trees = (TreeRenderer[])AccessTools.Field(typeof(DetailRenderer),"treeRenderers").GetValue(detail);
        if (trees.Length != 1) throw new InvalidOperationException("Expected one tree batch");
        _tree=trees[0];
        T Field<T>(string name) => (T)AccessTools.Field(typeof(TreeRenderer),name).GetValue(_tree);
        _mesh=Field<Mesh>("mesh");
        _shadow=_visible=Field<RenderParams>("renderParams");
        if (_shadow.shadowCastingMode != ShadowCastingMode.On) throw new InvalidOperationException("Expected tree shadows");
        var helper = (DetailRenderer.ArgBuffer)AccessTools.Field(typeof(DetailRenderer),"argHelper").GetValue(detail);
        var draw=helper.GetRenderer(_tree.ArgIndex).DrawArgs();
        var record=ClusterSurvey.Read<GraphicsBuffer.IndirectDrawIndexedArgs>(draw.Buffer)[draw.Stride];
        var points=ClusterSurvey.Read<Vector3>(Field<GraphicsBuffer>("visiblePositionBuffer"));
        var colors=ClusterSurvey.Read<Vector2>(Field<GraphicsBuffer>("treeColorBuffer"));
        var keep=new List<Vector3>();
        var tint=new List<Vector2>();
        for (int i=0;i<record.instanceCount;i++)
        {
            var world=points[i]+_origin;
            foreach (var m in _maps)
            {
                var p=m.MultiplyPoint3x4(world);
                if (Mathf.Abs(p.x)>1+100*((Vector3)m.GetRow(0)).magnitude ||
                    Mathf.Abs(p.y)>1+100*((Vector3)m.GetRow(1)).magnitude) continue;
                keep.Add(points[i]);
                tint.Add(colors[i]);
                break;
            }
        }
        if (keep.Count==0 || keep.Count>=record.instanceCount) throw new InvalidOperationException("No reduced caster list");
        File.WriteAllText(Path.Combine(output,"tree-casters.txt"),$"visible={record.instanceCount} casters={keep.Count}\n");
        record.instanceCount=(uint)keep.Count;
        _positions=new GraphicsBuffer(GraphicsBuffer.Target.Structured,keep.Count,12);
        _colors=new GraphicsBuffer(GraphicsBuffer.Target.Structured,keep.Count,8);
        _args=new GraphicsBuffer(GraphicsBuffer.Target.IndirectArguments,1,20);
        _positions.SetData(keep);
        _colors.SetData(tint);
        _args.SetData(new[]{record});
        _shadow.matProps=new MaterialPropertyBlock();
        _shadow.matProps.SetBuffer("_PositionBuffer",_positions);
        _shadow.matProps.SetBuffer("_ColorDataBuffer",_colors);
        _shadow.shadowCastingMode=ShadowCastingMode.ShadowsOnly;
        _visible.shadowCastingMode=ShadowCastingMode.Off;
        _patch.Patch(AccessTools.Method(typeof(TreeRenderer),"Render"),
            prefix:new HarmonyMethod(typeof(TreeCasterTrial),nameof(Draw)));
        _current=this;
    }

    private static bool Draw(TreeRenderer __instance, DetailRenderer.RendererOffsets __0)
    {
        var t=_current;
        if (t==null || !t._enabled || t._tree!=__instance) return true;
        Graphics.RenderMeshIndirect(in t._visible,t._mesh,__0.Buffer,1,(int)__0.DrawArgs().Stride);
        Graphics.RenderMeshIndirect(in t._shadow,t._mesh,t._args);
        t._drawFrame=Time.frameCount;
        return false;
    }

    internal void Apply(bool enabled) => _enabled=enabled;
    internal bool Valid(bool enabled)
    {
        if (_enabled!=enabled || enabled!=(_drawFrame==Time.frameCount) || Datum.originPosition!=_origin) return false;
        var maps=_survey.TreeMatrices();
        for (int i=0;i<maps.Length;i++)
        for (int j=0;j<8;j++)
            if (Mathf.Abs(maps[i][j/4,j%4]-_maps[i][j/4,j%4])>1e-4f) return false;
        return true;
    }

    public void Dispose()
    {
        _current=null;
        _patch.UnpatchSelf();
        _args.Dispose();
        _colors.Dispose();
        _positions.Dispose();
    }
}

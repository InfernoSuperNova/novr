using System;
using System.Collections.Generic;
using System.IO;
using HarmonyLib;
using NuclearOption.Effects;
using UnityEngine;
using UnityEngine.Rendering;

namespace NOVR.Diagnostics;

// Fixed-view upper bound. Keep the live game cull running in both arms.
// The second arm partitions its frozen output once, outside the timing windows.
internal sealed class TreeLodTrial : IDisposable
{
    private struct Vertex
    {
        internal Vector3 Position, Normal;
        internal Vector4 Tangent;
        internal Vector2 UV;
    }

    private sealed class Batch : IDisposable
    {
        private readonly Mesh _mesh;
        private readonly GraphicsBuffer _points, _colors, _args;
        private RenderParams _params;

        internal Batch(Mesh mesh, RenderParams settings, List<Vector3> points, List<Vector2> colors)
        {
            _mesh=mesh;
            _points=new GraphicsBuffer(GraphicsBuffer.Target.Structured,points.Count,12);
            _colors=new GraphicsBuffer(GraphicsBuffer.Target.Structured,points.Count,8);
            _args=new GraphicsBuffer(GraphicsBuffer.Target.IndirectArguments,1,20);
            _points.SetData(points);
            _colors.SetData(colors);
            _args.SetData(new[]{new GraphicsBuffer.IndirectDrawIndexedArgs {
                instanceCount=(uint)points.Count, indexCountPerInstance=mesh.GetIndexCount(0)
            }});
            _params=settings;
            _params.matProps=new MaterialPropertyBlock();
            _params.matProps.SetBuffer("_PositionBuffer",_points);
            _params.matProps.SetBuffer("_ColorDataBuffer",_colors);
        }

        internal void Draw() => Graphics.RenderMeshIndirect(in _params,_mesh,_args);

        public void Dispose()
        {
            _args.Dispose();
            _colors.Dispose();
            _points.Dispose();
        }
    }

    private static Mesh Flatten(Mesh source)
    {
        if (source.name!="TreeClump1" || source.GetVertexBufferStride(0)!=48 ||
            source.vertexCount!=216 || source.GetIndexCount(0)!=432 || source.indexFormat!=IndexFormat.UInt16 ||
            source.GetVertexAttributeOffset(VertexAttribute.TexCoord0)!=40)
            throw new InvalidOperationException("Unknown tree layout");
        using var vb=source.GetVertexBuffer(0);
        using var ib=source.GetIndexBuffer();
        var v=ClusterSurvey.Read<Vertex>(vb);
        var src=ClusterSurvey.Read<ushort>(ib);
        var indices=new List<ushort>();
        for (int i=0;i<v.Length;i+=6)
        {
            // Each six-vertex sheet folds at its trunk. Retain its width,
            // azimuth, UVs and winding, translating the plane to the fold.
            if (src[i*2]!=i || v[i].UV.y>.02f || v[i+3].UV.y<.85f)
                throw new InvalidOperationException("Unexpected sheet topology");
            var offset=v[i].Position-(v[i+1].Position+v[i+5].Position)*.5f;
            foreach (int k in new[]{1,2,4,5}) v[i+k].Position+=offset;
            // Mirrored sheets store the two outer edges in opposite order.
            // Preserve clockwise UV winding on both triangles.
            var corners=v[i+1].UV.y<.1f ? new[]{5,1,2,5,2,4} : new[]{5,4,1,5,1,2};
            for (int j=0;j<6;j+=3)
            {
                var a=v[i+corners[j]].UV;
                var b=v[i+corners[j+1]].UV-a;
                var c=v[i+corners[j+2]].UV-a;
                if (b.x*c.y-b.y*c.x>=0) throw new InvalidOperationException("Reversed tree triangle");
            }
            foreach (int k in corners) indices.Add((ushort)(i+k));
        }
        var mesh=new Mesh { name="NOVR distant clump" };
        mesh.SetVertexBufferParams(v.Length,source.GetVertexAttributes());
        mesh.SetVertexBufferData(v,0,0,v.Length);
        mesh.SetIndexBufferParams(indices.Count,IndexFormat.UInt16);
        mesh.SetIndexBufferData(indices.ToArray(),0,0,indices.Count);
        mesh.subMeshCount=1;
        mesh.SetSubMesh(0,new SubMeshDescriptor(0,indices.Count,MeshTopology.Triangles));
        mesh.RecalculateBounds();
        mesh.UploadMeshData(true);
        return mesh;
    }

    private readonly Harmony _patch = new("novr.diagnostics.tree-lod");
    private static TreeLodTrial? _current;
    private readonly TreeRenderer _tree;
    private readonly Batch _near, _far;
    private readonly Mesh _flat;
    private readonly Vector3 _origin=Datum.originPosition;
    private readonly Camera _camera;
    private readonly Matrix4x4 _view;
    private bool _active;
    private int _frame=-1;

    internal TreeLodTrial(string directory, Camera camera)
    {
        _camera=camera;
        _view=camera.worldToCameraMatrix;
        var detail=DetailRenderer.i;
        var trees=(TreeRenderer[])AccessTools.Field(typeof(DetailRenderer),"treeRenderers").GetValue(detail);
        if (trees.Length!=1) throw new InvalidOperationException("Expected one tree batch");
        _tree=trees[0];
        T Field<T>(string name) => (T)AccessTools.Field(typeof(TreeRenderer),name).GetValue(_tree);
        var stock=Field<Mesh>("mesh");
        var settings=Field<RenderParams>("renderParams");
        var helper=(DetailRenderer.ArgBuffer)AccessTools.Field(typeof(DetailRenderer),"argHelper").GetValue(detail);
        var draw=helper.GetRenderer(_tree.ArgIndex).DrawArgs();
        var record=ClusterSurvey.Read<GraphicsBuffer.IndirectDrawIndexedArgs>(draw.Buffer)[draw.Stride];
        var points=ClusterSurvey.Read<Vector3>(Field<GraphicsBuffer>("visiblePositionBuffer"));
        var colors=ClusterSurvey.Read<Vector2>(Field<GraphicsBuffer>("treeColorBuffer"));
        var near=new List<Vector3>();
        var far=new List<Vector3>();
        var nearColors=new List<Vector2>();
        var farColors=new List<Vector2>();
        for (int i=0;i<record.instanceCount;i++)
        {
            bool distant=(points[i]+_origin-camera.transform.position).sqrMagnitude>2000f*2000f;
            (distant ? far : near).Add(points[i]);
            (distant ? farColors : nearColors).Add(colors[i]);
        }
        if (near.Count==0 || far.Count==0 || near.Count+far.Count!=record.instanceCount)
            throw new InvalidOperationException("Invalid distance partition");
        _flat=Flatten(stock);
        _near=new Batch(stock,settings,near,nearColors);
        _far=new Batch(_flat,settings,far,farColors);
        File.WriteAllText(Path.Combine(directory,"tree-lod.txt"),
            $"visible={record.instanceCount} near={near.Count} far={far.Count} indices={stock.GetIndexCount(0)}/{_flat.GetIndexCount(0)}\n");
        _patch.Patch(AccessTools.Method(typeof(TreeRenderer),"Render"),
            prefix:new HarmonyMethod(typeof(TreeLodTrial),nameof(Render)));
        _current=this;
    }

    private static bool Render(TreeRenderer __instance)
    {
        var t=_current;
        if (t==null || !t._active || t._tree!=__instance) return true;
        t._near.Draw();
        t._far.Draw();
        t._frame=Time.frameCount;
        return false;
    }

    internal void Apply(bool value) => _active=value;
    internal bool Valid(bool value) => _active==value && (_frame==Time.frameCount)==value &&
        _camera.worldToCameraMatrix==_view && Datum.originPosition==_origin;

    public void Dispose()
    {
        _current=null;
        _patch.UnpatchSelf();
        _far.Dispose();
        _near.Dispose();
        UnityEngine.Object.Destroy(_flat);
    }
}

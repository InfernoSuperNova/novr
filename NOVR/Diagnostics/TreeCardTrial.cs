using System;
using System.Collections.Generic;
using System.IO;
using HarmonyLib;
using NuclearOption.Effects;
using UnityEngine;
using UnityEngine.Rendering;

namespace NOVR.Diagnostics;

// Frozen diagnostic for the installed deciduous clump. Trim UV corners
// independently per triangle to preserve the stock bends and seams.
internal sealed class TreeCardTrial : IDisposable
{
    private struct Vertex
    {
        internal Vector3 Position, Normal;
        internal Vector4 Tangent;
        internal Vector2 UV;
    }

    private readonly TreeRenderer _tree;
    private readonly System.Reflection.FieldInfo _field = AccessTools.Field(typeof(TreeRenderer),"mesh");
    private readonly Mesh _stock, _trim;
    private readonly GraphicsBuffer _args;
    private readonly int _slot;
    private readonly GraphicsBuffer.IndirectDrawIndexedArgs[] _record = new GraphicsBuffer.IndirectDrawIndexedArgs[1];
    private readonly string _log;
    private bool _active;

    internal TreeCardTrial(string output)
    {
        _log = Path.Combine(output,"tree-card.txt");
        var detail = DetailRenderer.i;
        var trees = (TreeRenderer[])AccessTools.Field(typeof(DetailRenderer),"treeRenderers").GetValue(detail);
        if (trees.Length != 1) throw new InvalidOperationException("Expected a single tree clump");
        _tree = trees[0];
        _stock = (Mesh)_field.GetValue(_tree);
        var helper = (DetailRenderer.ArgBuffer)AccessTools.Field(typeof(DetailRenderer),"argHelper").GetValue(detail);
        var draw = helper.GetRenderer(_tree.ArgIndex).DrawArgs();
        _slot = checked((int)draw.Stride);
        _args = draw.Buffer;
        if (_args.stride != 20 || _stock.name != "TreeClump1" || _stock.GetVertexBufferStride(0)!=48 ||
            _stock.vertexCount!=216 || _stock.GetIndexCount(0)!=432 || _stock.indexFormat!=IndexFormat.UInt16 ||
            _stock.GetVertexAttributeOffset(VertexAttribute.TexCoord0)!=40)
            throw new InvalidOperationException($"Unknown clump {_stock.name} {_stock.GetVertexBufferStride(0)}");
        using var vb = _stock.GetVertexBuffer(0);
        using var ib = _stock.GetIndexBuffer();
        var v = new List<Vertex>(ClusterSurvey.Read<Vertex>(vb));
        var src = ClusterSurvey.Read<ushort>(ib);
        var dst = new List<ushort>();
        float before = 0, after = 0;
        float Area(int a,int b,int c) => Vector3.Cross(v[b].Position-v[a].Position,v[c].Position-v[a].Position).magnitude*.5f;
        var edges = new Dictionary<(int,int,int),int>();
        for (int t=0;t<432;t+=3)
        {
            var poly = new List<int>{src[t],src[t+1],src[t+2]};
            before += Area(poly[0],poly[1],poly[2]);
            for (int side=0;side<2;side++)
            {
                var result = new List<int>();
                float Distance(Vector2 uv) => (side==0 ? uv.x-.43f : .622f-uv.x)+.82f*uv.y;
                for (int i=0;i<poly.Count;i++)
                {
                    int a=poly[i], b=poly[(i+1)%poly.Count];
                    var u=v[a];
                    var w=v[b];
                    float da=Distance(u.UV), db=Distance(w.UV);
                    if (da>=0) result.Add(a);
                    if ((da>=0)==(db>=0)) continue;
                    var key = (Math.Min(a,b),Math.Max(a,b),side);
                    if (!edges.TryGetValue(key,out var id))
                    {
                        float f=da/(da-db);
                        edges[key]=id=v.Count;
                        v.Add(new Vertex {
                            Position=Vector3.Lerp(u.Position,w.Position,f),
                            Normal=Vector3.Lerp(u.Normal,w.Normal,f),
                            Tangent=Vector4.Lerp(u.Tangent,w.Tangent,f),
                            UV=Vector2.Lerp(u.UV,w.UV,f)
                        });
                    }
                    result.Add(id);
                }
                poly=result;
            }
            for (int i=2;i<poly.Count;i++)
            {
                after += Area(poly[0],poly[i-1],poly[i]);
                dst.Add((ushort)poly[0]);
                dst.Add((ushort)poly[i-1]);
                dst.Add((ushort)poly[i]);
            }
        }
        if (!(after < before && after > .6f*before)) throw new InvalidOperationException("Invalid card footprint");
        _trim = new Mesh {name="NOVR clipped tree trial"};
        _trim.SetVertexBufferParams(v.Count,_stock.GetVertexAttributes());
        _trim.SetVertexBufferData(v.ToArray(),0,0,v.Count);
        _trim.SetIndexBufferParams(dst.Count,IndexFormat.UInt16);
        _trim.SetIndexBufferData(dst.ToArray(),0,0,dst.Count);
        _trim.subMeshCount=1;
        _trim.SetSubMesh(0,new SubMeshDescriptor(0,dst.Count,MeshTopology.Triangles));
        _trim.bounds=_stock.bounds;
        _trim.UploadMeshData(true);
        File.WriteAllText(_log,$"indices=432->{dst.Count} vertices=216->{v.Count} area={after/before:F5}\n");
    }

    internal void Apply(bool enabled)
    {
        // Mode switches occur outside the timed frame windows. Preserve
        // every GPU argument other than the mesh's index count.
        _args.GetData(_record,0,_slot,1);
        var previous = _active ? _trim : _stock;
        if (_record[0].indexCountPerInstance!=previous.GetIndexCount(0) || _record[0].instanceCount==0)
            throw new InvalidOperationException("Unexpected tree arguments");
        File.AppendAllText(_log,$"trim={_active} indices={_record[0].indexCountPerInstance} instances={_record[0].instanceCount}\n");
        if (enabled == _active) return;
        var mesh = enabled ? _trim : _stock;
        _record[0].indexCountPerInstance=mesh.GetIndexCount(0);
        _args.SetData(_record,0,_slot,1);
        _field.SetValue(_tree,mesh);
        _active=enabled;
    }

    internal bool Valid(bool enabled) => _active==enabled && (Mesh)_field.GetValue(_tree)==(enabled ? _trim : _stock);

    public void Dispose()
    {
        if (_active) Apply(false);
        UnityEngine.Object.Destroy(_trim);
    }
}

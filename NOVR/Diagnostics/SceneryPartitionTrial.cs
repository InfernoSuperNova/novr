using System;
using System.Collections;
using System.Collections.Generic;
using NOVR.VrCamera;
using System.IO;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace NOVR.Diagnostics;

// Isolated, paused fixture. The full comparison retains the synchronous
// path because solar farm cells exceed the terrain builder’s index limit.
internal sealed class SceneryPartitionTrial : IDisposable
{
    private readonly List<GameObject> _roots = new();
    private readonly List<Mesh> _meshes = new();

    private readonly List<TerrainTileSet> _compact = new();

    internal IEnumerator AddCompact(MeshRenderer source, TextWriter log)
    {
        var mesh = source.GetComponent<MeshFilter>().sharedMesh;
        var set = new TerrainTileSet();
        _compact.Add(set);
        var builder = set.Build(source, mesh, 8, scenery: true);
        try
        {
            while (builder.MoveNext()) yield return builder.Current;
        }
        finally { (builder as IDisposable)?.Dispose(); }
        log.WriteLine($"{mesh.name} tiles={set.Meshes.Count} triangles={set.TriangleCount} bytes={set.BufferBytes} mainMs={set.MainMs:F2} peakMs={set.PeakSliceMs:F2}");
    }

    internal void Add(MeshRenderer source, TextWriter log)
    {
        var mesh = source.GetComponent<MeshFilter>().sharedMesh;
        var materials = source.sharedMaterials;
        if (mesh.vertexBufferCount != 1 || mesh.indexFormat!=IndexFormat.UInt32 ||
            mesh.GetVertexAttributeOffset(VertexAttribute.Position)!=0 ||
            mesh.GetVertexAttributeFormat(VertexAttribute.Position)!=VertexAttributeFormat.Float32 ||
            mesh.GetVertexAttributeDimension(VertexAttribute.Position)!=3 ||
            mesh.subMeshCount!=materials.Length || source.isPartOfStaticBatch)
            throw new InvalidOperationException($"Unexpected {mesh.name} layout");
        int stride = mesh.GetVertexBufferStride(0);
        var attrs = mesh.GetVertexAttributes();
        using var vb = mesh.GetVertexBuffer(0);
        using var ib = mesh.GetIndexBuffer();
        var vertices = ClusterSurvey.Read<byte>(vb);
        var indices = ClusterSurvey.Read<int>(ib);
        var root = new GameObject("NOVR diagnostic scenery");
        _roots.Add(root);
        root.SetActive(false);
        root.transform.SetParent(source.transform,false);
        var min = mesh.bounds.min;
        int side = mesh.name.Contains("solarfarm") ? 12 : 8;
        float sx = side/mesh.bounds.size.x, sz = side/mesh.bounds.size.z;
        float Coord(int i,int offset) => BitConverter.ToSingle(vertices,stride*indices[i]+offset);
        int count = 0, total = 0, copied = 0;
        long bytes = 0;
        var local = new int[mesh.vertexCount];
        for (int sub=0;sub<materials.Length;sub++)
        {
            var sm = mesh.GetSubMesh(sub);
            if (sm.topology!=MeshTopology.Triangles || sm.baseVertex!=0 || !materials[sub])
                throw new InvalidOperationException($"Unexpected {mesh.name} submesh");
            var cells = new List<int>?[side*side];
            total+=sm.indexCount;
            for (int i=sm.indexStart;i<sm.indexStart+sm.indexCount;i+=3)
            {
                int x=Mathf.Clamp((int)(((Coord(i,0)+Coord(i+1,0)+Coord(i+2,0))/3-min.x)*sx),0,side-1);
                int z=Mathf.Clamp((int)(((Coord(i,8)+Coord(i+1,8)+Coord(i+2,8))/3-min.z)*sz),0,side-1);
                (cells[z*side+x] ??= new List<int>()).Add(i);
            }
            foreach (var cell in cells)
            {
                if (cell==null) continue;
                var ids = new int[cell.Count*3];
                var original = new int[ids.Length];
                int n=0,k=0;
                foreach (var start in cell)
                for (int j=0;j<3;j++)
                {
                    int index = indices[start+j];
                    if (local[index]==0)
                    {
                        original[n]=index;
                        local[index]=++n;
                    }
                    ids[k++]=local[index]-1;
                }
                var data = new byte[n*stride];
                for (int i=0;i<n;i++)
                {
                    Buffer.BlockCopy(vertices,original[i]*stride,data,i*stride,stride);
                    local[original[i]]=0;
                }
                var tile = new Mesh {name="NOVR scenery tile"};
                _meshes.Add(tile);
                tile.SetVertexBufferParams(n,attrs);
                if (tile.GetVertexBufferStride(0)!=stride) throw new InvalidOperationException("Scenery layout changed");
                tile.SetVertexBufferData<byte>(data,0,0,data.Length);
                // Leave 0xffff unused on platforms reserving it for primitive restart.
                if (n<=ushort.MaxValue)
                {
                    var compact = new ushort[ids.Length];
                    for (int i=0;i<ids.Length;i++) compact[i]=checked((ushort)ids[i]);
                    tile.SetIndexBufferParams(ids.Length,IndexFormat.UInt16);
                    tile.SetIndexBufferData<ushort>(compact,0,0,compact.Length);
                    bytes+=2L*ids.Length;
                }
                else
                {
                    tile.SetIndexBufferParams(ids.Length,IndexFormat.UInt32);
                    tile.SetIndexBufferData<int>(ids,0,0,ids.Length);
                    bytes+=4L*ids.Length;
                }
                tile.subMeshCount=1;
                tile.SetSubMesh(0,new SubMeshDescriptor(0,ids.Length,MeshTopology.Triangles));
                tile.RecalculateBounds();
                tile.UploadMeshData(true);
                var go = new GameObject(tile.name) { layer=source.gameObject.layer };
                go.transform.SetParent(root.transform,false);
                go.AddComponent<MeshFilter>().sharedMesh=tile;
                var r=go.AddComponent<MeshRenderer>();
                r.sharedMaterial=materials[sub];
                r.lightmapIndex=source.lightmapIndex;
                r.lightmapScaleOffset=source.lightmapScaleOffset;
                r.shadowCastingMode=source.shadowCastingMode;
                r.receiveShadows=source.receiveShadows;
                r.renderingLayerMask=source.renderingLayerMask;
                r.reflectionProbeUsage=source.reflectionProbeUsage;
                r.lightProbeUsage=source.lightProbeUsage;
                r.probeAnchor=source.probeAnchor;
                r.motionVectorGenerationMode=source.motionVectorGenerationMode;
                r.allowOcclusionWhenDynamic=source.allowOcclusionWhenDynamic;
                if (source.HasPropertyBlock())
                {
                    var block = new MaterialPropertyBlock();
                    source.GetPropertyBlock(block);
                    r.SetPropertyBlock(block);
                    source.GetPropertyBlock(block,sub);
                    if (!block.isEmpty) r.SetPropertyBlock(block,0);
                }
                count++;
                copied+=ids.Length;
                bytes+=data.Length;
            }
        }
        if (copied!=total) throw new InvalidOperationException("Lost scenery triangles");
        log.WriteLine($"{mesh.name} tiles={count} triangles={copied/3} bytes={bytes}");
    }

    internal bool Valid(bool enabled)
    {
        foreach (var set in _compact) if (!set.Valid(enabled)) return false;
        foreach (var root in _roots) if (!root || root.activeInHierarchy!=enabled) return false;
        return _compact.Count+_roots.Count>0;
    }

    internal void Apply(bool enabled)
    {
        foreach (var set in _compact) set.Apply(enabled);
        foreach (var root in _roots) root.SetActive(enabled);
    }

    public void Dispose()
    {
        foreach (var set in _compact) set.Dispose();
        foreach (var root in _roots) { root.SetActive(false); Object.Destroy(root); }
        foreach (var mesh in _meshes) Object.Destroy(mesh);
    }
}

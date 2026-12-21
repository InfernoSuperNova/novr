using NOVR.VrCamera;
using System;
using System.Collections.Generic;
using System.Threading;
using UnityEngine;
using UnityEngine.Rendering;

namespace NOVR.Diagnostics;

internal static class TerrainPackTrial
{
    private static readonly List<(MeshFilter filter, Mesh original, Mesh packed)> Tiles = new();

    internal static void Add(MeshFilter filter, Mesh original, TerrainPartition.Tile tile)
    {
        var packed = new Mesh { name = original.name };
        Tiles.Add((filter,original,packed));
        var bytes = TerrainVertexPacking.Pack(tile.Vertices, CancellationToken.None);
        packed.SetVertexBufferParams(original.vertexCount,TerrainVertexPacking.Layout);
        packed.SetVertexBufferData(bytes,0,0,bytes.Length);
        packed.SetIndexBufferParams(tile.Indices.Length,IndexFormat.UInt16);
        packed.SetIndexBufferData(tile.Indices,0,0,tile.Indices.Length);
        packed.subMeshCount = 1;
        packed.SetSubMesh(0,new SubMeshDescriptor(0,tile.Indices.Length,MeshTopology.Triangles));
        packed.RecalculateBounds();
        if (packed.bounds != original.bounds || packed.GetVertexBufferStride(0) != TerrainVertexPacking.Stride)
            throw new InvalidOperationException("Packed terrain geometry changed");
        packed.UploadMeshData(true);
    }

    internal static void Select(bool compact)
    {
        if (Tiles.Count != 558) throw new InvalidOperationException($"Unexpected packed tile count {Tiles.Count}");
        foreach (var (filter, original, packed) in Tiles)
            filter.sharedMesh = compact ? packed : original;
    }

    internal static bool Valid(bool compact)
    {
        foreach (var (filter, original, packed) in Tiles)
            if (!filter || filter.sharedMesh != (compact ? packed : original)) return false;
        return Tiles.Count == 558;
    }

    internal static void Clear()
    {
        foreach (var (filter,original,packed) in Tiles)
        {
            if (filter) filter.sharedMesh = original;
            UnityEngine.Object.Destroy(packed);
        }
        Tiles.Clear();
    }
}

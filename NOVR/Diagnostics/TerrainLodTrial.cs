using System;
using System.Collections.Generic;
using NOVR.VrCamera;
using UnityEngine;
using UnityEngine.Rendering;

namespace NOVR.Diagnostics;

// Isolated profiler only. Source meshes and colliders stay intact.
internal static class TerrainLodTrial
{
    private static readonly Dictionary<MeshRenderer,(MeshFilter filter,Mesh full,Mesh? low,int fullCount,int lowCount)> Tiles = new();

    internal static readonly bool Shared = Environment.GetEnvironmentVariable("NOVR_INDEX_LOD") == "1";

    internal static void Reduce(TerrainPartition.Tile tile)
    {
        const int stride = TerrainPartition.Stride;
        int n = tile.Vertices.Length/stride;
        float limit = Environment.GetEnvironmentVariable("NOVR_DISTANT_LOD") == null ? 2f : TerrainLod.ErrorLimit;
        var result = TerrainLod.Reduce(tile, limit);
        if (Shared)
        {
            tile.Reduced = new TerrainPartition.Tile(Array.Empty<byte>(),result);
            return;
        }
        int count = result.Length;
        var remap = new int[n];
        int next = 0;
        var vertices = new byte[tile.Vertices.Length];
        for (int i=0;i<count;i++)
        {
            int src = result[i];
            if (remap[src]==0)
            {
                Buffer.BlockCopy(tile.Vertices,src*stride,vertices,next*stride,stride);
                remap[src] = ++next;
            }
            result[i] = (ushort)(remap[src]-1);
        }
        Array.Resize(ref vertices,next*stride);
        tile.Reduced = new TerrainPartition.Tile(vertices,result);
    }

    internal static void Add(MeshRenderer r,Mesh full,TerrainPartition.Tile part,int fullCount)
    {
        if (Shared)
        {
            r.forceMeshLod = 0;
            Tiles.Add(r,(r.GetComponent<MeshFilter>(),full,null,fullCount,part.Indices.Length));
            return;
        }
        var low = new Mesh { name="NOVR terrain LOD trial" };
        Tiles.Add(r,(r.GetComponent<MeshFilter>(),full,low,fullCount,part.Indices.Length));
        low.SetVertexBufferParams(part.Vertices.Length/TerrainPartition.Stride,full.GetVertexAttributes());
        low.SetVertexBufferData(part.Vertices,0,0,part.Vertices.Length);
        low.SetIndexBufferParams(part.Indices.Length,IndexFormat.UInt16);
        low.SetIndexBufferData(part.Indices,0,0,part.Indices.Length);
        low.subMeshCount = 1;
        low.SetSubMesh(0,new SubMeshDescriptor(0,part.Indices.Length,MeshTopology.Triangles));
        low.bounds = full.bounds;
        low.UploadMeshData(true);
    }

    internal static void Select(MeshRenderer r,bool reduced)
    {
        var t = Tiles[r];
        if (Shared) r.forceMeshLod = (short)(reduced ? 1 : 0);
        else t.filter.sharedMesh = reduced ? t.low : t.full;
    }

    internal static bool Valid(MeshRenderer r, bool reduced = true)
    {
        var t = Tiles[r];
        return Shared ? t.filter.sharedMesh == t.full && r.forceMeshLod == (reduced ? 1 : 0)
            : t.filter.sharedMesh == (reduced ? t.low : t.full);
    }

    private static readonly List<MeshRenderer> Distant = new();
    internal static string Prepare(Camera camera)
    {
        if (Tiles.Count != 558 || Distant.Count != 0) throw new InvalidOperationException("Unexpected LOD layout");
        long full = 0, reduced = 0, bytes = 0;
        var eye = camera.transform.position;
        foreach (var pair in Tiles)
        {
            var t = pair.Value;
            bytes += (t.low?.vertexCount ?? 0)*TerrainPartition.Stride + 2*t.lowCount;
            if (pair.Key.bounds.SqrDistance(eye) < TerrainLod.FarSquared) continue;
            Distant.Add(pair.Key);
            full += t.fullCount/3;
            reduced += t.lowCount/3;
        }
        if (reduced<=0 || reduced>=full) throw new InvalidOperationException("No terrain reduction");
        return $"tiles={Distant.Count} full={full} reduced={reduced} bytes={bytes} shared={Shared} minimum={TerrainLod.Minimum} error={TerrainLod.ErrorLimit}";
    }

    // Match the settled readback with the actual eye frustum and active index ranges.
    internal static void SaveBounds(string path, Matrix4x4 vp, Matrix4x4 projection)
    {
        if (!SystemInfo.usesReversedZBuffer || !Shared) throw new InvalidOperationException("Expected reversed depth and shared terrain");
        var planes = GeometryUtility.CalculateFrustumPlanes(vp);
        var gpu = GL.GetGPUProjectionMatrix(projection, true);
        using var file = new System.IO.BinaryWriter(System.IO.File.Create(path));
        file.Write(gpu.m22);
        file.Write(gpu.m23);
        for (int i=0;i<4;i++)
            for (int j=0;j<4;j++) file.Write(vp[i,j]);
        foreach (var pair in Tiles)
        {
            var r = pair.Key;
            var b = r.bounds;
            if (!r.enabled || !r.gameObject.activeInHierarchy || r.forceRenderingOff || !ClusterSurvey.Intersects(planes,b)) continue;
            file.Write(r.GetInstanceID());
            file.Write((r.forceMeshLod == 1 ? pair.Value.lowCount : pair.Value.fullCount)/3);
            foreach (var v in new[] { b.min, b.max })
            {
                file.Write(v.x);
                file.Write(v.y);
                file.Write(v.z);
            }
        }
    }

    // Reuse the colour cache's shared camera and ten-frame tile scan.
    private static readonly List<(int frame, float metres, bool reduced, MeshRenderer tile, int eyes)> Changes = new(64);
    private static int _visits;
    private static int _observed;

    internal static void StartTracking(TerrainColourCache cache, Camera camera)
    {
        if (!Shared || cache.OnDistance != null) throw new InvalidOperationException("Expected shared LOD trial");
        Changes.Clear();
        _visits = 0;
        var eye = camera.transform.position;
        _observed = 0;
        foreach (var r in Tiles.Keys)
            Select(r, r.bounds.SqrDistance(eye) >= TerrainLod.Start * TerrainLod.Start);
        cache.OnDistance = Track;
    }

    private static void Track(MeshRenderer r, float squared)
    {
        _visits++;
        if (!TerrainLod.Update(r, squared, false)) return;
        bool next = r.forceMeshLod == 1;
        Changes.Add((Time.frameCount, Mathf.Sqrt(squared), next, r, -1));
    }

    internal static void Observe(Matrix4x4 left, Matrix4x4 right)
    {
        for (; _observed < Changes.Count; _observed++)
        {
            var change = Changes[_observed];
            if (change.frame != Time.frameCount) continue;
            var bounds = change.tile.bounds;
            change.eyes = ClusterSurvey.Intersects(GeometryUtility.CalculateFrustumPlanes(left), bounds) ? 1 : 0;
            if (ClusterSurvey.Intersects(GeometryUtility.CalculateFrustumPlanes(right), bounds)) change.eyes |= 2;
            Changes[_observed] = change;
        }
    }

    internal static bool CheckTracking(Camera camera)
    {
        var eye = camera.transform.position;
        foreach (var r in Tiles.Keys)
        {
            bool reduced = r.forceMeshLod == 1;
            float distance = r.bounds.SqrDistance(eye);
            if (!Valid(r,reduced) || (reduced ? distance < TerrainLod.NearSquared : distance > TerrainLod.FarSquared))
                return false;
        }
        return _visits >= Tiles.Count && _visits % Tiles.Count == 0;
    }

    internal static bool StopTracking(TerrainColourCache cache, float travel, string output)
    {
        cache.OnDistance = null;
        foreach (var r in Tiles.Keys) Select(r,false);
        using var log = System.IO.File.CreateText(System.IO.Path.Combine(output,"lod-changes.csv"));
        log.WriteLine("frame,metres,reduced,frustumMask");
        foreach (var c in Changes)
            log.WriteLine(FormattableString.Invariant($"{c.frame},{c.metres:F1},{(c.reduced ? 1 : 0)},{c.eyes}"));
        System.IO.File.AppendAllText(System.IO.Path.Combine(output,"lod.txt"),
            FormattableString.Invariant($"\nscans={_visits/Tiles.Count} travel={travel:F1} switches={Changes.Count}\n"));
        return Changes.Count > 0;
    }

    // Exercise the same hysteresis as flight with fixed stereo poses. Only
    // the selection distance is synthetic. Geometry stays at its real depth.
    internal static void StepBoundary(string mode)
    {
        if (!Shared) throw new InvalidOperationException("Boundary survey requires shared indices");
        float distance = mode switch
        {
            "lite" => TerrainLod.Minimum + 1501f,
            "stock2" => TerrainLod.Minimum + 999f,
            _ => TerrainLod.Start
        };
        Changes.Clear();
        foreach (var r in Distant) Track(r,distance*distance);
        int expected = mode is "lite" or "stock2" ? Distant.Count : 0;
        if (Changes.Count != expected) throw new InvalidOperationException($"Unexpected {mode} LOD transitions");
        Changes.Clear();
    }

    internal static void Apply(bool reduced)
    {
        foreach (var r in Distant) Select(r,reduced);
    }

    internal static bool Check(Camera camera,bool reduced, bool restored = false)
    {
        var eye = camera.transform.position;
        if (restored)
        {
            foreach (var r in Tiles.Keys)
                if (!Valid(r,false)) return false;
            return Tiles.Count == 558;
        }
        foreach (var r in Distant)
        {
            if (!Valid(r,reduced) || r.bounds.SqrDistance(eye)<TerrainLod.NearSquared)
                return false;
        }
        return Distant.Count > 0;
    }

    internal static void Clear()
    {
        foreach (var t in Tiles.Values)
        {
            if (t.filter) t.filter.sharedMesh = t.full;
            if (t.low) UnityEngine.Object.Destroy(t.low);
        }
        Tiles.Clear();
        Distant.Clear();
    }
}

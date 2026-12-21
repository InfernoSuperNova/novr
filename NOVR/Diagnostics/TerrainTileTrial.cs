using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using NOVR.VrCamera;
using UnityEngine;
using Object = UnityEngine.Object;

namespace NOVR.Diagnostics;

internal sealed class TerrainTileTrial : IDisposable
{
    private readonly List<TerrainTileSet> _sets = new();
    private readonly List<MeshRenderer> _originals = new();

    internal IEnumerator Build(string directory, Matrix4x4 left, Matrix4x4 right)
    {
        using var log = File.CreateText(Path.Combine(directory, "tiles.txt"));
        var all = Environment.GetEnvironmentVariable("NOVR_TEST_ALL_TERRAIN") == "1";
        var found = new HashSet<string>();
        var sources = new List<(MeshRenderer renderer, Mesh source, Matrix4x4 model)>();
        foreach (var r in Object.FindObjectsByType<MeshRenderer>(FindObjectsSortMode.None))
        {
            const string prefix = "terrain2_quadrant";
            if (!r.enabled || r.forceRenderingOff || r.isPartOfStaticBatch || r.gameObject.layer != 6 ||
                !r.TryGetComponent<MeshFilter>(out var filter) || filter.sharedMesh == null ||
                r.sharedMaterial?.shader.name != "Shader Graphs/TerrainShader2") continue;
            var mesh = filter.sharedMesh;
            var name = mesh.name;
            if (!name.StartsWith(prefix, StringComparison.Ordinal) || name.Length != prefix.Length + 1 ||
                name[prefix.Length] < '1' || name[prefix.Length] > (all ? '4' : '1')) continue;
            if (!found.Add(name)) throw new InvalidOperationException("Duplicate terrain quadrant");
            sources.Add((r, mesh, r.localToWorldMatrix));
        }
        if (found.Count != (all ? 4 : 1)) throw new InvalidOperationException("Terrain fixture missing");
        foreach (var (r, mesh, model) in sources)
        {
            var name = mesh.name;
            var lp = GeometryUtility.CalculateFrustumPlanes(left * model);
            var rp = GeometryUtility.CalculateFrustumPlanes(right * model);
            var set = new TerrainTileSet();
            _sets.Add(set);
            _originals.Add(r);
            var timer = System.Diagnostics.Stopwatch.StartNew();
            yield return set.Build(r, mesh);
            if (set.TriangleCount == 0) throw new InvalidOperationException("Terrain build incomplete");
            int visible = 0, count = 0;
            foreach (var tile in set.Meshes)
            {
                if (!ClusterSurvey.Intersects(lp, tile.bounds) && !ClusterSurvey.Intersects(rp, tile.bounds)) continue;
                visible += (int)tile.GetIndexCount(0)/3;
                count++;
            }
            log.WriteLine($"mesh={name} source={mesh.GetIndexCount(0)/3} split={set.TriangleCount} tiles={set.Meshes.Count} inFrustum={count} triangles={visible} bufferBytes={set.BufferBytes} setupMs={timer.ElapsedMilliseconds} mainMs={set.MainMs:F2} peakSliceMs={set.PeakSliceMs:F2}");
            log.Flush();
            if (name == "terrain2_quadrant1" && visible == 0) throw new InvalidOperationException("Terrain outside fixture");
        }
    }

    internal void Apply(bool split)
    {
        foreach (var set in _sets) set.Apply(split);
    }

    internal void HideSources()
    {
        foreach (var r in _originals) r.forceRenderingOff = true;
    }

    internal bool Valid(bool split)
    {
        foreach (var set in _sets) if (!set.Valid(split)) return false;
        return _sets.Count > 0;
    }

    public void Dispose()
    {
        foreach (var set in _sets) set.Dispose();
    }
}

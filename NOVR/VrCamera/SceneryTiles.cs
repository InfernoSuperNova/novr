using System;
using System.Collections;
using System.Collections.Generic;
using UnityEngine;

namespace NOVR.VrCamera;

// Optional adjunct to the Inverno terrain set. Keep separate material slots
// and draw queues. A scenery failure must leave terrain tiling operational.
internal sealed class SceneryTiles
{
    private sealed class Source
    {
        internal readonly MeshRenderer Renderer;
        internal readonly MeshFilter Filter;
        internal readonly Mesh Mesh;
        internal readonly Material[] Materials;
        internal TerrainTileSet? Tiles;

        internal Source(MeshRenderer renderer, MeshFilter filter, Mesh mesh)
        {
            Renderer = renderer;
            Filter = filter;
            Mesh = mesh;
            Materials = renderer.sharedMaterials;
        }

        internal bool Matches(bool active, List<Material> scratch)
        {
            if (!Renderer || !Renderer.enabled || !Renderer.gameObject.activeInHierarchy || Renderer.gameObject.layer != 6 ||
                Renderer.forceRenderingOff != active || Renderer.isPartOfStaticBatch ||
                !Filter || !Mesh || Filter.sharedMesh != Mesh || Renderer.HasPropertyBlock() ||
                (active && Tiles?.Valid(true) != true)) return false;
            Renderer.GetSharedMaterials(scratch);
            if (scratch.Count != Materials.Length) return false;
            for (int i=0; i<scratch.Count; i++)
                if (!scratch[i] || scratch[i] != Materials[i]) return false;
            return true;
        }
    }

    private readonly bool _solar;
    internal SceneryTiles(bool solar = false) => _solar = solar;
    internal TerrainTileSet? SolarSet => _solar && Ready ? _sources[0].Tiles : null;
    internal bool PreviewOriginal;

    private readonly List<Source> _sources = new(2);
    private readonly List<Material> _scratch = new(5);
    private IEnumerator? _builder;
    private bool _failed;
    private int _completed;
    internal bool Ready { get; private set; }
    internal bool Building => _builder != null;

    internal void Observe(MeshRenderer renderer, MeshFilter filter, Mesh mesh, string name)
    {
        if (_solar)
        {
            if (name == "terrain_inland1_solarfarm1" && mesh.vertexCount == 1043498 && mesh.subMeshCount == 3 &&
                mesh.GetIndexCount(0)+mesh.GetIndexCount(1)+mesh.GetIndexCount(2) == 3*522338)
                _sources.Add(new Source(renderer,filter,mesh));
            return;
        }
        if (name is not ("terrain_inland1_roads_x1y1" or "terrain_inland1_fieldbase1")) return;
        bool road = name == "terrain_inland1_roads_x1y1";
        if (mesh.vertexCount != (road ? 532785 : 148176) || mesh.subMeshCount != (road ? 5 : 2)) return;
        int indexCount = 0;
        for (int i=0; i<mesh.subMeshCount; i++) indexCount += (int)mesh.GetIndexCount(i);
        if (indexCount != 3*(road ? 425080 : 158858)) return;
        _sources.Add(new Source(renderer, filter, mesh));
    }

    internal void Tick(bool enabled)
    {
        if (!enabled)
        {
            if (Ready || Building || _failed) Reset(false);
            return;
        }
        if (_failed || (_solar ? _sources.Count != 1 : _sources.Count != 2 || _sources[0].Materials.Length == _sources[1].Materials.Length)) return;
        try
        {
            foreach (var source in _sources)
                if (!source.Matches(Ready && !PreviewOriginal, _scratch))
                    throw new InvalidOperationException($"Changed scenery state for {source.Mesh?.name}");
            if (Ready) return;
            var next = _sources[_completed];
            next.Tiles ??= new TerrainTileSet();
            _builder ??= next.Tiles.Build(next.Renderer, next.Mesh, _solar ? 12 : 8, scenery:true);
            if (_builder.MoveNext()) return;
            (_builder as IDisposable)?.Dispose();
            _builder = null;
            if (++_completed != _sources.Count) return;
            long bytes = 0;
            foreach (var source in _sources)
            {
                source.Tiles!.Apply(true);
                bytes += source.Tiles.BufferBytes;
            }
            Ready = true;
            var label = _solar ? "solar" : "roads and fields";
            NOVRPlugin.LogSource?.LogInfo($"[Scenery] Activated {label}, {bytes/1048576.0:F1} MiB mesh buffers, last peak {next.Tiles.PeakSliceMs:F2} ms, last tiles {next.Tiles.Meshes.Count}");
        }
        catch (Exception ex)
        {
            Reset(false);
            _failed = true;
            NOVRPlugin.LogSource?.LogWarning($"[Scenery] Retaining original renderers: {ex}");
        }
    }

    internal void Reset(bool forgetSources)
    {
        try { (_builder as IDisposable)?.Dispose(); }
        catch (Exception ex) { NOVRPlugin.LogSource?.LogWarning($"[Scenery] Build cancellation: {ex.Message}"); }
        _builder = null;
        foreach (var source in _sources)
        {
            source.Tiles?.Dispose();
            source.Tiles = null;
        }
        if (forgetSources) _sources.Clear();
        _scratch.Clear();
        PreviewOriginal = false;
        _completed = 0;
        Ready = _failed = false;
    }
}

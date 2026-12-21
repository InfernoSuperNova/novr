using System;
using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.XR;

namespace NOVR.VrCamera;

// Optional. Hold the original mesh for physics, invalidation and immediate
// rollback. Accept only a complete set of known stock terrain meshes.
internal sealed class TerrainTileController : MonoBehaviour
{
    private static readonly int[] Vertices = { 633881, 752905, 644185, 726314 };
    private static readonly int[] Triangles = { 1241681, 1462820, 1254247, 1416068 };
    // Inverno Highlands uses four rows of four source meshes. Index by x*4+y.
    private static readonly (int Vertices, int Triangles)[] Inland =
    {
        (114011,224709), (268711,523544), (184098,356070), (141853,270584),
        (135197,241112), (306736,578671), (305358,574825), (139530,267809),
        (88456,167035), (299034,571286), (297967,564786), (173801,315018),
        (105205,202010), (221760,433844), (192980,367535), (212890,391395)
    };
    internal readonly SceneryTiles Scenery = new();
    internal readonly SceneryTiles Solar = new(solar:true);
    private bool _inland;
    private bool _buildLods;
    private readonly List<Source> _sources = new();
    private LevelInfo? _level;
    private MapSettings? _map;
    private IEnumerator? _builder;
    private int _completed;
    private bool _attempted;
    private bool _cacheFailed;
    internal TerrainColourCache? Cache { get; private set; }
    internal bool PreviewOriginal;
    internal string? CacheFailure { get; private set; }

    private void UpdateCache(bool requested)
    {
        try
        {
            if (!requested || _cacheFailed || Cache?.Current() == false)
            {
                Cache?.Dispose();
                Cache = null;
                if (!requested) _cacheFailed = false;
                return;
            }
            if (Cache == null)
            {
                CacheFailure = null;
                Cache = new TerrainColourCache();
                foreach (var source in _sources) Cache.Add(source.Tiles);
            }
            Cache.Tick(APIBus.MainCamera, !PreviewOriginal);
        }
        catch (Exception ex)
        {
            CacheFailure = ex.ToString();
            _cacheFailed = true;
            Cache?.Dispose();
            Cache = null;
            NOVRPlugin.LogSource?.LogWarning($"[Terrain] Keeping detailed materials: {ex}");
        }
    }

    private sealed class Source
    {
        internal MeshRenderer Renderer = null!;
        internal MeshFilter Filter = null!;
        internal Mesh Mesh = null!;
        internal Material Material = null!;
        internal readonly TerrainTileSet Tiles = new();

        internal bool Matches(bool active) =>
            Renderer && Renderer.enabled && Renderer.gameObject.activeInHierarchy &&
            Renderer.forceRenderingOff == active && Filter && Mesh && Filter.sharedMesh == Mesh &&
            Material && Renderer.sharedMaterial == Material && Renderer.gameObject.layer == 6 &&
            (!active || Tiles.Valid(true));
    }

    internal bool Ready { get; private set; }
    internal bool Building => _builder != null;
    internal bool Splitting => Building && _sources[_completed].Tiles.Splitting;
    internal double LastCancelMs { get; private set; }
    internal bool Idle => _builder == null && _sources.Count == 0;

    private void LateUpdate()
    {
        if (ModConfiguration.Instance?.TileTerrain.Value != true || !XRSettings.enabled)
        {
            if (_attempted) ResetMap();
            return;
        }

        var level = LevelInfo.i;
        var map = level ? level.LoadedMapSettings : null;
        if (_attempted && (!ReferenceEquals(level, _level) || !ReferenceEquals(map, _map))) ResetMap();
        if (!map || (_attempted && Idle)) return;
        try
        {
            if (!_attempted)
            {
                _level = level;
                _map = map;
                _attempted = true;
                if (!SystemInfo.supportsAsyncGPUReadback ||
                    SystemInfo.graphicsDeviceType != GraphicsDeviceType.Direct3D11) return;
                FindSources();
                var config = ModConfiguration.Instance;
                _buildLods = _inland && config.DistantTerrainLod.Value && config.LateTerrain.Value &&
                    config.CacheTerrain.Value && TerrainLod.Available();
                if (_sources.Count != (_inland ? Inland.Length : Vertices.Length))
                {
                    Restore();
                    return;
                }
            }
            foreach (var source in _sources)
                if (!source.Matches(Ready))
                {
                    Restore();
                    return;
                }
            bool late = ModConfiguration.Instance.LateTerrain.Value;
            if (Ready)
            {
                if (_inland)
                {
                    Scenery.Tick(ModConfiguration.Instance.TileScenery.Value);
                    if (!Scenery.Building || Solar.Ready || !ModConfiguration.Instance.TileSolar.Value)
                        Solar.Tick(ModConfiguration.Instance.TileSolar.Value);
                }
                foreach (var source in _sources) source.Tiles.UpdateOrder(source.Material, late);
                if (_inland) UpdateCache(late && ModConfiguration.Instance.CacheTerrain.Value);
                return;
            }
            var next = _sources[_completed];
            _builder ??= next.Tiles.Build(next.Renderer, next.Mesh, _inland ? 6 : 12, buildLods: _buildLods);
            if (_builder.MoveNext()) return;
            (_builder as IDisposable)?.Dispose();
            _builder = null;
            if (++_completed != _sources.Count) return;
            long bytes = 0;
            foreach (var source in _sources)
            {
                source.Tiles.UpdateOrder(source.Material, late);
                source.Tiles.Apply(true);
                bytes += source.Tiles.BufferBytes;
            }
            Ready = true;
            NOVRPlugin.LogSource?.LogInfo($"[Terrain] Activated {_sources.Count} sources, {bytes/1048576.0:F1} MiB mesh buffers");
        }
        catch (Exception ex)
        {
            NOVRPlugin.LogSource?.LogWarning($"[Terrain] Retaining original renderers: {ex}");
            Restore();
        }
    }

    private void FindSources()
    {
        var seen = new HashSet<int>();
        const string prefix = "terrain2_quadrant";
        const string inlandPrefix = "terrain_inland1_x";
        _inland = false;
        foreach (var r in FindObjectsByType<MeshRenderer>(FindObjectsSortMode.None))
        {
            if (!r.enabled || r.isPartOfStaticBatch || r.forceRenderingOff || r.gameObject.layer != 6 ||
                !r.TryGetComponent<MeshFilter>(out var filter) || !filter.sharedMesh) continue;
            var mesh = filter.sharedMesh;
            string name = mesh.name;
            Scenery.Observe(r, filter, mesh, name);
            Solar.Observe(r, filter, mesh, name);
            int i, vertices, triangles;
            bool inland = name.StartsWith(inlandPrefix, StringComparison.Ordinal);
            if (inland)
            {
                int n = inlandPrefix.Length;
                if (name.Length != n+3 || name[n+1] != 'y' ||
                    (uint)(name[n]-'0') >= 4 || (uint)(name[n+2]-'0') >= 4) continue;
                i = (name[n]-'0')*4 + (name[n+2]-'0');
                (vertices, triangles) = Inland[i];
            }
            else
            {
                if (name.Length != prefix.Length + 1 || !name.StartsWith(prefix, StringComparison.Ordinal)) continue;
                i = name[prefix.Length] - '1';
                if ((uint)i >= Vertices.Length) continue;
                vertices = Vertices[i];
                triangles = Triangles[i];
            }
            if (_sources.Count == 0) _inland = inland;
            if (inland != _inland || mesh.vertexCount != vertices || mesh.subMeshCount != 1 ||
                mesh.GetIndexCount(0) != 3*triangles || !r.sharedMaterial ||
                r.sharedMaterial.shader.name != "Shader Graphs/TerrainShader2" ||
                !r.TryGetComponent<MeshCollider>(out _) || !seen.Add(i))
                throw new InvalidOperationException($"Unrecognized terrain {name}");
            _sources.Add(new Source { Renderer = r, Mesh = mesh, Filter = filter, Material = r.sharedMaterial });
        }
    }

    private void Restore()
    {
        var start = System.Diagnostics.Stopwatch.GetTimestamp();
        try { (_builder as IDisposable)?.Dispose(); }
        catch (Exception ex) { NOVRPlugin.LogSource?.LogWarning($"[Terrain] Build cancelled: {ex.Message}"); }
        if (Building)
            LastCancelMs = (System.Diagnostics.Stopwatch.GetTimestamp() - start) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        _builder = null;
        Cache?.Dispose();
        Cache = null;
        _cacheFailed = false;
        Scenery.Reset(true);
        Solar.Reset(true);
        foreach (var s in _sources) s.Tiles.Dispose();
        _sources.Clear();
        _completed = 0;
        Ready = false;
    }

    private void OnDisable() => ResetMap();

    private void ResetMap()
    {
        Restore();
        _attempted = false;
        _level = null;
        _map = null;
    }
}

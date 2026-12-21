using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace NOVR.VrCamera;

// Only the validated 4x4 Inverno layout. Source meshes use
// UV0 = .5 - localXZ / 40960. Lighting stays in the per-eye Lit pass.
internal sealed partial class TerrainColourCache : IDisposable
{
    private const int Side = 2048, Levels = 12;
    private readonly List<(TerrainTileSet tiles, Material source, int crc, Material far)> _groups = new();
    private readonly List<Texture2D> _textures = new();
    private readonly List<(MeshRenderer renderer, Material near, Material far)> _tiles = new();
    private IEnumerator? _build;
    private int _nextUpdate;
    private bool _previewFar;
    private bool _hasLods, _usingLods;
    internal int ReducedTiles { get; private set; }
    internal int LodSwitches { get; private set; }

    internal bool VerifyLods(Camera camera, bool built, bool active)
    {
        if (_hasLods != built || _usingLods != active || _tiles.Count != 558) return false;
        var eye = camera.transform.position;
        int count = 0;
        foreach (var (r,_,_) in _tiles)
        {
            if (r.GetComponent<MeshFilter>().sharedMesh.lodCount != (built ? 2 : 1)) return false;
            if (!built) continue;
            bool low = r.forceMeshLod == 1;
            if (!low && r.forceMeshLod != 0) return false;
            if (active && (low ? r.bounds.SqrDistance(eye) < TerrainLod.NearSquared :
                r.bounds.SqrDistance(eye) > TerrainLod.FarSquared)) return false;
            if (low) count++;
        }
        return count == ReducedTiles && (active ? count > 0 && count < 558 : count == 0);
    }

    internal IEnumerable<Material> SurveySources()
    {
        foreach (var group in _groups) yield return group.source;
    }

    internal void PreviewFarForSurvey(bool enabled)
    {
        _previewFar = enabled;
        _nextUpdate = 0;
    }

    internal bool VerifySurveyMaterials(bool preview)
    {
        int farCount = 0;
        foreach (var (renderer, near, far) in _tiles)
        {
            var material = renderer.sharedMaterial;
            if (material == far) farCount++;
            else if (material != near) return false;
        }
        return farCount == FarCount && (farCount == _tiles.Count) == preview;
    }

    private readonly Dictionary<Material,TerrainNormals> _normals = new();
    internal bool UsingNormals { get; private set; }
    private bool _prime;
    internal bool Ready { get; private set; }
    internal bool Encoding { get; private set; }
    internal bool Reading { get; private set; }
    internal readonly TerrainDepth Depth = new();
    internal int FarCount { get; private set; }
    internal int Switches { get; private set; }
    internal Action<MeshRenderer,Material,Material>? OnSwitch;
    internal Action<MeshRenderer,float>? OnDistance;
    internal double PeakMs { get; private set; }
    internal double BuildMs { get; private set; }
    internal int OccupiedMin { get; private set; } = 4096;
    private readonly Stopwatch _timer = Stopwatch.StartNew();

    internal void Add(TerrainTileSet tiles)
    {
        if (_groups.Count != 0 && _hasLods != tiles.HasLods)
            throw new InvalidOperationException("Mixed terrain LOD layout");
        _hasLods = tiles.HasLods;
        var source = tiles.LateMaterial;
        if (!source || source!.FindPass("Universal 2D") < 0 || tiles.Original.HasPropertyBlock())
            throw new InvalidOperationException("Unsupported terrain colour pass");
        _groups.Add((tiles,source,source.ComputeCRC(),null!));
    }

    internal bool Current()
    {
        foreach (var (tiles, source, crc, _) in _groups)
            if (!source || tiles.LateMaterial != source || source.ComputeCRC() != crc) return false;
        return true;
    }

    internal void Tick(Camera? camera, bool enabled)
    {
        if (!Ready)
        {
            double start = _timer.Elapsed.TotalMilliseconds;
            _build ??= Build();
            bool working = _build.MoveNext();
            PeakMs = Math.Max(PeakMs,_timer.Elapsed.TotalMilliseconds-start);
            if (working) return;
            BuildMs = _timer.Elapsed.TotalMilliseconds;
            Ready = true;
            NOVRPlugin.LogSource?.LogInfo($"[Terrain] Cached {_groups.Count} maps in {BuildMs:F1} ms, peak main slice {PeakMs:F2} ms");
        }
        bool prime = ModConfiguration.Instance.PrimeTerrain.Value;
        if (!prime || !enabled || !camera) Depth.Clear();
        if (!enabled || !camera)
        {
            if (FarCount != 0 || UsingNormals || _usingLods) Restore();
            _nextUpdate = 0;
            return;
        }
        // A toggle needs one immediate refresh. If every tile is far away,
        // keep the normal cadence rather than scanning all 558 each frame.
        // Preserve contact shadows near the terrain, including steep slopes beside the eye.
        // Check before the tile refresh throttle and leave a dead band for low flight.
        var eye = camera!.transform.position;
        bool simplify = ModConfiguration.Instance.SimplifyTerrainNormals.Value &&
            !Physics.CheckSphere(eye, UsingNormals ? 80f : 100f, 1 << 6, QueryTriggerInteraction.Ignore);
        bool lod = _hasLods && ModConfiguration.Instance.DistantTerrainLod.Value;
        if (Time.frameCount < _nextUpdate && _prime == prime && simplify == UsingNormals && lod == _usingLods) return;
        if (simplify && _normals.Count == 0)
        {
            foreach (var (_,near,_,far) in _groups)
                _normals.Add(near,new TerrainNormals(near,far));
        }
        bool changing = simplify != UsingNormals;
        UsingNormals = simplify;
        _prime = prime;
        Depth.Clear();
        bool first = _nextUpdate == 0;
        _nextUpdate = Time.frameCount + 10;
        foreach (var (r,near,far) in _tiles)
        {
            var current = r.sharedMaterial;
            var materials = simplify || changing ? _normals[near] : null;
            if (current != near && current != far && (materials == null || current != materials.Split[0]))
                throw new InvalidOperationException("Terrain material changed");
            float threshold = (_rangeTrial ? 2000f : 10000f) + (first || current == far ? 0 : 500);
            float distanceSquared = r.bounds.SqrDistance(eye);
            OnDistance?.Invoke(r, distanceSquared);
            if (lod && TerrainLod.Update(r, distanceSquared, !_usingLods))
            {
                ReducedTiles += r.forceMeshLod == 1 ? 1 : -1;
                if (_usingLods) LodSwitches++;
            }
            else if (!lod && _usingLods) r.forceMeshLod = 0;
            bool distant = _previewFar || distanceSquared >= threshold*threshold;
            var detailed = simplify ? materials!.Split[0] : near;
            if (prime && !distant) Depth.Add(r,detailed);
            var next = distant ? far : detailed;
            if (current == next) continue;
            if (materials == null) r.sharedMaterial = next;
            else r.sharedMaterials = distant ? materials.Far : simplify ? materials.Split : materials.Near;
            if (!distant && current != far) continue;
            FarCount += distant ? 1 : -1;
            if (!first)
            {
                Switches++;
                OnSwitch?.Invoke(r,current,next);
            }
        }
        _usingLods = lod;
        if (!lod) ReducedTiles = 0;
        if (Depth.Count > 0) TerrainDepth.Active = Depth;
    }

    private static unsafe IntPtr Address(NativeArray<byte> data) => (IntPtr)data.GetUnsafeReadOnlyPtr();

    private IEnumerator Build()
    {
        var shader = Shader.Find("Universal Render Pipeline/Lit");
        if (_groups.Count != 16 || !shader || !shader.isSupported ||
            !SystemInfo.SupportsTextureFormat(TextureFormat.DXT1))
            throw new InvalidOperationException("Unsupported terrain cache");
        var rt = new RenderTexture(Side,Side,0,GraphicsFormat.R8G8B8A8_SRGB)
            { name="NOVR terrain staging", useMipMap=true, autoGenerateMips=false };
        var buffers = new NativeArray<byte>[Levels];
        var requests = new AsyncGPUReadbackRequest[Levels];
        var pointers = new IntPtr[Levels];
        int pending = 0;
        using var cancel = new CancellationTokenSource();
        Task<int>? worker = null;
        try
        {
            if (!rt.Create() || rt.graphicsFormat != GraphicsFormat.R8G8B8A8_SRGB || rt.mipmapCount != Levels)
                throw new InvalidOperationException("Unsupported terrain staging texture");
            int bytes = 0;
            for (int i=0;i<Levels;i++)
            {
                int n = Side >> i;
                buffers[i] = new NativeArray<byte>(n*n*4,Allocator.Persistent,NativeArrayOptions.UninitializedMemory);
                bytes += Math.Max(4,n)*Math.Max(4,n)/2;
            }
            var encoded = new byte[bytes];
            var view = Matrix4x4.zero;
            view.m00 = view.m12 = -1;
            view.m21 = view.m33 = 1;
            view.m23 = -10000;
            var projection = Matrix4x4.Ortho(-20480,20480,-20480,20480,1,20000);
            for (int k=0;k<_groups.Count;k++)
            {
                yield return null;
                var (tiles,source,crc,_) = _groups[k];
                var root = tiles.Original.transform;
                var mesh = root.GetComponent<MeshFilter>().sharedMesh;
                using (var cmd = new CommandBuffer { name="NOVR terrain colour" })
                {
                    cmd.SetRenderTarget(rt);
                    cmd.ClearRenderTarget(false,true,Color.black);
                    cmd.SetViewProjectionMatrices(view*root.worldToLocalMatrix,projection);
                    cmd.DrawMesh(mesh,root.localToWorldMatrix,source,0,source.FindPass("Universal 2D"));
                    cmd.GenerateMips(rt);
                    Graphics.ExecuteCommandBuffer(cmd);
                }
                for (int i=0;i<Levels;i++)
                {
                    requests[i] = AsyncGPUReadback.RequestIntoNativeArray(ref buffers[i],rt,i);
                    pending++;
                }
                Reading = true;
                for (int i=0;i<Levels;i++)
                {
                    while (!requests[i].done) yield return null;
                    if (requests[i].hasError) throw new InvalidOperationException("Terrain colour readback failed");
                    pointers[i] = Address(buffers[i]);
                }
                pending = 0;
                Reading = false;
                var token = cancel.Token;
                worker = Task.Run(() => TerrainBc1.Encode(pointers,Side,encoded,token),token);
                Encoding = true;
                while (!worker.IsCompleted) yield return null;
                Encoding = false;
                int filled = worker.GetAwaiter().GetResult();
                worker = null;
                if (filled == 0) throw new InvalidOperationException("Empty terrain colour map");
                OccupiedMin = Math.Min(OccupiedMin,filled);
                var map = new Texture2D(Side,Side,TextureFormat.DXT1,true,false)
                    { filterMode=FilterMode.Trilinear, wrapMode=TextureWrapMode.Clamp };
                _textures.Add(map);
                map.LoadRawTextureData(encoded);
                map.Apply(false,true);
                var lit = new Material(shader) { renderQueue=2499 };
                _groups[k] = (tiles,source,crc,lit);
                lit.SetTexture("_BaseMap",map);
                lit.SetTexture("_BumpMap",source.GetTexture("_tile_normal"));
                lit.SetTexture("_OcclusionMap",source.GetTexture("_tile_ao"));
                lit.SetFloat("_Smoothness",0);
                lit.EnableKeyword("_NORMALMAP");
                lit.EnableKeyword("_OCCLUSIONMAP");
                foreach (var renderer in tiles.Renderers())
                    _tiles.Add((renderer,source,lit));
            }
            if (_tiles.Count != 558) throw new InvalidOperationException("Incomplete Inverno cache");
        }
        finally
        {
            // The readbacks and encoder borrow the same persistent buffers.
            // Drain outstanding work only on cancellation before releasing them.
            cancel.Cancel();
            if (worker != null && !worker.IsCompleted) Task.WaitAny(worker);
            for (int i=0;i<pending;i++)
                if (!requests[i].done) requests[i].WaitForCompletion();
            foreach (var data in buffers) if (data.IsCreated) data.Dispose();
            Object.Destroy(rt);
        }
    }

    private void Restore()
    {
        foreach (var (r,near,far) in _tiles)
        {
            if (!r) continue;
            if (_hasLods) r.forceMeshLod = 0;
            var current = r.sharedMaterial;
            if (_normals.TryGetValue(near,out var materials))
            {
                if (current == far || current == materials.Split[0]) r.sharedMaterials = materials.Near;
                // Late Terrain can replace slot zero before the cache is disposed.
                else if (current && current != near) r.sharedMaterials = new[]{ current };
            }
            else if (far && current == far) r.sharedMaterial = near;
        }
        _usingLods = false;
        ReducedTiles = 0;
        UsingNormals = false;
        FarCount = 0;
    }

    public void Dispose()
    {
        Depth.Clear();
        (_build as IDisposable)?.Dispose();
        Restore();
        foreach (var materials in _normals.Values) materials.Dispose();
        _normals.Clear();
        foreach (var group in _groups) if (group.far) Object.Destroy(group.far);
        foreach (var map in _textures) Object.Destroy(map);
        _groups.Clear();
        _tiles.Clear();
        _textures.Clear();
    }
}

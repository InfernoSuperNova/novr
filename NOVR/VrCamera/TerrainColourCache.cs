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
internal sealed class TerrainColourCache : IDisposable
{
    private const int Side = 2048, Levels = 12;
    private readonly List<(TerrainTileSet tiles, Material source, int crc, Material far)> _groups = new();
    private readonly List<Texture2D> _textures = new();
    private readonly List<(MeshRenderer renderer, Material near, Material far)> _tiles = new();
    private IEnumerator? _build;
    private int _nextUpdate;
    private bool _prime;
    internal bool Ready { get; private set; }
    internal bool Encoding { get; private set; }
    internal bool Reading { get; private set; }
    internal readonly TerrainDepth Depth = new();
    internal int FarCount { get; private set; }
    internal int Switches { get; private set; }
    internal Action<MeshRenderer,Material,Material>? OnSwitch;
    internal double PeakMs { get; private set; }
    internal double BuildMs { get; private set; }
    internal int OccupiedMin { get; private set; } = 4096;
    private readonly Stopwatch _timer = Stopwatch.StartNew();

    internal void Add(TerrainTileSet tiles)
    {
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
            if (FarCount != 0) Restore();
            _nextUpdate = 0;
            return;
        }
        // A toggle needs one immediate refresh. If every tile is far away,
        // keep the normal cadence rather than scanning all 558 each frame.
        if (Time.frameCount < _nextUpdate && _prime == prime) return;
        _prime = prime;
        Depth.Clear();
        bool first = _nextUpdate == 0;
        _nextUpdate = Time.frameCount + 10;
        var eye = camera!.transform.position;
        foreach (var (r,near,far) in _tiles)
        {
            var current = r.sharedMaterial;
            if (current != near && current != far)
                throw new InvalidOperationException("Terrain material changed");
            float threshold = first || current == far ? 10000 : 10500;
            bool distant = r.bounds.SqrDistance(eye) >= threshold*threshold;
            if (prime && !distant) Depth.Add(r,near);
            if (distant == (current == far)) continue;
            var next = distant ? far : near;
            r.sharedMaterial = next;
            FarCount += distant ? 1 : -1;
            if (!first)
            {
                Switches++;
                OnSwitch?.Invoke(r,current,next);
            }
        }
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
            if (r && far && r.sharedMaterial == far) r.sharedMaterial = near;
        FarCount = 0;
    }

    public void Dispose()
    {
        Depth.Clear();
        (_build as IDisposable)?.Dispose();
        Restore();
        foreach (var group in _groups) if (group.far) Object.Destroy(group.far);
        foreach (var map in _textures) Object.Destroy(map);
        _groups.Clear();
        _tiles.Clear();
        _textures.Clear();
    }
}

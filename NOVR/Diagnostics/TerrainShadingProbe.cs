using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace NOVR.Diagnostics;

// Isolated cost probe. The flat Lit arm deliberately loses terrain detail.
// Compare only the GPU pass samples, never report FPS from this test.
internal sealed class TerrainShadingProbe : IDisposable
{
    private readonly List<(MeshRenderer tile, Material normal, Material late)> _tiles = new();
    private readonly Dictionary<Material,Material> _late = new();
    private readonly Dictionary<Texture2D,Texture2D> _copies = new();
    private readonly Material _plain;
    private readonly StreamWriter _log;
    private readonly int _first = Time.frameCount + 1;
    private static readonly int[] Order = { 0,1,2,2,1,0 };
    private int _arm;
    private readonly Camera? _distanceCamera;
    private readonly bool _mipTail = Environment.GetEnvironmentVariable("NOVR_TERRAIN_MIPS") == "1";
    private readonly bool _bake = Environment.GetEnvironmentVariable("NOVR_TERRAIN_BAKE") == "1";
    private readonly bool _compact = Environment.GetEnvironmentVariable("NOVR_BAKE_COMPACT") == "1";
    private readonly bool _bc1 = Environment.GetEnvironmentVariable("NOVR_BAKE_BC1") == "1";
    private readonly List<Texture> _maps = new();

    // Inverno probe only. Each original mesh spans 40960 local metres.
    // UV0 = .5 - localXZ / 40960 on all 16 sources. Project original geometry
    // so slope, vegetation and snow use the same inputs as the forward draw.
    private void Bake(MeshRenderer tile, Material source, Material lit, StreamWriter log)
    {
        var root = tile.transform.parent.parent;
        var mesh = root.GetComponent<MeshFilter>().sharedMesh;
        int pass = source.FindPass("Universal 2D");
        if (!mesh.name.StartsWith("terrain_inland1_x", StringComparison.Ordinal) ||
            mesh.subMeshCount != 1 || pass < 0 || !root.GetComponent<MeshRenderer>().forceRenderingOff)
            throw new InvalidOperationException($"Unsupported bake {mesh.name} pass={pass}");
        int side = _compact ? 1024 : 2048;
        var map = new RenderTexture(side,side,0,RenderTextureFormat.ARGB32,RenderTextureReadWrite.sRGB)
        {
            name = "NOVR terrain colour", useMipMap = true, autoGenerateMips = false,
            filterMode = FilterMode.Trilinear, wrapMode = TextureWrapMode.Clamp
        };
        _maps.Add(map);
        if (!map.Create()) throw new InvalidOperationException("Terrain map allocation failed");
        var view = Matrix4x4.zero;
        view.m00 = view.m12 = -1;
        view.m21 = view.m33 = 1;
        view.m23 = -10000;
        var projection = Matrix4x4.Ortho(-20480,20480,-20480,20480,1,20000);
        using var cmd = new CommandBuffer { name = "NOVR bake terrain colour" };
        int scratch = Shader.PropertyToID("_NOVRTerrainBakeScratch");
        if (_compact)
        {
            cmd.GetTemporaryRT(scratch,2048,2048,0,FilterMode.Bilinear,RenderTextureFormat.ARGB32,RenderTextureReadWrite.sRGB);
            cmd.SetRenderTarget(scratch);
        }
        else cmd.SetRenderTarget(map);
        cmd.ClearRenderTarget(false,true,Color.black);
        cmd.SetViewProjectionMatrices(view * root.worldToLocalMatrix, projection);
        cmd.DrawMesh(mesh,root.localToWorldMatrix,source,0,pass);
        if (_compact)
        {
            cmd.Blit(scratch,map);
            cmd.ReleaseTemporaryRT(scratch);
        }
        cmd.GenerateMips(map);
        Graphics.ExecuteCommandBuffer(cmd);
        lit.SetTexture("_BaseMap",map);
        var sample = AsyncGPUReadback.Request(map, _compact ? 4 : 5, TextureFormat.RGBA32);
        sample.WaitForCompletion();
        if (sample.hasError) throw new InvalidOperationException("Terrain bake readback failed");
        int filled = 0;
        foreach (var pixel in sample.GetData<Color32>())
            if (pixel.r + pixel.g + pixel.b > 0) filled++;
        log.WriteLine($"bake {mesh.name} pass={pass} filled={filled}/4096 side={side}");
        if (filled == 0) throw new InvalidOperationException("Terrain bake empty");
        if (!_bc1) return;

        // Diagnostic quality check. Synchronous compression must stay out of gameplay.
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var texture = new Texture2D(side,side,TextureFormat.RGB24,true,false)
            { filterMode = map.filterMode, wrapMode = map.wrapMode };
        _maps.Add(texture);
        var restore = RenderTexture.active;
        try
        {
            RenderTexture.active = map;
            texture.ReadPixels(new Rect(0,0,side,side),0,0,false);
        }
        finally { RenderTexture.active = restore; }
        texture.Apply(true,false);
        texture.Compress(false);
        if (texture.format != TextureFormat.DXT1)
            throw new InvalidOperationException($"Expected BC1, got {texture.format}");
        texture.Apply(false,true);
        lit.SetTexture("_BaseMap",texture);
        map.Release();
        log.WriteLine($"BC1 {mesh.name} ms={watch.Elapsed.TotalMilliseconds:F2}");
    }

    private Texture2D DetailTail(Texture2D source, int size)
    {
        if (_copies.TryGetValue(source,out var existing))
        {
            if (existing.width != size) throw new InvalidOperationException("Ambiguous mip selection");
            return existing;
        }
        int first = 0;
        while ((source.width >> first) > size) first++;
        if (source.width != source.height || source.width >> first != size || source.mipmapCount <= first)
            throw new InvalidOperationException($"Unsupported texture {source.name}");
        var tail = new Texture2D(size,size,source.graphicsFormat,source.mipmapCount-first,
            UnityEngine.Experimental.Rendering.TextureCreationFlags.MipChain)
        {
            wrapModeU=source.wrapModeU, wrapModeV=source.wrapModeV, filterMode=source.filterMode,
            mipMapBias=source.mipMapBias, anisoLevel=source.anisoLevel
        };
        _copies.Add(source,tail);
        tail.Apply(false,true);
        if (tail.mipmapCount != source.mipmapCount-first || tail.graphicsFormat != source.graphicsFormat)
            throw new InvalidOperationException("Invalid detail mip chain");
        for (int i=0;i<tail.mipmapCount;i++) Graphics.CopyTexture(source,0,i+first,tail,0,i);
        return tail;
    }
    private readonly HashSet<MeshRenderer> _far = new();

    internal TerrainShadingProbe(string output, bool filter = false, int expectedTiles = 576, bool startLate = false, Camera? distanceCamera = null, Camera? farView = null)
    {
        _distanceCamera = distanceCamera;
        if ((_bc1 && (_compact || !_bake)) || (_bake && (!farView || _mipTail || expectedTiles != 558)))
            throw new InvalidOperationException("Terrain bake needs the Inverno far comparison");
        var shader = Shader.Find("Universal Render Pipeline/Lit");
        if (!shader || !shader.isSupported) throw new InvalidOperationException("Missing control shader");
        int queue = startLate ? 2499 : 2000;
        _plain = new Material(shader) { renderQueue = queue };
        _log = File.CreateText(Path.Combine(output,"terrain-shading.csv"));
        _log.WriteLine("frame,arm,tiles,plain");
        try
        {
            using var info = File.CreateText(Path.Combine(output,"terrain-material.txt"));
            info.WriteLine($"plainQueue={queue}");
            info.WriteLine($"filtering={QualitySettings.anisotropicFiltering}");
            int changed = 0;
            foreach (var tile in Object.FindObjectsByType<MeshRenderer>(FindObjectsSortMode.None))
            {
                if (tile.name != "NOVR terrain tile") continue;
                var mat = tile.sharedMaterial;
                if (!mat || mat.shader.name != "Shader Graphs/TerrainShader2" || mat.renderQueue != queue)
                    throw new InvalidOperationException("Unexpected terrain shader");
                if (!_late.TryGetValue(mat,out var late))
                {
                    late = farView && !_mipTail ? new Material(_plain) :
                        new Material(mat) { renderQueue = filter || farView ? queue : startLate ? 2000 : 2499 };
                    _late.Add(mat,late);
                    if (farView && !_mipTail)
                    {
                        foreach (var (property,sourceName) in new[] { ("_BaseMap","_tile_basecolor"),
                            ("_BumpMap","_tile_normal"), ("_OcclusionMap","_tile_ao") })
                        {
                            var source = mat.GetTexture(sourceName);
                            if (!source || !late.HasProperty(property)) throw new InvalidOperationException($"Missing {sourceName} or {property}");
                            late.SetTexture(property,source);
                        }
                        late.SetFloat("_Smoothness",0);
                        late.EnableKeyword("_NORMALMAP");
                        late.EnableKeyword("_OCCLUSIONMAP");
                        if (_bake) Bake(tile,mat,late,info);
                    }
                    info.WriteLine($"{mat.name} {mat.shader.name} {mat.renderQueue} {string.Join(" ",mat.shaderKeywords)}");
                    foreach (var name in mat.GetTexturePropertyNames())
                    {
                        var tex = mat.GetTexture(name);
                        if (farView && _mipTail && tex is Texture2D detail)
                        {
                            int size = name.Contains("_micro_") ? 4 : name.Contains("_macro_") ? 64 : 0;
                            if (size > 0) late.SetTexture(name, DetailTail(detail,size));
                        }
                        if (filter && tex is Texture2D source && source.mipmapCount > 1 && source.anisoLevel > 0 &&
                            (!startLate || source.name == "ColorNoise"))
                        {
                            if (!_copies.TryGetValue(source,out var copy))
                            {
                                copy = new Texture2D(source.width, source.height, source.graphicsFormat,
                                    source.mipmapCount, UnityEngine.Experimental.Rendering.TextureCreationFlags.MipChain)
                                {
                                    wrapModeU = source.wrapModeU, wrapModeV = source.wrapModeV,
                                    filterMode = source.filterMode, mipMapBias = source.mipMapBias
                                };
                                _copies.Add(source,copy);
                                copy.Apply(false,true);
                                Graphics.CopyTexture(source,copy);
                                copy.anisoLevel = 0;
                                if (copy == source || copy.graphicsFormat != source.graphicsFormat ||
                                    copy.mipmapCount != source.mipmapCount || copy.anisoLevel != 0 || source.anisoLevel <= 0)
                                    throw new InvalidOperationException("Terrain texture copy failed");
                            }
                            late.SetTexture(name,copy);
                            if (late.GetTexture(name) != copy) throw new InvalidOperationException("Missing terrain texture");
                        }
                        if (tex) info.WriteLine($"{name} {tex.name} {tex.width}x{tex.height} {tex.filterMode} aniso={tex.anisoLevel} mips={tex.mipmapCount}");
                    }
                }
                bool replace = !farView || tile.bounds.SqrDistance(farView!.transform.position) >= 10000f*10000f;
                if (replace) changed++;
                _tiles.Add((tile,mat,replace ? late : mat));
            }
            if (farView)
            {
                info.WriteLine($"distant {(_bake ? "baked" : _mipTail ? "mip" : "Lit")} tiles={changed}/{_tiles.Count}");
                if (_mipTail && _copies.Count < 8) throw new InvalidOperationException("Missing detail copies");
                if (changed == 0 || changed == _tiles.Count) throw new InvalidOperationException("Invalid distant terrain subset");
            }
            info.WriteLine($"private filter copies={_copies.Count}");
            if (filter && startLate && _copies.Count != 1) throw new InvalidOperationException("Expected one shared noise texture");
            if (filter && _copies.Count == 0) throw new InvalidOperationException("No eligible terrain textures");
            if (_tiles.Count != expectedTiles) throw new InvalidOperationException($"Unexpected terrain tile count {_tiles.Count}");
        }
        catch { Dispose(); throw; }
    }

    internal void Apply(bool lateOrder)
    {
        foreach (var (tile,normal,late) in _tiles)
            tile.sharedMaterial = lateOrder ? late : normal;
    }

    internal int Switches { get; private set; }

    internal void UpdateDistance(Vector3 eye, bool active)
    {
        for (int i = 0; i < _tiles.Count; i++)
        {
            var (tile, normal, current) = _tiles[i];
            if (tile.sharedMaterial != (active ? current : normal))
                throw new InvalidOperationException("Lost terrain bake binding");
            // Reload full detail at 10 km. Require a further 500 m before
            // moving the same tile back to the baked shader.
            float threshold = current == normal ? 10500 : 10000;
            bool far = tile.bounds.SqrDistance(eye) >= threshold * threshold;
            if (far == (current != normal)) continue;
            var next = far ? _late[normal] : normal;
            _tiles[i] = (tile, normal, next);
            if (active) tile.sharedMaterial = next;
            Switches++;
        }
    }

    internal bool Valid(bool lateOrder)
    {
        foreach (var (tile,normal,late) in _tiles)
            if (!tile || !tile.enabled || !tile.gameObject.activeInHierarchy || tile.forceRenderingOff ||
                tile.sharedMaterial != (lateOrder ? late : normal)) return false;
        return true;
    }

    private Material Selected(MeshRenderer tile, Material normal, Material alternate)
    {
        if (_distanceCamera != null) return _far.Contains(tile) ? _plain : normal;
        return _arm==0 ? normal : _arm==1 ? alternate : _plain;
    }

    // Called at end of frame. Switch at least four frames before
    // each sampled draw so the setter cost stays out of that sample.
    internal void Advance()
    {
        int n = Time.frameCount-_first;
        if (n%10==0)
        {
            foreach (var (tile,normal,late) in _tiles)
                if (!tile.enabled || !tile.gameObject.activeInHierarchy || tile.forceRenderingOff ||
                    tile.sharedMaterial != Selected(tile,normal,late))
                    throw new InvalidOperationException("Terrain probe lost a tile");
            _log.WriteLine($"{Time.frameCount},{_arm},{_tiles.Count},{(_distanceCamera != null ? _far.Count : _arm==2 ? _tiles.Count : 0)}");
        }
        if (n%10!=5) return;
        _arm = Order[(n/10+1)%Order.Length];
        _far.Clear();
        if (_distanceCamera != null && _arm != 0)
        {
            // Classify from the closest point of the whole world-space tile
            // at the switch. Both eyes keep that choice until the next switch.
            Vector3 eye = _distanceCamera.transform.position;
            float radius = _arm==1 ? 3000 : 10000;
            foreach (var (tile,_,_) in _tiles)
                if (tile.bounds.SqrDistance(eye) >= radius*radius) _far.Add(tile);
        }
        foreach (var (tile,normal,late) in _tiles)
            tile.sharedMaterial = Selected(tile,normal,late);
    }

    public void Dispose()
    {
        foreach (var (tile,normal,_) in _tiles)
            if (tile) tile.sharedMaterial = normal;
        foreach (var material in _late.Values) Object.Destroy(material);
        foreach (var texture in _copies.Values) Object.Destroy(texture);
        foreach (var map in _maps) Object.Destroy(map);
        Object.Destroy(_plain);
        _log.Dispose();
    }
}

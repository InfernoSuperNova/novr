using System;
using System.Collections;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace NOVR.VrCamera;

// Build under an inactive child. The original mesh and its collider are
// untouched. Swap renderers only after every tile has been uploaded.
internal sealed class TerrainTileSet : IDisposable
{
    private readonly List<Mesh> _meshes = new();
    private Material? _late;
    private int _sourceCrc;
    private GameObject _root = null!;
    private bool _hidden;
    private MeshRenderer _original = null!;

    internal IReadOnlyList<Mesh> Meshes => _meshes;
    internal MeshRenderer Original => _original;
    internal Material? LateMaterial => _late;
    internal MeshRenderer[] Renderers() => _root.GetComponentsInChildren<MeshRenderer>(true);
    internal bool HasLods { get; private set; }
    internal long BufferBytes { get; private set; }
    internal int TriangleCount { get; private set; }
    internal double MainMs { get; private set; }
    internal double PeakSliceMs { get; private set; }
    internal volatile bool Splitting;

    internal IEnumerator Build(MeshRenderer r, Mesh mesh, int side = 12, bool scenery = false, bool buildLods = false)
    {
        var timer = System.Diagnostics.Stopwatch.StartNew();
        var materials = r.sharedMaterials;
        if (mesh.vertexBufferCount != 1 || mesh.subMeshCount != materials.Length || materials.Length == 0 ||
            (!scenery && materials.Length != 1) || (scenery && r.isPartOfStaticBatch))
            throw new InvalidOperationException("Unexpected terrain layout");
        int stride = mesh.GetVertexBufferStride(0);
        if (scenery ? stride is not (52 or 60) : stride != TerrainPartition.Stride)
            throw new InvalidOperationException("Unsupported vertex stride");
        var ranges = new SubMeshDescriptor[materials.Length];
        int indexCount = 0;
        for (int sub = 0; sub < materials.Length; sub++)
        {
            var range = ranges[sub] = mesh.GetSubMesh(sub);
            if (!materials[sub] || range.topology != MeshTopology.Triangles || range.indexStart != indexCount ||
                range.baseVertex != 0 || range.indexCount <= 0 || range.indexCount % 3 != 0)
                throw new InvalidOperationException("Unexpected submesh layout");
            indexCount = checked(indexCount + range.indexCount);
        }
        _original = r;
        _root = new GameObject(scenery ? "NOVR scenery tiles" : "NOVR terrain tiles");
        _root.SetActive(false);
        _root.transform.SetParent(r.transform, false);
        if (mesh.GetVertexAttributeFormat(VertexAttribute.Position) != VertexAttributeFormat.Float32 ||
            mesh.GetVertexAttributeOffset(VertexAttribute.Position) != 0 ||
            mesh.GetVertexAttributeDimension(VertexAttribute.Position) != 3 ||
            mesh.indexFormat != IndexFormat.UInt32)
            throw new InvalidOperationException("Unsupported terrain layout");
        var attrs = mesh.GetVertexAttributes();
        var packing = scenery ? null : Environment.GetEnvironmentVariable("NOVR_TERRAIN_PACK");
        bool lod = !scenery && Environment.GetEnvironmentVariable("NOVR_HUD_TEST_PROFILE") == "mission-perf" &&
            (Environment.GetEnvironmentVariable("NOVR_WORLD_RANGES") == "lod" ||
             Environment.GetEnvironmentVariable("NOVR_DISTANT_LOD") is "active" or "control" or "tracking" or "verify");
        if (buildLods && (scenery || packing != null || lod))
            throw new InvalidOperationException("Incompatible terrain mesh modes");
        HasLods = buildLods;
        bool compact = packing == "1";
        if (compact || packing == "paired")
        {
            if (attrs.Length != 4 || !SystemInfo.SupportsVertexAttributeFormat(VertexAttributeFormat.SNorm16,4))
                throw new InvalidOperationException("Compact terrain layout unsupported");
            for (int j=0; j<4; j++)
                if (attrs[j].attribute != TerrainVertexPacking.Layout[j].attribute ||
                    attrs[j].format != VertexAttributeFormat.Float32 ||
                    attrs[j].dimension != (j == 1 ? 3 : TerrainVertexPacking.Layout[j].dimension))
                    throw new InvalidOperationException("Unrecognized terrain vertex layout");
            if (compact) attrs = TerrainVertexPacking.Layout;
        }
        int outputStride = compact ? TerrainVertexPacking.Stride : stride;
        var bounds = mesh.bounds;
        bool solar = scenery && mesh.name == "terrain_inland1_solarfarm1";
        long bufferBytes = 0;
        int total = 0;
        double peak = 0, active = 0;
        double start = 0;
        void Sample()
        {
            double elapsed = timer.Elapsed.TotalMilliseconds - start;
            active += elapsed;
            peak = Math.Max(peak, elapsed);
        }
        TerrainPartition.Tile?[][] groups;
        var vertices = new NativeArray<byte>(checked(mesh.vertexCount*stride), Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
        var indices = default(NativeArray<int>);
        try
        {
            indices = new NativeArray<int>(indexCount, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            using (var vb = mesh.GetVertexBuffer(0))
            using (var ib = mesh.GetIndexBuffer())
            {
                // Results are short-lived even when the destination is persistent.
                // Record each completion independently. Solar's 60 MiB vertex
                // stream and 6 MiB index stream may finish on different frames.
                bool vertexDone = false, indexDone = false, vertexError = false, indexError = false;
                var readV = AsyncGPUReadback.RequestIntoNativeArray(ref vertices, vb, vertices.Length, 0,
                    request => { vertexError = request.hasError; vertexDone = true; });
                var readI = default(AsyncGPUReadbackRequest);
                bool pending = false;
                try
                {
                    readI = AsyncGPUReadback.RequestIntoNativeArray(ref indices, ib, checked(indices.Length*sizeof(int)), 0,
                        request => { indexError = request.hasError; indexDone = true; });
                    pending = true;
                    Sample();
                    while (!vertexDone || !indexDone) yield return null;
                    start = timer.Elapsed.TotalMilliseconds;
                    if (vertexError || indexError)
                        throw new InvalidOperationException($"Terrain readback failed: vertices={vertexError} indices={indexError}");
                }
                finally
                {
                    // Only cancellation can reach disposal with a pending write.
                    if (!vertexDone && !readV.done) readV.WaitForCompletion();
                    if (pending && !indexDone && !readI.done) readI.WaitForCompletion();
                }
            }
            using var stop = new CancellationTokenSource();
            var token = stop.Token;
            var work = Task.Run(() =>
            {
                Splitting = true;
                try
                {
                    var result = new TerrainPartition.Tile?[ranges.Length][];
                    for (int sub = 0; sub < ranges.Length; sub++)
                    {
                        var range = ranges[sub];
                        var slice = indices.GetSubArray(range.indexStart, range.indexCount);
                        result[sub] = TerrainPartition.Split(vertices, slice, bounds, token, side, stride, chunk: solar);
                        if (lod || buildLods)
                            foreach (var piece in result[sub])
                            {
                                token.ThrowIfCancellationRequested();
                                if (piece == null) continue;
                                if (buildLods)
                                    piece.Reduced = new TerrainPartition.Tile(Array.Empty<byte>(), TerrainLod.Reduce(piece, TerrainLod.ErrorLimit));
                                else Diagnostics.TerrainLodTrial.Reduce(piece);
                            }
                        if (compact)
                        {
                            var pieces = result[sub];
                            for (int i=0; i<pieces.Length; i++)
                                if (pieces[i] is { } tile)
                                    pieces[i] = new TerrainPartition.Tile(TerrainVertexPacking.Pack(tile.Vertices,token),tile.Indices);
                        }
                    }
                    return result;
                }
                finally { Splitting = false; }
            }, token);
            Sample();
            try
            {
                while (!work.IsCompleted) yield return null;
                start = timer.Elapsed.TotalMilliseconds;
                groups = work.GetAwaiter().GetResult();
            }
            finally
            {
                // The worker holds pointers into both readbacks. Stop it before
                // freeing them, even when the map unloads mid-partition.
                if (!work.IsCompleted)
                {
                    stop.Cancel();
                    try { work.GetAwaiter().GetResult(); }
                    catch (OperationCanceledException ex) when (ex.CancellationToken == token) { }
                }
            }
        }
        finally
        {
            if (indices.IsCreated) indices.Dispose();
            vertices.Dispose();
        }
        for (int sub = 0; sub < groups.Length; sub++)
        {
            var pieces = groups[sub];
            for (int cell = 0; cell < pieces.Length; cell++)
            {
                var part = pieces[cell];
                if (part == null) continue;
                var tile = new Mesh { name = solar ? "NOVR solar tile" : scenery ? "NOVR scenery tile" : "NOVR terrain tile" };
                _meshes.Add(tile);
                tile.SetVertexBufferParams(part.Vertices.Length/outputStride, attrs);
                if (tile.GetVertexBufferStride(0) != outputStride)
                    throw new InvalidOperationException("Vertex layout mismatch");
                tile.SetVertexBufferData<byte>(part.Vertices, 0, 0, part.Vertices.Length);
                if (part.Reduced != null && (buildLods || Diagnostics.TerrainLodTrial.Shared))
                    TerrainLod.UploadIndices(tile, part.Indices, part.Reduced.Indices);
                else
                {
                    tile.SetIndexBufferParams(part.Indices.Length, IndexFormat.UInt16);
                    tile.SetIndexBufferData<ushort>(part.Indices, 0, 0, part.Indices.Length);
                    tile.subMeshCount = 1;
                    tile.SetSubMesh(0, new SubMeshDescriptor(0, part.Indices.Length, MeshTopology.Triangles));
                }
                tile.RecalculateBounds();
                tile.UploadMeshData(true);
                Attach(tile, materials[sub], sub);
                if (buildLods) bufferBytes += part.Reduced!.Indices.Length * sizeof(ushort);
                else if (part.Reduced != null)
                    Diagnostics.TerrainLodTrial.Add(_root.transform.GetChild(_root.transform.childCount-1)
                        .GetComponent<MeshRenderer>(), tile, part.Reduced, part.Indices.Length);
                if (packing == "paired")
                    Diagnostics.TerrainPackTrial.Add(_root.transform.GetChild(_root.transform.childCount-1)
                        .GetComponent<MeshFilter>(), tile, part);
                int length = part.Indices.Length;
                bufferBytes += part.Vertices.Length + length*sizeof(ushort);
                total += length;
                pieces[cell] = null;
                if (timer.Elapsed.TotalMilliseconds - start >= 1)
                {
                    Sample();
                    yield return null;
                    start = timer.Elapsed.TotalMilliseconds;
                }
            }
        }
        Sample();
        if (total != indexCount) throw new InvalidOperationException("Invalid terrain partition");
        TriangleCount = total / 3;
        BufferBytes = bufferBytes;
        MainMs = active;
        PeakSliceMs = peak;
    }

    private void Attach(Mesh tile, Material material, int sub)
    {
        var r = _original;
        var go = new GameObject(tile.name) { layer = r.gameObject.layer };
        go.transform.SetParent(_root.transform, false);
        go.AddComponent<MeshFilter>().sharedMesh = tile;
        var t = go.AddComponent<MeshRenderer>();
        if (HasLods) t.forceMeshLod = 0;
        t.sharedMaterial = material;
        t.lightmapIndex = r.lightmapIndex;
        t.lightmapScaleOffset = r.lightmapScaleOffset;
        t.shadowCastingMode = r.shadowCastingMode;
        t.receiveShadows = r.receiveShadows;
        t.renderingLayerMask = r.renderingLayerMask;
        t.reflectionProbeUsage = r.reflectionProbeUsage;
        t.lightProbeUsage = r.lightProbeUsage;
        t.probeAnchor = r.probeAnchor;
        t.motionVectorGenerationMode = r.motionVectorGenerationMode;
        t.allowOcclusionWhenDynamic = r.allowOcclusionWhenDynamic;
        if (!r.HasPropertyBlock()) return;
        var block = new MaterialPropertyBlock();
        r.GetPropertyBlock(block);
        t.SetPropertyBlock(block);
        r.GetPropertyBlock(block, sub);
        if (!block.isEmpty) t.SetPropertyBlock(block, 0);
    }

    // The four original materials may be shared with other renderers.
    // Keep one private copy per quadrant and follow live property changes.
    internal void UpdateOrder(Material source, bool requested)
    {
        bool late = requested && source.renderQueue == 2000;
        if (!late && !_late) return;
        if (late && _late)
        {
            int crc = source.ComputeCRC();
            if (crc == _sourceCrc) return;
            _late!.CopyPropertiesFromMaterial(source);
            _late.renderQueue = 2499;
            _sourceCrc = crc;
            return;
        }
        if (late)
        {
            _late = new Material(source) { renderQueue = 2499 };
            _sourceCrc = source.ComputeCRC();
        }
        foreach (var renderer in _root.GetComponentsInChildren<MeshRenderer>(true))
            renderer.sharedMaterial = late ? _late! : source;
        if (!late)
        {
            Object.Destroy(_late);
            _late = null;
        }
    }

    internal void Apply(bool split)
    {
        _hidden = split;
        _original.forceRenderingOff = split;
        _root.SetActive(split);
    }

    internal bool Valid(bool split) => _original && _root && _original.enabled && _original.forceRenderingOff == split &&
        _root.activeInHierarchy == split;

    public void Dispose()
    {
        if (_hidden && _original) _original.forceRenderingOff = false;
        if (_root)
        {
            _root.SetActive(false);
            Object.Destroy(_root);
        }
        if (_late) Object.Destroy(_late);
        _late = null;
        foreach (var mesh in _meshes) Object.Destroy(mesh);
    }
}

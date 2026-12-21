using System;
using System.IO;
using System.Runtime.InteropServices;
using UnityEngine;
using UnityEngine.Rendering;

namespace NOVR.VrCamera;

// One optional native module for the process. Workers only consume managed
// copies of the tile data. All mesh and renderer changes stay on the main thread.
internal static class TerrainLod
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibraryW(string path);

    private static IntPtr _module;

    // The alternate distance is restricted to isolated flight comparisons.
    internal static readonly float Minimum = Environment.GetEnvironmentVariable("NOVR_HUD_TEST_PROFILE") == "mission-perf" &&
        Environment.GetEnvironmentVariable("NOVR_LOD_RANGE") == "30" ? 30000f : 50000f;
    internal static float ErrorLimit => Minimum * .0002f;
    internal static float Start => Minimum + 1250f;
    internal static float NearSquared => Minimum * Minimum;
    internal static float FarSquared => (Minimum + 2000f) * (Minimum + 2000f);

    internal static bool Available()
    {
        if (_module != IntPtr.Zero) return true;
        string path = Path.Combine(Path.GetDirectoryName(NOVRPlugin.PluginFile)!, "TerrainLod.dll");
        if (File.Exists(path)) _module = LoadLibraryW(Path.GetFullPath(path));
        if (_module != IntPtr.Zero) return true;
        NOVRPlugin.LogSource?.LogWarning("[Terrain] Cannot load TerrainLod.dll beside NOVR.dll. Keeping full tile detail.");
        return false;
    }

    [DllImport("TerrainLod",CallingConvention=CallingConvention.Cdecl)]
    private static extern int reduce_terrain([Out] ushort[] output, ushort[] indices, int count,
        byte[] vertices, int vertexCount, int stride, float error, out float actual);

    internal static ushort[] Reduce(TerrainPartition.Tile tile, float limit)
    {
        const int stride = TerrainPartition.Stride;
        int n = tile.Vertices.Length / stride;
        var result = new ushort[tile.Indices.Length];
        int count = reduce_terrain(result, tile.Indices, result.Length, tile.Vertices, n, stride, limit, out float error);
        if (count <= 0 || count > result.Length || count % 3 != 0 || !(error >= 0 && error <= limit + .001f))
            throw new InvalidOperationException($"Invalid terrain reduction {count} {error}");
        Array.Resize(ref result, count);
        foreach (ushort index in result)
            if (index >= n) throw new InvalidOperationException("Invalid shared terrain index");
        return result;
    }

    internal static bool Update(MeshRenderer renderer, float squared, bool first)
    {
        bool reduced = renderer.forceMeshLod == 1;
        float threshold = first ? Start : Minimum + (reduced ? 1000f : 1500f);
        bool next = squared >= threshold * threshold;
        if (next == reduced) return false;
        renderer.forceMeshLod = (short)(next ? 1 : 0);
        return true;
    }

    internal static void UploadIndices(Mesh mesh, ushort[] full, ushort[] low)
    {
        int total = full.Length + low.Length;
        mesh.SetIndexBufferParams(total, IndexFormat.UInt16);
        mesh.SetIndexBufferData(full, 0, 0, full.Length);
        mesh.SetIndexBufferData(low, 0, full.Length, low.Length);
        mesh.subMeshCount = 1;
        mesh.SetSubMesh(0, new SubMeshDescriptor(0, total, MeshTopology.Triangles));
        mesh.lodCount = 2;
        mesh.SetLods(new[] { new MeshLodRange(0, (uint)full.Length),
            new MeshLodRange((uint)full.Length, (uint)low.Length) }, 0);
        var ranges = mesh.GetLods(0);
        if (ranges.Length != 2 || ranges[0].indexStart != 0 || ranges[0].indexCount != full.Length ||
            ranges[1].indexStart != full.Length || ranges[1].indexCount != low.Length)
            throw new InvalidOperationException("Invalid shared terrain ranges");
    }
}

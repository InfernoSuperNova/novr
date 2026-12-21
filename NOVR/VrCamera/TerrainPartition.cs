using System;
using System.Threading;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using UnityEngine;

// The terrain asset has a single interleaved vertex stream with Float32
// positions at byte zero. No Unity object access is allowed on the worker.
namespace NOVR.VrCamera;

internal static class TerrainPartition
{
    internal const int Stride = 48;

    internal sealed class Tile
    {
        internal readonly byte[] Vertices;
        internal readonly ushort[] Indices;
        internal Tile? Reduced;
        internal Tile(byte[] vertices, ushort[] indices)
        {
            Vertices = vertices;
            Indices = indices;
        }
    }

    internal static unsafe Tile?[] Split(NativeArray<byte> vertices, NativeArray<int> indices, Bounds bounds,
        CancellationToken cancellation, int side, int stride = Stride, bool chunk = false)
    {
        cancellation.ThrowIfCancellationRequested();
        if (stride is not (48 or 52 or 60)) throw new ArgumentOutOfRangeException(nameof(stride));
        int vertexCount = vertices.Length / stride;
        if (vertexCount == 0 || vertices.Length % stride != 0 || indices.Length % 3 != 0 ||
            bounds.size.x <= 0 || bounds.size.z <= 0)
            throw new ArgumentException("Unexpected terrain layout");
        if (side is not (6 or 8 or 12)) throw new ArgumentOutOfRangeException(nameof(side));
        var result = new Tile?[side*side];
        var counts = new int[result.Length];
        var heads = new int[result.Length];
        var links = new int[indices.Length / 3];
        var min = bounds.min;
        float scaleX = side/bounds.size.x, scaleZ = side/bounds.size.z;
        int Clamp(int c) => c < 0 ? 0 : c >= side ? side - 1 : c;
        // Reverse insertion into a one-based linked list preserves triangle
        // order inside each tile without growing and copying per-cell lists.
        var start = (byte*)vertices.GetUnsafeReadOnlyPtr();
        for (int tri = links.Length - 1; tri >= 0; tri--)
        {
            if ((tri & 4095) == 0) cancellation.ThrowIfCancellationRequested();
            int offset = tri*3;
            int i = indices[offset], j = indices[offset+1], k = indices[offset+2];
            if ((uint)i >= vertexCount || (uint)j >= vertexCount || (uint)k >= vertexCount)
                throw new ArgumentException("Invalid terrain vertex index");
            float* a = (float*)(start + i*stride);
            float* b = (float*)(start + j*stride);
            float* c = (float*)(start + k*stride);
            int x = Clamp((int)(((a[0]+b[0]+c[0])/3f-min.x)*scaleX));
            int z = Clamp((int)(((a[2]+b[2]+c[2])/3f-min.z)*scaleZ));
            int cell = z*side+x;
            links[tri] = heads[cell];
            heads[cell] = tri+1;
            counts[cell] += 3;
        }

        cancellation.ThrowIfCancellationRequested();
        // A solar cell may contain several hundred thousand distinct vertices.
        // Split its ordered triangle chain into complete 16-bit chunks. Bound
        // by index count so even a mesh without shared vertices always fits.
        if (chunk)
        {
            int parts = 0;
            foreach (int count in counts)
                if (count > 0) parts += 1 + (count-1)/ushort.MaxValue;
            result = new Tile?[parts];
        }
        int output = 0;
        var local = new int[vertexCount];
        var source = new int[Math.Min(vertexCount, ushort.MaxValue)];
        for (int cell = 0; cell < heads.Length; cell++)
        {
            cancellation.ThrowIfCancellationRequested();
            if (heads[cell] == 0) continue;
            int remaining = counts[cell], link = heads[cell];
            while (remaining > 0)
            {
                int n = 0, next = 0;
                var ids = new ushort[chunk ? Math.Min(remaining,ushort.MaxValue) : remaining];
                for (; next < ids.Length; link = links[link-1])
                {
                    if ((next & 4095) == 0) cancellation.ThrowIfCancellationRequested();
                    int offset = (link-1)*3;
                    for (int j = offset; j < offset+3; j++)
                    {
                        int id = indices[j];
                        if (local[id] == 0)
                        {
                            // Leave 0xffff unused for graphics APIs reserving it.
                            if (n == source.Length) throw new InvalidOperationException("Oversized terrain tile");
                            source[n] = id;
                            local[id] = ++n;
                        }
                        ids[next++] = (ushort)(local[id]-1);
                    }
                }
                var data = new byte[n*stride];
                fixed (byte* dest = data)
                {
                    for (int j = 0; j < n; j++)
                    {
                        if ((j & 4095) == 0) cancellation.ThrowIfCancellationRequested();
                        Buffer.MemoryCopy(start + source[j]*stride, dest + j*stride, stride, stride);
                        local[source[j]] = 0;
                    }
                }
                result[chunk ? output++ : cell] = new Tile(data, ids);
                remaining -= ids.Length;
            }
        }
        return result;
    }
}

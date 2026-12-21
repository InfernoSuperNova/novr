using System;
using System.Collections.Generic;
using System.Linq;
using BepInEx;
using UnityEngine;
using UnityEngine.Rendering;

namespace IfritNoBow;

[BepInPlugin("deltawing.ifritnobow", "Ifrit No Bow", "1.0.0")]
public sealed class Plugin : BaseUnityPlugin
{
    private readonly Dictionary<Mesh, Mesh> copies = new();
    private readonly List<(MeshFilter filter, Mesh original, Mesh copy)> swaps = new();
    private Aircraft? current;
    private float nextScan;

    private void LateUpdate()
    {
        Aircraft? aircraft = null;
        if (CameraStateManager.cameraMode == CameraMode.cockpit && GameManager.GetLocalAircraft(out var local))
            aircraft = local;

        if (!ReferenceEquals(current, aircraft))
        {
            Restore();
            current = aircraft;
            nextScan = 0;
        }
        if (!aircraft || swaps.Count >= 6 || Time.unscaledTime < nextScan) return;
        nextScan = Time.unscaledTime + 1;
        if (aircraft!.definition == null || aircraft.definition.name != "Multirole1") return;

        // Include inactive detail levels and catch late-spawned cockpit parts.
        if (aircraft.cockpit == null || !aircraft.cockpit.rb) return;
        var filters = aircraft.cockpit.rb.GetComponentsInChildren<MeshFilter>(true);
        var front = filters.FirstOrDefault(f => f.sharedMesh && f.sharedMesh.name == "multirole1_canopy_F_int");
        foreach (var filter in filters)
        {
            var source = filter.sharedMesh;
            if (!source) continue;
            bool glass = front && (filter == front || source.name == "multirole1_canopy_R_int");
            if (!glass && source.name is not ("multirole1_canopyFrame_F_int" or "multirole1_canopyFrame_R_int"
                or "multirole1_canopyFrame_F_int_simple" or "multirole1_canopyFrame_R_int_simple")) continue;
            try
            {
                if (!copies.TryGetValue(source, out var copy))
                {
                    copy = Trim(source, glass ? front!.sharedMesh : null);
                    copies.Add(source, copy);
                }
                filter.sharedMesh = copy;
                swaps.Add((filter, source, copy));
                Logger.LogInfo($"Trimmed {source.name}");
            }
            catch (Exception ex)
            {
                Logger.LogError(ex);
                enabled = false;
                return;
            }
        }
    }

    private void OnDisable()
    {
        Restore();
        current = null;
        foreach (var copy in copies.Values) Destroy(copy);
        copies.Clear();
    }

    private void Restore()
    {
        foreach (var (filter, original, copy) in swaps)
            if (filter && filter.sharedMesh == copy) filter.sharedMesh = original;
        swaps.Clear();
    }

    private static Mesh Trim(Mesh source, Mesh? front)
    {
        // The stock meshes are uploaded without a CPU copy. Preserve every
        // vertex attribute and material slot, filtering only the index lists.
        if (source.vertexBufferCount != 1 || source.indexFormat != IndexFormat.UInt16 ||
            source.GetVertexAttributeFormat(VertexAttribute.Position) != VertexAttributeFormat.Float32 ||
            source.GetVertexAttributeOffset(VertexAttribute.Position) != 0)
            throw new NotSupportedException($"Unexpected vertex layout on {source.name}");

        using var vertices = source.GetVertexBuffer(0);
        using var indices = source.GetIndexBuffer();
        var data = new byte[vertices.count * vertices.stride];
        var faces = new ushort[indices.count];
        vertices.GetData(data);
        indices.GetData(faces);

        if (front)
        {
            if (source != front) JoinGlass(front!, data, vertices.stride);
            ClearFrameTint(source, data, vertices.stride, source == front);
        }

        bool OnBow(int i)
        {
            int offset = i * vertices.stride;
            float y = BitConverter.ToSingle(data, offset + 4);
            float z = BitConverter.ToSingle(data, offset + 8);
            // The arch rises from the side rails to the next vertex ring at
            // y=0.28. Keep the rear bulkhead and the forward windscreen base.
            return y > 0.26f && z > 0.19f && z < 0.65f;
        }

        var copy = new Mesh { name = source.name + " (no bow)" };
        try
        {
            copy.SetVertexBufferParams(source.vertexCount, source.GetVertexAttributes());
            copy.SetVertexBufferData(data, 0, 0, data.Length);
            copy.subMeshCount = source.subMeshCount;
            for (int part = 0; part < source.subMeshCount; part++)
            {
                var section = source.GetSubMesh(part);
                var kept = new List<int>(section.indexCount);
                for (int i = section.indexStart; i < section.indexStart + section.indexCount; i += 3)
                {
                    int a = faces[i] + section.baseVertex;
                    int b = faces[i + 1] + section.baseVertex;
                    int c = faces[i + 2] + section.baseVertex;
                    if (!front && (OnBow(a) || OnBow(b) || OnBow(c))) continue;
                    kept.Add(a);
                    kept.Add(b);
                    kept.Add(c);
                }
                if (kept.Count == 0 || (!front && kept.Count == section.indexCount))
                    throw new InvalidOperationException($"Unexpected frame geometry on {source.name}");
                copy.SetTriangles(kept, part, false);
            }
            if (front) copy.RecalculateBounds();
            else copy.bounds = source.bounds;
            return copy;
        }
        catch
        {
            Destroy(copy);
            throw;
        }
    }

    // The glass texture bakes a dark strip into both edges under the bow.
    // Sample farther into each pane there, tapering back to the original UVs.
    private static void ClearFrameTint(Mesh pane, byte[] data, int stride, bool forward)
    {
        if (pane.GetVertexAttributeFormat(VertexAttribute.TexCoord0) != VertexAttributeFormat.Float32)
            throw new NotSupportedException("Unexpected canopy UV format");
        int v = pane.GetVertexAttributeOffset(VertexAttribute.TexCoord0) + sizeof(float);
        for (int i = 0; i < data.Length; i += stride)
        {
            float y = BitConverter.ToSingle(data, i + 4);
            float z = BitConverter.ToSingle(data, i + 8);
            float distance = Mathf.Abs(z - 0.31f * y - 0.304f);
            float weight = Mathf.Clamp01(1 - distance / 0.55f) * Mathf.InverseLerp(0.17f, 0.32f, y);
            float uv = BitConverter.ToSingle(data, i + v) + (forward ? 0.07f : -0.07f) * weight;
            Buffer.BlockCopy(BitConverter.GetBytes(uv), 0, data, i + v, sizeof(float));
        }
    }

    // The two pane edges follow parallel planes with 31 corresponding vertices.
    // Extend the rear edge to the windscreen.
    private static void JoinGlass(Mesh front, byte[] rear, int stride)
    {
        using var buffer = front.GetVertexBuffer(0);
        var data = new byte[buffer.count * buffer.stride];
        buffer.GetData(data);
        static int[] Edge(byte[] bytes, int step, float plane) =>
            Enumerable.Range(0, bytes.Length / step).Select(i => i * step)
                .Where(i => Mathf.Abs(BitConverter.ToSingle(bytes, i + 8) -
                    0.31f * BitConverter.ToSingle(bytes, i + 4) - plane) < 0.003f)
                .OrderBy(i => BitConverter.ToSingle(bytes, i)).ToArray();
        var from = Edge(data, buffer.stride, 0.304f);
        var to = Edge(rear, stride, 0.217f);
        if (from.Length != 31 || to.Length != from.Length)
            throw new InvalidOperationException("Unexpected canopy glass layout");
        for (int i = 0; i < from.Length; i++)
            Buffer.BlockCopy(data, from[i], rear, to[i], 12);
    }
}

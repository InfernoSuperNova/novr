using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using UnityEngine.Rendering;

namespace NOVR.Diagnostics;

// Offline routing experiment after live timing. No geometry is written to disk.
// Contiguous index ranges preserve submesh boundaries and existing mesh locality.
internal static class ClusterSurvey
{
    internal sealed class Source
    {
        internal Vector3[] Positions = null!;
        internal int[] Indices = null!;
    }

    internal static T[] Read<T>(GraphicsBuffer buffer) where T : struct
    {
        var request = AsyncGPUReadback.Request(buffer);
        request.WaitForCompletion();
        if (request.hasError) throw new InvalidOperationException("Mesh readback unavailable");
        return request.GetData<T>().ToArray();
    }

    internal static Source? Load(Mesh mesh)
    {
        const VertexAttribute attr = VertexAttribute.Position;
        if (!mesh.HasVertexAttribute(attr) || mesh.GetVertexAttributeFormat(attr) != VertexAttributeFormat.Float32 ||
            mesh.GetVertexAttributeDimension(attr) != 3) return null;
        var stream = mesh.GetVertexAttributeStream(attr);
        var stride = mesh.GetVertexBufferStride(stream);
        var offset = mesh.GetVertexAttributeOffset(attr);
        if ((stride | offset) % 4 != 0) return null;
        using var vb = mesh.GetVertexBuffer(stream);
        using var ib = mesh.GetIndexBuffer();
        if (vb == null || ib == null) return null;
        var xyz = Read<float>(vb);
        var positions = new Vector3[mesh.vertexCount];
        for (int i = 0, j = offset / 4; i < positions.Length; i++, j += stride / 4)
            positions[i] = new Vector3(xyz[j], xyz[j+1], xyz[j+2]);
        var indices = mesh.indexFormat == IndexFormat.UInt32 ? Read<int>(ib) :
            Array.ConvertAll(Read<ushort>(ib), x => (int)x);
        return new Source { Positions = positions, Indices = indices };
    }

    private static Vector2 Project(Vector3 v, Matrix4x4 vp, Vector2 half)
    {
        var p = vp * new Vector4(v.x, v.y, v.z, 1);
        if (p.w <= 0 || Mathf.Abs(p.x) >= p.w || Mathf.Abs(p.y) >= p.w || Mathf.Abs(p.z) >= p.w)
            return new Vector2(float.NaN, float.NaN);
        return new Vector2(p.x * half.x / p.w, p.y * half.y / p.w);
    }

    private sealed class Counts
    {
        internal long Total, Interior, Subpixel, Small, Groups, SmallGroups, Routed, Rejected, RejectedGroups, OneEye;
        internal void Add(Counts part)
        {
            Total += part.Total;
            Interior += part.Interior;
            Subpixel += part.Subpixel;
            Small += part.Small;
            Groups += part.Groups;
            SmallGroups += part.SmallGroups;
            Routed += part.Routed;
            Rejected += part.Rejected;
            RejectedGroups += part.RejectedGroups;
            OneEye += part.OneEye;
        }
        internal void Measure(Source src, UnityEngine.Rendering.SubMeshDescriptor sm,
            Matrix4x4 left, Matrix4x4 right, Vector2 half)
        {
            var leftPlanes = GeometryUtility.CalculateFrustumPlanes(left);
            var rightPlanes = GeometryUtility.CalculateFrustumPlanes(right);
            int end = sm.indexStart + sm.indexCount;
            if (sm.indexStart < 0 || end > src.Indices.Length || sm.indexCount % 3 != 0)
                throw new InvalidOperationException("Invalid submesh range");
            for (int first = sm.indexStart; first < end; first += 128 * 3)
            {
                int stop = Math.Min(end, first + 128 * 3);
                var bounds = new Bounds(src.Positions[src.Indices[first] + sm.baseVertex], Vector3.zero);
                for (int j = first + 1; j < stop; j++)
                    bounds.Encapsulate(src.Positions[src.Indices[j] + sm.baseVertex]);
                var inLeft = Intersects(leftPlanes, bounds);
                var inRight = Intersects(rightPlanes, bounds);
                if (inLeft != inRight) OneEye++;
                if (!inLeft && !inRight)
                {
                    RejectedGroups++;
                    Rejected += (stop - first) / 3;
                }
                bool groupSmall = true;
                Groups++;
                for (int i = first; i < stop; i += 3)
                {
                    Total++;
                    var a = src.Positions[src.Indices[i] + sm.baseVertex];
                    var b = src.Positions[src.Indices[i+1] + sm.baseVertex];
                    var c = src.Positions[src.Indices[i+2] + sm.baseVertex];
                    var l = Size(a,b,c,left,half);
                    var r = Size(a,b,c,right,half);
                    if ((!inLeft && l.x >= 0) || (!inRight && r.x >= 0))
                        throw new InvalidOperationException("Cluster rejected a fully visible triangle");
                    if (l.x < 0 || r.x < 0) { groupSmall = false; continue; }
                    Interior++;
                    if (Mathf.Max(l.x, r.x) < 1) Subpixel++;
                    // Both eyes must fit a 16x16-pixel box without clipping.
                    if (Mathf.Max(l.y,r.y) <= 16) Small++;
                    else groupSmall = false;
                }
                if (groupSmall) { SmallGroups++; Routed += (stop - first) / 3; }
            }
        }

        private static Vector2 Size(Vector3 a, Vector3 b, Vector3 c, Matrix4x4 vp, Vector2 half)
        {
            var p = Project(a,vp,half);
            var q = Project(b,vp,half);
            var r = Project(c,vp,half);
            if (float.IsNaN(p.x + q.x + r.x)) return new Vector2(-1,-1);
            var size = Vector2.Max(p, Vector2.Max(q,r)) - Vector2.Min(p, Vector2.Min(q,r));
            q -= p;
            r -= p;
            return new Vector2(Mathf.Abs(q.x*r.y - r.x*q.y)*.5f, Mathf.Max(size.x, size.y));
        }

        public override string ToString() => $"triangles={Total} interior={Interior} areaUnderOne={Subpixel} small={Small} groups={Groups} smallGroups={SmallGroups} routed={Routed} outsideGroups={RejectedGroups} outsideTriangles={Rejected} oneEyeGroups={OneEye}";
    }

    internal static bool Intersects(Plane[] planes, Bounds bounds)
    {
        var e = bounds.extents;
        foreach (var plane in planes)
        {
            var n = plane.normal;
            var r = Mathf.Abs(n.x)*e.x + Mathf.Abs(n.y)*e.y + Mathf.Abs(n.z)*e.z;
            if (plane.GetDistanceToPoint(bounds.center) < -r) return false;
        }
        return true;
    }

    internal static void Save(string directory, Camera main, Matrix4x4 left, Matrix4x4 right, int width, int height)
    {
        using var log = File.CreateText(Path.Combine(directory, "clusters.txt"));
        var leftPlanes = GeometryUtility.CalculateFrustumPlanes(left);
        var rightPlanes = GeometryUtility.CalculateFrustumPlanes(right);
        var half = new Vector2(width * .5f, height * .5f);
        var cache = new Dictionary<Mesh, Source?>();
        var totals = new Counts();
        var materials = new List<Material>();
        int candidates = 0, batched = 0, unavailable = 0, sampled = 0;
        long eligible = 0;
        foreach (var renderer in UnityEngine.Object.FindObjectsByType<MeshRenderer>(FindObjectsSortMode.None))
        {
            if (!renderer.enabled || !renderer.isVisible || renderer.forceRenderingOff ||
                renderer.shadowCastingMode == ShadowCastingMode.ShadowsOnly ||
                (main.cullingMask & (1 << renderer.gameObject.layer)) == 0 ||
                !Intersects(leftPlanes,renderer.bounds) &&
                !Intersects(rightPlanes,renderer.bounds)) continue;
            candidates++;
            if (renderer.isPartOfStaticBatch) { batched++; continue; }
            if (!renderer.TryGetComponent<MeshFilter>(out var filter) || filter.sharedMesh == null) continue;
            var mesh = filter.sharedMesh;
            renderer.GetSharedMaterials(materials);
            var model = renderer.localToWorldMatrix;
            for (var i = 0; i < Math.Min(mesh.subMeshCount, materials.Count); i++)
            {
                if (!materials[i] || materials[i].renderQueue > 2500 || mesh.GetTopology(i) != MeshTopology.Triangles) continue;
                var sm = mesh.GetSubMesh(i);
                eligible += sm.indexCount / 3;
                if (!cache.TryGetValue(mesh, out var source))
                {
                    try { source = Load(mesh); }
                    catch (Exception e)
                    {
                        if (unavailable < 4) log.WriteLine(e.Message);
                        source = null;
                    }
                    cache[mesh] = source;
                    if (source == null) unavailable++;
                }
                if (source == null) continue;
                var part = new Counts();
                part.Measure(source, sm, left * model, right * model, half);
                totals.Add(part);
                log.WriteLine($"shader={materials[i].shader.name} mesh={mesh.name} layer={renderer.gameObject.layer} static={renderer.gameObject.isStatic} {part}");
                sampled++;
            }
        }
        log.WriteLine($"eye={width}x{height} candidates={candidates} batched={batched} uniqueMeshes={cache.Count} unavailable={unavailable} submeshes={sampled} eligible={eligible}");
        log.WriteLine(totals);
        if (totals.Total == 0) throw new InvalidOperationException("No opaque meshes measured");
    }
}

using System.Collections.Generic;
using System.IO;
using UnityEngine;
using UnityEngine.Rendering;

namespace NOVR.Diagnostics;

// One snapshot after timing. isVisible includes shadow and auxiliary cameras,
// so these are candidate renderer slots, never GPU draw counts.
internal static class SurfaceSurvey
{
    internal static void Save(string directory, Camera main, Matrix4x4 left, Matrix4x4 right)
    {
        var a = GeometryUtility.CalculateFrustumPlanes(left);
        var b = GeometryUtility.CalculateFrustumPlanes(right);
        var materials = new List<Material>();
        using var output = File.CreateText(Path.Combine(directory,"surface.tsv"));
        output.WriteLine($"# frame={Time.frameCount} srpBatcher={GraphicsSettings.useScriptableRenderPipelineBatching} instancing={SystemInfo.supportsInstancing}");
        output.WriteLine("renderer\tlayer\tleft\tright\tvisible\tstatic\tblock\tmesh\tsub\tmat\tinstancing\tqueue\tstate\ttriangles\tname\tmaterial\tshader");
        foreach (var r in Object.FindObjectsByType<MeshRenderer>(FindObjectsSortMode.None))
        {
            int layer = r.gameObject.layer;
            if (!r.enabled || r.forceRenderingOff || r.shadowCastingMode == ShadowCastingMode.ShadowsOnly ||
                (main.cullingMask & (1 << layer)) == 0 || !r.TryGetComponent<MeshFilter>(out var filter)) continue;
            var mesh = filter.sharedMesh;
            if (!mesh || mesh.subMeshCount == 0) continue;
            bool l = ClusterSurvey.Intersects(a,r.bounds);
            bool h = ClusterSurvey.Intersects(b,r.bounds);
            var state = $"{r.shadowCastingMode}/{r.receiveShadows}/{r.lightmapIndex}/{r.realtimeLightmapIndex}/{r.lightProbeUsage}/{r.reflectionProbeUsage}/{r.renderingLayerMask}/{r.localToWorldMatrix.determinant < 0}/{r.motionVectorGenerationMode}";
            r.GetSharedMaterials(materials);
            for (int i=0; i<materials.Count; i++)
            {
                var m = materials[i];
                int sub = Mathf.Min(i,mesh.subMeshCount-1);
                if (!m || mesh.GetTopology(sub) != MeshTopology.Triangles) continue;
                output.WriteLine($"{r.GetInstanceID()}\t{layer}\t{l}\t{h}\t{r.isVisible}\t{r.isPartOfStaticBatch}\t{r.HasPropertyBlock()}\t{mesh.GetInstanceID()}\t{sub}\t{m.GetInstanceID()}\t{m.enableInstancing}\t{m.renderQueue}\t{state}\t{mesh.GetIndexCount(sub)/3}\t{mesh.name}\t{m.name}\t{m.shader.name}");
            }
        }
    }
}

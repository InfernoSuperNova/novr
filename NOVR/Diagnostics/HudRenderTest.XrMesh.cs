using System;
using System.Collections;
using System.IO;
using UnityEngine;

namespace NOVR.Diagnostics;

internal sealed partial class HudRenderTest
{
    private IEnumerator InspectXrMeshes(Camera main, BenchmarkTargetProbe probe, int width, int height)
    {
        var display = VrUi.HudLayerRendering.GetRunningDisplay() ?? throw new InvalidOperationException("Missing display");
        var end = new WaitForEndOfFrame();
        float scale = display.occlusionMaskScale;
        bool use = UnityEngine.XR.XRSettings.useOcclusionMesh;
        using var log = File.CreateText(Path.Combine(_output,"xr-mesh.txt"));
        void Describe(string label, Mesh? mesh)
        {
            if (!mesh) { log.WriteLine(label+" absent"); return; }
            log.WriteLine($"{label} {mesh!.name} vertices={mesh.vertexCount} bounds={mesh.bounds} readable={mesh.isReadable}");
            if (!mesh.isReadable || mesh.vertexCount == 0) return;
            var vertices = mesh.vertices;
            var indices = mesh.triangles;
            float area = 0;
            for (int i=0;i<indices.Length;i+=3)
            {
                Vector2 a = vertices[indices[i]], b = vertices[indices[i+1]], c = vertices[indices[i+2]];
                area += .5f*Mathf.Abs((b.x-a.x)*(c.y-a.y)-(c.x-a.x)*(b.y-a.y));
            }
            log.WriteLine(FormattableString.Invariant($"triangles={indices.Length/3} area={area:F6}"));
            for (int i=0;i<Math.Min(12,vertices.Length);i++) log.WriteLine(vertices[i].ToString("F5"));
        }
        try
        {
            // Leave the stripped URP material and visibility blits disabled.
            foreach (var (enabled,value) in new[]{(use,scale),(use,1f),(true,1f),(use,scale)})
            {
                UnityEngine.XR.XRSettings.useOcclusionMesh = enabled;
                display.occlusionMaskScale = value;
                for (int i=0;i<6;i++) yield return end;
                if (!probe.Matches(width,height,true,false) || display.GetRenderPassCount()!=2)
                    throw new InvalidOperationException("Lost stereo while checking XR meshes");
                log.WriteLine($"enabled={UnityEngine.XR.XRSettings.useOcclusionMesh} scale requested={value} actual={display.occlusionMaskScale}");
                for (int eye=0;eye<2;eye++)
                {
                    display.GetRenderPass(eye,out var pass);
                    pass.GetRenderParameter(main,0,out var data);
                    Describe($"hidden {eye}",data.occlusionMesh);
                    Describe($"visible {eye}",data.visibleMesh);
                }
            }
        }
        finally
        {
            UnityEngine.XR.XRSettings.useOcclusionMesh = use;
            display.occlusionMaskScale = scale;
        }
    }
}

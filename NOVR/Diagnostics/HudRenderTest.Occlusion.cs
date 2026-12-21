using System;
using System.Collections;
using System.IO;
using HarmonyLib;
using NuclearOption.Effects.VolumetricClouds;
using UnityEngine;
using UnityEngine.Rendering;

namespace NOVR.Diagnostics;

internal sealed partial class HudRenderTest
{
    // After live timing only. Keep the original camera-depth samples so
    // offline comparisons can change the footprint and safety margin.
    private IEnumerator CaptureOcclusion(Camera main, BenchmarkTargetProbe probe, int width, int height)
    {
        if (width != 3036 || height != 3036 || !SystemInfo.usesReversedZBuffer)
            throw new InvalidOperationException("Expected 3036-square reversed depth");
        var patch = new Harmony("novr.diagnostics.terrain-depth");
        float scale = Time.timeScale;
        try
        {
            Time.timeScale = 0;
            for (int eye=0;eye<2;eye++)
            {
                DepthCopies[eye] = RenderTexture.GetTemporary(width,height,0,RenderTextureFormat.RFloat,RenderTextureReadWrite.Linear);
                CloudCopies[eye] = RenderTexture.GetTemporary(width/4,height/4,0,RenderTextureFormat.ARGBHalf,RenderTextureReadWrite.Linear);
            }
            var pass = AccessTools.Inner(typeof(VolumetricCloudFeature),"CloudPass");
            patch.Patch(AccessTools.Method(pass,"RecordCompositePass"),
                postfix: new HarmonyMethod(typeof(HudRenderTest),nameof(RecordCloudCapture)));
            var end = new WaitForEndOfFrame();
            using var output = new BinaryWriter(File.Create(Path.Combine(_output,"occlusion.bin")));
            output.Write(width);
            output.Write(height);
            for (int sample=0;sample<12;sample++)
            {
                yield return new WaitForSecondsRealtime(.32f);
                yield return end;
                _copyEyes = 0;
                _copyFrame = Time.frameCount+1;
                yield return end;
                if (_copyEyes!=2 || !probe.LeftFirst || probe.Frame!=_copyFrame ||
                    !probe.Matches(width,height,true,false) || !VrCamera.CloudReconstruction.RenderedPair)
                    throw new InvalidOperationException("Lost paired scene depth");
                output.Write(probe.Forward.x);
                output.Write(probe.Forward.y);
                output.Write(probe.Forward.z);
                foreach (var vp in new[] {probe.LeftVP,probe.RightVP})
                    for (int r=0;r<4;r++) for (int c=0;c<4;c++) output.Write(vp[r,c]);
                output.Write(main.nearClipPlane);
                output.Write(main.farClipPlane);
                int tiles=0;
                foreach (var renderer in FindObjectsByType<MeshRenderer>(FindObjectsSortMode.None))
                {
                    if (!renderer.enabled || renderer.forceRenderingOff ||
                        (main.cullingMask & (1 << renderer.gameObject.layer))==0 ||
                        !renderer.TryGetComponent<MeshFilter>(out var filter) || !filter.sharedMesh) continue;
                    bool tile = renderer.name=="NOVR terrain tile";
                    if (tile) tiles++;
                    var mesh = filter.sharedMesh;
                    int triangles=0;
                    for (int i=0;i<mesh.subMeshCount;i++)
                        if (mesh.GetTopology(i)==MeshTopology.Triangles) triangles+=(int)mesh.GetIndexCount(i)/3;
                    if (triangles==0) continue;
                    var bounds = renderer.bounds;
                    output.Write(tile ? 1 : 2);
                    output.Write(triangles);
                    output.Write(renderer.isVisible ? 1 : 0);
                    for (int j=0;j<3;j++) output.Write(bounds.min[j]);
                    for (int j=0;j<3;j++) output.Write(bounds.max[j]);
                }
                if (tiles!=ExpectedTiles) throw new InvalidOperationException($"Expected {ExpectedTiles} tiles, got {tiles}");
                output.Write(0);
                foreach (var rt in DepthCopies)
                {
                    var read = AsyncGPUReadback.Request(rt);
                    read.WaitForCompletion();
                    if (read.hasError) throw new InvalidOperationException("Depth read failed");
                    output.Write(read.GetData<byte>().ToArray());
                }
            }
        }
        finally
        {
            _copyFrame = -1;
            patch.UnpatchSelf();
            foreach (var rt in DepthCopies) if (rt) RenderTexture.ReleaseTemporary(rt);
            foreach (var rt in CloudCopies) if (rt) RenderTexture.ReleaseTemporary(rt);
            Array.Clear(DepthCopies,0,2);
            Array.Clear(CloudCopies,0,2);
            Time.timeScale = scale;
        }
    }
}

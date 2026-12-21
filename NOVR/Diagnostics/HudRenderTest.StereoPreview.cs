using System;
using System.Collections;
using System.IO;
using System.Linq;
using HarmonyLib;
using NOVR.VrCamera;
using NuclearOption.Effects;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.Universal;

namespace NOVR.Diagnostics;

internal sealed partial class HudRenderTest
{
    private sealed class SeamMatrices : ScriptableRenderPass, IDisposable
    {
        private readonly (int frame, Matrix4x4 View, Matrix4x4 Close)[] _coverage = new (int,Matrix4x4,Matrix4x4)[2];
        private readonly StreamWriter _log;
        internal SeamMatrices(string output)
        {
            _log = File.CreateText(Path.Combine(output,"seam-matrices.csv"));
            _log.WriteLine("frame,eye,viewDelta,projectionDelta,clipDelta");
            renderPassEvent = RenderPassEvent.BeforeRenderingOpaques;
            CockpitCoveragePass.Diagnostic = (_,cover,_) => _coverage[cover.Eye] = (Time.frameCount,cover.View,cover.Close);
            RenderPipelineManager.beginCameraRendering += Enqueue;
        }
        private void Enqueue(ScriptableRenderContext context, Camera camera)
        {
            if (camera == CockpitPostProcessingPatch.MergedCockpit)
                camera.GetUniversalAdditionalCameraData().scriptableRenderer.EnqueuePass(this);
        }
        public override void RecordRenderGraph(RenderGraph graph, ContextContainer context)
        {
            var data = context.Get<UniversalCameraData>();
            int eye = data.xr.multipassId;
            var cover = _coverage[eye];
            if (cover.frame != Time.frameCount || !ModConfiguration.Instance.CockpitCoverage.Value) return;
            var view = data.GetViewMatrix();
            var projection = data.GetProjectionMatrix();
            float vd=0,pd=0;
            for(int row=0;row<4;row++)
            {
                vd=Mathf.Max(vd,(view.GetRow(row)-cover.View.GetRow(row)).magnitude);
                if(row!=2) pd=Mathf.Max(pd,(projection.GetRow(row)-cover.Close.GetRow(row)).magnitude);
            }
            var zd=(projection.GetRow(2)-cover.Close.GetRow(2)).magnitude;
            _log.WriteLine(FormattableString.Invariant($"{Time.frameCount},{eye},{vd:R},{pd:R},{zd:R}"));
            _coverage[eye]=default;
        }
        public void Dispose()
        {
            RenderPipelineManager.beginCameraRendering -= Enqueue;
            CockpitCoveragePass.Diagnostic = null;
            _log.Dispose();
        }
    }

    // Final composited eyes with the same animated world held for every configuration.
    private IEnumerator CompareStereoPreview(Camera main, BenchmarkTargetProbe probe, int width, int height)
    {
        var display = VrUi.HudLayerRendering.GetRunningDisplay() ?? throw new InvalidOperationException("Missing XR display");
        var terrain = FindFirstObjectByType<TerrainTileController>();
        var c = ModConfiguration.Instance;
        var toggles = new[] { c.CockpitCoverage,c.SkipCockpitDepthCopy,c.TileScenery,c.TileSolar,c.LateTerrain,
            c.CacheTerrain,c.DistantTerrainLod,c.PrimeTerrain,c.SimplifyTerrainNormals,c.ClearAirOcclusion,
            c.CopyWorldDepth,c.TileTerrain };
        if (!terrain || !terrain.Idle || !InlandBenchmark || !c.StereoVegetation.Value ||
            c.ReconstructClouds.Value || c.MonoClouds.Value || toggles.Any(t => t.Value))
            throw new InvalidOperationException("Expected unmodified terrain, stereo vegetation and stock clouds");
        var root = main.transform.parent;
        var position = root.position;
        var original = root.rotation;
        var offset = main.transform.localPosition;
        var scale = Time.timeScale;
        var rotation = original;
        var end = new WaitForEndOfFrame();
        var patch = new Harmony("novr.diagnostics.stereopreview");
        int detailFrame = -1;
        var detail = default(Matrix4x4);
        void Hold()
        {
            root.SetPositionAndRotation(position,rotation);
            main.transform.localPosition = offset;
        }
        var poses = new Matrix4x4[3,3];
        bool sweep = Environment.GetEnvironmentVariable("NOVR_STEREO_SEAMS") == "1";
        using var matrixProbe = sweep ? new SeamMatrices(_output) : null;
        const int steps = 25;
        var sweepPoses = new Matrix4x4[2,steps,3];
        using var seams = sweep ? File.CreateText(Path.Combine(_output,"seams.csv")) : null;
        if (sweep) File.WriteAllText(Path.Combine(_output,"seam-layers.txt"),"off interior interior off both exterior");
        seams?.WriteLine("pass,view,step,frame,yaw,dx,dy,dz");
        using var report = File.CreateText(Path.Combine(_output,"stereo-preview.csv"));
        report.WriteLine("mode,view,frame,width,height,far,reduced,aoSkipped");
        try
        {
            Time.timeScale = 0;
            patch.Patch(AccessTools.Method(typeof(ShaderGlobalManager),"SetCameraPlanes"),
                prefix:new HarmonyMethod(typeof(HudRenderTest),nameof(BeforeDetailPlanes)));
            _holdDetailPose = camera =>
            {
                if (camera != main) return;
                Hold();
                detail = camera.cullingMatrix;
                detailFrame = Time.frameCount;
            };
            Application.onBeforeRender += Hold;
            foreach (var mode in new[]{"control","preview","unmasked","repeat","restored"})
            {
                bool active = mode is "preview" or "repeat" or "unmasked";
                foreach (var toggle in toggles) toggle.Value = active;
                bool covered = active && mode != "unmasked";
                c.CockpitCoverage.Value = covered;
                var deadline = Time.realtimeSinceStartupAsDouble + 45;
                do
                {
                    yield return end;
                    if (terrain.CacheFailure != null || Time.realtimeSinceStartupAsDouble > deadline)
                        throw new InvalidOperationException($"Terrain state failed {mode} {terrain.CacheFailure}");
                } while (active ? !terrain.Ready || !terrain.Scenery.Ready || !terrain.Solar.Ready ||
                    terrain.Cache?.Ready != true : !terrain.Idle);
                for (int view=0; view<3; view++)
                {
                    rotation = original * (view == 0 ? Quaternion.identity :
                        view == 1 ? Quaternion.Euler(35,75,0) : Quaternion.Euler(50,-60,0));
                    for (int i=0;i<15;i++) yield return end;
                    int before = CockpitPostProcessingPatch.DepthOverrides;
                    yield return end;
                    var cache = terrain.Cache;
                    var actual = new[]{ probe.LeftVP, probe.RightVP, detail };
                    for (int j=0;j<3;j++)
                    {
                        if (mode=="control") poses[view,j]=actual[j];
                        else if (!poses[view,j].Equals(actual[j]))
                            throw new InvalidOperationException($"Changed stereo pose {mode}/{view}/{j}");
                    }
                    if (!probe.Matches(width,height,true,false) || detailFrame != Time.frameCount ||
                        CockpitCoveragePass.Instance.Valid != covered ||
                        CockpitPostProcessingPatch.DepthOverrides-before != (active ? 1 : 0) ||
                        !SceneryMatches(active) || terrain.Solar.Ready != active ||
                        (active ? cache == null || !cache.VerifyLods(main,true,true) ||
                            !cache.VerifyNormals(true) || !cache.Depth.BothEyes || cache.FarCount is <= 0 or >= 558 :
                            cache != null || !TerrainRestored()))
                        throw new InvalidOperationException($"Invalid stereo preview state {mode}/{view}");
                    for (int eye=0;eye<2;eye++) SaveEye(display,eye,$"combined-{mode}-{view}");
                    report.WriteLine($"{mode},{view},{Time.frameCount},{width},{height},{cache?.FarCount ?? 0},{cache?.ReducedTiles ?? 0},{ClearAirOcclusionPatch.SkippingThisFrame}");
                    report.Flush();
                    if (!sweep || mode != "repeat" || view == 0) continue;
                    if (width!=2480 || height!=2480 || ClearAirOcclusionPatch.SkippingThisFrame)
                        throw new InvalidOperationException("Seam survey needs 2480 square eyes with ambient occlusion");
                    var center = rotation;
                    // ReadPixels uses the same row order as the upright D3D11 capture.
                    var area = view==1 ? new RectInt(1560,1640,512,512) : new RectInt(224,1440,512,512);
                    for (int pass=0;pass<6;pass++)
                    {
                        CockpitCoveragePass.DiagnosticLayerMask = pass switch {4 => 0x4008,5 => 1<<14,_ => null};
                        c.CockpitCoverage.Value = pass is 1 or 2 or 4 or 5;
                        rotation = center * Quaternion.Euler(0,-.24f,0);
                        for (int i=0;i<8;i++) yield return end;
                        for (int step=0;step<steps;step++)
                        {
                            float yaw = (step-12)*.02f;
                            rotation = center * Quaternion.Euler(0,yaw,0);
                            yield return end;
                            if (!probe.Matches(width,height,true,false) || detailFrame!=Time.frameCount ||
                                CockpitCoveragePass.Instance.Valid != (pass is 1 or 2 or 4 or 5) ||
                                ClearAirOcclusionPatch.SkippingThisFrame || !cache!.Depth.BothEyes)
                                throw new InvalidOperationException($"Invalid seam sample {pass}/{view}/{step}");
                            var matrices = new[]{probe.LeftVP,probe.RightVP,detail};
                            for (int j=0;j<3;j++)
                            {
                                if (pass==0) sweepPoses[view-1,step,j]=matrices[j];
                                else if (!sweepPoses[view-1,step,j].Equals(matrices[j]))
                                    throw new InvalidOperationException($"Changed seam pose {pass}/{view}/{step}/{j}");
                            }
                            for (int eye=0;eye<2;eye++) SaveEye(display,eye,$"seam-{pass}-{view}-{step}",area);
                            var f = probe.Forward;
                            seams!.WriteLine(FormattableString.Invariant($"{pass},{view},{step},{Time.frameCount},{yaw:F3},{f.x:R},{f.y:R},{f.z:R}"));
                        }
                    }
                    CockpitCoveragePass.DiagnosticLayerMask = null;
                    c.CockpitCoverage.Value = covered;
                    rotation = center;
                }
            }
        }
        finally
        {
            CockpitCoveragePass.DiagnosticLayerMask = null;
            foreach (var toggle in toggles) toggle.Value = false;
            _holdDetailPose = null;
            patch.UnpatchSelf();
            Application.onBeforeRender -= Hold;
            root.SetPositionAndRotation(position,original);
            main.transform.localPosition = offset;
            Time.timeScale = scale;
        }
    }
}

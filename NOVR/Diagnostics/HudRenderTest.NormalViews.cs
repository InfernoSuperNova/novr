using System;
using System.Collections;
using System.IO;
using HarmonyLib;
using NuclearOption.Effects;
using NOVR.VrCamera;
using UnityEngine;
using UnityEngine.Rendering;

namespace NOVR.Diagnostics;

internal sealed partial class HudRenderTest
{
    private IEnumerator CompareNormalViews(Camera main, BenchmarkTargetProbe probe, int width, int height, TerrainColourCache cache)
    {
        var display = VrUi.HudLayerRendering.GetRunningDisplay() ?? throw new InvalidOperationException("Missing XR display");
        var config = ModConfiguration.Instance;
        bool coverage = Environment.GetEnvironmentVariable("NOVR_COCKPIT_COVERAGE") == "verify";
        if (coverage && Environment.GetEnvironmentVariable("NOVR_NORMAL_DESCENT") != null)
            throw new InvalidOperationException("Cockpit coverage requires camera inside aircraft");
        bool lod = Environment.GetEnvironmentVariable("NOVR_DISTANT_LOD") == "verify";
        bool edge = lod && Environment.GetEnvironmentVariable("NOVR_LOD_EDGE") == "1";
        if (lod && (!coverage || Environment.GetEnvironmentVariable("NOVR_HIDDEN_AREA")!=null))
            throw new InvalidOperationException("Expected isolated LOD survey");
        var setting = coverage ? config.CockpitCoverage : config.SimplifyTerrainNormals;
        var originalSetting = setting.Value;
        var originalPrime = config.PrimeTerrain.Value;
        var originalNormals = config.SimplifyTerrainNormals.Value;
        var end = new WaitForEndOfFrame();
        using var hidden = Environment.GetEnvironmentVariable("NOVR_HIDDEN_AREA") == "verify" ? new HiddenAreaTrial() : null;
        if (hidden != null)
        {
            if (!coverage) throw new InvalidOperationException("Hidden area requires coverage verification");
            for (int i=0;i<6;i++) yield return end;
            hidden.Bind(main);
        }
        var root = main.transform.parent;
        var origin = root.position;
        var position = origin;
        bool descend = Environment.GetEnvironmentVariable("NOVR_NORMAL_DESCENT") == "1";
        var original = root.rotation;
        var offset = main.transform.localPosition;
        var rotation = original;
        var pair = new WorldPair();
        var patch = new Harmony("novr.diagnostics.terrain-normals");
        var detail = default(Matrix4x4);
        int detailFrame = -1;
        void Hold()
        {
            root.SetPositionAndRotation(position, rotation);
            main.transform.localPosition = offset;
        }
        try
        {
            if (lod) File.WriteAllText(Path.Combine(_output,"lod.txt"),TerrainLodTrial.Prepare(main));
            if (coverage)
            {
                config.PrimeTerrain.Value = true;
                config.SimplifyTerrainNormals.Value = true;
            }
            for (int eye=0; eye<2; eye++)
            {
                pair.Color[eye] = RenderTexture.GetTemporary(width,height,0,RenderTextureFormat.ARGBHalf,RenderTextureReadWrite.Linear);
                pair.Depth[eye] = RenderTexture.GetTemporary(width,height,0,RenderTextureFormat.RFloat,RenderTextureReadWrite.Linear);
                pair.Normal[eye] = RenderTexture.GetTemporary(width,height,0,RenderTextureFormat.ARGBHalf,RenderTextureReadWrite.Linear);
            }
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
            RenderPipelineManager.beginCameraRendering += pair.Enqueue;
            float Clearance()
            {
                var center = .5f * (probe.LeftEye + probe.RightEye);
                if (!Physics.Raycast(center,Vector3.down,out var hit,2000f,1<<6,QueryTriggerInteraction.Ignore))
                    throw new InvalidOperationException($"No terrain under eye midpoint {center}");
                return hit.distance;
            }
            if (Environment.GetEnvironmentVariable("NOVR_NORMAL_DESCENT") == "motion")
            {
                rotation = original * Quaternion.Euler(45,90,0);
                for (int i=0;i<8;i++) yield return end;
                position.y += 130 - Clearance();
                var start = position;
                const int length = 180;
                var poses = new Matrix4x4[length,2];
                var times = new double[8,length];
                var heights = new float[8,length];
                var states = new bool[8,length];
                int descent = -1, climb = -1;
                // Keep readbacks and file I/O out of the timed sweeps.
                for (int pass=0;pass<12;pass++)
                {
                    bool capture = pass >= 8;
                    bool active = pass % 4 is 1 or 2;
                    setting.Value = active;
                    position = start;
                    for (int i=0;i<16;i++) yield return end;
                    if (!cache.VerifyNormals(active)) throw new InvalidOperationException("Invalid initial terrain state");
                    bool prior = active;
                    int changes = 0;
                    double last = Time.realtimeSinceStartupAsDouble;
                    for (int i=0;i<length;i++)
                    {
                        float phase = i * (2*Mathf.PI/length);
                        position = start + new Vector3(40*Mathf.Sin(phase),40*(Mathf.Cos(phase)-1),0);
                        yield return end;
                        double now = Time.realtimeSinceStartupAsDouble;
                        if (!probe.Matches(width,height,true,false) || detailFrame != Time.frameCount)
                            throw new InvalidOperationException($"Incomplete motion frame {pass}/{i}");
                        if (pass==0)
                        {
                            poses[i,0] = probe.LeftVP;
                            poses[i,1] = probe.RightVP;
                        }
                        else if (!poses[i,0].Equals(probe.LeftVP) || !poses[i,1].Equals(probe.RightVP))
                            throw new InvalidOperationException($"Motion pose mismatch {pass}/{i}");
                        if (!capture)
                        {
                            times[pass,i] = 1000*(now-last);
                            heights[pass,i] = Clearance();
                            states[pass,i] = cache.UsingNormals;
                        }
                        if (prior != cache.UsingNormals)
                        {
                            changes++;
                            prior = cache.UsingNormals;
                            if (pass==1)
                            {
                                if (prior) climb = i;
                                else descent = i;
                            }
                            if (!active || i != (prior ? climb : descent))
                                throw new InvalidOperationException($"Unexpected change {pass}/{i}");
                        }
                        if (capture && (i==descent-1 || i==descent || i==climb-1 || i==climb))
                        {
                            if (!cache.VerifyNormals(active && (i<descent || i>=climb)))
                                throw new InvalidOperationException($"Incorrect tile bindings {pass}/{i}");
                            for (int eye=0;eye<2;eye++) SaveEye(display,eye,$"cross-{i}-{pass-8}");
                        }
                        last = now;
                    }
                    if (changes != (active ? 2 : 0) || prior != active)
                        throw new InvalidOperationException($"Unexpected transition count {changes} in pass {pass}");
                }
                using var log = File.CreateText(Path.Combine(_output,"normal-motion.csv"));
                log.WriteLine("pass,frame,clearance,simplified,interval");
                for (int p=0;p<8;p++)
                    for (int i=0;i<length;i++)
                        log.WriteLine(FormattableString.Invariant($"{p},{i},{heights[p,i]:F3},{(states[p,i]?1:0)},{times[p,i]:F4}"));
                yield break;
            }
            if (descend)
            {
                setting.Value = true;
                rotation = original * Quaternion.Euler(45,90,0);
                for (int i=0;i<8;i++) yield return end;
                foreach (var (clearanceTarget,expected) in new[] { (130,true),(90,true),(75,false),(90,false),(130,true) })
                {
                    position.y += clearanceTarget - Clearance();
                    for (int i=0;i<8;i++) yield return end;
                    float actual = Clearance();
                    File.AppendAllText(Path.Combine(_output,"normal-transition.txt"),
                        FormattableString.Invariant($"{actual:F3} {cache.UsingNormals}\n"));
                    if (Mathf.Abs(actual-clearanceTarget) > .05f || !cache.VerifyNormals(expected))
                        throw new InvalidOperationException($"Terrain transition failed at {actual}, simplified={cache.UsingNormals}");
                }
            }
            foreach (var (view,yaw,down,metres) in new[] { ("side",90,45,75), ("bank",-65,55,20), ("level",20,10,3) })
            {
                position = origin;
                rotation = original * Quaternion.Euler(down,yaw,0);
                if (lod)
                {
                    rotation = original;
                    yield return end;
                    yield return end;
                    var heading = view == "side" ? 170f : view == "bank" ? 150f : 130f;
                    var target = Quaternion.Euler(view=="level" ? 0f : 30f,heading,0)*Vector3.forward;
                    rotation = Quaternion.FromToRotation(probe.Forward,target)*original;
                    for (int i=0;i<6;i++) yield return end;
                    if (Vector3.Angle(probe.Forward,target)>.1f) throw new InvalidOperationException("LOD view mismatch");
                }
                if (descend)
                {
                    yield return end;
                    yield return end;
                    position.y += metres - Clearance();
                }
                yield return new WaitForSecondsRealtime(1);
                yield return end;
                var left = probe.LeftVP;
                var right = probe.RightVP;
                var planes = detail;
                foreach (var mode in new[] { "stock","lite","lite2","stock2" })
                {
                    bool active = mode.StartsWith("lite",StringComparison.Ordinal);
                    setting.Value = lod || hidden != null || active;
                    if (edge) TerrainLodTrial.StepBoundary(mode);
                    else if (lod) TerrainLodTrial.Apply(active);
                    if (hidden != null) hidden.Enabled = active;
                    // Capture the very next submission on both changes. Keep
                    // the other two passes as settled same-level controls.
                    bool firstFrame = edge && (mode is "lite" or "stock2");
                    if (!firstFrame)
                        for (int i=0; i<8; i++) yield return end;
                    pair.Eyes=0;
                    pair.Frame=Time.frameCount+1;
                    yield return end;
                    if (pair.Eyes!=3 || pair.Frame!=probe.Frame || !probe.Matches(width,height,true,false) ||
                        !cache.VerifyNormals(coverage || active && !descend) ||
                        lod && !TerrainLodTrial.Check(main,active) ||
                        hidden?.Valid == false ||
                        coverage && (CockpitCoveragePass.Instance.Valid != (lod || hidden != null || active) || !cache.Depth.BothEyes ||
                                     cache.Depth.Count != 558-cache.FarCount) || !left.Equals(probe.LeftVP) || !right.Equals(probe.RightVP) ||
                        detailFrame!=Time.frameCount || !planes.Equals(detail) || ClearAirOcclusionPatch.SkippingThisFrame)
                        throw new InvalidOperationException($"Invalid stereo terrain pair at {view} {mode}, eyes={pair.Eyes} detail={detailFrame}/{Time.frameCount}");
                    if (descend)
                    {
                        float measured = Clearance();
                        if (Mathf.Abs(measured-metres) > .05f)
                            throw new InvalidOperationException($"Expected {metres} m terrain clearance, got {measured}");
                        File.AppendAllText(Path.Combine(_output,"normal-clearance.txt"),
                            FormattableString.Invariant($"{view} {mode} {measured:F3}\n"));
                    }
                    for (int eye=0;eye<2;eye++)
                    {
                        SaveEye(display,eye,$"{view}-{mode}");
                        var path = Path.Combine(_output,$"{view}-{mode}-{eye}");
                        if (lod && TerrainLodTrial.Shared && mode == "lite2")
                            TerrainLodTrial.SaveBounds(path+".bounds",eye == 0 ? left : right,
                                main.GetStereoProjectionMatrix((Camera.StereoscopicEye)eye));
                        using var file = new BinaryWriter(File.Create(path+".bin"));
                        file.Write(width);
                        file.Write(height);
                        foreach (var rt in new[]{pair.Depth[eye],pair.Normal[eye],pair.Color[eye]})
                        {
                            var request = AsyncGPUReadback.Request(rt);
                            request.WaitForCompletion();
                            if (request.hasError) throw new InvalidOperationException("Missing terrain readback");
                            file.Write(request.GetData<byte>().ToArray());
                        }
                    }
                }
            }
        }
        finally
        {
            RenderPipelineManager.beginCameraRendering -= pair.Enqueue;
            Application.onBeforeRender -= Hold;
            if (lod) TerrainLodTrial.Clear();
            setting.Value = originalSetting;
            config.PrimeTerrain.Value = originalPrime;
            config.SimplifyTerrainNormals.Value = originalNormals;
            patch.UnpatchSelf();
            _holdDetailPose = null;
            root.SetPositionAndRotation(origin,original);
            main.transform.localPosition = offset;
            foreach (var buffers in new[]{pair.Color,pair.Depth,pair.Normal})
                foreach (var rt in buffers) if (rt) RenderTexture.ReleaseTemporary(rt);
        }
    }
}

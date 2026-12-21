using System;
using System.Collections;
using System.IO;
using HarmonyLib;
using NuclearOption.Effects.VolumetricClouds;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;

namespace NOVR.Diagnostics;

internal sealed partial class HudRenderTest
{
    private sealed class CaptureCloudInputs
    {
        internal TextureHandle Depth, Clouds;
        internal int Eye;
    }

    private static readonly RenderTexture[] DepthCopies = new RenderTexture[2], CloudCopies = new RenderTexture[2];
    private static int _copyFrame, _copyEyes;

    // Keep the transient graph textures alive until the diagnostic copies
    // have been submitted. Never read last frame's recycled RTHandles.
    private static void CopyCloudGrid(CommandBuffer cmd, RenderTexture source, RenderTexture dest)
    {
        if (source.width == dest.width && source.height == dest.height)
            cmd.CopyTexture(source, dest);
        else if (source.width == 640 && VrCamera.CloudController.SupportsPaddedGrid(dest.width * 4) &&
                 source.height == dest.width && dest.height == dest.width)
            cmd.CopyTexture(source, 0, 0, 0, 0, dest.width, dest.height, dest, 0, 0, 0, 0);
        else throw new InvalidOperationException($"Unexpected cloud capture {source.width}x{source.height}");
    }

    private static void RecordCloudCapture(RenderGraph __0, TextureHandle __1, TextureHandle depthTexture)
    {
        if (_copyFrame != Time.frameCount) return;
        int eye = _copyEyes++;
        if (eye >= 2) return;
        using var builder = __0.AddUnsafePass<CaptureCloudInputs>("Capture cloud inputs", out var data);
        data.Depth = depthTexture;
        data.Clouds = __1;
        data.Eye = eye;
        builder.UseTexture(__1);
        builder.UseTexture(depthTexture);
        builder.AllowPassCulling(false);
        builder.SetRenderFunc(static (CaptureCloudInputs inputs, UnsafeGraphContext context) =>
        {
            RTHandle depth = inputs.Depth, clouds = inputs.Clouds;
            var cmd = CommandBufferHelpers.GetNativeCommandBuffer(context.cmd);
            // A scaled Blit rounds differently from a shader Load on some ridgelines.
            if (!VrCamera.CloudReconstruction.SampledDepth[inputs.Eye])
                cmd.Blit(depth.rt, DepthCopies[inputs.Eye]);
            CopyCloudGrid(cmd, clouds.rt, CloudCopies[inputs.Eye]);
        });
    }

    private static void SaveClip(string dir, int eye, Camera camera)
    {
        var depth = AsyncGPUReadback.Request(DepthCopies[eye]);
        var cloud = AsyncGPUReadback.Request(CloudCopies[eye], 0, TextureFormat.RGBAFloat);
        depth.WaitForCompletion();
        cloud.WaitForCompletion();
        if (depth.hasError || cloud.hasError || !SystemInfo.usesReversedZBuffer)
            throw new InvalidOperationException("Expected readable cloud RGBA and reversed depth");
        var z = depth.GetData<float>();
        var alpha = cloud.GetData<Color>();
        int geo = 0, opaque = 0, visible = 0, verticalBalance = 0;
        using var output = new BinaryWriter(File.Create(Path.Combine(dir, $"clip{eye}.bin")));
        float near = camera.nearClipPlane, far = camera.farClipPlane;
        output.Write(near);
        output.Write(far);
        // Preserve the shader's float viewport multiplication before
        // truncation. A few pixel centres round below 4*i+2.
        int w = CloudCopies[eye].width, h = CloudCopies[eye].height;
        int dw = DepthCopies[eye].width, dh = DepthCopies[eye].height;
        static int DepthIndex(int i, int n, int size) => (int)(((i + .5f) * (1f/n)) * size);
        for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
        {
            float raw = z[DepthIndex(y,h,dh)*dw + DepthIndex(x,w,dw)];
            float a = alpha[y*w+x].a;
            if (!(raw >= 0 && raw <= 1 && a >= 0 && a <= 1))
                throw new InvalidOperationException("Invalid cloud readback");
            if (raw > 0)
            {
                geo++;
                verticalBalance += y < h/2 ? 1 : -1;
            }
            if (a == 1) opaque++;
            if (a > 0) visible++;
            output.Write(raw);
            output.Write(a);
        }
        File.AppendAllText(Path.Combine(dir,"cloud-support.txt"), $"eye={eye} near={near} far={far} geometry={geo} visible={visible} opaque={opaque}\n");
        // This level-flight fixture has more geometry below the horizon.
        // Catch reversed or stale depth before using the replay timings.
        if (verticalBalance <= 0 || geo == alpha.Length || visible == 0)
            throw new InvalidOperationException("Missing terrain, sky or cloud output");
    }

    private static readonly RenderTexture[] StockCopies = new RenderTexture[2];

    private static bool _recordingStock;
    private static readonly RenderTexture[] Blended = new RenderTexture[4];

    // Run after reconstruction has recorded its passes, before the normal
    // composite. The ordinary composite restores the runtime global texture.
    private static void StockBlend(object __instance, RenderGraph __0, TextureHandle __1,
        TextureHandle depthTexture, TextureHandle cameraColor, TextureHandle shapeField,
        TextureHandle macroField, TextureHandle profileLut, TextureHandle erosionField,
        TextureHandle erosionWarpField, TextureHandle hazeMask) =>
        StockBlendWithFog(__instance, __0, __1, default, depthTexture, cameraColor, shapeField,
            macroField, profileLut, erosionField, erosionWarpField, hazeMask);

    private static void StockBlendWithFog(object __instance, RenderGraph __0, TextureHandle __1,
        TextureHandle cloudTransmittance, TextureHandle depthTexture, TextureHandle cameraColor,
        TextureHandle shapeField, TextureHandle macroField, TextureHandle profileLut,
        TextureHandle erosionField, TextureHandle erosionWarpField, TextureHandle hazeMask)
    {
        if (_recordingStock || _copyFrame != Time.frameCount || _copyEyes >= 2) return;
        var stock = __0.CreateTexture(__0.GetTextureDesc(__1));
        var scene = __0.GetTextureDesc(cameraColor);
        scene.clearBuffer = false;
        var copy = __0.CreateTexture(scene);
        using (var save = __0.AddUnsafePass<CaptureCloudInputs>("Duplicate pre-cloud color", out var pair))
        {
            pair.Clouds = cameraColor;
            pair.Depth = copy;
            save.UseTexture(cameraColor);
            save.UseTexture(copy,AccessFlags.WriteAll);
            save.AllowPassCulling(false);
            save.SetRenderFunc(static (CaptureCloudInputs inputs, UnsafeGraphContext context) =>
            {
                RTHandle src = inputs.Clouds, dst = inputs.Depth;
                CommandBufferHelpers.GetNativeCommandBuffer(context.cmd).Blit(src.rt, dst.rt);
            });
        }
        // Keep the stock fog attachment separate so replay cannot overwrite the live eye.
        var fog = cloudTransmittance.IsValid() ? __0.CreateTexture(__0.GetTextureDesc(cloudTransmittance)) : default;
        var march = AccessTools.Method(__instance.GetType(),"RecordRaymarchPass");
        bool hasFog = march.GetParameters().Length == 10;
        object[] inputs = { shapeField, macroField, profileLut, erosionField, erosionWarpField, hazeMask };
        var args = new System.Collections.Generic.List<object> { __0, stock };
        if (hasFog) args.Add(fog);
        args.Add(depthTexture);
        int cameraIndex = args.Count;
        args.AddRange(inputs);
        march.Invoke(__instance, args.ToArray());
        try
        {
            _recordingStock = true;
            args.Insert(cameraIndex, copy);
            AccessTools.Method(__instance.GetType(),"RecordCompositePass").Invoke(__instance, args.ToArray());
        }
        finally { _recordingStock = false; }
        SaveBlend(__0,copy,2*_copyEyes);
        int eye = _copyEyes;
        using var builder = __0.AddUnsafePass<CaptureCloudInputs>("Matched stock sky", out var data);
        data.Clouds = stock;
        data.Eye = eye;
        builder.UseTexture(stock);
        builder.AllowPassCulling(false);
        builder.SetRenderFunc(static (CaptureCloudInputs inputs, UnsafeGraphContext context) =>
        {
            RTHandle clouds = inputs.Clouds;
            CopyCloudGrid(CommandBufferHelpers.GetNativeCommandBuffer(context.cmd), clouds.rt, StockCopies[inputs.Eye]);
        });
    }

    private static void SaveBlend(RenderGraph graph, TextureHandle source, int index)
    {
        using var builder = graph.AddUnsafePass<CaptureCloudInputs>("Capture blended sky",out var data);
        data.Clouds = source;
        data.Eye = index;
        builder.UseTexture(source);
        builder.AllowPassCulling(false);
        builder.SetRenderFunc(static (CaptureCloudInputs inputs, UnsafeGraphContext context) =>
        {
            RTHandle src = inputs.Clouds;
            var target = Blended[inputs.Eye];
            var scale = new Vector2(2f * target.width / src.rt.width, 2f * target.height / src.rt.height);
            CommandBufferHelpers.GetNativeCommandBuffer(context.cmd).Blit(src.rt, target, scale, Vector2.zero);
        });
    }

    private static void RecordPairedHistory(RenderGraph __0, TextureHandle __1, TextureHandle depthTexture, TextureHandle cameraColor)
    {
        if (_recordingStock || _copyFrame != Time.frameCount) return;
        if (_copyEyes < 2) SaveBlend(__0,cameraColor,2*_copyEyes+1);
        RecordCloudCapture(__0,__1,depthTexture);
    }

    // Capture all frames before the first readback. A synchronous copy
    // to the CPU between poses would change the head motion under test.
    private IEnumerator CaptureCloudHistory(BenchmarkTargetProbe probe, int width, int height)
    {
        const int frames = 12;
        if (width != height || (width != 3036 && !(VrCamera.CloudController.SupportsPaddedGrid(width) && VrCamera.CloudReconstruction.FullGrid)))
            throw new InvalidOperationException("Expected 3036 square or 2160/2480 square full grid XR");
        int grid = width / 4;
        var patch = new Harmony("novr.diagnostics.cloud-history");
        var depth = new RenderTexture[2*frames];
        var color = new RenderTexture[2*frames];
        bool paired = Environment.GetEnvironmentVariable("NOVR_CLOUD_RUNTIME") == "active";
        bool exact = Environment.GetEnvironmentVariable("NOVR_TEST_HORIZONTAL_SKY") == "active" ||
            paired && Environment.GetEnvironmentVariable("NOVR_TEST_CLOUD_MIRROR") == "1";
        var stock = new RenderTexture[paired ? 2*frames : 0];
        var blended = new RenderTexture[stock.Length*2];
        var end = new WaitForEndOfFrame();
        try
        {
            for (int i=0; i<depth.Length; i++)
            {
                depth[i] = RenderTexture.GetTemporary(grid,grid,0,RenderTextureFormat.RFloat,RenderTextureReadWrite.Linear);
                if (paired) stock[i] = RenderTexture.GetTemporary(grid,grid,0,RenderTextureFormat.ARGBHalf,RenderTextureReadWrite.Linear);
                color[i] = RenderTexture.GetTemporary(grid,grid,0,RenderTextureFormat.ARGBHalf,RenderTextureReadWrite.Linear);
            }
            var pass = AccessTools.Inner(typeof(VolumetricCloudFeature), "CloudPass");
            for (int i=0;i<blended.Length;i++)
                blended[i] = RenderTexture.GetTemporary(grid*2,grid*2,0,RenderTextureFormat.RGB111110Float,RenderTextureReadWrite.Linear);
            var composite = AccessTools.Method(pass, "RecordCompositePass");
            var stockMethod = composite.GetParameters().Length == 11 ? nameof(StockBlendWithFog) : nameof(StockBlend);
            patch.Patch(composite,
                prefix: paired ? new HarmonyMethod(typeof(HudRenderTest),stockMethod) { priority = Priority.Last } : null,
                postfix: new HarmonyMethod(typeof(HudRenderTest), paired ? nameof(RecordPairedHistory) : nameof(RecordCloudCapture)));
            using var poses = new BinaryWriter(File.Create(Path.Combine(_output, "history-poses.bin")));
            // Align the sequence with a moving part of the simulated sweep.
            float timeout = Time.realtimeSinceStartup + 3;
            do
            {
                var last = probe.Forward;
                yield return end;
                if (Vector3.Angle(last,probe.Forward) > .6f) break;
            } while (Time.realtimeSinceStartup < timeout);
            for (int frame=0; frame<frames; frame++)
            {
                for (int eye=0; eye<2; eye++)
                {
                    if (exact) VrCamera.CloudReconstruction.SampledDepth[eye] = depth[2*frame+eye];
                    if (paired) StockCopies[eye] = stock[2*frame+eye];
                    DepthCopies[eye] = depth[2*frame+eye];
                    CloudCopies[eye] = color[2*frame+eye];
                }
                if (paired) Array.Copy(blended,4*frame,Blended,0,4);
                _copyEyes = 0;
                _copyFrame = Time.frameCount + 1;
                yield return end;
                if (_copyEyes != 2 || !probe.LeftFirst || probe.Frame != _copyFrame || !probe.Matches(width,height,true,false))
                    throw new InvalidOperationException("Cloud history lost a view");
                if (paired && !VrCamera.CloudReconstruction.RenderedPair)
                    throw new InvalidOperationException("Lost runtime cloud pair during capture");
                if (Environment.GetEnvironmentVariable("NOVR_COCKPIT_COVERAGE") == "1" &&
                    !VrCamera.CockpitCoveragePass.Instance.Valid)
                    throw new InvalidOperationException("Lost stereo cockpit coverage during cloud capture");
                poses.Write(Time.frameCount);
                poses.Write(Time.realtimeSinceStartupAsDouble);
                for (int eye=0; eye<2; eye++)
                {
                    var m = eye == 0 ? probe.LeftVP : probe.RightVP;
                    for (int r=0;r<4;r++)
                    for (int col=0;col<4;col++) poses.Write(m[r,col]);
                }
            }
            using var images = new BinaryWriter(File.Create(Path.Combine(_output,"history-images.bin")));
            void WriteTexture(RenderTexture rt, BinaryWriter target)
            {
                var req = AsyncGPUReadback.Request(rt);
                req.WaitForCompletion();
                if (req.hasError) throw new InvalidOperationException("Cloud history readback failed");
                target.Write(req.GetData<byte>().ToArray());
            }
            for (int i=0; i<depth.Length; i++)
            {
                WriteTexture(color[i], images);
                WriteTexture(depth[i], images);
            }
            if (exact) File.WriteAllText(Path.Combine(_output,"history-depth.txt"),"gpu-load");
            if (paired)
            {
                using var reference = new BinaryWriter(File.Create(Path.Combine(_output,"history-stock.bin")));
                foreach (var rt in stock) WriteTexture(rt,reference);
                using var output = new BinaryWriter(File.Create(Path.Combine(_output,"history-blend.bin")));
                foreach (var rt in blended) WriteTexture(rt,output);
            }
        }
        finally
        {
            _copyFrame = -1;
            patch.UnpatchSelf();
            Array.Clear(VrCamera.CloudReconstruction.SampledDepth,0,2);
            foreach (var target in depth) if (target != null) RenderTexture.ReleaseTemporary(target);
            foreach (var target in stock) if (target != null) RenderTexture.ReleaseTemporary(target);
            Array.Clear(StockCopies,0,2);
            Array.Clear(Blended,0,4);
            foreach (var target in blended) if (target != null) RenderTexture.ReleaseTemporary(target);
            foreach (var target in color) if (target != null) RenderTexture.ReleaseTemporary(target);
            Array.Clear(DepthCopies,0,2);
            Array.Clear(CloudCopies,0,2);
        }
    }

    private IEnumerator CaptureCloudViews(Camera main, BenchmarkTargetProbe probe, int width, int height)
    {
        if (width != 3036 || height != 3036) throw new InvalidOperationException("Expected 3036 squared XR");
        var patch = new Harmony("novr.diagnostics.cloud-capture");
        var level = LevelInfo.i;
        var prior = level.conditions;
        try
        {
            for (int eye = 0; eye < 2; eye++)
            {
                DepthCopies[eye] = RenderTexture.GetTemporary(width, height, 0, RenderTextureFormat.RFloat, RenderTextureReadWrite.Linear);
                CloudCopies[eye] = RenderTexture.GetTemporary(759, 759, 0, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear);
            }
            var pass = AccessTools.Inner(typeof(VolumetricCloudFeature), "CloudPass");
            patch.Patch(AccessTools.Method(pass, "RecordCompositePass"),
                postfix: new HarmonyMethod(typeof(HudRenderTest), nameof(RecordCloudCapture)));
            var end = new WaitForEndOfFrame();
            foreach (var label in new[] { "flight", "turn", "transition", "overcast", "mist", "haze" })
            {
                if (label == "transition") level.conditions = .60f;
                if (label == "overcast") level.conditions = .72f;
                if (label == "mist") level.conditions = .82f;
                if (label == "haze") level.conditions = .95f;
                yield return new WaitForSecondsRealtime(label == "flight" ? .1f : 1.2f);
                yield return end;
                _copyEyes = 0;
                _copyFrame = Time.frameCount + 1;
                yield return end;
                if (_copyEyes != 2 || !probe.LeftFirst || probe.Frame != _copyFrame || !probe.Matches(width,height,true,false))
                    throw new InvalidOperationException($"Cloud view pair lost {_copyEyes} frame={probe.Frame}/{_copyFrame}");
                var dir = Directory.CreateDirectory(Path.Combine(_output,label)).FullName;
                CloudSupportSurvey.Save(dir, main, probe.LeftVP, probe.RightVP, probe.LeftEye, probe.RightEye, width, height);
                for (int eye = 0; eye < 2; eye++) SaveClip(dir,eye,main);
                File.AppendAllText(Path.Combine(dir,"cloud-support.txt"), $"forward={probe.Forward:F5}\n");
            }
        }
        finally
        {
            _copyFrame = -1;
            level.conditions = prior;
            patch.UnpatchSelf();
            foreach (var target in DepthCopies) if (target != null) RenderTexture.ReleaseTemporary(target);
            foreach (var target in CloudCopies) if (target != null) RenderTexture.ReleaseTemporary(target);
        }
    }
}

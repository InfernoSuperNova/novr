using System;
using System.IO;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using HarmonyLib;
using NuclearOption.Effects.VolumetricClouds;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;

using NOVR.Diagnostics;

namespace NOVR.VrCamera;

// D3D11 multipass. The opt-in path owns all native backing textures.
// Direct views and alternate shaders are confined to isolated comparisons.
internal sealed class CloudReconstruction : IDisposable
{
    [DllImport("CloudReplay")] private static extern int prepare_cloud(IntPtr input, IntPtr depth, IntPtr output, int interleaved, IntPtr detail);
    [DllImport("CloudReplay")] private static extern IntPtr callback();
    [DllImport("CloudReplay")] private static extern int dispatches();
    [DllImport("CloudReplay")] private static extern int aligned_depth_version();
    internal static bool AlignedDepth { get; private set; }
    [DllImport("CloudReplay")] private static extern void close_trial();

    [DllImport("CloudReplay")] private static extern int shared_grid_init(IntPtr mask);
    internal static bool SingleSky { get; private set; }

    private static int InitHistory(IntPtr mask)
    {
        SingleSky = false;
        if (FullGrid && Environment.GetEnvironmentVariable("NOVR_TEST_SINGLE_SKY") == "1")
        {
            try
            {
                int hr = shared_grid_init(mask);
                SingleSky = hr >= 0;
                return hr;
            }
            catch (EntryPointNotFoundException) { } // Older native module.
        }
        return history_init(mask);
    }

    [DllImport("CloudReplay")] private static extern int history_init(IntPtr mask);
    [DllImport("CloudReplay")] private static extern IntPtr history_callback();
    [DllImport("CloudReplay")] private static extern IntPtr new_pose(ref Pose pose, IntPtr depth);
    [DllImport("CloudReplay")] private static extern int view_depth(IntPtr depth, out IntPtr view);
    [DllImport("CloudReplay")] private static extern void release_depth(IntPtr view);
    [DllImport("CloudReplay")] private static extern int direct_dispatches();

    private static readonly Dictionary<RenderTexture,IntPtr> Views = new();
    // Each SRV owns a reference to the underlying resource. A pooled Unity
    // wrapper can change storage, but a live resource's address cannot be reused.
    private static readonly Dictionary<IntPtr,IntPtr> VerifiedViews = new();
    internal static bool VerifyStorage { get; private set; }
    internal static int StorageCount => VerifiedViews.Count;
    private static bool _compareDepth, _direct;
    private static int _directCommands;

    // Private fixed-resolution run only. Cache one native SRV per pooled
    // attachment. Reject unexpected churn instead of stalling every view.
    private static IntPtr DepthView(RenderTexture depth)
    {
        if (!_direct) return IntPtr.Zero;
        if (VerifyStorage)
        {
            if (!depth.IsCreated()) throw new InvalidOperationException("Released depth attachment");
            var resource = depth.depth > 0 ? depth.GetNativeDepthBufferPtr() : depth.GetNativeTexturePtr();
            if (!VerifiedViews.TryGetValue(resource, out var verified))
            {
                if (VerifiedViews.Count >= 16 || resource == IntPtr.Zero)
                    throw new InvalidOperationException("Unstable native depth pool");
                int result = view_depth(resource, out verified);
                if (result < 0 || verified == IntPtr.Zero)
                    throw new InvalidOperationException($"Unsupported native depth {result:X8}");
                VerifiedViews.Add(resource,verified);
            }
            _directCommands++;
            return verified;
        }
        if (!Views.TryGetValue(depth,out var view))
        {
            if (Views.Count >= 16 || !depth.IsCreated())
                throw new InvalidOperationException("Unstable depth pool");
            var ptr = depth.depth > 0 ? depth.GetNativeDepthBufferPtr() : depth.GetNativeTexturePtr();
            int hr = view_depth(ptr,out view);
            if (hr < 0 || view == IntPtr.Zero)
                throw new InvalidOperationException($"Depth SRV {hr:X8} {depth.depthStencilFormat} {depth.graphicsFormat}");
            Views.Add(depth,view);
        }
        _directCommands++;
        return view;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Pose { internal Vector4 RowX, RowY, RowW, GridInverse, Phase; }

    private static Vector2Int _sceneSize, _packedSize, _fullSize;
    private static bool _expectIndependent;
    internal static bool Fits(int width, int height) => width == _sceneSize.x && height == _sceneSize.y &&
        CloudController.AcceptsAllocation(width, height, FullGrid);

    // RTHandles place the active viewport at (0,0). Never rescale the padded
    // right margin into the eye or use it to determine a sky sample.
    private static void StageDepth(CommandBuffer cmd, RenderTexture source)
    {
        if (!FullGrid || source.width == _sceneSize.x && source.height == _sceneSize.y)
            cmd.Blit(source, _depth);
        else
            cmd.Blit(source, _depth, new Vector2((float)_sceneSize.x / source.width,
                (float)_sceneSize.y / source.height), Vector2.zero);
    }
    internal static bool Interleaved;
    internal static bool FullGrid { get; private set; }
    internal static bool Adaptive;
    private static RenderTexture? _fine;
    private static System.Reflection.MethodInfo? _march;
    private static int _classifications;
    private static readonly Matrix4x4[] Previous = new Matrix4x4[2];
    private static readonly int[] Last = new int[2];
    private static int _eye, _pending, _mask;
    private static Pose _pose;
    internal static bool CompareSharing;
    private static bool _share;
    private static int _reuseFrame, _sharedViews;
    private static RTHandle? _shared;
    private static RenderTexture? _traceDepth;

    private sealed class MaskData
    {
        internal TextureHandle Depth;
        internal Pose View;
    }

    [DllImport("CloudReplay")] private static extern int horizontal_sky_version();
    private static bool _horizontalSupport;
    internal static bool SuppressHorizontalTrial;
    internal static readonly RenderTexture?[] SampledDepth = new RenderTexture?[2];
    internal static bool HorizontalEnabled => _horizontalSupport && !SuppressHorizontalTrial &&
        ModConfiguration.Instance.HorizontalCloudSharing.Value;

    private static bool SupportsHorizontalSharing()
    {
        try { return horizontal_sky_version() == 3; }
        catch (EntryPointNotFoundException) { return false; }
    }

    private static Matrix4x4 _leftProjection, _leftRotation;
    private static Vector2 _horizontal;

    private static bool CanShareSky()
    {
        if (!_share || _eye != 1 || _frame != Time.frameCount ||
            _mask != 1 || _eyes != 1 || _reuseFrame == Time.frameCount) return false;
        for (int i=0; i<16; i++)
            if (!(Mathf.Abs(Previous[0][i]-Previous[1][i]) <= 1e-5f))
            {
                if (!(_horizontal.x > 0)) return false;
                _pose.RowX.w = 1;
                _pose.Phase.x = _horizontal.x;
                _pose.Phase.y = _horizontal.y;
                return true;
            }
        return true;
    }

    // Only replace the depth input of the sparse stock raymarch. Its ray
    // moves with the phase but its depth Load always uses the packed UV.
    // Keep the original depth for the final composite and the diagnostic draw.
    private static void TraceWithFog(RenderGraph __0, TextureHandle cloudTransmittance, ref TextureHandle depthTexture)
    {
        // The shared-sky mask only reconstructs colour. Preserve both eyes' MRT writes.
        if (!cloudTransmittance.IsValid()) Trace(__0, ref depthTexture);
    }

    private static void Trace(RenderGraph __0, ref TextureHandle __2)
    {
        if (Adaptive || !Packed) return;
        bool share = CanShareSky();
        if (!AlignedDepth && !share) return;
        var masked = __0.ImportTexture(_shared!);
        using var builder = __0.AddUnsafePass<MaskData>(share ? "NOVR Shared Sky" : "NOVR Align Cloud Depth", out var data);
        data.Depth = __2;
        if (AlignedDepth) _pose.RowX.w = 1;
        _pose.RowW.w = share ? 1 : 2;
        data.View = _pose;
        data.View.RowW.w *= -1;
        builder.UseTexture(__2);
        builder.UseTexture(masked,AccessFlags.Write);
        builder.AllowPassCulling(false);
        builder.SetRenderFunc(static (MaskData pass, UnsafeGraphContext context) =>
        {
            RTHandle depth = pass.Depth;
            var cmd = CommandBufferHelpers.GetNativeCommandBuffer(context.cmd);
            if (!_direct) StageDepth(cmd, depth.rt);
            cmd.IssuePluginEventAndData(_callback,2,new_pose(ref pass.View,DepthView(depth.rt)));
            if (pass.View.RowW.w == -1)
            {
                _reuseFrame = Time.frameCount;
                _sharedViews++;
                TotalSharedViews++;
            }
            _recorded++;
        });
        __2 = masked;
    }

    private static Matrix4x4 _inverse, _shifted;
    private static readonly int InverseId = Shader.PropertyToID("unity_MatrixInvVP");

    internal static bool FixedSamples => Runtime && ModConfiguration.Instance?.FixedCloudSamples.Value == true;
    internal static int PhaseIndex => FixedSamples ? 0 : (Time.frameCount & 3) ^ ((Time.frameCount & 3) >> 1);

    internal static void BeginView(UnityEngine.Rendering.Universal.UniversalCameraData view)
    {
        if (!Interleaved) return;
        int eye = _eye = view.xr.multipassId;
        int x = PhaseIndex >> 1, y = PhaseIndex & 1;
        // Fixed phase on the spatial-only adaptive path avoids rotating
        // a coarse grid with no temporal history.
        if (Adaptive) x = y = 1;
        var rotation = view.GetViewMatrix();
        var projection = view.GetProjectionMatrix();
        _inverse = rotation.inverse * GL.GetGPUProjectionMatrix(projection,true).inverse;
        rotation.m03 = rotation.m13 = rotation.m23 = 0;
        _horizontal = default;
        if (HorizontalEnabled)
        {
            if (eye == 0)
            {
                _leftRotation = rotation;
                _leftProjection = projection;
            }
            else if (Last[0] == Time.frameCount)
            {
                // Parallel perspective views with identical vertical mapping.
                // NDC x = P00 * (x/-z) - P02. Map right centers into left pixels.
                bool parallel = projection.m32 == -1 && projection.m33 == 0 &&
                    projection.m01 == 0 && projection.m10 == 0 && projection.m30 == 0 &&
                    projection.m31 == 0 && projection.m03 == 0 && projection.m11 > 0 &&
                    projection.m00 > 0 && _leftProjection.m00 > 0;
                for (int i = 0; i < 16; ++i)
                    parallel &= Mathf.Abs(rotation[i] - _leftRotation[i]) <= 1e-6f &&
                        (i == 0 || i == 8 || Mathf.Abs(projection[i] - _leftProjection[i]) <= 1e-6f);
                float scale = _leftProjection.m00 / projection.m00;
                if (parallel && scale >= .5f && scale <= 2 &&
                    (Mathf.Abs(scale - 1) > 1e-5f || Mathf.Abs(projection.m02 - _leftProjection.m02) > 1e-5f))
                {
                    float offset = (1 - _leftProjection.m02 + scale * (projection.m02 - 1)) * .5f * _fullSize.x;
                    if (offset < _fullSize.x && offset + scale * _fullSize.x > 0)
                        _horizontal = new Vector2(scale, offset);
                }
            }
        }
        var vp = projection * rotation;
        var h = Previous[eye] * vp.inverse;
        _pose = new Pose {
            RowX = new Vector4(h.m00,h.m01,h.m03,0),
            RowY = new Vector4(h.m10,h.m11,h.m13,0),
            RowW = new Vector4(h.m30,h.m31,h.m33,0),
            GridInverse = new Vector4(1f/_packedSize.x,1f/_packedSize.y,1f/_fullSize.x,1f/_fullSize.y),
            Phase = new Vector4(x,y,Last[eye] == Time.frameCount-1 ? 1 : 0,.75f)
        };
        Previous[eye] = vp;
        Last[eye] = _pending = Time.frameCount;
        // Packed centre p+.5 maps to reconstructed centre 2*p+phase+.5.
        // An odd output has one more packed sample in phase zero.
        int stride = Adaptive ? 4 : 2;
        var shift = Matrix4x4.identity;
        shift.m00 = (float)stride*_packedSize.x/_fullSize.x;
        shift.m11 = (float)stride*_packedSize.y/_fullSize.y;
        shift.m03 = (2f*x+1-stride+stride*_packedSize.x-_fullSize.x)/_fullSize.x;
        shift.m13 = -(2f*y+1-stride+stride*_packedSize.y-_fullSize.y)/_fullSize.y;
        _shifted = (Runtime && MonoCloudTrial.Centering ? MonoCloudTrial.Centered : _inverse) * shift;
    }

    private static void Shift(RasterGraphContext __1, out bool __state)
    {
        __state = !FullGrid && Enabled && _pending == Time.frameCount;
        if (!__state) return;
        _pending = -1;
        __1.cmd.SetGlobalMatrix(InverseId,_shifted);
    }

    private static void Restore(RasterGraphContext __1, bool __state)
    {
        if (__state) __1.cmd.SetGlobalMatrix(InverseId,_inverse);
    }

    private sealed class RebuildData
    {
        internal Pose View;
        internal int Eye;
        internal TextureHandle Input, Depth, Output;
    }

    private readonly Harmony _patch = new("novr.diagnostics.cloud-rebuild");
    private static RenderTexture _input = null!, _depth = null!, _output = null!;
    private static IntPtr _callback;
    private static int _frame, _eyes, _recorded;
    private static string? _failure;
    private readonly string? _path;
    internal static bool Runtime { get; private set; }
    internal static string? Failure => _failure;
    // Unlike the renderer-local count, this survives reallocations during profiling.
    internal static int TotalSharedViews { get; private set; }
    internal static int SharedViews => _sharedViews;
    internal static int Commands => _recorded;
    internal static bool StockDispatchesValid => Runtime && !RenderedPair && _failure == null &&
        !_direct && dispatches() == _recorded && direct_dispatches() == 0;
    internal static bool VerifyDispatches() => VerifyDispatches(out _);

    internal static bool VerifyDispatches(out double alpha)
    {
        alpha = -1;
        if (!Runtime || !RenderedPair || _direct != VerifyStorage || _recorded == 0) return false;
        alpha = Alpha(_output);
        int expected = VerifyStorage ? _recorded : 0;
        return alpha > .01 && alpha <= 1 && dispatches() == _recorded &&
            _directCommands == expected && direct_dispatches() == expected;
    }
    internal static void SimulateLostDepth()
    {
        if (!VerifyDispatches()) throw new InvalidOperationException("No active cloud renderer");
        _depth.Release();
    }
    internal static bool TexturesReady => _input && _input.IsCreated() && _depth && _depth.IsCreated() &&
        _output && _output.IsCreated() && _traceDepth && _traceDepth!.IsCreated();
    internal static bool RenderedPair => _frame == Time.frameCount && _mask == 3 && _eyes == 2 && _failure == null;
    internal static void ForgetHistory()
    {
        Last[0] = Last[1] = _pending = _frame = _reuseFrame = -1;
        Packed = false;
    }
    private bool _initialized, _drained;
    internal static bool Enabled;
    internal static bool Packed;

    private static RenderTexture Create(Vector2Int size, RenderTextureFormat format, bool writable = false)
    {
        var rt = new RenderTexture(size.x,size.y,0,format,RenderTextureReadWrite.Linear)
        {
            enableRandomWrite = writable,
            filterMode = FilterMode.Point
        };
        if (!rt.Create()) throw new InvalidOperationException($"Missing staging surface {size} {format}");
        return rt;
    }

    internal CloudReconstruction(string? directory, RenderTextureDescriptor desc)
    {
        Runtime = directory == null;
        _path = directory == null ? null : Path.Combine(directory,"rebuild.txt");
        ForgetHistory();
        _failure = null;
        _recorded = 0;
        try
        {
            FullGrid = Runtime && ModConfiguration.Instance?.SparseCloudSamples.Value != true;
            _horizontalSupport = FullGrid && SupportsHorizontalSharing();
            if (FullGrid && ModConfiguration.Instance?.HorizontalCloudSharing.Value == true && !_horizontalSupport)
                Debug.LogWarning("[NOVR.Cloud] Older cloud module. Using independent traces for dissimilar projections.");
            AlignedDepth = !FullGrid && Runtime && Environment.GetEnvironmentVariable("NOVR_ALIGNED_DEPTH") == "1";
            if (AlignedDepth && aligned_depth_version() != 1)
                throw new InvalidOperationException("CloudReplay does not support phase-aligned depth");
            Interleaved = Runtime || Environment.GetEnvironmentVariable("NOVR_INTERLEAVE") == "1";
            _sceneSize = new Vector2Int(desc.width,desc.height);
            _fullSize = _sceneSize / 4;
            Adaptive = !Runtime && Environment.GetEnvironmentVariable("NOVR_CLOUD_ADAPTIVE") == "1";
            _classifications = 0;
            _packedSize = FullGrid ? _fullSize : Adaptive ? (_fullSize + Vector2Int.one*3)/4 : (_fullSize + Vector2Int.one)/2;
            if (Adaptive) _fine = Create(_fullSize,RenderTextureFormat.ARGBHalf);
            _expectIndependent = !Runtime && Environment.GetEnvironmentVariable("NOVR_SIMULATED_WIDE_RIGHT") == "1";
            if (_sceneSize != _fullSize * 4 || !Fits(desc.width,desc.height))
                throw new InvalidOperationException($"Unsupported cloud viewport {_sceneSize} on {RTHandles.maxWidth}x{RTHandles.maxHeight}");
            _input = Create(_packedSize,RenderTextureFormat.ARGBHalf);
            _depth = Create(_sceneSize,RenderTextureFormat.RFloat);
            _output = Create(_fullSize,RenderTextureFormat.ARGBHalf,true);
            var result = prepare_cloud(_input.GetNativeTexturePtr(), _depth.GetNativeTexturePtr(), _output.GetNativeTexturePtr(), Interleaved ? 1 : 0, _fine?.GetNativeTexturePtr() ?? IntPtr.Zero);
            if (_path != null) File.WriteAllText(_path,$"prepare={result:X8} compiled=true interleaved={Interleaved} scene={_sceneSize} packed={_packedSize} full={_fullSize}\n");
            if (result < 0) throw new InvalidOperationException("D3D11 preparation failed. See rebuild.txt");
            _initialized = true;
            CompareSharing = Runtime || Environment.GetEnvironmentVariable("NOVR_CLOUD_SHARE") == "1";
            _compareDepth = !Runtime && Environment.GetEnvironmentVariable("NOVR_CLOUD_DIRECT") == "1";
            VerifyStorage = FullGrid && RTHandles.maxWidth == desc.width &&
                Environment.GetEnvironmentVariable("NOVR_HUD_TEST_PROFILE") == "mission-perf" &&
                Environment.GetEnvironmentVariable("NOVR_TEST_DEPTH_STORAGE") == "1";
            if (_compareDepth && !CompareSharing) throw new InvalidOperationException("Direct trial requires shared sky");
            _directCommands = 0;
            _reuseFrame = -1;
            _sharedViews = 0;
            if (CompareSharing && !Interleaved) throw new InvalidOperationException("Sharing requires interleaved reconstruction");
            if (CompareSharing) _traceDepth = Create(_sceneSize,RenderTextureFormat.RFloat,true);
            if (Interleaved && InitHistory(_traceDepth?.GetNativeTexturePtr() ?? IntPtr.Zero) < 0) throw new InvalidOperationException("History allocation failed");
            _callback = Interleaved ? history_callback() : callback();
            Last[0] = Last[1] = _pending = -1;
            CloudResolutionTrial.Install(_patch);
            var pass = AccessTools.Inner(typeof(VolumetricCloudFeature),"CloudPass");
            if (Adaptive) _march = AccessTools.Method(pass,"RecordRaymarchPass");
            if (!Runtime) CloudVolumeTrial.Install(_patch, pass);
            if (CompareSharing)
            {
                _shared = RTHandles.Alloc(_traceDepth!);
                _patch.Patch(AccessTools.Method(pass,"RecordRaymarchPass"),
                    prefix: new HarmonyMethod(typeof(CloudReconstruction),
                        AccessTools.Method(pass,"RecordRaymarchPass").GetParameters()[2].Name == "cloudTransmittance"
                            ? nameof(TraceWithFog) : nameof(Trace)));
            }
            if (Interleaved)
            {
                _patch.Patch(AccessTools.Method(pass,"ExecuteRaymarch"),
                    prefix: new HarmonyMethod(typeof(CloudReconstruction),nameof(Shift)),
                    postfix: new HarmonyMethod(typeof(CloudReconstruction),nameof(Restore)));
#if NOVR_DEVELOPER_TOOLS
                if (!Runtime) _patch.Patch(AccessTools.Method(pass,"RecordCompositePass"),
                    postfix: new HarmonyMethod(typeof(HudRenderTest),"RecordCloudCapture"));
#endif
            }
            _patch.Patch(AccessTools.Method(pass,"ExecuteComposite"),
                prefix: new HarmonyMethod(typeof(CloudReconstruction),nameof(Composite)));
            _patch.Patch(AccessTools.Method(pass,"RecordCompositePass"),
                prefix: new HarmonyMethod(typeof(CloudReconstruction),nameof(Record)));
        }
        catch (Exception ex)
        {
            if (_path != null) File.AppendAllText(_path, ex+"\n");
            Dispose();
            throw;
        }
    }

    // The game sets the viewport when tracing and only refreshes the
    // inverse allocation size when compositing. Both must describe the reconstructed grid.
    private static void Composite(MaterialPropertyBlock ___raymarchProperties)
    {
        if (Enabled && _frame == Time.frameCount)
            ___raymarchProperties.SetVector("_VC_CloudViewportSize",new Vector4(_fullSize.x,_fullSize.y,1f/_fullSize.x,1f/_fullSize.y));
    }

    // The stock pass still owns the procedural draw, lighting and weather.
    // Feed it the sparse depth mask only for the second, full-grid draw.
    private static void Record(object __instance, RenderGraph __0, ref TextureHandle __1, TextureHandle depthTexture,
        TextureHandle shapeField, TextureHandle macroField, TextureHandle profileLut, TextureHandle erosionField, TextureHandle erosionWarpField, TextureHandle hazeMask)
    {
        if (!Packed) return;
        Packed = false;
        var desc = __0.GetTextureDesc(__1);
        desc.scale = Vector2.one*.25f;
        if (Adaptive)
        {
            var mask = __0.ImportTexture(_shared!);
            using (var classify = __0.AddUnsafePass<RebuildData>("NOVR Cloud Edges", out var coarse))
            {
                coarse.Input = __1;
                coarse.Depth = depthTexture;
                coarse.View = _pose;
                coarse.Eye = _eye;
                classify.UseTexture(__1);
                classify.UseTexture(depthTexture);
                classify.UseTexture(mask, AccessFlags.Write);
                classify.AllowPassCulling(false);
                classify.SetRenderFunc(static (RebuildData pass, UnsafeGraphContext context) =>
                {
                    RTHandle input = pass.Input, depth = pass.Depth;
                    var cmd = CommandBufferHelpers.GetNativeCommandBuffer(context.cmd);
                    if (input.rt.width != _packedSize.x || input.rt.height != _packedSize.y)
                    {
                        _failure = $"Unexpected coarse grid {input.rt.width}x{input.rt.height}";
                        return;
                    }
                    cmd.CopyTexture(input.rt,_input);
                    cmd.IssuePluginEventAndData(_callback,pass.Eye,new_pose(ref pass.View,DepthView(depth.rt)));
                    _recorded++;
                    _classifications++;
                });
            }
            __1 = __0.CreateTexture(desc);
            _march!.Invoke(__instance, _march.GetParameters().Length == 10
                ? new object[] { __0,__1,default(TextureHandle),mask,shapeField,macroField,profileLut,erosionField,erosionWarpField,hazeMask }
                : new object[] { __0,__1,mask,shapeField,macroField,profileLut,erosionField,erosionWarpField,hazeMask });
            _pose.RowW.w = 1;
        }
        // The unmodified left grid is already the composite input. Only
        // store its sky samples for the right eye, without a new graph target.
        bool keepInput = SingleSky && _eye == 0;
        var result = keepInput ? __1 : __0.CreateTexture(desc);
        using var builder = __0.AddUnsafePass<RebuildData>("NOVR Reconstruct Clouds", out var data);
        data.View = _pose;
        data.Eye = _eye;
        data.Input = __1;
        data.Depth = depthTexture;
        data.Output = result;
        builder.UseTexture(data.Input);
        builder.UseTexture(data.Depth);
        if (!keepInput) builder.UseTexture(result,AccessFlags.WriteAll);
        builder.AllowPassCulling(false);
        builder.SetRenderFunc(static (RebuildData pass, UnsafeGraphContext context) =>
        {
            RTHandle input = pass.Input, depth = pass.Depth, output = pass.Output;
            if (_frame != Time.frameCount) { _eyes = _mask = 0; _frame = Time.frameCount; }
            _eyes++;
            var cmd = CommandBufferHelpers.GetNativeCommandBuffer(context.cmd);
            var size = Adaptive ? _fullSize : _packedSize;
            bool padded = FullGrid && RTHandles.maxWidth > _sceneSize.x;
            int extra = padded ? (RTHandles.maxWidth - _sceneSize.x) / 4 : 0;
            if (input.rt.width != size.x + extra || input.rt.height != size.y ||
                output.rt.width != _fullSize.x + extra || output.rt.height != _fullSize.y ||
                (depth.rt.width != _sceneSize.x && depth.rt.width != _sceneSize.x + 4 * extra) ||
                depth.rt.height != _sceneSize.y)
            {
                _failure = $"Unexpected surfaces {input.rt.width} {depth.rt.width} {output.rt.width}";
                if (input.rt != output.rt) cmd.Blit(input.rt,output.rt);
                return;
            }
            if (padded)
            {
                // Preserve the stock filtering border in the padded allocation.
                cmd.CopyTexture(input.rt,0,0,0,0,size.x,size.y,_input,0,0,0,0);
                if (input.rt != output.rt) cmd.CopyTexture(input.rt,0,0,size.x,0,extra,size.y,output.rt,0,0,size.x,0);
            }
            else cmd.CopyTexture(input.rt,Adaptive ? _fine! : _input);
            if (!_direct && pass.View.RowW.w == 0) StageDepth(cmd, depth.rt);
            if (Interleaved)
            {
                _mask |= 1 << pass.Eye;
                var capture = SampledDepth[pass.Eye];
                if (capture) pass.View.RowY.w = 1;
                cmd.IssuePluginEventAndData(_callback,pass.Eye,new_pose(ref pass.View,DepthView(depth.rt)));
                if (capture)
                    cmd.CopyTexture(_traceDepth!,0,0,0,0,_fullSize.x,_fullSize.y,capture,0,0,0,0);
            }
            else cmd.IssuePluginEvent(_callback,0);
            if (input.rt != output.rt)
            {
                if (padded) cmd.CopyTexture(_output,0,0,0,0,size.x,size.y,output.rt,0,0,0,0);
                else cmd.CopyTexture(_output,output.rt);
            }
            _recorded++;
        });
        __1 = result;
    }

    internal void Select(bool active)
    {
        if (!Runtime) CloudVolumeTrial.Active = CloudVolumeTrial.Requested && active;
        _direct = VerifyStorage || _compareDepth && (CloudVolumeTrial.Requested || active);
        _share = CompareSharing && (_compareDepth || active);
        Apply((CompareSharing && !Adaptive) || active);
    }

    internal bool Matches(bool active) => Adaptive ? Valid(active) && (!active || _direct) : CompareSharing ?
        _failure == null && Enabled && _share == (_compareDepth || active) && _direct == (_compareDepth && (CloudVolumeTrial.Requested || active)) && CloudVolumeTrial.Matches(active) &&
        _frame == Time.frameCount && (_reuseFrame == _frame) == (_share && !_expectIndependent && !Adaptive) && _eyes == 2 && _mask == 3 : Valid(active);

    internal void Apply(bool enabled)
    {
        if (!enabled) ForgetHistory();
        Enabled = enabled;
        CloudResolutionTrial.Compact = enabled;
    }

    internal bool Valid(bool enabled) => _failure == null && (enabled ?
        _frame == Time.frameCount && _eyes == 2 && (!Interleaved || _mask == 3) : _frame != Time.frameCount);

    private static double Alpha(RenderTexture target)
    {
        var read = AsyncGPUReadback.Request(target,0,TextureFormat.RGBAFloat);
        read.WaitForCompletion();
        if (read.hasError) return -1;
        var pixels = read.GetData<Color>();
        double total=0;
        foreach (var pixel in pixels) total += pixel.a;
        return total/pixels.Length;
    }

    internal bool Check(bool active = true)
    {
        if (_path == null) throw new InvalidOperationException("Survey access outside benchmark");
        // Drain queued work before inspecting counters or releasing views.
        double traced = active ? Alpha(_input) : 0, rebuilt = active ? Alpha(_output) : 0;
        _drained = true;
        File.AppendAllText(_path,$"opacity={traced:F6} reconstructed={rebuilt:F6}\n");
        if (CompareSharing) File.AppendAllText(_path,$"shared={_sharedViews}\n");
        if (_compareDepth)
        {
            int direct = direct_dispatches();
            File.AppendAllText(_path,$"direct={direct} expected={_directCommands} views={Views.Count}\n");
            if (direct != _directCommands || (_direct && direct == 0)) _failure = "Direct depth dispatch mismatch";
        }
        if (CloudVolumeTrial.Requested) File.AppendAllText(_path,$"volumePairs={CloudVolumeTrial.Pairs}\n");
        if (Adaptive)
        {
            File.AppendAllText(_path,$"classifications={_classifications}\n");
            if (_classifications*2 != _recorded || _sharedViews != 0) _failure = "Adaptive pass count mismatch";
        }
        if (_expectIndependent && _sharedViews != 0) _failure = "Shared dissimilar projections";
        int actual = dispatches();
        File.AppendAllText(_path,$"recorded={_recorded} dispatched={actual} failure={_failure}\n");
        if (!active) return _failure == null && actual == 0 && _recorded == 0;
        return _failure == null && rebuilt > .01 && (Adaptive || CompareSharing && _sharedViews > 0 || traced > .01 && Math.Abs(traced-rebuilt)<.01) && actual == _recorded && actual > 0;
    }

    public void Dispose()
    {
        Apply(false);
        if (_initialized && !_drained && _recorded != 0)
        {
            if (!Runtime) Check();
            else
            {
                // Never release a view still referenced by a queued plugin event.
                // This single-pixel fence is only needed during teardown.
                // The lost texture can be the output itself. Fence a separate
                // target so an invalid output never short-circuits the wait.
                var pixel = RenderTexture.GetTemporary(1,1,0,RenderTextureFormat.ARGB32);
                try
                {
                    using var buffer = new CommandBuffer();
                    buffer.SetRenderTarget(pixel);
                    buffer.ClearRenderTarget(false,true,Color.black);
                    Graphics.ExecuteCommandBuffer(buffer);
                    var fence = AsyncGPUReadback.Request(pixel);
                    fence.WaitForCompletion();
                    if (fence.hasError) AsyncGPUReadback.WaitAllRequests();
                }
                finally { RenderTexture.ReleaseTemporary(pixel); }
            }
        }
        foreach (var view in Views.Values) release_depth(view);
        Views.Clear();
        foreach (var view in VerifiedViews.Values) release_depth(view);
        VerifiedViews.Clear();
        VerifyStorage = false;
        SingleSky = false;
        _compareDepth = _direct = false;
        if (!Runtime) CloudVolumeTrial.Release();
        Runtime = false;
        _shared?.Release();
        _shared = null;
        _horizontalSupport = false;
        FullGrid = AlignedDepth = _share = CompareSharing = Interleaved = Packed = false;
        _patch.UnpatchSelf();
        if (_initialized)
        {
            close_trial();
            _initialized = false;
        }
        foreach (var rt in new[] { _input,_depth,_output,_traceDepth,_fine })
            if (rt != null) UnityEngine.Object.Destroy(rt);
        _traceDepth = _fine = null;
        Adaptive = false;
        _march = null;
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;

namespace NOVR.Diagnostics;

// D3D11 developer harness only. Time the passes the native compiler actually
// executes. Events keep pass boundaries in the existing command stream.
internal sealed class GpuPassSurvey : IDisposable
{
    [DllImport("CloudReplay")] private static extern int create_timers(int stats);
    [DllImport("CloudReplay")] private static extern int read_pipeline(int slot, int eye, [Out] ulong[] counts);
    [DllImport("CloudReplay")] private static extern IntPtr timer_callback();
    [DllImport("CloudReplay")] private static extern void free_timers();
    [DllImport("CloudReplay")] private static extern int read_timers(int slot, [Out] double[] times);

    private static readonly AccessTools.FieldRef<InternalRenderGraphContext,CommandBuffer> Cmd =
        AccessTools.FieldRefAccess<InternalRenderGraphContext,CommandBuffer>("cmd");
    private static readonly System.Reflection.PropertyInfo NameProperty = AccessTools.Property(
        typeof(RenderGraph).Assembly.GetType("UnityEngine.Rendering.RenderGraphModule.RenderGraphPass"), "name");
    private static string PassName(object pass) => (string)NameProperty.GetValue(pass);
    private readonly Harmony _patch=new("novr.diagnostics.gpu-timers");
    private readonly IntPtr _callback;
    [DllImport("CloudReplay")] private static extern int create_stock_timers(IntPtr texture);
    [DllImport("CloudReplay")] private static extern IntPtr annotation_callback();
    [DllImport("CloudReplay", CharSet=CharSet.Unicode, ExactSpelling=true)]
    private static extern void annotation_name(int id, string name);

    private readonly IntPtr _annotation;
    private readonly Dictionary<string,int> _labels = new();
    private readonly Camera _main;
    private readonly List<string>[] _names=new List<string>[128];
    private readonly int[] _frames=new int[128];
    private static GpuPassSurvey? _current;
    private int _frame=-1, _slot=-1, _eye, _start;
    private string? _camera;
    private bool _armed, _closed, _opaque, _measuring;
    private readonly bool _worldCosts = Environment.GetEnvironmentVariable("NOVR_WORLD_COSTS") is "1" or "solar" or "depth" or "combined";
    private readonly bool _coverage = Environment.GetEnvironmentVariable("NOVR_GPU_COVERAGE") == "1";
    private readonly bool _cadence = Environment.GetEnvironmentVariable("NOVR_GPU_CADENCE") == "1";
    // One disjoint interval per block. Never subtract timestamps across blocks.
    private const int Block = 64;
    // At 120 Hz a 60 s run needs 123 of the 128 pass-query sets.
    private readonly int _passStride = Environment.GetEnvironmentVariable("NOVR_SUSTAINED") == "1" ? 59 : 10;
    private readonly bool _focus = Environment.GetEnvironmentVariable("NOVR_GPU_FOCUS") == "1";
    private bool _insideWindow;
    private readonly int _windowStart = Environment.GetEnvironmentVariable("NOVR_SIMULATED_LOOK_DOWN") == "0" ? 37 : 42;
    internal void SelectWindow(double elapsed) => _insideWindow = elapsed >= _windowStart && elapsed < _windowStart + 2;
    private int _marks;

    // In each pair keep one eye intact, swapping sides on the return sweep.
    // Include full/full pairs to quantify inherent first/second eye differences.
    private string Region(int slot, int eye)
    {
        if (_worldCosts) return "full";
        if ((slot & 1) != eye) return "full";
        return ((slot / 2) % 4) switch { 0 => "pixel", 1 => "left", 2 => "right", _ => "full" };
    }

    internal GpuPassSurvey(Camera main, bool trace = false, bool stock = false)
    {
        _main=main;
        if (_cadence && _coverage) throw new InvalidOperationException("Separate coverage and cadence runs");
        for (int i=0;i<_names.Length;i++) _names[i]=new List<string>(80);
        var compiler=typeof(RenderGraph).Assembly.GetType(
            "UnityEngine.Rendering.RenderGraphModule.NativeRenderPassCompiler.NativePassCompiler",true);
        int hr=stock ? create_stock_timers(Texture2D.whiteTexture.GetNativeTexturePtr())
            : create_timers((_coverage || _worldCosts) ? 1 : 0);
        if (hr<0) throw new InvalidOperationException($"Timestamp query allocation failed {hr:X8}");
        _callback=timer_callback();
        try
        {
            if (trace)
            {
                _annotation=annotation_callback();
                if (_annotation==IntPtr.Zero) throw new InvalidOperationException("Missing D3D11 annotation interface");
            }
            _patch.Patch(AccessTools.Method(compiler,"ExecuteRenderGraphPass"),
                prefix:new HarmonyMethod(typeof(GpuPassSurvey),nameof(Before)),
                postfix:new HarmonyMethod(typeof(GpuPassSurvey),nameof(After)));
            _current=this;
            RenderPipelineManager.beginCameraRendering+=Begin;
        }
        catch { free_timers(); throw; }
    }

    internal void Arm()
    {
        _start=Time.frameCount+1;
        _armed=true;
    }

    private void Begin(ScriptableRenderContext _, Camera camera)
    {
        _camera=null;
        if (!_armed) return;
        var frame=Time.frameCount;
        if (camera==_main)
        {
            if (_frame!=frame)
            {
                if (_annotation!=IntPtr.Zero) _frame=frame;
                else if (_cadence)
                {
                    if (_marks != 2*(frame-_start) || _marks >= 2*Block*_frames.Length)
                        throw new InvalidOperationException("Incomplete GPU cadence frame");
                    _frame=frame;
                    if (_marks%(2*Block)==0) _frames[++_slot]=frame;
                }
                else
                {
                    int n = frame - _start;
                    if (_focus)
                    {
                        // Two seconds at 120 Hz, alternate frames to fit 128 query sets.
                        if (!_insideWindow || n % 2 != 0) return;
                    }
                    else if (_worldCosts ? n % 30 > 2 || n / 30 >= 42 : n % _passStride != 0) return;
                    if (_slot+1>=_names.Length) return;
                    _frames[++_slot]=_frame=frame;
                }
                _eye=0;
            }
            else _eye++;
            _opaque=true;
            _camera="world";
        }
        else if (_frame==frame && camera==VrCamera.CockpitPostProcessingPatch.MergedCockpit)
            _camera="cockpit";
    }

    private static void Before(ref InternalRenderGraphContext __0, object __2, out bool __state)
    {
        var t=_current;
        __state=t!=null && t._camera!=null && t._frame==Time.frameCount;
        if (!__state || t==null) return;
        if (t._annotation!=IntPtr.Zero)
        {
            string pass=PassName(__2);
            if (pass=="DrawSkyboxPass") t._opaque=false;
            string label=$"NOVR {t._eye} {t._camera} {pass}";
            if (pass=="DrawObjectsPass" && t._camera=="world") label+=t._opaque ? " opaque" : " late";
            if (!t._labels.TryGetValue(label,out int id))
            {
                id=t._labels.Count+1;
                if (id>=256) throw new InvalidOperationException("Out of trace labels");
                annotation_name(id,label);
                t._labels.Add(label,id);
            }
            Cmd(__0).IssuePluginEvent(t._annotation,id);
            return;
        }
        if (t._cadence)
        {
            if ((t._marks&1)==0 && t._eye==0 && t._camera=="world")
                Cmd(__0).IssuePluginEvent(t._callback,(t._slot<<8)+t._marks++%(2*Block));
            __state=t._eye==1 && t._camera=="cockpit" && PassName(__2)=="FinalBlitPass";
            return;
        }
        var names=t._names[t._slot];
        if (names.Count>=80) throw new InvalidOperationException("Too many render passes for query storage");
        var cmd=Cmd(__0);
        t._measuring=(t._coverage || t._worldCosts) && t._camera=="world" && t._opaque && PassName(__2)=="DrawObjectsPass";
        if (t._measuring)
        {
            t._opaque=false;
            cmd.IssuePluginEvent(t._callback,(t._slot<<8)+200+2*t._eye);
        }
        cmd.IssuePluginEvent(t._callback,(t._slot<<8)+2*names.Count);
        if (t._measuring)
        {
            switch (t.Region(t._slot,t._eye))
            {
                case "pixel": cmd.EnableScissorRect(new Rect(1518,1518,1,1)); break;
                case "left": cmd.EnableScissorRect(new Rect(0,0,1518,3036)); break;
                case "right": cmd.EnableScissorRect(new Rect(1518,0,1518,3036)); break;
            }
        }
        names.Add($"{t._eye},{t._camera},{PassName(__2).Replace(',', '_')}");
    }

    private static void After(ref InternalRenderGraphContext __0, bool __state)
    {
        if (!__state) return;
        var t=_current!;
        if (t._annotation!=IntPtr.Zero)
        {
            Cmd(__0).IssuePluginEvent(t._annotation,0);
            return;
        }
        if (t._cadence)
        {
            var buffer=Cmd(__0);
            buffer.IssuePluginEvent(t._callback,(t._slot<<8)+t._marks++%(2*Block));
            if (t._marks%(2*Block)==0) buffer.IssuePluginEvent(t._callback,(t._slot<<8)+255);
            t._camera=null;
            return;
        }
        var names=t._names[t._slot];
        var cmd=Cmd(__0);
        cmd.IssuePluginEvent(t._callback,(t._slot<<8)+2*names.Count-1);
        if (t._measuring)
        {
            cmd.IssuePluginEvent(t._callback,(t._slot<<8)+201+2*t._eye);
            if (t.Region(t._slot,t._eye)!="full") cmd.DisableScissorRect();
            t._measuring=false;
        }
        if (names[names.Count-1]=="1,cockpit,FinalBlitPass")
        {
            cmd.IssuePluginEvent(t._callback,(t._slot<<8)+255);
            t._camera=null;
        }
    }

    private void Drain()
    {
        if (_closed) return;
        _armed=false;
        _camera=null;
        // Fence before collecting nonblocking queries, then again before
        // accessing results or releasing the native objects.
        using var buffer=new CommandBuffer();
        var pixel=RenderTexture.GetTemporary(4,4,0,RenderTextureFormat.ARGB32);
        try
        {
            void Fence()
            {
                buffer.SetRenderTarget(pixel);
                buffer.ClearRenderTarget(false,true,Color.black);
                Graphics.ExecuteCommandBuffer(buffer);
                buffer.Clear();
                var req=AsyncGPUReadback.Request(pixel);
                req.WaitForCompletion();
                if (req.hasError) throw new InvalidOperationException("Timestamp fence failed");
            }
            if (_cadence && _marks%(2*Block)!=0) buffer.IssuePluginEvent(_callback,(_slot<<8)+255);
            Fence();
            buffer.IssuePluginEvent(_callback,0x10000);
            Fence();
            _closed=true;
        }
        finally { RenderTexture.ReleaseTemporary(pixel); }
    }

    internal bool Save(string directory)
    {
        Drain();
        if (_annotation!=IntPtr.Zero) return _labels.Count>0;
        if (_cadence)
        {
            using var file=File.CreateText(Path.Combine(directory,"gpu-cadence.csv"));
            file.WriteLine("frame,block,start_us,end_us");
            var stamp=new double[160];
            if (_marks<200 || (_marks&1)!=0) return false;
            for (int i=0;i<=_slot;i++)
            {
                int count=read_timers(i,stamp);
                if (count!=Math.Min(2*Block,_marks-2*Block*i)) return false;
                for (int j=0;j<count;j+=2)
                    file.WriteLine(FormattableString.Invariant($"{_frames[i]+j/2},{i},{stamp[j]:F3},{stamp[j+1]:F3}"));
            }
            return true;
        }
        using var log=File.CreateText(Path.Combine(directory,"gpu-passes.csv"));
        log.WriteLine("frame,eye,camera,pass,start_us,end_us");
        using var stats=(_coverage || _worldCosts) ? File.CreateText(Path.Combine(directory,"gpu-coverage.csv")) : null;
        stats?.WriteLine("frame,eye,region,primitives,vs,clip_in,clip_out,ps,us");
        var counts=new ulong[5];
        var times=new double[160];
        int valid=0;
        for (int i=0;i<=_slot;i++)
        {
            var n=read_timers(i,times);
            var names=_names[i];
            if (n!=2*names.Count || n==0 || names[names.Count-1]!="1,cockpit,FinalBlitPass")
            {
                log.WriteLine($"# invalid {_frames[i]} {n}/{2*names.Count} {string.Join("|",names)}");
                continue;
            }
            if (stats!=null)
            {
                for (int eye=0;eye<2;eye++)
                {
                    int j=names.IndexOf($"{eye},world,DrawObjectsPass");
                    if (j<0 || read_pipeline(i,eye,counts)!=1 || counts[0]==0 || counts[1]==0) return false;
                    stats.WriteLine(FormattableString.Invariant($"{_frames[i]},{eye},{Region(i,eye)},{string.Join(",",counts)},{times[2*j+1]-times[2*j]:F3}"));
                }
            }
            valid++;
            for (int j=0;j<names.Count;j++)
                log.WriteLine(FormattableString.Invariant($"{_frames[i]},{names[j]},{times[2*j]:F3},{times[2*j+1]:F3}"));
        }
        return valid>=50 && valid>=.95*(_slot+1);
    }

    public void Dispose()
    {
        RenderPipelineManager.beginCameraRendering-=Begin;
        _current=null;
        _patch.UnpatchSelf();
        Drain();
        free_timers();
    }
}

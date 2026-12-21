using System;
using UnityEngine;

namespace NOVR.Diagnostics;

// FrameTimingManager can lag presentation by several frames. Aggregate its
// available samples independently instead of attributing them to a camera.
internal sealed class FrameProfile
{
    private readonly FrameTiming[] _latest = new FrameTiming[8];
    private readonly double[] _intervals = new double[16384];
    private readonly double[]? _gpuTimes;
    private int _gpuCount, _gpuOverBudget;
    private int _count;
    private double _elapsed;
    private ulong _stamp, _gpuStamp;
    private int _overBudget;
    private int _gc = GC.CollectionCount(0);
    private Metric _main, _render, _wait, _gpu;

    internal FrameProfile(bool gpuTails = false)
    {
        // Delayed results can arrive in a batch at the start of a window.
        if (gpuTails) _gpuTimes = new double[_intervals.Length + _latest.Length];
    }

    private struct Metric
    {
        private double _total;
        private int _count;

        internal void Add(double ms)
        {
            if (ms <= 0 || double.IsNaN(ms) || double.IsInfinity(ms)) return;
            _total += ms;
            _count++;
        }

        internal string Format(int frames) => _count < frames * .9
            ? $"insufficient coverage ({_count}/{frames})"
            : $"{_total / _count:F2}ms(n={_count})";
    }

    internal bool Record(double ms)
    {
        _intervals[_count++] = ms;
        _elapsed += ms;
        if (ms > 1000.0 / 90) _overBudget++;
        FrameTimingManager.CaptureFrameTimings();
        // GPU completion can arrive after CPU data for the same frame.
        var available = FrameTimingManager.GetLatestTimings((uint)_latest.Length, _latest);
        if (_count == 1 && available > 0)
        {
            _gpuStamp = _latest[0].frameStartTimestamp;
            for (var i = 1; i < available; i++)
                _gpuStamp = Math.Max(_gpuStamp, _latest[i].frameStartTimestamp);
        }
        var lastGpu = _gpuStamp;
        for (var i = 0; i < available; i++)
        {
            ref var timing = ref _latest[i];
            if (timing.frameStartTimestamp > _stamp)
            {
                _stamp = timing.frameStartTimestamp;
                _main.Add(timing.cpuMainThreadFrameTime);
                _render.Add(timing.cpuRenderThreadFrameTime);
                _wait.Add(timing.cpuMainThreadPresentWaitTime);
            }
            if (timing.frameStartTimestamp > lastGpu && timing.gpuFrameTime > 0 &&
                !double.IsInfinity(timing.gpuFrameTime))
            {
                _gpuStamp = Math.Max(_gpuStamp, timing.frameStartTimestamp);
                _gpu.Add(timing.gpuFrameTime);
                if (_gpuTimes != null && _gpuCount < _gpuTimes.Length)
                {
                    _gpuTimes[_gpuCount++] = timing.gpuFrameTime;
                    if (timing.gpuFrameTime > 1000.0 / 90) _gpuOverBudget++;
                }
            }
        }
        return _elapsed >= 12000 || _count == _intervals.Length;
    }

    // Call before Report sorts the samples and resets the window.
    internal void WriteIntervals(string path)
    {
        using var writer = System.IO.File.CreateText(path);
        writer.WriteLine("interval_ms");
        for (int i=0;i<_count;i++)
            writer.WriteLine(_intervals[i].ToString("R",System.Globalization.CultureInfo.InvariantCulture));
    }

    internal string Report()
    {
        Array.Sort(_intervals, 0, _count);
        double Percentile(double p) => _intervals[(int)Math.Ceiling(_count * p) - 1];
        var gc = GC.CollectionCount(0);
        var result = $"{_count} frames, {_count * 1000 / _elapsed:F1} FPS, " +
            $"p50 {Percentile(.50):F2} p95 {Percentile(.95):F2} p99 {Percentile(.99):F2} ms, " +
            $"{100.0 * _overBudget / _count:F1}% over 90Hz budget, GC0 {gc - _gc}, " +
            $"mean positive samples main {_main.Format(_count)}, render {_render.Format(_count)}, " +
            $"present wait {_wait.Format(_count)}, GPU {_gpu.Format(_count)}";
        if (_gpuTimes != null && _gpuCount >= _count * .9)
        {
            Array.Sort(_gpuTimes, 0, _gpuCount);
            double GpuPercentile(double p) => _gpuTimes[(int)Math.Ceiling(_gpuCount * p) - 1];
            result += $", GPU p50 {GpuPercentile(.5):F2} p95 {GpuPercentile(.95):F2} " +
                      $"p99 {GpuPercentile(.99):F2} ms, {100.0 * _gpuOverBudget / _gpuCount:F1}% GPU samples over 90Hz budget";
        }
        _gpuCount = _gpuOverBudget = 0;
        _gc = gc;
        _overBudget = 0;
        _count = 0;
        _elapsed = 0;
        _main = _render = _wait = _gpu = default;
        return result;
    }
}

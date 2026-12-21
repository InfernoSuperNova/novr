using NOVR.VrCamera;
using UnityEngine;
using UnityEngine.Rendering.Universal;

namespace NOVR.Diagnostics;

// Begin at the first camera list of a frame and close before the next list.
// This keeps the pass totals aligned with the previous frame's unscaledDeltaTime.
// GPU results are delayed, so only group CPU-side intervals by camera direction.
internal sealed class CockpitFrameProfile
{
    private readonly FrameProfile _timing = new(gpuTails: true);
    private int _merged, _empty, _cropped, _shared, _checked, _skipped, _copies, _primed;
    private int _left, _right, _width, _height;
    private bool _resized;
    private int _poseFrame = -1;
    private float _forwardY;
    private Bucket _down, _level, _up;

    private struct Bucket
    {
        private int _count, _slow;
        private double _total;

        internal void Add(double ms)
        {
            _count++;
            _total += ms;
            if (ms > 1000.0 / 90) _slow++;
        }

        public override string ToString() => _count == 0 ? "none" :
            $"{_total / _count:F2}ms ({_slow}/{_count} over budget)";
    }

    internal CockpitFrameProfile() => Begin();

    private void Begin()
    {
        _merged = CockpitPostProcessingPatch.MergedStacks;
        _empty = EmptyDecalPatch.Empty;
        _cropped = CloudViewportPatch.CroppedViews;
        _shared = CloudReconstruction.TotalSharedViews;
        _checked = ClearAirOcclusionPatch.CheckedViews;
        _skipped = ClearAirOcclusionPatch.SkippedViews;
        _copies = ClearAirOcclusionPatch.CopyRequests;
        _primed = TerrainDepth.Views;
        _left = _right = _width = _height = 0;
        _resized = false;
        _poseFrame = -1;
        _down = _level = _up = default;
    }

    internal void Observe(UniversalCameraData view)
    {
        if (view.xr.multipassId == 0)
        {
            _left++;
            _poseFrame = Time.frameCount;
            // In a rigid world-to-view transform, row two points backwards.
            _forwardY = -view.GetViewMatrix().m21;
        }
        else if (view.xr.multipassId == 1) _right++;
        var desc = view.cameraTargetDescriptor;
        if (_width != 0 && (_width != desc.width || _height != desc.height)) _resized = true;
        _width = desc.width;
        _height = desc.height;
    }

    internal void FinishFrame(int frame, double ms)
    {
        if (_poseFrame == frame)
        {
            if (_forwardY < -.5f) _down.Add(ms);
            else if (_forwardY > .5f) _up.Add(ms);
            else _level.Add(ms);
        }
        if (!_timing.Record(ms)) return;
        Debug.Log($"[NOVR.Perf] {_timing.Report()}, D3D11 cockpit L/R={_left}/{_right}, " +
            $"last eye={_width}x{_height}, resized={_resized}, merged={CockpitPostProcessingPatch.MergedStacks - _merged}, " +
            $"empty decals={EmptyDecalPatch.Empty - _empty}, cloud crops={CloudViewportPatch.CroppedViews - _cropped}, " +
            $"shared sky={CloudReconstruction.TotalSharedViews - _shared}, " +
            $"AO skipped/checked={ClearAirOcclusionPatch.SkippedViews - _skipped}/{ClearAirOcclusionPatch.CheckedViews - _checked}, " +
            $"world depth copies={ClearAirOcclusionPatch.CopyRequests - _copies}, terrain depth={TerrainDepth.Views - _primed}, " +
            $"interval down={_down}, level={_level}, up={_up}");
        Begin();
    }
}

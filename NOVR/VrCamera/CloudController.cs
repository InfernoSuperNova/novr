using System;
using System.IO;
using System.Runtime.InteropServices;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace NOVR.VrCamera;

// Allocate only after observing two complete and equally sized eye pairs.
// All setup and teardown occurs outside URP's render graph.
internal sealed class CloudController : MonoBehaviour
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibraryW(string path);

    private static IntPtr _module;
    private static int _frame = -1, _mask;
    private static RenderTextureDescriptor _descriptor;
    private static int _rejectedPairs;
    private static bool _reportedFallback;
    private static Camera? _camera;
    private CloudReconstruction? _renderer;
    private Vector2Int _size;
    private Camera? _owner;
    private bool _failed;
    private int _stable, _inactive;
    internal static int Starts { get; private set; }
    internal static int Stops { get; private set; }

    internal void SelectForComparison(bool active)
    {
        if (_renderer == null) throw new InvalidOperationException("Missing cloud renderer");
        _compareStock = !active;
        if (active) _renderer.Select(true);
        else _renderer.Apply(false);
    }

    private bool _compareStock;

    private void LateUpdate()
    {
        if (!MonoCloudTrial.Requested) MonoCloudTrial.Release();
        if (ModConfiguration.Instance?.ReconstructClouds.Value != true)
        {
            Stop();
            _failed = false;
            _stable = 0;
            return;
        }
        if (_failed) return;
        try
        {
            if (_frame != Time.frameCount-1 || _mask != 3 || !_camera ||
                CameraStateManager.cameraMode != CameraMode.cockpit)
            {
                _stable = 0;
                if (_renderer != null)
                {
                    _renderer.Apply(false);
                    if (++_inactive >= 90) Stop();
                }
                return;
            }
            _inactive = 0;
            if (_renderer != null && CloudReconstruction.Failure != null)
                throw new InvalidOperationException(CloudReconstruction.Failure);
            var size = new Vector2Int(_descriptor.width, _descriptor.height);
            if (_size != size || _owner != _camera || (_renderer != null &&
                (!CloudReconstruction.TexturesReady ||
                 CloudReconstruction.FullGrid == ModConfiguration.Instance.SparseCloudSamples.Value)))
            {
                Stop();
                _size = size;
                _owner = _camera;
                _stable = 0;
            }
            if (_renderer != null)
            {
                if (!_compareStock && !CloudReconstruction.Enabled) _renderer.Select(true);
                return;
            }
            if (++_stable < 2) return;
            if (!SystemInfo.supportsComputeShaders || !SystemInfo.supportsAsyncGPUReadback ||
                !SystemInfo.SupportsRandomWriteOnRenderTextureFormat(RenderTextureFormat.ARGBHalf) ||
                !SystemInfo.SupportsRandomWriteOnRenderTextureFormat(RenderTextureFormat.RFloat))
                throw new NotSupportedException("Unsupported compute or texture format");
            if (_module == IntPtr.Zero)
            {
                var file = Path.Combine(Path.GetDirectoryName(NOVRPlugin.PluginFile)!, "CloudReplay.dll");
                if (!File.Exists(file)) throw new FileNotFoundException("Missing " + file);
                _module = LoadLibraryW(Path.GetFullPath(file));
                if (_module == IntPtr.Zero) throw new DllNotFoundException($"CloudReplay load failed ({Marshal.GetLastWin32Error()})");
            }
            _renderer = new CloudReconstruction(null, _descriptor);
            _renderer.Select(true);
            Starts++;
            Debug.Log($"[NOVR.Cloud] Enabled {_size.x}x{_size.y} staged stereo");
        }
        catch (Exception ex)
        {
            _failed = true;
            Stop();
            Debug.LogWarning($"[NOVR.Cloud] Using stock clouds. {ex}");
        }
    }

    private void OnDisable()
    {
        MonoCloudTrial.Release();
        Stop();
    }

    private void Stop()
    {
        if (_renderer == null) return;
        _renderer.Dispose();
        _renderer = null;
        Stops++;
    }

    // Copy just the active quarter-width cloud grid from a wider mirror allocation.
    // Keep a negative control for the matched 1440p mirror benchmark.
    private static readonly bool AllowPaddedMirror = Environment.GetEnvironmentVariable("NOVR_TEST_CLOUD_MIRROR") != "0";

    internal static bool SupportsPaddedGrid(int eyeSize) => eyeSize is 2160 or 2480;

    internal static bool AcceptsAllocation(int width, int height, bool fullGrid) =>
        RTHandles.maxHeight == height && (RTHandles.maxWidth == width ||
            AllowPaddedMirror && fullGrid && width == height && SupportsPaddedGrid(width) && RTHandles.maxWidth == 2560);

    internal static bool Accepts(UniversalCameraData view)
    {
        var d = view.cameraTargetDescriptor;
        // Keep sparse reconstruction restricted to the original two sizes.
        bool fullGrid = ModConfiguration.Instance?.SparseCloudSamples.Value == false;
        bool supported = d.width is 2160 or 3036 || fullGrid && SupportsPaddedGrid(d.width);
        return d.width == d.height && supported &&
            d.dimension == TextureDimension.Tex2D && d.volumeDepth == 1 &&
            AcceptsAllocation(d.width, d.height, fullGrid) &&
            view.xr.multipassId is 0 or 1 && view.camera.rect == new Rect(0,0,1,1) &&
            ScalableBufferManager.widthScaleFactor == 1f && ScalableBufferManager.heightScaleFactor == 1f;
    }

    internal static void Observe(UniversalCameraData view)
    {
        if (_frame != Time.frameCount)
        {
            _frame = Time.frameCount;
            _mask = 0;
            _descriptor = view.cameraTargetDescriptor;
            _camera = view.camera;
        }
        bool accepted = Accepts(view);
        if (view.xr.multipassId == 0)
        {
            if (accepted)
            {
                _rejectedPairs = 0;
                _reportedFallback = false;
            }
            else if (!_reportedFallback && ++_rejectedPairs >= 30)
            {
                _reportedFallback = true;
                Debug.Log($"[NOVR.Cloud] Stock fallback for eye {_descriptor.width}x{_descriptor.height}, " +
                    $"RT max {RTHandles.maxWidth}x{RTHandles.maxHeight}, mirror {Screen.width}x{Screen.height}, " +
                    $"{_descriptor.dimension} slices={_descriptor.volumeDepth}, rect={view.camera.rect}, " +
                    $"dynamic scale={ScalableBufferManager.widthScaleFactor}x{ScalableBufferManager.heightScaleFactor}");
            }
        }
        if (!accepted || _camera != view.camera || view.cameraTargetDescriptor.width != _descriptor.width ||
            (_mask == 0 ? view.xr.multipassId != 0 : _mask != 1 || view.xr.multipassId != 1))
        {
            _mask = -1;
            return;
        }
        _mask |= 1 << view.xr.multipassId;
    }
}

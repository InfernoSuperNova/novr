using System;
using System.Collections.Generic;
using HarmonyLib;
using NOVR.VrCamera;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UnityEngine.Rendering.Universal.Internal;

namespace NOVR.Diagnostics;

// Run only after the timed flight in the isolated player. Changes to depth
// also change subsequent sky/transparent work, so these are net costs.
internal sealed class GeometrySurvey : IDisposable
{
    private static readonly Type Payload = AccessTools.Inner(typeof(DrawObjectsPass), "PassData");
    private static readonly AccessTools.FieldRef<object, UniversalCameraData> CameraData =
        AccessTools.FieldRefAccess<object, UniversalCameraData>(AccessTools.Field(Payload, "cameraData"));
    private static readonly AccessTools.FieldRef<object, bool> Opaque =
        AccessTools.FieldRefAccess<object, bool>(AccessTools.Field(Payload, "isOpaque"));
    private readonly Harmony _patch = new("novr.diagnostics.geometry");
    private static int _omit = -1;
    private static int _scissorMask;
    private static int _scissored;
    private static readonly int[] Calls = new int[4];
    private static SortingCriteria _worldSort, _cockpitSort;

    internal GeometrySurvey(Camera main, List<(string, Action<bool>)> tests, bool raster)
    {
        _patch.Patch(AccessTools.Method(typeof(DrawObjectsPass), "ExecutePass"),
            prefix: new HarmonyMethod(typeof(GeometrySurvey), nameof(Draw)),
            postfix: new HarmonyMethod(typeof(GeometrySurvey), nameof(Restore)));
        if (raster)
        {
            // One pixel retains the draw and vertex work. Compare also against
            // omitted draws to estimate residual cost with nearly no fragments.
            tests.Add(("world 1px", restore => _scissorMask = restore ? 0 : 3));
            tests.Add(("cockpit 1px", restore => _scissorMask = restore ? 0 : 12));
            tests.Add(("both 1px", restore => _scissorMask = restore ? 0 : 15));
            tests.Add(("omit both", restore => _omit = restore ? -1 : 4));
            tests.Add(tests[0]);
            for (int i = 4; i >= 1; i--) tests.Add(tests[i]);
            return;
        }
        foreach (var label in new[] { "world opaque", "world transparent", "cockpit opaque", "cockpit transparent" })
        {
            int index = tests.Count - 1;
            tests.Add(("without " + label, restore => _omit = restore ? -1 : index));
        }
        var initial = main.opaqueSortMode;
        var alternate = initial == OpaqueSortMode.NoDistanceSort ||
            initial == OpaqueSortMode.Default && SystemInfo.hasHiddenSurfaceRemovalOnGPU
            ? OpaqueSortMode.FrontToBack : OpaqueSortMode.NoDistanceSort;
        tests.Add((alternate.ToString(), restore => main.opaqueSortMode = restore ? initial : alternate));
        tests.Add(tests[0]);
        for (int i = 5; i >= 1; i--) tests.Add(tests[i]);
    }

    private static bool Draw(RasterCommandBuffer __0, object __1, out bool __state)
    {
        __state = false;
        var data = CameraData(__1);
        if (!data.xr.enabled) return true;
        int index;
        if (data.camera == APIBus.MainCamera)
        {
            index = 0;
            _worldSort = data.defaultOpaqueSortFlags;
        }
        else if (data.camera == CockpitPostProcessingPatch.MergedCockpit)
        {
            index = 2;
            _cockpitSort = data.defaultOpaqueSortFlags;
        }
        else return true;
        if (!Opaque(__1)) index++;
        Calls[index]++;
        if ((_scissorMask & (1 << index)) != 0)
        {
            __0.EnableScissorRect(new Rect(0, 0, 1, 1));
            _scissored++;
            __state = true;
        }
        return index != _omit && _omit != 4;
    }

    private static void Restore(RasterCommandBuffer __0, bool __state)
    {
        if (__state) __0.DisableScissorRect();
    }

    internal void Reset()
    {
        Array.Clear(Calls, 0, Calls.Length);
        _scissored = 0;
    }
    internal string Summary => $"scissored={_scissored} calls={string.Join("/", Calls)} sort={(int)_worldSort}/{(int)_cockpitSort}";
    internal bool Complete(int frames) => Array.TrueForAll(Calls, n => n == 2 * frames)
        && _scissored == frames * (_scissorMask == 0 ? 0 : _scissorMask == 15 ? 8 : 4);

    public void Dispose()
    {
        _patch.UnpatchSelf();
        _omit = -1;
        _scissorMask = 0;
    }
}

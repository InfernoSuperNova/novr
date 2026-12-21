using System;
using System.Reflection;
using HarmonyLib;
using NOVR.VrCamera;
using NOVR.VrUi;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UnityEngine.Rendering.Universal.Internal;

namespace NOVR.Diagnostics;

// Only the isolated frozen player runs these patches. Omit consumers before
// producers, retaining graph attachments, clears and render-pass boundaries.
internal sealed class PostCostSurvey : IDisposable
{
    private readonly Harmony _patch = new("novr.diagnostics.post-cost");
    private static bool _cockpit, _afterBloom;
    private static readonly int[] Calls = new int[4];
    internal static int Omit;

    internal PostCostSurvey()
    {
        try
        {
            var post = AccessTools.TypeByName("UnityEngine.Rendering.Universal.PostProcessPassRenderGraph");
            Hook(post, "BloomPassData", nameof(Bloom));
            Hook(post, "UberPostPassData", nameof(Post));
            Hook(AccessTools.Inner(typeof(HudLayerRendering), "HudLayersPass"), "PassData", nameof(Hud));
            _patch.Patch(AccessTools.Method(typeof(FinalBlitPass), "ExecutePass"),
                prefix: new HarmonyMethod(typeof(PostCostSurvey), nameof(Final)));
            RenderPipelineManager.beginCameraRendering += Begin;
            RenderPipelineManager.endCameraRendering += End;
        }
        catch { Dispose(); throw; }
    }

    private void Hook(Type owner, string data, string probe)
    {
        var payload = AccessTools.Inner(owner, data);
        int count = 0;
        foreach (var type in owner.GetNestedTypes(BindingFlags.NonPublic | BindingFlags.Public))
        foreach (var method in AccessTools.GetDeclaredMethods(type))
        {
            var args = method.GetParameters();
            if (!method.Name.Contains("b__") || args.Length != 2 || args[0].ParameterType != payload) continue;
            _patch.Patch(method, prefix: new HarmonyMethod(typeof(PostCostSurvey), probe));
            count++;
        }
        if (count == 0) throw new MissingMethodException(owner.FullName, data);
    }

    private static void Begin(ScriptableRenderContext context, Camera camera)
    {
        _cockpit = camera == CockpitPostProcessingPatch.MergedCockpit;
        _afterBloom = false;
    }

    private static void End(ScriptableRenderContext context, Camera camera) => _cockpit = false;

    private static bool Final() => !_cockpit || Allow(1);
    private static bool Hud() => !_cockpit || !_afterBloom || Allow(2);
    private static bool Post() => !_cockpit || Allow(3);
    private static bool Bloom()
    {
        if (!_cockpit) return true;
        _afterBloom = true;
        return Allow(4);
    }

    private static bool Allow(int step)
    {
        Calls[step - 1]++;
        return Omit < step;
    }

    internal void Reset() => Array.Clear(Calls, 0, Calls.Length);
    internal string Counts => string.Join("/", Calls);
    internal bool Complete(int frames) => Array.TrueForAll(Calls, n => n == 2 * frames);

    public void Dispose()
    {
        RenderPipelineManager.beginCameraRendering -= Begin;
        RenderPipelineManager.endCameraRendering -= End;
        _patch.UnpatchSelf();
        Omit = 0;
    }
}

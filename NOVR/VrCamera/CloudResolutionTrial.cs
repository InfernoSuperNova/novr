using System.Collections.Generic;
using System.Reflection.Emit;
using HarmonyLib;
using NuclearOption.Effects.VolumetricClouds;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

using NOVR.Diagnostics;

namespace NOVR.VrCamera;

// Change only the scale consumed by the temporary cloud texture descriptor.
// The game derives both raymarch and reconstruction uniforms from its RTHandle.
// Never change the shared quality preset or the separate extinction volume.
internal static class CloudResolutionTrial
{
    internal static bool Compact;
    private static readonly bool TestSkyAngle =
        System.Environment.GetEnvironmentVariable("NOVR_TEST_SKY_ANGLE") == "1";
    private static bool _down;
    private static int _decisionFrame = -1, _stockEyes;
    internal static bool StockPair => _decisionFrame == Time.frameCount && _stockEyes == 3;

    // Full-grid sharing has no temporal dependencies. Decide once for both
    // eyes before scheduling any mask/copy commands. Unity view Z points back.
    private static bool UseStockPair(UniversalCameraData view)
    {
        if (!TestSkyAngle || !CloudReconstruction.Runtime || !CloudReconstruction.FullGrid) return false;
        if (view.xr.multipassId == 0)
        {
            float forwardY = -view.GetViewMatrix().m21;
            _down = forwardY < (_down && _decisionFrame == Time.frameCount - 1 ? -.30f : -.45f);
            _decisionFrame = Time.frameCount;
            _stockEyes = _down ? 1 : 0;
        }
        else if (_decisionFrame == Time.frameCount && _stockEyes == 1) _stockEyes = 3;
        return _decisionFrame == Time.frameCount && _down;
    }

    internal static void Install(Harmony patch)
    {
        var pass = AccessTools.Inner(typeof(VolumetricCloudFeature), "CloudPass");
        patch.Patch(AccessTools.Method(pass, "RecordRenderGraph"),
            transpiler: new HarmonyMethod(typeof(CloudResolutionTrial), nameof(Transpiler)));
    }

    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var code = new List<CodeInstruction>(instructions);
        var field = AccessTools.Field(typeof(VolumetricCloudQualitySettings), "renderScale");
        if (field?.FieldType != typeof(float)) return code;
        int index = code.FindIndex(i => i.LoadsField(field));
        // Build 27560655 also reads renderScale for the fog eligibility test.
        // Only patch the value multiplied by Vector2.one for the cloud target.
        if (index < 0 || index + 1 >= code.Count || !code[index + 1].Calls(
            AccessTools.Method(typeof(Vector2), "op_Multiply", new[] { typeof(Vector2), typeof(float) }))) return code;
        code.Insert(index + 1, new CodeInstruction(OpCodes.Ldarg_2));
        code.Insert(index + 2, new CodeInstruction(OpCodes.Call,
            AccessTools.Method(typeof(CloudResolutionTrial), nameof(Scale))));
        return code;
    }

    private static float Scale(float original, ContextContainer context)
    {
        if (original != .25f || !Compact ||
            CameraStateManager.cameraMode != CameraMode.cockpit ||
            SystemInfo.graphicsDeviceType != GraphicsDeviceType.Direct3D11) return original;
        var view = context.Get<UniversalCameraData>();
        var desc = view.cameraTargetDescriptor;
        if (!view.xr.enabled || view.xr.singlePassEnabled || view.camera != APIBus.MainCamera ||
            view.camera.targetTexture != null || view.camera.rect != new Rect(0, 0, 1, 1) ||
            ScalableBufferManager.widthScaleFactor != 1f || ScalableBufferManager.heightScaleFactor != 1f)
            return original;
        if (CloudReconstruction.Enabled)
        {
            if (CloudReconstruction.Runtime && (!CloudController.Accepts(view) || !CloudReconstruction.TexturesReady ||
                CloudReconstruction.Failure != null)) return original;
            if (!CloudReconstruction.Fits(desc.width,desc.height)) return original;
#if NOVR_DEVELOPER_TOOLS
            if (HudRenderTest.OmitRebuild) return .125f;
#endif
            if (UseStockPair(view)) return original;
            CloudReconstruction.BeginView(view);
            CloudReconstruction.Packed = true;
            if (CloudReconstruction.FullGrid) return original;
            // Round a half texel up even when RTHandle rounds ties to even.
            return CloudReconstruction.Adaptive ? .062501f : .125001f;
        }
        return Mathf.Min(desc.width,desc.height) < 3000 ? original : .20f;
    }
}

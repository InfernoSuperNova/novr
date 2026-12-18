using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.XR;

namespace NOVR.VrCamera;

/// <summary>
/// Nuclear Option 0.35 is built as a flatscreen Unity 6.3 player without XR enabled, so Unity
/// strips all compiled shader variants from <c>Hidden/Universal Render Pipeline/XR/XRMirrorView</c>
/// (leaving an empty 0-subprogram blob). When <c>XRMirrorView.RenderMirrorView</c> runs its shader
/// path on OpenXR, the stripped shader renders nothing to the desktop window, leaving the monitor
/// frozen on the previous ScreenSpaceOverlay frame (e.g. LoadingScreen).
/// This prefix blits the XR eye texture(s) to the desktop backbuffer using URP's compiled
/// <see cref="Blitter"/> (<c>CoreBlit</c>) shader instead.
/// </summary>
[HarmonyPatch]
internal static class XRMirrorViewPatch
{
    private const string StrippedMirrorShaderName = "Hidden/Universal Render Pipeline/XR/XRMirrorView";
    private static readonly ProfilingSampler MirrorProfilerSampler = new("NOVR XR Mirror View (CoreBlit)");
    private static readonly int BlitMipLevelId = Shader.PropertyToID("_BlitMipLevel");
    private static readonly int BlitTexArraySliceId = Shader.PropertyToID("_BlitTexArraySlice");

    private static Material? _cachedBlitMaterial;
    private static int _cachedBilinearPass = -1;
    private static Shader? _cachedCheckedShader;
    private static bool _cachedShaderNeedsFallback;
    private static bool _loggedFallback;

    [HarmonyTargetMethod]
    private static MethodBase? TargetMethod()
    {
        var mirrorViewType = typeof(XRPass).Assembly.GetType("UnityEngine.Experimental.Rendering.XRMirrorView");
        return mirrorViewType != null
            ? AccessTools.Method(
                mirrorViewType,
                "RenderMirrorView",
                new[] { typeof(CommandBuffer), typeof(Camera), typeof(Material), typeof(XRDisplaySubsystem) })
            : null;
    }

    [HarmonyPrefix]
    private static bool Prefix(CommandBuffer? cmd, Camera? camera, Material? mat, XRDisplaySubsystem? display)
    {
        if (!XRSettings.enabled ||
            cmd == null ||
            camera == null ||
            display == null ||
            !display.running)
        {
            return true;
        }

        if (!ShouldUseBlitterFallback(mat))
        {
            return true;
        }

        var preferredMirrorBlitMode = display.GetPreferredMirrorBlitMode();
        if (preferredMirrorBlitMode == XRMirrorViewBlitMode.None)
        {
            return false;
        }

        if (!display.GetMirrorViewBlitDesc(null, out var outDesc, preferredMirrorBlitMode) ||
            outDesc.nativeBlitAvailable ||
            outDesc.blitParamsCount <= 0)
        {
            return true;
        }

        var targetRt = camera.targetTexture;
        var targetWidth = targetRt != null ? targetRt.width : Screen.width;
        var targetHeight = targetRt != null ? targetRt.height : Screen.height;
        if (targetWidth <= 0 || targetHeight <= 0)
        {
            return true;
        }

        outDesc.GetBlitParameter(0, out var firstParam);
        if (firstParam.srcTex == null)
        {
            return true;
        }

        var firstBlitMat = GetBlitMaterial(firstParam.srcTex.dimension);
        if (firstBlitMat == null)
        {
            return true;
        }

        var destTarget = targetRt != null
            ? new RenderTargetIdentifier(targetRt)
            : new RenderTargetIdentifier(BuiltinRenderTextureType.CameraTarget);

        var renderingToBackBuffer = targetRt == null &&
                                    camera.cameraType != CameraType.SceneView &&
                                    camera.cameraType != CameraType.Preview;
        // Match Unity's XRMirrorView.RenderMirrorView polarity: flip only when
        // rendering into an offscreen targetTexture/SceneView/Preview, not the backbuffer.
        var flipY = !renderingToBackBuffer;

        using (new ProfilingScope(cmd, MirrorProfilerSampler))
        {
            cmd.SetRenderTarget(destTarget);

            if (outDesc.blitParamsCount > 1 || !IsFullRect(firstParam.destRect))
            {
                cmd.ClearRenderTarget(false, true, Color.black);
            }

            for (var i = 0; i < outDesc.blitParamsCount; i++)
            {
                outDesc.GetBlitParameter(i, out var blitParam);
                var srcTex = blitParam.srcTex;
                if (srcTex == null) continue;

                var blitMat = i == 0 ? firstBlitMat : GetBlitMaterial(srcTex.dimension);
                if (blitMat == null) continue;

                var destRect = blitParam.destRect;
                var viewport = new Rect(
                    destRect.x * targetWidth,
                    destRect.y * targetHeight,
                    destRect.width * targetWidth,
                    destRect.height * targetHeight);
                if (viewport.width <= 0f || viewport.height <= 0f) continue;

                cmd.SetViewport(viewport);

                var srcRect = blitParam.srcRect;
                var scaleBias = flipY
                    ? new Vector4(srcRect.width, -srcRect.height, srcRect.x, srcRect.y + srcRect.height)
                    : new Vector4(srcRect.width, srcRect.height, srcRect.x, srcRect.y);

                cmd.SetGlobalFloat(BlitMipLevelId, 0f);
                if (srcTex.dimension == TextureDimension.Tex2DArray)
                {
                    cmd.SetGlobalInt(BlitTexArraySliceId, blitParam.srcTexArraySlice);
                }

                Blitter.BlitTexture(cmd, new RenderTargetIdentifier(srcTex), scaleBias, blitMat, GetBilinearPass(blitMat));
            }
        }

        if (!_loggedFallback)
        {
            _loggedFallback = true;
            Debug.Log(
                $"[NOVR] Using URP CoreBlit fallback for XR desktop mirror view " +
                $"(mode={preferredMirrorBlitMode}, params={outDesc.blitParamsCount}, srcDim={firstParam.srcTex.dimension}, flipY={flipY}).");
        }

        return false;
    }

    private static bool ShouldUseBlitterFallback(Material? mat)
    {
        if (mat == null)
        {
            return true;
        }

        var shader = mat.shader;
        if (shader == null)
        {
            return true;
        }

        if (ReferenceEquals(_cachedCheckedShader, shader))
        {
            return _cachedShaderNeedsFallback;
        }

        _cachedCheckedShader = shader;
        _cachedShaderNeedsFallback = !shader.isSupported ||
                                     string.Equals(shader.name, StrippedMirrorShaderName, StringComparison.Ordinal);
        return _cachedShaderNeedsFallback;
    }

    private static Material? GetBlitMaterial(TextureDimension dimension)
    {
        return Blitter.GetBlitMaterial(dimension, singleSlice: dimension == TextureDimension.Tex2DArray);
    }

    private static int GetBilinearPass(Material blitMat)
    {
        if (!ReferenceEquals(_cachedBlitMaterial, blitMat) || _cachedBilinearPass < 0)
        {
            _cachedBlitMaterial = blitMat;
            var pass = blitMat.FindPass("Bilinear");
            _cachedBilinearPass = pass >= 0 ? pass : 0;
        }

        return _cachedBilinearPass;
    }

    private static bool IsFullRect(Rect rect)
    {
        return rect.x <= 0.001f &&
               rect.y <= 0.001f &&
               rect.width >= 0.999f &&
               rect.height >= 0.999f;
    }
}

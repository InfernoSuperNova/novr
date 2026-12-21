using System.Collections.Generic;
using HarmonyLib;
using NuclearOption.Effects;
using UnityEngine;

namespace NOVR.VrCamera;

// DetailRenderer dispatches vegetation culling once in LateUpdate, before
// either eye renders. Preserve the game's camera target and depth planes.
[HarmonyPatch(typeof(ShaderGlobalManager), nameof(ShaderGlobalManager.SetCameraPlanes))]
internal static class StereoVegetationPatch
{
    private static readonly Vector4[] DetailPlanes = new Vector4[6];
    private static readonly List<Vector4> OriginalPlanes = new(6);
    internal static int AppliedFrames { get; private set; }

    private static void Postfix(Camera __0)
    {
        var camera = __0;
        if (ModConfiguration.Instance?.StereoVegetation.Value != true ||
            !camera || camera != APIBus.MainCamera || camera.targetTexture != null ||
            CameraStateManager.cameraMode != CameraMode.cockpit || !camera.stereoEnabled) return;

        var display = VrUi.HudLayerRendering.GetRunningDisplay();
        if (display == null || display.GetRenderPassCount() != 2) return;
        var head = camera.transform;
        var orientation = head.rotation;
        var center = head.position;
        var worldToHead = Quaternion.Inverse(orientation);
        float left = 0, right = 0, bottom = 0, top = 0, padding = 0;
        for (int eye = 0; eye < 2; eye++)
        {
            display.GetRenderPass(eye, out var pass);
            if (pass.GetRenderParameterCount() != 1) return;
            pass.GetRenderParameter(camera, 0, out var parameter);
            var viewToWorld = parameter.view.inverse;
            var projection = parameter.projection.inverse;
            padding = Mathf.Max(padding, Vector3.Distance(center, viewToWorld.GetColumn(3)));
            for (int j = 0; j < 4; j++)
            {
                var corner = projection.MultiplyPoint(new Vector3((j&1)*2-1, (j&2)-1, 0));
                var ray = worldToHead * viewToWorld.MultiplyVector(corner);
                if (!(ray.z > 0) || !(ray.sqrMagnitude > 0)) return;
                left = Mathf.Min(left, ray.x / ray.z);
                right = Mathf.Max(right, ray.x / ray.z);
                bottom = Mathf.Min(bottom, ray.y / ray.z);
                top = Mathf.Max(top, ray.y / ray.z);
            }
        }
        if (!(padding < 2 && left < right && bottom < top &&
              left > -100 && right < 100 && bottom > -100 && top < 100)) return;

        void Side(int index, Vector3 normal)
        {
            var n = orientation * normal.normalized;
            DetailPlanes[index] = new Vector4(n.x, n.y, n.z, padding - Vector3.Dot(n, center));
        }
        Side(0, new Vector3(1, 0, -left));
        Side(1, new Vector3(-1, 0, right));
        Side(2, new Vector3(0, 1, -bottom));
        Side(3, new Vector3(0, -1, top));
        Shader.GetGlobalVectorArray(ShaderGlobalManager.ID_Global_FrustumPlanes, OriginalPlanes);
        if (OriginalPlanes.Count != 6) return;
        DetailPlanes[4] = OriginalPlanes[4];
        DetailPlanes[5] = OriginalPlanes[5];
        Shader.SetGlobalVectorArray(ShaderGlobalManager.ID_Global_FrustumPlanes, DetailPlanes);
        AppliedFrames++;
    }
}

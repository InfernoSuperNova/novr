using System.Reflection;
using HarmonyLib;
using UnityEngine;
using UnityEngine.XR;

namespace NOVR.VrCamera;

internal static class CameraSelectionStatePatch
{
    private const float CargoViewNearClipPlane = 0.1f;

    private static readonly FieldInfo? OverrideViewField =
        AccessTools.Field(typeof(CameraSelectionState), "overrideView");

    private static Camera? _nearClipCamera;
    private static float _savedNearClipPlane;

    [HarmonyPatch(typeof(CameraSelectionState), "UpdateOrbit")]
    private static class UpdateOrbit
    {
        [HarmonyPrefix]
        private static bool Prefix(CameraSelectionState __instance, CameraStateManager cam)
        {
            Traverse traverse = Traverse.Create(__instance);
            var target = traverse.Field("target").GetValue<Transform>();
            cam.cameraPivot.rotation = target.rotation * Quaternion.Euler(0.0f, 45f, 0.0f);
            return false;
        }
    }

    // When CargoManagerUI enables CameraStateManager.SetCargoView, CameraSelectionState.UpdateState
    // copies editorCameraPoint's downward pitch/roll onto the VR rig parent and keeps EnterState's
    // 1.0m nearClipPlane, tilting the VR horizon and clipping the close-up cargo bay interior.
    [HarmonyPatch(typeof(CameraSelectionState), nameof(CameraSelectionState.UpdateState))]
    private static class UpdateState
    {
        [HarmonyPostfix]
        private static void Postfix(CameraSelectionState __instance, CameraStateManager cam)
        {
            if (!XRSettings.enabled)
            {
                RestoreNearClipPlane();
                return;
            }

            if (cam == null)
                return;

            var overrideView = OverrideViewField?.GetValue(__instance) as Transform;
            if (overrideView == null)
            {
                RestoreNearClipPlane();
                return;
            }

            LevelCargoViewRotation(cam.transform, overrideView.rotation);

            // In VR, cam.mainCamera stays on the disabled root Camera while "NOVR Main Camera"
            // (VrCameraManager.GetTrackedMainCamera) is the active stereo rendering camera.
            var targetCamera = VrCameraManager.GetTrackedMainCamera(cam.gameObject) ?? cam.mainCamera;
            if (targetCamera != null)
            {
                if (_nearClipCamera != targetCamera)
                {
                    RestoreNearClipPlane();
                    _nearClipCamera = targetCamera;
                    _savedNearClipPlane = targetCamera.nearClipPlane;
                }

                targetCamera.nearClipPlane = Mathf.Min(_savedNearClipPlane, CargoViewNearClipPlane);
            }
        }
    }

    [HarmonyPatch(typeof(CameraSelectionState), nameof(CameraSelectionState.LeaveState))]
    private static class LeaveState
    {
        [HarmonyPostfix]
        private static void Postfix()
        {
            RestoreNearClipPlane();
        }
    }

    private static void LevelCargoViewRotation(Transform rigTransform, Quaternion overrideRotation)
    {
        var forward = overrideRotation * Vector3.forward;
        var horizontalForward = new Vector3(forward.x, 0f, forward.z);
        if (horizontalForward.sqrMagnitude < 1e-4f)
        {
            // Looking nearly straight down/up: project local up onto XZ so the yaw stays aligned
            // with the cargo bay without hitting Euler gimbal lock.
            var up = overrideRotation * Vector3.up;
            horizontalForward = new Vector3(up.x, 0f, up.z);
        }

        if (horizontalForward.sqrMagnitude >= 1e-4f)
            rigTransform.rotation = Quaternion.LookRotation(horizontalForward.normalized, Vector3.up);
    }

    private static void RestoreNearClipPlane()
    {
        if (_nearClipCamera != null)
            _nearClipCamera.nearClipPlane = _savedNearClipPlane;
        _nearClipCamera = null;
    }
}

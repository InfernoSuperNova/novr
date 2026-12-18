#if CPP
using Il2CppInterop.Runtime.InteropTypes.Arrays;
#endif
using System;
using System.Collections.Generic;
using NOVR.GameplayPatches;
using NuclearOption.Effects.VolumetricClouds;
using UnityEngine;
using UnityEngine.Rendering.Universal;

namespace NOVR.VrCamera;

public class VrCameraManager: MonoBehaviour
{
    private const string NuclearOptionMainCameraName = "Main Camera";
    private const string NuclearOptionMenuCameraName = "Menu Camera";
    private const string VrCameraChildName = "NOVR Main Camera";
    private static readonly string[] TrackedChildNames = {"cockpitRenderer", "postProcessingRenderer"};

    public static HashSet<Camera> IgnoredCameras = new();

    private enum CameraRole : byte
    {
        Other = 0,
        Main = 1,
        Menu = 2,
    }

    private static Camera[] _cameraBuffer = Array.Empty<Camera>();
    private static readonly Dictionary<int, CameraRole> CameraRoleCache = new();
    private static Camera? _cachedRootCamera;
    private static Camera? _cachedTrackedCamera;
    private static GameObject? _cachedLookupRoot;
    private static Camera? _cachedLookupTracked;

    private static CameraRole GetCameraRole(Camera camera)
    {
        var id = camera.GetInstanceID();
        if (CameraRoleCache.TryGetValue(id, out var role))
        {
            return role;
        }

        if (CameraRoleCache.Count >= 256)
        {
            CameraRoleCache.Clear();
        }

        var name = camera.gameObject.name;
        role = name == NuclearOptionMainCameraName
            ? CameraRole.Main
            : name == NuclearOptionMenuCameraName
                ? CameraRole.Menu
                : CameraRole.Other;
        CameraRoleCache[id] = role;
        return role;
    }

    private void Update() // Todo: Make me behave on events if possible
    {
        var cameraCount = Camera.allCamerasCount;
        if (cameraCount == 0)
        {
            return;
        }

        if (_cameraBuffer.Length < cameraCount)
        {
            _cameraBuffer = new Camera[cameraCount];
        }

        var count = Camera.GetAllCameras(_cameraBuffer);
        for (var i = 0; i < count; i++)
        {
            var camera = _cameraBuffer[i];
            if (camera == null)
            {
                continue;
            }

            var role = GetCameraRole(camera);
            if (role == CameraRole.Other)
            {
                continue;
            }

            if (role == CameraRole.Main)
            {
                if (_cachedRootCamera == camera && _cachedTrackedCamera != null)
                {
                    // Fast path: rig already bound and verified; only re-ensure if game re-enabled root or disabled tracked.
                    if (camera.enabled || !_cachedTrackedCamera.enabled)
                    {
                        EnsureTrackedMainCameraRig(camera, _cachedTrackedCamera);
                    }
                    else
                    {
                        DetailRendererVrCameraFix.BindToTrackedCamera(_cachedTrackedCamera);
                    }
                    continue;
                }

                var existingTrackedCamera = GetTrackedMainCamera(camera.gameObject);
                if (existingTrackedCamera != null)
                {
                    _cachedRootCamera = camera;
                    _cachedTrackedCamera = existingTrackedCamera;
                    EnsureTrackedMainCameraRig(camera, existingTrackedCamera);
                    continue;
                }
            }

            if (IgnoredCameras.Contains(camera))
            {
                continue;
            }

            if (role == CameraRole.Main)
            {
                SetUpMainCameraRig(camera);
            }
            else
            {
                HandleChildCameras(camera);
                camera.gameObject.AddComponent<VrCamera>();
                IgnoredCameras.Add(camera);
            }
        }
    }

    public static Camera? GetTrackedMainCamera(GameObject gameCameraRoot)
    {
        if (gameCameraRoot == null)
        {
            return null;
        }

        if (ReferenceEquals(_cachedLookupRoot, gameCameraRoot) && _cachedLookupTracked != null)
        {
            return _cachedLookupTracked;
        }

        var trackedCameraTransform = gameCameraRoot.transform.Find(VrCameraChildName);
        var tracked = trackedCameraTransform != null ? trackedCameraTransform.GetComponent<Camera>() : null;
        if (tracked != null)
        {
            _cachedLookupRoot = gameCameraRoot;
            _cachedLookupTracked = tracked;
        }

        return tracked;
    }

    private void SetUpMainCameraRig(Camera rootCamera)
    {
        HandleChildCameras(rootCamera);

        var existingTrackedCamera = GetTrackedMainCamera(rootCamera.gameObject);
        if (existingTrackedCamera != null)
        {
            EnsureTrackedMainCameraRig(rootCamera, existingTrackedCamera);
            return;
        }

        var trackedCameraObject = new GameObject(VrCameraChildName);
        trackedCameraObject.transform.SetParent(rootCamera.transform, false);
        trackedCameraObject.tag = rootCamera.tag;

        var trackedCamera = trackedCameraObject.AddComponent<Camera>();
        trackedCamera.CopyFrom(rootCamera);
        var additionalCameraData = AdditionalCameraData.Create(trackedCamera);
        additionalCameraData?.SetRenderTypeBase();
        additionalCameraData?.SetAllowXrRendering(true);
        //additionalCameraData.GetCameraStack().AddRange(rootCamera.GetComponent<AdditionalCameraData>().GetCameraStack());

        var universalAdditionalCameraData = trackedCameraObject.GetComponent<UniversalAdditionalCameraData>();
        var rootUniversalAdditionalCameraData = rootCamera.GetComponent<UniversalAdditionalCameraData>();
        
        if (universalAdditionalCameraData != null && rootUniversalAdditionalCameraData != null)
            universalAdditionalCameraData.cameraStack.AddRange(rootUniversalAdditionalCameraData.cameraStack);
        
        
        var rootAudioListener = rootCamera.GetComponent<AudioListener>();
        if (rootAudioListener != null)
        {
            var trackedAudioListener = trackedCameraObject.AddComponent<AudioListener>();
            trackedAudioListener.enabled = rootAudioListener.enabled;
            rootAudioListener.enabled = false;
        }

        rootCamera.tag = "Untagged";
        rootCamera.enabled = false;
        ReparentTrackedChildren(rootCamera.transform, trackedCameraObject.transform);

        trackedCameraObject.AddComponent<VrCamera>();
        EnsureVolumetricCloudCamera(rootCamera, trackedCamera);

        IgnoredCameras.Add(rootCamera);
        IgnoredCameras.Add(trackedCamera);

        _cachedRootCamera = rootCamera;
        _cachedTrackedCamera = trackedCamera;
        _cachedLookupRoot = rootCamera.gameObject;
        _cachedLookupTracked = trackedCamera;

        DetailRendererVrCameraFix.BindToTrackedCamera(trackedCamera);
    }

    private static void EnsureTrackedMainCameraRig(Camera rootCamera, Camera trackedCamera)
    {
        if (rootCamera.enabled)
        {
            rootCamera.enabled = false;
        }

        if (rootCamera.CompareTag("MainCamera"))
        {
            rootCamera.tag = "Untagged";
        }

        if (!trackedCamera.enabled)
        {
            trackedCamera.enabled = true;
        }

        if (!trackedCamera.CompareTag("MainCamera"))
        {
            trackedCamera.tag = "MainCamera";
        }

        if (trackedCamera.GetComponent<VrCamera>() == null)
        {
            trackedCamera.gameObject.AddComponent<VrCamera>();
        }

        EnsureVolumetricCloudCamera(rootCamera, trackedCamera);

        IgnoredCameras.Add(rootCamera);
        IgnoredCameras.Add(trackedCamera);

        _cachedRootCamera = rootCamera;
        _cachedTrackedCamera = trackedCamera;
        _cachedLookupRoot = rootCamera.gameObject;
        _cachedLookupTracked = trackedCamera;

        DetailRendererVrCameraFix.BindToTrackedCamera(trackedCamera);
    }

    private static void EnsureVolumetricCloudCamera(Camera rootCamera, Camera trackedCamera)
    {
        if (rootCamera.TryGetComponent<VolumetricCloudCamera>(out _) &&
            !trackedCamera.TryGetComponent<VolumetricCloudCamera>(out _))
        {
            trackedCamera.gameObject.AddComponent<VolumetricCloudCamera>();
        }
    }

    private void HandleChildCameras(Camera parentCamera)
    {
        foreach (var child in parentCamera.GetComponentsInChildren<Camera>())
        {
            if (child != parentCamera && !IgnoredCameras.Contains(child)) 
                child.gameObject.AddComponent<StereoCamera>();
        }
    }

    private static void ReparentTrackedChildren(Transform rootCameraTransform, Transform trackedCameraTransform)
    {
        foreach (var childName in TrackedChildNames)
        {
            var child = rootCameraTransform.Find(childName);
            if (child != null)
            {
                child.SetParent(trackedCameraTransform, false);
            }
        }
    }
}

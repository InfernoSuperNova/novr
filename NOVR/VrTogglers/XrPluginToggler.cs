#if MODERN
using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.XR;
using UnityEngine.XR.Management;

namespace NOVR.VrTogglers;

public abstract class XrPluginToggler: VrToggler
{
    protected XRGeneralSettings _generalSettings = null!;
    protected XRManagerSettings _managerSetings = null!;
    
    protected override bool SetUp()
    {
        _generalSettings = ScriptableObject.CreateInstance<XRGeneralSettings>();
        _managerSetings = ScriptableObject.CreateInstance<XRManagerSettings>();
        _generalSettings.Manager = _managerSetings;
        var loader = CreateLoader();
        XrStartupDiagnostics.LogBeforeInitialize(_managerSetings, loader);
        
        #pragma warning disable CS0618
        /*
         * ManagerSettings.loaders is deprecated but very useful, allows me to add the xr loader without reflection.
         * Should be fine unless the game's Unity version gets majorly updated, in which case the whole mod will be
         * broken, so I'll have to update it anyway.
         */
        _managerSetings.loaders.Add(loader);
        #pragma warning restore CS0618
        
        _managerSetings.InitializeLoaderSync();
        XrStartupDiagnostics.LogAfterInitialize(_managerSetings);
        if (_managerSetings.activeLoader == null) throw new Exception("Cannot initialize OpenXR Loader. Maybe The VR headset wasn't ready?");

        return true;
    }

    protected override bool EnableVr()
    {
        XrStartupDiagnostics.LogBeforeStart(_managerSetings);
        _managerSetings.StartSubsystems();
        DisableStrippedUrpXrMeshes();
        XrStartupDiagnostics.LogAfterStart(_managerSetings);
        return _managerSetings.activeLoader != null;
    }

    // Nuclear Option 0.35 is built as a flatscreen Unity 6.3 player without XR enabled, so Unity
    // strips XR Visibility Mesh pass 1 from UberPost/FinalPost (causing black 3D renders on real
    // headsets exposing XR_KHR_visibility_mask) and strips all shader variants from URP's
    // XROcclusionMesh shader (causing solid magenta FallbackError geometry in the VR background).
    // Disabling both meshes forces URP to use standard pass 0 blits with no occlusion mesh draw.
    private static void DisableStrippedUrpXrMeshes()
    {
        try
        {
            XRSettings.useOcclusionMesh = false;
            XRSettings.occlusionMaskScale = 0f;

            var displays = new List<XRDisplaySubsystem>();
            SubsystemManager.GetSubsystems(displays);
            for (var i = 0; i < displays.Count; i++)
            {
                if (displays[i].running)
                {
                    displays[i].occlusionMaskScale = 0f;
                }
            }

            var xrSystemType = typeof(XRPass).Assembly.GetType("UnityEngine.Experimental.Rendering.XRSystem");
            if (xrSystemType == null) return;

            var visibilityDisabled = SetXrSystemFlag(xrSystemType, "SetUseVisibilityMesh", "s_UseVisibilityMesh", false);
            var occlusionScaleZeroed = SetXrSystemFlag(xrSystemType, "SetOcclusionMeshScale", "s_OcclusionMeshScaling", 0f);

            var occMatField = AccessTools.Field(xrSystemType, "s_OcclusionMeshMaterial");
            var occlusionMaterialCleared = occMatField != null;
            occMatField?.SetValue(null, null);

            Debug.Log($"[NOVR] Disabled stripped URP XR meshes (visibilityDisabled={visibilityDisabled}, occlusionScaleZeroed={occlusionScaleZeroed}, occlusionMaterialCleared={occlusionMaterialCleared}).");
        }
        catch (Exception ex)
        {
            Debug.LogWarning($"[NOVR] Failed to disable stripped URP XR meshes: {ex}");
        }
    }

    private static bool SetXrSystemFlag<T>(Type xrSystemType, string setterName, string fieldName, T value)
    {
        var setter = AccessTools.Method(xrSystemType, setterName, new[] { typeof(T) });
        if (setter != null)
        {
            setter.Invoke(null, new object?[] { value });
            return true;
        }

        var field = AccessTools.Field(xrSystemType, fieldName);
        if (field != null && field.FieldType == typeof(T))
        {
            field.SetValue(null, value);
            return true;
        }

        return false;
    }

    protected override bool DisableVr()
    {
        if (_managerSetings.activeLoader == null) return true;

        XrStartupDiagnostics.LogBeforeStop(_managerSetings);
        _managerSetings.StopSubsystems();
        XrStartupDiagnostics.LogAfterStop(_managerSetings);
        _managerSetings.DeinitializeLoader();
        XrStartupDiagnostics.LogAfterDeinitialize(_managerSetings);
        return _managerSetings.activeLoader == null;
    }

    protected abstract XRLoader CreateLoader();
}
#endif

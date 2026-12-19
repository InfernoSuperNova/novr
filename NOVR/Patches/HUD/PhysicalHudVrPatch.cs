using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using NOVR.VrUi;
using NuclearOption.PhysicalHUD;
using TMPro;
using UnityEngine;
using UnityEngine.XR;

namespace NOVR.Patches.HUD;

/// <summary>
/// Renders Nuclear Option 0.35's native Physical3D HUD directly in stereo VR:
/// - Skips the monoscopic HUDOverlayCamera + HUD_UnifiedCore_RT + HUDUnifiedGlowFeature 2D blit.
/// - Redirects CameraStateManager.mainCamera reads across NuclearOption.PhysicalHUD (and swaps it
///   around PhysicalHUDMarkerManager.LateUpdate without IL transpiling) to the VR-tracked
///   APIBus.MainCamera so HMD tracking, visor docking, markers, overlays, and weapon reticles
///   follow the VR headset.
/// - Disables mono-FOV CZM collimation scaling so VR gauges keep their authored angular size.
/// - Culls Layer 9 via the synced disabled HUDOverlayCamera (non-stereo cull) and submits
///   PhysicalHUDMarkerManager's GPU-instanced markers via RasterCommandBuffer.DrawMeshInstancedIndirect
///   inside HudLayerRendering per eye in stereo.
/// </summary>
internal static class PhysicalHudVrPatch
{
    internal const int PhysicalHudLayer = 9;
    internal const int PhysicalHudLayerMask = 1 << PhysicalHudLayer;
    private const float VrTargetDesignatorScaleMultiplier = 1.6f;
    // PhysicalHUDMarkerManager sizes icons as a fraction of vertical FOV (30/1080 = 2.78%, ~1.4° at 50° flatscreen).
    // VR headsets have ~2x vertical FOV (~96-100°), so 0.60 keeps natural ~1.6° angular size while respecting unitIconScaling.
    private const float VrMarkerScaleMultiplier = 0.60f;

    internal static bool ShouldRenderPhysicalHud { get; private set; }

    internal static bool IsPhysical3DActive
    {
        get
        {
            var modeManager = SceneSingleton<HUDModeManager>.i;
            return modeManager != null && modeManager.IsPhysical3D;
        }
    }

    private static bool ShouldInterceptPhysicalHudRendering => XRSettings.enabled && HudLayerRendering.Active;

    internal readonly struct PendingMarkerDrawData
    {
        public readonly Mesh Mesh;
        public readonly Material Material;
        public readonly GraphicsBuffer ArgsBuffer;
        public readonly MaterialPropertyBlock MatProps;
        public readonly int FrameCount;

        public PendingMarkerDrawData(Mesh mesh, Material material, GraphicsBuffer argsBuffer, MaterialPropertyBlock matProps, int frameCount)
        {
            Mesh = mesh;
            Material = material;
            ArgsBuffer = argsBuffer;
            MatProps = matProps;
            FrameCount = frameCount;
        }

        public bool IsValid => Mesh != null && Material != null && ArgsBuffer != null && ArgsBuffer.IsValid();
    }

    private static bool _hasPendingMarkerDraw;
    private static PendingMarkerDrawData _pendingMarkerDraw;

    private static readonly MethodInfo? RenderMeshIndirectMethod = AccessTools.Method(
        typeof(Graphics),
        nameof(Graphics.RenderMeshIndirect),
        new[] { typeof(RenderParams).MakeByRefType(), typeof(Mesh), typeof(GraphicsBuffer), typeof(int), typeof(int) });
    private static readonly MethodInfo SubmitMarkerDrawMethod =
        AccessTools.Method(typeof(PhysicalHudVrPatch), nameof(SubmitMarkerDraw));

    internal static bool TryGetPendingMarkerDraw(out PendingMarkerDrawData draw)
    {
        if (_hasPendingMarkerDraw &&
            _pendingMarkerDraw.FrameCount == Time.frameCount &&
            _pendingMarkerDraw.IsValid)
        {
            draw = _pendingMarkerDraw;
            return true;
        }

        draw = default;
        return false;
    }

    internal static void ClearPendingMarkerDraw()
    {
        _hasPendingMarkerDraw = false;
        _pendingMarkerDraw = default;
    }

    public static void SubmitMarkerDraw(in RenderParams rparams, Mesh mesh, GraphicsBuffer commandBuffer, int commandCount, int startCommand)
    {
        if (ShouldInterceptPhysicalHudRendering)
        {
            if (mesh != null && rparams.material != null && commandBuffer != null && commandBuffer.IsValid())
            {
                _pendingMarkerDraw = new PendingMarkerDrawData(
                    mesh,
                    rparams.material,
                    commandBuffer,
                    rparams.matProps,
                    Time.frameCount);
                _hasPendingMarkerDraw = true;
            }
            return;
        }

        Graphics.RenderMeshIndirect(in rparams, mesh, commandBuffer, commandCount, startCommand);
    }

    private static readonly AccessTools.FieldRef<PhysicalHUDRoot, bool> UseCzmFovCollimationRef =
        AccessTools.FieldRefAccess<PhysicalHUDRoot, bool>("useCzmFovCollimation");
    private static readonly AccessTools.FieldRef<PhysicalHUDRoot, Camera> CurrentMainCameraRef =
        AccessTools.FieldRefAccess<PhysicalHUDRoot, Camera>("currentMainCamera");
    private static readonly AccessTools.FieldRef<PhysicalHUDMarkerManager, float> MarkerScaleMultiplierRef =
        AccessTools.FieldRefAccess<PhysicalHUDMarkerManager, float>("markerScaleMultiplier");
    private static readonly AccessTools.FieldRef<PhysicalThreatDisplayOverlay, Transform> ThreatStackRootRef =
        AccessTools.FieldRefAccess<PhysicalThreatDisplayOverlay, Transform>("threatStackRoot");
    private static readonly AccessTools.FieldRef<PhysicalThreatDisplayOverlay, Vector2> ThreatOffsetRef =
        AccessTools.FieldRefAccess<PhysicalThreatDisplayOverlay, Vector2>("offset");

    private static Transform? _lastScaledDesignator;
    private static Vector3 _lastAppliedDesignatorScale;

    private static readonly FieldInfo? CameraStateManagerMainCameraField =
        AccessTools.Field(typeof(CameraStateManager), nameof(CameraStateManager.mainCamera));
    private static readonly MethodInfo GetVrOrMainCameraMethod =
        AccessTools.Method(typeof(PhysicalHudVrPatch), nameof(GetVrOrMainCamera));

    public static Camera? GetVrOrMainCamera(CameraStateManager? csm)
    {
        if (XRSettings.enabled)
        {
            var vrMainCamera = APIBus.MainCamera;
            if (vrMainCamera != null)
                return vrMainCamera;
        }

        return csm != null ? csm.mainCamera : null;
    }

    private static bool ComputeShouldRenderPhysicalHud(PhysicalHUDRoot root)
    {
        if (root == null || !root.gameObject.activeInHierarchy)
            return false;

        var modeManager = SceneSingleton<HUDModeManager>.i;
        if (modeManager != null && !modeManager.IsPhysical3D)
            return false;

        if (DynamicMap.mapMaximized)
            return false;

        var cameraStateManager = SceneSingleton<CameraStateManager>.i;
        if (cameraStateManager == null || CameraStateManager.cameraMode != CameraMode.cockpit)
            return false;

        var aircraft = cameraStateManager.followingUnit as Aircraft;
        return aircraft != null &&
               !aircraft.disabled &&
               aircraft.cockpit != null &&
               !aircraft.cockpit.IsDetached();
    }

    // Redirect every `ldfld CameraStateManager::mainCamera` in NuclearOption.PhysicalHUD
    // to the VR-tracked APIBus.MainCamera so visor docking, collimation, markers, overlays,
    // and weapon reticles track the VR headset rather than the disabled flatscreen root camera.
    [HarmonyPatch]
    private static class PhysicalHudMainCameraTranspilerPatch
    {
        private static readonly Type[] PhysicalHudTypes =
        {
            typeof(PhysicalAirbaseOverlay),
            typeof(PhysicalHMDCenter),
            typeof(PhysicalHUDAppManager),
            typeof(PhysicalHUDRoot),
            typeof(PhysicalHoldIndicatorOverlay),
            typeof(PhysicalObjectiveOverlay),
            typeof(PhysicalRearmerOverlay),
            typeof(PhysicalThreatDisplayOverlay),
            typeof(PhysicalHUDWeaponState),
            typeof(HUDFunctions),
            typeof(RadarWarning),
            typeof(PhysicalAllyInfo),
        };

        private static IEnumerable<MethodBase> TargetMethods()
        {
            if (CameraStateManagerMainCameraField == null)
                yield break;

            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic |
                                       BindingFlags.Instance | BindingFlags.Static |
                                       BindingFlags.DeclaredOnly;

            foreach (var type in PhysicalHudTypes)
            {
                foreach (var method in EnumerateTypeAndNestedMethods(type, flags))
                {
                    if (method.IsAbstract || method.IsGenericMethodDefinition || method.GetMethodBody() == null)
                        continue;

                    var referencesMainCamera = false;
                    try
                    {
                        foreach (var ins in PatchProcessor.GetCurrentInstructions(method))
                        {
                            if (ins.opcode == OpCodes.Ldfld && Equals(ins.operand, CameraStateManagerMainCameraField))
                            {
                                referencesMainCamera = true;
                                break;
                            }
                        }
                    }
                    catch
                    {
                        continue;
                    }

                    if (referencesMainCamera)
                        yield return method;
                }
            }

            // Also redirect the fallback trackingDatabase loop inside CombatHUD.TargetSelect.
            var targetSelect = AccessTools.Method(typeof(CombatHUD), "TargetSelect", new[] { typeof(bool) });
            if (targetSelect != null && targetSelect.GetMethodBody() != null)
            {
                var referencesMainCamera = false;
                try
                {
                    foreach (var ins in PatchProcessor.GetCurrentInstructions(targetSelect))
                    {
                        if (ins.opcode == OpCodes.Ldfld && Equals(ins.operand, CameraStateManagerMainCameraField))
                        {
                            referencesMainCamera = true;
                            break;
                        }
                    }
                }
                catch
                {
                    // Ignore IL read errors in offline test hosts.
                }

                if (referencesMainCamera)
                    yield return targetSelect;
            }
        }

        private static IEnumerable<MethodInfo> EnumerateTypeAndNestedMethods(Type type, BindingFlags flags)
        {
            foreach (var method in type.GetMethods(flags))
                yield return method;

            foreach (var nested in type.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
            {
                foreach (var method in EnumerateTypeAndNestedMethods(nested, flags))
                    yield return method;
            }
        }

        [HarmonyTranspiler]
        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var result = new List<CodeInstruction>();
            foreach (var ins in instructions)
            {
                if (ins.opcode == OpCodes.Ldfld && Equals(ins.operand, CameraStateManagerMainCameraField))
                {
                    ins.opcode = OpCodes.Call;
                    ins.operand = GetVrOrMainCameraMethod;
                }

                result.Add(ins);
                // Work around Harmony 2.9's IL emitter bug where `leave`/`leave.s` at the end of a
                // `try`/`using` block can fall through into the following branch if no instruction follows.
                if (ins.opcode == OpCodes.Leave || ins.opcode == OpCodes.Leave_S)
                {
                    result.Add(new CodeInstruction(OpCodes.Nop));
                }
            }

            return result;
        }
    }

    // Redirect CameraStateManager.mainCamera around PhysicalHUDMarkerManager.LateUpdate via
    // Prefix/Finalizer instead of transpiling, avoiding Harmony 2.9's `leave` block bug around
    // its nested `using (scheduleJobMarker.Auto())` / `NativeArray.Dispose()` control flow.
    // Also temporarily widen the mono projectionMatrix to 105° so edge markers don't clip early in VR,
    // then rescale ActiveMarkers[i].screenPos back to the real mainCamera projection so 2D->3D
    // ScreenToCollimatedLocal labels (target info, hold, rearmer, ally info) stay aligned with markers.
    [HarmonyPatch(typeof(PhysicalHUDMarkerManager), "LateUpdate")]
    private static class MarkerManagerLateUpdatePatch
    {
        private const float VrMarkerCullFovDegrees = 105f;

        private readonly struct SavedCameraState
        {
            public readonly CameraStateManager? Manager;
            public readonly Camera? OriginalCamera;
            public readonly Camera? ProjectionCamera;
            public readonly float ScaleX;
            public readonly float ScaleY;
            public readonly float HalfWidth;
            public readonly float HalfHeight;

            public SavedCameraState(
                CameraStateManager? manager,
                Camera? originalCamera,
                Camera? projectionCamera,
                float scaleX,
                float scaleY,
                float halfWidth,
                float halfHeight)
            {
                Manager = manager;
                OriginalCamera = originalCamera;
                ProjectionCamera = projectionCamera;
                ScaleX = scaleX;
                ScaleY = scaleY;
                HalfWidth = halfWidth;
                HalfHeight = halfHeight;
            }
        }

        [HarmonyPrefix]
        private static void Prefix(out SavedCameraState __state)
        {
            __state = default;
            if (!XRSettings.enabled)
                return;

            var vrMainCamera = APIBus.MainCamera;
            var manager = SceneSingleton<CameraStateManager>.i;
            if (vrMainCamera == null || manager == null)
                return;

            CameraStateManager? swappedManager = null;
            Camera? originalCamera = null;
            if (!ReferenceEquals(manager.mainCamera, vrMainCamera))
            {
                swappedManager = manager;
                originalCamera = manager.mainCamera;
                manager.mainCamera = vrMainCamera;
            }

            Camera? projCamera = null;
            var scaleX = 1f;
            var scaleY = 1f;
            var halfWidth = 0f;
            var halfHeight = 0f;
            if (vrMainCamera.fieldOfView < VrMarkerCullFovDegrees)
            {
                var realProj = vrMainCamera.projectionMatrix;
                var aspect = Mathf.Max(vrMainCamera.aspect, 1.0f);
                var wideProj = Matrix4x4.Perspective(
                    VrMarkerCullFovDegrees,
                    aspect,
                    vrMainCamera.nearClipPlane,
                    vrMainCamera.farClipPlane);
                vrMainCamera.projectionMatrix = wideProj;
                projCamera = vrMainCamera;
                scaleX = Mathf.Abs(wideProj.m00) > Mathf.Epsilon ? realProj.m00 / wideProj.m00 : 1f;
                scaleY = Mathf.Abs(wideProj.m11) > Mathf.Epsilon ? realProj.m11 / wideProj.m11 : 1f;
                halfWidth = vrMainCamera.pixelWidth * 0.5f;
                halfHeight = vrMainCamera.pixelHeight * 0.5f;
            }

            __state = new SavedCameraState(swappedManager, originalCamera, projCamera, scaleX, scaleY, halfWidth, halfHeight);
        }

        [HarmonyFinalizer]
        private static Exception? Finalizer(PhysicalHUDMarkerManager __instance, SavedCameraState __state, Exception? __exception)
        {
            if (__state.ProjectionCamera != null)
            {
                __state.ProjectionCamera.ResetProjectionMatrix();

                if (__exception == null && __instance != null && __instance.ActiveMarkerCount > 0)
                {
                    var activeMarkers = __instance.ActiveMarkers;
                    if (activeMarkers.IsCreated)
                    {
                        var count = activeMarkers.Length;
                        var halfW = __state.HalfWidth;
                        var halfH = __state.HalfHeight;
                        var sx = __state.ScaleX;
                        var sy = __state.ScaleY;
                        for (var i = 0; i < count; i++)
                        {
                            var marker = activeMarkers[i];
                            marker.screenPos = new Vector2(
                                halfW + (marker.screenPos.x - halfW) * sx,
                                halfH + (marker.screenPos.y - halfH) * sy);
                            activeMarkers[i] = marker;
                        }
                    }
                }
            }

            if (__state.Manager != null)
            {
                __state.Manager.mainCamera = __state.OriginalCamera;
            }

            return __exception;
        }
    }

    [HarmonyPatch(typeof(PhysicalHUDRoot), "Awake")]
    private static class AwakePatch
    {
        [HarmonyPostfix]
        private static void Postfix(PhysicalHUDRoot __instance)
        {
            if (!ShouldInterceptPhysicalHudRendering)
                return;

            UseCzmFovCollimationRef(__instance) = false;
            if (__instance.HUDOverlayCamera != null)
                __instance.HUDOverlayCamera.enabled = false;
        }
    }

    [HarmonyPatch(typeof(PhysicalHUDRoot), "EnsureRenderTexture")]
    private static class EnsureRenderTexturePatch
    {
        [HarmonyPrefix]
        private static bool Prefix() => !ShouldInterceptPhysicalHudRendering;
    }

    [HarmonyPatch(typeof(PhysicalHUDRoot), nameof(PhysicalHUDRoot.ApplyCameraGlowConfiguration))]
    private static class ApplyCameraGlowConfigurationPatch
    {
        [HarmonyPrefix]
        private static bool Prefix(PhysicalHUDRoot __instance)
        {
            if (!ShouldInterceptPhysicalHudRendering)
                return true;

            if (__instance.HUDOverlayCamera != null)
                __instance.HUDOverlayCamera.enabled = false;

            StripHudLayer(CurrentMainCameraRef(__instance));
            StripHudLayer(APIBus.MainCamera);
            return false;
        }
    }

    [HarmonyPatch(typeof(PhysicalHUDRoot), "EnsureHUDOverlayCamera")]
    private static class EnsureHudOverlayCameraPatch
    {
        [HarmonyPrefix]
        private static bool Prefix(PhysicalHUDRoot __instance, Camera mainCam)
        {
            if (!ShouldInterceptPhysicalHudRendering)
                return true;

            if (__instance.HUDOverlayCamera != null)
                __instance.HUDOverlayCamera.enabled = false;

            StripHudLayer(mainCam);
            StripHudLayer(APIBus.MainCamera);
            return false;
        }
    }

    [HarmonyPatch(typeof(PhysicalHUDRoot), "OnDisable")]
    private static class OnDisablePatch
    {
        [HarmonyPostfix]
        private static void Postfix()
        {
            ShouldRenderPhysicalHud = false;
            ClearPendingMarkerDraw();
            ClearPendingObjectives();
        }
    }

    [HarmonyPatch(typeof(PhysicalHUDRoot), "OnDestroy")]
    private static class OnDestroyPatch
    {
        [HarmonyPostfix]
        private static void Postfix()
        {
            ShouldRenderPhysicalHud = false;
            ClearPendingMarkerDraw();
            ClearPendingObjectives();
        }
    }

    [HarmonyPatch(typeof(PhysicalHUDRoot), nameof(PhysicalHUDRoot.SetHUDActive))]
    private static class SetHudActivePatch
    {
        [HarmonyPostfix]
        private static void Postfix(bool active)
        {
            if (!active)
            {
                ShouldRenderPhysicalHud = false;
                ClearPendingMarkerDraw();
                ClearPendingObjectives();
            }
        }
    }

    // Intercept Graphics.RenderMeshIndirect in PhysicalHUDMarkerManager.Refresh so XR draws
    // markers directly inside HudLayerRendering's RasterCommandBuffer instead of queueing into
    // Unity's per-camera pending-draw ThreadsafeLinearAllocator for a disabled camera.
    [HarmonyPatch(typeof(PhysicalHUDMarkerManager), nameof(PhysicalHUDMarkerManager.Refresh))]
    private static class MarkerManagerRefreshPatch
    {
        [HarmonyPrefix]
        private static void Prefix()
        {
            if (XRSettings.enabled)
                ClearPendingMarkerDraw();
        }

        [HarmonyTranspiler]
        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            if (RenderMeshIndirectMethod == null)
                return instructions;

            var result = new List<CodeInstruction>();
            foreach (var ins in instructions)
            {
                if (ins.opcode == OpCodes.Call && Equals(ins.operand, RenderMeshIndirectMethod))
                {
                    ins.operand = SubmitMarkerDrawMethod;
                }

                result.Add(ins);
                if (ins.opcode == OpCodes.Leave || ins.opcode == OpCodes.Leave_S)
                {
                    result.Add(new CodeInstruction(OpCodes.Nop));
                }
            }

            return result;
        }
    }

    [HarmonyPatch(typeof(PhysicalHUDMarkerManager), "OnDestroy")]
    private static class MarkerManagerOnDestroyPatch
    {
        [HarmonyPostfix]
        private static void Postfix() => ClearPendingMarkerDraw();
    }

    [HarmonyPatch(typeof(PhysicalHUDRoot), "LateUpdate")]
    private static class LateUpdatePatch
    {
        [HarmonyPrefix]
        private static void Prefix(PhysicalHUDRoot __instance)
        {
            if (!ShouldInterceptPhysicalHudRendering)
            {
                ShouldRenderPhysicalHud = false;
                return;
            }

            UseCzmFovCollimationRef(__instance) = false;
            ShouldRenderPhysicalHud = ComputeShouldRenderPhysicalHud(__instance);
        }

        [HarmonyPostfix]
        private static void Postfix(PhysicalHUDRoot __instance)
        {
            if (!ShouldInterceptPhysicalHudRendering)
                return;

            if (__instance.HUDOverlayCamera != null && __instance.HUDOverlayCamera.enabled)
                __instance.HUDOverlayCamera.enabled = false;

            StripHudLayer(APIBus.MainCamera);

            // Idempotently scale the Physical3D center aiming diamond for VR's wider FOV
            // whenever vanilla / SetHUDWeaponState writes a new base localScale.
            var hmdCenter = __instance.HMDCenterController;
            var designator = hmdCenter != null && hmdCenter.TargetDesignator != null
                ? hmdCenter.TargetDesignator.transform
                : null;
            if (designator != null &&
                (!ReferenceEquals(_lastScaledDesignator, designator) || designator.localScale != _lastAppliedDesignatorScale))
            {
                var scaled = designator.localScale * VrTargetDesignatorScaleMultiplier;
                designator.localScale = scaled;
                _lastScaledDesignator = designator;
                _lastAppliedDesignatorScale = scaled;
            }

            var markerManager = __instance.MarkerManager;
            if (markerManager != null)
                MarkerScaleMultiplierRef(markerManager) = VrMarkerScaleMultiplier;

            // Re-apply world-anchored PhysicalObjectiveOverlayItem poses AFTER PhysicalHUDRoot.LateUpdate
            // (order 3) has moved HMDCenter/HUDCenter to this frame's final VR pose, eliminating 1-frame lag.
            ApplyPendingObjectives(__instance);
        }
    }

    private static void StripHudLayer(Camera? cam)
    {
        if (cam != null && (cam.cullingMask & PhysicalHudLayerMask) != 0)
            cam.cullingMask &= ~PhysicalHudLayerMask;
    }

    // Place PhysicalThreatDisplayOverlay's 3D threat stack in collimated HMDCenter space in VR.
    // Vanilla reads CombatHUD.ThreatListRect.TransformPoint(rect.min) as screen pixels, which breaks
    // because NOVR converts HUDCanvas to WorldSpace at z = 1000.
    [HarmonyPatch(typeof(PhysicalThreatDisplayOverlay), "PlaceThreatList")]
    private static class PhysicalThreatPlaceListPatch
    {
        [HarmonyPrefix]
        private static bool Prefix(PhysicalThreatDisplayOverlay __instance)
        {
            if (!XRSettings.enabled)
                return true;

            var threatStackRoot = ThreatStackRootRef(__instance);
            var physicalRoot = SceneSingleton<PhysicalHUDRoot>.i;
            if (threatStackRoot == null || physicalRoot == null)
                return false;

            var normX = 0.80f;
            var normY = 0.72f;
            var aspect = 16f / 9f;

            var combatHud = SceneSingleton<CombatHUD>.i;
            var threatListRect = combatHud != null ? combatHud.ThreatListRect : null;
            if (threatListRect != null)
            {
                var canvas = threatListRect.GetComponentInParent<Canvas>();
                var rootCanvas = canvas != null ? canvas.rootCanvas : null;
                if (rootCanvas != null && rootCanvas.transform is RectTransform rootRect &&
                    rootRect.rect.width > 1f && rootRect.rect.height > 1f)
                {
                    var localInCanvas = rootRect.InverseTransformPoint(threatListRect.TransformPoint(threatListRect.rect.min));
                    var r = rootRect.rect;
                    normX = Mathf.Clamp((localInCanvas.x - r.xMin) / r.width, 0.08f, 0.92f);
                    normY = Mathf.Clamp((localInCanvas.y - r.yMin) / r.height, 0.10f, 0.90f);
                    aspect = Mathf.Clamp(r.width / r.height, 1.0f, 1.8f);
                }
            }

            var halfHeight = physicalRoot.CollimatedHalfHeight;
            var halfWidth = halfHeight * aspect;
            var offset = ThreatOffsetRef(__instance);
            threatStackRoot.localPosition = new Vector3(
                (normX - 0.5f) * 2f * halfWidth + offset.x,
                (normY - 0.5f) * 2f * halfHeight + offset.y,
                0f);
            return false;
        }
    }

    // Keep Physical3D objective overlays anchored to their true 3D world direction on the
    // collimation sphere instead of clamping off-axis objectives onto a ring in the front view.
    // Recorded during PhysicalObjectiveOverlay.LateUpdate (order 0) and positioned in
    // PhysicalHUDRoot.LateUpdate Postfix (order 3) after HMDCenter moves, eliminating 1-frame lag.
    private readonly struct PendingObjectiveEntry
    {
        public readonly PhysicalObjectiveOverlayItem Item;
        public readonly Vector3 WorldTargetPos;
        public readonly float Range;
        public readonly float Distance;

        public PendingObjectiveEntry(PhysicalObjectiveOverlayItem item, Vector3 worldTargetPos, float range, float distance)
        {
            Item = item;
            WorldTargetPos = worldTargetPos;
            Range = range;
            Distance = distance;
        }
    }

    private static readonly List<PendingObjectiveEntry> PendingObjectives = new(8);
    private static readonly List<Transform> PositionedObjectiveLabels = new(8);

    private static readonly AccessTools.FieldRef<PhysicalObjectiveOverlayItem, MeshRenderer> ObjectivePointerRef =
        AccessTools.FieldRefAccess<PhysicalObjectiveOverlayItem, MeshRenderer>("objectivePointer");
    private static readonly AccessTools.FieldRef<PhysicalObjectiveOverlayItem, MeshRenderer> ObjectiveDotRef =
        AccessTools.FieldRefAccess<PhysicalObjectiveOverlayItem, MeshRenderer>("objectiveDot");
    private static readonly AccessTools.FieldRef<PhysicalObjectiveOverlayItem, MeshRenderer> SizeIndicatorRef =
        AccessTools.FieldRefAccess<PhysicalObjectiveOverlayItem, MeshRenderer>("sizeIndicator");
    private static readonly AccessTools.FieldRef<PhysicalObjectiveOverlayItem, TextMeshPro> ObjectiveInfoRef =
        AccessTools.FieldRefAccess<PhysicalObjectiveOverlayItem, TextMeshPro>("objectiveInfo");
    private static readonly AccessTools.FieldRef<PhysicalObjectiveOverlayItem, float> LastDistanceBucketRef =
        AccessTools.FieldRefAccess<PhysicalObjectiveOverlayItem, float>("lastDistanceBucket");

    private static void ClearPendingObjectives()
    {
        PendingObjectives.Clear();
        PositionedObjectiveLabels.Clear();
    }

    private static Quaternion SafeLookRotation(Vector3 forward, Vector3 preferredUp, Vector3 fallbackForward, Vector3 fallbackRight)
    {
        var up = preferredUp;
        if (Mathf.Abs(Vector3.Dot(forward, up)) > 0.99f)
        {
            up = Mathf.Abs(Vector3.Dot(forward, fallbackForward)) > 0.99f ? fallbackRight : fallbackForward;
        }

        return Quaternion.LookRotation(forward, up);
    }

    private static void ApplyPendingObjectives(PhysicalHUDRoot physicalRoot)
    {
        if (!ShouldRenderPhysicalHud || PendingObjectives.Count == 0)
            return;

        var vrCam = APIBus.MainCamera;
        if (vrCam == null)
            return;

        const float dotTextDrop = 2.5f;
        const float overlapSeparation = 3.0f;
        const float overlapThresholdSq = overlapSeparation * overlapSeparation;

        var camTransform = vrCam.transform;
        var camPos = camTransform.position;
        var camUp = camTransform.up;
        var camForward = camTransform.forward;
        var camRight = camTransform.right;
        var collimationDistance = physicalRoot.CollimationDistance;

        PositionedObjectiveLabels.Clear();

        for (var i = 0; i < PendingObjectives.Count; i++)
        {
            var entry = PendingObjectives[i];
            var item = entry.Item;
            if (item == null || !item.gameObject.activeInHierarchy)
                continue;

            var objectivePointer = ObjectivePointerRef(item);
            var objectiveDot = ObjectiveDotRef(item);
            var sizeIndicator = SizeIndicatorRef(item);
            var objectiveInfo = ObjectiveInfoRef(item);
            if (objectivePointer == null || objectiveDot == null || sizeIndicator == null || objectiveInfo == null)
                continue;

            var worldDelta = entry.WorldTargetPos - camPos;
            var worldDir = worldDelta.sqrMagnitude > 1e-6f ? worldDelta.normalized : camForward;
            var worldPos = camPos + worldDir * collimationDistance;
            var facing = SafeLookRotation(worldDir, camUp, camForward, camRight);
            var labelUp = facing * Vector3.up;

            objectivePointer.enabled = false;

            objectiveDot.enabled = true;
            objectiveDot.transform.position = worldPos;
            objectiveDot.transform.rotation = facing;

            var distance = entry.Distance != 0f ? entry.Distance : 0.01f;
            var scale = 2f * entry.Range * collimationDistance / distance;
            sizeIndicator.enabled = true;
            sizeIndicator.transform.position = worldPos;
            sizeIndicator.transform.rotation = facing;
            sizeIndicator.transform.localScale = new Vector3(scale, scale, 1f);
            sizeIndicator.SetAlpha(Mathf.Clamp01(entry.Range * 20f / distance - 0.5f));

            objectiveInfo.enabled = true;
            var labelTransform = objectiveInfo.transform;
            labelTransform.position = worldPos - labelUp * dotTextDrop;
            labelTransform.rotation = facing;
            PositionedObjectiveLabels.Add(labelTransform);
        }

        // Minimal 3D overlap separation relative to firstPos on the collimation sphere.
        for (var i = 0; i < PositionedObjectiveLabels.Count; i++)
        {
            var firstPos = PositionedObjectiveLabels[i].position;
            for (var j = i + 1; j < PositionedObjectiveLabels.Count; j++)
            {
                var secondTransform = PositionedObjectiveLabels[j];
                var secondPos = secondTransform.position;
                if ((secondPos - firstPos).sqrMagnitude >= overlapThresholdSq)
                    continue;

                var dir = (secondPos - camPos).normalized;
                if (dir.sqrMagnitude <= 1e-6f)
                    continue;

                var facing = SafeLookRotation(dir, camUp, camForward, camRight);
                var nudged = firstPos - (facing * Vector3.up) * overlapSeparation;
                secondTransform.position = camPos + (nudged - camPos).normalized * collimationDistance;
                secondTransform.rotation = facing;
            }
        }
    }

    [HarmonyPatch(typeof(PhysicalObjectiveOverlay), "LateUpdate")]
    private static class PhysicalObjectiveOverlayLateUpdatePatch
    {
        [HarmonyPrefix]
        private static void Prefix()
        {
            if (ShouldInterceptPhysicalHudRendering)
                PendingObjectives.Clear();
        }
    }

    [HarmonyPatch(typeof(PhysicalObjectiveOverlay), "OnDisable")]
    private static class PhysicalObjectiveOverlayOnDisablePatch
    {
        [HarmonyPostfix]
        private static void Postfix() => ClearPendingObjectives();
    }

    [HarmonyPatch(typeof(PhysicalObjectiveOverlayItem), nameof(PhysicalObjectiveOverlayItem.UpdateOverlay))]
    private static class PhysicalObjectiveOverlayItemUpdatePatch
    {
        [HarmonyPrefix]
        private static bool Prefix(PhysicalObjectiveOverlayItem __instance, MissionPosition.PositionResult result)
        {
            if (!ShouldInterceptPhysicalHudRendering)
                return true;

            var objectiveInfo = ObjectiveInfoRef(__instance);
            if (objectiveInfo == null)
                return true;

            PendingObjectives.Add(new PendingObjectiveEntry(
                __instance,
                result.Position.ToLocalPosition(),
                result.Range.GetValueOrDefault(),
                result.Distance));

            objectiveInfo.enabled = true;
            if (PhysicalHUDRoot.CanUpdateText)
            {
                var bucket = (int)(result.Distance / 100f);
                if (!Mathf.Approximately(bucket, LastDistanceBucketRef(__instance)))
                {
                    LastDistanceBucketRef(__instance) = bucket;
                    var prefix = result.Objective != null ? result.Objective.SavedObjective.DisplayName : "Waypoint";
                    objectiveInfo.SetDistanceReadingWithPrefix(prefix, result.Distance);
                }
            }

            return false;
        }
    }

    [HarmonyPatch(typeof(PhysicalObjectiveOverlayItem), nameof(PhysicalObjectiveOverlayItem.SetLabelsPosition))]
    private static class PhysicalObjectiveOverlayItemSetLabelsPositionPatch
    {
        // Prevent 2D StopTextOverlap from overwriting world-anchored 3D label positions onto the front plane.
        [HarmonyPrefix]
        private static bool Prefix() => !ShouldInterceptPhysicalHudRendering;
    }

    // CombatHUD.TargetSelect compares targetDesignator.transform.position against PhysicalHUDMarkerManager's
    // 2D screen-pixel markerData.screenPos (z = 0). Under NOVR, legacy targetDesignator sits on the World-Space
    // HUD canvas at z = 1000 (~1511 units away from screen center), so no Physical3D target ever matched.
    // Temporarily place targetDesignator at the VR main camera's screen center during TargetSelect.
    [HarmonyPatch(typeof(CombatHUD), "TargetSelect", typeof(bool))]
    private static class CombatHudTargetSelectPatch
    {
        private readonly struct SavedDesignatorState
        {
            public readonly bool Swapped;
            public readonly Vector3 Position;

            public SavedDesignatorState(bool swapped, Vector3 position)
            {
                Swapped = swapped;
                Position = position;
            }
        }

        [HarmonyPrefix]
        private static void Prefix(CombatHUD __instance, out SavedDesignatorState __state)
        {
            __state = default;
            if (!XRSettings.enabled)
                return;

            var modeManager = SceneSingleton<HUDModeManager>.i;
            if (modeManager == null || !modeManager.IsPhysical3D)
                return;

            var designator = __instance.targetDesignator;
            var mainCamera = APIBus.MainCamera;
            if (designator == null || mainCamera == null)
                return;

            var t = designator.transform;
            __state = new SavedDesignatorState(true, t.position);
            t.position = new Vector3(mainCamera.pixelWidth * 0.5f, mainCamera.pixelHeight * 0.5f, 0f);
        }

        [HarmonyFinalizer]
        private static Exception? Finalizer(CombatHUD __instance, SavedDesignatorState __state, Exception? __exception)
        {
            if (__state.Swapped && __instance.targetDesignator != null)
            {
                __instance.targetDesignator.transform.position = __state.Position;
            }

            return __exception;
        }
    }
}

using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using NOVR.VrUi;
using NuclearOption.PhysicalHUD;
using NuclearOption.UIStyleSystem;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using UnityEngine.XR;

namespace NOVR.Patches.HUD;

// Nuclear Option 0.35's cold-and-dark BootHandler only hides/animates the HUD when Physical3D HUD
// is active. Because NOVR forces LegacyCanvas in VR, mirror BootHandler's lifecycle on HUDCanvas
// via CanvasGroups (keeping HUDCanvas active so FlightHud/CombatHUD/DynamicMap keep updating) and
// bring legacy VR HUD modules online sequentially on TryStartHUD() with a HUD-themed progress bar.
internal static class BootHandlerPatch
{
    private const float ModuleStaggerSeconds = 0.33f;
    private const float ModuleFadeDurationSeconds = 0.48f;
    private const float ProgressFadeInSeconds = 0.20f;
    private const float ProgressHoldSeconds = 0.25f;
    private const float ProgressFadeOutSeconds = 0.15f;

    // The central flight references establish the HUD, then the instrument
    // groups come online around it. Keep these roots disjoint so their fades
    // do not multiply or hold a child back from its own stage.
    private static readonly (string Label, string[] Paths)[] BootStages =
    {
        ("FLIGHT REFERENCE", new[] { "HUDCenter/waterline", "NOVR_PitchCompassSlices" }),
        ("HEADING", new[] { "HUDCenter/compass" }),
        ("RIGHT INSTRUMENTS", new[] { "HUDCenter/TopRightPanel", "HMDCenter/Altitude" }),
        ("SYSTEMS", new[] { "HMDCenter/LowerRightPanel" }),
        ("NAVIGATION", new[] { "HMDCenter/LowerLeftPanel" }),
        ("FLIGHT DATA", new[] { "HMDCenter/Speed", "HMDCenter/Bearing", "HMDCenter/ArtificialHorizon" }),
        ("DESIGNATION", new[] { "targetDesignator" }),
        ("AVIONICS", new[] { "IconLayer" }),
    };

    private static readonly FieldInfo? FlightHudCanvasField = AccessTools.Field(typeof(FlightHud), "canvas");

    private static BootHandler? _activeBootHandler;
    private static CanvasGroup? _hudCanvasGroup;
    private static GameObject? _bootProgressRoot;
    private static float _savedRootAlpha = 1f;
    private static bool _isHudHiddenByBoot;
    private static Coroutine? _bootCoroutine;
    private static Coroutine? _watchdogCoroutine;
    private static MonoBehaviour? _animationOwner;
    private static CanvasGroup? _detachedMapGroup;
    private static float _savedMapAlpha;
    private static float _sequenceElapsed;
    private static bool _deploying;
    private static readonly List<(CanvasGroup Group, float SavedAlpha, int Stage)> _moduleGroups = new();
    private static readonly Dictionary<Transform, int> _stagesByRoot = new();

    private readonly struct BootProgressWidgets
    {
        public readonly CanvasGroup CanvasGroup;
        public readonly RectTransform FillRect;
        public readonly TextMeshProUGUI StatusLabel;

        public BootProgressWidgets(CanvasGroup canvasGroup, RectTransform fillRect, TextMeshProUGUI statusLabel)
        {
            CanvasGroup = canvasGroup;
            FillRect = fillRect;
            StatusLabel = statusLabel;
        }
    }

    private static bool ShouldHandleLegacyVrBoot()
    {
        if (!XRSettings.enabled) return false;
        var modeManager = SceneSingleton<HUDModeManager>.i;
        return modeManager != null && !modeManager.IsPhysical3D;
    }

    [HarmonyPatch(typeof(BootHandler), "Start")]
    private static class StartPatch
    {
        [HarmonyPostfix]
        private static void Postfix(BootHandler __instance, object? ___processedBootSequence)
        {
            if (__instance == null || !ShouldHandleLegacyVrBoot()) return;

            // BootHandler.Start returns early for air starts / non-cockpit states before calling
            // ProcessBootSequence(). Checking ___processedBootSequence confirms this instance
            // actually started a cold-and-dark boot sequence.
            if (!BootHandler.IsBooting || ___processedBootSequence == null) return;

            var group = GetOrAddHudCanvasGroup();
            if (group == null) return;

            RestoreAllImmediately();
            _savedRootAlpha = group.alpha;
            _hudCanvasGroup = group;
            _activeBootHandler = __instance;
            _isHudHiddenByBoot = true;
            group.alpha = 0f;
            HideDetachedMinimap(group.transform);

            // Safety net: if BootHandler.IsBooting ever finishes without TryStartHUD firing,
            // bring the HUD online automatically so it can never remain stuck hidden.
            var runner = NOUIManager.I;
            if (runner != null && runner.isActiveAndEnabled)
            {
                _watchdogCoroutine = runner.StartCoroutine(WatchBootCompletion(__instance));
            }
        }
    }

    [HarmonyPatch(typeof(BootHandler), "TryStartHUD")]
    private static class TryStartHudPatch
    {
        [HarmonyPrefix]
        private static void Prefix(bool ___hudStarted, out bool __state)
        {
            __state = !___hudStarted;
        }

        [HarmonyPostfix]
        private static void Postfix(BootHandler __instance, bool __state)
        {
            if (!__state || __instance == null || __instance != _activeBootHandler || !_isHudHiddenByBoot)
                return;

            StartHudModuleBootSequence(__instance);
        }
    }

    [HarmonyPatch(typeof(BootHandler), "OnDestroy")]
    private static class OnDestroyPatch
    {
        [HarmonyPostfix]
        private static void Postfix(BootHandler __instance)
        {
            if (__instance != _activeBootHandler) return;
            RestoreAllImmediately();
        }
    }

    private static void StartHudModuleBootSequence(BootHandler owner)
    {
        if (_bootCoroutine != null) return;

        var rootGroup = _hudCanvasGroup;
        if (rootGroup == null)
        {
            ResetState();
            return;
        }

        StopWatchdog();

        var runner = NOUIManager.I;
        if (runner == null || !runner.isActiveAndEnabled)
        {
            RestoreAllImmediately();
            return;
        }

        _bootCoroutine = runner.StartCoroutine(AnimateModulesOnline(owner, rootGroup, _savedRootAlpha));
    }

    private static IEnumerator WatchBootCompletion(BootHandler owner)
    {
        while (_activeBootHandler == owner && _isHudHiddenByBoot)
        {
            if (owner == null)
            {
                RestoreAllImmediately();
                yield break;
            }

            if (!BootHandler.IsBooting && _bootCoroutine == null)
            {
                StartHudModuleBootSequence(owner);
                yield break;
            }

            if (_hudCanvasGroup != null) HideDetachedMinimap(_hudCanvasGroup.transform);
            yield return null;
        }

        _watchdogCoroutine = null;
    }

    private static IEnumerator AnimateModulesOnline(MonoBehaviour owner, CanvasGroup rootGroup, float targetRootAlpha)
    {
        _animationOwner = owner;
        HideDetachedMinimap(rootGroup.transform);
        CollectModuleGroups(rootGroup.transform);
        _sequenceElapsed = 0f;
        _deploying = true;

        // Hide each module individually before unhiding the root CanvasGroup (zero flicker).
        for (var i = 0; i < _moduleGroups.Count; i++)
        {
            var group = _moduleGroups[i].Group;
            if (CanFade(group)) group.alpha = 0f;
        }

        rootGroup.alpha = targetRootAlpha;

        if (_moduleGroups.Count == 0)
        {
            _bootCoroutine = null;
            RestoreAllImmediately();
            yield break;
        }

        DestroyBootProgressUi();
        var progressUi = CreateBootProgressUi(rootGroup.transform);
        progressUi.StatusLabel.text = "AVIONICS CHECK";

        // Phase 1: Fade the boot progress overlay in.
        var fadeInElapsed = 0f;
        while (fadeInElapsed < ProgressFadeInSeconds)
        {
            if (_animationOwner != owner || owner == null || rootGroup == null)
            {
                _bootCoroutine = null;
                RestoreAllImmediately();
                yield break;
            }

            fadeInElapsed += Time.deltaTime;
            progressUi.CanvasGroup.alpha = Mathf.Clamp01(fadeInElapsed / ProgressFadeInSeconds);
            yield return null;
        }
        progressUi.CanvasGroup.alpha = 1f;

        // Phase 2: Power modules online sequentially while stepping the progress bar 0% -> 100%.
        var totalDuration = (BootStages.Length - 1) * ModuleStaggerSeconds + ModuleFadeDurationSeconds;
        var elapsed = 0f;
        var lastPercent = -1;

        while (elapsed < totalDuration)
        {
            if (_animationOwner != owner || owner == null || rootGroup == null)
            {
                _bootCoroutine = null;
                RestoreAllImmediately();
                yield break;
            }

            elapsed += Time.deltaTime;
            _sequenceElapsed = elapsed;

            for (var i = 0; i < _moduleGroups.Count; i++)
            {
                var (group, savedAlpha, stage) = _moduleGroups[i];
                if (!CanFade(group)) continue;

                var localElapsed = elapsed - stage * ModuleStaggerSeconds;
                if (localElapsed <= 0f)
                {
                    group.alpha = 0f;
                }
                else if (localElapsed >= ModuleFadeDurationSeconds)
                {
                    group.alpha = savedAlpha;
                }
                else
                {
                    // A short power-on pulse leads into the outward settle.
                    var p = localElapsed / ModuleFadeDurationSeconds;
                    var curve = p < .22f
                        ? Mathf.Lerp(0f, .62f, p / .22f)
                        : Mathf.Lerp(.62f, 1f, Mathf.SmoothStep(0f, 1f, (p - .22f) / .78f));
                    group.alpha = savedAlpha * curve;
                }
            }

            var progress = Mathf.Clamp01(elapsed / totalDuration);
            var activeIndex = Mathf.Clamp((int)(elapsed / ModuleStaggerSeconds), 0, BootStages.Length - 1);
            progressUi.FillRect.anchorMax = new Vector2(progress, 1f);
            var percent = Mathf.RoundToInt(progress * 100f);
            if (percent != lastPercent)
                progressUi.StatusLabel.text = $"{BootStages[activeIndex].Label}  {percent}%";
            lastPercent = percent;

            yield return null;
        }
        _deploying = false;

        // Ensure all modules are fully restored before the 100% hold.
        for (var i = 0; i < _moduleGroups.Count; i++)
        {
            var (group, savedAlpha, _) = _moduleGroups[i];
            if (CanFade(group)) group.alpha = savedAlpha;
        }

        progressUi.FillRect.anchorMax = Vector2.one;
        progressUi.StatusLabel.text = "HUD ONLINE  100%";

        // Phase 3: Brief hold at 100%.
        var holdElapsed = 0f;
        while (holdElapsed < ProgressHoldSeconds)
        {
            if (_animationOwner != owner || owner == null || rootGroup == null)
            {
                _bootCoroutine = null;
                RestoreAllImmediately();
                yield break;
            }

            holdElapsed += Time.deltaTime;
            yield return null;
        }

        // Phase 4: Fade out and destroy the temporary boot progress overlay.
        var fadeOutElapsed = 0f;
        while (fadeOutElapsed < ProgressFadeOutSeconds)
        {
            if (_animationOwner != owner || owner == null || rootGroup == null)
            {
                _bootCoroutine = null;
                RestoreAllImmediately();
                yield break;
            }

            fadeOutElapsed += Time.deltaTime;
            progressUi.CanvasGroup.alpha = 1f - Mathf.Clamp01(fadeOutElapsed / ProgressFadeOutSeconds);
            yield return null;
        }

        DestroyBootProgressUi();

        _bootCoroutine = null;
        if (_animationOwner == owner) RestoreAllImmediately();
    }

    internal static bool AnimatingOpacity(Transform item) => _deploying && _stagesByRoot.ContainsKey(item);

    // Apply only to instruments whose layout already runs every frame.
    // No temporary transforms or depth changes need to be cleaned up.
    internal static float InstrumentDeployment(Transform instrument)
    {
        if (!_deploying) return 1f;
        for (var node = instrument; node != null; node = node.parent)
        {
            if (!_stagesByRoot.TryGetValue(node, out var stage)) continue;
            var progress = Mathf.Clamp01((_sequenceElapsed - stage * ModuleStaggerSeconds) / ModuleFadeDurationSeconds);
            var easeOut = 1f - (1f - progress) * (1f - progress) * (1f - progress);
            return Mathf.Lerp(.28f, 1f, easeOut);
        }
        return 1f;
    }

    internal static IEnumerator ReplayForDiagnostics(MonoBehaviour owner)
    {
        if (APIBus.SyntheticHudCamera == null || GetOrAddHudCanvasGroup() is not { } group) yield break;
        RestoreAllImmediately();
        _hudCanvasGroup = group;
        _savedRootAlpha = group.alpha;
        _isHudHiddenByBoot = true;
        group.alpha = 0f;
        HideDetachedMinimap(group.transform);
        try
        {
            yield return new WaitForSeconds(.35f);
            yield return AnimateModulesOnline(owner, group, _savedRootAlpha);
        }
        finally
        {
            RestoreAllImmediately();
        }
    }

    private static BootProgressWidgets CreateBootProgressUi(Transform hudRoot)
    {
        var hudColor = ResolveHudColor();
        var borderColor = new Color(hudColor.r, hudColor.g, hudColor.b, 0.85f);
        var trackColor = new Color(hudColor.r * 0.15f, hudColor.g * 0.15f, hudColor.b * 0.15f, 0.35f);
        var fillColor = new Color(hudColor.r, hudColor.g, hudColor.b, 0.92f);

        var rootGo = new GameObject("NOVR_HudBootProgress", typeof(RectTransform), typeof(CanvasGroup));
        rootGo.transform.SetParent(hudRoot, false);
        rootGo.transform.SetAsLastSibling();

        var rootRect = rootGo.GetComponent<RectTransform>();
        rootRect.anchorMin = new Vector2(0.5f, 0.5f);
        rootRect.anchorMax = new Vector2(0.5f, 0.5f);
        rootRect.pivot = new Vector2(0.5f, 0.5f);
        rootRect.anchoredPosition = Vector2.zero;
        rootRect.localPosition = Vector3.zero;
        rootRect.localRotation = Quaternion.identity;
        rootRect.localScale = Vector3.one;
        rootRect.sizeDelta = new Vector2(380f, 68f);

        var canvasGroup = rootGo.GetComponent<CanvasGroup>();
        canvasGroup.alpha = 0f;
        canvasGroup.interactable = false;
        canvasGroup.blocksRaycasts = false;

        // Status readout above the progress bar, reusing the active FlightHud TMP font.
        var labelGo = new GameObject("StatusLabel", typeof(RectTransform), typeof(TextMeshProUGUI));
        labelGo.transform.SetParent(rootGo.transform, false);
        var labelRect = labelGo.GetComponent<RectTransform>();
        labelRect.anchorMin = new Vector2(0.5f, 0.5f);
        labelRect.anchorMax = new Vector2(0.5f, 0.5f);
        labelRect.pivot = new Vector2(0.5f, 0.5f);
        labelRect.anchoredPosition = new Vector2(0f, -125f);
        labelRect.sizeDelta = new Vector2(380f, 36f);

        var label = labelGo.GetComponent<TextMeshProUGUI>();
        var existingTmp = hudRoot.GetComponentInChildren<TMP_Text>(true);
        if (existingTmp != null && existingTmp.font != null)
        {
            label.font = existingTmp.font;
            if (existingTmp.fontSharedMaterial != null)
                label.fontSharedMaterial = existingTmp.fontSharedMaterial;
        }
        label.fontSize = 26f;
        label.alignment = TextAlignmentOptions.Center;
        label.overflowMode = TextOverflowModes.Overflow;
        label.color = hudColor;
        label.raycastTarget = false;

        // Thin outline around the avionics progress bar.
        var barGo = new GameObject("ProgressBar", typeof(RectTransform));
        barGo.transform.SetParent(rootGo.transform, false);
        var barRect = barGo.GetComponent<RectTransform>();
        barRect.anchorMin = new Vector2(0.5f, 0.5f);
        barRect.anchorMax = new Vector2(0.5f, 0.5f);
        barRect.pivot = new Vector2(0.5f, 0.5f);
        barRect.anchoredPosition = new Vector2(0f, -154f);
        barRect.sizeDelta = new Vector2(340f, 14f);

        CreateBorderEdge(barGo.transform, "BorderTop", new Vector2(0f, 1f), new Vector2(1f, 1f), new Vector2(0f, -1.5f), Vector2.zero, borderColor);
        CreateBorderEdge(barGo.transform, "BorderBottom", new Vector2(0f, 0f), new Vector2(1f, 0f), Vector2.zero, new Vector2(0f, 1.5f), borderColor);
        CreateBorderEdge(barGo.transform, "BorderLeft", new Vector2(0f, 0f), new Vector2(0f, 1f), Vector2.zero, new Vector2(1.5f, 0f), borderColor);
        CreateBorderEdge(barGo.transform, "BorderRight", new Vector2(1f, 0f), new Vector2(1f, 1f), new Vector2(-1.5f, 0f), Vector2.zero, borderColor);

        // Dim inset track background.
        var trackGo = new GameObject("Track", typeof(RectTransform), typeof(Image));
        trackGo.transform.SetParent(barGo.transform, false);
        var trackRect = trackGo.GetComponent<RectTransform>();
        trackRect.anchorMin = Vector2.zero;
        trackRect.anchorMax = Vector2.one;
        trackRect.offsetMin = new Vector2(2.5f, 2.5f);
        trackRect.offsetMax = new Vector2(-2.5f, -2.5f);
        var trackImage = trackGo.GetComponent<Image>();
        trackImage.color = trackColor;
        trackImage.raycastTarget = false;

        // Left-to-right bright fill inside the inset track.
        var fillGo = new GameObject("Fill", typeof(RectTransform), typeof(Image));
        fillGo.transform.SetParent(trackGo.transform, false);
        var fillRect = fillGo.GetComponent<RectTransform>();
        fillRect.anchorMin = Vector2.zero;
        fillRect.anchorMax = new Vector2(0f, 1f);
        fillRect.offsetMin = Vector2.zero;
        fillRect.offsetMax = Vector2.zero;
        var fillImage = fillGo.GetComponent<Image>();
        fillImage.color = fillColor;
        fillImage.raycastTarget = false;

        LayerHelper.SetLayerRecursive(rootGo.transform, LayerHelper.GetVrUiLayer());
        _bootProgressRoot = rootGo;
        return new BootProgressWidgets(canvasGroup, fillRect, label);
    }

    private static void CreateBorderEdge(
        Transform parent,
        string name,
        Vector2 anchorMin,
        Vector2 anchorMax,
        Vector2 offsetMin,
        Vector2 offsetMax,
        Color color)
    {
        var edgeGo = new GameObject(name, typeof(RectTransform), typeof(Image));
        edgeGo.transform.SetParent(parent, false);
        var rect = edgeGo.GetComponent<RectTransform>();
        rect.anchorMin = anchorMin;
        rect.anchorMax = anchorMax;
        rect.offsetMin = offsetMin;
        rect.offsetMax = offsetMax;
        var image = edgeGo.GetComponent<Image>();
        image.color = color;
        image.raycastTarget = false;
    }

    private static Color ResolveHudColor()
    {
        var theme = ThemeManager.Active?.ColorTheme;
        if (theme != null)
        {
            var c = theme.AllClear;
            return new Color(c.r, c.g, c.b, 1f);
        }

        return Color.green;
    }

    private static void DestroyBootProgressUi()
    {
        if (_bootProgressRoot == null) return;
        UnityEngine.Object.Destroy(_bootProgressRoot);
        _bootProgressRoot = null;
    }

    private static void CollectModuleGroups(Transform hudRoot)
    {
        RestoreModuleGroups();
        var specified = new Dictionary<Transform, int>();
        for (var i = 0; i < BootStages.Length; i++)
            foreach (var path in BootStages[i].Paths)
                Assign(hudRoot.Find(path), i);

        var extras = SceneSingleton<HUDAppManager>.i?.transform;
        if (extras != null && extras.IsChildOf(hudRoot))
        {
            Assign(extras.Find("Altitude"), 2);
            Assign(extras.Find("Climbrate"), 2);
            Assign(extras.Find("throttleGauge"), 3);
            Assign(extras.Find("throttleGauge_AB"), 3);
            Assign(extras.Find("GearIndicator"), 3);
            Assign(extras.Find("BearingObject"), 1);
            Assign(extras.Find("speedGauge"), 5);
            Assign(extras.Find("fuelGauge"), 5);
            Assign(extras.Find("AoAGauge"), 5);
            Assign(extras.Find("machIndicator"), 5);
            Assign(extras.Find("Gindicator"), 5);
        }

        var split = new HashSet<Transform>();
        foreach (var selected in specified.Keys)
            for (var parent = selected.parent; parent != null && parent != hudRoot; parent = parent.parent)
                split.Add(parent);
        foreach (Transform child in hudRoot) Collect(child);

        if (_detachedMapGroup != null)
            AddGroup(_detachedMapGroup.transform, 4);

        void Assign(Transform? node, int stage)
        {
            if (node != null) specified[node] = stage;
        }

        void Collect(Transform node)
        {
            if (specified.TryGetValue(node, out var stage))
                AddGroup(node, stage);
            else if (split.Contains(node))
                foreach (Transform child in node) Collect(child);
            else
                AddGroup(node, BootStages.Length - 1);
        }

        void AddGroup(Transform node, int stage)
        {
            if (_stagesByRoot.ContainsKey(node)) return;
            var group = GetOrAddGroup(node.gameObject);
            var saved = group == _detachedMapGroup ? _savedMapAlpha : group.alpha;
            _moduleGroups.Add((group, saved, stage));
            _stagesByRoot.Add(node, stage);
        }
    }

    private static void HideDetachedMinimap(Transform hudRoot)
    {
        var map = SceneSingleton<global::DynamicMap>.i;
        if (map == null || global::DynamicMap.mapMaximized || map.transform.IsChildOf(hudRoot)) return;
        if (_detachedMapGroup == null)
        {
            _detachedMapGroup = GetOrAddGroup(map.gameObject);
            _savedMapAlpha = _detachedMapGroup.alpha;
        }
        _detachedMapGroup.alpha = 0f;
    }

    private static CanvasGroup? GetOrAddHudCanvasGroup()
    {
        var flightHud = SceneSingleton<FlightHud>.i;
        if (flightHud == null) return null;

        var canvas = FlightHudCanvasField?.GetValue(flightHud) as Canvas
                     ?? flightHud.GetComponentInParent<Canvas>();
        var hudObject = canvas != null ? canvas.gameObject : flightHud.gameObject;
        if (hudObject == null) return null;

        return GetOrAddGroup(hudObject);
    }

    private static CanvasGroup GetOrAddGroup(GameObject node) =>
        node.TryGetComponent<CanvasGroup>(out var group) ? group : node.AddComponent<CanvasGroup>();

    private static void RestoreAllImmediately()
    {
        StopCoroutines();
        DestroyBootProgressUi();
        RestoreModuleGroups();

        if (_hudCanvasGroup != null && _isHudHiddenByBoot)
        {
            _hudCanvasGroup.alpha = _savedRootAlpha;
        }

        if (CanFade(_detachedMapGroup)) _detachedMapGroup!.alpha = _savedMapAlpha;
        ResetState();
    }

    private static bool CanFade(CanvasGroup? group) =>
        group != null && (group != _detachedMapGroup || !global::DynamicMap.mapMaximized);

    private static void RestoreModuleGroups()
    {
        for (var i = 0; i < _moduleGroups.Count; i++)
        {
            var (group, savedAlpha, _) = _moduleGroups[i];
            if (CanFade(group)) group.alpha = savedAlpha;
        }

        _moduleGroups.Clear();
        _stagesByRoot.Clear();
    }

    private static void StopWatchdog()
    {
        if (_watchdogCoroutine == null) return;
        var runner = NOUIManager.I;
        if (runner != null) runner.StopCoroutine(_watchdogCoroutine);
        _watchdogCoroutine = null;
    }

    private static void StopCoroutines()
    {
        StopWatchdog();
        if (_bootCoroutine == null) return;
        var runner = NOUIManager.I;
        if (runner != null) runner.StopCoroutine(_bootCoroutine);
        _bootCoroutine = null;
    }

    private static void ResetState()
    {
        _activeBootHandler = null;
        _animationOwner = null;
        _hudCanvasGroup = null;
        _detachedMapGroup = null;
        _isHudHiddenByBoot = false;
        _deploying = false;
        _savedRootAlpha = 1f;
    }
}

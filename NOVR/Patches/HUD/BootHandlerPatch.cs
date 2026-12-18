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
    private const float ModuleStaggerSeconds = 0.16f;
    private const float ModuleFadeDurationSeconds = 0.22f;
    private const float ProgressFadeInSeconds = 0.20f;
    private const float ProgressHoldSeconds = 0.25f;
    private const float ProgressFadeOutSeconds = 0.15f;

    // Ordered avionics boot stages matching the legacy VR HUD hierarchy under HUDCanvas.
    private static readonly (string Prefix, string Label)[] ModuleBootOrder =
    {
        ("HUDCenter", "HUD CENTER"),
        ("NOVR_PitchCompassSlices", "PITCH LADDER"),
        ("HMDCenter", "HMD"),
        ("TopRightPanel", "TELEMETRY"),
        ("LowerLeftPanel", "RADAR / MAP"),
        ("LowerRightPanel", "SYSTEMS"),
        ("IconLayer", "IFF / ICONS"),
        ("targetDesignator", "TARGETING"),
    };

    private static readonly FieldInfo? FlightHudCanvasField = AccessTools.Field(typeof(FlightHud), "canvas");

    private static BootHandler? _activeBootHandler;
    private static CanvasGroup? _hudCanvasGroup;
    private static GameObject? _bootProgressRoot;
    private static float _savedRootAlpha = 1f;
    private static bool _isHudHiddenByBoot;
    private static Coroutine? _bootCoroutine;
    private static Coroutine? _watchdogCoroutine;
    private static readonly List<(CanvasGroup Group, float SavedAlpha, string Label)> _moduleGroups = new();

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

            StopCoroutines();
            DestroyBootProgressUi();
            RestoreModuleGroups();

            if (_hudCanvasGroup != null && _hudCanvasGroup != group && _isHudHiddenByBoot)
            {
                _hudCanvasGroup.alpha = _savedRootAlpha;
                _isHudHiddenByBoot = false;
            }

            if (!_isHudHiddenByBoot)
            {
                _savedRootAlpha = group.alpha > 0f ? group.alpha : 1f;
            }

            _hudCanvasGroup = group;
            _activeBootHandler = __instance;
            _isHudHiddenByBoot = true;
            group.alpha = 0f;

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

            yield return null;
        }

        _watchdogCoroutine = null;
    }

    private static IEnumerator AnimateModulesOnline(BootHandler owner, CanvasGroup rootGroup, float targetRootAlpha)
    {
        CollectModuleGroups(rootGroup.transform);

        // Hide each module individually before unhiding the root CanvasGroup (zero flicker).
        for (var i = 0; i < _moduleGroups.Count; i++)
        {
            var group = _moduleGroups[i].Group;
            if (group != null) group.alpha = 0f;
        }

        rootGroup.alpha = targetRootAlpha;

        if (_moduleGroups.Count == 0)
        {
            ResetState();
            _bootCoroutine = null;
            yield break;
        }

        DestroyBootProgressUi();
        var progressUi = CreateBootProgressUi(rootGroup.transform);
        progressUi.StatusLabel.text = $"BOOT: {_moduleGroups[0].Label}  0%";

        // Phase 1: Fade the boot progress overlay in.
        var fadeInElapsed = 0f;
        while (fadeInElapsed < ProgressFadeInSeconds)
        {
            if (_activeBootHandler != owner || rootGroup == null)
            {
                DestroyBootProgressUi();
                _bootCoroutine = null;
                yield break;
            }

            fadeInElapsed += Time.deltaTime;
            progressUi.CanvasGroup.alpha = Mathf.Clamp01(fadeInElapsed / ProgressFadeInSeconds);
            yield return null;
        }
        progressUi.CanvasGroup.alpha = 1f;

        // Phase 2: Power modules online sequentially while stepping the progress bar 0% -> 100%.
        var totalDuration = (_moduleGroups.Count - 1) * ModuleStaggerSeconds + ModuleFadeDurationSeconds;
        var elapsed = 0f;

        while (elapsed < totalDuration)
        {
            if (_activeBootHandler != owner || rootGroup == null)
            {
                DestroyBootProgressUi();
                _bootCoroutine = null;
                yield break;
            }

            elapsed += Time.deltaTime;

            for (var i = 0; i < _moduleGroups.Count; i++)
            {
                var (group, savedAlpha, _) = _moduleGroups[i];
                if (group == null) continue;

                var localElapsed = elapsed - i * ModuleStaggerSeconds;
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
                    // Crisp electronic power-on pulse (0 -> 0.45 -> 0.25 -> 1.0) mirroring BootHandler MFD pulses.
                    var p = localElapsed / ModuleFadeDurationSeconds;
                    var curve = p < 0.25f
                        ? Mathf.Lerp(0f, 0.45f, p / 0.25f)
                        : p < 0.45f
                            ? Mathf.Lerp(0.45f, 0.25f, (p - 0.25f) / 0.20f)
                            : Mathf.Lerp(0.25f, 1f, (p - 0.45f) / 0.55f);
                    group.alpha = savedAlpha * curve;
                }
            }

            var progress = Mathf.Clamp01(elapsed / totalDuration);
            var activeIndex = Mathf.Clamp((int)(elapsed / ModuleStaggerSeconds), 0, _moduleGroups.Count - 1);
            progressUi.FillRect.anchorMax = new Vector2(progress, 1f);
            progressUi.StatusLabel.text = $"BOOT: {_moduleGroups[activeIndex].Label}  {Mathf.RoundToInt(progress * 100f)}%";

            yield return null;
        }

        // Ensure all modules are fully restored before the 100% hold.
        for (var i = 0; i < _moduleGroups.Count; i++)
        {
            var (group, savedAlpha, _) = _moduleGroups[i];
            if (group != null) group.alpha = savedAlpha;
        }

        progressUi.FillRect.anchorMax = Vector2.one;
        progressUi.StatusLabel.text = "HUD ONLINE  100%";

        // Phase 3: Brief hold at 100%.
        var holdElapsed = 0f;
        while (holdElapsed < ProgressHoldSeconds)
        {
            if (_activeBootHandler != owner || rootGroup == null)
            {
                DestroyBootProgressUi();
                _bootCoroutine = null;
                yield break;
            }

            holdElapsed += Time.deltaTime;
            yield return null;
        }

        // Phase 4: Fade out and destroy the temporary boot progress overlay.
        var fadeOutElapsed = 0f;
        while (fadeOutElapsed < ProgressFadeOutSeconds)
        {
            if (_activeBootHandler != owner || rootGroup == null)
            {
                DestroyBootProgressUi();
                _bootCoroutine = null;
                yield break;
            }

            fadeOutElapsed += Time.deltaTime;
            progressUi.CanvasGroup.alpha = 1f - Mathf.Clamp01(fadeOutElapsed / ProgressFadeOutSeconds);
            yield return null;
        }

        DestroyBootProgressUi();

        if (_activeBootHandler == owner)
        {
            RestoreAllImmediately();
        }

        _bootCoroutine = null;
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
        rootRect.sizeDelta = new Vector2(260f, 52f);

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
        labelRect.anchoredPosition = new Vector2(0f, 14f);
        labelRect.sizeDelta = new Vector2(260f, 22f);

        var label = labelGo.GetComponent<TextMeshProUGUI>();
        var existingTmp = hudRoot.GetComponentInChildren<TMP_Text>(true);
        if (existingTmp != null && existingTmp.font != null)
        {
            label.font = existingTmp.font;
            if (existingTmp.fontSharedMaterial != null)
                label.fontSharedMaterial = existingTmp.fontSharedMaterial;
        }
        label.fontSize = 14f;
        label.alignment = TextAlignmentOptions.Center;
        label.overflowMode = TextOverflowModes.Overflow;
        label.color = hudColor;
        label.raycastTarget = false;

        // Rectangular HUD bar container (240 x 14 px) with crisp 1.5 px border strips.
        var barGo = new GameObject("ProgressBar", typeof(RectTransform));
        barGo.transform.SetParent(rootGo.transform, false);
        var barRect = barGo.GetComponent<RectTransform>();
        barRect.anchorMin = new Vector2(0.5f, 0.5f);
        barRect.anchorMax = new Vector2(0.5f, 0.5f);
        barRect.pivot = new Vector2(0.5f, 0.5f);
        barRect.anchoredPosition = new Vector2(0f, -10f);
        barRect.sizeDelta = new Vector2(240f, 14f);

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

        for (var i = 0; i < ModuleBootOrder.Length; i++)
        {
            var (prefix, label) = ModuleBootOrder[i];
            var found = FindDescendantStartingWith(hudRoot, prefix);
            if (found == null) continue;

            var group = found.TryGetComponent<CanvasGroup>(out var existing)
                ? existing
                : found.gameObject.AddComponent<CanvasGroup>();

            var alreadyAdded = false;
            for (var j = 0; j < _moduleGroups.Count; j++)
            {
                if (_moduleGroups[j].Group == group)
                {
                    alreadyAdded = true;
                    break;
                }
            }

            if (alreadyAdded) continue;
            _moduleGroups.Add((group, group.alpha > 0f ? group.alpha : 1f, label));
        }
    }

    private static Transform? FindDescendantStartingWith(Transform root, string prefix)
    {
        for (var i = 0; i < root.childCount; i++)
        {
            var child = root.GetChild(i);
            if (child.name.StartsWith(prefix, System.StringComparison.OrdinalIgnoreCase))
                return child;

            var nested = FindDescendantStartingWith(child, prefix);
            if (nested != null) return nested;
        }

        return null;
    }

    private static CanvasGroup? GetOrAddHudCanvasGroup()
    {
        var flightHud = SceneSingleton<FlightHud>.i;
        if (flightHud == null) return null;

        var canvas = FlightHudCanvasField?.GetValue(flightHud) as Canvas
                     ?? flightHud.GetComponentInParent<Canvas>();
        var hudObject = canvas != null ? canvas.gameObject : flightHud.gameObject;
        if (hudObject == null) return null;

        return hudObject.TryGetComponent<CanvasGroup>(out var group)
            ? group
            : hudObject.AddComponent<CanvasGroup>();
    }

    private static void RestoreAllImmediately()
    {
        StopCoroutines();
        DestroyBootProgressUi();
        RestoreModuleGroups();

        if (_hudCanvasGroup != null && _isHudHiddenByBoot)
        {
            _hudCanvasGroup.alpha = _savedRootAlpha;
        }

        ResetState();
    }

    private static void RestoreModuleGroups()
    {
        for (var i = 0; i < _moduleGroups.Count; i++)
        {
            var (group, savedAlpha, _) = _moduleGroups[i];
            if (group != null) group.alpha = savedAlpha;
        }

        _moduleGroups.Clear();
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
        _hudCanvasGroup = null;
        _isHudHiddenByBoot = false;
        _savedRootAlpha = 1f;
    }
}

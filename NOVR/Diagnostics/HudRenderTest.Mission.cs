using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Cysharp.Threading.Tasks;
using HarmonyLib;
using NuclearOption.Networking;
using NuclearOption.PhysicalHUD;
using NuclearOption.SavedMission;
using NOVR.Patches.HUD;
using NOVR.VrUi;
using NOVR.VrUi.HarmonyPatches;
using NOVR.VrUi.SpecialBehavior;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace NOVR.Diagnostics;

internal sealed partial class HudRenderTest
{
    private const string AirStartPatchId = "novr.diagnostics.air-start";
    private static Player? _airStartPlayer;
    private static float _groundSpawnAltitude;
    private static double _airStartTime;
    private static Building? _airStartReference;
    private Unit? _bombReference;

    private IEnumerator RunMission(bool airborne, bool captureStartup = false)
    {
        // Exercise the same offline host path as the stock single-player menu.
        // This profile leaves scene startup, terrain loading and HUD prefabs
        // under the game's normal ownership.
        var startupDeadline = Time.unscaledTime + 25;
        while (Time.unscaledTime < startupDeadline &&
               (!NetworkManagerNuclearOption.IsLoaded || GameManager.eventSystem == null))
            yield return null;
        if (!NetworkManagerNuclearOption.IsLoaded || GameManager.eventSystem == null)
        {
            Finish(false, "The game did not initialize its offline host and event system.");
            yield break;
        }

        if (XrBenchmark && !UnityEngine.XR.XRSettings.enabled)
        {
            Finish(false, "OpenXR initialization failed before mission start.");
            yield break;
        }
        // GameWorld skips cameraPivot initialization if the native menu still
        // has the Encyclopedia scene active when CameraStateManager starts.
        if (XrBenchmark && VrUi.Native.NativeMenuEnvironmentAssetCache.Instance is { } cache)
        {
            cache.EnsureMenuWarmupStarted();
            while (cache.MenuWarmupInProgress && Time.unscaledTime < startupDeadline)
                yield return null;
            if (cache.MenuWarmupInProgress || GameManager.gameState == GameState.Encyclopedia)
            {
                Finish(false, "Menu warmup did not restore game state before offline launch.");
                yield break;
            }
        }
        var traceMusic = Environment.GetEnvironmentVariable("NOVR_MUSIC_TRACE") == "1"
            && Environment.GetEnvironmentVariable("NOVR_HUD_TEST_PROFILE") == "mission-perf";
        var checkpoint = Path.Combine(_output, "mission-progress.txt");
        MissionGroup.Init();
        Mission? mission = null;
        foreach (var key in MissionGroup.Default.GetMissions())
        {
            if ((ReplayMode || InlandBenchmark || traceMusic) && key.Name != "Free Flight - Inverno Highlands") continue;
            if (key.TryLoad(out mission, out _) && mission != null) break;
        }
        if (mission == null)
        {
            Finish(false, "No installed free-flight mission could be loaded.");
            yield break;
        }

        File.WriteAllText(checkpoint, "Starting installed free-flight mission.");
        var checkUiLoad = Environment.GetEnvironmentVariable("NOVR_HUD_TEST_PROFILE") == "mission-ui-load";
        if (checkUiLoad)
        {
            // Use the production patcher during asynchronous loading. Attaching
            // canvas behaviours manually after spawn masks initialization bugs.
            APIBus.SyntheticHudCamera = new GameObject("UI load test camera").AddComponent<Camera>();
            APIBus.SyntheticHudCamera.transform.SetParent(transform);
            APIBus.SyntheticHudCamera.enabled = false;
            gameObject.AddComponent<UIBehaviorPatcher>();
            UIBehaviorPatcher.DoPatching();
        }
        MissionManager.SetMission(mission, checkIfSame: false);
        NetworkManagerNuclearOption.i.StartHost(new HostOptions(SocketType.Offline, GameState.SinglePlayer, mission.MapKey));

        var deadline = Time.unscaledTime + 45;
        GameplayUI? gameplay = null;
        Airbase? airbase = null;
        Player? player = null;
        while (Time.unscaledTime < deadline)
        {
            gameplay = SceneSingleton<GameplayUI>.i;
            if (!NetworkManagerNuclearOption.IsLoadingScene && gameplay != null &&
                GameManager.GetLocalPlayer<Player>(out var localPlayer))
            {
                player = localPlayer;
                var matchReplay = ReplayMode || (traceMusic
                    && Environment.GetEnvironmentVariable("NOVR_PERF_AIRCRAFT") == "UCAV1");
                var replayPlane = matchReplay ? Array.Find(Resources.FindObjectsOfTypeAll<AircraftDefinition>(), x => x.name == "UCAV1") : null;
                foreach (var candidate in FindObjectsByType<Airbase>(FindObjectsSortMode.InstanceID))
                {
                    var faction = candidate.CurrentHQ;
                    if (faction == null || player.HQ != null && faction != player.HQ) continue;
                    if (matchReplay && (replayPlane == null || !candidate.CanSpawnAircraft(replayPlane))) continue;
                    if (airbase == null) airbase = candidate;
                    if (candidate.name.IndexOf("boscali_north", StringComparison.OrdinalIgnoreCase) < 0) continue;
                    airbase = candidate;
                    break;
                }
                if (airbase != null) break;
            }

            yield return null;
        }

        if (gameplay == null || airbase == null || player == null)
        {
            Finish(false, "Offline mission did not make an airbase available to the local player.");
            yield break;
        }

        File.AppendAllText(checkpoint, $"\nOpening aircraft selection at {airbase.name}.");
        if (player.HQ == null)
            player.SetFaction(airbase.CurrentHQ);
        yield return null;
        if (checkUiLoad)
        {
            yield return new WaitForSecondsRealtime(1);
            var canvases = FindObjectsByType<Canvas>(FindObjectsInactive.Include, FindObjectsSortMode.None);
            var passed = true;
            foreach (var canvasName in new[] { "GameplayUICanvas", "ChatCanvas", "MenuCanvas", "MaximizedMapCanvas" })
            {
                var canvas = Array.Find(canvases, c => c.name == canvasName);
                if (!canvas)
                {
                    File.AppendAllText(checkpoint, $"\nMissing {canvasName}");
                    passed = false;
                    continue;
                }
                var behaviours = canvas.GetComponents<NOVRGameplayUIBehaviour>();
                File.AppendAllText(checkpoint, $"\n{canvasName} {canvas.renderMode} layer={canvas.gameObject.layer} camera={canvas.worldCamera?.name} behaviours={behaviours.Length}");
                passed &= behaviours.Length == 1 && canvas.renderMode == RenderMode.WorldSpace &&
                          canvas.worldCamera == APIBus.SyntheticHudCamera &&
                          canvas.gameObject.layer == (int)LayerHelper.GetVrUiLayer();
            }
            Finish(passed, passed ? "World-space UI load passed" : "Check mission-progress.txt for mixed canvas modes");
            yield break;
        }
        gameplay.SelectAirbase(airbase);
        gameplay.SelectAircraft();

        var chooser = FindFirstObjectByType<AircraftSelectionMenu>();
        if (chooser == null)
        {
            Finish(false, "The game's aircraft selection menu did not open.");
            yield break;
        }
        var types = AccessTools.Field(typeof(AircraftSelectionMenu), "aircraftSelection")?.GetValue(chooser)
            as System.Collections.Generic.List<AircraftDefinition>;
        var multirole = types?.Find(type => type != null && type.name.IndexOf("Multirole1", StringComparison.OrdinalIgnoreCase) >= 0);
        if (multirole != null && airbase.CanSpawnAircraft(multirole))
            chooser.SetSelectedType(multirole);
        var requested = ReplayMode ? "UCAV1" : XrBenchmark || traceMusic ? Environment.GetEnvironmentVariable("NOVR_PERF_AIRCRAFT") : null;
        if (!string.IsNullOrEmpty(requested))
        {
            var candidate = CockpitOcclusionTrial.InspectFleet(_output, types, airbase.CanSpawnAircraft, requested!);
            if (candidate == null)
            {
                Finish(false, $"Unavailable benchmark aircraft {requested}. See fleet.txt.");
                yield break;
            }
            chooser.SetSelectedType(candidate);
            if (chooser.GetSelectedType() != candidate)
            {
                Finish(false, $"Could not select {candidate.name}.");
                yield break;
            }
        }
        var selected = chooser.GetSelectedType();
        if (selected == null)
        {
            Finish(false, "The stock aircraft menu did not select an available aircraft.");
            yield break;
        }
        // A fresh test profile has no owned airframes. Use the same offline
        // purchase command as the stock inventory menu before requesting flight.
        player.CmdPurchaseAirframe(selected);
        yield return null;
        yield return null;
        var spawn = AccessTools.Method(typeof(Spawner), "SpawnAircraft");
        var patch = new Harmony(AirStartPatchId);
        if (airborne)
        {
            if (spawn == null)
            {
                Finish(false, "The installed game has no Spawner.SpawnAircraft entry point.");
                yield break;
            }
            _airStartPlayer = player;
            patch.Patch(spawn, prefix: new HarmonyMethod(typeof(HudRenderTest), nameof(PrepareAirStart)));
        }
        var bombMount = airborne && !ReplayMode ? SelectBombMount(chooser) : null;
        File.AppendAllText(checkpoint, $"\nBomb mount option: {bombMount ?? "none"}.");
        if (ReplayMode)
        {
            var selector = (LoadoutSelector)AccessTools.Field(typeof(AircraftSelectionMenu), "loadoutSelector").GetValue(chooser);
            var slider = (UnityEngine.UI.Slider)AccessTools.Field(typeof(LoadoutSelector), "fuelLevel").GetValue(selector);
            patch.Patch(AccessTools.Method(typeof(LoadoutSelector), "GenerateLoadoutFromDropdowns"),
                postfix: new HarmonyMethod(typeof(HudRenderTest), nameof(EmptyReplayLoadout)));
            slider.value = .30f;
            AccessTools.Method(typeof(LoadoutSelector), "SaveDefaults").Invoke(selector, null);
        }
        chooser.FlyAircraft();

        deadline = Time.unscaledTime + 20;
        while (Time.unscaledTime < deadline)
        {
            var cameras = SceneSingleton<CameraStateManager>.i;
            if (GameManager.GetLocalAircraft(out var aircraft) && aircraft != null && cameras != null &&
                cameras.currentState == cameras.cockpitState)
            {
                if (global::DynamicMap.mapMaximized && SceneSingleton<global::DynamicMap>.i is { } map)
                    map.Minimize();
                if (captureStartup)
                {
                    yield return CaptureStockHudStartup();
                    yield break;
                }
                yield return new WaitForSecondsRealtime(2);
                yield return new WaitForEndOfFrame();
                if (airborne)
                {
                    patch.Unpatch(spawn, HarmonyPatchType.Prefix, AirStartPatchId);
                    if (ReplayMode)
                        patch.Unpatch(AccessTools.Method(typeof(LoadoutSelector), "GenerateLoadoutFromDropdowns"),
                            HarmonyPatchType.Postfix, AirStartPatchId);
                    if (aircraft.gearDeployed) aircraft.SetGear(false);
                    yield return new WaitForSecondsRealtime(2);
                    yield return new WaitForEndOfFrame();
                }
                if (ReplayMode)
                {
                    yield return RenderFlight(aircraft, cameras.mainCamera);
                    yield break;
                }
                SaveMissionFrame(airborne ? "stock-cockpit-airborne" : "stock-cockpit-ground");
                var cockpit = aircraft.cockpit.rb;
                var heightGain = cockpit.transform.GlobalPosition().AsVector3().y - _groundSpawnAltitude;
                var passed = !airborne || _airStartPlayer == null && heightGain > 100 && !aircraft.gearDeployed;
                var status = airborne
                    ? $"Cockpit {aircraft.name}, height gain {heightGain:F0}, gear deployed {aircraft.gearDeployed}."
                    : $"Captured stock ground cockpit {aircraft.name}.";
                File.AppendAllText(checkpoint, "\n" + status);
                if (Environment.GetEnvironmentVariable("NOVR_HUD_TEST_PROFILE") == "mission-perf")
                {
                    if (traceMusic)
                    {
                        yield return new WaitForSecondsRealtime(24);
                        Finish(true, "Music trace complete");
                        yield break;
                    }
                    if (passed) yield return BenchmarkCockpit(aircraft);
                    else Finish(false, status);
                    yield break;
                }
                if (Environment.GetEnvironmentVariable("NOVR_HUD_TEST_PROFILE") == "mission-respawn")
                {
                    if (!CheckContactDepth(aircraft))
                    {
                        Finish(false, "Contact depth, angular size or target selection failed. See contact-depth.txt.");
                        yield break;
                    }
                    yield return CheckMapRespawn(aircraft, gameplay);
                    yield break;
                }
                if (!airborne && Environment.GetEnvironmentVariable("NOVR_HUD_TEST_PROFILE") == "mission-novr-startup")
                {
                    var combat = SceneSingleton<CombatHUD>.i;
                    var gun = aircraft.weaponStations.Find(station => station.WeaponInfo != null && station.WeaponInfo.boresight);
                    if (combat == null || gun == null)
                        Finish(false, "NOVR startup capture could not prepare the cockpit HUD.");
                    else
                        yield return CaptureNovrGun(combat, gun, status, false);
                    yield break;
                }
                if (!passed || !airborne)
                    Finish(passed, status);
                else
                    yield return CaptureStockGun(aircraft, status);
                yield break;
            }

            yield return null;
        }

        if (airborne) patch.Unpatch(spawn, HarmonyPatchType.Prefix, AirStartPatchId);
        _airStartPlayer = null;
        Finish(false, "The stock aircraft selection did not reach a local cockpit.");
    }

    private bool CheckContactDepth(Aircraft contact)
    {
        var combat = SceneSingleton<CombatHUD>.i;
        var prefab = AccessTools.Field(typeof(CombatHUD), "unitMarker")?.GetValue(combat) as GameObject;
        if (prefab == null) return false;

        var camera = new GameObject("Contact test camera").AddComponent<Camera>();
        camera.enabled = false;
        APIBus.SyntheticSceneCamera = APIBus.SyntheticHudCamera = camera;
        var patch = new Harmony("novr.diagnostics.contact-depth");
        PatchHelper.PatchLoader.ApplyForTypes(patch, typeof(HUDUnitMarkerPatch));
        var image = Instantiate(prefab).GetComponent<Image>();
        var selector = SceneSingleton<TargetListSelector>.i;
        var unit = Array.Find(FindObjectsByType<Building>(FindObjectsSortMode.InstanceID),
            building => !building.disabled && building.NetworkHQ == contact.NetworkHQ && !selector.CheckExclusions(building));
        Unit target = unit != null ? unit : contact;
        var marker = new HUDUnitMarker(target, image);
        var hidden = AccessTools.Field(typeof(HUDUnitMarker), "hidden");
        hidden.SetValue(marker, false);
        marker.outdated = false;
        var setting = ModConfiguration.Instance.WorldSpaceContactIcons;
        var originalSetting = setting.Value;
        var linear = ModConfiguration.Instance.LinearContactDepth;
        var originalLinear = linear.Value;
        var localPosition = target.GlobalPosition().ToLocalPosition();
        var bearing = new Vector3(.2f, -.1f, 1f).normalized;
        var originalScale = image.transform.localScale;
        var passed = true;
        var report = new List<string>();
        try
        {
            foreach (var (range, expected, useLinear) in new[] { (50f, 6f, false), (16000f, 64f, false),
                         (1000f, 16f, false), (1000f, 10f, true), (4000f, 40f, true), (1000f, HudCueProjection.Radius, false) })
            {
                setting.Value = expected != HudCueProjection.Radius;
                linear.Value = useLinear;
                camera.transform.position = localPosition - bearing * range;
                marker.UpdatePosition(contact.NetworkHQ, camera.transform.GlobalPosition(), camera.transform.forward);
                var offset = image.transform.position - camera.transform.position;
                var scale = image.transform.localScale.x / originalScale.x;
                report.Add($"Range {range:F0}, enabled {setting.Value}, linear {useLinear}, radius {offset.magnitude:F3}, scale {scale:F4}.");
                passed &= (offset - bearing * expected).magnitude < .02f &&
                          Mathf.Abs(scale - expected / HudCueProjection.Radius) < .0001f;
            }
            passed &= CheckContactSelection(combat, contact, marker, camera, bearing, patch, report);
        }
        finally
        {
            setting.Value = originalSetting;
            linear.Value = originalLinear;
            marker.RemoveIcon();
            patch.UnpatchSelf();
            APIBus.SyntheticSceneCamera = APIBus.SyntheticHudCamera = null;
            Destroy(camera.gameObject);
            File.WriteAllLines(Path.Combine(_output, "contact-depth.txt"), report);
        }
        return passed;
    }

    private static bool CheckContactSelection(CombatHUD combat, Aircraft aircraft, HUDUnitMarker marker,
        Camera camera, Vector3 bearing, Harmony patch, List<string> report)
    {
        var select = AccessTools.Method(typeof(CombatHUD), "TargetSelect");
        var markers = AccessTools.FieldRefAccess<CombatHUD, List<HUDUnitMarker>>("markers");
        var targets = AccessTools.FieldRefAccess<CombatHUD, List<Unit>>("targetList");
        var lookup = AccessTools.FieldRefAccess<CombatHUD, Dictionary<Unit, HUDUnitMarker>>("markerLookup");
        var weaponTargets = AccessTools.FieldRefAccess<WeaponManager, List<Unit>>("targetList");
        var designator = AccessTools.FieldRefAccess<CombatHUD, Image>("targetDesignator")(combat);
        var originalMarkers = markers(combat);
        var originalTargets = targets(combat);
        var originalLookup = lookup(combat);
        var originalWeaponTargets = weaponTargets(aircraft.weaponManager);
        var originalDesignatorPosition = designator.transform.position;
        var originalDesignatorRotation = designator.transform.rotation;
        var originalDrawMarkers = combat.drawUnitMarkers;
        var originalBooting = BootHandler.IsBooting;
        var setting = ModConfiguration.Instance.WorldSpaceContactIcons;
        var selected = new List<Unit>();
        NOVRTargetDesignatorBehavior? gazeSelector = null;

        try
        {
            markers(combat) = new List<HUDUnitMarker> { marker };
            targets(combat) = selected;
            lookup(combat) = new Dictionary<Unit, HUDUnitMarker> { [marker.unit] = marker };
            weaponTargets(aircraft.weaponManager) = selected;
            BootHandler.IsBooting = false;
            combat.drawUnitMarkers = true;
            designator.transform.position = camera.transform.position + bearing * HudCueProjection.Radius;

            bool TrySelect(bool useDepth, Vector3 direction)
            {
                selected.Clear();
                marker.selected = false;
                setting.Value = useDepth;
                marker.UpdatePosition(aircraft.NetworkHQ, camera.transform.GlobalPosition(), camera.transform.forward);
                designator.transform.position = camera.transform.position + direction * HudCueProjection.Radius;
                select.Invoke(combat, new object[] { false });
                return selected.Contains(marker.unit);
            }

            var flat = TrySelect(false, bearing);
            var broken = TrySelect(true, bearing);
            patch.CreateClassProcessor(typeof(HUDUnitMarkerPatch.SelectionPatch)).Patch();
            var recovered = TrySelect(true, bearing);
            var offAxis = TrySelect(true, Quaternion.Euler(0f, 12f, 0f) * bearing);
            ModConfiguration.Instance.LinearContactDepth.Value = true;
            var linear = TrySelect(true, bearing);
            var flatAfterPatch = TrySelect(false, bearing);
            report.Add($"Stock TargetSelect result: flat={flat}, depth before patch={broken}, depth after patch={recovered}, off-axis={offAxis}, linear={linear}, flat after patch={flatAfterPatch}.");

            // Use the stock selector image and turn the tracked scene and HUD views into the contact.
            // The HUD camera lives in its own coordinate frame in game.
            var flight = SceneSingleton<FlightHud>.i;
            if (flight == null || flight.transform.Find("targetDesignator") != designator.transform)
            {
                report.Add("CombatHUD's selection image did not match the NOVR flight HUD selector.");
                return false;
            }

            gazeSelector = designator.gameObject.AddComponent<NOVRTargetDesignatorBehavior>();
            var hudCamera = new GameObject("Contact test HUD camera").AddComponent<Camera>();
            hudCamera.enabled = false;
            APIBus.SyntheticHudCamera = hudCamera;
            HUDUnitMarker? competing = null;
            try
            {
                camera.transform.rotation = Quaternion.Euler(-10f, 32f, 5f);
                var gaze = Quaternion.Euler(-10f, 40f, 5f);
                hudCamera.transform.SetPositionAndRotation(new Vector3(.25f, .15f, -.1f), gaze);
                var eye = hudCamera.transform;
                var amplified = Quaternion.SlerpUnclamped(Quaternion.identity, gaze,
                    ModConfiguration.Instance.TargetDesignatorOvershoot.Value) * Vector3.forward;
                var expected = eye.position + amplified * HudCueProjection.Radius;
                var sceneRay = camera.transform.TransformDirection(eye.InverseTransformDirection(amplified));
                camera.transform.position = marker.unit.GlobalPosition().ToLocalPosition() - sceneRay * 1000f;

                var filter = SceneSingleton<TargetListSelector>.i;
                var other = Array.Find(FindObjectsByType<Building>(FindObjectsSortMode.InstanceID),
                    building => building != marker.unit && !building.disabled &&
                                building.NetworkHQ == aircraft.NetworkHQ && !filter.CheckExclusions(building));
                if (other == null) return false;
                var otherImage = Instantiate(marker.image.gameObject).GetComponent<Image>();
                competing = new HUDUnitMarker(other, otherImage);
                competing.image.enabled = true;
                competing.image.transform.position = eye.position + Quaternion.Euler(0f, 3f, 0f) * amplified * HudCueProjection.Radius;
                markers(combat).Insert(0, competing);
                lookup(combat).Add(other, competing);

                var lateUpdate = AccessTools.Method(typeof(NOVRTargetDesignatorBehavior), "LateUpdate");
                selected.Clear();
                marker.selected = false;
                setting.Value = true;
                marker.UpdatePosition(aircraft.NetworkHQ, camera.transform.GlobalPosition(), camera.transform.forward);
                lateUpdate.Invoke(gazeSelector, null);
                var renderAligned = Vector3.Distance(designator.transform.position, expected) < .01f;
                var dot = marker.image.GetComponentInChildren<ContactSelectionDot>();
                var previewed = dot != null && dot.isActiveAndEnabled && competing.image.isActiveAndEnabled;
                designator.transform.position = eye.position + Vector3.forward * HudCueProjection.Radius;
                select.Invoke(combat, new object[] { false });
                var acquiredByDiamond = selected.Count == 1 && selected[0] == marker.unit;
                var refreshed = Vector3.Distance(designator.transform.position, expected) < .01f;
                competing.image.enabled = false;
                lateUpdate.Invoke(gazeSelector, null);
                var previewCleared = dot != null && !dot.enabled;
                report.Add($"Amplified diamond centered={renderAligned}, selector refreshed={refreshed}, correct contact previewed={previewed}, previewed contact acquired={acquiredByDiamond}, preview cleared={previewCleared}.");
                return flat && !broken && recovered && !offAxis && linear && flatAfterPatch &&
                       renderAligned && refreshed && previewed && acquiredByDiamond && previewCleared;
            }
            finally
            {
                competing?.RemoveIcon();
                gazeSelector.enabled = false;
                Destroy(gazeSelector);
                Destroy(hudCamera.gameObject);
                APIBus.SyntheticHudCamera = camera;
            }
        }
        finally
        {
            BootHandler.IsBooting = originalBooting;
            combat.drawUnitMarkers = originalDrawMarkers;
            markers(combat) = originalMarkers;
            targets(combat) = originalTargets;
            lookup(combat) = originalLookup;
            weaponTargets(aircraft.weaponManager) = originalWeaponTargets;
            designator.transform.SetPositionAndRotation(originalDesignatorPosition, originalDesignatorRotation);
        }
    }

    private IEnumerator CheckMapRespawn(Aircraft aircraft, GameplayUI gameplay)
    {
        var map = SceneSingleton<global::DynamicMap>.i;
        var button = AccessTools.Field(typeof(GameplayUI), "selectAircraftButton")?.GetValue(gameplay) as Button;
        if (map == null || button == null)
        {
            Finish(false, "The installed map or stock respawn button was unavailable.");
            yield break;
        }

        aircraft.DisableUnit();
        var deadline = Time.unscaledTime + 12;
        while (!aircraft.disabled && Time.unscaledTime < deadline) yield return null;
        map.Maximize();
        gameplay.ShowSelectAirbase();
        yield return null;
        if (!aircraft.disabled || !global::DynamicMap.mapMaximized || !button.isActiveAndEnabled)
        {
            Finish(false, "The disabled aircraft did not reach an active map respawn button.");
            yield break;
        }

        var camera = new GameObject("Respawn test HUD camera").AddComponent<Camera>();
        camera.enabled = false;
        APIBus.SyntheticHudCamera = camera;
        var canvas = button.GetComponentInParent<Canvas>().rootCanvas;
        canvas.gameObject.AddComponent<NOVRGameplayUIBehaviour>();
        var mapCanvas = map.maximizedMapCanvas;
        if (mapCanvas != canvas)
            mapCanvas.gameObject.AddComponent<NOVRGameplayUIBehaviour>();
        yield return null;
        Canvas.ForceUpdateCanvases();
        var cursor = new GameObject("Respawn test cursor").AddComponent<VrUiCursor>();
        cursor.enabled = false;
        var buttonRect = (RectTransform)button.transform;
        var point = buttonRect.TransformPoint(buttonRect.rect.center);
        camera.transform.rotation = Quaternion.LookRotation(point - camera.transform.position);
        var ray = new Ray(camera.transform.position, camera.transform.forward);
        var plane = VrCanvasHitTester.RaycastCanvasPlanes(ray, out var canvasHit);
        var results = new List<RaycastResult>();
        foreach (var raycaster in canvas.GetComponentsInChildren<GraphicRaycaster>())
            raycaster.Raycast(new PointerEventData(EventSystem.current) { position = camera.WorldToScreenPoint(point) }, results);
        File.WriteAllText(Path.Combine(_output, "map-respawn.txt"),
            $"canvas {canvas.name}, {canvas.isActiveAndEnabled}, ray {VrCanvasHitTester.DebugRaycast(canvas, ray)}, hit {canvasHit.Canvas?.name}, graphics {canvasHit.HasGraphic}\n" +
            $"button {button.name}, camera {camera.transform.position}, point {point}, screen {camera.WorldToScreenPoint(point)}, button graphic {button.targetGraphic?.depth}/{button.targetGraphic?.raycastTarget}/{button.targetGraphic?.canvasRenderer.cull}\n" +
            string.Join("\n", results.ConvertAll(result => result.gameObject.name)));
        var clicked = plane && canvasHit.Canvas != null && cursor.ClickMapButton(canvasHit.Canvas,
            camera.WorldToScreenPoint(canvasHit.WorldPoint), gazeActive: true, fromSelect: false);
        yield return null;
        var opened = FindFirstObjectByType<AircraftSelectionMenu>() != null;
        Finish(clicked && opened, $"After disabling the aircraft, map ray hit={plane}, trigger click={clicked}, aircraft selection opened={opened}.");
    }

    private IEnumerator CaptureStockHudStartup()
    {
        yield return new WaitForSecondsRealtime(1);
        if (SceneSingleton<global::DynamicMap>.i is { } map)
            map.gameObject.SetActive(false);
        yield return new WaitForEndOfFrame();

        var mode = SceneSingleton<HUDModeManager>.i;
        var root = SceneSingleton<PhysicalHUDRoot>.i;
        if (mode == null || root == null || !mode.IsPhysical3D || root.LoadingScreen == null)
        {
            Finish(false, "Stock Physical3D HUD startup was unavailable.");
            yield break;
        }

        var loading = root.LoadingScreen;
        var boot = FindFirstObjectByType<BootHandler>();
        var throttle = AccessTools.Method(typeof(BootHandler), "OnThrottleInit");
        var coldStart = boot != null && BootHandler.IsBooting && throttle != null;
        var trigger = coldStart ? "stock cold-start throttle callback" : "stock HUD startup replay";
        var frames = Path.Combine(_output, "hud-startup");
        var hudFrames = Path.Combine(_output, "hud-startup-layer");
        Directory.CreateDirectory(frames);
        Directory.CreateDirectory(hudFrames);
        var target = root.HUDOverlayCamera?.targetTexture;
        var layer = target == null ? null : new Texture2D(target.width, target.height, TextureFormat.RGB24, false);
        var timeline = new List<string> { "frame\tseconds\thud_animation" };
        var start = Time.unscaledTime;
        var sampleAt = start;
        var sawAnimation = false;
        var triggered = false;
        var endedAt = float.PositiveInfinity;
        while (Time.unscaledTime - start < 22 && Time.unscaledTime < endedAt + .8f)
        {
            yield return new WaitForEndOfFrame();
            var now = Time.unscaledTime;
            if (now < sampleAt) continue;
            sampleAt = now + .049f;
            var playing = loading.IsPlaying;
            if (playing) sawAnimation = true;
            else if (sawAnimation && float.IsPositiveInfinity(endedAt)) endedAt = now;
            var name = $"frame-{timeline.Count - 1:D4}.jpg";
            var capture = ScreenCapture.CaptureScreenshotAsTexture();
            File.WriteAllBytes(Path.Combine(frames, name), capture.EncodeToJPG(85));
            Destroy(capture);
            if (layer != null && target != null)
            {
                var previous = RenderTexture.active;
                RenderTexture.active = target;
                layer.ReadPixels(new Rect(0, 0, target.width, target.height), 0, 0);
                RenderTexture.active = previous;
                File.WriteAllBytes(Path.Combine(hudFrames, name), layer.EncodeToJPG(88));
            }
            timeline.Add($"{name}\t{(now - start).ToString("F3", CultureInfo.InvariantCulture)}\t{(playing ? 1 : 0)}");
            if (triggered || now - start < .5f) continue;
            triggered = true;
            if (coldStart)
                throttle!.Invoke(boot, new object[] { false });
            else
                loading.PlayStartupAnimation(destroyCancellationToken).Forget();
        }
        if (layer != null) Destroy(layer);
        File.WriteAllLines(Path.Combine(frames, "timeline.tsv"), timeline);
        Finish(sawAnimation && !float.IsPositiveInfinity(endedAt),
            $"Captured {timeline.Count - 1} stock Physical3D frames using {trigger}. HUD animation ran: {sawAnimation}.");
    }

    private IEnumerator CaptureNovrStartup(FlightHud flight)
    {
        var frames = Path.Combine(_output, "hud-startup");
        Directory.CreateDirectory(frames);
        var timeline = new List<string> { "frame\tseconds\thud_animation" };
        var group = flight.GetComponent<CanvasGroup>();
        var baselineAlpha = group != null ? group.alpha : 1f;
        var tape = flight.transform.Find("HUDCenter/compass/NOVR Bearing Tape");
        var finalTapePosition = tape != null ? tape.localPosition : Vector3.zero;
        var animation = StartCoroutine(BootHandlerPatch.ReplayForDiagnostics(this));
        var start = Time.unscaledTime;
        var sampleAt = start;
        var sawProgress = false;
        var sawMovement = false;
        while (Time.unscaledTime - start < 4.6f)
        {
            yield return new WaitForEndOfFrame();
            var now = Time.unscaledTime;
            if (now < sampleAt) continue;
            sampleAt = now + .049f;
            var playing = flight.transform.Find("NOVR_HudBootProgress") != null;
            sawProgress |= playing;
            sawMovement |= playing && tape != null && BootHandlerPatch.InstrumentDeployment(tape) < .95f &&
                           Vector3.Distance(tape.localPosition, finalTapePosition) > .01f;
            var name = $"frame-{timeline.Count - 1:D4}.jpg";
            var capture = ScreenCapture.CaptureScreenshotAsTexture();
            File.WriteAllBytes(Path.Combine(frames, name), capture.EncodeToJPG(85));
            Destroy(capture);
            timeline.Add($"{name}\t{(now - start).ToString("F3", CultureInfo.InvariantCulture)}\t{(playing ? 1 : 0)}");
        }
        yield return animation;
        File.WriteAllLines(Path.Combine(frames, "timeline.tsv"), timeline);
        group = flight.GetComponent<CanvasGroup>();
        var restored = group != null && Mathf.Approximately(group.alpha, baselineAlpha) &&
                       flight.transform.Find("NOVR_HudBootProgress") == null;
        Finish(sawProgress && sawMovement && restored, $"NOVR startup replay: {timeline.Count - 1} frames. " +
            $"Overlay appeared: {sawProgress}, bearing moved: {sawMovement}, HUD restored: {restored}.");
    }

    private static string? SelectBombMount(AircraftSelectionMenu chooser)
    {
        var optionsField = AccessTools.Field(typeof(WeaponSelector), "dropdownOptions");
        if (optionsField == null) return null;
        foreach (var selector in chooser.GetComponentsInChildren<WeaponSelector>(true))
        {
            if (optionsField.GetValue(selector) is not IList options) continue;
            foreach (var entry in options)
            {
                if (entry == null || AccessTools.Field(entry.GetType(), "Item2")?.GetValue(entry) is not WeaponMount mount ||
                    mount.info == null || !mount.info.bomb) continue;
                selector.SetValue(mount);
                return mount.name;
            }
        }

        return null;
    }

    private IEnumerator CaptureStockGun(Aircraft aircraft, string startupStatus)
    {
        var combat = SceneSingleton<CombatHUD>.i;
        var gun = aircraft.weaponStations.Find(station => station.WeaponInfo != null &&
            station.WeaponInfo.boresight && !station.WeaponInfo.bomb);
        if (combat == null || gun == null)
        {
            Finish(false, startupStatus + " No active gun station was available.");
            yield break;
        }

        File.AppendAllText(Path.Combine(_output, "mission-progress.txt"), "\nAirborne stations: " +
            string.Join(", ", aircraft.weaponStations.ConvertAll(station =>
                $"{station.WeaponInfo?.weaponName} (bomb={station.WeaponInfo?.bomb})")));
        if (Environment.GetEnvironmentVariable("NOVR_HUD_TEST_PROFILE") is "mission-layout" or "mission-gear")
        {
            yield return CaptureNovrGun(combat, gun, startupStatus, false);
            yield break;
        }
        combat.ShowWeaponStation(gun);
        yield return new WaitForEndOfFrame();
        var state = AccessTools.Field(typeof(CombatHUD), "weaponState")?.GetValue(combat) as PhysicalHUDBoresightState;
        var cue = state == null ? null :
            AccessTools.Field(typeof(PhysicalHUDBoresightState), "boresightCrosshair")?.GetValue(state) as Renderer;
        var camera = SceneSingleton<PhysicalHUDRoot>.i?.HUDOverlayCamera;
        var target = camera != null ? camera.targetTexture : null;
        if (cue == null || target == null)
        {
            Finish(false, startupStatus + $" No stock Physical3D cross or render texture (state {state?.name}, camera {camera?.name}).");
            yield break;
        }

        Time.timeScale = 0;
        var original = cue.forceRenderingOff;
        if (!cue.enabled || original)
        {
            Finish(false, startupStatus + " The game disabled its gun cross.");
            yield break;
        }

        Color32[] before, hidden, after;
        try
        {
            yield return null;
            yield return new WaitForEndOfFrame();
            before = CaptureStockTarget(target, "stock-gun-visible");
            SaveMissionFrame("stock-gun-cockpit");

            cue.forceRenderingOff = true;
            yield return null;
            yield return new WaitForEndOfFrame();
            hidden = CaptureStockTarget(target, "stock-gun-hidden");

            cue.forceRenderingOff = original;
            yield return null;
            yield return new WaitForEndOfFrame();
            after = CaptureStockTarget(target, "stock-gun-restored");
        }
        finally
        {
            cue.forceRenderingOff = original;
            Time.timeScale = 1;
        }

        var changed = 0;
        int left = target.width, right = -1, bottom = target.height, top = -1;
        for (int i = 0; i < before.Length; i++)
        {
            var baseline = hidden[i];
            if (before[i].g - baseline.g < 12 || after[i].g - baseline.g < 12 ||
                Mathf.Abs(before[i].g - after[i].g) > 8) continue;
            changed++;
            left = Mathf.Min(left, i % target.width);
            right = Mathf.Max(right, i % target.width);
            bottom = Mathf.Min(bottom, i / target.width);
            top = Mathf.Max(top, i / target.width);
        }

        var centered = left > target.width / 3 && right < target.width * 2 / 3 &&
                       bottom > target.height / 3 && top < target.height * 2 / 3;
        var result = startupStatus +
            $" Stock gun visibility difference: {changed} pixels, bounds ({left},{bottom}) to ({right},{top}) in {target.width}x{target.height}.";
        File.WriteAllText(Path.Combine(_output, "stock-gun-result.txt"), result);
        if (changed < 4 || !centered)
        {
            Finish(false, result);
            yield break;
        }

        var stockBombPassed = false;
        yield return CaptureStockBomb(combat, aircraft, passed => stockBombPassed = passed);
        if (Environment.GetEnvironmentVariable("NOVR_HUD_TEST_PROFILE") == "mission-stock")
        {
            Finish(stockBombPassed, result + $" Stock bombing checks passed: {stockBombPassed}.");
            yield break;
        }

        Time.timeScale = 0;
        yield return CaptureNovrGun(combat, gun, result + $" Stock bombing checks passed: {stockBombPassed}.", stockBombPassed);
    }

    private IEnumerator CaptureStockBomb(CombatHUD combat, Aircraft aircraft, Action<bool> complete)
    {
        var statusPath = Path.Combine(_output, "stock-bomb-state.txt");
        complete(false);
        var station = aircraft.weaponStations.Find(candidate => candidate.WeaponInfo != null && candidate.WeaponInfo.bomb);
        if (station == null)
        {
            File.WriteAllText(statusPath, "No bomb station mounted by the stock aircraft picker.");
            yield break;
        }

        combat.ShowWeaponStation(station);
        yield return new WaitForSecondsRealtime(2);
        yield return new WaitForEndOfFrame();
        var state = AccessTools.Field(typeof(CombatHUD), "weaponState")?.GetValue(combat) as PhysicalHUDBombingState;
        var camera = SceneSingleton<PhysicalHUDRoot>.i?.HUDOverlayCamera;
        var target = camera != null ? camera.targetTexture : null;
        if (state == null || target == null)
        {
            File.WriteAllText(statusPath, "No stock Physical3D bombing display or target.");
            yield break;
        }

        var ccip = AccessTools.Field(typeof(PhysicalHUDBombingState), "ccipPipper")?.GetValue(state) as Renderer;
        var ccrp = AccessTools.Field(typeof(PhysicalHUDBombingState), "ccrpAlignmentBar")?.GetValue(state) as Renderer;
        var targets = AccessTools.Field(typeof(CombatHUD), "targetList")?.GetValue(combat) as List<Unit>;
        File.WriteAllText(statusPath, $"CCIP active={ccip != null && ccip.enabled && ccip.gameObject.activeInHierarchy}\n");
        SaveMissionFrame("stock-ccip-cockpit");
        var ccipPixels = 0;
        yield return CaptureStockCue(target, ccip, "stock-ccip", count => ccipPixels = count);
        File.AppendAllText(statusPath, $"CCIP pipper pixels: {ccipPixels}\n");

        // Give the stock HUD one known, stationary scene reference in the
        // disposable offline scenario. No game targeting logic is replaced.
        var reference = _airStartReference != null ? _airStartReference : FindStockBombReference(aircraft);
        if (targets == null || reference == null)
        {
            File.AppendAllText(statusPath, "No known scene reference ahead and below for CCRP.\n");
            yield break;
        }

        _bombReference = reference;
        var previous = targets.ToArray();
        try
        {
            targets.Clear();
            targets.Add(reference);
            yield return null;
            yield return new WaitForEndOfFrame();
            File.AppendAllText(statusPath, $"CCRP reference={reference.name}, bar active={ccrp != null && ccrp.enabled && ccrp.gameObject.activeInHierarchy}\n");
            SaveMissionFrame("stock-ccrp-cockpit");
            var ccrpPixels = 0;
            yield return CaptureStockCue(target, ccrp, "stock-ccrp", count => ccrpPixels = count);
            File.AppendAllText(statusPath, $"CCRP alignment bar pixels: {ccrpPixels}\n");
            complete(ccipPixels >= 4 && ccrpPixels >= 4);
        }
        finally
        {
            targets.Clear();
            targets.AddRange(previous);
        }
    }

    private static Unit? FindStockBombReference(Aircraft aircraft)
    {
        Unit? selected = null;
        var hq = aircraft.NetworkHQ;
        if (hq == null) return null;
        var heading = Vector3.ProjectOnPlane(aircraft.transform.forward, Vector3.up).normalized;
        var origin = aircraft.GlobalPosition();
        var best = float.PositiveInfinity;
        foreach (var candidate in FindObjectsByType<Building>(FindObjectsSortMode.InstanceID))
        {
            if (candidate.disabled || !hq.TryGetKnownPosition(candidate, out var known)) continue;
            var delta = known - origin;
            var horizontal = Vector3.ProjectOnPlane(delta, Vector3.up);
            var ahead = Vector3.Dot(horizontal, heading);
            if (delta.y >= 0 || ahead < 500 || ahead / horizontal.magnitude < .95f) continue;
            var score = Mathf.Abs(ahead - 2500) + (horizontal - heading * ahead).magnitude * 4;
            if (score >= best) continue;
            best = score;
            selected = candidate;
        }
        return selected;
    }

    private IEnumerator CaptureStockCue(RenderTexture target, Renderer? cue, string name, Action<int> complete)
    {
        complete(0);
        if (cue == null || !cue.enabled || !cue.gameObject.activeInHierarchy || cue.forceRenderingOff) yield break;
        var timeScale = Time.timeScale;
        Time.timeScale = 0;
        try
        {
            yield return null;
            yield return new WaitForEndOfFrame();
            var visible = CaptureStockTarget(target, name + "-visible");
            cue.forceRenderingOff = true;
            yield return null;
            yield return new WaitForEndOfFrame();
            var hidden = CaptureStockTarget(target, name + "-hidden");
            cue.forceRenderingOff = false;
            yield return null;
            yield return new WaitForEndOfFrame();
            var restored = CaptureStockTarget(target, name + "-restored");
            var count = 0;
            for (var i = 0; i < visible.Length; i++)
            {
                if (visible[i].g - hidden[i].g >= 12 && restored[i].g - hidden[i].g >= 12 &&
                    Mathf.Abs(visible[i].g - restored[i].g) <= 8) count++;
            }
            complete(count);
        }
        finally
        {
            cue.forceRenderingOff = false;
            Time.timeScale = timeScale;
        }
    }

    private Color32[] CaptureStockTarget(RenderTexture target, string name)
    {
        var previous = RenderTexture.active;
        RenderTexture.active = target;
        var pixels = new Texture2D(target.width, target.height, TextureFormat.RGB24, false);
        pixels.ReadPixels(new Rect(0, 0, target.width, target.height), 0, 0);
        pixels.Apply();
        RenderTexture.active = previous;
        File.WriteAllBytes(Path.Combine(_output, name + ".png"), pixels.EncodeToPNG());
        var colors = pixels.GetPixels32();
        Destroy(pixels);
        return colors;
    }

    // Set the initial state before the stock factory assembles the rigidbodies.
    // Restrict the one-shot change to the disposable mission's local player.
    private static void PrepareAirStart(Player player, ref GlobalPosition globalPosition, ref Quaternion rotation,
        ref Vector3 startingVel, ref Hangar? spawningHangar)
    {
        if (player == null || player != _airStartPlayer) return;
        _airStartPlayer = null;
        _groundSpawnAltitude = globalPosition.AsVector3().y;
        _airStartTime = Time.fixedTimeAsDouble;
        var heading = Vector3.ProjectOnPlane(rotation * Vector3.forward, Vector3.up).normalized;
        // Keep the carrier and nearby water in the same view for depth-resolve comparisons.
        // The normal Inverno route moves the camera inland next to a building.
        if (InlandBenchmark && Environment.GetEnvironmentVariable("NOVR_PERF_WATER") == "1")
        {
            float height = Environment.GetEnvironmentVariable("NOVR_LOW_SEA") == null ? 570 :
                Environment.GetEnvironmentVariable("NOVR_SIMULATED_STEAM_LINK") != "1" ? 350 :
                Environment.GetEnvironmentVariable("NOVR_PERF_SURVEY") == "clearair" ? 295 : 260;
            globalPosition += Vector3.up * height - heading * 3600;
            rotation = Quaternion.LookRotation(heading + Vector3.up * .015f, Vector3.up);
            startingVel = heading * 100;
            spawningHangar = null;
            _airStartReference = null;
            return;
        }
        var hq = player.HQ;
        var spawnOffset = Vector3.up * 500;
        _airStartReference = null;
        var closest = float.PositiveInfinity;
        if (hq != null)
        {
            foreach (var building in FindObjectsByType<Building>(FindObjectsSortMode.InstanceID))
            {
                if (building.disabled || building.NetworkHQ != hq || !hq.TryGetKnownPosition(building, out var known))
                    continue;
                var offset = known - globalPosition;
                var horizontal = Vector3.ProjectOnPlane(offset, Vector3.up);
                if (horizontal.sqrMagnitude >= closest) continue;

                // Keep the normal runway heading while placing a real, known
                // reference ahead of the gear-up aircraft for the CCRP case.
                closest = horizontal.sqrMagnitude;
                _airStartReference = building;
                spawnOffset = horizontal - heading * 2800 + Vector3.up * (500 + Mathf.Max(0, offset.y));
            }
        }
        // The close route also serves as the control with stock ambient occlusion.
        if (InlandBenchmark && Environment.GetEnvironmentVariable("NOVR_INLAND_CLOSE") == "1")
            spawnOffset.y -= 260;
        else if (InlandBenchmark && Environment.GetEnvironmentVariable("NOVR_LOW_INLAND") != null)
            spawnOffset.y -= 165;
        globalPosition += spawnOffset;
        rotation = Quaternion.LookRotation(heading + Vector3.up * .035f, Vector3.up);
        startingVel = heading * 100;
        spawningHangar = null;
    }

    private void SaveMissionFrame(string name)
    {
        var capture = ScreenCapture.CaptureScreenshotAsTexture();
        File.WriteAllBytes(Path.Combine(_output, name + ".png"), capture.EncodeToPNG());
        Destroy(capture);
    }
}

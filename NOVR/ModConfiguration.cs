using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using BepInEx.Configuration;
using UnityEngine;

namespace NOVR;

public class ModConfiguration
{
    public static ModConfiguration Instance;
    

    public readonly ConfigFile Config;
    internal readonly ConfigEntry<string> InstrumentLayout;
    public readonly ConfigEntry<float> TargetDesignatorOvershoot;
    public readonly ConfigEntry<bool> EnableNativeMenuUi;
    public readonly ConfigEntry<float> NativeMenuScale;
    public readonly ConfigEntry<float> NativeMenuDistance;
    public readonly ConfigEntry<float> NativeMenuHeightOffset;
    public readonly ConfigEntry<float> ZoomSpeed;
    public readonly ConfigEntry<float> MaximumZoom;
    public readonly ConfigEntry<bool> InstantZoomOut;
    public readonly ConfigEntry<string> CursorInputMode;
    public readonly ConfigEntry<bool> MouseCursorFollowsHead;
    public readonly ConfigEntry<bool> EnableNativeMenuEnvironment;
    public readonly ConfigEntry<bool> EnableExperimentalSteamVrControllerProfiles;
    public readonly ConfigEntry<bool> LogXrStartupDiagnostics;
    public readonly ConfigEntry<bool> FrameProfiling;
    public readonly ConfigEntry<bool> VerboseDiagnostics;
    public readonly ConfigEntry<bool> MergeCockpitPostProcessing;
    public readonly ConfigEntry<bool> SkipCockpitDepthCopy;
    public readonly ConfigEntry<bool> CockpitOcclusion;
    public readonly ConfigEntry<bool> CockpitCoverage;
    public readonly ConfigEntry<bool> TileTerrain;
    public readonly ConfigEntry<bool> TileScenery;
    public readonly ConfigEntry<bool> TileSolar;
    public readonly ConfigEntry<bool> LateTerrain;
    public readonly ConfigEntry<bool> CacheTerrain;
    public readonly ConfigEntry<bool> DistantTerrainLod;
    public readonly ConfigEntry<bool> PrimeTerrain;
    public readonly ConfigEntry<bool> SimplifyTerrainNormals;
    public readonly ConfigEntry<bool> StereoVegetation;
    public readonly ConfigEntry<bool> ClearAirOcclusion;
    public readonly ConfigEntry<bool> CopyWorldDepth;
    public readonly ConfigEntry<bool> FixedCloudSamples;
    public readonly ConfigEntry<bool> MonoClouds;
    public readonly ConfigEntry<bool> ReconstructClouds;
    public readonly ConfigEntry<bool> HorizontalCloudSharing;
    public readonly ConfigEntry<bool> SparseCloudSamples;
    public readonly ConfigEntry<bool> CropCloudViewport;
    public readonly ConfigEntry<bool> SkipEmptyDecals;
    public readonly ConfigEntry<bool> SkipWorldColorCopy;
    public readonly ConfigEntry<bool> SinglePassHud;
    public readonly ConfigEntry<float> CockpitHeadForwardOffset;
    public readonly ConfigEntry<float> CockpitHeadRightOffset;
    public readonly ConfigEntry<KeyCode> RecenterShortcut;
    public readonly ConfigEntry<bool> ShowRecenterInPauseMenu;
    public readonly ConfigEntry<bool> SavePositionTrigger;
    public readonly ConfigEntry<float> MapClickMaxRadius;
    public readonly ConfigEntry<float> HudMinimapOpacity;
    public readonly ConfigEntry<bool> ShowHmdPitchLadder;
    public readonly ConfigEntry<bool> WorldSpaceContactIcons;
    public readonly ConfigEntry<bool> LinearContactDepth;
    public readonly ConfigEntry<float> VisorPitchOpacity;
    public readonly ConfigEntry<float> VisorPitchWidth;
    public readonly ConfigEntry<bool> PitchDeclutter;
    public readonly ConfigEntry<float> VisorDistance;
    public readonly ConfigEntry<float> RenderScale;

    private readonly Dictionary<string, (ConfigEntry<float> Forward, ConfigEntry<float> Right)> _perPlaneEntries = new();

    public ModConfiguration(ConfigFile config)
    {
        Instance = this;

        Config = config;
        InstrumentLayout = config.Bind("HUD", "Instrument Layout", "", "Saved VR HUD editor layout. Empty restores NOVR defaults.");
        VrUi.SpecialBehavior.HudLayouts.Load(InstrumentLayout.Value);
        TargetDesignatorOvershoot = config.Bind(
            "General",
            "Target Designator Overshoot",
            1.2f,
            "Angular gain for the target designator and visor instruments. Set to 1.0 for unamplified head rotation.");

        EnableNativeMenuUi = config.Bind(
            "Experimental",
            "Enable Native Menu UI",
            true,
            "Use NOVR's native VR menu UI for non-flight menus. Disable to fall back to the existing patched game UI.");

        NativeMenuScale = config.Bind(
            "Experimental",
            "Native Menu Scale",
            1.25f,
            "Size multiplier for NOVR's native VR menu UI. Values from 0.75 to 2.0 are supported.");

        NativeMenuDistance = config.Bind(
            "Experimental",
            "Native Menu Distance",
            3.0f,
            "Distance in meters from the headset when NOVR's native VR menu UI is opened or recentered. Values from 1.5 to 6.0 are supported.");

        NativeMenuHeightOffset = config.Bind(
            "Experimental",
            "Native Menu Height Offset",
            0.0f,
            "Vertical offset in meters applied when NOVR's native VR menu UI is opened or recentered. Values from -0.25 to 1.0 are supported.");

        ZoomSpeed = config.Bind(
            "VR Zoom",
            "Zoom Speed",
            2.0f,
            new ConfigDescription(
                "How quickly headset magnification changes while Zoom View is held, in magnification units per second.",
                new AcceptableValueRange<float>(0.1f, 20.0f)));

        MaximumZoom = config.Bind(
            "VR Zoom",
            "Maximum Zoom",
            4.0f,
            new ConfigDescription(
                "Maximum binocular-style headset magnification.",
                new AcceptableValueRange<float>(1.0f, 10.0f)));

        InstantZoomOut = config.Bind(
            "VR Zoom",
            "Instant Zoom Out",
            false,
            "When enabled, any Zoom View out input immediately returns the headset view to 1x magnification.");
        CursorInputMode = config.Bind(
            "Experimental",
            "Cursor Input Mode",
            "Auto",
            "Selects input source for the VR UI cursor. 'Auto' = use controller if tracked, else mouse. 'Mouse' = always use mouse. 'Controller' = always use controller ray.");
        MouseCursorFollowsHead = config.Bind(
            "Experimental",
            "Mouse Cursor Follows Head",
            false,
            "When enabled, the mouse-driven VR cursor is aimed relative to where you are looking, so turning your head moves it. " +
            "When disabled, it is aimed relative to your seat and only moves when the mouse moves. Has no effect on the controller laser.");

        EnableNativeMenuEnvironment = config.Bind(
            "Experimental",
            "Enable Native Menu Environment",
            false,
            "Show an experimental 3D native menu environment using real game preview assets.");

        EnableExperimentalSteamVrControllerProfiles = config.Bind(
            "Experimental",
            "Enable Experimental SteamVR Controller Profiles",
            false,
            "Deprecated: controller interaction profiles (Index, Vive, Oculus/Meta Touch, Khronos Simple) are now always registered before VR startup; this setting has no effect.");

        LogXrStartupDiagnostics = config.Bind(
            "Diagnostics",
            "Log XR Startup Diagnostics",
            false,
            "Log read-only XR loader, OpenXR runtime, subsystem, and input device state during VR startup.");

        FrameProfiling = config.Bind(
            "Diagnostics",
            "Frame Profiling",
            false,
            "Log frame percentiles, garbage collections and available Unity CPU/GPU timings every twelve seconds.");

        VerboseDiagnostics = config.Bind(
            "Diagnostics",
            "Verbose Diagnostics",
            false,
            "When enabled, NOVR emits per-frame and per-second diagnostic logs " +
            "(controller laser dumps, controller input pose dumps, cursor mode dumps, " +
            "asset-cache waiting messages). Disabled by default for performance — " +
            "enable only when troubleshooting.");

        MergeCockpitPostProcessing = config.Bind(
            "Performance",
            "Merge Cockpit Post Processing",
            true,
            "Apply the stock PP volumes on the cockpit camera between HUD layers. Disable for mods adding renderers to the PP layer.");

        CockpitOcclusion = config.Bind(
            "Performance",
            "Experimental Cockpit Occlusion",
            false,
            "Draw the stock opaque instrument panel into world depth to avoid shading hidden scenery in multipass D3D11. Requires merged cockpit post processing.");

        CockpitCoverage = config.Bind(
            "Performance",
            "Experimental Cockpit Coverage",
            false,
            "Draw opaque cockpit depth before the world in D3D11 multipass XR. Requires merged cockpit post processing. Disable Experimental Cockpit Occlusion first. Leave off with custom cockpits.");

        SkipCockpitDepthCopy = config.Bind(
            "Performance",
            "Skip Cockpit Depth Copy",
            false,
            "Experimental. Skip the inherited depth texture copy on the merged XR cockpit. Leave off for custom cockpit shaders that sample scene depth.");

        StereoVegetation = config.Bind(
            "Performance",
            "Stereo Vegetation",
            false,
            "Use both XR eyes when culling cockpit vegetation. Restores missing trees near view edges and may increase GPU cost.");

        ClearAirOcclusion = config.Bind(
            "Performance",
            "Experimental Clear Air Occlusion",
            false,
            "Skip world ambient occlusion in clear XR flight while retaining early depth. Nearby scenery without colliders may lose contact shading.");

        CopyWorldDepth = config.Bind(
            "Performance",
            "Experimental World Depth Copy",
            false,
            "With Clear Air Occlusion active in Direct3D 11 XR at 2x MSAA, resolve opaque depth for clouds and water. Cockpit masking retains the separate depth pass. Disable if you see shimmering ridges or water artifacts.");

        TileTerrain = config.Bind(
            "Performance",
            "Experimental Terrain Tiles",
            false,
            "Split supported stock terrain into cullable tiles on Direct3D 11 in XR. Requires about 162 MiB on Heartland or 184 MiB on Inverno Highlands in extra mesh buffers plus temporary build memory.");

        TileScenery = config.Bind(
            "Performance",
            "Experimental Scenery Tiles",
            false,
            "Split Inverno Highlands roads and fields for XR culling. Requires Experimental Terrain Tiles. Adds about 38 MiB of mesh buffers plus temporary build memory.");

        TileSolar = config.Bind(
            "Performance",
            "Experimental Solar Tiles",
            false,
            "Split the Inverno Highlands solar farm for XR culling. Requires Experimental Terrain Tiles. Adds about 63 MiB of mesh buffers plus temporary build memory.");

        LateTerrain = config.Bind(
            "Performance",
            "Experimental Late Terrain",
            false,
            "Draw terrain tiles after most opaque scenery to avoid shading hidden ground. Requires Experimental Terrain Tiles. Overlapping surfaces may change at equal depth.");

        CacheTerrain = config.Bind(
            "Performance",
            "Experimental Distant Terrain Cache",
            false,
            "Cache Inverno terrain colour beyond 10 km. Requires Terrain Tiles and Late Terrain. Adds 43 MiB plus temporary buffers. Distant snow and lighting may look different.");

        SimplifyTerrainNormals = config.Bind(
            "Performance",
            "Experimental Terrain Normals",
            false,
            "Use the terrain normal map for ambient occlusion while retaining detailed surface shading. Requires the Inverno distant terrain cache. Close contact shadows may differ.");

        DistantTerrainLod = config.Bind(
            "Performance",
            "Experimental Distant Terrain Geometry",
            false,
            "Simplify Inverno terrain beyond 51 km in both eyes. Requires Terrain Tiles, Late Terrain, Distant Terrain Cache and TerrainLod.dll beside NOVR.dll. Enable before loading the map. Adds about 9 MiB of index buffers.");

        PrimeTerrain = config.Bind(
            "Performance",
            "Experimental Terrain Depth",
            false,
            "Draw nearby Inverno terrain depth before opaque scenery in the XR cockpit. Requires Experimental Distant Terrain Cache.");

        MonoClouds = config.Bind(
            "Performance",
            "Experimental Mono Clouds",
            false,
            "Trace High clouds from the midpoint with per-eye depth in D3D11 cockpit VR. Cloud Reconstruction shares open sky. Without it both eyes trace the full grid.");

        FixedCloudSamples = config.Bind(
            "Performance",
            "Experimental Fixed Cloud Samples",
            false,
            "Keep sparse cloud rays on the same grid each frame. May reduce shimmer around terrain at the cost of fine cloud detail.");

        ReconstructClouds = config.Bind(
            "Performance",
            "Experimental Cloud Reconstruction",
            false,
            "Reuse shared sky on the High cloud grid in D3D11 multipass cockpit VR. Requires matching CloudReplay.dll beside NOVR.dll.");

        HorizontalCloudSharing = config.Bind(
            "Performance",
            "Experimental Horizontal Cloud Sharing",
            false,
            "Reuse overlapping sky across parallel eyes with different horizontal fields of view on the full High cloud grid. Requires Cloud Reconstruction and a matching CloudReplay.dll. May soften cloud edges.");

        SparseCloudSamples = config.Bind(
            "Performance",
            "Experimental Sparse Cloud Samples",
            false,
            "With Cloud Reconstruction, trace one quarter of the High grid. Faster but can cause blocky edges, shimmer and trails.");

        CropCloudViewport = config.Bind(
            "Performance",
            "Crop Oversized Cloud Viewport",
            true,
            "Limit cloud raymarching to the active eye area on oversized Direct3D 11 multipass cockpit targets.");

        SkipEmptyDecals = config.Bind(
            "Performance",
            "Skip Empty Decal Passes",
            true,
            "Avoid decal buffers when the XR cockpit view has no mesh decals or projector groups.");

        SkipWorldColorCopy = config.Bind(
            "Performance",
            "Skip Redundant Cockpit World Color Copy",
            true,
            "Skip the inherited opaque color copy on the XR world camera in cockpit view. " +
            "The canopy keeps its own copy. Disable if another mod samples _CameraOpaqueTexture in the world pass.");

        SinglePassHud = config.Bind(
            "Performance",
            "Draw HUD Without Extra Cameras",
            true,
            "Draw the VR HUD and menu layers in one URP Render Graph pass at the end of the game's camera " +
            "stack instead of through two extra overlay cameras. Required on Nuclear Option 0.35 / Unity 6: " +
            "the overlay cameras still render there, but nothing they draw reaches the headset, so turning " +
            "this off hides the HUD and every VR menu.");

        CockpitHeadForwardOffset = config.Bind(
            "Experimental",
            "Cockpit Head Forward Offset",
            0.08f,
            "Offset in meters applied to the cockpit head forward vector. Helps keep the ejection seat bars out of your face.");

        CockpitHeadRightOffset = config.Bind(
            "Experimental",
            "Cockpit Head Right Offset",
            0.0f,
            "Offset in meters applied to the cockpit head right vector. Moves you left (negative) or right (positive) to correct off-center seating.");

        RecenterShortcut = config.Bind(
            "Input",
            "Recenter Shortcut",
            KeyCode.F9,
            "Keyboard shortcut to recenter the VR view. For HOTAS users, map a joystick button to this key via external software.");

        ShowRecenterInPauseMenu = config.Bind(
            "Input",
            "Show Recenter In Pause Menu",
            true,
            "Add a 'RECENTER VIEW' button to the in-game pause menu while seated in a cockpit. Clicking it recenters the VR view immediately.");

        SavePositionTrigger = config.Bind(
            "Experimental",
            "Save Position For Current Aircraft",
            false,
            "Check this box to save the current Cockpit Head Forward/Right Offset values for the aircraft you're currently in. Automatically unchecks itself.");

        MapClickMaxRadius = config.Bind(
            "Map",
            "Click Max Radius",
            0.0375f,
            "Maximum normalized distance from the VR cursor to a map icon for the icon to be selectable on click. Distance is measured as a fraction of the map image's smaller dimension, so it stays consistent regardless of zoom level, HUD scale, or HMD resolution. Values from 0.0 to 0.5 are supported.");

        HudMinimapOpacity = config.Bind(
            "HUD",
            "Minimap Opacity",
            1.0f,
            "Opacity of the in-cockpit minimap (the small map in the HUD, not the full clickable map). " +
            "1.0 is fully opaque, 0.0 hides it completely. Applies only when the minimap is shown; the full map view is unaffected.");

        VisorDistance = config.Bind("HUD", "Visor Distance", 4f,
            new ConfigDescription("Distance in metres for visor instruments. 1000 restores distant focus.",
                new AcceptableValueRange<float>(2, 1000)));
        ShowHmdPitchLadder = config.Bind("HUD", "Show HMD Pitch Ladder", true,
            "Show the secondary pitch ladder that follows your head.");
        WorldSpaceContactIcons = config.Bind("HUD", "World-Space Contact Icons", true,
            "Use contact range to give HUD icons stereo depth while preserving their apparent size.");
        LinearContactDepth = config.Bind("HUD", "Linear Contact Depth", true,
            "Use 1% of contact range for depth instead of the square-root curve. Both are limited to 6–128 metres.");
        VisorPitchOpacity = config.Bind("HUD", "Visor Pitch Opacity", .72f,
            new ConfigDescription("Maximum opacity of the secondary pitch ladder. Set to zero for the nose ladder alone.",
                new AcceptableValueRange<float>(0, 1)));
        VisorPitchWidth = config.Bind("HUD", "Visor Pitch Width", .60f,
            new ConfigDescription("Horizontal span of the visor ladder relative to the nose ladder.",
                new AcceptableValueRange<float>(.4f, 1)));
        PitchDeclutter = config.Bind("HUD", "Pitch Declutter", true,
            "Leave gaps in the pitch ladder around flight instruments and the minimap.");

        RenderScale = config.Bind(
            "Performance",
            "URP Render Scale",
            1.0f,
            new ConfigDescription(
                "URP internal render resolution scale (0.5 to 1.2; scales OpenXR eye render targets directly for extra GPU headroom in VR). Applies immediately.",
                new AcceptableValueRange<float>(0.5f, 1.2f)));

        SavePositionTrigger.SettingChanged += (_, _) =>
        {
            if (!SavePositionTrigger.Value) return;
            SavePositionTrigger.Value = false;

            if (string.IsNullOrEmpty(Core.CurrentAircraftId))
            {
                Debug.LogWarning("[NOVR] Cannot save cockpit offset: no aircraft is currently active.");
                return;
            }

            SaveCurrentOffsetFor(Core.CurrentAircraftId, CockpitHeadForwardOffset.Value, CockpitHeadRightOffset.Value);
        };

        PreloadPerPlaneEntries();
    }

    private void PreloadPerPlaneEntries()
    {
        if (!File.Exists(Config.ConfigFilePath)) return;

        var inPerPlaneSection = false;
        foreach (var rawLine in File.ReadAllLines(Config.ConfigFilePath))
        {
            var line = rawLine.Trim();
            if (line.StartsWith("[") && line.EndsWith("]"))
            {
                inPerPlaneSection = line.Equals("[PerPlaneOffsets]");
                continue;
            }

            if (!inPerPlaneSection) continue;

            var equalsIndex = line.IndexOf('=');
            if (equalsIndex <= 0) continue;

            var key = line.Substring(0, equalsIndex).Trim();
            if (key.EndsWith("_Forward"))
            {
                GetOrCreatePlaneEntries(key.Substring(0, key.Length - "_Forward".Length));
            }
            else if (key.EndsWith("_Right"))
            {
                GetOrCreatePlaneEntries(key.Substring(0, key.Length - "_Right".Length));
            }
        }
    }

    private (ConfigEntry<float> Forward, ConfigEntry<float> Right) GetOrCreatePlaneEntries(string aircraftId)
    {
        if (_perPlaneEntries.TryGetValue(aircraftId, out var entries)) return entries;

        var forward = Config.Bind(
            "PerPlaneOffsets",
            $"{aircraftId}_Forward",
            float.NaN,
            "Saved Cockpit Head Forward Offset for this aircraft type. NaN means no value has been saved yet.");

        var right = Config.Bind(
            "PerPlaneOffsets",
            $"{aircraftId}_Right",
            float.NaN,
            "Saved Cockpit Head Right Offset for this aircraft type. NaN means no value has been saved yet.");

        entries = (forward, right);
        _perPlaneEntries[aircraftId] = entries;
        return entries;
    }

    public bool TryGetSavedOffset(string aircraftId, out float forward, out float right)
    {
        forward = 0f;
        right = 0f;
        if (string.IsNullOrEmpty(aircraftId)) return false;

        var entries = GetOrCreatePlaneEntries(aircraftId);
        if (float.IsNaN(entries.Forward.Value) || float.IsNaN(entries.Right.Value)) return false;

        forward = entries.Forward.Value;
        right = entries.Right.Value;
        return true;
    }

    public void SaveCurrentOffsetFor(string aircraftId, float forward, float right)
    {
        if (string.IsNullOrEmpty(aircraftId)) return;

        var entries = GetOrCreatePlaneEntries(aircraftId);
        entries.Forward.Value = forward;
        entries.Right.Value = right;
    }
}

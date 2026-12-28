# [Nuclear Option](https://store.steampowered.com/app/2168680/Nuclear_Option/) VR

NOVR is a reworked version of [UUVR](https://github.com/Raicuparta/uuvr) designed and optimized for Nuclear Option.

## User Installation

### Recommended: GUI installer

1. Close Nuclear Option before installing or updating the mod.
2. Download the latest installer from the [NOVR releases page](https://github.com/InfernoSuperNova/novr/releases/latest):
    - **Windows:** `NOVR.Installer-Win.exe`
    - **Linux/Proton:** `NOVR.Installer-Linux`
3. Run the installer directly.
    - On Linux, you may need to make it executable first: `chmod +x NOVR.Installer-Linux`.
4. If Nuclear Option is not found automatically, choose the game folder manually.
    - The selected folder must contain `NuclearOption_Data/Managed`.
5. Stable is selected by default each time. For testing, download an installer from the [RC release](https://github.com/InfernoSuperNova/novr/releases/tag/0.6.2-rc.2) and check **Include dev builds and release candidates**. This includes published `x.y.z-rc.N` and `x.y.z-dev.N` builds newer than stable. Check the version shown before clicking **Install** or **Repair / Update**. To return to stable, clear the checkbox and choose **Switch to stable**.
6. Launch Nuclear Option from Steam.

The installer can also update, repair, or uninstall NOVR after it is installed.

### What the installer does

The installer:

- Finds your Nuclear Option install.
- Installs BepInEx 5.x if it is missing.
- Downloads the latest NOVR release zip.
- Installs NOVR under `BepInEx/plugins/NOVR`. Stable 0.6.1 also uses `BepInEx/patchers/NOVR`. The self-contained installation instructions below apply from 0.6.2 RC2.
- Writes the installed NOVR version to `BepInEx/plugins/NOVR/version.txt`.
- On Linux/Proton, attempts to configure the `winhttp` Wine override needed by BepInEx.

Use BepInEx 5.x only. Do not use BepInEx 6.x unless the project explicitly says it is supported.

### Manual zip install

Use this only if the installer does not work for your setup.

1. Close Nuclear Option.
2. Install [BepInEx 5.x](https://github.com/BepInEx/BepInEx/releases/latest) into the Nuclear Option game folder.
    - After installing BepInEx, this folder should exist: `Nuclear Option/BepInEx/core`.
3. Download `NOVR.zip` from the [latest NOVR release](https://github.com/InfernoSuperNova/novr/releases/latest).
4. Extract the contents of `NOVR.zip` into `Nuclear Option/BepInEx`.
5. Confirm these files exist:

    ```text
    Nuclear Option/BepInEx/plugins/NOVR/NOVR.dll
    Nuclear Option/BepInEx/plugins/NOVR/NOVR.XR.Management.dll
    Nuclear Option/BepInEx/plugins/NOVR/NOVR.XR.OpenXR.dll
    Nuclear Option/BepInEx/plugins/NOVR/UnityOpenXR.dll
    Nuclear Option/BepInEx/plugins/NOVR/openxr_loader.dll
    Nuclear Option/BepInEx/plugins/NOVR/UnitySubsystems/UnityOpenXR/UnitySubsystemsManifest.json
    ```

6. Launch Nuclear Option from Steam.

### Moving from an older release

Use the matching installer with the game closed. The self-contained ZIP has only a `plugins` folder. Older installers that expect a `patchers` folder will reject it. For an unpublished build, run the matching installer with `--local-zip /path/to/NOVR.zip` to select the file explicitly. Local previews use version `0.0.0`.

If the installer finds `BepInEx/patchers/NOVR/NOVR.Patcher.dll`, it asks before moving the patcher folder and matching XR files to `BepInEx/NOVR-backups/<id>/`. Cancel to leave the existing install unchanged. The backup mirrors the game directory. Keep the backup until you have checked VR and any other mods sharing those files. Changed files remain in place and are listed for review.

Manual upgrades also offer cleanup at launch. The old patcher may already have run by then. Restart after accepting. If any file is locked, close the game and retry with the matching installer. Declining the prompt leaves the old patcher active.

### Compatibility and removal

NOVR registers the local OpenXR provider in memory. A clean install needs no NOVR patcher and writes no XR files into `NuclearOption_Data`. The current adapter supports the tested Unity 6000.3.28f1 Windows x64 Mono player, including under Proton. If the player binary changes, the adapter stops before calling any private engine functions. Use a compatible build after game updates.

To remove a clean install, delete `BepInEx/plugins/NOVR` with the game closed. BepInEx configuration, logs, recordings and migration backups are separate.

### HUD layout

Pause in the cockpit and choose **HUD LAYOUT**. The panel stays where you put it as you lean. Drag its title bar to move it or choose **Center** to anchor it in front of your current position. Use **Enabled** to switch the selected instrument on or off. The secondary ladder shares its switch with the HUD settings menu.

Hover over a **Mount type** to see how it follows you. **Aircraft**, **HMD** and **Eyes** each remember their own position, roll, depth, opacity and size. Eyes uses headset tracking when gaze is unavailable. **Hybrid** switches between the aircraft and HMD poses. Use **Editing pose** to choose which one to adjust, then **Live preview** to test the transition.

Horizontal and vertical positions are angles from the mount's forward direction. Drag the instrument handle or use the sliders. Panels face you automatically. Roll is adjustable except on the horizon and pitch ladders, which retain the attitude reference.

Aircraft-specific instruments appear in the picker when fitted. On the Q-4D, **Target camera** positions the shared target and landing video panel. A crossed frame indicates an idle camera. **VTOL nozzle** stays visible by default. Choose **Use aircraft fade** to restore the stock timeout. Wing tilt and sweep use the aircraft fade by default. The helicopter RPM warnings remain independent of the RPM readout switch.

**Primary** and **Secondary** pitch ladders can use any mount. The primary takes priority where the two overlap. Width and height change how much of the ladder is visible. Render scale changes stroke weight and number size while preserving angular spacing. The curved bearing tape has a separate **Bearing span** control for the number of degrees shown.

**Target selector** defaults to Eyes with HMD fallback. Move the selector to change the reference for the diamond, selection dot and lock action together. Its depth setting only affects the rendered diamond. If you switch back to Eyes after starting with no eye mounts, restart OpenXR to register gaze input.

**Global motion** sets the outward HMD threshold, return threshold and transition duration for all hybrid instruments. Turn gain affects the visor and targeting diamond together. **Save layout** stores all three poses, including inactive ones. **Cancel** discards the session.

### Cockpit rendering

The following BepInEx Performance settings default to on in XR cockpit view.

- **Skip Redundant Cockpit World Color Copy** keeps the canopy texture and skips an earlier world copy. Turn it off if another mod relies on the world opaque texture without requesting it.
- **Crop Oversized Cloud Viewport** limits cloud raymarching to the eye viewport plus a two-texel border when Unity has allocated a larger texture, for example after rendering a larger desktop mirror. It applies to Direct3D 11 multipass at 100% dynamic scale. Turn it off if another mod changes how clouds sample the edges of the texture.
- **Skip Empty Decal Passes** checks each eye for mesh decals and projector groups. Unity still renders decals when the check is inconclusive.
- **Merge Cockpit Post Processing** runs the stock post-processing volumes on the cockpit camera between the clipped and visor HUD layers. When both layers have the same view and clipping planes, they share one visibility calculation per eye. Turn it off if another mod adds objects or effects to the separate post-processing camera.

**Experimental Cockpit Coverage** is off by default. Enable it in the Performance section of `BepInEx/config/deltawing.novr.cfg` with **Experimental Cockpit Occlusion** off. It requires D3D11 multipass XR, **Draw HUD Without Extra Cameras** and **Merge Cockpit Post Processing**. NOVR uses opaque geometry on cockpit layer 3 to skip hidden world shading. Layer 14 stays visible in the final cockpit draw and is excluded from early depth to avoid dark seams. NOVR automatically skips coverage on the FS-20 Vortex because its main cockpit mesh is on layer 14 and masking only the canopy frame reduced performance. Glass and clouds keep their existing rendering paths. Look for `Cockpit coverage active in both eyes` in the log on first activation. Leave it off with replacement cockpit shaders or if you see gaps around the canopy or panel.

**Experimental Cockpit Occlusion** is off by default. With merged cockpit post processing in multipass D3D11, NOVR draws the opaque instrument panel into world depth before shading the scenery. This uses the panel's current transform for each eye. It only applies to a compatible visible high-detail cockpit interior. Glass, HUD and the separate cloud raymarch stay on their existing paths. Tested on the Multirole1 in simulated XR. Leave it off with cockpit replacement mods or if you notice gaps around the panel.

**Skip Cockpit Depth Copy** is experimental and off by default. In multipass XR with merged cockpit post processing, this skips the extra depth texture requested by the pipeline defaults. The depth buffer used to clip the HUD stays in place. Leave it off for cockpit shaders that sample scene depth or if you see changes to transparent effects.

**Stereo Vegetation** is off by default under Performance. If trees disappear near the edges of the headset view, enable it to include both eyes when culling vegetation in the cockpit. This uses the stock vegetation range and can increase GPU time by drawing more trees. It requires multipass XR and works independently of terrain tiles.

**Experimental Cloud Reconstruction** is off by default in the BepInEx Performance section. The optional preview requires a matching `CloudReplay.dll` beside `NOVR.dll` in `BepInEx/plugins/NOVR/`. This native module is built separately using the [cloud build instructions](tools/HudCueChecks/cloud-replay/README.md). It is not included in the normal installer. The preview targets the High cloud preset, Direct3D 11 multipass cockpit views at 2160×2160, 2480×2480 (full grid only) or 3036×3036 per eye, and 100% dynamic scale with matching render target size. The full grid also supports 2160² and 2480² eyes with a 2560×1440 mirror. Other layouts keep stock clouds. It keeps every High cloud sample and reuses same-frame sky samples where both eyes see open sky with matching projections. When the game writes a separate fog transmittance texture, each eye traces its own sky. **Experimental Horizontal Cloud Sharing** is off by default. It extends reuse to parallel eyes with differing horizontal fields of view on the full grid. It interpolates between two current left-eye sky samples and keeps independent right-eye rays over geometry, at obstructions and outside the overlap. This can soften cloud edges. Older modules and unsupported projections keep independent rendering for different eye projections. **Experimental Sparse Cloud Samples** opts into the faster quarter-sample path that can produce stair steps, shimmer and trails. **Experimental Fixed Cloud Samples** only affects that sparse path. Disable both reconstruction and mono clouds to restore stock stereo rendering.

**Experimental Terrain Tiles** is off by default. In the BepInEx Performance section, enable it to split supported stock terrain on Heartland and Inverno Highlands into smaller renderers that Unity can cull independently. This requires Direct3D 11 in XR and about 162 MiB on Heartland or 184 MiB on Inverno Highlands in extra mesh buffers plus temporary build memory. The original terrain remains visible during setup and supplies collision throughout. Disable the setting to restore the original renderers. Leave it off when using mods that change terrain meshes or materials.

**Experimental Scenery Tiles** is off by default under Performance. With Experimental Terrain Tiles enabled on Inverno Highlands, it splits the stock road and field meshes into smaller renderers. Unity can then skip sections outside the view. This adds about 38 MiB of mesh buffers plus temporary build memory. Disable the setting if road markings or fields flicker or disappear.

**Experimental Solar Tiles** is off by default and requires Experimental Terrain Tiles. On Inverno Highlands it splits the solar farm into 45 tiles so Unity can skip sections outside the view. This adds about 63 MiB of mesh buffers plus temporary build memory. It works independently of Scenery Tiles. Leaving it off keeps the original solar farm mesh.

**Experimental Late Terrain** is off by default and requires Experimental Terrain Tiles. It draws the tiles late in the opaque queue so scenery already in front of the ground can reduce terrain shading. It uses one private material per quadrant. Disable it if roads, fields or runway surfaces flicker or disappear where they overlap the ground.

**Experimental Distant Terrain Cache** is off by default. It requires both Terrain Tiles and Late Terrain on Inverno Highlands. During setup, a background worker compresses each map's surface colour while the original shader stays visible. Distant tiles switch to simpler lighting using the cached colour and the game's normal and occlusion maps. Full detail returns at 10 km and the cache takes over again beyond 10.5 km. Allow about 43 MiB for the cache and temporary space for one map and its readback. Snow, highlights and material transitions can look different. Disable this setting to restore full detail everywhere.

**Experimental Distant Terrain Geometry** is off by default. It requires Inverno Highlands, Terrain Tiles, Late Terrain and Distant Terrain Cache. Enable all four settings before loading the map. This preview also needs the optional [TerrainLod.dll build](tools/HudCueChecks/README.md#distant-terrain-geometry) beside NOVR.dll. Without the library the tiles keep full detail. Both eyes share the same mesh selection. Tiles switch to simpler geometry beyond 51.5 km and return to full detail inside 51 km. The extra index buffers use about 9 MiB. Terrain collision stays unchanged. Disable this setting if you see ridgelines jump.

**Experimental Terrain Normals** is off by default. It requires Terrain Tiles, Late Terrain and Distant Terrain Cache on Inverno Highlands. Ambient occlusion uses the terrain normal map for nearby tiles while the regular shader keeps all surface detail in the colour pass. To preserve contact shadows, NOVR restores full normals within 80 m of terrain in any direction. The lighter pass resumes once terrain is more than 100 m away. Turn this off to restore the original normal pass.

**Experimental Terrain Depth** is off by default. It requires Terrain Tiles, Late Terrain and Distant Terrain Cache on Inverno Highlands. In the XR cockpit each eye writes nearby terrain depth into the existing multisampled world depth buffer before opaque scenery renders. The regular pass still shades the terrain. This can save shading behind hills but the extra draws can cost more than they save. Disable it if you see flickering edges or gaps along the ground.

**Experimental Clear Air Occlusion** is off by default under Performance. It skips world ambient occlusion in the XR cockpit after half a second of clear flight with the gear up, while keeping the early depth pass for clouds and water. It restores shading near sea level and other solid colliders on visible layers. The collider search starts at 250 m and expands to cover the corners of both eye views on wider headsets. When that search finds a nearby surface, NOVR checks a box enclosing both eyes’ shading range with a 75 m margin on every side. A full collider buffer keeps shading on. For water, NOVR checks how far down either eye can see, including aircraft bank and the same margin. Scenery without matching colliders can lose contact shading. Leave it off if you see shading pop in flight.

**Experimental World Depth Copy** is off by default. During clear flight with Experimental Clear Air Occlusion active, this uses the depth from the opaque world pass for clouds and water, saving a second geometry pass. It requires D3D11 and 2× MSAA. An active cockpit panel mask keeps the independent world depth pass. Aircraft without an eligible panel can still use the copy when masking is enabled. Disable this option if water edges or ridgelines flicker.

For troubleshooting, turn on `Frame Profiling` under Diagnostics and look for `[NOVR.Perf]` in the log. It reports frame times and the percentage of frames over the 90 Hz budget every twelve seconds. In D3D11 multipass cockpit view, check the left and right view counts, eye resolution and active pass counts. The direction groups show average frame intervals and the number over budget when looking down, roughly level or up. Use a full cockpit window to exclude menu and loading time.

### Linux/Proton notes

The installer tries to set the required `winhttp` override automatically. If BepInEx does not load under Proton, configure the game's Wine prefix manually so `winhttp` uses `native,builtin`.

See the [BepInEx running under Proton guide](https://docs.bepinex.dev/articles/advanced/proton_wine.html) for the manual setup.

#### Experimental native Vulkan with OpenXR

If `-force-vulkan` crashes at `xrCreateSession` under Proton, load OpenXR before Unity creates its graphics device. This workaround was tested in an isolated Proton Experimental prefix with simulated Monado. SteamVR and physical headsets remain unverified.

1. Close the game. Confirm `NuclearOption_Data/Plugins/UnityOpenXR.dll` is installed.
2. Back up `NuclearOption_Data/boot.config`. Set a single line to `xrsdk-pre-init-library=UnityOpenXR`. This file also affects subsequent launches with other graphics APIs.
3. Launch with `-force-vulkan`. If Unity reports mismatched Vulkan devices, this build also supports `NOVR_VULKAN_COMPAT=1 %command% -force-vulkan` in Steam launch options. Preserve any existing Wine overrides. This opts into the original OpenXR Vulkan binding when both bindings are advertised. It still needs the boot setting.

Restore the previous launch options and boot file to undo the experiment. A game update may replace the boot file. Direct3D 11 remains the default.

## Building

These steps are for developers building NOVR from source.

1. Install a .NET/MSBuild toolchain that can build SDK-style .NET Framework 4.8 projects.
    - **Windows:** Visual Studio 2022 or Build Tools for Visual Studio 2022 with the **.NET Framework 4.8 targeting pack** installed.
    - **Linux:** the .NET SDK plus Mono/MSBuild and .NET Framework reference assemblies. Distro package names vary, but you usually want packages such as `dotnet-sdk`, `mono`, `msbuild`/`mono-msbuild`, and `mono-reference-assemblies`/`.NET Framework 4.8 reference assemblies`.
2. Have Nuclear Option installed at:
    - **Linux:** `~/.steam/steam/steamapps/common/Nuclear Option` OR `~/.steam/debian-installation/steamapps/common/Nuclear Option` OR `~/.local/share/Steam/steamapps/common/Nuclear Option`
    - **Windows:** `C:\Program Files (x86)\Steam\steamapps\common\Nuclear Option` OR `C:\Program Files\Steam\steamapps\common\Nuclear Option` OR `D:\SteamLibrary\steamapps\common\Nuclear Option`

    If none of these options work for you, set the `NUCLEAR_OPTION_GAME_DIR` environment variable or pass `/p:NuclearOptionGameDir="path\to\Nuclear Option"` when building.
3. Ensure BepInEx 5.x is installed inside the Nuclear Option directory.
4. Build the `Release` configuration from your IDE of choice. JetBrains Rider is tested; Visual Studio should work too. To build from the command line, run this from the project root:

    ```bash
    dotnet build NuclearOptionVirtualRealityMod.sln -c Release
    ```

    The build output is written under `build-output`, as well as copied directly to the BepInEx directory.

## Installer development

The GUI installer is built with Avalonia. Building it in `Release` automatically publishes raw installer binaries for Linux and Windows into `dist/`:

```bash
dotnet build NOVR.Installer/NOVR.Installer.csproj -c Release
```

Outputs:

- `dist/NOVR.Installer-Linux`
- `dist/NOVR.Installer-Win.exe`

Building the full solution in `Release` also creates `dist/NOVR.zip`, ready to upload as the mod release asset.

## License

    Nuclear Option VR Mod
    Copyright (C) 2026 InfernoSuperNova (DeltaWing)

    This program is free software: you can redistribute it and/or modify
    it under the terms of the GNU General Public License as published by
    the Free Software Foundation, either version 3 of the License, or
    (at your option) any later version.

    This program is distributed in the hope that it will be useful,
    but WITHOUT ANY WARRANTY; without even the implied warranty of
    MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
    GNU General Public License for more details.

    You should have received a copy of the GNU General Public License
    along with this program.  If not, see <https://www.gnu.org/licenses/>.

# Original README below

> # Universal Unity VR
>
> [![Raicuparta's VR mods](https://raicuparta.com/img/badge.svg)](https://raicuparta.com)
>
> Use [Rai Pal](https://pal.raicuparta.com) to install this mod.
>
> ## License
>
>     Rai Pal
>     Copyright (C) 2024  Raicuparta
>
>     This program is free software: you can redistribute it and/or modify
>     it under the terms of the GNU General Public License as published by
>     the Free Software Foundation, either version 3 of the License, or
>     (at your option) any later version.
>
>     This program is distributed in the hope that it will be useful,
>     but WITHOUT ANY WARRANTY; without even the implied warranty of
>     MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
>     GNU General Public License for more details.
>
>     You should have received a copy of the GNU General Public License
>     along with this program.  If not, see <https://www.gnu.org/licenses/>.

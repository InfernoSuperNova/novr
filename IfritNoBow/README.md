# Ifrit No Bow

A standalone BepInEx 5 plugin for Nuclear Option. Removes the arch between the windscreen and canopy in the local KR-67 Ifrit cockpit. No NOVR or VR runtime required.

With the game closed, extract the ZIP into the Nuclear Option installation folder. The plugin should be at `BepInEx/plugins/IfritNoBow/IfritNoBow.dll`. Remove that DLL to uninstall. The plugin makes no changes to game files.

## Building from the repository root

Use a local copy of Nuclear Option with BepInEx 5 installed. Set `NUCLEAR_OPTION_GAME_DIR` if automatic detection misses it.

```sh
dotnet restore IfritNoBow
dotnet build IfritNoBow -c Release --no-restore
```

The DLL is written to `build-output/IfritNoBow/`. This project is independent of the NOVR solution and release package.

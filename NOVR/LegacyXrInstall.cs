using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;

namespace NOVR;

// Shared by the plugin and installer. Only inspect known NOVR destinations.
// Keep the original relative paths in a backup outside BepInEx discovery.
internal sealed class LegacyXrInstall
{
    private const string PlayerHash = "e4d1887f05febf23fab9cd431dc1ba8dd502a1b72147bb406d1c8a61dc24b00f";
    internal static bool Supports(string file)
    {
        using var sha = SHA256.Create();
        using var stream = File.OpenRead(file);
        return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "").ToLowerInvariant() == PlayerHash;
    }

    private readonly string _game;
    private const string Patcher = "BepInEx/patchers/NOVR";
    private const string Payload = Patcher + "/CopyToGame/";
    private readonly List<string> _matches = new();
    private readonly List<string> _conflicts = new();
    internal bool Found { get; private set; }

    internal LegacyXrInstall(string game)
    {
        _game = Path.GetFullPath(game);
        if (!File.Exists(At(Patcher + "/NOVR.Patcher.dll"))) return;
        Found = true;
        CheckPath(Patcher + "/NOVR.Patcher.dll");
        foreach (var file in new[] {
            "Managed/Unity.XR.Management.dll", "Managed/Unity.XR.OpenXR.dll",
            "UnitySubsystems/UnityOpenXR/UnitySubsystemsManifest.json",
            "UnitySubsystems/XRSDKOpenVR/UnitySubsystemsManifest.json",
            "Plugins/UnityOpenXR.dll", "Plugins/openxr_loader.dll"
        }) Inspect(file);
        var steam = Payload + "Data/StreamingAssets/SteamVR";
        CheckPath(steam);
        if (Directory.Exists(At(steam)))
            foreach (var source in Directory.GetFiles(At(steam)))
            {
                var name = Path.GetFileName(source);
                if (name == "OpenVRSettings.asset" || name == "actions.json" ||
                    ((name.StartsWith("binding_", StringComparison.Ordinal) || name.StartsWith("bindings_", StringComparison.Ordinal))
                     && name.EndsWith(".json", StringComparison.Ordinal)))
                    Inspect("StreamingAssets/SteamVR/" + name);
            }
    }

    private string At(string relative) => Path.Combine(_game, relative.Replace('/', Path.DirectorySeparatorChar));

    private void CheckPath(string relative)
    {
        for (var path = At(relative); path != _game && path != null; path = Path.GetDirectoryName(path))
            if ((Directory.Exists(path) || File.Exists(path)) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Refusing to move linked path " + path);
    }

    private static string Hash(string file)
    {
        using var stream = File.OpenRead(file);
        using var sha = SHA256.Create();
        return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();
    }

    private void Inspect(string file)
    {
        var target = "NuclearOption_Data/" + file;
        if (!File.Exists(At(target))) return;
        var source = Payload + (file.StartsWith("Plugins/", StringComparison.Ordinal)
            ? "Plugins/x64/" + Path.GetFileName(file) : "Data/" + file);
        CheckPath(source);
        CheckPath(target);
        if (File.Exists(At(source)) && Hash(At(target)) == Hash(At(source))) _matches.Add(target);
        else _conflicts.Add(target);
    }

    internal string Prompt =>
        $"An older NOVR patcher is installed. Move its folder and {_matches.Count} matching XR files to a backup under BepInEx/NOVR-backups?\n\n" +
        "This stops the old patcher writing into NuclearOption_Data on startup. Other mods using the same XR files may need them. No files will be deleted." +
        (_conflicts.Count == 0 ? "" : "\n\nThese files differ and will stay in place. Review them before enabling VR.\n" + string.Join("\n", _conflicts));

    internal string MoveToBackup()
    {
        var current = new LegacyXrInstall(_game);
        if (!Found || !current.Found || !current._matches.SequenceEqual(_matches) || !current._conflicts.SequenceEqual(_conflicts))
            throw new IOException("Legacy files changed. Scan again before moving them.");
        CheckPath("BepInEx/NOVR-backups");
        var backup = At("BepInEx/NOVR-backups/" + Guid.NewGuid().ToString("N"));
        var moved = new Stack<string>();
        string Destination(string path)
        {
            var dest = Path.Combine(backup, path);
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            return dest;
        }
        try
        {
            foreach (var file in _matches)
            {
                File.Move(At(file), Destination(file));
                moved.Push(file);
            }
            Directory.Move(At(Patcher), Destination(Patcher));
        }
        catch (Exception e)
        {
            foreach (var file in moved)
                if (!File.Exists(At(file))) File.Move(Destination(file), At(file));
            throw new IOException("Cleanup failed. Close the game and retry with the installer. Backup folder " + backup, e);
        }
        return backup;
    }
}

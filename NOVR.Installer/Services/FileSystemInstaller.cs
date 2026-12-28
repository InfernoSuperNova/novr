using System.IO.Compression;
using NOVR.Installer.Models;

namespace NOVR.Installer.Services;

public sealed class FileSystemInstaller
{
    internal static readonly string[] LocalXrFiles =
    {
        "NOVR.XR.Management.dll", "NOVR.XR.OpenXR.dll", "UnityOpenXR.dll", "openxr_loader.dll",
        "UnitySubsystems/UnityOpenXR/UnitySubsystemsManifest.json"
    };
    public Func<string, Task<bool>>? ConfirmMigration { get; set; }

    public async Task InstallBepInExAsync(GameInstallInfo game, string bepInExZip, IProgress<string> progress, CancellationToken cancellationToken)
    {
        progress.Report("Installing BepInEx...");
        await Task.Run(() =>
        {
            ZipFile.ExtractToDirectory(bepInExZip, game.GameDir, overwriteFiles: true);
        }, cancellationToken);
    }

    public async Task InstallOrUpdateNovrAsync(GameInstallInfo game, string novrZip, string releaseName, IProgress<string> progress, CancellationToken cancellationToken)
    {
        progress.Report("Installing NOVR " + releaseName + "...");
        var tempExtract = Path.Combine(Path.GetTempPath(), "novr-installer-" + Guid.NewGuid().ToString("N"));
        
        try
        {
            await Task.Run(() => ZipFile.ExtractToDirectory(novrZip, tempExtract), cancellationToken);
            var pluginsSource = Path.Combine(tempExtract, InstallerConstants.PluginsFolderName, InstallerConstants.ModFolderName);
            var patchersSource = Path.Combine(tempExtract, InstallerConstants.PatchersFolderName, InstallerConstants.ModFolderName);
            var local = LocalXrFiles.All(file => File.Exists(Path.Combine(pluginsSource, file)));
            var legacy = File.Exists(Path.Combine(patchersSource, "NOVR.Patcher.dll"));
            if (!File.Exists(Path.Combine(pluginsSource, "NOVR.dll")) || local == legacy)
                throw new InvalidDataException("NOVR ZIP must contain one complete XR installation.");

            LegacyXrInstall? old = null;
            if (local)
            {
                if (!LegacyXrInstall.Supports(Path.Combine(game.GameDir, "UnityPlayer.dll")))
                    throw new InvalidDataException("This installer does not support the installed Unity version. Your NOVR files have not been changed.");
                old = new LegacyXrInstall(game.GameDir);
                if (old.Found && (ConfirmMigration == null || !await ConfirmMigration(old.Prompt)))
                    throw new OperationCanceledException("Migration cancelled. Your existing NOVR installation is unchanged.");
            }
            await Task.Run(() =>
            {
                // Stage the replacement before moving any legacy files. Keep a
                // rollback copy outside the plugin tree until migration succeeds.
                var staging = Path.Combine(game.BepInExDir, "novr-stage-" + Guid.NewGuid().ToString("N"));
                var previous = Path.Combine(staging, "previous");
                var next = Path.Combine(staging, "next");
                CopyDirectory(pluginsSource, next);
                CreateVersionMetaData(next, releaseName);
                Directory.CreateDirectory(Path.GetDirectoryName(game.PluginDir)!);
                if (Directory.Exists(game.PluginDir)) Directory.Move(game.PluginDir, previous);
                try
                {
                    Directory.Move(next, game.PluginDir);
                    if (old?.Found == true) progress.Report("XR backup saved under " + old.MoveToBackup());
                    if (legacy)
                    {
                        TryDeleteDirectory(game.PatcherDir);
                        CopyDirectory(patchersSource, game.PatcherDir);
                    }
                }
                catch
                {
                    if (!Directory.Exists(next)) Directory.Move(game.PluginDir, next);
                    if (Directory.Exists(previous)) Directory.Move(previous, game.PluginDir);
                    throw;
                }
                TryDeleteDirectory(staging);
            }, cancellationToken);
        }
        finally
        {
            TryDeleteDirectory(tempExtract);
        }
    }

    private void CreateVersionMetaData(string path, string releaseName)
    {
        var versionFile = Path.Combine(path, InstallerConstants.VersionFileName);
        File.WriteAllText(versionFile, releaseName);
    }

    public async Task UninstallNovrAsync(GameInstallInfo game, IProgress<string> progress, CancellationToken cancellationToken)
    {
        progress.Report("Removing NOVR files...");
        await Task.Run(() =>
        {
            TryDeleteDirectory(game.PluginDir);
            TryDeleteDirectory(game.PatcherDir);
        }, cancellationToken);
    }

    public async Task UninstallBepInExAsync(GameInstallInfo game, IProgress<string> progress, CancellationToken cancellationToken)
    {
        progress.Report("Removing BepInEx...");
        await Task.Run(() =>
        {
            // Migration backups can contain files shared by other mods.
            if (Directory.Exists(Path.Combine(game.BepInExDir, "NOVR-backups")))
                throw new IOException("Move BepInEx/NOVR-backups outside the game before removing BepInEx. Your backups have been preserved.");
            TryDeleteDirectory(game.BepInExDir);
            TryDeleteFile(Path.Combine(game.GameDir, "winhttp.dll"));
            TryDeleteFile(Path.Combine(game.GameDir, "doorstop_config.ini"));
        }, cancellationToken);
    }

    private static void CopyDirectory(string source, string destination)
    {
        foreach (var directory in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
        {
            Directory.CreateDirectory(directory.Replace(source, destination, StringComparison.Ordinal));
        }

        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var destinationFile = file.Replace(source, destination, StringComparison.Ordinal);
            Directory.CreateDirectory(Path.GetDirectoryName(destinationFile)!);
            File.Copy(file, destinationFile, overwrite: true);
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        if (!Directory.Exists(path))
        {
            return;
        }

        Directory.Delete(path, recursive: true);
    }

    private static void TryDeleteFile(string path)
    {
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }
}

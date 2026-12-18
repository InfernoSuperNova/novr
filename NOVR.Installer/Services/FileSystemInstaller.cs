using System.Diagnostics;
using System.IO.Compression;
using NOVR.Installer.Models;

namespace NOVR.Installer.Services;

public sealed class FileSystemInstaller
{
    private const string GameProcessName = "NuclearOption";
    private readonly Func<bool> _isGameRunning;

    public FileSystemInstaller(Func<bool>? isGameRunning = null)
    {
        _isGameRunning = isGameRunning ?? IsNuclearOptionRunning;
    }

    public async Task InstallBepInExAsync(GameInstallInfo game, string bepInExZip, IProgress<string> progress, CancellationToken cancellationToken)
    {
        EnsureGameNotRunning();
        progress.Report("Installing BepInEx...");

        var tempExtract = Path.Combine(Path.GetTempPath(), "novr-bepinex-" + Guid.NewGuid().ToString("N"));
        try
        {
            await Task.Run(() =>
            {
                ZipFile.ExtractToDirectory(bepInExZip, tempExtract, overwriteFiles: true);
                CopyDirectory(tempExtract, game.GameDir);

                if (!File.Exists(game.WinHttpPath))
                {
                    throw new InvalidOperationException(
                        "winhttp.dll is missing after extracting BepInEx. Windows Defender or antivirus software likely quarantined it. " +
                        "Add an exclusion for the Nuclear Option folder and try again.");
                }
            }, cancellationToken);
        }
        finally
        {
            TryDeleteDirectory(tempExtract);
        }
    }

    public async Task InstallOrUpdateNovrAsync(GameInstallInfo game, string novrZip, string releaseName, IProgress<string> progress, CancellationToken cancellationToken)
    {
        EnsureGameNotRunning();
        progress.Report("Installing NOVR " + releaseName + "...");
        var tempExtract = Path.Combine(Path.GetTempPath(), "novr-installer-" + Guid.NewGuid().ToString("N"));

        try
        {
            await Task.Run(() =>
            {
                ZipFile.ExtractToDirectory(novrZip, tempExtract);
                var pluginsSource = Path.Combine(tempExtract, InstallerConstants.PluginsFolderName, InstallerConstants.ModFolderName);
                var patchersSource = Path.Combine(tempExtract, InstallerConstants.PatchersFolderName, InstallerConstants.ModFolderName);

                if (!Directory.Exists(pluginsSource) ||
                    !Directory.EnumerateFileSystemEntries(pluginsSource).Any() ||
                    !Directory.Exists(patchersSource) ||
                    !Directory.EnumerateFileSystemEntries(patchersSource).Any())
                {
                    throw new InvalidOperationException("NOVR ZIP must contain non-empty plugins/NOVR and patchers/NOVR folders.");
                }

                TryDeleteDirectory(game.PluginDir);
                TryDeleteDirectory(game.PatcherDir);
                CopyDirectory(tempExtract, game.BepInExDir);
                CreateVersionMetaData(Path.Combine(game.BepInExDir, InstallerConstants.PluginsFolderName, InstallerConstants.ModFolderName), releaseName);
            }, cancellationToken);
        }
        finally
        {
            TryDeleteDirectory(tempExtract);
        }
    }

    private static void CreateVersionMetaData(string path, string releaseName)
    {
        var versionFile = Path.Combine(path, InstallerConstants.VersionFileName);
        ClearReadOnlyIfExists(versionFile);
        File.WriteAllText(versionFile, releaseName);
    }

    public async Task UninstallNovrAsync(GameInstallInfo game, IProgress<string> progress, CancellationToken cancellationToken)
    {
        EnsureGameNotRunning();
        progress.Report("Removing NOVR files...");
        await Task.Run(() =>
        {
            TryDeleteDirectory(game.PluginDir);
            TryDeleteDirectory(game.PatcherDir);
        }, cancellationToken);
    }

    public async Task UninstallBepInExAsync(GameInstallInfo game, IProgress<string> progress, CancellationToken cancellationToken)
    {
        EnsureGameNotRunning();
        progress.Report("Removing BepInEx...");
        await Task.Run(() =>
        {
            TryDeleteDirectory(game.BepInExDir);
            TryDeleteFile(game.WinHttpPath);
            TryDeleteFile(game.DoorstopConfigPath);
        }, cancellationToken);
    }

    public void EnsureGameNotRunning()
    {
        if (_isGameRunning())
        {
            throw new InvalidOperationException("Close Nuclear Option before installing, updating, or uninstalling.");
        }
    }

    private static bool IsNuclearOptionRunning()
    {
        var processes = Process.GetProcessesByName(GameProcessName);
        try
        {
            return processes.Length > 0;
        }
        finally
        {
            foreach (var process in processes)
            {
                process.Dispose();
            }
        }
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);

        foreach (var directory in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(source, directory);
            Directory.CreateDirectory(Path.Combine(destination, relative));
        }

        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(source, file);
            var destinationFile = Path.Combine(destination, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(destinationFile)!);
            ClearReadOnlyIfExists(destinationFile);
            File.Copy(file, destinationFile, overwrite: true);
        }
    }

    private static void ClearReadOnlyIfExists(string filePath)
    {
        if (!File.Exists(filePath))
        {
            return;
        }

        var attrs = File.GetAttributes(filePath);
        if ((attrs & FileAttributes.ReadOnly) != 0)
        {
            File.SetAttributes(filePath, attrs & ~FileAttributes.ReadOnly);
        }
    }

    private static void ClearReadOnlyRecursive(string rootPath)
    {
        foreach (var file in Directory.EnumerateFiles(rootPath, "*", SearchOption.AllDirectories))
        {
            ClearReadOnlyIfExists(file);
        }

        foreach (var dir in Directory.EnumerateDirectories(rootPath, "*", SearchOption.AllDirectories))
        {
            var attrs = File.GetAttributes(dir);
            if ((attrs & FileAttributes.ReadOnly) != 0)
            {
                File.SetAttributes(dir, attrs & ~FileAttributes.ReadOnly);
            }
        }

        var rootAttrs = File.GetAttributes(rootPath);
        if ((rootAttrs & FileAttributes.ReadOnly) != 0)
        {
            File.SetAttributes(rootPath, rootAttrs & ~FileAttributes.ReadOnly);
        }
    }

    internal static void TryDeleteDirectory(string path)
    {
        if (!Directory.Exists(path))
        {
            return;
        }

        ClearReadOnlyRecursive(path);
        Directory.Delete(path, recursive: true);
    }

    private static void TryDeleteFile(string path)
    {
        if (File.Exists(path))
        {
            ClearReadOnlyIfExists(path);
            File.Delete(path);
        }
    }
}

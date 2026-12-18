using NOVR.Installer.Services;

namespace NOVR.Installer.Models;

public sealed record GameInstallInfo(
    string GameDir,
    bool IsValid,
    bool HasBepInEx,
    InstallState ModState,
    string? Message,
    string? BepInExStatus = null,
    Version? BepInExVersion = null)
{
    public string ManagedDir => Path.Combine(GameDir, "NuclearOption_Data", "Managed");
    public string BepInExDir => Path.Combine(GameDir, "BepInEx");
    public string BepInExCoreDir => Path.Combine(BepInExDir, "core");
    public string BepInExDllPath => Path.Combine(BepInExCoreDir, "BepInEx.dll");
    public string WinHttpPath => Path.Combine(GameDir, "winhttp.dll");
    public string DoorstopConfigPath => Path.Combine(GameDir, "doorstop_config.ini");
    public string PluginDir => Path.Combine(BepInExDir, "plugins", InstallerConstants.ModFolderName);
    public string PatcherDir => Path.Combine(BepInExDir, "patchers", InstallerConstants.ModFolderName);
    public string VersionFile => Path.Combine(PluginDir, InstallerConstants.VersionFileName);

    public ReleaseVersion Version
    {
        get
        {
            try
            {
                if (File.Exists(VersionFile) && ReleaseVersion.TryParse(File.ReadAllText(VersionFile), out var parsed))
                {
                    return parsed;
                }
            }
            catch
            {
                // Treat unreadable or malformed version.txt as 0.0.0 so the installer never crashes.
            }

            return ReleaseVersion.Zero;
        }
    }
}

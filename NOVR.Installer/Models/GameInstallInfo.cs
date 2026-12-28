using NOVR.Installer.Services;

namespace NOVR.Installer.Models;

public sealed record GameInstallInfo(
    string GameDir,
    bool IsValid,
    bool HasBepInEx,
    InstallState ModState,
    string? Message)
{
    public string ManagedDir => Path.Combine(GameDir, "NuclearOption_Data", "Managed");
    public string BepInExDir => Path.Combine(GameDir, "BepInEx");
    public string BepInExCoreDir => Path.Combine(BepInExDir, "core");
    public string PluginDir => Path.Combine(BepInExDir, "plugins", InstallerConstants.ModFolderName);
    public string PatcherDir => Path.Combine(BepInExDir, "patchers", InstallerConstants.ModFolderName);
    public string VersionFile => Path.Combine(PluginDir, InstallerConstants.VersionFileName);
    public ReleaseVersion Version
    {
        get
        {
            try { if (File.Exists(VersionFile)) return new ReleaseVersion(File.ReadAllText(VersionFile)); }
            catch (ArgumentException) { /* Unversioned manual install. */ }
            return new ReleaseVersion("0.0.0");
        }
    }
}

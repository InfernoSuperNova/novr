using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using NOVR.Installer.Models;

namespace NOVR.Installer.Services;

public sealed partial class GameLocator
{
    public static readonly Version MinimumBepInExVersion = new(5, 4, 23, 3);

    private readonly Func<string, Version?> _bepInExVersionReader;

    public GameLocator(Func<string, Version?>? bepInExVersionReader = null)
    {
        _bepInExVersionReader = bepInExVersionReader ?? ReadFileVersion;
    }

    public IReadOnlyList<string> GetCandidatePaths()
    {
        var candidates = new List<string>();
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        var envPath = Environment.GetEnvironmentVariable("NUCLEAR_OPTION_GAME_DIR");
        if (!string.IsNullOrWhiteSpace(envPath))
        {
            candidates.Add(envPath);
        }

        // Discover Steam library folders via libraryfolders.vdf first.
        foreach (var steamRoot in GetSteamRootCandidates(home))
        {
            var vdfPath = Path.Combine(steamRoot, "steamapps", "libraryfolders.vdf");
            if (File.Exists(vdfPath))
            {
                try
                {
                    var libraryRoots = ParseLibraryFoldersVdf(File.ReadAllText(vdfPath));
                    foreach (var libraryRoot in libraryRoots)
                    {
                        candidates.Add(Path.Combine(libraryRoot, "steamapps", "common", "Nuclear Option"));
                    }
                }
                catch
                {
                    // Fall through to static candidates if libraryfolders.vdf cannot be read.
                }
            }

            candidates.Add(Path.Combine(steamRoot, "steamapps", "common", "Nuclear Option"));
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            candidates.Add(@"C:\Program Files (x86)\Steam\steamapps\common\Nuclear Option");
            candidates.Add(@"C:\Program Files\Steam\steamapps\common\Nuclear Option");
            candidates.Add(@"D:\SteamLibrary\steamapps\common\Nuclear Option");
        }
        else
        {
            candidates.Add(Path.Combine(home, "Locations", "NuclearOption", "Install"));
            candidates.Add(Path.Combine(home, ".steam", "steam", "steamapps", "common", "Nuclear Option"));
            candidates.Add(Path.Combine(home, ".steam", "debian-installation", "steamapps", "common", "Nuclear Option"));
            candidates.Add(Path.Combine(home, ".local", "share", "Steam", "steamapps", "common", "Nuclear Option"));
        }

        return candidates
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public static IReadOnlyList<string> ParseLibraryFoldersVdf(string vdfContent)
    {
        if (string.IsNullOrWhiteSpace(vdfContent))
        {
            return Array.Empty<string>();
        }

        var results = new List<string>();
        foreach (Match match in VdfPathRegex().Matches(vdfContent))
        {
            var raw = match.Groups[1].Value;
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            var unescaped = raw.Replace(@"\\", @"\");
            results.Add(unescaped);
        }

        return results
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public GameInstallInfo? FindGame()
    {
        return GetCandidatePaths()
            .Select(Inspect)
            .FirstOrDefault(info => info.IsValid);
    }

    public GameInstallInfo Inspect(string gameDir)
    {
        var normalized = ExpandHome(gameDir.Trim().Trim('"'));
        var managedDir = Path.Combine(normalized, "NuclearOption_Data", "Managed");
        var isValid = Directory.Exists(managedDir);

        if (!isValid)
        {
            return new GameInstallInfo(normalized, false, false, InstallState.Unknown, "Nuclear Option was not found at this path.", "not installed");
        }

        var (hasBepInEx, bepInExStatus, bepInExVersion) = InspectBepInEx(normalized);
        var pluginDir = Path.Combine(normalized, "BepInEx", "plugins", InstallerConstants.ModFolderName);
        var patcherDir = Path.Combine(normalized, "BepInEx", "patchers", InstallerConstants.ModFolderName);
        var hasPlugin = Directory.Exists(pluginDir) && Directory.EnumerateFileSystemEntries(pluginDir).Any();
        var hasPatcher = Directory.Exists(patcherDir) && Directory.EnumerateFileSystemEntries(patcherDir).Any();

        var state = (hasPlugin, hasPatcher) switch
        {
            (true, true) => InstallState.FullyInstalled,
            (false, false) => InstallState.NotInstalled,
            _ => InstallState.PartiallyInstalled
        };

        return new GameInstallInfo(normalized, true, hasBepInEx, state, null, bepInExStatus, bepInExVersion);
    }

    private (bool HasValidBepInEx, string Status, Version? Version) InspectBepInEx(string gameDir)
    {
        var bepInExDll = Path.Combine(gameDir, "BepInEx", "core", "BepInEx.dll");
        var winHttp = Path.Combine(gameDir, "winhttp.dll");
        var doorstopConfig = Path.Combine(gameDir, "doorstop_config.ini");

        var hasDll = File.Exists(bepInExDll);
        var hasWinHttp = File.Exists(winHttp);
        var hasDoorstop = File.Exists(doorstopConfig);

        if (!hasDll && !hasWinHttp && !hasDoorstop)
        {
            return (false, "not installed", null);
        }

        var missing = new List<string>();
        if (!hasDll) missing.Add("BepInEx/core/BepInEx.dll");
        if (!hasWinHttp) missing.Add("winhttp.dll");
        if (!hasDoorstop) missing.Add("doorstop_config.ini");

        if (missing.Count > 0)
        {
            return (false, $"incomplete (missing {string.Join(", ", missing)} — will reinstall)", null);
        }

        var version = _bepInExVersionReader(bepInExDll);
        if (version is null || version < MinimumBepInExVersion)
        {
            var foundText = version is null ? "unknown version" : version.ToString();
            return (false, $"outdated ({foundText}; requires >= {MinimumBepInExVersion} — will upgrade)", version);
        }

        return (true, $"installed ({version})", version);
    }

    private static Version? ReadFileVersion(string dllPath)
    {
        try
        {
            var info = FileVersionInfo.GetVersionInfo(dllPath);
            if (info.FileMajorPart > 0 || info.FileMinorPart > 0 || info.FileBuildPart > 0 || info.FilePrivatePart > 0)
            {
                return new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart, info.FilePrivatePart);
            }

            if (!string.IsNullOrWhiteSpace(info.FileVersion) && Version.TryParse(info.FileVersion.Split('+')[0].Split('-')[0], out var parsedFile))
            {
                return parsedFile;
            }

            if (!string.IsNullOrWhiteSpace(info.ProductVersion) && Version.TryParse(info.ProductVersion.Split('+')[0].Split('-')[0], out var parsedProduct))
            {
                return parsedProduct;
            }
        }
        catch
        {
            // Treat unreadable file version as unknown/outdated.
        }

        return null;
    }

    private static IEnumerable<string> GetSteamRootCandidates(string home)
    {
        var roots = new List<string>();

        if (OperatingSystem.IsWindows())
        {
            var hkcuPath = TryReadWindowsRegistryString(HkeyCurrentUser, @"Software\Valve\Steam", "SteamPath");
            if (!string.IsNullOrWhiteSpace(hkcuPath))
            {
                roots.Add(hkcuPath.Replace('/', '\\'));
            }

            var hklmPath = TryReadWindowsRegistryString(HkeyLocalMachine, @"SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath");
            if (!string.IsNullOrWhiteSpace(hklmPath))
            {
                roots.Add(hklmPath.Replace('/', '\\'));
            }

            roots.Add(@"C:\Program Files (x86)\Steam");
            roots.Add(@"C:\Program Files\Steam");
        }
        else
        {
            roots.Add(Path.Combine(home, ".steam", "steam"));
            roots.Add(Path.Combine(home, ".local", "share", "Steam"));
            roots.Add(Path.Combine(home, ".steam", "debian-installation"));
        }

        return roots.Distinct(StringComparer.OrdinalIgnoreCase);
    }

    private static string ExpandHome(string path)
    {
        if (path == "~")
        {
            return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        }

        if (path.StartsWith("~/", StringComparison.Ordinal))
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path[2..]);
        }

        return path;
    }

    [GeneratedRegex("\"path\"\\s+\"([^\"]+)\"", RegexOptions.IgnoreCase)]
    private static partial Regex VdfPathRegex();

    private static readonly IntPtr HkeyCurrentUser = new(unchecked((int)0x80000001));
    private static readonly IntPtr HkeyLocalMachine = new(unchecked((int)0x80000002));
    private const uint KeyRead = 0x20019;
    private const uint RegSz = 1;
    private const uint RegExpandSz = 2;

    private static string? TryReadWindowsRegistryString(IntPtr hive, string subKey, string valueName)
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        try
        {
            if (RegOpenKeyExW(hive, subKey, 0, KeyRead, out var keyHandle) != 0)
            {
                return null;
            }

            try
            {
                uint size = 0;
                if (RegQueryValueExW(keyHandle, valueName, IntPtr.Zero, out var type, null, ref size) != 0 ||
                    (type != RegSz && type != RegExpandSz) ||
                    size == 0)
                {
                    return null;
                }

                var buffer = new byte[size];
                if (RegQueryValueExW(keyHandle, valueName, IntPtr.Zero, out _, buffer, ref size) != 0)
                {
                    return null;
                }

                return Encoding.Unicode.GetString(buffer, 0, (int)size).TrimEnd('\0');
            }
            finally
            {
                RegCloseKey(keyHandle);
            }
        }
        catch
        {
            return null;
        }
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int RegOpenKeyExW(IntPtr hKey, string lpSubKey, uint ulOptions, uint samDesired, out IntPtr phkResult);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int RegQueryValueExW(IntPtr hKey, string lpValueName, IntPtr lpReserved, out uint lpType, byte[]? lpData, ref uint lpcbData);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern int RegCloseKey(IntPtr hKey);
}

using System.IO.Compression;
using NOVR.Installer.Models;
using NOVR.Installer.Services;

namespace NOVR.Installer.Tests;

internal static class Program
{
    private static int _passed;
    private static int _failed;

    public static async Task<int> Main(string[] args)
    {
        var runLiveGitHubE2E = args.Any(a => string.Equals(a, "--live-github", StringComparison.OrdinalIgnoreCase));

        await RunTest("1. Fresh install (BepInEx + NOVR + version.txt)", TestFreshInstallAsync);
        await RunTest("2. Reinstall / overwrite over old 0.4.4 install with stale & read-only files", TestOverwriteWithStaleAndReadOnlyFilesAsync);
        await RunTest("3. Repair over broken/outdated BepInEx (missing winhttp.dll, doorstop_config.ini, or 5.4.21)", TestBrokenAndOutdatedBepInExDetectionAndRepairAsync);
        await RunTest("4. Missing winhttp.dll after BepInEx extract (AV quarantine detection)", TestMissingWinHttpAfterExtractThrowsClearErrorAsync);
        await RunTest("5. Malformed/empty version.txt + v0.5.1-beta / 2-4 part ReleaseVersion parsing", TestReleaseVersionParsingAndMalformedVersionFileAsync);
        await RunTest("6. Steam libraryfolders.vdf parsing", TestSteamLibraryFoldersVdfParsingAsync);
        await RunTest("7. Running game check fails fast before modifying files", TestRunningGameFailsFastAsync);
        await RunTest("8. Clean Uninstall (NOVR-only and NOVR + BepInEx)", TestCleanUninstallAsync);

        if (runLiveGitHubE2E)
        {
            await RunTest("9. Live GitHub E2E download & install into isolated temp game folder", TestLiveGitHubEndToEndAsync);
        }

        Console.WriteLine();
        Console.WriteLine($"NOVR.Installer.Tests: {_passed} / {_passed + _failed} PASSED ({_failed} failed)");
        return _failed == 0 ? 0 : 1;
    }

    private static async Task RunTest(string name, Func<Task> body)
    {
        try
        {
            await body();
            _passed++;
            Console.WriteLine($"[PASS] {name}");
        }
        catch (Exception ex)
        {
            _failed++;
            Console.WriteLine($"[FAIL] {name}: {ex.Message}");
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private static string CreateTempRoot(string prefix)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"novr-inst-test-{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static string CreateFakeGameDir(string root)
    {
        var gameDir = Path.Combine(root, "Nuclear Option");
        Directory.CreateDirectory(Path.Combine(gameDir, "NuclearOption_Data", "Managed"));
        return gameDir;
    }

    private static string CreateFakeBepInExZip(string root, bool includeWinHttp = true, bool includeDoorstop = true)
    {
        var src = Path.Combine(root, "bepinex-src-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(src, "BepInEx", "core"));
        File.WriteAllText(Path.Combine(src, "BepInEx", "core", "BepInEx.dll"), "fake-bepinex-5.4.23.3");
        if (includeWinHttp)
            File.WriteAllText(Path.Combine(src, "winhttp.dll"), "fake-doorstop");
        if (includeDoorstop)
            File.WriteAllText(Path.Combine(src, "doorstop_config.ini"), "[General]\nenabled=true\n");

        var zipPath = Path.Combine(root, "bepinex-" + Guid.NewGuid().ToString("N") + ".zip");
        ZipFile.CreateFromDirectory(src, zipPath);
        return zipPath;
    }

    private static string CreateFakeNovrZip(string root, string pluginFileName, string patcherFileName)
    {
        var src = Path.Combine(root, "novr-src-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(src, "plugins", "NOVR"));
        Directory.CreateDirectory(Path.Combine(src, "patchers", "NOVR"));
        File.WriteAllText(Path.Combine(src, "plugins", "NOVR", pluginFileName), "novr-plugin-payload");
        File.WriteAllText(Path.Combine(src, "patchers", "NOVR", patcherFileName), "novr-patcher-payload");

        var zipPath = Path.Combine(root, "novr-" + Guid.NewGuid().ToString("N") + ".zip");
        ZipFile.CreateFromDirectory(src, zipPath);
        return zipPath;
    }

    private static void CleanupDir(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
            {
                foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                    File.SetAttributes(f, FileAttributes.Normal);
                Directory.Delete(dir, recursive: true);
            }
        }
        catch { }
    }

    private static async Task TestFreshInstallAsync()
    {
        var root = CreateTempRoot("fresh");
        try
        {
            var gameDir = CreateFakeGameDir(root);
            var bepZip = CreateFakeBepInExZip(root);
            var novrZip = CreateFakeNovrZip(root, "NOVR.dll", "NOVR.Patcher.dll");

            var locator = new GameLocator(_ => new Version(5, 4, 23, 3));
            var installer = new FileSystemInstaller(() => false);
            var progress = new Progress<string>(_ => { });

            var before = locator.Inspect(gameDir);
            Assert(before.IsValid, "Fake game dir should be valid");
            Assert(!before.HasBepInEx, "Fresh game dir should not have BepInEx");
            Assert(before.ModState == InstallState.NotInstalled, "Fresh game dir should be NotInstalled");

            await installer.InstallBepInExAsync(before, bepZip, progress, CancellationToken.None);
            var afterBep = locator.Inspect(gameDir);
            Assert(afterBep.HasBepInEx, "BepInEx should be detected after install");

            await installer.InstallOrUpdateNovrAsync(afterBep, novrZip, "v0.5.0", progress, CancellationToken.None);
            var afterNovr = locator.Inspect(gameDir);
            Assert(afterNovr.ModState == InstallState.FullyInstalled, "NOVR should be FullyInstalled");
            Assert(afterNovr.Version == new ReleaseVersion("0.5.0"), $"Expected version 0.5.0, got {afterNovr.Version}");
            Assert(File.Exists(Path.Combine(afterNovr.PluginDir, "NOVR.dll")), "NOVR.dll missing");
            Assert(File.Exists(Path.Combine(afterNovr.PatcherDir, "NOVR.Patcher.dll")), "NOVR.Patcher.dll missing");
        }
        finally
        {
            CleanupDir(root);
        }
    }

    private static async Task TestOverwriteWithStaleAndReadOnlyFilesAsync()
    {
        var root = CreateTempRoot("overwrite");
        try
        {
            var gameDir = CreateFakeGameDir(root);
            var bepZip = CreateFakeBepInExZip(root);
            var oldZip = CreateFakeNovrZip(root, "OldStalePlugin.dll", "OldStalePatcher.dll");
            var newZip = CreateFakeNovrZip(root, "NOVR.dll", "NOVR.Patcher.dll");

            var locator = new GameLocator(_ => new Version(5, 4, 23, 3));
            var installer = new FileSystemInstaller(() => false);
            var progress = new Progress<string>(_ => { });

            var info = locator.Inspect(gameDir);
            await installer.InstallBepInExAsync(info, bepZip, progress, CancellationToken.None);
            await installer.InstallOrUpdateNovrAsync(info, oldZip, "0.4.4", progress, CancellationToken.None);

            // Mark old files read-only to simulate locked/read-only old installs.
            var stalePlugin = Path.Combine(info.PluginDir, "OldStalePlugin.dll");
            var stalePatcher = Path.Combine(info.PatcherDir, "OldStalePatcher.dll");
            File.SetAttributes(stalePlugin, FileAttributes.ReadOnly);
            File.SetAttributes(stalePatcher, FileAttributes.ReadOnly);
            File.SetAttributes(info.VersionFile, FileAttributes.ReadOnly);

            await installer.InstallOrUpdateNovrAsync(info, newZip, "v0.5.1", progress, CancellationToken.None);

            var updated = locator.Inspect(gameDir);
            Assert(!File.Exists(stalePlugin), "Stale plugin file should have been removed");
            Assert(!File.Exists(stalePatcher), "Stale patcher file should have been removed");
            Assert(File.Exists(Path.Combine(updated.PluginDir, "NOVR.dll")), "New NOVR.dll should exist");
            Assert(updated.Version == new ReleaseVersion("0.5.1"), $"Expected 0.5.1, got {updated.Version}");
        }
        finally
        {
            CleanupDir(root);
        }
    }

    private static async Task TestBrokenAndOutdatedBepInExDetectionAndRepairAsync()
    {
        var root = CreateTempRoot("repair");
        try
        {
            var gameDir = CreateFakeGameDir(root);
            var goodBepZip = CreateFakeBepInExZip(root);
            var installer = new FileSystemInstaller(() => false);
            var progress = new Progress<string>(_ => { });

            // Case A: BepInEx/core exists, but winhttp.dll is missing.
            Directory.CreateDirectory(Path.Combine(gameDir, "BepInEx", "core"));
            File.WriteAllText(Path.Combine(gameDir, "BepInEx", "core", "BepInEx.dll"), "fake");
            File.WriteAllText(Path.Combine(gameDir, "doorstop_config.ini"), "fake");
            var locatorCurrent = new GameLocator(_ => new Version(5, 4, 23, 3));
            var missingWinHttp = locatorCurrent.Inspect(gameDir);
            Assert(!missingWinHttp.HasBepInEx, "Missing winhttp.dll must report HasBepInEx == false");
            Assert(missingWinHttp.BepInExStatus?.Contains("winhttp.dll") == true, "Status should name missing winhttp.dll");

            // Case B: winhttp.dll exists, doorstop_config.ini missing.
            File.WriteAllText(Path.Combine(gameDir, "winhttp.dll"), "fake");
            File.Delete(Path.Combine(gameDir, "doorstop_config.ini"));
            var missingDoorstop = locatorCurrent.Inspect(gameDir);
            Assert(!missingDoorstop.HasBepInEx, "Missing doorstop_config.ini must report HasBepInEx == false");

            // Case C: all 3 exist, but outdated BepInEx 5.4.21.0.
            File.WriteAllText(Path.Combine(gameDir, "doorstop_config.ini"), "fake");
            var locatorOutdated = new GameLocator(_ => new Version(5, 4, 21, 0));
            var outdated = locatorOutdated.Inspect(gameDir);
            Assert(!outdated.HasBepInEx, "Outdated BepInEx 5.4.21.0 must report HasBepInEx == false");
            Assert(outdated.BepInExStatus?.Contains("outdated") == true, "Status should mention outdated");

            // Repair via InstallBepInExAsync
            await installer.InstallBepInExAsync(outdated, goodBepZip, progress, CancellationToken.None);
            var repaired = locatorCurrent.Inspect(gameDir);
            Assert(repaired.HasBepInEx, "Repaired BepInEx should report HasBepInEx == true");
        }
        finally
        {
            CleanupDir(root);
        }
    }

    private static async Task TestMissingWinHttpAfterExtractThrowsClearErrorAsync()
    {
        var root = CreateTempRoot("av-winhttp");
        try
        {
            var gameDir = CreateFakeGameDir(root);
            var badBepZip = CreateFakeBepInExZip(root, includeWinHttp: false);
            var locator = new GameLocator(_ => new Version(5, 4, 23, 3));
            var installer = new FileSystemInstaller(() => false);
            var progress = new Progress<string>(_ => { });

            var threw = false;
            try
            {
                await installer.InstallBepInExAsync(locator.Inspect(gameDir), badBepZip, progress, CancellationToken.None);
            }
            catch (InvalidOperationException ex) when (ex.Message.Contains("winhttp.dll") && ex.Message.Contains("Defender"))
            {
                threw = true;
            }

            Assert(threw, "Expected clear Windows Defender / winhttp.dll exception when winhttp.dll is absent");
        }
        finally
        {
            CleanupDir(root);
        }
    }

    private static Task TestReleaseVersionParsingAndMalformedVersionFileAsync()
    {
        Assert(ReleaseVersion.TryParse("v0.5.1-beta.1", out var beta), "Should parse v0.5.1-beta.1");
        Assert(ReleaseVersion.TryParse("0.5.1", out var stable), "Should parse 0.5.1");
        Assert(stable > beta, "Stable 0.5.1 should be > v0.5.1-beta.1");

        Assert(ReleaseVersion.TryParse("V1.2", out var twoPart), "Should parse 2-part V1.2");
        Assert(twoPart.Major == 1 && twoPart.Minor == 2 && twoPart.Patch == 0, "V1.2 components mismatch");

        Assert(ReleaseVersion.TryParse("5.4.23.3", out var fourPart), "Should parse 4-part 5.4.23.3");
        Assert(fourPart.Revision == 3, "4-part revision mismatch");

        Assert(!ReleaseVersion.TryParse("", out var empty) && empty == ReleaseVersion.Zero, "Empty should fallback to 0.0.0");
        Assert(!ReleaseVersion.TryParse("not-a-version", out var bad) && bad == ReleaseVersion.Zero, "Garbage should fallback to 0.0.0");

        var root = CreateTempRoot("badver");
        try
        {
            var gameDir = CreateFakeGameDir(root);
            var pluginDir = Path.Combine(gameDir, "BepInEx", "plugins", "NOVR");
            Directory.CreateDirectory(pluginDir);
            File.WriteAllText(Path.Combine(pluginDir, "version.txt"), "corrupted!!!\n");

            var info = new GameLocator(_ => new Version(5, 4, 23, 3)).Inspect(gameDir);
            Assert(info.Version == ReleaseVersion.Zero, "Corrupted version.txt must return 0.0.0 without throwing");
        }
        finally
        {
            CleanupDir(root);
        }

        return Task.CompletedTask;
    }

    private static Task TestSteamLibraryFoldersVdfParsingAsync()
    {
        const string sampleVdf = """
            "libraryfolders"
            {
                "0"
                {
                    "path"      "C:\\Program Files (x86)\\Steam"
                    "label"     ""
                }
                "1"
                {
                    "path"      "G:\\Games\\SteamLibrary"
                    "label"     "FastSSD"
                }
            }
            """;

        var paths = GameLocator.ParseLibraryFoldersVdf(sampleVdf);
        Assert(paths.Count == 2, $"Expected 2 library paths, got {paths.Count}");
        Assert(paths.Contains(@"C:\Program Files (x86)\Steam", StringComparer.OrdinalIgnoreCase), "Missing C: Steam library");
        Assert(paths.Contains(@"G:\Games\SteamLibrary", StringComparer.OrdinalIgnoreCase), "Missing G: custom Steam library");
        return Task.CompletedTask;
    }

    private static async Task TestRunningGameFailsFastAsync()
    {
        var root = CreateTempRoot("running");
        try
        {
            var gameDir = CreateFakeGameDir(root);
            var novrZip = CreateFakeNovrZip(root, "NOVR.dll", "NOVR.Patcher.dll");
            var info = new GameLocator(_ => new Version(5, 4, 23, 3)).Inspect(gameDir);
            var installer = new FileSystemInstaller(() => true);
            var progress = new Progress<string>(_ => { });

            var threw = false;
            try
            {
                await installer.InstallOrUpdateNovrAsync(info, novrZip, "0.5.0", progress, CancellationToken.None);
            }
            catch (InvalidOperationException ex) when (ex.Message.Contains("Close Nuclear Option"))
            {
                threw = true;
            }

            Assert(threw, "Expected fail-fast exception when NuclearOption is running");
            Assert(!Directory.Exists(info.PluginDir), "No files should have been created when game is running");
        }
        finally
        {
            CleanupDir(root);
        }
    }

    private static async Task TestCleanUninstallAsync()
    {
        var root = CreateTempRoot("uninstall");
        try
        {
            var gameDir = CreateFakeGameDir(root);
            var bepZip = CreateFakeBepInExZip(root);
            var novrZip = CreateFakeNovrZip(root, "NOVR.dll", "NOVR.Patcher.dll");
            var locator = new GameLocator(_ => new Version(5, 4, 23, 3));
            var installer = new FileSystemInstaller(() => false);
            var progress = new Progress<string>(_ => { });

            var info = locator.Inspect(gameDir);
            await installer.InstallBepInExAsync(info, bepZip, progress, CancellationToken.None);
            await installer.InstallOrUpdateNovrAsync(info, novrZip, "0.5.0", progress, CancellationToken.None);

            // Uninstall NOVR only
            await installer.UninstallNovrAsync(info, progress, CancellationToken.None);
            var afterNovrRemove = locator.Inspect(gameDir);
            Assert(afterNovrRemove.ModState == InstallState.NotInstalled, "NOVR should be NotInstalled after UninstallNovrAsync");
            Assert(afterNovrRemove.HasBepInEx, "BepInEx should remain after NOVR-only uninstall");

            // Uninstall BepInEx too
            await installer.UninstallBepInExAsync(afterNovrRemove, progress, CancellationToken.None);
            var afterAllRemove = locator.Inspect(gameDir);
            Assert(!afterAllRemove.HasBepInEx, "BepInEx should be gone after UninstallBepInExAsync");
            Assert(!Directory.Exists(afterAllRemove.BepInExDir), "BepInEx directory should be deleted");
            Assert(!File.Exists(afterAllRemove.WinHttpPath), "winhttp.dll should be deleted");
            Assert(!File.Exists(afterAllRemove.DoorstopConfigPath), "doorstop_config.ini should be deleted");
        }
        finally
        {
            CleanupDir(root);
        }
    }

    private static async Task TestLiveGitHubEndToEndAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "novr-installer-e2e");
        CleanupDir(root);
        Directory.CreateDirectory(root);

        try
        {
            var gameDir = CreateFakeGameDir(root);
            var downloadTemp = Path.Combine(root, "downloads");
            var client = new GitHubReleaseClient();
            var locator = new GameLocator(); // Uses real FileVersionInfo on downloaded BepInEx.dll!
            var installer = new FileSystemInstaller(() => false);
            var progress = new Progress<string>(msg => Console.WriteLine($"    [E2E] {msg}"));

            var bepZip = await client.DownloadLatestBepInEx5Async(downloadTemp, progress, CancellationToken.None);
            var novrZip = await client.DownloadLatestNovrReleaseAsync(downloadTemp, progress, CancellationToken.None);

            var info = locator.Inspect(gameDir);
            await installer.InstallBepInExAsync(info, bepZip, progress, CancellationToken.None);
            var afterBep = locator.Inspect(gameDir);
            Assert(afterBep.HasBepInEx, $"Real downloaded BepInEx failed validation: {afterBep.BepInExStatus}");
            Console.WriteLine($"    [E2E] Verified real BepInEx: {afterBep.BepInExStatus}");

            await installer.InstallOrUpdateNovrAsync(afterBep, novrZip, client.FoundNOVRRelease.ToString(), progress, CancellationToken.None);
            var afterNovr = locator.Inspect(gameDir);
            Assert(afterNovr.ModState == InstallState.FullyInstalled, $"Expected FullyInstalled, got {afterNovr.ModState}");
            Assert(afterNovr.Version == client.FoundNOVRRelease, $"Version mismatch: {afterNovr.Version} vs {client.FoundNOVRRelease}");
            Console.WriteLine($"    [E2E] Verified real NOVR release: {afterNovr.Version}");
        }
        finally
        {
            CleanupDir(root);
        }
    }
}

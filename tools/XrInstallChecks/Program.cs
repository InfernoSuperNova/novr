using NOVR;
using NOVR.Installer.Models;
using NOVR.Installer.Services;
using System.IO.Compression;

GitHubReleaseClient.GitHubRelease Release(string tag, bool preview = true, bool draft = false) =>
    new(tag, [new("other.zip", "wrong"), new("NOVR.zip", tag)], preview, draft);
var stable = Release("0.6.1", false);
Check(GitHubReleaseClient.SelectPackage(stable, []).Url == "0.6.1", "stable default");
Check(GitHubReleaseClient.SelectPackage(stable, [Release("0.7.0-rc.1", true, true),
    Release("0.6.2-rc.2"), Release("0.6.2-rc.10"), Release("0.6.2-rc.1"), Release("unrelated"),
    new("0.8.0-rc.1", [], true)]).Url == "0.6.2-rc.10", "newest published RC with exact asset");
Check(GitHubReleaseClient.SelectPackage(stable, [Release("0.6.1-rc.9")]).Url == "0.6.1", "stable supersedes RC");
Check(GitHubReleaseClient.SelectPackage(stable, [Release("0.7.0-dev.2")]).Url == "0.7.0-dev.2", "dev opt-in");
if (args is ["--channels", var expectedStable, var expectedDev])
{
    var client = new GitHubReleaseClient();
    foreach (bool dev in new[] { false, true, false })
    {
        var package = await client.ResolveAsync(dev, CancellationToken.None);
        Console.WriteLine($"Include dev = {dev} selected {package.Version}");
        Check(package.Version.ToString() == (dev ? expectedDev : expectedStable), "published channel");
        Check(package.Url.EndsWith($"/{package.Version}/NOVR.zip"), "published download URL");
    }
    return;
}
if (args.Length is < 2 or > 3) throw new ArgumentException("Provide the installed game directory and new NOVR.zip.");
var game = Path.GetFullPath(args[0]);
var zip = Path.GetFullPath(args[1]);
var root = Directory.CreateTempSubdirectory("novr-xr-check-").FullName;
Console.WriteLine(root);
using (var package = ZipFile.OpenRead(zip))
    Check(package.Entries.All(e => e.FullName.StartsWith("plugins/NOVR/") && !e.FullName.Contains("..")), "plugin-only ZIP");
var locator = new GameLocator();
var installer = new FileSystemInstaller();
var progress = new Progress<string>();
var temp = Path.Combine(root, "Nuclear Option");
Directory.CreateDirectory(Path.Combine(temp,"NuclearOption_Data","Managed"));
var info = locator.Inspect(temp);
Directory.CreateDirectory(info.BepInExCoreDir);
File.Copy(Path.Combine(game,"UnityPlayer.dll"), Path.Combine(temp,"UnityPlayer.dll"));
Task Install() => installer.InstallOrUpdateNovrAsync(info, zip, "0.6.2-rc.2", progress, CancellationToken.None);
await Install();
Check(locator.Inspect(temp).ModState == InstallState.FullyInstalled &&
    !Directory.Exists(info.PatcherDir) && !Directory.EnumerateFiles(Path.Combine(temp,"NuclearOption_Data"),"*",SearchOption.AllDirectories).Any(), "clean install");
await installer.UninstallNovrAsync(info,progress,CancellationToken.None);
Check(locator.Inspect(temp).ModState == InstallState.NotInstalled, "clean uninstall");

var patcher = Path.Combine(game,"BepInEx","patchers","NOVR");
if (Directory.Exists(patcher))
{
    foreach (var f in Directory.EnumerateFiles(patcher,"*",SearchOption.AllDirectories))
    {
        string relative = Path.GetRelativePath(patcher,f);
        Copy(f,Path.Combine(info.PatcherDir,relative));
        var parts = relative.Split(Path.DirectorySeparatorChar);
        if (parts[0] != "CopyToGame") continue;
        var path = parts[1] == "Data" ? Path.Combine(parts.Skip(2).ToArray()) : Path.Combine("Plugins",parts.Last());
        var source = Path.Combine(game,"NuclearOption_Data",path);
        if (File.Exists(source)) Copy(source,Path.Combine(temp,"NuclearOption_Data",path));
    }
}
else
{
    Directory.CreateDirectory(info.PatcherDir);
    File.WriteAllText(Path.Combine(info.PatcherDir,"NOVR.Patcher.dll"),"old");
}
var payload = Path.Combine(info.PatcherDir,"CopyToGame","Data","Managed");
Directory.CreateDirectory(payload);
var match = Path.Combine(info.ManagedDir,"Unity.XR.Management.dll");
var modified = Path.Combine(info.ManagedDir,"Unity.XR.OpenXR.dll");
File.WriteAllText(Path.Combine(payload,Path.GetFileName(match)),"old");
File.WriteAllText(match,"old");
File.WriteAllText(modified,"user modified");
var other = Path.Combine(info.ManagedDir,"Other.dll");
File.WriteAllText(other,"unrelated");
var prompts = 0;
installer.ConfirmMigration = message => { prompts++; Console.WriteLine(message); return Task.FromResult(false); };
try { await Install(); throw new Exception("Missing cancellation"); } catch (OperationCanceledException) { }
Check(prompts == 1 && Directory.Exists(info.PatcherDir) && File.Exists(match) && !Directory.Exists(info.PluginDir), "decline");
var plan = new LegacyXrInstall(temp);
File.WriteAllText(match,"changed while prompt open");
try { plan.MoveToBackup(); throw new Exception("Changed file moved"); } catch (IOException) { }
File.WriteAllText(match,"old");
installer.ConfirmMigration = _ => { prompts++; return Task.FromResult(true); };
await Install();
Check(!File.Exists(match) && !Directory.Exists(info.PatcherDir) && File.ReadAllText(modified) == "user modified"
    && File.ReadAllText(other) == "unrelated" && locator.Inspect(temp).ModState == InstallState.FullyInstalled,"migration");
var backup = Directory.GetDirectories(Path.Combine(info.BepInExDir,"NOVR-backups")).Single();
Check(File.ReadAllText(Path.Combine(backup,"NuclearOption_Data","Managed",Path.GetFileName(match))) == "old" &&
    File.Exists(Path.Combine(backup,"BepInEx","patchers","NOVR","NOVR.Patcher.dll")), "recoverable backup");
await Install();
Check(prompts == 2 && info.Version.ToString() == "0.6.2-rc.2", "RC metadata and no repeated prompt");
try { await installer.UninstallBepInExAsync(info, progress, CancellationToken.None); throw new Exception("Backup lost"); }
catch (IOException) { Check(Directory.Exists(backup), "protected backup"); }
if (args.Length == 3)
{
    await installer.InstallOrUpdateNovrAsync(info, args[2], "0.6.1", progress, CancellationToken.None);
    Check(info.Version.ToString() == "0.6.1" && File.Exists(Path.Combine(info.PatcherDir, "NOVR.Patcher.dll")) &&
        !File.Exists(Path.Combine(info.PluginDir, "NOVR.XR.OpenXR.dll")), "switch back to stable");
    await Install();
    Check(info.Version.IsPreview && !Directory.Exists(info.PatcherDir) && Directory.Exists(backup), "upgrade again");
    Console.WriteLine("Stable rollback and repeat migration passed.");
}
Console.WriteLine("Clean install, uninstall, decline, changed files, backup, migration and repair passed.");

static void Check(bool value, string test)
{
    if (!value) throw new InvalidOperationException(test);
}
static void Copy(string from, string to)
{
    Directory.CreateDirectory(Path.GetDirectoryName(to)!);
    File.Copy(from,to);
}

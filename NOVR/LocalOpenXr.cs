using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using UnityEngine;
using UnityEngine.XR;

namespace NOVR;

// Unity 6000.3.28f1 Windows Mono x64. The native ABI is private. Never guess
// offsets on a different build. See tools/HudCueChecks/README.md for validation.
internal static class LocalOpenXr
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string name);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetModuleFileName(IntPtr module, StringBuilder name, int capacity);

    private delegate IntPtr GetManager();
    private delegate void Discover(IntPtr manager, IntPtr packages);
    private delegate void Rebuild(IntPtr manager);
    private delegate IntPtr ResolvePath(string name);

    private static bool Ready()
    {
        var displays = new List<XRDisplaySubsystemDescriptor>();
        var inputs = new List<XRInputSubsystemDescriptor>();
        SubsystemManager.GetSubsystemDescriptors(displays);
        SubsystemManager.GetSubsystemDescriptors(inputs);
        Debug.Log($"[NOVR] Local XR descriptors {displays.Count}/{inputs.Count}");
        if (displays.Exists(d => d.id == "OpenXR Display") && inputs.Exists(d => d.id == "OpenXR Input")) return true;
        if (displays.Count != 0 || inputs.Count != 0)
            throw new InvalidOperationException("Another XR provider is registered. Check NuclearOption_Data/UnitySubsystems.");
        return false;
    }

    // These are writable directory pointers. Unity copies the resulting paths
    // into its own cache. No executable code or game files are patched.
    private static unsafe void WithDirectory(IntPtr slot, IntPtr expected, string path, Action work)
    {
        if (Marshal.ReadIntPtr(slot) != expected) throw new InvalidOperationException("Unexpected Unity search path");
        fixed (byte* bytes = Encoding.UTF8.GetBytes(path + "\0"))
        {
            try
            {
                Marshal.WriteIntPtr(slot, (IntPtr)bytes);
                work();
            }
            finally { Marshal.WriteIntPtr(slot, expected); }
        }
    }

    internal static void Register(string folder)
    {
        if (Ready()) return;
        var player = GetModuleHandle("UnityPlayer.dll");
        var filename = new StringBuilder(32768);
        if (player == IntPtr.Zero || IntPtr.Size != 8 ||
            GetModuleFileName(player, filename, filename.Capacity) <= 0 || !LegacyXrInstall.Supports(filename.ToString()))
            throw new NotSupportedException($"NOVR needs an updated OpenXR adapter for Unity {Application.unityVersion}.");

        foreach (var file in new[] { "UnityOpenXR.dll", "openxr_loader.dll", "UnitySubsystems/UnityOpenXR/UnitySubsystemsManifest.json" })
            if (!File.Exists(Path.Combine(folder, file))) throw new FileNotFoundException("Missing NOVR file " + file);

        var data = new Uri(Path.GetFullPath(Application.dataPath) + Path.DirectorySeparatorChar);
        var relative = Uri.UnescapeDataString(data.MakeRelativeUri(new Uri(Path.GetFullPath(folder))).ToString());
        if (!relative.StartsWith("../", StringComparison.Ordinal)) throw new IOException("Unexpected NOVR location " + folder);

        // Resolve both libraries through Unity itself, so Mono and the native
        // subsystem loader share the same module and UnityPluginLoad lifecycle.
        var resolve = Marshal.GetDelegateForFunctionPointer<ResolvePath>(player + 0x5a66c0);
        var get = Marshal.GetDelegateForFunctionPointer<GetManager>(player + 0xb352f0);
        var discover = Marshal.GetDelegateForFunctionPointer<Discover>(player + 0xb36a60);
        var rebuild = Marshal.GetDelegateForFunctionPointer<Rebuild>(player + 0xb385e0);
        var manager = get();
        if (manager == IntPtr.Zero) throw new InvalidOperationException("No Unity subsystem manager");
        WithDirectory(player + 0x215cec8, player + 0x1e88150, relative + "/UnitySubsystems",
            () => discover(manager, IntPtr.Zero));
        rebuild(manager);
        WithDirectory(player + 0x215ca28, player + 0x1e7d1d0, relative, () =>
        {
            foreach (var name in new[] { "openxr_loader", "UnityOpenXR" })
                if (resolve(name) == IntPtr.Zero) throw new InvalidOperationException("Could not register " + name);
        });
        if (!Ready()) throw new InvalidOperationException("OpenXR descriptors missing");
    }
}

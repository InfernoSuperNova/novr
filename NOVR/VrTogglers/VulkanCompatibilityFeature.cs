using System;
using System.Runtime.InteropServices;
using UnityEngine;
using UnityEngine.XR.OpenXR.Features;

namespace NOVR.VrTogglers;

// With a late-loaded XR provider, Unity already owns the Vulkan device.
// On Proton the enable2 calls can return a second device instead. Prefer
// the original binding, which accepts Unity's existing device at session creation.
internal sealed unsafe class VulkanCompatibilityFeature : OpenXRFeature
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Extension
    {
        internal int Type;
        internal IntPtr Next;
        internal fixed byte Name[128];
        internal uint Version;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate int GetProc(ulong instance, IntPtr name, out IntPtr function);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate int Enumerate(IntPtr layer, uint capacity, uint* count, Extension* entries);

    private static readonly GetProc ResolveProc = Resolve;
    private static readonly Enumerate EnumerateProc = ListExtensions;
    private static GetProc _next = null!;
    private static Enumerate _enumerate = null!;
    private static bool _logged;

    protected override IntPtr HookGetInstanceProcAddr(IntPtr func)
    {
        if (func == IntPtr.Zero) return func;
        _next = Marshal.GetDelegateForFunctionPointer<GetProc>(func);
        Debug.Log("[NOVR] Testing original OpenXR Vulkan binding.");
        return Marshal.GetFunctionPointerForDelegate(ResolveProc);
    }

    private static int Resolve(ulong instance, IntPtr name, out IntPtr function)
    {
        var result = _next(instance, name, out function);
        if (result == 0 && function != IntPtr.Zero &&
            Marshal.PtrToStringAnsi(name) == "xrEnumerateInstanceExtensionProperties")
        {
            _enumerate = Marshal.GetDelegateForFunctionPointer<Enumerate>(function);
            function = Marshal.GetFunctionPointerForDelegate(EnumerateProc);
        }
        return result;
    }

    private static int ListExtensions(IntPtr layer, uint capacity, uint* count, Extension* entries)
    {
        var result = _enumerate(layer, capacity, count, entries);
        if (result != 0 || layer != IntPtr.Zero || count == null || entries == null || *count > capacity)
            return result;
        var original = false;
        uint newer = capacity;
        for (uint i = 0; i < *count; i++)
        {
            var name = Marshal.PtrToStringAnsi((IntPtr)entries[i].Name);
            if (name == "XR_KHR_vulkan_enable") original = true;
            if (name == "XR_KHR_vulkan_enable2") newer = i;
        }
        if (!original || newer >= *count) return result;
        for (var i = newer; i + 1 < *count; i++) entries[i] = entries[i + 1];
        (*count)--;
        if (!_logged)
        {
            _logged = true;
            Debug.Log("[NOVR] Selected XR_KHR_vulkan_enable for the existing Unity Vulkan device.");
        }
        return result;
    }
}

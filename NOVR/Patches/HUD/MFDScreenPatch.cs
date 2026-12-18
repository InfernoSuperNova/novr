using UnityEngine.UI;
using NOVR.PatchHelper;

namespace NOVR.Patches.HUD;

public class MFDScreenPatch
{
    [PatchPrefix(typeof(MFDScreen), nameof(MFDScreen.Setup))]
    private static void Setup(MFDScreen __instance)
    {
        if (__instance != null && __instance.TryGetComponent<Image>(out var image))
            image.enabled = false;
    }

    // VirtualMFD.Start() only closes screens registered in leftScreens/rightScreens. In 0.35,
    // FormationPanel sits under VirtualMFD/LeftScreens off-screen left with DisplayPanel active;
    // on a 16:9 monitor it is out of view, but in 360° VR it floats ~70° to the player's left.
    [PatchPostfix(typeof(VirtualMFD), "Start")]
    private static void HideInactiveScreensOnStart(VirtualMFD __instance)
    {
        if (__instance == null) return;

        foreach (var screen in __instance.GetComponentsInChildren<MFDScreen>(includeInactive: true))
        {
            if (screen == null || screen.isActive) continue;

            if (screen.TryGetComponent<Image>(out var image))
                image.enabled = false;

            var panel = screen.displayPanel != null
                ? screen.displayPanel
                : screen.transform.Find("DisplayPanel")?.gameObject;
            if (panel != null && panel.activeSelf)
                panel.SetActive(false);

            if (screen.highlight != null)
                screen.highlight.enabled = false;
        }
    }
}

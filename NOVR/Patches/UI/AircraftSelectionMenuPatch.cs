using NOVR.PatchHelper;

namespace NOVR.Patches.UI;

// SelectionMenu(Clone) is instantiated under GameplayUICanvas after UIRenderedCanvasBehavior has
// already converted the root canvas, so its scroll viewports and dropdown templates arrive with
// stencil Masks that hide text/rows under NOVR's world-space HUD render path.
internal static class AircraftSelectionMenuPatch
{
    [PatchPostfix(typeof(AircraftSelectionMenu), nameof(AircraftSelectionMenu.Initialize))]
    private static void Initialize(AircraftSelectionMenu __instance)
    {
        if (__instance == null) return;
        MaskHelper.ReplaceStencilMasksWithRectMasks(__instance.transform);
    }
}

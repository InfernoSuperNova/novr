using HarmonyLib;
using NOVR.VrUi.SpecialBehavior;
using NuclearOption.Networking.Lobbies;

namespace NOVR.Patches.UI;

// Runtime popups (error messages, Connect Failed / Joining dialog, lobby password prompt) each
// create their own screen-space overlay canvas that is invisible in VR. Attach
// NOVRRuntimePopupBehavior on Awake so each renders as a world-space VR screen from creation.
internal static class RuntimePopupPatch
{
    [HarmonyPatch(typeof(FlashErrorMessageSingleton), "Awake")]
    private static class ErrorMessages
    {
        [HarmonyPostfix]
        private static void Postfix(FlashErrorMessageSingleton __instance) =>
            NOVRRuntimePopupBehavior.Attach(__instance, NOVRRuntimePopupBehavior.PopupKind.Message);
    }

    [HarmonyPatch(typeof(JoinLobbyOverlay), "Awake")]
    private static class JoinDialog
    {
        [HarmonyPostfix]
        private static void Postfix(JoinLobbyOverlay __instance) =>
            NOVRRuntimePopupBehavior.Attach(__instance, NOVRRuntimePopupBehavior.PopupKind.Dialog);
    }

    [HarmonyPatch(typeof(LobbyPasswordPromptSingleton), "Awake")]
    private static class PasswordPrompt
    {
        [HarmonyPostfix]
        private static void Postfix(LobbyPasswordPromptSingleton __instance) =>
            NOVRRuntimePopupBehavior.Attach(__instance, NOVRRuntimePopupBehavior.PopupKind.Dialog);
    }
}

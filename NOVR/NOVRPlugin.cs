using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using BepInEx;
using BepInEx.Logging;
using HarmonyLib;
using NOVR.PatchHelper;
using NOVR.VrCamera;
using NOVR.VrUi;
using NOVR.VrUi.SpecialBehavior;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.XR;
using System.Windows.Forms;
using Application = UnityEngine.Application;
using Debug = UnityEngine.Debug;

namespace NOVR;

[BepInPlugin(
    "deltawing.novr",
    "NOVR",
    "0.6.2.0")]
public class NOVRPlugin : BaseUnityPlugin
{
    internal static string PluginFile => _instance.Info.Location;
    public static ManualLogSource LogSource => _instance?.Logger;
    
    private static NOVRPlugin _instance;
    public static string ModFolderPath { get; private set; }

    public NOVRPlugin()
    {
        
        _instance = this;
        ModFolderPath = Path.GetDirectoryName(Assembly.GetAssembly(typeof(NOVRPlugin)).Location);

        WarnIfLegacyUuvrFoldersExist();
        try
        {
            if (!PrepareOpenXr()) return;
        }
        catch (Exception e)
        {
            Logger.LogError(e);
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("NOVR_HUD_RENDER_TEST")))
                MessageBox.Show(e.Message, "NOVR could not start VR", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        
        InputTracking.trackingAcquired += TrackingAcquired;
        new ModConfiguration(Config);
#if NOVR_DEVELOPER_TOOLS
        if (Diagnostics.HudRenderTest.TryStart()) return;
#endif
        var harm = Harmony.CreateAndPatchAll(Assembly.GetExecutingAssembly());
        PatchLoader.Apply(harm);
        Core.Create();
    }

    private static bool PrepareOpenXr()
    {
#if NOVR_DEVELOPER_TOOLS
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("NOVR_HUD_RENDER_TEST")) &&
            Environment.GetEnvironmentVariable("NOVR_PERF_XR") != "1") return true;
#endif
        var old = new LegacyXrInstall(Paths.GameRootPath);
        if (old.Found && LegacyXrInstall.Supports(Path.Combine(Paths.GameRootPath, "UnityPlayer.dll")) &&
            MessageBox.Show(old.Prompt + "\n\nIf you continue, restart Nuclear Option afterwards.",
                "NOVR migration", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.Yes)
        {
            var backup = old.MoveToBackup();
            MessageBox.Show("Restart Nuclear Option to load the self-contained version.\nBackup folder " + backup, "NOVR");
            return false;
        }
        LocalOpenXr.Register(ModFolderPath);
        return true;
    }

    private void TrackingAcquired(XRNodeState obj)
    {
        NOVRHeadsetData.CalibrateTranslationIfNeeded();
    }
     
    private void Awake()
    {

    }

    private void WarnIfLegacyUuvrFoldersExist()
    {
        var bepInExRootPath = BepInEx.Paths.BepInExRootPath;
        var legacyPluginPath = Path.Combine(bepInExRootPath, "Plugins", "UUVR");
        var legacyPatcherPath = Path.Combine(bepInExRootPath, "Patchers", "UUVR");

        var hasLegacyPluginFolder = Directory.Exists(legacyPluginPath);
        var hasLegacyPatcherFolder = Directory.Exists(legacyPatcherPath);

        if (!hasLegacyPluginFolder && !hasLegacyPatcherFolder)
        {
            return;
        }

        var message =
            "NOVR detected legacy UUVR files in your BepInEx install.\n\n" +
            "This is a hard conflict and will cause NOVR to break or fail to load correctly.\n\n" +
            "Click Delete to remove them now.\n\n" +
            $"{(hasLegacyPluginFolder ? $"- {legacyPluginPath}\n" : string.Empty)}" +
            $"{(hasLegacyPatcherFolder ? $"- {legacyPatcherPath}\n" : string.Empty)}";

        var result = ShowLegacyUuvrConflictDialog(message);

        if (result != DialogResult.Yes)
        {
            return;
        }

        DeleteLegacyUuvrFolders(
            hasLegacyPluginFolder ? legacyPluginPath : null,
            hasLegacyPatcherFolder ? legacyPatcherPath : null);
    }

    private void DeleteLegacyUuvrFolders(params string?[] foldersToDelete)
    {
        var deletedAnyFolders = false;
        foreach (var folder in foldersToDelete.Where(folder => !string.IsNullOrWhiteSpace(folder)))
        {
            try
            {
                if (Directory.Exists(folder))
                {
                    Directory.Delete(folder, true);
                    deletedAnyFolders = true;
                }
            }
            catch (Exception exception)
            {
                Debug.LogError($"NOVR failed to delete legacy UUVR folder '{folder}': {exception}");
            }
        }

        if (deletedAnyFolders)
        {
            MessageBox.Show(
                "Legacy UUVR folder(s) were deleted.\n\nPlease restart the game to finish removing the conflict.",
                "NOVR",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
            Application.Quit();
        }
    }

    private static DialogResult ShowLegacyUuvrConflictDialog(string message)
    {
        using var dialog = new LegacyUuvrConflictForm(message);
        return dialog.ShowDialog();
    }

    private sealed class LegacyUuvrConflictForm : Form
    {
        public LegacyUuvrConflictForm(string message)
        {
            Text = "NOVR - UUVR Conflict Detected";
            StartPosition = FormStartPosition.CenterScreen;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MinimizeBox = false;
            MaximizeBox = false;
            ShowInTaskbar = false;
            TopMost = true;
            ClientSize = new Size(680, 260);
            Padding = new Padding(16);
            Font = SystemFonts.MessageBoxFont;

            var warningLabel = new Label
            {
                Dock = DockStyle.Fill,
                Text = message,
                AutoSize = false
            };

            var buttonPanel = new FlowLayoutPanel
            {
                Dock = DockStyle.Bottom,
                Height = 44,
                FlowDirection = FlowDirection.RightToLeft,
                WrapContents = false
            };

            var deleteAndRestartButton = new Button
            {
                Text = "Delete",
                DialogResult = DialogResult.Yes,
                AutoSize = true,
                MinimumSize = new Size(100, 30)
            };

            var cancelButton = new Button
            {
                Text = "Cancel",
                DialogResult = DialogResult.Cancel,
                AutoSize = true,
                MinimumSize = new Size(90, 30)
            };

            buttonPanel.Controls.Add(deleteAndRestartButton);
            buttonPanel.Controls.Add(cancelButton);

            AcceptButton = deleteAndRestartButton;
            CancelButton = cancelButton;

            Controls.Add(warningLabel);
            Controls.Add(buttonPanel);
        }
    }
    
    
}

using System.Collections.Generic;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.Layouts;
using UnityEngine.InputSystem.XR;
using UnityEngine.XR;
using UnityEngine.XR.OpenXR;
using UnityEngine.XR.OpenXR.Features;
using InputDevice = UnityEngine.InputSystem.InputDevice;
using GazePose = UnityEngine.InputSystem.XR.PoseControl;

namespace NOVR;

// Requested at OpenXR startup for Eyes mounts, including the default selector.
// An unavailable extension leaves the headset as the pointing reference.
public sealed class HudGazeProfile : OpenXRInteractionFeature
{
    private const string Extension = "XR_EXT_eye_gaze_interaction";
    private const string Product = "NOVR Eye Gaze";
    public const string featureId = "novr.hud.eye-gaze";

    [InputControlLayout(displayName = Product)]
    public sealed class HudEyeTracker : InputDevice
    {
        [InputControl(layout = "Pose")]
        public GazePose gaze { get; private set; } = null!;
        protected override void FinishSetup()
        {
            base.FinishSetup();
            gaze = GetChildControl<GazePose>("gaze");
        }
    }

    protected override void RegisterDeviceLayout() =>
        InputSystem.RegisterLayout<HudEyeTracker>(matches: new InputDeviceMatcher()
            .WithInterface(XRUtilities.InterfaceMatchAnyVersion).WithProduct(Product));

    protected override void UnregisterDeviceLayout() => InputSystem.RemoveLayout(nameof(HudEyeTracker));
    protected override string GetDeviceLayoutName() => nameof(HudEyeTracker);

    protected override void RegisterActionMapsWithRuntime()
    {
        if (!OpenXRRuntime.IsExtensionEnabled(Extension)) return;
        AddActionMap(new ActionMapConfig
        {
            name = "novrhudgaze", localizedName = Product,
            desiredInteractionProfile = "/interaction_profiles/ext/eye_gaze_interaction",
            manufacturer = "", serialNumber = "",
            deviceInfos = new List<DeviceConfig> { new()
            {
                characteristics = InputDeviceCharacteristics.EyeTracking | InputDeviceCharacteristics.TrackedDevice,
                userPath = "/user/eyes_ext"
            }},
            actions = new List<ActionConfig> { new()
            {
                name = "gaze", localizedName = "Gaze", type = ActionType.Pose,
                usages = new List<string> { "Gaze" },
                bindings = new List<ActionBinding> { new() { interactionPath = "/input/gaze_ext/pose" } }
            }}
        });
    }

    internal static bool TryRotation(out Quaternion rotation)
    {
        rotation = Quaternion.identity;
        var tracker = InputSystem.GetDevice<HudEyeTracker>();
        if (tracker == null || !tracker.enabled || !tracker.gaze.isTracked.isPressed ||
            (tracker.gaze.trackingState.ReadValue() & (int)InputTrackingState.Rotation) == 0) return false;
        rotation = tracker.gaze.rotation.ReadValue();
        return Quaternion.Dot(rotation, rotation) > .9f;
    }
}

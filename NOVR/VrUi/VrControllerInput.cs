using System.Collections.Generic;
using System.Text;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.XR;
using UnityEngine.XR;

namespace NOVR.VrUi
{
    internal static class VrControllerInput
    {
        private static bool _leftTriggerWasPressedCache;
        private static bool _rightTriggerWasPressedCache;

        private static InputAction? _rightAimPos;
        private static InputAction? _rightAimRot;
        private static InputAction? _leftAimPos;
        private static InputAction? _leftAimRot;
        private static InputAction? _rightTrigger;
        private static InputAction? _leftTrigger;
        private static InputAction? _rightGrip;
        private static InputAction? _leftGrip;
        private static InputAction? _rightTriggerTouch;
        private static InputAction? _leftTriggerTouch;
        // Face buttons / stick click used as explicit "switch to controller
        // mode" inputs; hand-tracking gestures cannot actuate any of these.
        private static InputAction? _rightModeButton;
        private static InputAction? _leftModeButton;
        private static InputAction? _headPos;
        private static InputAction? _headRot;
        private static bool _actionsInitialized;

        // Frame cache — all raw tracking data read once per frame
        private static int _cachedFrame = -1;
        private static bool _rightValid, _leftValid, _headValid;
        private static Vector3 _rawRightPos, _rawLeftPos, _rawHeadPos;
        private static Quaternion _rawRightRot, _rawLeftRot, _rawHeadRot;
        private static float _rawRightTrigger, _rawLeftTrigger;
        private static float _rawRightGrip, _rawLeftGrip;
        private static float _rawRightTriggerTouch, _rawLeftTriggerTouch;
        private static float _rawRightModeButton, _rawLeftModeButton;

        // Per-frame edge detection — GetTriggerWasPressedThisFrame and
        // GetTriggerWasReleasedThisFrame are idempotent within a frame so a
        // consumer (e.g. VrUiCursor) can poll them from multiple call sites in
        // the same Update without the second call seeing a cache the first
        // call already advanced.
        private static int _triggerEdgeFrame = -1;
        private static bool _leftTriggerPressedThisFrame;
        private static bool _rightTriggerPressedThisFrame;
        private static bool _leftTriggerReleasedThisFrame;
        private static bool _rightTriggerReleasedThisFrame;
        private static bool _leftGripWasPressedCache;
        private static bool _rightGripWasPressedCache;
        private static bool _leftGripPressedThisFrame;
        private static bool _rightGripPressedThisFrame;
        private static bool _leftModeButtonWasPressedCache;
        private static bool _rightModeButtonWasPressedCache;
        private static bool _leftModeButtonPressedThisFrame;
        private static bool _rightModeButtonPressedThisFrame;
        private static bool _leftTriggerPressTrusted;
        private static bool _rightTriggerPressTrusted;

        // Filtered tracking-space poses
        private static Vector3 _filtRightPos, _filtLeftPos;
        private static Quaternion _filtRightRot, _filtLeftRot;
        private static bool _filtInitialized;

        // Filter instances (lazy-created)
        private static OneEuroQuaternionFilter? _rightRotFilter;
        private static OneEuroQuaternionFilter? _leftRotFilter;

        // XR Rig transform (lazy, refreshed periodically)
        private static Transform? _xrRig;
        private static int _rigSearchFrame;

        // Throttled diagnostic logging
        private static float _lastDiagLogTime = -100f;
        private const float DiagLogInterval = 1f;

        // --- Internal: cache/refresh poses once per frame ---
        private static void EnsureFrame()
        {
            if (Time.frameCount == _cachedFrame)
                return;
            _cachedFrame = Time.frameCount;

            EnsureActions();

            // Read raw tracking data
            _rightValid = TryReadRawPose(_rightAimPos, _rightAimRot, out _rawRightPos, out _rawRightRot);
            _leftValid = TryReadRawPose(_leftAimPos, _leftAimRot, out _rawLeftPos, out _rawLeftRot);
            _headValid = TryReadRawPose(_headPos, _headRot, out _rawHeadPos, out _rawHeadRot);
            _rawRightTrigger = TryReadFloat(_rightTrigger);
            _rawLeftTrigger = TryReadFloat(_leftTrigger);
            _rawRightGrip = TryReadFloat(_rightGrip);
            _rawLeftGrip = TryReadFloat(_leftGrip);
            _rawRightTriggerTouch = TryReadFloat(_rightTriggerTouch);
            _rawLeftTriggerTouch = TryReadFloat(_leftTriggerTouch);
            _rawRightModeButton = TryReadFloat(_rightModeButton);
            _rawLeftModeButton = TryReadFloat(_leftModeButton);

            // Initialize filters on first valid data
            if (!_filtInitialized)
            {
                if (_rightValid)
                {
                    _rightRotFilter = new OneEuroQuaternionFilter(1.2f, 0.15f, 1f);
                    _rightRotFilter.Reset(_rawRightRot);
                    _filtRightRot = _rawRightRot;
                    _filtRightPos = _rawRightPos;
                }
                if (_leftValid)
                {
                    _leftRotFilter = new OneEuroQuaternionFilter(1.2f, 0.15f, 1f);
                    _leftRotFilter.Reset(_rawLeftRot);
                    _filtLeftRot = _rawLeftRot;
                    _filtLeftPos = _rawLeftPos;
                }
                _filtInitialized = true;
            }

            // Apply filters
            float dt = Time.unscaledDeltaTime;

            if (_rightValid)
            {
                if (_rightRotFilter == null)
                {
                    _rightRotFilter = new OneEuroQuaternionFilter(1.2f, 0.15f, 1f);
                    _rightRotFilter.Reset(_rawRightRot);
                    _filtRightRot = _rawRightRot;
                    _filtRightPos = _rawRightPos;
                }
                else
                {
                    _filtRightRot = _rightRotFilter.Filter(_rawRightRot, dt);
                    _filtRightPos = FilterPositionEma(_rawRightPos, _filtRightPos, dt);
                }
            }
            if (_leftValid)
            {
                if (_leftRotFilter == null)
                {
                    _leftRotFilter = new OneEuroQuaternionFilter(1.2f, 0.15f, 1f);
                    _leftRotFilter.Reset(_rawLeftRot);
                    _filtLeftRot = _rawLeftRot;
                    _filtLeftPos = _rawLeftPos;
                }
                else
                {
                    _filtLeftRot = _leftRotFilter.Filter(_rawLeftRot, dt);
                    _filtLeftPos = FilterPositionEma(_rawLeftPos, _filtLeftPos, dt);
                }
            }

            // Refresh XR rig periodically
            RefreshRig();

            // Throttled diagnostic — logs raw vs filtered pose once per second
            // Gated behind VerboseDiagnostics to avoid string allocs and Camera.main queries.
            if (ModConfiguration.Instance != null && ModConfiguration.Instance.VerboseDiagnostics.Value)
            {
                float now = Time.unscaledTime;
                if (now - _lastDiagLogTime > DiagLogInterval)
                {
                    _lastDiagLogTime = now;
                    string msg = $"[VrControllerInput] R_valid={_rightValid} rawPos={_rawRightPos} filtPos={_filtRightPos} | L_valid={_leftValid} rawPos={_rawLeftPos} filtPos={_filtLeftPos} | headValid={_headValid} rawHead={_rawHeadPos} rig={(_xrRig != null ? _xrRig.name : "<null>")} camMain={(Camera.main != null ? Camera.main.name : "<null>")} camParent={(Camera.main != null && Camera.main.transform.parent != null ? Camera.main.transform.parent.name : "<null>")}";
                    if (NOVRPlugin.LogSource != null) NOVRPlugin.LogSource.LogMessage(msg);
                    else Debug.Log(msg);
                }
            }
        }

        private static Vector3 FilterPositionEma(Vector3 raw, Vector3 smoothed, float dt)
        {
            if (dt <= 0f) return raw;
            float cutoff = 8f;
            float alpha = 1f - Mathf.Exp(-dt * cutoff);
            return Vector3.Lerp(smoothed, raw, alpha);
        }

        private static bool TryReadRawPose(InputAction? posAction, InputAction? rotAction,
            out Vector3 pos, out Quaternion rot)
        {
            pos = Vector3.zero;
            rot = Quaternion.identity;
            if (posAction == null || rotAction == null) return false;
            try
            {
                Vector3 p = posAction.ReadValue<Vector3>();
                Quaternion r = rotAction.ReadValue<Quaternion>();
                if (p.sqrMagnitude > 0.0001f || Quaternion.Angle(r, Quaternion.identity) > 0.1f)
                {
                    pos = p;
                    rot = r;
                    return true;
                }
            }
            catch { }
            return false;
        }

        private static float TryReadFloat(InputAction? action)
        {
            if (action == null) return 0f;
            try { return action.ReadValue<float>(); }
            catch { return 0f; }
        }

        private static void RefreshRig()
        {
            if (_xrRig != null && Time.frameCount - _rigSearchFrame <= 120)
                return;
            _rigSearchFrame = Time.frameCount;
            var cam = Camera.main;
            if (cam != null)
                _xrRig = cam.transform.parent ?? cam.transform;
        }

        // --- Existing methods (unchanged) ---

        private static void EnsureActions()
        {
            if (_actionsInitialized) return;
            _actionsInitialized = true;

            _rightAimPos = new InputAction(binding: "<XRController>{RightHand}/pointerPosition");
            _rightAimPos.AddBinding("<XRController>{RightHand}/devicePosition");
            _rightAimRot = new InputAction(binding: "<XRController>{RightHand}/pointerRotation");
            _rightAimRot.AddBinding("<XRController>{RightHand}/deviceRotation");
            _leftAimPos = new InputAction(binding: "<XRController>{LeftHand}/pointerPosition");
            _leftAimPos.AddBinding("<XRController>{LeftHand}/devicePosition");
            _leftAimRot = new InputAction(binding: "<XRController>{LeftHand}/pointerRotation");
            _leftAimRot.AddBinding("<XRController>{LeftHand}/deviceRotation");

            _rightTrigger = new InputAction(type: InputActionType.Button, binding: "<XRController>{RightHand}/triggerPressed");
            _rightTrigger.AddBinding("<XRController>{RightHand}/trigger");
            _leftTrigger = new InputAction(type: InputActionType.Button, binding: "<XRController>{LeftHand}/triggerPressed");
            _leftTrigger.AddBinding("<XRController>{LeftHand}/trigger");

            _rightGrip = new InputAction(type: InputActionType.Button, binding: "<XRController>{RightHand}/gripPressed");
            _rightGrip.AddBinding("<XRController>{RightHand}/grip");
            _leftGrip = new InputAction(type: InputActionType.Button, binding: "<XRController>{LeftHand}/gripPressed");
            _leftGrip.AddBinding("<XRController>{LeftHand}/grip");

            _rightTriggerTouch = new InputAction(binding: "<XRController>{RightHand}/triggerTouched");
            _leftTriggerTouch = new InputAction(binding: "<XRController>{LeftHand}/triggerTouched");

            _rightModeButton = new InputAction(type: InputActionType.Button, binding: "<XRController>{RightHand}/primaryButton");
            _rightModeButton.AddBinding("<XRController>{RightHand}/secondaryButton");
            _rightModeButton.AddBinding("<XRController>{RightHand}/thumbstickClicked");
            _rightModeButton.AddBinding("<XRController>{RightHand}/{Primary2DAxisClick}");
            _leftModeButton = new InputAction(type: InputActionType.Button, binding: "<XRController>{LeftHand}/primaryButton");
            _leftModeButton.AddBinding("<XRController>{LeftHand}/secondaryButton");
            _leftModeButton.AddBinding("<XRController>{LeftHand}/thumbstickClicked");
            _leftModeButton.AddBinding("<XRController>{LeftHand}/{Primary2DAxisClick}");

            _headPos = new InputAction(binding: "<XRHMD>/centerEyePosition");
            _headPos.AddBinding("<XRHMD>/devicePosition");
            _headRot = new InputAction(binding: "<XRHMD>/centerEyeRotation");
            _headRot.AddBinding("<XRHMD>/deviceRotation");

            // Disable and hard-reset any existing hand-tracking devices BEFORE enabling
            // aim actions, so stale dontReset pose controls cannot latch into the Value
            // actions on enable and hijack Auto cursor mode.
            InputSystem.onDeviceChange += OnDeviceChange;

            foreach (var device in InputSystem.devices)
                DisableIfHandTrackingDevice(device);

            _rightAimPos.Enable();
            _rightAimRot.Enable();
            _leftAimPos.Enable();
            _leftAimRot.Enable();
            _rightTrigger.Enable();
            _leftTrigger.Enable();
            _rightGrip.Enable();
            _leftGrip.Enable();
            _rightTriggerTouch.Enable();
            _leftTriggerTouch.Enable();
            _rightModeButton.Enable();
            _leftModeButton.Enable();
            _headPos.Enable();
            _headRot.Enable();
        }

        private static void OnDeviceChange(UnityEngine.InputSystem.InputDevice device, InputDeviceChange change)
        {
            if (ModConfiguration.Instance != null && ModConfiguration.Instance.VerboseDiagnostics.Value)
                Debug.Log($"[VrControllerInput] DeviceChange: {change} name={device.name} layout={device.layout}");
            if (change == InputDeviceChange.Added)
                DisableIfHandTrackingDevice(device);
            if (change == InputDeviceChange.Added || change == InputDeviceChange.Removed)
                LogDiagnostics();
        }

        // The hand-interaction OpenXR profile is registered so runtimes deliver
        // tracked hands as distinguishable HandInteraction devices rather than
        // emulated Touch controllers, but the mod does not use hand input:
        // disable and hard-reset the devices so bare hands never move the cursor or click.
        private static void DisableIfHandTrackingDevice(UnityEngine.InputSystem.InputDevice device)
        {
            if (device == null || !device.enabled)
                return;
            if (device.layout != "HandInteraction" && device.description.product != "Hand Interaction OpenXR")
                return;

            InputSystem.DisableDevice(device);
            InputSystem.ResetDevice(device, alsoResetDontResetControls: true);
            Debug.Log($"[VrControllerInput] Disabled hand tracking device '{device.name}' (layout={device.layout}); hands are intentionally ignored.");
        }

        /// <summary>
        /// Reads the head pose from the cached frame data.
        /// Returns false if no head pose is available.
        /// </summary>
        public static bool TryGetHeadPose(out Vector3 position, out Quaternion rotation)
        {
            EnsureFrame();
            if (_headValid)
            {
                position = _rawHeadPos;
                rotation = _rawHeadRot;
                return true;
            }
            position = Vector3.zero;
            rotation = Quaternion.identity;
            return false;
        }

        /// <summary>
        /// Returns the filtered controller pose in tracking space.
        /// </summary>
        public static bool TryGetPose(XRNode hand, out Vector3 position, out Quaternion rotation)
        {
            EnsureFrame();

            bool isLeft = hand == XRNode.LeftHand;
            bool valid = isLeft ? _leftValid : _rightValid;

            if (valid)
            {
                position = isLeft ? _filtLeftPos : _filtRightPos;
                rotation = isLeft ? _filtLeftRot : _filtRightRot;
                return true;
            }

            position = Vector3.zero;
            rotation = Quaternion.identity;
            return false;
        }

        /// <summary>
        /// Converts a filtered controller pose from tracking space to world space
        /// using the XR rig transform. No headset data is used — the controller
        /// and headset are in the same tracking space, so we transform directly.
        /// </summary>
        public static bool TryGetPoseInWorldSpace(XRNode hand, Vector3 cameraWorldPos,
            out Vector3 worldPosition, out Quaternion worldRotation)
        {
            EnsureFrame();

            bool isLeft = hand == XRNode.LeftHand;
            bool valid = isLeft ? _leftValid : _rightValid;
            Vector3 trackingPos = isLeft ? _filtLeftPos : _filtRightPos;
            Quaternion trackingRot = isLeft ? _filtLeftRot : _filtRightRot;

            if (valid)
            {
                // Position: controller at head-relative offset from the calibrated headset
                // world position. Using NOVRHeadsetData.Translation (rather than Camera.main's
                // transform) keeps the controller's world position stable when Camera.main
                // changes between scenes (e.g. menu → mission picker swap).
                // Subtracting rawHeadPos removes the HMD height, so a controller at
                // chest height IRL (trackingPos.y ≈ 0.8) appears at chest height
                // in game rather than at eye-level + 0.8.
                // Rotation: controller's own tracking orientation — not multiplied by
                // headset rotation, so the ray direction does not follow the HMD / aircraft.
                worldPosition = NOVRHeadsetData.Translation + (trackingPos - _rawHeadPos);
                worldRotation = trackingRot;
                return true;
            }

            worldPosition = Vector3.zero;
            worldRotation = Quaternion.identity;
            return false;
        }

        internal static void LogDiagnostics()
        {
            EnsureFrame();

            var sb = new StringBuilder();
            sb.AppendLine("=== VrControllerInput Diagnostics ===");

            sb.AppendLine("--- InputSystem.devices ---");
            foreach (var d in InputSystem.devices)
            {
                bool isXR = d is XRController;
                sb.AppendLine($"  {(isXR ? "[XR]" : "     ")} name={d.name} layout={d.layout} usages=[{string.Join(",", d.usages)}] desc.interface={d.description.interfaceName} desc.product={d.description.product}");
            }

            sb.AppendLine("--- InputSystem.GetUnsupportedDevices ---");
            foreach (var d in InputSystem.GetUnsupportedDevices())
                sb.AppendLine($"  interface={d.interfaceName} product={d.product} manufacturer={d.manufacturer}");

            sb.AppendLine("--- XRInputSubsystem ---");
            var subsystems = new List<XRInputSubsystem>();
            SubsystemManager.GetSubsystems(subsystems);
            foreach (var s in subsystems)
                sb.AppendLine($"  running={s.running}");

            try
            {
                var openXRSettingsType = System.Type.GetType("UnityEngine.XR.OpenXR.OpenXRSettings, Unity.XR.OpenXR");
                if (openXRSettingsType != null)
                {
                    var instanceProp = openXRSettingsType.GetProperty("Instance", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public);
                    if (instanceProp != null)
                    {
                        var instance = instanceProp.GetValue(null);
                        var featuresProp = openXRSettingsType.GetProperty("features");
                        if (featuresProp != null && instance != null)
                        {
                            var features = featuresProp.GetValue(instance) as System.Collections.IList;
                            if (features != null)
                            {
                                sb.AppendLine("--- OpenXR Features ---");
                                foreach (var f in features)
                                {
                                    var nameProp = f.GetType().GetProperty("name");
                                    var enabledProp = f.GetType().GetProperty("enabled");
                                    string fName = nameProp?.GetValue(f)?.ToString() ?? "(no name)";
                                    bool fEnabled = enabledProp != null && (bool)(enabledProp.GetValue(f) ?? false);
                                    sb.AppendLine($"  {fName} enabled={fEnabled}");
                                }
                            }
                        }
                    }
                }
            }
            catch { }

            sb.AppendLine("--- Filtered poses (tracking space) ---");
            sb.AppendLine($"  RightHand pos={_filtRightPos:F3} rot={_filtRightRot.eulerAngles:F3}");
            sb.AppendLine($"  LeftHand  pos={_filtLeftPos:F3} rot={_filtLeftRot.eulerAngles:F3}");
            sb.AppendLine($"  RightHand trigger={_rawRightTrigger:F2}");
            sb.AppendLine($"  LeftHand  trigger={_rawLeftTrigger:F2}");

            sb.AppendLine("--- Rig transform ---");
            if (_xrRig != null)
                sb.AppendLine($"  name={_xrRig.name} pos={_xrRig.position:F3} rot={_xrRig.rotation.eulerAngles:F3}");
            else
                sb.AppendLine("  (null)");

            sb.AppendLine("=== End Diagnostics ===");
            Debug.Log(sb.ToString());
        }

        public static bool GetTrigger(XRNode hand)
        {
            EnsureFrame();
            return hand == XRNode.LeftHand ? _rawLeftTrigger > 0.5f : _rawRightTrigger > 0.5f;
        }

        public static bool GetTriggerWasPressedThisFrame(XRNode hand)
        {
            EnsureTriggerEdgeCache();
            return hand == XRNode.LeftHand ? _leftTriggerPressedThisFrame : _rightTriggerPressedThisFrame;
        }

        public static bool GetTriggerWasReleasedThisFrame(XRNode hand)
        {
            EnsureTriggerEdgeCache();
            return hand == XRNode.LeftHand ? _leftTriggerReleasedThisFrame : _rightTriggerReleasedThisFrame;
        }

        public static bool GetGripWasPressedThisFrame(XRNode hand)
        {
            EnsureTriggerEdgeCache();
            return hand == XRNode.LeftHand ? _leftGripPressedThisFrame : _rightGripPressedThisFrame;
        }

        /// <summary>
        /// Trigger press edge suitable for switching the cursor into controller
        /// mode. On Touch-family controllers the press only counts when the
        /// capacitive triggerTouched sensor is also active — a finger physically
        /// on the trigger — which Virtual Desktop's hand-tracking controller
        /// emulation (air pinch = trigger) never reports. Non-Touch controllers
        /// (Vive, Index, Simple) have no such emulation and pass through as-is.
        /// </summary>
        public static bool GetModeSwitchTriggerWasPressedThisFrame(XRNode hand)
        {
            EnsureTriggerEdgeCache();
            return hand == XRNode.LeftHand ? _leftTriggerPressTrusted : _rightTriggerPressTrusted;
        }

        /// <summary>
        /// Face button (A/B/X/Y), thumbstick or trackpad click press edge.
        /// Hand-tracking gestures cannot actuate any of these, so they are
        /// always a trustworthy "switch to controller mode" signal.
        /// </summary>
        public static bool GetModeSwitchButtonWasPressedThisFrame(XRNode hand)
        {
            EnsureTriggerEdgeCache();
            return hand == XRNode.LeftHand ? _leftModeButtonPressedThisFrame : _rightModeButtonPressedThisFrame;
        }

        private static bool IsTriggerPressTrusted(InputAction? triggerAction, float rawTouch)
        {
            if (rawTouch > 0.5f)
                return true;

            // No touch signal: trust the press unless it comes from a
            // Touch-family layout, whose real triggers always report touch
            // before they report a pull. Unity OpenXR registers Quest Touch
            // Plus/Pro as "QuestTouchPlusController" / "QuestProTouchController".
            var layout = triggerAction?.activeControl?.device?.layout ?? "";
            return !layout.Contains("OculusTouch")
                && !layout.Contains("QuestTouchPlus")
                && !layout.Contains("QuestProTouch")
                && !layout.Contains("MetaQuestTouch");
        }

        private static void EnsureTriggerEdgeCache()
        {
            EnsureFrame();
            if (Time.frameCount == _triggerEdgeFrame)
                return;

            _triggerEdgeFrame = Time.frameCount;

            bool leftNow = _rawLeftTrigger > 0.5f;
            bool rightNow = _rawRightTrigger > 0.5f;

            _leftTriggerPressedThisFrame = leftNow && !_leftTriggerWasPressedCache;
            _rightTriggerPressedThisFrame = rightNow && !_rightTriggerWasPressedCache;
            _leftTriggerReleasedThisFrame = !leftNow && _leftTriggerWasPressedCache;
            _rightTriggerReleasedThisFrame = !rightNow && _rightTriggerWasPressedCache;

            _leftTriggerWasPressedCache = leftNow;
            _rightTriggerWasPressedCache = rightNow;

            _leftTriggerPressTrusted = _leftTriggerPressedThisFrame
                && IsTriggerPressTrusted(_leftTrigger, _rawLeftTriggerTouch);
            _rightTriggerPressTrusted = _rightTriggerPressedThisFrame
                && IsTriggerPressTrusted(_rightTrigger, _rawRightTriggerTouch);

            bool leftModeButtonNow = _rawLeftModeButton > 0.5f;
            bool rightModeButtonNow = _rawRightModeButton > 0.5f;

            _leftModeButtonPressedThisFrame = leftModeButtonNow && !_leftModeButtonWasPressedCache;
            _rightModeButtonPressedThisFrame = rightModeButtonNow && !_rightModeButtonWasPressedCache;

            _leftModeButtonWasPressedCache = leftModeButtonNow;
            _rightModeButtonWasPressedCache = rightModeButtonNow;

            bool leftGripNow = _rawLeftGrip > 0.5f;
            bool rightGripNow = _rawRightGrip > 0.5f;

            _leftGripPressedThisFrame = leftGripNow && !_leftGripWasPressedCache;
            _rightGripPressedThisFrame = rightGripNow && !_rightGripWasPressedCache;

            _leftGripWasPressedCache = leftGripNow;
            _rightGripWasPressedCache = rightGripNow;
        }

        public static bool TryGetDominantHand(out Vector3 position, out Quaternion rotation, out bool triggerPressed)
        {
            EnsureFrame();

            Vector3 camWorldPos = APIBus.CockpitHudCamera != null
                ? APIBus.CockpitHudCamera.transform.position
                : Vector3.zero;

            bool leftValid = TryGetPoseInWorldSpace(XRNode.LeftHand, camWorldPos, out var leftPos, out var leftRot);
            bool rightValid = TryGetPoseInWorldSpace(XRNode.RightHand, camWorldPos, out var rightPos, out var rightRot);

            if (leftValid && !rightValid)
            {
                position = leftPos;
                rotation = leftRot;
                triggerPressed = _rawLeftTrigger > 0.5f;
                return true;
            }
            if (rightValid && !leftValid)
            {
                position = rightPos;
                rotation = rightRot;
                triggerPressed = _rawRightTrigger > 0.5f;
                return true;
            }

            if (!leftValid && !rightValid)
            {
                position = Vector3.zero;
                rotation = Quaternion.identity;
                triggerPressed = false;
                return false;
            }

            bool rightTrigger = _rawRightTrigger > 0.5f;
            bool leftTrigger = _rawLeftTrigger > 0.5f;

            if (rightTrigger)
            {
                position = rightPos;
                rotation = rightRot;
                triggerPressed = true;
                return true;
            }
            // Keep the same ray on release so a left-hand press can finish its UI click.
            if (leftTrigger || GetTriggerWasReleasedThisFrame(XRNode.LeftHand))
            {
                position = leftPos;
                rotation = leftRot;
                triggerPressed = leftTrigger;
                return true;
            }

            position = rightPos;
            rotation = rightRot;
            triggerPressed = false;
            return true;
        }
    }
}

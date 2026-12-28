using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem;
using UnityEngine.UI;
using UnityEngine.XR;

namespace NOVR.VrUi;

[DefaultExecutionOrder(-1000)]
public class VrUiCursor: NOVRBehaviour
{
    public static VrUiCursor? Instance { get; private set; }
    public static VrUiCursor? I => Instance;
    private static int _instanceCount;
    private int _instanceId;

    public bool IsActive => _cursor != null && _cursor.activeSelf;
    public Vector3 CursorPosition => _cursor != null ? _cursor.transform.position : Vector3.zero;

    protected override void Awake()
    {
        base.Awake();
        _instanceId = ++_instanceCount;
        if (Instance != null && Instance != this)
            if (NOVRPlugin.LogSource != null)
                NOVRPlugin.LogSource.LogMessage($"[VrUiCursor] WARNING: Instance already set (id={Instance._instanceId}), overwriting with new instance id={_instanceId}");
        Instance = this;
        if (NOVRPlugin.LogSource != null)
            NOVRPlugin.LogSource.LogMessage($"[VrUiCursor] Awake id={_instanceId} name={name} parent={(transform.parent != null ? transform.parent.name : "<none>")}");
    }

    private void OnDestroy()
    {
        if (Instance == this)
        {
            Instance = null;
            if (NOVRPlugin.LogSource != null)
                NOVRPlugin.LogSource.LogMessage($"[VrUiCursor] OnDestroy id={_instanceId}");
        }
    }

    private Texture2D? _texture;
    private const float DefaultProjectionDistance = 5;
    private const float CursorCanvasScale = 0.001f;
    private const int CursorTextureSize = 64;
    private const float CursorRingRadius = 12f;
    private const float CursorRingThickness = 4f;
    private const float CursorIdlePulseScale = 0.035f;
    private const float CursorIdlePulseSpeed = 5.5f;
    private const float CursorHoverScale = 1.18f;
    private const float CursorPressedScale = 0.84f;
    private const float CursorClickPulseScale = 0.22f;
    private const float CursorClickPulseDuration = 0.18f;
    private const float CursorAnimationLerpSpeed = 24f;
    private static readonly Color CursorNormalColor = new Color32(100, 200, 100, 255);
    private static readonly Color CursorHoverColor = new Color32(155, 255, 175, 255);
    private static readonly Color CursorPressedColor = new Color32(255, 224, 92, 255);
    private static readonly Color CursorMouseNormalColor = new Color32(110, 180, 240, 255);
    private static readonly Color CursorMouseHoverColor = new Color32(170, 215, 255, 255);
    private static readonly Color CursorMousePressedColor = new Color32(255, 180, 220, 255);
    private GameObject? _cursor;
    private RectTransform? _cursorRectTransform;
    private Canvas? _cursorCanvas;
    private RawImage? _cursorImage;
    private bool _cursorOverInteractive;
    private float _lastCursorClickTime = -100f;
    private bool _hasProjectionReferenceOverride;
    private Quaternion _projectionReferenceRotation = Quaternion.identity;
    private bool _hasProjectionReferencePosition;
    private Vector3 _projectionReferencePosition;

    private Mouse? _realMouse;
    private bool _mapWasMaximized;
    private bool _mapMouseHasMoved;
    private int _lastMapHotkeyFrame = -1;
    private bool _mapMfdSelectCaptured;
    private static readonly AccessTools.FieldRef<GameplayUI, Button> SelectAircraftButton =
        AccessTools.FieldRefAccess<GameplayUI, Button>("selectAircraftButton");
    private static readonly AccessTools.FieldRef<AircraftSelectionMenu, Button> FlyButton =
        AccessTools.FieldRefAccess<AircraftSelectionMenu, Button>("flyButton");
    private bool _isOffscreen;
    private Canvas? _activeCanvas;
    private bool _hasActiveCanvas;
    private Ray _lastProbeRay;
    private Vector3 _lastCursorTargetPos;
    private string _lastCanvasName = "";
    
    // Paired-diagnostic snapshots for VirtualMouse feed-vs-consume debugging
    private int _feedFrame;
    private Vector2 _feedScreenPoint;
    private Vector3 _feedCameraPos;
    private Quaternion _feedCameraRot;
    private float _feedProjM00, _feedProjM11, _feedProjM02, _feedProjM12;
    private Vector3 _feedCursorWorldPos;

    // Controller input mode
    private bool _controllerModeActive;
    private bool _triggerIsPressed;
    private bool _triggerWasPressed;
    private Vector3 _controllerOrigin;
    private Quaternion _controllerRotation;

    // Throttled diagnostic logging
    private float _lastDiagLogTime = -100f;
    private const float DiagLogInterval = 1f;
    private static int _diagFrameCounter;

    // Runtime input mode override — set by CheckModeToggleRequests() in response
    // to a mouse left-click (→ Mouse) or controller trigger press (→ Controller).
    // When _runtimeMode == Auto the config-driven default is used.
    public enum RuntimeInputMode { Auto, Mouse, Controller }
    private RuntimeInputMode _runtimeMode = RuntimeInputMode.Auto;

    // Angular dead-zone for controller ray — suppresses cursor movement when the
    // ray direction changes by less than this threshold, killing idle shimmer.
    private const float ControllerDeadZoneDegrees = 0.3f;
    private Vector3 _lastControllerRayLocalDir;
    private bool _hasLastControllerRay;

    // Direct pointer event state
    private static readonly PropertyInfo? ScrollWheelDeltaPerTickProperty =
        typeof(InputSystem).GetProperty("scrollWheelDeltaPerTick", BindingFlags.Static | BindingFlags.NonPublic);
    private PointerEventData? _pointerEventData;
    private BaseEventData? _selectedEventData;
    private EventSystem? _selectedEventDataOwner;

    private static float GetScrollWheelDeltaPerTick()
    {
        if (ScrollWheelDeltaPerTickProperty?.GetValue(null) is float delta && delta > 0f)
            return delta;
        return 1f;
    }
    private GameObject? _hovered;
    private global::MapIcon? _hoveredMapIcon;
    private int _lastMapIconClickFrame = -1;
    private float _lastMapHoverCheck;
    private const float MapHoverInterval = 0.1f;
    private GameObject? _pointerPress;
    private GameObject? _pointerDrag;
    private bool _dragging;
    private Vector2 _lastDragPosition;
    private bool _wasLeftDown;
    private readonly List<RaycastResult> _raycastResults = new();
    private readonly List<GraphicRaycaster> _raycasterBuffer = new();

    // Standard UI input module references — kept disabled so desktop input modules never
    // double-process clicks alongside the VR cursor (including on the VR ControlMapper canvas).
    private StandaloneInputModule? _standaloneInputModule;
    private UnityEngine.InputSystem.UI.InputSystemUIInputModule? _inputSystemUIInputModule;

    public Camera? UiCamera
    {
        get
        {
            return APIBus.CockpitHudCamera;
        }
    }
    
    
    public Vector2 GetScreenPoint()
    {
        var camera = UiCamera;
        if (_cursor == null || camera == null)
        {
            _isOffscreen = true;
            return Vector2.zero;
        }

        Vector3 screenPoint = camera.WorldToScreenPoint(
            _cursor.transform.position);

        if (screenPoint.z <= 0f)
        {
            _isOffscreen = true;
            return Vector2.zero;
        }

        _isOffscreen = false;
        return new Vector2(
            Mathf.Clamp(screenPoint.x, 0f, camera.pixelWidth),
            Mathf.Clamp(screenPoint.y, 0f, camera.pixelHeight));
    }

    public bool IsControllerModeActive => _controllerModeActive;

    public RuntimeInputMode RuntimeMode => _runtimeMode;

    public void SetRuntimeMode(RuntimeInputMode mode)
    {
        _runtimeMode = mode;
    }

    public void SetProjectionReference(Vector3 referencePosition, Quaternion referenceRotation)
    {
        _projectionReferencePosition = referencePosition;
        _hasProjectionReferencePosition = true;
        _projectionReferenceRotation = referenceRotation;
        _hasProjectionReferenceOverride = true;
    }

    public void SetProjectionReferenceRotation(Quaternion referenceRotation)
    {
        _hasProjectionReferencePosition = false;
        _projectionReferenceRotation = referenceRotation;
        _hasProjectionReferenceOverride = true;
    }

    public void ClearProjectionReferenceRotation()
    {
        _hasProjectionReferenceOverride = false;
        _hasProjectionReferencePosition = false;
    }

    // Routes a synthetic click to whatever the cursor is over, by reusing the
    // proven left-click selection path (closest-icon lookup that ignores
    // iconImage.raycastTarget). The EventSystem pointer pipeline approach
    // doesn't work here because the game's MapIcon raycastTarget state doesn't
    // match its visibility for hover-based icons in the map view.
    public void SimulateLeftClick()
    {
        ForwardMapClickIfNeeded();
    }


    private void Start()
    {
        _texture = CreateCursorTexture();
        if (NOVRPlugin.LogSource != null)
            NOVRPlugin.LogSource.LogMessage($"[VrUiCursor] Start id={_instanceId}");
    }

    private void Update()
    {
        SendUpdateToSelectedObject();

        if (_mapMfdSelectCaptured && GameManager.playerInput is { } input &&
            !input.GetButton("Select") && !input.GetButtonUp("Select"))
            _mapMfdSelectCaptured = false;

        if (!Application.isFocused)
        {
            if (_cursor != null && _cursor.activeSelf)
                _cursor.SetActive(false);
            ClearMapHover();
            ClearPointerHover();
            return;
        }

        if (_realMouse == null)
        {
            _realMouse = Mouse.current ?? throw new System.InvalidOperationException(
                $"[{nameof(VrUiCursor)}] Unity InputSystem could not find an active hardware Mouse device during initialization.");
        }

        bool mapMaximized = global::DynamicMap.mapMaximized;
        if (!mapMaximized || !_mapWasMaximized)
        {
            // Rearm on every map opening. Ignore any delta from the opening frame.
            _mapMouseHasMoved = false;
        }
        else if (IsRealCursorVisible() && _realMouse.delta.ReadValue().sqrMagnitude > 0f)
        {
            _mapMouseHasMoved = true;
        }
        _mapWasMaximized = mapMaximized;

        if (Time.frameCount < 120 || Time.frameCount % 120 == 0)
            if (_standaloneInputModule == null || _inputSystemUIInputModule == null)
                DisableStandardUIModule();

        UpdateStandardUIModuleState();
        if (_texture == null) return;

        CheckModeToggleRequests();

        // Determine input mode
        string modeSetting = ModConfiguration.Instance.CursorInputMode.Value;
        bool controllerAvailable = VrControllerInput.TryGetDominantHand(
            out _controllerOrigin, out _controllerRotation, out _triggerIsPressed);

        bool useController;
        if (_runtimeMode == RuntimeInputMode.Controller)
        {
            useController = true;
        }
        else if (_runtimeMode == RuntimeInputMode.Mouse)
        {
            useController = false;
        }
        else
        {
            useController = modeSetting == "Controller" ||
                            (modeSetting == "Auto" && controllerAvailable);
        }

        // Throttled diagnostic — show current mode + pose state once per second.
        // Gated behind VerboseDiagnostics to avoid string allocations during normal play.
        if (ModConfiguration.Instance != null && ModConfiguration.Instance.VerboseDiagnostics.Value)
        {
            float diagNow = Time.unscaledTime;
            if (diagNow - _lastDiagLogTime > DiagLogInterval)
            {
                _lastDiagLogTime = diagNow;
                string branch = (useController && controllerAvailable) ? "CONTROLLER" : "MOUSE";
                string cursorPosStr = (_cursor != null) ? _cursor.transform.position.ToString() : "<null>";
                string cursorActiveStr = (_cursor != null) ? _cursor.activeSelf.ToString() : "<null>";
                string msg = $"[VrUiCursor] mode='{modeSetting}' runtime={_runtimeMode} ctrlAvail={controllerAvailable} branch={branch} ctrlPos={_controllerOrigin} cursorPos={cursorPosStr} cursorActive={cursorActiveStr} trigger={_triggerIsPressed} _hasActiveCanvas={_hasActiveCanvas}";
                if (NOVRPlugin.LogSource != null) NOVRPlugin.LogSource.LogMessage(msg);
                else Debug.Log(msg);
            }
        }

        if (useController && controllerAvailable)
        {
            _controllerModeActive = true;
            _triggerWasPressed = _triggerIsPressed && !_triggerWasPressed;

            // Use trigger was-pressed tracking for animation
            bool triggerDownThisFrame = VrControllerInput.GetTriggerWasPressedThisFrame(
                XRNode.RightHand) || VrControllerInput.GetTriggerWasPressedThisFrame(
                XRNode.LeftHand);

            UpdateCursorAnglesFromController();

            Vector2 screenPoint = GetScreenPoint();
            if (!_isOffscreen)
            {
                _feedFrame = Time.frameCount;
                _feedScreenPoint = screenPoint;
                _feedCursorWorldPos = _cursor != null ? _cursor.transform.position : Vector3.zero;
                var snapCam = UiCamera;
                if (snapCam != null)
                {
                    _feedCameraPos = snapCam.transform.position;
                    _feedCameraRot = snapCam.transform.rotation;
                    var p = snapCam.projectionMatrix;
                    _feedProjM00 = p.m00; _feedProjM11 = p.m11;
                    _feedProjM02 = p.m02; _feedProjM12 = p.m12;
                }

                FirePointerEvents(screenPoint, _triggerIsPressed, Vector2.zero);
                UpdateMapHover();
            }
            else
            {
                ClearMapHover();
                ClearPointerHover();
            }

            UpdateCursorAnimation(triggerDownThisFrame, _triggerIsPressed);

            if (triggerDownThisFrame)
            {
                ForwardMapClickIfNeeded();
            }

            _triggerWasPressed = _triggerIsPressed;
        }
        else
        {
            _controllerModeActive = false;
            if (!IsRealCursorVisible())
            {
                if (_cursor != null)
                    _cursor.SetActive(false);
                ClearMapHover();
                ClearPointerHover();
                return;
            }

            bool followsHead = ModConfiguration.Instance.MouseCursorFollowsHead.Value;
            bool useMapGaze = !followsHead && mapMaximized && !_mapMouseHasMoved;
            UpdateCursorAngles(followsHead, useMapGaze);
            var realMouse = _realMouse;
            if (realMouse == null) return;

            Vector2 screenPoint = GetScreenPoint();
            if (!_isOffscreen)
            {
                _feedFrame = Time.frameCount;
                _feedScreenPoint = screenPoint;
                _feedCursorWorldPos = _cursor != null ? _cursor.transform.position : Vector3.zero;
                var snapCam = UiCamera;
                if (snapCam != null)
                {
                    _feedCameraPos = snapCam.transform.position;
                    _feedCameraRot = snapCam.transform.rotation;
                    var p = snapCam.projectionMatrix;
                    _feedProjM00 = p.m00; _feedProjM11 = p.m11;
                    _feedProjM02 = p.m02; _feedProjM12 = p.m12;
                }
                FirePointerEvents(screenPoint, realMouse.leftButton.isPressed, realMouse.scroll.ReadValue());
                UpdateMapHover();
            }
            else
            {
                ClearMapHover();
                ClearPointerHover();
            }

            UpdateCursorAnimation(realMouse.leftButton.wasPressedThisFrame, realMouse.leftButton.isPressed);

            if (realMouse.leftButton.wasPressedThisFrame)
            {
                ForwardMapClickIfNeeded();
            }
        }
    }

    // Standard UI input modules normally dispatch updateSelectedHandler each frame,
    // which is where TMP_InputField / InputField reads keyboard input. Because NOVR
    // disables those modules in VR, forward updateSelectedHandler directly unless a
    // standard module is currently enabled (e.g. while ControlMapper is open).
    private void SendUpdateToSelectedObject()
    {
        if ((_standaloneInputModule != null && _standaloneInputModule.enabled) ||
            (_inputSystemUIInputModule != null && _inputSystemUIInputModule.enabled))
            return;

        var eventSystem = EventSystem.current;
        if (eventSystem == null) return;

        var selected = eventSystem.currentSelectedGameObject;
        if (selected == null) return;

        if (_selectedEventData == null || !ReferenceEquals(_selectedEventDataOwner, eventSystem))
        {
            _selectedEventData = new BaseEventData(eventSystem);
            _selectedEventDataOwner = eventSystem;
        }

        _selectedEventData.Reset();
        ExecuteEvents.Execute(selected, _selectedEventData, ExecuteEvents.updateSelectedHandler);
    }

    private void CheckModeToggleRequests()
    {
        if (_realMouse != null && _realMouse.leftButton.wasPressedThisFrame
            && _runtimeMode != RuntimeInputMode.Mouse)
        {
            _runtimeMode = RuntimeInputMode.Mouse;
            return;
        }

        // Only physical-controller input may switch into controller mode:
        // trigger presses gated on the capacitive touch sensor, plus face
        // buttons/stick clicks. Virtual Desktop's hand-tracking controller
        // emulation (air pinch = trigger) can produce none of these, so bare
        // hands can no longer steal the cursor from mouse mode.
        bool controllerSwitchPressedThisFrame =
            VrControllerInput.GetModeSwitchTriggerWasPressedThisFrame(XRNode.RightHand) ||
            VrControllerInput.GetModeSwitchTriggerWasPressedThisFrame(XRNode.LeftHand) ||
            VrControllerInput.GetModeSwitchButtonWasPressedThisFrame(XRNode.RightHand) ||
            VrControllerInput.GetModeSwitchButtonWasPressedThisFrame(XRNode.LeftHand);
        if (controllerSwitchPressedThisFrame && _runtimeMode != RuntimeInputMode.Controller)
        {
            _runtimeMode = RuntimeInputMode.Controller;
            return;
        }

        // Grip squeeze hands cursor control back to the mouse.
        bool gripPressedThisFrame =
            VrControllerInput.GetGripWasPressedThisFrame(XRNode.RightHand) ||
            VrControllerInput.GetGripWasPressedThisFrame(XRNode.LeftHand);
        if (gripPressedThisFrame && _runtimeMode != RuntimeInputMode.Mouse)
        {
            _runtimeMode = RuntimeInputMode.Mouse;
        }
    }

    private void FirePointerEvents(Vector2 screenPoint, bool isLeftDown, Vector2 scroll)
    {
        var es = EventSystem.current;
        if (es == null) return;

        if (_activeCanvas == null || !_hasActiveCanvas)
        {
            ClearPointerHover();
            return;
        }

        if (_hovered != null && !_hovered.activeInHierarchy)
            ClearPointerHover();

        var ped = _pointerEventData;
        if (ped == null)
        {
            ped = new PointerEventData(es);
            _pointerEventData = ped;
        }

        ped.position = screenPoint;
        ped.delta = Vector2.zero;
        ped.button = PointerEventData.InputButton.Left;

        RaycastPointer(_activeCanvas, ped);

        // Get the event root (the ancestor that has Selectable or IPointerClickHandler)
        GameObject? current = null;
        if (_raycastResults.Count > 0)
        {
            current = GetEventRoot(_raycastResults[0].gameObject);
            ped.pointerCurrentRaycast = _raycastResults[0];
        }

        // Hover enter / exit — use hierarchy-walking version
        if (current != _hovered)
        {
            // Exit old hierarchy
            if (_hovered != null)
            {
                ExecuteEvents.ExecuteHierarchy(_hovered, ped, ExecuteEvents.pointerExitHandler);
            }
            _hovered = current;
            // Enter new hierarchy
            if (current != null)
            {
                ExecuteEvents.ExecuteHierarchy(current, ped, ExecuteEvents.pointerEnterHandler);
            }
        }

        // Dispatch pointer move from the raw hit graphic so IPointerMoveHandler tooltips
        // (e.g. ShowHoverText on ConvoyPurchaseOption, AircraftInventoryMenu, warheadsHoverText)
        // position immediately on enter and track the VR cursor.
        if (_raycastResults.Count > 0)
        {
            ExecuteEvents.ExecuteHierarchy(_raycastResults[0].gameObject, ped, ExecuteEvents.pointerMoveHandler);
        }

        _cursorOverInteractive = false;
        if (current != null)
        {
            var selectable = current.GetComponent<Selectable>();
            if (selectable != null)
                _cursorOverInteractive = true;
        }

        // Mouse wheel scrolling for long lists (bindings, settings). Normalize by InputSystem's
        // scrollWheelDeltaPerTick (1 under Unity 6 UniformAcrossAllPlatforms, 120 under legacy
        // Windows NonUniform) so UI ScrollRect handlers always receive ~1 per notch. Dispatch from
        // the raw raycast hit so hovering margins inside a TMP_Dropdown list scrolls its ScrollRect.
        if (scroll != Vector2.zero)
        {
            var scrollTarget = _raycastResults.Count > 0 ? _raycastResults[0].gameObject : current;
            if (scrollTarget != null)
            {
                ped.scrollDelta = scroll / GetScrollWheelDeltaPerTick();
                ExecuteEvents.ExecuteHierarchy(scrollTarget, ped, ExecuteEvents.scrollHandler);
                ped.scrollDelta = Vector2.zero;
            }
        }

        // Click & drag handling
        if (isLeftDown)
        {
            if (!_wasLeftDown)
            {
                _pointerPress = current;
                ped.pressPosition = screenPoint;
                ped.pointerPress = current;
                // Sliders and scrollbars convert pointer position through pointerPressRaycast's
                // camera. Left unset, they treat our world-space canvas as a screen overlay and
                // clamp to maximum on every click.
                ped.pointerPressRaycast = _raycastResults.Count > 0 ? _raycastResults[0] : default;
                ped.rawPointerPress = _raycastResults.Count > 0 ? _raycastResults[0].gameObject : null;
                ped.clickTime = Time.unscaledTime;
                ped.clickCount = 1;
                if (current != null)
                {
                    ExecuteEvents.ExecuteHierarchy(current, ped, ExecuteEvents.pointerDownHandler);
                    BeginPotentialDrag(current, ped, screenPoint);
                }
            }
            else if (_pointerDrag != null)
            {
                if (screenPoint != _lastDragPosition)
                {
                    if (!_dragging)
                    {
                        _dragging = true;
                        ped.dragging = true;
                        ExecuteEvents.Execute(_pointerDrag, ped, ExecuteEvents.beginDragHandler);
                    }
                    ExecuteEvents.Execute(_pointerDrag, ped, ExecuteEvents.dragHandler);
                    _lastDragPosition = screenPoint;
                }
            }
            else if (_pointerPress != null && _pointerPress == current)
            {
                ExecuteEvents.ExecuteHierarchy(_pointerPress, ped, ExecuteEvents.dragHandler);
            }
        }
        else if (_wasLeftDown)
        {
            if (_pointerDrag != null && _dragging)
            {
                ExecuteEvents.Execute(_pointerDrag, ped, ExecuteEvents.endDragHandler);
            }
            _pointerDrag = null;
            _dragging = false;
            ped.pointerDrag = null;
            ped.dragging = false;

            if (_pointerPress != null)
            {
                ExecuteEvents.ExecuteHierarchy(_pointerPress, ped, ExecuteEvents.pointerUpHandler);
                if (_pointerPress == current)
                {
                    ExecuteEvents.ExecuteHierarchy(_pointerPress, ped, ExecuteEvents.pointerClickHandler);
                    ped.clickCount++;
                }
                else
                {
                    ExecuteEvents.ExecuteHierarchy(_pointerPress, ped, ExecuteEvents.initializePotentialDrag);
                }
            }
            _pointerPress = null;
        }

        _wasLeftDown = isLeftDown;
    }

    private void RaycastPointer(Canvas canvas, PointerEventData ped)
    {
        // Raycast every active raycaster under the root canvas, highest sortingOrder first:
        // runtime-spawned nested canvases (e.g. TMP_Dropdown lists at order 30000) carry their
        // own GraphicRaycaster that the parent canvas's raycaster cannot see.
        _raycastResults.Clear();
        _raycasterBuffer.Clear();
        canvas.rootCanvas.GetComponentsInChildren(false, _raycasterBuffer);
        _raycasterBuffer.Sort(static (a, b) =>
        {
            var canvasA = a.GetComponent<Canvas>();
            var canvasB = b.GetComponent<Canvas>();
            var orderA = canvasA != null ? canvasA.sortingOrder : 0;
            var orderB = canvasB != null ? canvasB.sortingOrder : 0;
            return orderB.CompareTo(orderA);
        });
        for (var i = 0; i < _raycasterBuffer.Count; i++)
        {
            var raycaster = _raycasterBuffer[i];
            if (raycaster == null || !raycaster.isActiveAndEnabled) continue;

            raycaster.Raycast(ped, _raycastResults);
            if (_raycastResults.Count > 0)
                break;
        }
    }

    internal bool IsMapGazeActive =>
        Application.isFocused && isActiveAndEnabled && _texture != null && UiCamera != null &&
        global::DynamicMap.mapMaximized && !_controllerModeActive &&
        !ModConfiguration.Instance.MouseCursorFollowsHead.Value &&
        !_mapMouseHasMoved && IsRealCursorVisible() &&
        (!_mapWasMaximized || _realMouse == null || _realMouse.delta.ReadValue().sqrMagnitude == 0f);

    internal bool TryClickMapButton(bool fromSelect)
    {
        if (!global::DynamicMap.mapMaximized || !Application.isFocused || !isActiveAndEnabled ||
            _controllerModeActive || !IsRealCursorVisible()) return false;
        var gazeActive = IsMapGazeActive;
        if (fromSelect && !gazeActive) return false;
        if (_lastMapHotkeyFrame == Time.frameCount)
        {
            _mapMfdSelectCaptured |= fromSelect;
            return true;
        }

        // MapControls can run before the cursor's Update. Probe using the current pose.
        UpdateCursorAngles(ModConfiguration.Instance.MouseCursorFollowsHead.Value, gazeActive);
        Vector2 screenPoint = GetScreenPoint();
        if (_isOffscreen || !IsActive || !_hasActiveCanvas || _activeCanvas == null) return false;
        return ClickMapButton(_activeCanvas, screenPoint, gazeActive, fromSelect);
    }

    internal bool ClickMapButton(Canvas canvas, Vector2 screenPoint, bool gazeActive, bool fromSelect)
    {
        var eventSystem = EventSystem.current;
        if (eventSystem == null) return false;

        var press = new PointerEventData(eventSystem)
        {
            position = screenPoint,
            pressPosition = screenPoint,
            button = PointerEventData.InputButton.Left,
            clickCount = 1,
            clickTime = Time.unscaledTime,
            eligibleForClick = true,
        };
        RaycastPointer(canvas, press);
        if (_raycastResults.Count == 0) return false;
        var hit = _raycastResults[0];
        var clickTarget = ExecuteEvents.GetEventHandler<IPointerClickHandler>(hit.gameObject);
        if (clickTarget == null ||
            (!(gazeActive && clickTarget.GetComponentInParent<global::VirtualMFD>() != null) &&
             (fromSelect || !IsMapSpawnButton(clickTarget))))
            return false;
        if (clickTarget.TryGetComponent<Selectable>(out var selectable) &&
            (!selectable.isActiveAndEnabled || !selectable.IsInteractable()))
            return false;

        _lastMapHotkeyFrame = Time.frameCount;
        _mapMfdSelectCaptured |= fromSelect;

        // If the same physical button is also left click, let the normal pointer release click once.
        if (_realMouse?.leftButton.wasPressedThisFrame == true) return true;

        press.pointerCurrentRaycast = press.pointerPressRaycast = hit;
        press.pointerPress = clickTarget;
        press.rawPointerPress = hit.gameObject;
        ExecuteEvents.ExecuteHierarchy(clickTarget, press, ExecuteEvents.pointerDownHandler);
        ExecuteEvents.ExecuteHierarchy(clickTarget, press, ExecuteEvents.pointerUpHandler);
        ExecuteEvents.Execute(clickTarget, press, ExecuteEvents.pointerClickHandler);
        return true;
    }

    private static bool IsMapSpawnButton(GameObject target)
    {
        var gameplay = SceneSingleton<GameplayUI>.i;
        if (!target.TryGetComponent<Button>(out var button)) return false;
        if (gameplay != null && button == SelectAircraftButton(gameplay)) return true;

        var selector = target.GetComponentInParent<AircraftSelectionMenu>();
        return selector != null && button == FlyButton(selector);
    }

    internal bool ConsumeMapMfdSelectRelease()
    {
        if (!_mapMfdSelectCaptured || GameManager.playerInput?.GetButtonUp("Select") != true)
            return false;
        _mapMfdSelectCaptured = false;
        return true;
    }

    // Takes over dragging for controls that opt out of the drag threshold (sliders, scrollbars).
    private void ClearPointerHover()
    {
        if (_hovered == null) return;
        var previous = _hovered;
        _hovered = null;
        _cursorOverInteractive = false;

        var ped = _pointerEventData;
        if (ped != null)
            ExecuteEvents.ExecuteHierarchy(previous, ped, ExecuteEvents.pointerExitHandler);
    }

    private void BeginPotentialDrag(GameObject pressed, PointerEventData ped, Vector2 screenPoint)
    {
        _pointerDrag = null;
        _dragging = false;
        _lastDragPosition = screenPoint;

        var dragHandler = ExecuteEvents.GetEventHandler<IDragHandler>(pressed);
        if (dragHandler == null) return;

        ped.useDragThreshold = true;
        ped.pointerDrag = dragHandler;
        ExecuteEvents.Execute(dragHandler, ped, ExecuteEvents.initializePotentialDrag);
        if (ped.useDragThreshold)
        {
            ped.pointerDrag = null;
            return;
        }

        _pointerDrag = dragHandler;
    }

    private static GameObject? GetEventRoot(GameObject? obj)
    {
        if (obj == null) return null;
        // Walk up to find the first ancestor with Selectable or IPointerClickHandler
        // so Scrollbar / Slider children inside a TMP_Dropdown list don't climb out
        // to the parent TMP_Dropdown.
        Transform t = obj.transform;
        while (t != null)
        {
            if (t.GetComponent<IPointerClickHandler>() != null || t.GetComponent<Selectable>() != null)
                return t.gameObject;
            t = t.parent;
        }
        return obj;
    }

    private bool DisableStandardUIModule()
    {
        bool foundAny = false;
        bool verbose = ModConfiguration.Instance != null && ModConfiguration.Instance.VerboseDiagnostics.Value;

        if (_standaloneInputModule == null)
        {
            _standaloneInputModule = FindObjectOfType<StandaloneInputModule>();
            if (_standaloneInputModule != null)
            {
                if (verbose && NOVRPlugin.LogSource != null)
                    NOVRPlugin.LogSource.LogMessage($"[VrUiCursor] Disabling StandaloneInputModule (enabled={_standaloneInputModule.enabled}) on {_standaloneInputModule.gameObject.name}");
                _standaloneInputModule.enabled = false;
                foundAny = true;
            }
        }
        else if (_standaloneInputModule.enabled)
        {
            _standaloneInputModule.enabled = false;
            foundAny = true;
        }

        if (_inputSystemUIInputModule == null)
        {
            _inputSystemUIInputModule = FindObjectOfType<UnityEngine.InputSystem.UI.InputSystemUIInputModule>();
            if (_inputSystemUIInputModule != null)
            {
                if (verbose && NOVRPlugin.LogSource != null)
                    NOVRPlugin.LogSource.LogMessage($"[VrUiCursor] Disabling InputSystemUIInputModule (enabled={_inputSystemUIInputModule.enabled}) on {_inputSystemUIInputModule.gameObject.name}");
                _inputSystemUIInputModule.enabled = false;
                foundAny = true;
            }
        }
        else if (_inputSystemUIInputModule.enabled)
        {
            _inputSystemUIInputModule.enabled = false;
            foundAny = true;
        }

        return foundAny;
    }

    private void UpdateStandardUIModuleState()
    {
        if (_standaloneInputModule != null && _standaloneInputModule.enabled)
            _standaloneInputModule.enabled = false;
        if (_inputSystemUIInputModule != null && _inputSystemUIInputModule.enabled)
            _inputSystemUIInputModule.enabled = false;
    }

    private void UpdateCursorAngles(bool followsHead, bool useMapGaze)
    {
        var camera = UiCamera;
        if (camera == null) return;

        EnsureCursorCanvas(camera);

        if (_cursor == null || _cursorRectTransform == null)
            return;

        if (!_cursor.activeSelf)
            _cursor.SetActive(true);

        var mouse = _realMouse;
        if (mouse == null) return;

        Vector3 probeOrigin;
        Vector3 worldDir;
        if (useMapGaze)
        {
            // Use the centre of the headset view, not the last desktop mouse position.
            probeOrigin = camera.transform.position;
            worldDir = camera.transform.forward;
        }
        else
        {
            var mousePos = mouse.position.ReadValue();
            probeOrigin = GetProbeOrigin(camera, followsHead);
            Quaternion referenceRotation = GetProjectionReferenceRotation(followsHead);
            float cursorPitch = Mathf.Lerp(-45f, 45f, Mathf.Clamp01(mousePos.y / Screen.height));
            float cursorYaw = Mathf.Lerp(-65f, 65f, Mathf.Clamp01(mousePos.x / Screen.width));
            Vector3 localDir = Quaternion.Euler(-cursorPitch, cursorYaw, 0f) * Vector3.forward;
            worldDir = referenceRotation * localDir;
        }

        Ray probeRay = new Ray(probeOrigin, worldDir);
        _lastProbeRay = probeRay;

        // Find the first canvas plane the ray intersects (no rect clamping)
        if (VrCanvasHitTester.RaycastCanvasPlanes(probeRay, out var hit))
        {
            _activeCanvas = hit.Canvas;
            _hasActiveCanvas = true;
            _lastCanvasName = hit.Canvas.name;
            _lastCursorTargetPos = hit.WorldPoint;
            VrCanvasHitTester.LastActiveCanvas = hit.Canvas;

            _cursor.transform.position = hit.WorldPoint;
            var rt = hit.Canvas.GetComponent<RectTransform>();
            _cursor.transform.rotation = Quaternion.LookRotation(rt.forward, rt.up);
        }
        else
        {
            _hasActiveCanvas = false;
            _activeCanvas = null;
            VrCanvasHitTester.LastActiveCanvas = null;
            _lastCanvasName = "(none)";
            _cursor.SetActive(false);
        }
    }

    private void UpdateCursorAnglesFromController()
    {
        var camera = UiCamera;
        if (camera == null) return;

        EnsureCursorCanvas(camera);
        if (_cursor == null || _cursorRectTransform == null)
            return;

        if (!_cursor.activeSelf)
        {
            _cursor.SetActive(true);
            _hasLastControllerRay = false;
        }

        Vector3 localDir = _controllerRotation * Vector3.forward;
        Ray probeRay = new Ray(_controllerOrigin, localDir);
        _lastProbeRay = probeRay;

        if (VrCanvasHitTester.RaycastCanvasPlanes(probeRay, out var hit))
        {
            // Angular dead-zone: suppress cursor update when the ray direction
            // hasn't moved enough, preventing idle jitter from shifting the cursor.
            if (_hasLastControllerRay)
            {
                float angleDeg = Vector3.Angle(_lastControllerRayLocalDir, localDir);
                if (angleDeg < ControllerDeadZoneDegrees)
                {
                    // Keep previous cursor position and canvas, but still update
                    // the probe ray for the laser visual.
                    _lastControllerRayLocalDir = localDir;
                    // return; // DISABLED: dead-zone + OneEuro filter kept deltas < 0.3 deg/frame, pinning cursor
                }
            }

            _hasLastControllerRay = true;
            _lastControllerRayLocalDir = localDir;

            _activeCanvas = hit.Canvas;
            _hasActiveCanvas = true;
            _lastCanvasName = hit.Canvas.name;
            _lastCursorTargetPos = hit.WorldPoint;
            VrCanvasHitTester.LastActiveCanvas = hit.Canvas;

            _cursor.transform.position = hit.WorldPoint;
            var rt = hit.Canvas.GetComponent<RectTransform>();
            _cursor.transform.rotation = Quaternion.LookRotation(rt.forward, rt.up);
        }
        else
        {
            _hasActiveCanvas = false;
            _activeCanvas = null;
            VrCanvasHitTester.LastActiveCanvas = null;
            _lastCanvasName = "(none)";
            _cursor.SetActive(false);
            _hasLastControllerRay = false;
        }
    }

    private Quaternion GetProjectionReferenceRotation(bool followsHead)
    {
        if (_hasProjectionReferenceOverride)
        {
            return _projectionReferenceRotation;
        }

        if (followsHead)
        {
            var camera = UiCamera;
            return camera != null ? camera.transform.rotation : Quaternion.identity;
        }

        // Seat-relative, as before the cursor rework: the UI cameras are tracked children
        // of this space, so its rotation stays fixed while the headset turns.
        return transform.parent != null ? transform.parent.rotation : Quaternion.identity;
    }

    private Vector3 GetProbeOrigin(Camera camera, bool followsHead)
    {
        if (!followsHead)
        {
            if (_hasProjectionReferenceOverride && _hasProjectionReferencePosition)
            {
                return _projectionReferencePosition;
            }

            return transform.parent != null ? transform.parent.position : Vector3.zero;
        }

        if (_hasProjectionReferenceOverride && APIBus.CockpitHudReference != null)
        {
            return APIBus.CockpitHudReference.transform.position;
        }

        return camera.transform.position;
    }
    
    private void EnsureCursorCanvas(Camera uiCaptureCamera)
    {
        if (_cursor != null)
        {
            if (_cursorImage != null)
            {
                _cursorImage.texture = _texture;
            }
            return;
        }

        _cursor = new GameObject("VrUiCursorCanvas");
        _cursor.transform.localScale = Vector3.one * CursorCanvasScale;
        _cursorCanvas = _cursor.AddComponent<Canvas>();
        _cursorCanvas.renderMode = RenderMode.WorldSpace;
        _cursorCanvas.planeDistance = Mathf.Max(uiCaptureCamera.nearClipPlane + 0.01f, 0.11f);
        _cursorCanvas.overrideSorting = true;
        _cursorCanvas.sortingOrder = short.MaxValue;
        _cursorCanvas.pixelPerfect = true;

        _cursorRectTransform = _cursor.GetComponent<RectTransform>();
        _cursorRectTransform.sizeDelta = new Vector2(CursorTextureSize, CursorTextureSize);
        _cursorImage = _cursor.AddComponent<RawImage>();
        _cursorImage.raycastTarget = false;
        _cursorImage.texture = _texture;
        _cursorImage.color = CursorNormalColor;
        LayerHelper.SetLayerRecursive(_cursor.transform, LayerHelper.GetVrUiLayer());
    }

    
    private void UpdateCursorAnimation(bool wasPressed, bool isPressed)
    {
        if (_cursor == null || _cursorImage == null) return;

        if (wasPressed)
        {
            _lastCursorClickTime = Time.unscaledTime;
        }

        var idlePulse = Mathf.Sin(Time.unscaledTime * CursorIdlePulseSpeed) * CursorIdlePulseScale;
        var clickProgress = Mathf.Clamp01((Time.unscaledTime - _lastCursorClickTime) / CursorClickPulseDuration);
        var clickPulse = clickProgress < 1f
            ? Mathf.Sin((1f - clickProgress) * Mathf.PI) * CursorClickPulseScale
            : 0f;

        var targetVisualScale = 1f + idlePulse + clickPulse;
        if (_cursorOverInteractive)
        {
            targetVisualScale *= CursorHoverScale;
        }
        if (isPressed)
        {
            targetVisualScale *= CursorPressedScale;
        }

        var targetScale = Vector3.one * (CursorCanvasScale * targetVisualScale);
        _cursor.transform.localScale = Vector3.Lerp(_cursor.transform.localScale, targetScale, Time.unscaledDeltaTime * CursorAnimationLerpSpeed);

        var targetColor = CursorNormalColor;
        if (_cursorOverInteractive)
        {
            targetColor = CursorHoverColor;
        }
        if (isPressed)
        {
            targetColor = CursorPressedColor;
        }
        if (_runtimeMode == RuntimeInputMode.Mouse)
        {
            if (isPressed)
                targetColor = CursorMousePressedColor;
            else if (_cursorOverInteractive)
                targetColor = CursorMouseHoverColor;
            else
                targetColor = CursorMouseNormalColor;
        }

        _cursorImage.color = Color.Lerp(_cursorImage.color, targetColor, Time.unscaledDeltaTime * CursorAnimationLerpSpeed);
    }


    private static bool IsRealCursorVisible() => Cursor.visible && Cursor.lockState != CursorLockMode.Locked;

    private static Texture2D CreateCursorTexture()
    {
        var texture = new Texture2D(CursorTextureSize, CursorTextureSize, TextureFormat.RGBA32, false)
        {
            filterMode = FilterMode.Bilinear,
            wrapMode = TextureWrapMode.Clamp
        };

        var colors = new Color32[CursorTextureSize * CursorTextureSize];
        var center = new Vector2((CursorTextureSize - 1) * 0.5f, (CursorTextureSize - 1) * 0.5f);
        var innerRadius = CursorRingRadius - CursorRingThickness * 0.5f;
        var outerRadius = CursorRingRadius + CursorRingThickness * 0.5f;
        var transparent = new Color32(0, 0, 0, 0);

        for (var y = 0; y < CursorTextureSize; y++)
        {
            for (var x = 0; x < CursorTextureSize; x++)
            {
                var distanceFromCenter = Vector2.Distance(new Vector2(x, y), center);
                var isRing = distanceFromCenter >= innerRadius && distanceFromCenter <= outerRadius;
                colors[y * CursorTextureSize + x] = isRing ? Color.white : transparent;
            }
        }

        texture.SetPixels32(colors);
        texture.Apply();
        return texture;
    }

    public void ForwardMapClickIfNeeded()
    {
        // Select and left click can share a physical button. Take one icon per press.
        if (_lastMapIconClickFrame == Time.frameCount) return;
        if (FindMapUnderCursor(out var pick, out _) == null || pick == null) return;

        _lastMapIconClickFrame = Time.frameCount;
        pick.ClickIcon(global::MapIcon.ClickSource.Mouse);

        // The press already clicked an icon. Drop the pending pointer click so that
        // releasing the button cannot click a second icon.
        if (_pointerPress != null && _pointerPress.GetComponentInParent<global::MapIcon>() != null)
            _pointerPress = null;
    }

    // MapIcon implements IPointerEnterHandler/IPointerExitHandler and drives
    // DynamicMap's tooltip from them, but those never fire reliably for the VR
    // cursor because icon raycastTarget state doesn't track map-view visibility.
    // Drive DisplayTooltip/HideTooltip directly off the icon lookup used by clicks
    // (sampled at 10Hz; MapToolTip refreshes itself at 0.2s anyway). When a click
    // would take nothing, show the nearest icon so selected units keep their tooltip.
    private void UpdateMapHover()
    {
        if (Time.unscaledTime < _lastMapHoverCheck + MapHoverInterval) return;
        _lastMapHoverCheck = Time.unscaledTime;

        var dynamicMap = FindMapUnderCursor(out var pick, out var nearest);
        var closest = pick != null ? pick : nearest;
        if (dynamicMap == null)
        {
            ClearMapHover();
            return;
        }

        if (ReferenceEquals(closest, _hoveredMapIcon)) return;
        _hoveredMapIcon = closest;

        if (closest != null)
            dynamicMap.DisplayTooltip(closest);
        else
            dynamicMap.HideTooltip();
    }

    private void ClearMapHover()
    {
        if (ReferenceEquals(_hoveredMapIcon, null)) return;
        _hoveredMapIcon = null;

        var dynamicMap = SceneSingleton<global::DynamicMap>.i;
        if (dynamicMap != null)
            dynamicMap.HideTooltip();
    }

    // Returns the active DynamicMap when the cursor is on the maximized map canvas, plus two
    // visible MapIcons inside the map viewport: the one a click should take (see MapIconPicking)
    // and the nearest one of any kind. Icons count within MapClickMaxRadius, or when the cursor
    // is on them. Both are null when nothing qualifies or the cursor is outside the viewport. A
    // non-null map with null icons means "on the map canvas, over no icon" so UpdateMapHover
    // hides any stale tooltip.
    private global::DynamicMap? FindMapUnderCursor(out global::MapIcon? pick, out global::MapIcon? nearest)
    {
        pick = null;
        nearest = null;
        if (_activeCanvas == null || !_hasActiveCanvas) return null;

        var dynamicMap = SceneSingleton<global::DynamicMap>.i;
        if (dynamicMap == null || !global::DynamicMap.mapMaximized) return null;

        var mapRootCanvas = dynamicMap.maximizedMapCanvas != null
            ? dynamicMap.maximizedMapCanvas.rootCanvas
            : dynamicMap.GetComponentInParent<Canvas>()?.rootCanvas;
        if (mapRootCanvas == null || _activeCanvas.rootCanvas != mapRootCanvas) return null;

        var mapImage = dynamicMap.mapImage;
        if (mapImage == null) return dynamicMap;
        var mapImageRect = mapImage.GetComponent<RectTransform>();
        if (mapImageRect == null) return dynamicMap;

        var rectSize = mapImageRect.rect.size;
        if (rectSize.x < 1f || rectSize.y < 1f) return dynamicMap;

        var camera = APIBus.CockpitHudCamera;
        if (camera == null) return dynamicMap;

        var mapViewport = dynamicMap.mapBackground != null ? dynamicMap.mapBackground.rectTransform : null;
        var cursorScreenPoint = GetScreenPoint();
        if (mapViewport != null && !RectTransformUtility.RectangleContainsScreenPoint(mapViewport, cursorScreenPoint, camera))
            return dynamicMap;

        if (!RectTransformUtility.ScreenPointToLocalPointInRectangle(
                mapImageRect, cursorScreenPoint, camera, out var cursorLocal))
        {
            return dynamicMap;
        }

        var cursorNorm = new Vector2(cursorLocal.x / rectSize.x, cursorLocal.y / rectSize.y);
        float maxRadius = ModConfiguration.Instance != null
            ? ModConfiguration.Instance.MapClickMaxRadius.Value
            : 0.05f;
        float maxRadiusSqr = maxRadius * maxRadius;

        var icons = Object.FindObjectsByType<global::MapIcon>(FindObjectsSortMode.None);
        var combat = SceneSingleton<global::CombatHUD>.i;
        var ownAircraft = combat != null ? combat.aircraft : null;
        bool choosingAirbase = ownAircraft == null || ownAircraft.disabled;
        bool allowSelected = UnityEngine.Input.GetKey(KeyCode.LeftShift);
        var filter = SceneSingleton<global::TargetListSelector>.i;
        int pickRank = MapIconPicking.NotPickable;
        float pickSqr = float.MaxValue;
        float nearestSqr = float.MaxValue;

        foreach (var icon in icons)
        {
            if (icon == null || !icon.gameObject.activeInHierarchy) continue;
            if (icon.iconImage != null && !icon.iconImage.enabled) continue;

            var iconScreenPoint = camera.WorldToScreenPoint(icon.transform.position);
            if (iconScreenPoint.z <= 0f) continue;
            if (mapViewport != null && !RectTransformUtility.RectangleContainsScreenPoint(mapViewport, (Vector2)iconScreenPoint, camera))
                continue;

            if (!RectTransformUtility.ScreenPointToLocalPointInRectangle(
                    mapImageRect, iconScreenPoint, camera, out var iconLocal))
            {
                continue;
            }

            var iconNorm = new Vector2(iconLocal.x / rectSize.x, iconLocal.y / rectSize.y);
            float sqr = (iconNorm - cursorNorm).sqrMagnitude;

            bool underCursor = icon.iconImage != null && RectTransformUtility.RectangleContainsScreenPoint(
                icon.iconImage.rectTransform, cursorScreenPoint, camera);
            if (!underCursor && sqr > maxRadiusSqr) continue;

            if (sqr < nearestSqr)
            {
                nearestSqr = sqr;
                nearest = icon;
            }

            bool isSelected = false;
            if (icon is global::UnitMapIcon unitIcon)
            {
                var unit = unitIcon.unit;
                if (unit == null || unit == ownAircraft) continue;
                if (filter != null && filter.CheckExclusions(unit)) continue;
                isSelected = dynamicMap.selectedIcons != null && dynamicMap.selectedIcons.Contains(icon);
            }

            int rank = MapIconPicking.Rank(icon is global::AirbaseMapIcon, isSelected, underCursor, choosingAirbase, allowSelected);
            if (!MapIconPicking.IsBetter(rank, sqr, pickRank, pickSqr)) continue;
            pickRank = rank;
            pickSqr = sqr;
            pick = icon;
        }

        return dynamicMap;
    }
}

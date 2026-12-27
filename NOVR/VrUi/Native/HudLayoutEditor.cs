using System;
using NOVR.VrUi.SpecialBehavior;
using UnityEngine;
using UnityEngine.UI;

namespace NOVR.VrUi.Native;

// The pause menu owns input throughout. This panel is a sibling canvas so the
// normal mouse/controller hit tester works even while the leaderboard is hidden.
internal sealed class HudLayoutEditor : MonoBehaviour
{
    private static readonly string[] Names = { "Minimap", "Airspeed", "AoA / Mach / G", "Altitude",
        "Climb rate", "Throttle", "Fuel", "Gear", "Weapons", "Countermeasures", "Capacitor", "Bearing tape", "Artificial horizon", "Primary pitch ladder", "Secondary pitch ladder", "Target selector",
        "VTOL nozzle", "Wing tilt", "Wing sweep", "Reverse thrust", "Auxiliary thrust", "Rotor RPM", "Autopilot", "Auto turret", "Target camera" };
    private static readonly Color Normal = new(.22f, .28f, .31f);
    private static readonly Color Selected = new(.07f, .42f, .31f);
    private static HudLayoutEditor? _open;
    private Canvas _canvas = null!;
    private Canvas _handle = null!;
    private Canvas _menu = null!;
    private CanvasGroup _mask = null!;
    private bool _ownsMask, _wasInteractable, _wasBlocking;
    private float _wasAlpha;
    private InstrumentLayout _original = null!;
    private Text _status = null!;
    private string? _lastState;
    private bool _lastCustom;
    private Font _font = null!;
    private RectTransform _page = null!;
    private int _index;
    private enum Picker { None, InstrumentList, Mount, Pose }
    private Picker _picker;
    private Vector3 _panelOrigin;
    private Vector2 _panelAngles = new(32, 0);
    private HudEndpoint Endpoint => _head ? Item.Moving : Item.air;
    private static readonly string[] MountNames = { "Aircraft", "Hybrid", "HMD", "Eyes" };
    private static readonly string[] MountHints = {
        "Stays fixed to the aircraft when you look around.",
        "Follows your head past the outward threshold and returns near the nose.",
        "Follows your headset at every angle.",
        "Raw gaze with fixation depth when available. Falls back to HMD."
    };
    private bool _head = true, _motion, _resetPending;
    private Instrument Id => (Instrument)_index;
    private InstrumentSettings Item => HudLayouts.Active.items[_index];
    private Attachment Mode => Item.custom ? Item.mode : HudLayouts.HeadOnly(Id) ? Attachment.Hmd :
        HudLayouts.Hybrid[_index] ? Attachment.Hybrid : Attachment.Aircraft;

    internal static void Open(Canvas menu)
    {
        if (_open != null || menu == null || CameraStateManager.cameraMode != CameraMode.cockpit) return;
        var go = new GameObject("NOVR HUD editor", typeof(RectTransform), typeof(Canvas), typeof(GraphicRaycaster));
        _open = go.AddComponent<HudLayoutEditor>();
        try { _open.Begin(menu); }
        catch (Exception e)
        {
            Debug.LogException(e);
            Close(false);
        }
    }

    private void Begin(Canvas menu)
    {
        _original = HudLayouts.Active;
        HudLayouts.Active = InstrumentLayout.Read(_original.Save());
        HudLayouts.Active.items[(int)Instrument.HeadPitch].visible = ModConfiguration.Instance.ShowHmdPitchLadder.Value;
        _menu = menu;
        _font = Resources.GetBuiltinResource<Font>("Arial.ttf");
        _canvas = GetComponent<Canvas>();
        _canvas.worldCamera = APIBus.CockpitHudCamera;
        _panelOrigin = APIBus.CockpitHudCamera.transform.position;
        _canvas.renderMode = RenderMode.WorldSpace;
        _canvas.sortingOrder = 6000;
        ((RectTransform)transform).sizeDelta = new Vector2(600, 820);
        transform.localScale = Vector3.one * .0012f;
        gameObject.layer = (int)LayerHelper.GetVrUiLayer();
        gameObject.AddComponent<Image>().color = new Color(.025f,.05f,.065f,.97f);
        VrCanvasHitTester.Register(_canvas);
        var grip = new GameObject("HUD position handle", typeof(RectTransform), typeof(Canvas), typeof(GraphicRaycaster));
        grip.layer = (int)LayerHelper.GetVrUiLayer();
        _handle = grip.GetComponent<Canvas>();
        _handle.renderMode = RenderMode.WorldSpace;
        _handle.worldCamera = _canvas.worldCamera;
        _handle.sortingOrder = 5999;
        ((RectTransform)grip.transform).sizeDelta = new Vector2(76, 76);
        grip.transform.localScale = Vector3.one * .001f;
        var hit = grip.AddComponent<Image>();
        hit.color = new Color(1, .82f, .23f, .14f);
        void Edge(float x, float y, float width, float height)
        {
            var edge = Rect(grip.transform, "Edge", x, y, width, height).gameObject.AddComponent<Image>();
            edge.raycastTarget = false;
            edge.color = new Color(1, .82f, .23f, .9f);
        }
        Edge(0, 37, 76, 2);
        Edge(0, -37, 76, 2);
        Edge(37, 0, 2, 72);
        Edge(-37, 0, 2, 72);
        grip.AddComponent<Button>().targetGraphic = hit;
        grip.AddComponent<HudLayoutDrag>().Editor = this;
        grip.SetActive(false);
        VrCanvasHitTester.Register(_handle);
        // MenuCanvas already has a CanvasGroup in the game. Unity rejects duplicates.
        _mask = menu.GetComponent<CanvasGroup>();
        _ownsMask = _mask == null;
        if (_ownsMask) _mask = menu.gameObject.AddComponent<CanvasGroup>();
        if (_mask == null) throw new InvalidOperationException("Cannot hide pause menu for HUD layout");
        _wasAlpha = _mask.alpha;
        _wasBlocking = _mask.blocksRaycasts;
        _wasInteractable = _mask.interactable;
        _mask.blocksRaycasts = _mask.interactable = false;
        _mask.alpha = 0;
        VrCanvasHitTester.Unregister(menu);
        HudLayouts.Editing = true;
        FlightHud.EnableCanvas(true);
        Rebuild();
        Debug.Log("[NOVR] HUD layout opened");
    }

    internal static void Close(bool save)
    {
        var e = _open;
        if (e == null) return;
        if (save)
        {
            var config = ModConfiguration.Instance;
            var json = HudLayouts.Active.Save();
            InstrumentLayout.Read(json); // Verify before replacing the previous file.
            config.InstrumentLayout.Value = json;
            config.ShowHmdPitchLadder.Value = HudLayouts.Active.items[(int)Instrument.HeadPitch].visible;
            config.Config.Save();
            e._original = HudLayouts.Active;
        }
        e.gameObject.SetActive(false);
        Destroy(e.gameObject);
    }

    private void OnDisable()
    {
        if (_open != this) return;
        _open = null;
        HudLayouts.Editing = false;
        HudLayouts.Preview = null;
        HudLayouts.ForceHead = null;
        if (_original != null) HudLayouts.Active = _original;
        if (_canvas != null) VrCanvasHitTester.Unregister(_canvas);
        if (_handle != null)
        {
            VrCanvasHitTester.Unregister(_handle);
            _handle.gameObject.SetActive(false);
            Destroy(_handle.gameObject);
        }
        if (_mask != null)
        {
            _mask.alpha = _wasAlpha;
            _mask.blocksRaycasts = _wasBlocking;
            _mask.interactable = _wasInteractable;
            if (_ownsMask) Destroy(_mask);
        }
        if (_menu != null)
        {
            VrCanvasHitTester.Register(_menu);
            if (_menu.enabled && CameraStateManager.cameraMode == CameraMode.cockpit) FlightHud.EnableCanvas(false);
        }
    }

    private void LateUpdate()
    {
        if (_menu == null || !_menu.enabled || CameraStateManager.cameraMode != CameraMode.cockpit)
        {
            Close(false);
            return;
        }
        var rotation = Quaternion.Euler(-_panelAngles.y, _panelAngles.x, 0);
        transform.SetPositionAndRotation(_panelOrigin + rotation * Vector3.forward * 1.35f, rotation);
        var showHandle = _picker == Picker.None && !_motion && Item.visible && HudLayouts.ForceHead.HasValue &&
            Time.frameCount - HudLayouts.PreviewFrame <= 1;
        if (showHandle != _handle.gameObject.activeSelf) _handle.gameObject.SetActive(showHandle);
        if (showHandle)
        {
            var ray = HudLayouts.PreviewRay;
            _handle.transform.SetPositionAndRotation(APIBus.CockpitHudCamera.transform.position + ray * 1.1f,
                Quaternion.FromToRotation(Vector3.forward, ray));
        }
        var b = HudLayouts.Blend[_index];
        var state = !Item.visible ? "Hidden" : Mode == Attachment.Eyes && b > 0 ?
            (HudLayouts.GazeAvailable ? "Eyes tracked" : "HMD fallback") :
            b <= 0 ? "Aircraft" : b >= 1 ? "HMD" : "Transition";
        if (state == _lastState && _lastCustom == Item.custom) return;
        _lastState = state;
        _lastCustom = Item.custom;
        _status.text = (showHandle ? "Drag  /  " : Item.custom ? "Custom  /  " : "Default  /  ") + state;
    }

    internal Vector2 PanelAngles
    {
        get => _panelAngles;
        set => _panelAngles = new Vector2(Mathf.Clamp(value.x, -80, 80), Mathf.Clamp(value.y, -55, 55));
    }

    internal void MoveTo(int x, int y)
    {
        Customize();
        var e = Endpoint;
        var anchor = HudLayouts.Anchors[_index] ?? Vector3.zero;
        float z = 1000 + anchor.z;
        int Clamp(float a, int position) => Mathf.Clamp(position,
            HudEndpoint.Offset(a, -70, z), HudEndpoint.Offset(a, 70, z));
        e.x = Clamp(anchor.x, x);
        e.y = Clamp(anchor.y, y);
    }

    internal Vector2 DragStart()
    {
        var e = Endpoint;
        return new Vector2(e.x, e.y);
    }

    internal void RefreshAfterDrag() => Rebuild();

    private void Customize()
    {
        if (Item.custom) return;
        Item.mode = Mode;
        Item.custom = true;
    }

    private void Rebuild()
    {
        if (_page != null)
        {
            _page.gameObject.SetActive(false);
            Destroy(_page.gameObject);
        }
        _page = Rect(transform, "Controls", 0, 0, 600, 820);
        var p = Item;
        var mode = Mode;
        if (HudLayouts.Preview != Id) HudLayouts.PreviewFrame = -1;
        HudLayouts.Preview = Id;
        var grip = Button("HUD LAYOUT    /    Drag", -140, 371, 270, () => { });
        grip.gameObject.AddComponent<HudPanelDrag>().Editor = this;
        _lastState = null;
        _status = TextAt(_page, "", 93, 371, 187, 16);
        Button("Center", 232, 371, 92, () =>
        {
            _panelOrigin = APIBus.CockpitHudCamera.transform.position;
            PanelAngles = Vector2.zero;
        });
        Button("<", -246, 305, 62, () => Select(-1));
        Button(Names[_index] + "    v", 0, 305, 412, () => _picker = _picker == Picker.InstrumentList ? Picker.None : Picker.InstrumentList);
        Button(">", 246, 305, 62, () => Select(1));
        if (_picker == Picker.InstrumentList)
        {
            int slot = 0;
            for (int i = 0; i < Names.Length; i++)
            {
                if (!Available(i)) continue;
                int choice = i;
                Button(Names[i], slot % 2 == 0 ? -140 : 140, 241 - 58 * (slot / 2), 272,
                    () => Select(choice - _index), i == _index);
                slot++;
            }
            Button("Back", 140, -360, 270, () => _picker = Picker.None);
            return;
        }
        Button("Mount type   /   " + MountNames[(int)mode] + "   v", -92, 241, 364,
            () => _picker = _picker == Picker.Mount ? Picker.None : Picker.Mount, _picker == Picker.Mount);
        Button(p.visible ? "Enabled" : "Disabled", 188, 241, 174, () => p.visible = !p.visible, p.visible);
        if (_picker == Picker.Mount)
        {
            var hint = TextAt(_page, MountHints[(int)mode], 0, -113, 520, 19);
            hint.rectTransform.sizeDelta = new Vector2(520, 112);
            for (int i = 0; i < MountNames.Length; i++)
            {
                var choice = (Attachment)i;
                var option = Button(MountNames[i], 0, 177 - 66 * i, 548, () =>
                {
                    Customize();
                    p.mode = choice;
                    EditPose(choice != Attachment.Aircraft);
                }, choice == mode);
                var hover = option.gameObject.AddComponent<HudMountHint>();
                hover.Label = hint;
                hover.Message = MountHints[i];
            }
            Button("Back", 0, -212, 548, () => _picker = Picker.None);
            return;
        }

        if (mode != Attachment.Hybrid) _head = mode != Attachment.Aircraft;
        var pose = !_head ? "Aircraft" : mode == Attachment.Eyes ? "Eyes" : "HMD";
        if (mode == Attachment.Hybrid)
            Button("Editing pose   /   " + pose + "   v", -92, 179, 364,
                () => _picker = _picker == Picker.Pose ? Picker.None : Picker.Pose, !_motion);
        else if (_motion)
            Button("Edit " + pose + " pose", -92, 179, 364, () => EditPose(_head));
        else TextAt(_page, "Editing pose   /   " + pose, -92, 179, 364, 19);
        Button("Global motion", 188, 179, 174, () =>
        {
            _picker = Picker.None;
            _motion = !_motion;
            HudLayouts.ForceHead = _motion ? null : _head;
        }, _motion);
        if (_picker == Picker.Pose)
        {
            Button("Aircraft", -92, 114, 364, () => EditPose(false), !_head);
            Button("HMD", -92, 52, 364, () => EditPose(true), _head);
            return;
        }
        if (_motion) MotionPage();
        else PositionPage();

        Button("Reset item", -140, -224, 270, () =>
        {
            HudLayouts.Active.items[_index] = InstrumentLayout.Defaults(Id);
            Select(0);
        });
        Button(_resetPending ? "Confirm reset" : "Reset all", 140, -224, 270, () =>
        {
            if (_resetPending) { HudLayouts.Active = new(); Select(0); }
            _resetPending = !_resetPending;
        });
        if (_motion) Button("Back to pose", 0, -288, 548, () => EditPose(_head));
        else
        {
            Button("Live preview", -140, -288, 270, () => HudLayouts.ForceHead = null, HudLayouts.ForceHead == null);
            Button("Edit " + pose + " position", 140, -288, 270, () => EditPose(_head), HudLayouts.ForceHead.HasValue);
        }
        Button("Cancel", -140, -360, 270, () => Close(false));
        Button("Save layout", 140, -360, 270, () => Close(true), true);
    }

    private static bool Available(int index) =>
        index < (int)Instrument.Nozzle || HudLayouts.Anchors[index].HasValue;

    private void Select(int delta)
    {
        _index = (_index + delta + Names.Length) % Names.Length;
        while (!Available(_index)) _index = (_index + (delta < 0 ? -1 : 1) + Names.Length) % Names.Length;
        EditPose(Mode != Attachment.Aircraft);
    }

    private void EditPose(bool head)
    {
        _picker = Picker.None;
        _motion = false;
        _head = head;
        HudLayouts.ForceHead = head;
    }

    private void PositionPage()
    {
        var e = Endpoint;
        float depth = _head ? NOVRFlightHudBehavior.Radius : HudLayouts.AirDepth(Id);
        var anchor = HudLayouts.Anchors[_index] ?? Vector3.zero;
        float z = 1000 + anchor.z;
        void Angle(string name, float y, float origin, int current, Action<int> set)
        {
            int halfDegrees = (int)Math.Round(2 * HudEndpoint.Degrees(origin, current, z));
            Row(name, y, halfDegrees, -140, 140,
                v => set(HudEndpoint.Offset(origin, v * .5, z)), "°", halfDegrees: true);
        }
        bool ladder = Id is Instrument.MainPitch or Instrument.HeadPitch;
        bool angleGauge = Id is Instrument.Nozzle or Instrument.WingTilt or Instrument.WingSweep;
        bool extra = ladder || Id == Instrument.Bearing || angleGauge;
        float y = extra ? 123 : 119;
        float Next() { var result = y; y -= extra ? 49 : 57; return result; }
        Angle("Horizontal", Next(), anchor.x, e.x, v => e.x = v);
        Angle("Vertical", Next(), anchor.y, e.y, v => e.y = v);
        if (InstrumentLayout.CanRotate(Id))
            Row("Roll", Next(), e.roll, -180, 180, v => e.roll = v, "°");
        Row(_head && Mode == Attachment.Eyes ? "Fallback depth" : "Depth", Next(), e.depth == 0 ? Mathf.RoundToInt(depth) : e.depth, 2, 1000, v => e.depth = v, " m", true);
        Row("Opacity", Next(), e.opacity, 0, 100, v => e.opacity = v, "%");
        Row(ladder ? "Width" : "Size", Next(), e.size, 25, 250, v => e.size = v, "%");
        if (ladder)
        {
            Row("Height", Next(), e.height, 25, 250, v => e.height = v, "%");
            Row("Render scale", Next(), e.renderScale, 50, 200, v => e.renderScale = v, "%");
        }
        if (angleGauge)
            Button(Item.keepVisible ? "Keep angle visible" : "Use aircraft fade", 0, Next(), 540,
                () => Item.keepVisible = !Item.keepVisible, Item.keepVisible);
        if (Id == Instrument.Bearing)
            Row("Bearing span", Next(), e.span, 30, 150, v => e.span = v, "°");
    }

    private void MotionPage()
    {
        var m = HudLayouts.Active.motion;
        var leave = m.leave < 0 ? Mathf.RoundToInt(PlayerSettings.hmdDockAngle) : m.leave;
        var back = m.back < 0 ? Mathf.RoundToInt(PlayerSettings.HmdUndockAngle(leave)) : Mathf.Min(m.back, leave);
        TextAt(_page, "Hybrid thresholds from the aircraft nose", 0, 120, 548, 19);
        Action<int> showBack = null!;
        var showLeave = Row("HMD threshold", 62, leave, 0, 120, v =>
        {
            m.leave = leave = v;
            if (m.back > v) m.back = v;
            showBack(m.back < 0 ? Mathf.RoundToInt(PlayerSettings.HmdUndockAngle(v)) : m.back);
        }, "°");
        showBack = Row("Return threshold", 5, back, 0, 120, v =>
        {
            m.back = v;
            if (v > leave) showLeave(m.leave = leave = v);
        }, "°");
        Row("Transition", -52, m.milliseconds, 0, 2000, v => m.milliseconds = v, " ms");
        Row("Turn gain", -109, Mathf.RoundToInt(HudLayouts.TurnGain * 100), 50, 200, v => m.gain = v, "%");
        Button("Restore global defaults", 0, -166, 548, () => HudLayouts.Active.motion = new());
    }

    private Action<int> Row(string name, float y, int value, int min, int max, Action<int> set, string suffix, bool log = false, bool halfDegrees = false)
    {
        TextAt(_page, name, -195, y, 170, 19);
        var output = TextAt(_page, value + suffix, 223, y, 110, 19);
        var track = Rect(_page, name, 30, y, 250, 44);
        track.gameObject.AddComponent<Image>().color = new Color(.15f,.21f,.25f);
        var rail = Rect(track, "Travel", 0, 0, 228, 44);
        var thumb = Rect(rail, "Handle", 0, 0, 20, 42);
        var image = thumb.gameObject.AddComponent<Image>();
        image.color = new Color(.55f,1,.81f);
        var slider = track.gameObject.AddComponent<Slider>();
        slider.targetGraphic = image;
        slider.handleRect = thumb;
        string Format(int v) => (halfDegrees ? (v * .5).ToString("0.#") : v.ToString()) + suffix;
        void Display(int v)
        {
            slider.SetValueWithoutNotify(log ? Mathf.Log((float)v / min) / Mathf.Log((float)max / min) : Mathf.InverseLerp(min, max, v));
            output.text = Format(v);
        }
        Display(value);
        slider.onValueChanged.AddListener(t =>
        {
            if (!_motion) Customize();
            int v = Mathf.RoundToInt(log ? min * Mathf.Pow((float)max / min, t) : Mathf.Lerp(min, max, t));
            set(v);
            output.text = Format(v);
        });
        return Display;
    }

    private static RectTransform Rect(Transform parent, string name, float x, float y, float w, float h)
    {
        var r = new GameObject(name, typeof(RectTransform)).GetComponent<RectTransform>();
        r.gameObject.layer = (int)LayerHelper.GetVrUiLayer();
        r.SetParent(parent, false);
        r.anchoredPosition = new Vector2(x, y);
        r.sizeDelta = new Vector2(w, h);
        return r;
    }

    private Text TextAt(Transform parent, string value, float x, float y, float width, int fontSize)
    {
        var text = Rect(parent, value, x, y, width, 52).gameObject.AddComponent<Text>();
        text.text = value;
        text.font = _font;
        text.fontSize = fontSize;
        text.alignment = TextAnchor.MiddleCenter;
        text.raycastTarget = false;
        return text;
    }

    private Button Button(string label, float x, float y, float width, Action action, bool selected = false)
    {
        var r = Rect(_page, label, x, y, width, 50);
        var image = r.gameObject.AddComponent<Image>();
        var button = r.gameObject.AddComponent<Button>();
        button.targetGraphic = image;
        NativeButtonFeedback.Configure(button, selected ? Selected : Normal);
        TextAt(r, label, 0, 0, width, 18);
        button.onClick.AddListener(() =>
        {
            if (label != "Reset all" && label != "Confirm reset") _resetPending = false;
            action();
            if (_open == this) Rebuild();
        });
        return button;
    }
}

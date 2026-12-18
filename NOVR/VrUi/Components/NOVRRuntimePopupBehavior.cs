using UnityEngine;
using UnityEngine.UI;

namespace NOVR.VrUi.SpecialBehavior;

// Displays screen-space overlay runtime popups (error messages, Connect Failed dialog, lobby
// password prompt) as world-space VR screens in front of the player while keeping their layout.
public class NOVRRuntimePopupBehavior : UIRenderedCanvasBehavior
{
    public enum PopupKind
    {
        // Non-modal messages follow the view, raised slightly above the forward flight view.
        Message,
        // Modal dialogs anchor level straight ahead when opened and stay put to be read/clicked.
        Dialog,
    }

    private const int SortingOrderBase = 5500;
    private const float MessageFovDeg = 50f;
    private const float DialogFovDeg = 60f;
    private const float MessagePitchUpDeg = 10f;
    private const float DistanceInFrontOfMenu = 0.5f;
    private const float MinDistance = 1.0f;
    private const float MaxDistance = 2.5f;
    private const float DialogLeadMeters = 0.2f;
    private const float DefaultHeight = 1080f;
    private const float Magnification = 1.6f;

    private PopupKind _kind;
    private Canvas? _canvas;
    private RectTransform? _rectTransform;
    private CanvasScaler? _canvasScaler;
    private int _originalSortingOrder;
    private int _adoptedHierarchyCount = -1;
    private bool _wasShowing;
    private Vector3 _anchorPosition;
    private Quaternion _anchorRotation = Quaternion.identity;

    protected override bool ShouldInitializeCanvas => NOUIManager.I != null;

    public static void Attach(Component popup, PopupKind kind)
    {
        if (popup == null || popup.TryGetComponent<NOVRRuntimePopupBehavior>(out _)) return;
        var behavior = popup.gameObject.AddComponent<NOVRRuntimePopupBehavior>();
        behavior._kind = kind;
        behavior.UpdatePlacement();
    }

    public override void Awake()
    {
        _canvas = GetComponent<Canvas>();
        _rectTransform = transform as RectTransform;
        _canvasScaler = GetComponent<CanvasScaler>();
        if (_canvas != null) _originalSortingOrder = _canvas.sortingOrder;
        base.Awake();
    }

    public override void OnDisable()
    {
        _wasShowing = false;
        base.OnDisable();
    }

    private void LateUpdate() => UpdatePlacement();

    private void UpdatePlacement()
    {
        if (_canvas == null || _rectTransform == null || NOUIManager.I == null) return;
        var hudRef = APIBus.CockpitHudReference;
        var hudCam = APIBus.CockpitHudCamera;
        if (hudRef == null || hudCam == null) return;

        Initialize();
        AdoptDynamicChildren(ref _adoptedHierarchyCount);

        _canvas.worldCamera = hudCam;
        _canvas.sortingOrder = SortingOrderBase + _originalSortingOrder;

        var screenSize = GetVirtualScreenSize();
        _rectTransform.sizeDelta = screenSize;

        var menuDistance = ModConfiguration.Instance?.NativeMenuDistance.Value ?? 3f;
        var distance = Mathf.Clamp(menuDistance - DistanceInFrontOfMenu, MinDistance, MaxDistance)
            - (_kind == PopupKind.Dialog ? DialogLeadMeters : 0f);
        var fovDeg = _kind == PopupKind.Message ? MessageFovDeg : DialogFovDeg;
        var width = 2f * distance * Mathf.Tan(fovDeg * 0.5f * Mathf.Deg2Rad);
        transform.localScale = Vector3.one * (width / screenSize.x);

        var reference = hudRef.transform;
        if (_kind == PopupKind.Message)
        {
            var raised = Quaternion.Euler(-MessagePitchUpDeg, 0f, 0f);
            transform.SetPositionAndRotation(
                reference.TransformPoint(raised * new Vector3(0f, 0f, distance)),
                reference.rotation * raised);
            return;
        }

        var space = reference.parent ?? reference;
        var showing = HasActiveChild();
        if (showing && !_wasShowing) PlaceInFrontOfHead(space, hudCam.transform, distance);
        _wasShowing = showing;
        transform.SetPositionAndRotation(space.TransformPoint(_anchorPosition), space.rotation * _anchorRotation);
    }

    private bool HasActiveChild()
    {
        for (var i = 0; i < transform.childCount; i++)
        {
            if (transform.GetChild(i).gameObject.activeSelf) return true;
        }
        return false;
    }

    private void PlaceInFrontOfHead(Transform space, Transform head, float distance)
    {
        var forward = space.InverseTransformDirection(head.forward);
        forward.y = 0f;
        if (forward.sqrMagnitude < 0.0001f) forward = Vector3.forward;

        _anchorRotation = Quaternion.LookRotation(forward.normalized, Vector3.up);
        _anchorPosition = space.InverseTransformPoint(head.position) + _anchorRotation * new Vector3(0f, 0f, distance);
    }

    private Vector2 GetVirtualScreenSize()
    {
        var height = _canvasScaler != null
            && _canvasScaler.uiScaleMode == CanvasScaler.ScaleMode.ScaleWithScreenSize
            && _canvasScaler.referenceResolution.y > 0f
            ? _canvasScaler.referenceResolution.y
            : DefaultHeight;

        height /= Magnification;
        return new Vector2(height * 16f / 9f, height);
    }
}

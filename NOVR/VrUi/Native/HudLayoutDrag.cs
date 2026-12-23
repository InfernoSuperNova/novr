using NOVR.VrUi.SpecialBehavior;
using UnityEngine;
using UnityEngine.EventSystems;

namespace NOVR.VrUi.Native;

// Work in the selected attachment frame. Dragging never changes stereo depth.
internal sealed class HudLayoutDrag : MonoBehaviour, IInitializePotentialDragHandler, IDragHandler, IEndDragHandler
{
    internal HudLayoutEditor Editor = null!;
    private Vector2 _offset;
    private bool _valid;

    public void OnInitializePotentialDrag(PointerEventData data)
    {
        data.useDragThreshold = false;
        _valid = Project(data, out var start);
        _offset = Editor.DragStart() - start;
    }

    public void OnDrag(PointerEventData data)
    {
        if (!_valid || !Project(data, out var point)) return;
        var position = point + _offset;
        Editor.MoveTo(Mathf.RoundToInt(position.x), Mathf.RoundToInt(position.y));
    }

    public void OnEndDrag(PointerEventData data)
    {
        _valid = false;
        Editor.RefreshAfterDrag();
    }

    private static bool Project(PointerEventData data, out Vector2 point)
    {
        point = default;
        if (!HudLayouts.ForceHead.HasValue || data.pressEventCamera == null) return false;
        var ray = data.pressEventCamera.ScreenPointToRay(data.position);
        var local = Quaternion.Inverse(HudLayouts.PreviewBasis) * ray.direction;
        if (local.z < .1f) return false;
        point = new Vector2(local.x, local.y) * (1000 / local.z);
        return true;
    }
}

internal sealed class HudPanelDrag : MonoBehaviour, IInitializePotentialDragHandler, IDragHandler
{
    internal HudLayoutEditor Editor = null!;
    private Vector2 _start, _panel;
    private bool _valid;

    public void OnInitializePotentialDrag(PointerEventData data)
    {
        data.useDragThreshold = false;
        _valid = Direction(data, out _start);
        _panel = Editor.PanelAngles;
    }

    public void OnDrag(PointerEventData data)
    {
        if (!_valid || !Direction(data, out var current)) return;
        Editor.PanelAngles = _panel + new Vector2(Mathf.DeltaAngle(_start.x, current.x), current.y - _start.y);
    }

    private static bool Direction(PointerEventData data, out Vector2 point)
    {
        point = default;
        if (data.pressEventCamera == null) return false;
        var d = data.pressEventCamera.ScreenPointToRay(data.position).direction;
        point = new Vector2(Mathf.Atan2(d.x, d.z), Mathf.Asin(Mathf.Clamp(d.y, -1, 1))) * Mathf.Rad2Deg;
        return true;
    }
}

internal sealed class HudMountHint : MonoBehaviour, IPointerEnterHandler
{
    internal UnityEngine.UI.Text Label = null!;
    internal string Message = "";
    public void OnPointerEnter(PointerEventData data) => Label.text = Message;
}

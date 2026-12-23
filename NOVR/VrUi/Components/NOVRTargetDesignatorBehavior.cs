using NOVR.Patches.HUD;
using NuclearOption.UIStyleSystem;
using UnityEngine;
using UnityEngine.UI;
using NOVR.VrUi.HarmonyPatches;

namespace NOVR.VrUi.SpecialBehavior;

[DefaultExecutionOrder(350)]
public class NOVRTargetDesignatorBehavior : UIRenderedCanvasBehavior
{
    private Image _image = null!;
    private VisorImageDepth _depth = null!;
    private readonly VisorPose _pose = new();
    private ContactSelectionDot? _dot;
    private NoVrHudBehavior? _hud;
    private float _alpha = 1;

    public override void Awake()
    {
        base.Awake();
        _image = GetComponent<Image>();
        _depth = gameObject.AddComponent<VisorImageDepth>();
    }

    private void LateUpdate()
    {
        var eye = APIBus.CockpitHudCamera.transform;
        AlignToAim(eye);
        if (_image != null && _image.enabled)
        {
            var tint = _image.color;
            // Keep the active cue readable when it overlaps the aircraft reference.
            tint.a = Mathf.Max(tint.a, .55f);
            _image.color = tint;
        }
        UpdateSelectionDot(_alpha <= 0 ? null : HUDUnitMarkerPatch.FindPointedContact(SceneSingleton<CombatHUD>.i, transform.position));
    }

    // Both the diamond and the input hook sample the same amplified aim for this frame.
    internal void AlignToAim(Transform eye)
    {
        var rotation = _pose.Sample(eye.rotation, HudLayouts.TurnGain,
            Time.frameCount, Time.unscaledDeltaTime);
        float depth = NOVRFlightHudBehavior.Radius, size = 1;
        _alpha = 1;
        if (_hud == null) _hud = GetComponentInParent<FlightHud>()?.GetComponentInChildren<NoVrHudBehavior>(true);
        if (_hud != null)
        {
            var pose = _hud.Placement.Get(Instrument.Selector, false, Vector3.zero, rotation);
            rotation = pose.basis * pose.Facing(Vector3.forward * 1000 + pose.offset);
            depth = pose.radius;
            size = pose.scale;
            _alpha = pose.alpha;
        }
        // The game measures selection on a fixed sphere. Move only the rendered mesh in depth.
        var direction = rotation * Vector3.forward;
        transform.SetPositionAndRotation(eye.position + direction * VrHudProjectionHelper.HudDistance, rotation);
        _depth.SetDepth(depth, direction, size, _alpha);
    }

    private void UpdateSelectionDot(HUDUnitMarker? candidate)
    {
        if (candidate == null)
        {
            if (_dot != null) _dot.enabled = false;
            return;
        }

        if (_dot == null)
        {
            var root = new GameObject("NOVR Contact Selection Dot", typeof(RectTransform), typeof(ContactSelectionDot));
            _dot = root.GetComponent<ContactSelectionDot>();
            _dot.raycastTarget = false;
            _dot.rectTransform.anchorMin = _dot.rectTransform.anchorMax = new Vector2(.5f, 0f);
        }

        var icon = candidate.image.rectTransform;
        var rect = _dot.rectTransform;
        if (rect.parent != icon)
        {
            rect.SetParent(icon, false);
            _dot.gameObject.layer = icon.gameObject.layer;
        }
        var iconSize = Mathf.Min(icon.rect.width, icon.rect.height);
        rect.sizeDelta = Vector2.one * (iconSize * .09f);
        rect.anchoredPosition = Vector2.down * (iconSize * .18f);
        var tint = ThemeManager.Active.ColorTheme.HudUnitSelected;
        tint.a *= _alpha;
        _dot.color = tint;
        _dot.enabled = true;
    }

    public override void OnDisable()
    {
        if (_dot != null) _dot.enabled = false;
        base.OnDisable();
    }

    private void OnDestroy()
    {
        if (_dot != null) Destroy(_dot.gameObject);
    }
}

internal sealed class ContactSelectionDot : MaskableGraphic
{
    protected override void OnPopulateMesh(VertexHelper mesh)
    {
        const int sides = 12;
        mesh.Clear();
        var radius = rectTransform.rect.width * .5f;
        mesh.AddVert(Vector3.zero, color, Vector2.zero);
        for (var i = 0; i < sides; i++)
        {
            var angle = i * (2f * Mathf.PI / sides);
            mesh.AddVert(new Vector3(Mathf.Cos(angle), Mathf.Sin(angle)) * radius, color, Vector2.zero);
            mesh.AddTriangle(0, (i + 1) % sides + 1, i + 1);
        }
    }
}

public sealed class VisorImageDepth : BaseMeshEffect
{
    private float _distance = VrHudProjectionHelper.HudDistance;

    private Vector3 _offset;
    private float _size = 1, _alpha = 1;

    internal void SetDepth(float distance, Vector3 forward, float size, float alpha)
    {
        var offset = transform.InverseTransformVector(forward * (distance - VrHudProjectionHelper.HudDistance));
        if (_distance == distance && _offset == offset && _size == size && _alpha == alpha) return;
        _size = size;
        _alpha = alpha;
        _distance = distance;
        _offset = offset;
        graphic.SetVerticesDirty();
    }

    public override void ModifyMesh(VertexHelper mesh)
    {
        if (!IsActive()) return;
        const float radius = VrHudProjectionHelper.HudDistance;
        var vertex = UIVertex.simpleVert;
        for (var i = 0; i < mesh.currentVertCount; i++)
        {
            mesh.PopulateUIVertex(ref vertex, i);
            vertex.position = vertex.position * (_size * _distance / radius) + _offset;
            vertex.color.a = (byte)Mathf.RoundToInt(vertex.color.a * _alpha);
            mesh.SetUIVertex(vertex, i);
        }
    }
}

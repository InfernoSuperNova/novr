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
        _depth.SetDepth(NOVRFlightHudBehavior.Radius, transform.forward);
        if (_image != null && _image.enabled)
        {
            var tint = _image.color;
            // Keep the active cue readable when it overlaps the aircraft reference.
            tint.a = Mathf.Max(tint.a, .55f);
            _image.color = tint;
        }
        UpdateSelectionDot(HUDUnitMarkerPatch.FindPointedContact(SceneSingleton<CombatHUD>.i, transform.position));
    }

    // Both the diamond and the input hook sample the same amplified aim for this frame.
    internal void AlignToAim(Transform eye)
    {
        var rotation = _pose.Sample(eye.rotation, ModConfiguration.Instance.TargetDesignatorOvershoot.Value,
            Time.frameCount, Time.unscaledDeltaTime);
        transform.SetPositionAndRotation(eye.position + rotation * Vector3.forward * VrHudProjectionHelper.HudDistance, rotation);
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
        _dot.color = ThemeManager.Active.ColorTheme.HudUnitSelected;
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

    internal void SetDepth(float distance, Vector3 forward)
    {
        var offset = transform.InverseTransformVector(forward * (distance - VrHudProjectionHelper.HudDistance));
        if (_distance == distance && _offset == offset) return;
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
            vertex.position = vertex.position * (_distance / radius) + _offset;
            mesh.SetUIVertex(vertex, i);
        }
    }
}

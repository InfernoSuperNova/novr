using NOVR.VrUi.HarmonyPatches;
using NOVR.Patches.HUD;
using UnityEngine;
using UnityEngine.UI;

namespace NOVR.VrUi.SpecialBehavior;

// Show a docking window onto the game's 360-degree compass atlas.
// Its first texel represents south. The split at the texture seam is explicit
// so this also works with clamp sampling and never changes the shared texture.
[DefaultExecutionOrder(450)]
public sealed class BearingLadder : MonoBehaviour
{
    private RawImage _source = null!;
    private Transform? _point, _visor;
    private BearingTape? _tape;
    private NoVrHudBehavior _hud = null!;
    private Image _nose = null!, _gaze = null!, _edge = null!;
    private Material? _material;
    private bool _wasVisible, _pointVisible;

    private void Start()
    {
        _source = GetComponent<RawImage>();
        var flight = GetComponentInParent<FlightHud>();
        if (flight == null || _source.texture == null) return;
        var visor = flight.transform.Find("HMDCenter");
        var w = transform.parent.Find("waterline")?.GetComponent<Image>();
        var diamond = flight.transform.Find("targetDesignator")?.GetComponent<Image>();
        _point = transform.Find("compassPoint");
        if (visor == null || w == null || diamond == null || _point == null || !_point.TryGetComponent<Image>(out var index)) return;

        _hud = GetComponentInParent<NoVrHudBehavior>();
        if (_hud == null) return;
        _visor = visor;
        _wasVisible = _source.enabled;
        _pointVisible = _point.gameObject.activeSelf;
        var go = new GameObject("NOVR Bearing Tape", typeof(RectTransform), typeof(BearingTape));
        go.layer = gameObject.layer;
        go.transform.SetParent(transform, false);
        _tape = go.GetComponent<BearingTape>();
        _tape.rectTransform.sizeDelta = new Vector2(BearingTape.Width, 80);
        _tape.raycastTarget = false;
        _material = PhysicalHudAssets.CopyQuad(PhysicalHudAssets.Core?.Find("CompassAnchor/CompassTape"));
        _tape.texture = _material?.GetTexture("_BaseMap") ?? _source.texture;
        _tape.material = _material ?? _source.material;
        _nose = Marker("Aircraft heading", w.sprite, 56, 28);
        _gaze = Marker("View bearing", diamond.sprite, 18, 18);
        _edge = Marker("Off tape", index.sprite, 12, 12);
        OnEnable();
    }

    private Image Marker(string name, Sprite sprite, float width, float height)
    {
        var marker = new GameObject(name, typeof(RectTransform), typeof(Image)).GetComponent<Image>();
        marker.gameObject.layer = gameObject.layer;
        marker.transform.SetParent(_tape!.transform, false);
        marker.rectTransform.sizeDelta = new Vector2(width, height);
        marker.raycastTarget = false;
        marker.sprite = sprite;
        return marker;
    }

    private void LateUpdate()
    {
        if (_tape == null || _visor == null) return;
        var eye = APIBus.CockpitHudCamera.transform;
        var view = APIBus.MainCamera;
        if (view == null) return;
        var forward = view.transform.rotation * (Quaternion.Inverse(eye.rotation) * _visor.forward);
        var valid = forward.x * forward.x + forward.z * forward.z > 3e-6f;
        if (_tape.gameObject.activeSelf != valid) _tape.gameObject.SetActive(valid);
        if (!valid) return;

        var deployment = BootHandlerPatch.InstrumentDeployment(_tape.transform);
        VisorPose.Place(_tape.transform, eye.position, _hud.DockRotation, new Vector3(0, 440 * deployment),
            _hud.DockRadius, Vector3.one * Mathf.Lerp(.55f, 1f, deployment));
        var yaw = Mathf.Atan2(forward.x, forward.z) * Mathf.Rad2Deg;
        var heading = 360 * (_source.uvRect.center.x - .5f);
        var separation = Mathf.DeltaAngle(heading, yaw);
        var shift = separation * _hud.DockBlend;
        _tape.SetBearing(heading + shift);
        _tape.color = _nose.color = _gaze.color = _edge.color = _source.color;
        if (_material != null && _material.GetColor("_BaseColor") != _source.color)
            _material.SetColor("_BaseColor", _source.color);

        const float units = BearingTape.Width / 70;
        var nose = -shift;
        var gaze = separation - shift;
        var x = Mathf.Clamp(nose, -32, 32) * units;
        _gaze.enabled = Mathf.Abs(gaze) <= 34;
        _gaze.transform.localPosition = new Vector3(gaze * units, -49);
        _nose.transform.localPosition = new Vector3(x, Mathf.Abs(separation * units) < 36 ? -72 : -49);
        _edge.enabled = Mathf.Abs(nose) > 32;
        _edge.transform.localPosition = new Vector3(x + Mathf.Sign(nose) * 32, -49);
        // The stock triangle points up. Clockwise points to increasing bearings.
        _edge.transform.localRotation = Quaternion.AngleAxis(-90 * Mathf.Sign(nose), Vector3.forward);
    }

    private void OnDestroy()
    {
        if (_material != null) Destroy(_material);
        if (_tape != null) Destroy(_tape.gameObject);
    }

    private void OnDisable()
    {
        if (_tape == null) return;
        _tape.gameObject.SetActive(false);
        if (_source != null) _source.enabled = _wasVisible;
        if (_point != null) _point.gameObject.SetActive(_pointVisible);
    }

    private void OnEnable()
    {
        if (_tape == null) return;
        _source.enabled = false;
        if (_point != null) _point.gameObject.SetActive(false);
    }
}

public sealed class BearingTape : RawImage
{
    internal const float Width = 600;
    private float _start;

    internal void SetBearing(float yaw)
    {
        var start = HudLayoutMath.BearingTextureStart(yaw);
        if (Mathf.Approximately(start, _start)) return;
        _start = start;
        SetVerticesDirty();
    }

    protected override void OnPopulateMesh(VertexHelper mesh)
    {
        mesh.Clear();
        const float span = 70f / 360;
        var split = Mathf.Min(1, (1 - _start) / span);
        Quad(0, split, _start, _start + split * span);
        if (split < 1) Quad(split, 1, 0, (1 - split) * span);

        void Quad(float left, float right, float u, float v)
        {
            var i = mesh.currentVertCount;
            var x = (left - .5f) * Width;
            var y = (right - .5f) * Width;
            mesh.AddVert(new Vector3(x, -40), color, new Vector2(u, 0));
            mesh.AddVert(new Vector3(x, 40), color, new Vector2(u, 1));
            mesh.AddVert(new Vector3(y, 40), color, new Vector2(v, 1));
            mesh.AddVert(new Vector3(y, -40), color, new Vector2(v, 0));
            mesh.AddTriangle(i, i+1, i+2);
            mesh.AddTriangle(i, i+2, i+3);
        }
    }
}

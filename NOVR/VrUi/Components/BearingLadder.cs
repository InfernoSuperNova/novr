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
        var pose = _hud.Placement.Get(Instrument.Bearing, true, new Vector3(0, 440), _visor.rotation);
        _hud.Placement.Opacity(_tape.transform, pose.alpha);
        var scale = pose.scale * Mathf.Lerp(.55f, 1f, deployment);
        var offset = pose.offset * deployment;
        VisorPose.Place(_tape.transform, eye.position, pose.basis, offset,
            pose.radius, Vector3.one * scale, pose: pose);
        // Account for the actual displaced center, including bank and vertical offset.
        var direction = view.transform.rotation * (Quaternion.Inverse(eye.rotation) *
            (_tape.transform.position - eye.position).normalized);
        var heading = 360 * (_source.uvRect.center.x - .5f);
        var center = direction.x * direction.x + direction.z * direction.z > 3e-6f
            ? Mathf.Atan2(direction.x, direction.z) * Mathf.Rad2Deg : heading;
        var yaw = Mathf.Atan2(forward.x, forward.z) * Mathf.Rad2Deg;
        var arc = new BearingArc((Vector3.forward * 1000 + offset).magnitude / scale, pose.span, center);
        _tape.SetArc(arc);
        _tape.color = _nose.color = _gaze.color = _edge.color = _source.color;
        if (_material != null && _material.GetColor("_BaseColor") != _source.color)
            _material.SetColor("_BaseColor", _source.color);

        var nose = Mathf.DeltaAngle(center, heading) * arc.Units;
        var gaze = Mathf.DeltaAngle(center, yaw) * arc.Units;
        const float limit = BearingArc.Width / 2 - 28;
        var x = Mathf.Clamp(nose, -limit, limit);
        _gaze.enabled = Mathf.Abs(gaze) <= BearingArc.Width / 2 - 9;
        PlaceMarker(_gaze, Mathf.Clamp(gaze, -300, 300), -49, 0);
        PlaceMarker(_nose, x, _gaze.enabled && Mathf.Abs(x - gaze) < 36 ? -72 : -49, 0);
        _edge.enabled = Mathf.Abs(nose) > limit;
        PlaceMarker(_edge, x + Mathf.Sign(nose) * 32, -49, -90 * Mathf.Sign(nose));

        void PlaceMarker(Image marker, float along, float y, float roll)
        {
            marker.transform.SetLocalPositionAndRotation(arc.Point(along, y),
                Quaternion.Euler(0, along / arc.Radius * Mathf.Rad2Deg, roll));
        }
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
    internal const float Width = BearingArc.Width;
    private BearingArc _arc = new(1000, 70, 0);

    internal void SetArc(BearingArc arc)
    {
        if (arc.Start == _arc.Start && arc.Radius == _arc.Radius && arc.Span == _arc.Span) return;
        _arc = arc;
        SetVerticesDirty();
    }

    protected override void OnPopulateMesh(VertexHelper mesh)
    {
        mesh.Clear();
        float split = _arc.Split, span = _arc.Span / 360;
        Strip(0, split, _arc.Start, Mathf.Min(1, _arc.Start + split * span));
        if (split < 1) Strip(split, 1, 0, (1 - split) * span);

        void Strip(float left, float right, float u, float v)
        {
            int count = Mathf.CeilToInt((right - left) * 32);
            for (int n = 0; n < count; n++)
            {
                float a = (float)n / count, b = (float)(n + 1) / count;
                Quad(Mathf.Lerp(left, right, a), Mathf.Lerp(left, right, b),
                    Mathf.Lerp(u, v, a), Mathf.Lerp(u, v, b));
            }
        }

        void Quad(float left, float right, float u, float v)
        {
            var i = mesh.currentVertCount;
            var x = (left - .5f) * Width;
            var y = (right - .5f) * Width;
            mesh.AddVert(_arc.Point(x, -40), color, new Vector2(u, 0));
            mesh.AddVert(_arc.Point(x, 40), color, new Vector2(u, 1));
            mesh.AddVert(_arc.Point(y, 40), color, new Vector2(v, 1));
            mesh.AddVert(_arc.Point(y, -40), color, new Vector2(v, 0));
            mesh.AddTriangle(i, i+1, i+2);
            mesh.AddTriangle(i, i+2, i+3);
        }
    }
}

using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace NOVR.VrUi.SpecialBehavior;

[DefaultExecutionOrder(500)]
public sealed class PitchCompassBehavior : MonoBehaviour
{
    private static readonly FieldInfo PitchField = AccessTools.Field(typeof(FlightHud), "pitchCompass");
    private static readonly FieldInfo CockpitField = AccessTools.Field(typeof(FlightHud), "cockpitTransform");
    private FlightHud _flight = null!;
    private RawImage? _source;
    private RectTransform? _root;
    private Material? _lineMaterial;
    private Material? _textMaterial;
    private PitchLadderGraphic? _lines;
    private NOVRFlightHudBehavior _hud = null!;
    private bool _originalEnabled;

    private void Awake()
    {
        _flight = GetComponent<FlightHud>();
        _hud = GetComponent<NOVRFlightHudBehavior>();
    }

    private void LateUpdate()
    {
        if (_flight == null) return;
        var cockpit = CockpitField.GetValue(_flight) as Transform;
        if (cockpit == null || _flight.CurrentAircraft == null)
        {
            SetVisible(false);
            return;
        }
        if (_root == null && !CreateDisplay()) return;
        var parentScale = transform.lossyScale;
        var visible = _source != null && _source.gameObject.activeInHierarchy &&
                      Mathf.Abs(parentScale.x) > .0001f && Mathf.Abs(parentScale.y) > .0001f &&
                      Mathf.Abs(parentScale.z) > .0001f;
        SetVisible(visible);
        if (!visible) return;

        var eye = APIBus.CockpitHudCamera.transform;
        _root!.SetPositionAndRotation(eye.position, Quaternion.identity);
        // The ladder geometry is already in metres. Cancel the legacy
        // canvas scale so its two radii remain correct for binocular views.
        _root.localScale = new Vector3(1 / parentScale.x, 1 / parentScale.y, 1 / parentScale.z);
        var up = Quaternion.Inverse(cockpit.rotation) * Vector3.up;
        var tint = _source!.color;
        // The old tape had its own baked-in translucency. The procedural marks
        // use the boot CanvasGroup and independent per-ladder visibility instead.
        tint.a = 1;
        _lines!.Refresh(up, eye, _hud.Orientation, tint);
    }

    private bool CreateDisplay()
    {
        _source = PitchField.GetValue(_flight) as RawImage;
        var text = transform.Find("HMDCenter/Bearing/Bearing_Value")?.GetComponent<TMP_Text>();
        if (_source == null || text == null || text.font == null) return false;
        var shader = Shader.Find("Sprites/Default");
        if (shader == null || !shader.isSupported)
        {
            Debug.LogWarning("[NOVR] No depth-tested pitch shader. Keeping the game tape.");
            enabled = false;
            return false;
        }

        _originalEnabled = _source.enabled;
        _lineMaterial = new Material(shader) { name = "NOVR Pitch Lines" };
        // Keep the UI atlas and its shader paired. The mesh glow preset
        // uses a different vertex layout from the game's canvas readouts.
        var font = text.font;
        _textMaterial = new Material(text.fontSharedMaterial) { name = "NOVR Pitch Numbers" };
        _textMaterial.DisableKeyword("GLOW_ON");
        _textMaterial.DisableKeyword("UNDERLAY_ON");
        _textMaterial.SetFloat("_ZTestMode", (float)UnityEngine.Rendering.CompareFunction.LessEqual);

        // Keep the avionics boot group name and the separate cockpit depth pass.
        _root = new GameObject("NOVR_PitchCompassSlices", typeof(RectTransform), typeof(Canvas))
            .GetComponent<RectTransform>();
        _root.SetParent(transform, false);
        _root.GetComponent<Canvas>().additionalShaderChannels |= AdditionalCanvasShaderChannels.TexCoord1 |
            AdditionalCanvasShaderChannels.Normal | AdditionalCanvasShaderChannels.Tangent;
        _root.sizeDelta = new Vector2(2100, 2100);
        var go = new GameObject("Spherical pitch", typeof(RectTransform), typeof(PitchLadderGraphic));
        go.transform.SetParent(_root, false);
        _lines = go.GetComponent<PitchLadderGraphic>();
        _lines.rectTransform.sizeDelta = _root.sizeDelta;
        _lines.raycastTarget = false;
        _lines.material = _lineMaterial;
        _lines.Initialize(transform, font, _textMaterial);
        LayerHelper.SetLayerRecursive(_root, LayerHelper.GetVrUiClippedHudLayer());

        Debug.Log($"[NOVR] Dual spherical pitch display ready, font {font.name}");
        return true;
    }

    private void SetVisible(bool visible)
    {
        if (_root == null) return;
        if (_root.gameObject.activeSelf != visible) _root.gameObject.SetActive(visible);
        if (_source != null) _source.enabled = !visible && _originalEnabled;
    }

    private void OnDisable() => SetVisible(false);

    private void OnDestroy()
    {
        if (_root != null) Destroy(_root.gameObject);
        if (_lineMaterial != null) Destroy(_lineMaterial);
        if (_textMaterial != null) Destroy(_textMaterial);
    }
}

// A single batch for the arcs. Text objects are reused across tiers and aircraft.
public sealed class PitchLadderGraphic : Graphic
{
    private readonly List<(Vector3 A, Vector3 B, Vector3 Normal, Color32 Tint)> _segments = new(1024);
    private readonly TextMeshProUGUI[] _labels = new TextMeshProUGUI[40];
    private readonly string[] _numbers = new string[37];
    private readonly List<(Transform Anchor, Vector2 HalfSize)> _instruments = new();
    private readonly List<(Vector3 Direction, Vector3 Right, Vector3 Up)> _holes = new();
    private Transform _hud = null!;
    private HUDAppManager? _aircraft;
    private Vector3 _forward, _eyeUp;
    private Builder _builder = null!;
    private int _used;
    private float _visorRadius, _mainRadius, _primaryRender, _secondaryRender;
    private NoVrHudBehavior? _placement;
    private Color _tint;

    internal void Initialize(Transform hud, TMP_FontAsset font, Material material)
    {
        _hud = hud;
        _builder = new Builder(this);
        for (var i = 0; i < _numbers.Length; i++)
            _numbers[i] = ((i - 18) * 5).ToString("+0;-0;0");
        for (var i = 0; i < _labels.Length; i++)
        {
            var label = new GameObject("Pitch number", typeof(RectTransform), typeof(TextMeshProUGUI))
                .GetComponent<TextMeshProUGUI>();
            label.transform.SetParent(transform, false);
            label.raycastTarget = false;
            label.font = font;
            label.fontSharedMaterial = material;
            label.alignment = TextAlignmentOptions.Center;
            label.rectTransform.sizeDelta = new Vector2(100, 44);
            label.enabled = false;
            _labels[i] = label;
        }
        CacheInstruments();
    }

    private void CacheInstruments()
    {
        _instruments.Clear();
        _aircraft = SceneSingleton<HUDAppManager>.i;
        Add(_hud, "HUDCenter/waterline", 46, 15);
        Add(_hud, "HUDCenter/compass/NOVR Bearing Tape", BearingTape.Width / 2, 80);
        Add(_hud, "HMDCenter/LowerLeftPanel/HUDMapAnchor", 96, 96);
        Add(_hud, "HMDCenter/Bearing", 50, 14);
        Add(_hud, "HMDCenter/ArtificialHorizon", 26, 26);
        var panel = _hud.Find("HUDCenter/TopRightPanel");
        if (panel != null)
        {
            Add(panel, "weaponPanel/weaponImage", 66, 36);
            Add(panel, "countermeasuresBackground/countermeasuresImage", 44, 36);
            Add(panel, "PowerPanel/charge Label", 90, 17);
        }
        if (_aircraft == null) return;
        var root = _aircraft.transform;
        Add(root, "speedGauge/Airspeed", 42, 15);
        Add(root, "Altitude", 46, 35);
        Add(root, "AoAGauge/AOA", 38, 13);
        Add(root, "machIndicator/MachDisplay", 38, 13);
        Add(root, "Gindicator/gForce", 38, 13);
        Add(root, "Gindicator/gMax", 38, 13);
        Add(root, "AoAGauge/AOA/Label", 10, 13);
        Add(root, "machIndicator/MachDisplay/Label", 10, 13);
        Add(root, "Gindicator/gForce/Label", 10, 13);
        Add(root, "fuelGauge/fuelArc", 28, 116);
        Add(root, "throttleGauge/throttleArc", 28, 116);
        Add(root, "throttleGauge_AB/throttleArc", 28, 116);
        Add(root, "GameTimeObject", 46, 24);
        Add(root, "OtherTimeObject", 54, 24);
        Add(root, "BearingObject", 32, 14);

        void Add(Transform parent, string path, float x, float y)
        {
            var anchor = parent.Find(path);
            if (anchor != null) _instruments.Add((anchor, new Vector2(x, y)));
        }
    }

    internal void Refresh(Vector3 up, Transform eye, Quaternion visor, Color tint)
    {
        _forward = eye.forward;
        _eyeUp = visor * Vector3.up;
        _tint = tint;
        if (!ReferenceEquals(_aircraft, SceneSingleton<HUDAppManager>.i)) CacheInstruments();
        _holes.Clear();
        var config = ModConfiguration.Instance;
        if (config.PitchDeclutter.Value)
        {
            foreach (var (anchor, half) in _instruments)
            {
                if (anchor == null || !anchor.gameObject.activeInHierarchy) continue;
                var direction = (anchor.position - eye.position).normalized;
                if (Vector3.Dot(direction, _forward) < .1f) continue;
                _holes.Add((direction, anchor.right * (1000 / half.x), anchor.up * (1000 / half.y)));
            }
        }
        _segments.Clear();
        var previous = _used;
        _used = 0;
        _visorRadius = NOVRFlightHudBehavior.Radius;
        var visorOpacity = HudLayouts.ShowHeadPitch ? config.VisorPitchOpacity.Value : 0f;
        _mainRadius = 1000f;
        _primaryRender = _secondaryRender = 1;
        var main = HudLayouts.Active.items[(int)Instrument.MainPitch];
        var head = HudLayouts.Active.items[(int)Instrument.HeadPitch];
        if (_placement == null) _placement = _hud.GetComponentInChildren<NoVrHudBehavior>(true);
        if (_placement != null && (main.custom || head.custom || !main.visible || HudLayouts.Editing))
        {
            // Move the windows on the sphere, never the attitude reference or pitch spacing.
            var primary = _placement.Placement.Get(Instrument.MainPitch, false, Vector3.zero, visor);
            var secondary = _placement.Placement.Get(Instrument.HeadPitch, false, Vector3.zero, visor);
            // A centered secondary window normally fades out behind the main one.
            // Isolate it only during a forced edit so the enabled ladder is visible.
            if (HudLayouts.Preview == Instrument.HeadPitch && HudLayouts.ForceHead.HasValue && secondary.alpha > 0)
                primary.alpha = 0;
            _primaryRender = primary.renderScale;
            _secondaryRender = secondary.renderScale;
            _mainRadius = primary.radius;
            _visorRadius = secondary.radius;
            _builder.Draw(up, visor * Vector3.forward, visor * Vector3.right, _eyeUp,
                config.VisorPitchWidth.Value * secondary.scale, visorOpacity * secondary.alpha,
                Axis(primary), Axis(secondary), primary.scale, primary.alpha,
                primary.height, secondary.height, _primaryRender, _secondaryRender);
        }
        else _builder.Draw(up, visor * Vector3.forward, visor * Vector3.right, _eyeUp, config.VisorPitchWidth.Value, visorOpacity);

        static Vector3 Axis(InstrumentPose pose) => pose.basis * (Vector3.forward * 1000 + pose.offset).normalized;
        for (var i = _used; i < previous; i++) _labels[i].enabled = false;
        SetVerticesDirty();
    }

    private bool Obscured(Vector3 direction)
    {
        foreach (var (center, right, up) in _holes)
        {
            var delta = direction - center;
            if (delta.sqrMagnitude < .13f && Mathf.Abs(Vector3.Dot(delta, right)) < 1 &&
                Mathf.Abs(Vector3.Dot(delta, up)) < 1) return true;
        }
        return false;
    }

    internal static void SetLabelTint(TMP_Text label, Color tint, float alpha)
    {
        // TMP bakes its color into every glyph. Keep the glyphs opaque
        // and apply the same byte-precision fade at canvas submission.
        tint.a = 1;
        label.color = tint;
        tint.a = alpha;
        var fade = ((Color32)tint).a / 255f;
        var renderer = label.canvasRenderer;
        if (renderer.GetAlpha() != fade) renderer.SetAlpha(fade);
    }

    private sealed class Builder : PitchLadderGeometry
    {
        private readonly PitchLadderGraphic _owner;
        internal Builder(PitchLadderGraphic owner) => _owner = owner;

        protected override void Stroke(Vector3 a, Vector3 b, float thickness, float alpha)
        {
            var middle = (a + b) * .5f;
            if (Vector3.Dot(middle, _owner._forward) <= 0 || _owner.Obscured(middle)) return;
            var radius = IsVisorWindow ? _owner._visorRadius : _owner._mainRadius;
            var normal = Vector3.Cross(middle, b - a).normalized * (thickness * radius / 2000f);
            var color = _owner._tint;
            color.a = alpha;
            _owner._segments.Add((a * radius, b * radius, normal, color));
        }

        protected override void Number(Vector3 point, int degrees, float angle, float alpha, bool small)
        {
            if (_owner._used == _owner._labels.Length || _owner.Obscured(point)) return;
            var label = _owner._labels[_owner._used++];
            label.enabled = true;
            label.text = _owner._numbers[18 + degrees / 5];
            label.fontSize = small ? 22 : 27;
#if NOVR_PITCH_TRIAL
            if (Diagnostics.CanvasSurvey.VertexFade)
            {
                var color = _owner._tint;
                color.a = alpha;
                label.color = color;
                if (label.canvasRenderer.GetAlpha() != 1) label.canvasRenderer.SetAlpha(1);
            }
            else
#endif
                SetLabelTint(label, _owner._tint, alpha);
            var radius = small ? _owner._visorRadius : _owner._mainRadius;
            var scale = small ? _owner._secondaryRender : _owner._primaryRender;
            label.transform.localScale = Vector3.one * (scale * radius / 1000);
            label.transform.SetLocalPositionAndRotation(point * radius,
                Quaternion.LookRotation(point, _owner._eyeUp) * Quaternion.AngleAxis(angle, Vector3.forward));
        }
    }

    // Every stroke uses the same topology. Reuse the index and constant
    // attribute arrays as visibility changes, including at the poles.
    private Vector3[] _positions = System.Array.Empty<Vector3>();
    private Color32[] _colors = System.Array.Empty<Color32>();
    private Vector3[] _normals = System.Array.Empty<Vector3>();
    private Vector4[] _tangents = System.Array.Empty<Vector4>();
    private Vector4[] _zeros = System.Array.Empty<Vector4>();
    private int[] _indices = System.Array.Empty<int>();

    private void FillLines(Mesh mesh)
    {
        int n = _segments.Count * 4;
        if (n > _positions.Length)
        {
            int capacity = Mathf.NextPowerOfTwo(n);
            _positions = new Vector3[capacity];
            _colors = new Color32[capacity];
            _normals = new Vector3[capacity];
            _tangents = new Vector4[capacity];
            _zeros = new Vector4[capacity];
            _indices = new int[capacity / 4 * 6];
            for (int v = 0, t = 0; v < capacity; v += 4)
            {
                for (int j = v; j < v + 4; j++)
                {
                    _normals[j] = Vector3.back;
                    _tangents[j] = new Vector4(1, 0, 0, -1);
                }
                _indices[t++] = v;
                _indices[t++] = v + 1;
                _indices[t++] = v + 2;
                _indices[t++] = v;
                _indices[t++] = v + 2;
                _indices[t++] = v + 3;
            }
        }
        int i = 0;
        foreach (var (a, b, offset, tint) in _segments)
        {
            _positions[i] = a - offset;
            _positions[i+1] = a + offset;
            _positions[i+2] = b + offset;
            _positions[i+3] = b - offset;
            _colors[i] = _colors[i+1] = _colors[i+2] = _colors[i+3] = tint;
            i += 4;
        }
        mesh.Clear();
        if (n == 0) return;
        mesh.SetVertices(_positions, 0, n);
        mesh.SetColors(_colors, 0, n);
        for (int channel = 0; channel < 4; channel++) mesh.SetUVs(channel, _zeros, 0, n);
        mesh.SetNormals(_normals, 0, n);
        mesh.SetTangents(_tangents, 0, n);
        mesh.SetTriangles(_indices, 0, _segments.Count * 6, 0);
    }

    protected override void UpdateGeometry()
    {
#if NOVR_PITCH_TRIAL
        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        if (Diagnostics.CanvasSurvey.UseHelper)
            base.UpdateGeometry();
        else
#endif
        {
            FillLines(workerMesh);
            canvasRenderer.SetMesh(workerMesh);
        }
#if NOVR_PITCH_TRIAL
        Diagnostics.CanvasSurvey.RecordLines(System.Diagnostics.Stopwatch.GetTimestamp() - start);
#endif
    }

#if NOVR_PITCH_TRIAL
    internal int VerifyLines()
    {
        var direct = new Mesh();
        var reference = new Mesh();
        try
        {
            using var helper = new VertexHelper();
            OnPopulateMesh(helper);
            helper.FillMesh(reference);
            FillLines(direct);
            void Same<T>(string field, T[] a, T[] b)
            {
                if (!System.Linq.Enumerable.SequenceEqual(a, b))
                    throw new System.InvalidOperationException("Pitch mismatch in " + field);
            }
            Same("positions", direct.vertices, reference.vertices);
            Same("colors", direct.colors32, reference.colors32);
            Same("normals", direct.normals, reference.normals);
            Same("tangents", direct.tangents, reference.tangents);
            Same("indices", direct.triangles, reference.triangles);
            for (int channel = 0; channel < 4; channel++)
            {
                var a = new List<Vector4>();
                var b = new List<Vector4>();
                direct.GetUVs(channel, a);
                reference.GetUVs(channel, b);
                Same("uv" + channel, a.ToArray(), b.ToArray());
            }
            if (!direct.bounds.Equals(reference.bounds)) throw new System.InvalidOperationException("Pitch bounds mismatch");
            return direct.vertexCount;
        }
        finally
        {
            Destroy(direct);
            Destroy(reference);
        }
    }
    protected override void OnPopulateMesh(VertexHelper mesh)
    {
        mesh.Clear();
        foreach (var (a, b, n, tint) in _segments)
        {
            var i = mesh.currentVertCount;
            mesh.AddVert(a - n, tint, Vector2.zero);
            mesh.AddVert(a + n, tint, Vector2.zero);
            mesh.AddVert(b + n, tint, Vector2.zero);
            mesh.AddVert(b - n, tint, Vector2.zero);
            mesh.AddTriangle(i, i + 1, i + 2);
            mesh.AddTriangle(i, i + 2, i + 3);
        }
    }
#endif
}

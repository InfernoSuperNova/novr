using NuclearOption.UIStyleSystem;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.UI;

namespace NOVR.Diagnostics;

// Opt-in experiment. The original Image still owns geometry, styling and
// visibility. Move only its submission to the ordinary mesh renderer list.
internal sealed class SightMeshExperiment : MonoBehaviour
{
    private const string ChildName = "NOVR sight mesh experiment";
    private static readonly int MainTexture = Shader.PropertyToID("_MainTex");
    private static readonly int Tint = Shader.PropertyToID("_Color");
    private Image _source = null!;
    private MeshFilter _filter = null!;
    private MeshRenderer _renderer = null!;
    private Material _material = null!;
    private MaterialPropertyBlock _properties = null!;
    private bool _geometryDirty = true;
    private int _sourceLayer;
    private float _minimumWidthAt480;
    private bool _preserveAspect;

    internal bool Suppressed { get; set; }
    internal string RenderState => $"enabled={_renderer.enabled}, layer={gameObject.layer}, " +
        $"vertices={_filter.sharedMesh?.vertexCount ?? 0}, bounds={_renderer.bounds}";

    internal void PrepareForCamera() => UpdateMesh();

    internal static SightMeshExperiment? FindFor(Image image) =>
        image.transform.Find(ChildName)?.GetComponent<SightMeshExperiment>();

    internal static void Attach(Image image, Shader shader, float minimumWidthAt480, bool preserveAspect)
    {
        if (FindFor(image) != null) return;
        var node = new GameObject(ChildName, typeof(MeshFilter), typeof(MeshRenderer));
        node.SetActive(false);
        node.layer = image.gameObject.layer;
        node.transform.SetParent(image.transform, false);
        var bridge = node.AddComponent<SightMeshExperiment>();
        bridge._source = image;
        bridge._sourceLayer = image.gameObject.layer;
        bridge._minimumWidthAt480 = minimumWidthAt480;
        bridge._preserveAspect = preserveAspect;
        bridge._filter = node.GetComponent<MeshFilter>();
        bridge._renderer = node.GetComponent<MeshRenderer>();
        bridge._renderer.shadowCastingMode = ShadowCastingMode.Off;
        bridge._renderer.receiveShadows = false;
        bridge._material = new Material(shader);
        bridge._renderer.sharedMaterial = bridge._material;
        bridge._properties = new MaterialPropertyBlock();
        image.gameObject.layer = (int)LayerHelper.GetVrUiCaptureLayer();
        node.SetActive(true);
    }

    private void OnEnable()
    {
        _source.RegisterDirtyVerticesCallback(MarkDirty);
        _source.RegisterDirtyMaterialCallback(MarkDirty);
        Canvas.willRenderCanvases += UpdateMesh;
    }

    private void OnDisable()
    {
        Canvas.willRenderCanvases -= UpdateMesh;
        if (_source == null) return;
        _source.UnregisterDirtyVerticesCallback(MarkDirty);
        _source.UnregisterDirtyMaterialCallback(MarkDirty);
        _geometryDirty = true;
    }

    private void OnDestroy()
    {
        if (_source != null && _source.gameObject.layer == (int)LayerHelper.GetVrUiCaptureLayer())
            _source.gameObject.layer = _sourceLayer;
        if (_filter != null && _filter.sharedMesh != null) Destroy(_filter.sharedMesh);
        if (_material != null) Destroy(_material);
    }

    private void MarkDirty() => _geometryDirty = true;

    private void UpdateMesh()
    {
        if (_source == null) return;
        var alpha = _source.canvasRenderer.GetInheritedAlpha();
        var visible = _source.isActiveAndEnabled && !_source.canvasRenderer.cull && alpha > .001f && !Suppressed;
        _renderer.enabled = visible;
        if (!visible) return;

        if (_geometryDirty || _filter.sharedMesh == null)
        {
            var sourceMesh = _source.canvasRenderer.GetMesh();
            if (_filter.sharedMesh != null) Destroy(_filter.sharedMesh);
            var copy = sourceMesh != null && sourceMesh.vertexCount >= 3 ? Instantiate(sourceMesh) : null;
            if (copy != null && _preserveAspect && IsNeutral(_source.color) && ThemeManager.Active != null)
            {
                // Preserve the stock state colors. The neutral legacy cross
                // uses the active HUD theme in this contrast comparison.
                var tint = (Color32)ThemeManager.Active.ColorTheme.AllClear;
                var colors = copy.colors32;
                for (var i = 0; i < colors.Length; i++)
                    colors[i] = new Color32(tint.r, tint.g, tint.b, colors[i].a);
                copy.colors32 = colors;
            }
            _filter.sharedMesh = copy;
            _geometryDirty = copy == null;
        }

        // The legacy canvas can shrink strokes below one pixel on the game
        // mirror. Compare a stock-sized cue without modifying the source rect.
        transform.localScale = Vector3.one;
        var renderCamera = APIBus.SyntheticHudCamera;
        if (_minimumWidthAt480 > 0 && _filter.sharedMesh != null && renderCamera != null)
        {
            var bounds = _filter.sharedMesh.bounds;
            var halfWidth = Vector3.right * bounds.extents.x;
            var a = renderCamera.WorldToViewportPoint(_source.transform.TransformPoint(bounds.center - halfWidth));
            var b = renderCamera.WorldToViewportPoint(_source.transform.TransformPoint(bounds.center + halfWidth));
            var pixelWidth = Mathf.Abs(b.x - a.x) * Screen.width;
            var minimum = _minimumWidthAt480 * Screen.height / 480f;
            if (pixelWidth > .01f && pixelWidth < minimum)
            {
                var factor = Mathf.Min(10, minimum / pixelWidth);
                transform.localScale = new Vector3(factor, _preserveAspect ? factor : 1, 1);
            }
        }

        _properties.SetTexture(MainTexture, _source.mainTexture);
        _properties.SetColor(Tint, new Color(1, 1, 1, alpha));
        _renderer.SetPropertyBlock(_properties);
    }
    private static bool IsNeutral(Color color)
        => Mathf.Abs(color.r - color.g) < .01f && Mathf.Abs(color.g - color.b) < .01f;
}

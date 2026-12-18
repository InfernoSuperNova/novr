using System.Collections.Generic;
using TMPro;
using UnityEngine;
using UnityEngine.Rendering;

namespace NOVR.VrUi.SpecialBehavior;

// Displays Rewired's Control Mapper (the game's bindings menu) as a VR-scaled world-space canvas.
public class NOVRControlMapperBehaviour : UIRenderedCanvasBehavior
{
    // Other game canvases sit at 0.003 at z = 3 m; at that scale the 1885-unit mapper spans ~90
    // degrees. Place slightly in front (2.9 m) with matched angular scale so there is no Z-fighting
    // and VrCanvasHitTester always hits ControlMapper ahead of MainCanvas / MaximizedMapCanvas.
    private const float ControlMapperDistance = 2.9f;
    private const float ScalePerMenuScale = 0.0018f;

    private readonly Dictionary<Material, Material> _orderedTextMaterials = new();
    private int _adoptedHierarchyCount = -1;
    private Canvas? _hiddenMaximizedMapCanvas;

    public override void Awake()
    {
        StripConflictingPositionZero();
        base.Awake();
    }

    public override void OnEnable()
    {
        StripConflictingPositionZero();
        base.OnEnable();
        ApplyCanvasPose();
        HideMaximizedMapCanvasIfActive();
    }

    public override void OnDisable()
    {
        RestoreMaximizedMapCanvas();
        base.OnDisable();
    }

    private void Update()
    {
        StripConflictingPositionZero();
        ApplyCanvasPose();
    }

    private void LateUpdate()
    {
        StripConflictingPositionZero();
        ApplyCanvasPose();

        // Rows, glyphs, and assignment popups are created dynamically while the mapper is open.
        if (AdoptDynamicChildren(ref _adoptedHierarchyCount))
            DrawTextInHierarchyOrder();
    }

    private void ApplyCanvasPose()
    {
        var menuScale = ModConfiguration.Instance?.NativeMenuScale.Value ?? 1.25f;
        var scale = ScalePerMenuScale * (ControlMapperDistance / 3f) * menuScale;
        transform.localScale = new Vector3(scale, scale, scale);
        transform.SetPositionAndRotation(new Vector3(0f, 0f, ControlMapperDistance), Quaternion.identity);
    }

    // UIBehaviorPatcher's scene-load name map attaches PositionZeroBehavior to GameObjects named
    // "Canvas". If one is ever attached to ControlMapper/Canvas, it snaps the mapper to (0, 0, 0)
    // in the camera's near plane (~90 deg off-axis).
    private void StripConflictingPositionZero()
    {
        if (TryGetComponent<PositionZeroBehavior>(out var positionZero))
            Destroy(positionZero);
    }

    // The mapper's TMP material uses the overlay render queue, causing page labels to bleed through
    // assignment popups on a world-space canvas. Clone into the Transparent queue so text draws in
    // hierarchy order without mutating the shared original material.
    private void DrawTextInHierarchyOrder()
    {
        foreach (var text in GetComponentsInChildren<TextMeshProUGUI>(true))
        {
            var material = text.fontSharedMaterial;
            if (material == null || material.renderQueue <= (int)RenderQueue.Transparent) continue;

            if (!_orderedTextMaterials.TryGetValue(material, out var ordered) || ordered == null)
            {
                ordered = new Material(material) { renderQueue = (int)RenderQueue.Transparent };
                _orderedTextMaterials[material] = ordered;
            }

            text.fontSharedMaterial = ordered;
        }
    }

    private void HideMaximizedMapCanvasIfActive()
    {
        var map = SceneSingleton<global::DynamicMap>.i;
        var mapCanvas = map != null ? map.maximizedMapCanvas : null;
        if (mapCanvas != null && mapCanvas.enabled)
        {
            mapCanvas.enabled = false;
            _hiddenMaximizedMapCanvas = mapCanvas;
        }
    }

    private void RestoreMaximizedMapCanvas()
    {
        if (_hiddenMaximizedMapCanvas != null)
        {
            _hiddenMaximizedMapCanvas.enabled = true;
            _hiddenMaximizedMapCanvas = null;
        }
    }

    private void OnDestroy()
    {
        RestoreMaximizedMapCanvas();
        foreach (var material in _orderedTextMaterials.Values)
        {
            if (material != null) Destroy(material);
        }
    }
}

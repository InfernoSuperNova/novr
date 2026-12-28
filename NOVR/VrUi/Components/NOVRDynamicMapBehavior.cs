using System;
using NOVR.Patches.HUD.Map;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

namespace NOVR.VrUi.SpecialBehavior;

[DefaultExecutionOrder(450)]
public class NOVRDynamicMapBehavior : MonoBehaviour
{
    private Canvas? _canvas;
    private global::DynamicMap? _map;
    private RectTransform? _minimapRoot;
    private RectTransform? _visorAnchor;
    private NOVRHMDBehavior? _mount;
    private CanvasGroup? _inheritedGroup;
    private CanvasGroup[] _visorGroups = Array.Empty<CanvasGroup>();

    internal bool FollowsAnchor(RectTransform anchor) =>
        _minimapRoot != null && transform.parent == _minimapRoot && _visorAnchor == anchor;

    private void Start()
    {
        _canvas = GetComponentInParent<Canvas>();
        if (_canvas != null)
        {
            _canvas.worldCamera = APIBus.CockpitHudCamera;
            VrCanvasHitTester.Register(_canvas);
        }

        // The game uses coordinate-math for map interaction instead of EventSystem,
        // so map graphics have raycastTarget=false by design. The VR cursor's
        // HasGraphicAtPoint check needs raycastTarget to find the map surface.
        var map = _map = GetComponent<global::DynamicMap>();
        if (map != null)
        {
            if (!DynamicMapRotationSafePatch.AttachInitialMinimap(map))
                DynamicMapRotationSafePatch.AlignMap(map);
            if (map.mapBackground != null)
            {
                var bgImg = map.mapBackground.GetComponent<Image>();
                if (bgImg != null) bgImg.raycastTarget = true;
            }
            if (map.mapImage != null)
            {
                var mapImg = map.mapImage.GetComponent<Image>();
                if (mapImg != null) mapImg.raycastTarget = true;
            }
        }
    }

    private void LateUpdate()
    {
        if (_map == null || _canvas == null) return;
        var anchor = DynamicMapRotationSafePatch.GetMinimapAnchor(_map);
        if (!APIBus.UsesVrHudProjection || global::DynamicMap.mapMaximized || anchor == null ||
            CameraStateManager.cameraMode != CameraMode.cockpit)
        {
            RestoreMinimapParent();
            return;
        }

        if (!FollowsAnchor(anchor))
        {
            RestoreMinimapParent();
            DynamicMapRotationSafePatch.AttachInitialMinimap(_map);
            if (transform.parent != anchor) return;

            // The terrain sprite becomes invisible when the map Canvas is
            // batched into HUDCanvas. Keep the stock map and its mask together
            // on a root Canvas while following the visor's original anchor.
            if (_minimapRoot == null)
            {
                var host = new GameObject("NOVR minimap anchor", typeof(RectTransform), typeof(CanvasGroup));
                SceneManager.MoveGameObjectToScene(host, gameObject.scene);
                _minimapRoot = host.GetComponent<RectTransform>();
                _inheritedGroup = host.GetComponent<CanvasGroup>();
            }
            _visorAnchor = anchor;
            _mount = anchor.GetComponentInParent<NOVRHMDBehavior>();
            _visorGroups = anchor.GetComponentsInParent<CanvasGroup>(true);
            _minimapRoot.pivot = anchor.pivot;
            var rect = (RectTransform)transform;
            var size = rect.sizeDelta;
            transform.SetParent(_minimapRoot, false);
            // A nested canvas reports the parent's mode. Set the now-root
            // canvas mode before restoring its own rect and local pose.
            _canvas.renderMode = RenderMode.WorldSpace;
            _canvas.worldCamera = APIBus.CockpitHudCamera;
            rect.SetLocalPositionAndRotation(Vector3.zero, Quaternion.identity);
            rect.localScale = Vector3.one;
            rect.sizeDelta = size;
        }

        _minimapRoot!.SetPositionAndRotation(anchor.position, anchor.rotation);
        _minimapRoot.localScale = anchor.lossyScale;
        // Order 450 runs after the HUD resolves its current docking blend at 400.
        DynamicMapRotationSafePatch.CenterMinimap(_map,
            _mount != null && _mount.MapFrame == Time.frameCount ? _mount.MapBasis : null);
        var anchorSize = anchor.rect.size;
        if (_minimapRoot.sizeDelta != anchorSize) _minimapRoot.sizeDelta = anchorSize;
        var alpha = anchor.gameObject.activeInHierarchy ? HudLayouts.MapAlpha : 0f;
        var blocksRaycasts = alpha > 0;
        var interactable = blocksRaycasts;
        foreach (var group in _visorGroups)
        {
            if (group == null || !group.isActiveAndEnabled) continue;
            alpha *= group.alpha;
            blocksRaycasts &= group.blocksRaycasts;
            interactable &= group.interactable;
            if (group.ignoreParentGroups) break;
        }
        if (_inheritedGroup!.alpha != alpha) _inheritedGroup.alpha = alpha;
        if (_inheritedGroup.blocksRaycasts != blocksRaycasts) _inheritedGroup.blocksRaycasts = blocksRaycasts;
        if (_inheritedGroup.interactable != interactable) _inheritedGroup.interactable = interactable;
    }

    private void OnDisable() => RestoreMinimapParent();

    private void RestoreMinimapParent()
    {
        if (_minimapRoot != null && transform.parent == _minimapRoot)
            transform.SetParent(_visorAnchor, false);
        _visorAnchor = null;
        _mount = null;
        _visorGroups = Array.Empty<CanvasGroup>();
    }

    private void OnDestroy()
    {
        if (_canvas != null)
            VrCanvasHitTester.Unregister(_canvas);
        if (_minimapRoot != null)
            Destroy(_minimapRoot.gameObject);
    }
}

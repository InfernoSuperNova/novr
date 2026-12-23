using NOVR.GameplayPatches;
using UnityEngine;
using UnityEngine.UI;

namespace NOVR.VrUi.SpecialBehavior;

// PhysicalTargetScreen uses unit quads. Rebuild them on the stereo HUD canvas
// so layout opacity, HUD clipping and depth behave like other instruments.
internal sealed class HudTargetScreen
{
    internal readonly RectTransform Root;
    private readonly RawImage _video;
    private readonly GameObject _idle;

    internal HudTargetScreen(Transform parent, Transform physical)
    {
        Root = Rect("NOVR Target camera", parent);
        Root.localScale = physical.localScale;
        _idle = Rect("Idle", Root).gameObject;
        foreach (Transform quad in physical)
        {
            bool video = quad.name == "TargetScreen";
            var rect = Rect(quad.name, video ? Root : _idle.transform);
            rect.localPosition = quad.localPosition * 10f;
            rect.localRotation = quad.localRotation;
            rect.sizeDelta = (Vector2)quad.localScale * 10f;
            if (video)
            {
                _video = rect.gameObject.AddComponent<RawImage>();
                _video.raycastTarget = false;
                _video.enabled = false;
            }
            else
            {
                var line = rect.gameObject.AddComponent<Image>();
                line.raycastTarget = false;
                line.color = new Color(.48f, 1f, .73f);
            }
        }
        if (_video == null) throw new System.InvalidOperationException("Missing TargetScreen quad");
    }

    private static RectTransform Rect(string name, Transform parent)
    {
        var obj = new GameObject(name, typeof(RectTransform)) { layer = parent.gameObject.layer };
        var rect = (RectTransform)obj.transform;
        rect.SetParent(parent, false);
        return rect;
    }

    internal void Refresh(TargetCam? source)
    {
        if (_video == null) return;
        // Sample the actual camera state even if the HUD was created after
        // onCamToggle. A skipped render on a throttled frame retains its feed.
        var camera = TargetCamStereoFix.DisplayCamera(source);
        var feed = camera != null && camera.isActiveAndEnabled ? camera.targetTexture : null;
        bool live = feed != null;
        if (_video.texture != feed) _video.texture = feed;
        if (_video.enabled == live) return;
        _video.enabled = live;
        _idle.SetActive(!live);
    }

    internal void Remove()
    {
        if (Root == null) return;
        Root.gameObject.SetActive(false);
        Object.Destroy(Root.gameObject);
    }
}

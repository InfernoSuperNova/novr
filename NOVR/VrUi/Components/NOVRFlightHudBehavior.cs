using NOVR.VrUi.HarmonyPatches;
using UnityEngine;
using UnityEngine.UI;

namespace NOVR.VrUi.SpecialBehavior;

[DefaultExecutionOrder(200)]
public class NOVRFlightHudBehavior : UIRenderedCanvasBehavior
{
    private readonly VisorPose _pose = new();
    private Transform? _aircraftHud;
    internal Quaternion Orientation => _pose.Sample(APIBus.CockpitHudCamera.transform.rotation,
        ModConfiguration.Instance.TargetDesignatorOvershoot.Value, Time.frameCount, Time.unscaledDeltaTime);
    internal static float Radius => ModConfiguration.Instance.VisorDistance.Value;

    public override void Awake()
    {
        base.Awake();
        var hud = _aircraftHud = transform.Find("HUDCenter");
        var visor = transform.Find("HMDCenter");
        if (hud != null && visor != null)
        {
            visor.gameObject.AddComponent<NOVRHMDBehavior>();
            var map = visor.Find("LowerLeftPanel");
            if (map != null)
            {
                // Place the actual map pivot, not the lower-left corner of its panel.
                if (map is RectTransform rect) rect.anchorMin = rect.anchorMax = new Vector2(.5f, .5f);
                map.localScale = Vector3.one * .6f;
                var anchor = map.Find("HUDMapAnchor");
                map.localPosition = new Vector3(-435, -245, 0) -
                                    (anchor == null ? Vector3.zero : anchor.localPosition * .6f);
                HideBackground(map);
            }

            var panel = visor.Find("TopRightPanel");
            if (panel != null)
            {
                panel.SetParent(hud, false);
                panel.localPosition = Vector3.zero;
                panel.localScale = Vector3.one;
                HideBackground(panel);
                HideBackground(panel.Find("PowerPanel"));
                HideBackground(panel.Find("PowerPanel/chargeBarBackground"));
            }

            hud.gameObject.AddComponent<NoVrHudBehavior>().Initialize(hud, visor, panel);
            var compass = hud.Find("compass");
            if (compass != null && compass.TryGetComponent<RawImage>(out var tape))
                tape.gameObject.AddComponent<BearingLadder>();
        }

        var target = FindChildStartingWith(transform, "targetDesignator");
        if (target != null) target.gameObject.AddComponent<NOVRTargetDesignatorBehavior>();
        if (!TryGetComponent<PitchCompassBehavior>(out _)) gameObject.AddComponent<PitchCompassBehavior>();
    }

    private void LateUpdate() => PlaceAircraftHud(APIBus.CockpitHudCamera.transform.position);

    // Restore the parents after FlightHud writes desktop positions. Cues
    // placed in world space later in the frame must see this same anchor.
    internal void PlaceAircraftHud(Vector3 eyePosition) => PlaceAircraftHud(transform, _aircraftHud, eyePosition);

    internal static void PlaceAircraftHud(Transform canvas, Transform? aircraftHud, Vector3 eyePosition)
    {
        var origin = eyePosition + Vector3.forward * HudCueProjection.Radius;
        canvas.SetPositionAndRotation(origin, Quaternion.identity);
        if (aircraftHud != null)
            aircraftHud.SetPositionAndRotation(origin, Quaternion.identity);
    }

    private static void HideBackground(Transform? panel)
    {
        if (panel != null && panel.TryGetComponent<Image>(out var image)) image.enabled = false;
    }
}

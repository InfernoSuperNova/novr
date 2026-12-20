using NuclearOption.PhysicalHUD;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.UI;

namespace NOVR.VrUi.SpecialBehavior;

// Borrow the artwork, not the physical app lifecycle or its mono render target.
// Never modify materials on the game's prefab or inactive physical HUD.
internal static class PhysicalHudAssets
{
    internal static Transform? Core
    {
        get
        {
            var root = SceneSingleton<PhysicalHUDRoot>.i;
            if (root == null)
                root = Object.FindFirstObjectByType<PhysicalHUDRoot>(FindObjectsInactive.Include);
            return root != null ? root.transform.Find("HUDCenter") : null;
        }
    }

    internal static Material? CopyQuad(Transform? source, bool depthTest = false, bool dynamic = false)
    {
        if (source == null || !source.TryGetComponent<MeshRenderer>(out var renderer)) return null;
        var original = renderer.sharedMaterial;
        if (original == null || !original.shader.isSupported || !original.HasProperty("_BaseMap")) return null;
        if (!dynamic && original.GetTexture("_BaseMap") == null) return null;
        var copy = new Material(original) { name = "NOVR_" + original.name };
        // The canvas supplies the UVs, including the wrapped instrument tapes.
        copy.SetTextureScale("_BaseMap", Vector2.one);
        copy.SetTextureOffset("_BaseMap", Vector2.zero);
        copy.SetInt("_StencilComp", (int)CompareFunction.Always);
        copy.SetInt("_StencilOp", (int)StencilOp.Keep);
        copy.SetInt("_ZTest", (int)(depthTest ? CompareFunction.LessEqual : CompareFunction.Always));
        return copy;
    }

    internal static void ApplyCore(Transform canvas, Transform core)
    {
        // Keep the original waterline sprite and throttle's filled UI images.
        ImageAt(canvas, "velocityVector", core, "FlightPathMarkerAnchor/FlightPathMarker");
        ImageAt(canvas, "HUDCenter/compass/compassPoint", core, "CompassAnchor/CompassIndex");
        var hmd = core.parent.Find("HMDCenter/TopPanel_Bearing");
        if (hmd == null) return;
        ImageAt(canvas, "HMDCenter/ArtificialHorizon/vector", hmd, "AttitudeHorizon/AttitudeVector");
    }

    internal static void ApplyAircraft(Transform legacy, Transform layout, Transform? panel)
    {
        void Quad(string target, string source) => ImageAt(legacy, target, layout, source);
        Quad("GearIndicator/gearIcon", "PhysicalGearIndicator/GearIcon");
        Quad("GearIndicator/gearIcon/brakeIcon", "PhysicalGearIndicator/BrakeIcon");
        Quad("fuelGauge/fuelArc", "PhysicalFuelGauge/FuelArc");
        Quad("fuelGauge/fuelbar", "PhysicalFuelGauge/FuelBar");
        if (panel == null) return;
        ImageAt(panel, "weaponPanel/weaponImage", layout, "PhysicalWeaponIndicator/WeaponImage", true);
        ImageAt(panel, "countermeasuresBackground/countermeasuresImage", layout, "PhysicalCounterMeasureIndicator/CounterImage", true);
    }

    private static void ImageAt(Transform root, string path, Transform layout, string source, bool dynamic = false)
    {
        var target = root.Find(path)?.GetComponent<Image>();
        var donor = layout.Find(source);
        if (target == null || donor == null) return;
        var material = CopyQuad(donor, dynamic: dynamic);
        if (material == null) return;
        if (!target.TryGetComponent<PhysicalHudImage>(out var binding))
            binding = target.gameObject.AddComponent<PhysicalHudImage>();
        binding.Bind(target, material, dynamic);
    }
}

// Stock quads sample _BaseMap. CanvasRenderer only updates _MainTex on sprite changes.
public sealed class PhysicalHudImage : MonoBehaviour
{
    private Image _image = null!;
    private Material? _copy;
    private bool _dynamic;

    internal void Bind(Image image, Material material, bool dynamic)
    {
        if (_copy != null) Destroy(_copy);
        _image = image;
        _copy = material;
        _dynamic = dynamic;
        _image.material = material;
        LateUpdate();
    }

    private void LateUpdate()
    {
        if (_copy == null || _image == null) return;
        if (_dynamic && _copy.GetTexture("_BaseMap") != _image.mainTexture)
            _copy.SetTexture("_BaseMap", _image.mainTexture);
        if (_copy.GetColor("_BaseColor") != _image.color)
            _copy.SetColor("_BaseColor", _image.color);
    }

    private void OnDestroy()
    {
        if (_copy != null) Destroy(_copy);
    }
}

using NOVR.Patches.HUD;
using UnityEngine;

namespace NOVR.VrUi.SpecialBehavior;

public class NOVRHMDBehavior : UIRenderedCanvasBehavior
{
    private static readonly Vector3 SpeedLocalPosition = new(-110f, 150f, 0f);
    private static readonly Vector3 AltitudeLocalPosition = new(110f, 150f, 0f);
    private static readonly Vector3 BearingLocalPosition = new(0f, 200f, 0f);
    private static readonly Vector3 ArtificialHorizonLocalPosition = new(0f, 150f, 0f);

    private float _offset = 1000;
    private int _cachedHierarchyCount = -1;
    private Transform? _speedTransform;
    private Transform? _altitudeTransform;
    private Transform? _bearingTransform;
    private Transform? _artificialHorizonTransform;

    private void Update()
    {
        if (PhysicalHudVrPatch.IsPhysical3DActive) return;

        var uiCam = APIBus.CockpitHudReference;
        transform.position = uiCam.transform.forward * _offset;
        transform.rotation = uiCam.transform.rotation;

        var hierarchyCount = transform.hierarchyCount;
        if (hierarchyCount != _cachedHierarchyCount)
        {
            _cachedHierarchyCount = hierarchyCount;
            if (_speedTransform == null) _speedTransform = FindChildRecursive(transform, "Speed");
            if (_altitudeTransform == null) _altitudeTransform = FindChildRecursive(transform, "Altitude");
            if (_bearingTransform == null) _bearingTransform = FindChildRecursive(transform, "Bearing");
            if (_artificialHorizonTransform == null) _artificialHorizonTransform = FindChildRecursive(transform, "Artificial Horizon");
        }

        ApplyLocalPosition(_speedTransform, SpeedLocalPosition);
        ApplyLocalPosition(_altitudeTransform, AltitudeLocalPosition);
        ApplyLocalPosition(_bearingTransform, BearingLocalPosition);
        ApplyLocalPosition(_artificialHorizonTransform, ArtificialHorizonLocalPosition);
    }

    private static void ApplyLocalPosition(Transform? child, Vector3 localPosition)
    {
        if (child != null && child.localPosition != localPosition)
        {
            child.localPosition = localPosition;
        }
    }

    private static Transform? FindChildRecursive(Transform parent, string childName)
    {
        for (var i = 0; i < parent.childCount; i++)
        {
            var child = parent.GetChild(i);
            if (child.name == childName)
            {
                return child;
            }

            var nestedChild = FindChildRecursive(child, childName);
            if (nestedChild != null)
            {
                return nestedChild;
            }
        }

        return null;
    }
}

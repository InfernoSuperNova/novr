using UnityEngine;

namespace NOVR.VrUi.SpecialBehavior;

[DefaultExecutionOrder(250)]
public class NOVRGameplayUIBehaviour : UIRenderedCanvasBehavior
{

    // MaximizedMapCanvas is serialized with zero scale. Establish a valid
    // transform before DynamicMap reparents its canvas on the opening frame.
    public override void OnEnable()
    {
        base.OnEnable();
        ApplyPose();
    }

    private void LateUpdate() => ApplyPose();

    private void ApplyPose()
    {
        transform.localScale = new Vector3(0.003f, 0.003f, 0.003f);
        transform.position = APIBus.CockpitHudCamera.transform.position + Vector3.forward * 3f;
    }
}

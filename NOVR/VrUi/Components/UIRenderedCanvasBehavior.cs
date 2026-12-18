using UnityEngine;

namespace NOVR.VrUi.SpecialBehavior;

public class UIRenderedCanvasBehavior : MonoBehaviour
{
    private bool _initialized;
    
    protected virtual bool ShouldInitializeCanvas => true;

    public virtual void Awake() => Initialize();

    public virtual void OnEnable()
    {
        Initialize();
        var canvas = gameObject.GetComponent<Canvas>();
        if (canvas != null)
            VrCanvasHitTester.Register(canvas);
    }

    public virtual void OnDisable()
    {
        var canvas = gameObject.GetComponent<Canvas>();
        if (canvas != null)
            VrCanvasHitTester.Unregister(canvas);
    }

    private void Initialize()
    {
        if (!ShouldInitializeCanvas) return;
        if (_initialized) return;
        _initialized = true;
        
        
        ApplyVrUiLayerRecursive(transform);

        // Must happen as part of the world-space conversion: stencil masking stops working
        // once this canvas leaves the screen-space path.
        var replaced = MaskHelper.ReplaceStencilMasksWithRectMasks(transform);
        if (replaced > 0)
            Debug.Log($"{GetType().Name}: Replaced {replaced} stencil Mask(s) with RectMask2D on {gameObject.name}.");

        transform.localPosition = transform.localPosition with { z = 0 };
        var canvas = gameObject.GetComponent<Canvas>();
        if (canvas == null) return;
        
        
        canvas.renderMode = RenderMode.WorldSpace;
        Debug.Log($"{GetType().Name}: Set canvas render mode of {canvas.gameObject.name}. Is currently:  {canvas.renderMode}");
        canvas.worldCamera = APIBus.CockpitHudCamera;
        Debug.Log($"{GetType().Name}: Set canvas world camera of {canvas.gameObject.name}. Is currently:  {canvas.worldCamera}");

        VrCanvasHitTester.Register(canvas);
    }
    
    
    private static void ApplyVrUiLayerRecursive(Transform root)
    {
        LayerHelper.SetLayerRecursive(root, LayerHelper.GetVrUiLayer());
    }


    protected static Transform FindChildStartingWith(Transform parent, string childNamePrefix)
    {
        for (var i = 0; i < parent.childCount; i++)
        {
            var child = parent.GetChild(i);
            if (child.name.StartsWith(childNamePrefix))
            {
                return child;
            }

            var nestedChild = FindChildStartingWith(child, childNamePrefix);
            if (nestedChild != null)
            {
                return nestedChild;
            }
        }

        return null;
    }
}

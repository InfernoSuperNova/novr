using NuclearOption.UIStyleSystem;
using UnityEngine;
using UnityEngine.UI;

namespace NOVR.Diagnostics;

// Compare the stock Image submission at the reference mirror size. Leave the
// RectTransform, its anchored children and stock weapon state intact.
internal sealed class CanvasSightStyleExperiment : BaseMeshEffect
{
    internal float MinimumWidthAt480 { get; set; }
    internal bool PreserveAspect { get; set; }
    internal bool TintNeutralVertices { get; set; }

    public override void ModifyMesh(VertexHelper mesh)
    {
        var camera = APIBus.SyntheticHudCamera;
        if (!IsActive() || camera == null || mesh.currentVertCount == 0) return;

        var vertex = new UIVertex();
        mesh.PopulateUIVertex(ref vertex, 0);
        var bounds = new Bounds(vertex.position, Vector3.zero);
        for (var i = 1; i < mesh.currentVertCount; i++)
        {
            mesh.PopulateUIVertex(ref vertex, i);
            bounds.Encapsulate(vertex.position);
        }

        var halfWidth = Vector3.right * bounds.extents.x;
        var left = camera.WorldToViewportPoint(transform.TransformPoint(bounds.center - halfWidth));
        var right = camera.WorldToViewportPoint(transform.TransformPoint(bounds.center + halfWidth));
        var width = Mathf.Abs(right.x - left.x) * Screen.width;
        var desired = MinimumWidthAt480 * Screen.height / 480f;
        var scale = width > .01f ? Mathf.Clamp(desired / width, 1, 10) : 1;
        var color = graphic.color;
        var isNeutral = Mathf.Abs(color.r - color.g) < .01f && Mathf.Abs(color.g - color.b) < .01f;
        var useTheme = TintNeutralVertices && isNeutral && ThemeManager.Active != null;
        var themeColor = useTheme ? (Color32)ThemeManager.Active.ColorTheme.AllClear : default;

        for (var i = 0; i < mesh.currentVertCount; i++)
        {
            mesh.PopulateUIVertex(ref vertex, i);
            var offset = vertex.position - bounds.center;
            offset.x *= scale;
            if (PreserveAspect) offset.y *= scale;
            vertex.position = bounds.center + offset;
            if (useTheme) vertex.color = new Color32(themeColor.r, themeColor.g, themeColor.b, vertex.color.a);
            mesh.SetUIVertex(vertex, i);
        }
    }
}

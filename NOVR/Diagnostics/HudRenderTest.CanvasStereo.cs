using System;
using System.Collections;
using System.IO;
using System.Linq;
using UnityEngine;
using UnityEngine.UI;

namespace NOVR.Diagnostics;

internal sealed partial class HudRenderTest
{
    private IEnumerator CheckBearingStereo(RectTransform tape, Camera center, Action<Camera> setEye, Action<bool> complete)
    {
        var eye = new GameObject("Synthetic bearing stereo camera", typeof(Camera)).GetComponent<Camera>();
        eye.CopyFrom(center);
        eye.enabled = false;
        var group = tape.GetComponent<CanvasGroup>();
        var ownsGroup = group == null;
        if (group == null) group = tape.gameObject.AddComponent<CanvasGroup>();
        var alpha = group.alpha;
        var timeScale = Time.timeScale;
        var left = default((int Count, float Observed, float Projected));
        var right = left;
        try
        {
            Time.timeScale = 0;
            setEye(eye);
            yield return CaptureEye(-.032f, "left", sample => left = sample);
            yield return CaptureEye(.032f, "right", sample => right = sample);
        }
        finally
        {
            setEye(center);
            group.alpha = alpha;
            if (ownsGroup) Destroy(group);
            Destroy(eye.gameObject);
            Time.timeScale = timeScale;
        }

        var predicted = left.Projected - right.Projected;
        var observed = left.Observed - right.Observed;
        var passed = left.Count >= 25 && right.Count >= 25 && predicted >= 3 &&
                     Mathf.Abs(predicted - observed) <= 1.5f;
        File.WriteAllText(Path.Combine(_output, "novr-bearing-stereo.txt"),
            $"At 64 mm eye separation, bearing tape depth {Vector3.Distance(center.transform.position, tape.position):F2} m. " +
            $"Predicted/measured disparity {predicted:F2}/{observed:F2} px. " +
            $"Left/right confirmed pixels {left.Count}/{right.Count}. Passed: {passed}.");
        complete(passed);

        IEnumerator CaptureEye(float offset, string side, Action<(int, float, float)> report)
        {
            eye.transform.SetPositionAndRotation(center.transform.position + center.transform.right * offset,
                center.transform.rotation);
            eye.ResetWorldToCameraMatrix();
            yield return null;
            yield return new WaitForEndOfFrame();
            var visible = CaptureScreenPixels($"instrument-bearing-{side}-visible");
            group.alpha = 0;
            yield return null;
            yield return new WaitForEndOfFrame();
            var hidden = CaptureScreenPixels($"instrument-bearing-{side}-hidden");
            group.alpha = alpha;
            yield return null;
            yield return new WaitForEndOfFrame();
            var restored = CaptureScreenPixels($"instrument-bearing-{side}-restored");
            var projected = eye.WorldToScreenPoint(tape.TransformPoint(tape.rect.center)).x;
            var count = 0;
            var columns = 0;
            for (var y = Screen.height * 2 / 3; y < Screen.height; y++)
            for (var x = 0; x < Screen.width; x++)
            {
                var i = y * Screen.width + x;
                if (Difference(visible[i], hidden[i]) < 24 || Difference(restored[i], hidden[i]) < 24 ||
                    Difference(visible[i], restored[i]) > 8) continue;
                count++;
                columns += x;
            }
            report((count, (float)columns / count, projected));
        }
    }

    private IEnumerator CheckCanvasStereo(Camera hud, Camera anchor, RenderTexture target, Image far,
        Func<IEnumerator> render, Action<Camera?> setClippedCamera)
    {
        var shader = Shader.Find("Unlit/Color");
        var sourceMaterial = Resources.FindObjectsOfTypeAll<Material>().FirstOrDefault(candidate =>
            candidate.shader.isSupported && candidate.renderQueue <= (int)UnityEngine.Rendering.RenderQueue.GeometryLast &&
            candidate.FindPass("DepthOnly") >= 0 && candidate.HasProperty("_BaseColor"));
        var material = shader != null && shader.isSupported ? new Material(shader)
            : sourceMaterial != null ? new Material(sourceMaterial) : null;
        if (material == null)
        {
            Finish(false, "The installed player could not create the opaque URP depth control.");
            yield break;
        }

        var clippedLayer = LayerHelper.GetVrUiClippedHudLayer();
        var clipped = new GameObject("Fixture clipped HUD camera", typeof(Camera)).GetComponent<Camera>();
        clipped.CopyFrom(hud);
        clipped.enabled = false;
        clipped.cullingMask = 1 << (int)clippedLayer;
        setClippedCamera(clipped);

        var canvas = new GameObject("Fixture near canvas", typeof(RectTransform), typeof(Canvas)).GetComponent<Canvas>();
        canvas.renderMode = RenderMode.WorldSpace;
        canvas.worldCamera = clipped;
        canvas.transform.position = new Vector3(-.9f, 0, 4);
        var near = new GameObject("Near cyan sight control", typeof(RectTransform), typeof(Image)).GetComponent<Image>();
        near.transform.SetParent(canvas.transform, false);
        near.rectTransform.sizeDelta = Vector2.one * .32f;
        near.color = Color.cyan;
        LayerHelper.SetLayerRecursive(canvas.transform, clippedLayer);

        var blocker = GameObject.CreatePrimitive(PrimitiveType.Cube);
        blocker.name = "Opaque depth control";
        blocker.transform.position = new Vector3(-.45f, 0, 2);
        blocker.transform.localScale = new Vector3(.42f, .42f, .06f);
        if (material.HasProperty("_BaseColor")) material.SetColor("_BaseColor", Color.red);
        if (material.HasProperty("_Color")) material.SetColor("_Color", Color.red);
        if (material.HasProperty("_BaseMap")) material.SetTexture("_BaseMap", Texture2D.whiteTexture);
        File.WriteAllText(Path.Combine(_output, "canvas-depth-material.txt"), material.shader.name);
        blocker.GetComponent<MeshRenderer>().sharedMaterial = material;
        blocker.SetActive(false);
        anchor.cullingMask |= 1 << blocker.layer;

        const float halfIpd = .032f;
        SetEye(-halfIpd);
        yield return render();
        var left = MeasureFrame("canvas-stereo-left");
        var leftNear = hud.WorldToViewportPoint(near.transform.position).x;
        var leftFar = hud.WorldToViewportPoint(far.transform.position).x;

        SetEye(halfIpd);
        yield return render();
        var right = MeasureFrame("canvas-stereo-right");
        var expectedNear = (leftNear - hud.WorldToViewportPoint(near.transform.position).x) * target.width;
        var expectedFar = (leftFar - hud.WorldToViewportPoint(far.transform.position).x) * target.width;
        var nearDisparity = left.Near.Column - right.Near.Column;
        var farDisparity = left.Far.Column - right.Far.Column;
        var stereoPassed = left.Near.Count >= 25 && right.Near.Count >= 25 &&
                           left.Far.Count >= 4 && right.Far.Count >= 4 &&
                           Mathf.Abs(nearDisparity - expectedNear) <= 1 &&
                           Mathf.Abs(farDisparity - expectedFar) <= 1 &&
                           nearDisparity - farDisparity >= 4;

        SetEye(0);
        yield return render();
        var clear = MeasureFrame("canvas-depth-clear");
        blocker.SetActive(true);
        yield return render();
        var occluded = MeasureFrame("canvas-depth-occluded");
        canvas.worldCamera = hud;
        LayerHelper.SetLayerRecursive(canvas.transform, LayerHelper.GetVrUiLayer());
        yield return render();
        var overlay = MeasureFrame("canvas-depth-overlay");
        var clippingPassed = clear.Near.Count >= 25 && occluded.Blocker >= clear.Near.Count &&
                             occluded.Near.Count == 0 && overlay.Blocker > 0 &&
                             overlay.Near.Count >= clear.Near.Count * .95f;

        setClippedCamera(null);
        Destroy(material);
        Finish(stereoPassed && clippingPassed,
            $"Canvas stereo at 64 mm separation: 4 m predicted/measured {expectedNear:F2}/{nearDisparity:F2} px " +
            $"({left.Near.Count}/{right.Near.Count} cue px), 1,000 m {expectedFar:F2}/{farDisparity:F2} px " +
            $"({left.Far.Count}/{right.Far.Count} cue px). Stereo passed: {stereoPassed}. " +
            $"Clear/clipped/overlay pixels: {clear.Near.Count}/{occluded.Near.Count}/{overlay.Near.Count}. " +
            $"Opaque control pixels: {occluded.Blocker}/{overlay.Blocker}. Clipping passed: {clippingPassed}.");

        void SetEye(float offset)
        {
            hud.transform.position = clipped.transform.position = Vector3.right * offset;
            hud.ResetWorldToCameraMatrix();
            clipped.ResetWorldToCameraMatrix();
        }

        ((int Count, float Column) Near, (int Count, float Column) Far, int Blocker) MeasureFrame(string name)
        {
            var texture = ReadTarget(target);
            File.WriteAllBytes(Path.Combine(_output, name + ".png"), texture.EncodeToPNG());
            var colors = texture.GetPixels32();
            Destroy(texture);
            var nearCount = 0;
            var nearColumns = 0;
            var farCount = 0;
            var farColumns = 0;
            var blockerCount = 0;
            for (var y = target.height / 3; y < target.height * 2 / 3; y++)
            for (var x = target.width / 6; x < target.width * 2 / 3; x++)
            {
                var pixel = colors[y * target.width + x];
                if (x < target.width * 5 / 12)
                {
                    if (pixel.g > 64 && pixel.b > 64 && pixel.r < 64)
                    {
                        nearCount++;
                        nearColumns += x;
                    }
                    if (pixel.r - Mathf.Max(pixel.g, pixel.b) > 24) blockerCount++;
                }
                else if (pixel.g > 24)
                {
                    farCount++;
                    farColumns += x;
                }
            }
            return ((nearCount, (float)nearColumns / nearCount), (farCount, (float)farColumns / farCount), blockerCount);
        }
    }
}

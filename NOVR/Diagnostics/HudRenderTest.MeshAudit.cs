using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using NOVR.VrUi.SpecialBehavior;
using UnityEngine;
using UnityEngine.UI;

namespace NOVR.Diagnostics;

internal sealed partial class HudRenderTest
{
    private IEnumerator CaptureInstrumentMeshes(FlightHud flight, Camera camera, Camera clippedCamera, Action<bool> complete)
    {
        var report = Path.Combine(_output, "novr-instrument-meshes.txt");
        File.WriteAllText(report, "Stable pixel comparisons of generated live HUD meshes with original materials.\n");
        var passed = true;
        var timeScale = Time.timeScale;
        Time.timeScale = 0;
        try
        {
            foreach (var (name, root) in InstrumentGroups(flight))
            {
                if (name == "pitch-ladders")
                {
                    yield return CheckGroup("aircraft-pitch", root, nearPitch: false);
                    var straightAhead = camera.transform.rotation;
                    var clippedRotation = clippedCamera.transform.rotation;
                    try
                    {
                        var turn = Quaternion.Euler(0, 24, 0);
                        camera.transform.rotation = straightAhead * turn;
                        clippedCamera.transform.rotation = clippedRotation * turn;
                        yield return null;
                        yield return new WaitForEndOfFrame();
                        yield return CheckGroup("visor-pitch", root, nearPitch: true);
                    }
                    finally
                    {
                        camera.transform.rotation = straightAhead;
                        clippedCamera.transform.rotation = clippedRotation;
                    }
                    yield return null;
                    yield return new WaitForEndOfFrame();
                }
                else if (name == "bearing-tape")
                {
                    yield return CheckGroup(name, root, rootOnly: true);
                    yield return CheckGroup("aircraft-heading", root?.Find("Aircraft heading"));
                    yield return CheckGroup("view-heading-diamond", root?.Find("View bearing"));
                }
                else
                    yield return CheckGroup(name, root);
            }
        }
        finally
        {
            Time.timeScale = timeScale;
        }
        complete(passed);

        IEnumerator CheckGroup(string name, Transform? root, bool? nearPitch = null, bool rootOnly = false)
        {
            Canvas.ForceUpdateCanvases();
            var snapshots = new List<GameObject>();
            if (root != null)
            {
                var graphics = rootOnly ? root.GetComponents<Graphic>() : root.GetComponentsInChildren<Graphic>();
                foreach (var graphic in graphics)
                {
                    if (!graphic.isActiveAndEnabled || graphic.canvasRenderer.cull ||
                        graphic.canvasRenderer.GetInheritedAlpha() < .01f) continue;
                    var mesh = graphic.canvasRenderer.GetMesh();
                    if (mesh == null || mesh.vertexCount < 3) continue;
                    if (nearPitch.HasValue && graphic is not PitchLadderGraphic &&
                        IsNearPitch(root.InverseTransformPoint(graphic.transform.position)) != nearPitch.Value) continue;

                    var copy = CreateMeshComparison(graphic, mesh);
                    var copiedMesh = copy.GetComponent<MeshFilter>().sharedMesh;
                    if (nearPitch.HasValue && graphic is PitchLadderGraphic &&
                        !RestrictPitchStrokes(copiedMesh, nearPitch.Value))
                    {
                        Destroy(copiedMesh);
                        Destroy(copy);
                        continue;
                    }
                    snapshots.Add(copy);
                }
            }

            if (snapshots.Count == 0)
            {
                File.AppendAllText(report, $"{name}: no active generated meshes (root={root?.name}).\n");
                passed = false;
                yield break;
            }

            try
            {
                yield return null;
                yield return new WaitForEndOfFrame();
                var visible = CaptureScreenPixels($"instrument-mesh-{name}-visible");
                foreach (var copy in snapshots) copy.SetActive(false);
                yield return null;
                yield return new WaitForEndOfFrame();
                var hidden = CaptureScreenPixels($"instrument-mesh-{name}-hidden");
                foreach (var copy in snapshots) copy.SetActive(true);
                yield return null;
                yield return new WaitForEndOfFrame();
                var restored = CaptureScreenPixels($"instrument-mesh-{name}-restored");
                var pixels = StableColorDifferences(visible, hidden, restored);
                var bounds = snapshots[0].GetComponent<MeshRenderer>().bounds;
                foreach (var copy in snapshots) bounds.Encapsulate(copy.GetComponent<MeshRenderer>().bounds);
                File.AppendAllText(report, $"{name}: {pixels} confirmed pixels from {snapshots.Count} meshes, {bounds}.\n");
                passed &= pixels >= 4;
            }
            finally
            {
                foreach (var copy in snapshots)
                {
                    copy.SetActive(false);
                    Destroy(copy.GetComponent<MeshFilter>().sharedMesh);
                    Destroy(copy);
                }
            }
        }
    }

    private static bool RestrictPitchStrokes(Mesh mesh, bool nearPitch)
    {
        var vertices = mesh.vertices;
        var indices = mesh.GetTriangles(0);
        var selected = new List<int>(indices.Length);
        for (var i = 0; i < indices.Length; i += 3)
        {
            if (IsNearPitch(vertices[indices[i]]) != nearPitch) continue;
            selected.Add(indices[i]);
            selected.Add(indices[i + 1]);
            selected.Add(indices[i + 2]);
        }
        if (selected.Count == 0) return false;
        var bounds = new Bounds(vertices[selected[0]], Vector3.zero);
        foreach (var index in selected) bounds.Encapsulate(vertices[index]);
        mesh.SetTriangles(selected, 0, calculateBounds: false);
        mesh.bounds = bounds;
        return true;
    }

    private static bool IsNearPitch(Vector3 offset) =>
        offset.sqrMagnitude < Mathf.Pow((NOVRFlightHudBehavior.Radius + 1000f) / 2, 2);

    // Submit the exact, generated UI geometry via MeshRenderer for comparison.
    // This diagnostic never substitutes for the original CanvasRenderer check.
    private IEnumerator CaptureMeshAudit(FlightHud flight, Camera center, Action<Camera> setRenderCamera)
    {
        var report = Path.Combine(_output, "novr-mesh-audit.txt");
        var objects = new List<GameObject>();
        var uniqueMeshes = new List<Mesh>();
        GameObject? nearest = null;
        var nearestDistance = float.PositiveInfinity;
        Canvas.ForceUpdateCanvases();

        foreach (var graphic in flight.GetComponentsInChildren<Graphic>())
        {
            if (!graphic.isActiveAndEnabled || graphic.canvasRenderer.cull ||
                graphic.canvasRenderer.GetInheritedAlpha() < .01f) continue;
            var mesh = graphic.canvasRenderer.GetMesh();
            if (mesh == null || mesh.vertexCount < 3) continue;
            var copy = CreateMeshComparison(graphic, mesh!);
            copy.name = $"Diagnostic mesh {graphic.name}";
            objects.Add(copy);
            var submitted = copy.GetComponent<MeshFilter>().sharedMesh;
            uniqueMeshes.Add(submitted);
            if (copy.layer != (int)LayerHelper.GetVrUiLayer()) continue;
            var worldCenter = copy.transform.TransformPoint(submitted.bounds.center);
            var view = center.WorldToViewportPoint(worldCenter);
            var distance = Vector3.Distance(center.transform.position, worldCenter);
            if (view.z > 0 && view.x > .15f && view.x < .85f && view.y > .15f && view.y < .85f &&
                distance < nearestDistance)
            {
                nearestDistance = distance;
                nearest = copy;
            }
        }

        var eye = new GameObject("Synthetic NOVR eye", typeof(Camera)).GetComponent<Camera>();
        eye.CopyFrom(center);
        eye.enabled = false;
        try
        {
            yield return null;
            yield return new WaitForEndOfFrame();
            var visible = CaptureScreenPixels("mesh-audit-hud-visible");
            foreach (var item in objects) item.SetActive(false);
            yield return null;
            yield return new WaitForEndOfFrame();
            var hidden = CaptureScreenPixels("mesh-audit-hud-hidden");
            foreach (var item in objects) item.SetActive(true);
            yield return null;
            yield return new WaitForEndOfFrame();
            var restored = CaptureScreenPixels("mesh-audit-hud-restored");
            var count = StableColorDifferences(visible, hidden, restored);
            File.WriteAllText(report, $"Direct diagnostic meshes: {objects.Count}. Stable changed pixels: {count}.\n");

            foreach (var item in objects) item.SetActive(item == nearest);
            setRenderCamera(eye);
            if (nearest != null)
                yield return MeasureEyeDisparity(nearest, nearestDistance, "hud-graphic");

            if (nearest != null) nearest.SetActive(false);
            var control = GameObject.CreatePrimitive(PrimitiveType.Quad);
            control.name = "Near eye calibration mesh";
            control.layer = (int)LayerHelper.GetVrUiLayer();
            var near = VrUi.SpecialBehavior.NOVRFlightHudBehavior.Radius;
            control.transform.SetPositionAndRotation(center.transform.position + center.transform.forward * near, center.transform.rotation);
            control.transform.localScale = Vector3.one * .15f;
            var material = new Material(Shader.Find("Sprites/Default")) { color = Color.cyan };
            control.GetComponent<Renderer>().sharedMaterial = material;
            try
            {
                yield return MeasureEyeDisparity(control, near, "calibration");
            }
            finally
            {
                Destroy(control);
                Destroy(material);
            }

            IEnumerator MeasureEyeDisparity(GameObject subject, float distance, string label)
            {
                const float halfIpd = .032f;
                var bounds = subject.GetComponent<MeshRenderer>().bounds;
                eye.transform.SetPositionAndRotation(center.transform.position - center.transform.right * halfIpd, center.transform.rotation);
                yield return null;
                yield return new WaitForEndOfFrame();
                var left = CaptureScreenPixels($"mesh-audit-{label}-left");
                var leftX = eye.WorldToViewportPoint(bounds.center).x;
                eye.transform.SetPositionAndRotation(center.transform.position + center.transform.right * halfIpd, center.transform.rotation);
                yield return null;
                yield return new WaitForEndOfFrame();
                var right = CaptureScreenPixels($"mesh-audit-{label}-right");
                var rightX = eye.WorldToViewportPoint(bounds.center).x;

                subject.SetActive(false);
                yield return null;
                yield return new WaitForEndOfFrame();
                var background = CaptureScreenPixels($"mesh-audit-{label}-background");
                var measuredLeft = PixelCenterX(left, background, Screen.width, Screen.height, leftX);
                var measuredRight = PixelCenterX(right, background, Screen.width, Screen.height, rightX);
                var expected = (leftX - rightX) * Screen.width;
                var measured = measuredLeft - measuredRight;
                File.AppendAllText(report, $"{label}, {subject.name} at {distance:F2} m: expected {expected:F2} px, " +
                    $"measured {measured:F2} px, matches within one pixel={Mathf.Abs(expected - measured) <= 1}.\n");
            }
        }
        finally
        {
            setRenderCamera(center);
            foreach (var item in objects) Destroy(item);
            foreach (var mesh in uniqueMeshes) Destroy(mesh);
            Destroy(eye.gameObject);
        }
    }

    private static float PixelCenterX(Color32[] frame, Color32[] background, int width, int height, float expected)
    {
        if (frame.Length != background.Length || frame.Length != width * height) return float.NaN;
        var center = Mathf.RoundToInt(expected * width);
        var weight = 0;
        long total = 0;
        for (var y = 0; y < height; y++)
        for (var x = Mathf.Max(0, center - 50); x < Mathf.Min(width, center + 51); x++)
        {
            var i = y * width + x;
            int delta = Difference(frame[i], background[i]);
            if (delta < 24) continue;
            weight += delta;
            total += (long)x * delta;
        }
        return weight == 0 ? float.NaN : (float)total / weight;
    }
}

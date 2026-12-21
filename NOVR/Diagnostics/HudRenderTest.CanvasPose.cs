using System;
using System.Collections;
using System.IO;
using UnityEngine;
using UnityEngine.UI;

namespace NOVR.Diagnostics;

internal sealed partial class HudRenderTest
{
    // Move a child within a world canvas at the same stage as late visor
    // updates. Evaluate the rendered centroid against both possible poses.
    private IEnumerator CheckLateCanvasPose(WaitForEndOfFrame end)
    {
        var display = VrUi.HudLayerRendering.GetRunningDisplay();
        if (display == null) { _surveyFailure = "Missing XR display for canvas pose"; yield break; }
        var camera = APIBus.CockpitHudCamera;
        var canvas = new GameObject("NOVR pose check",typeof(RectTransform),typeof(Canvas)).GetComponent<Canvas>();
        canvas.renderMode = RenderMode.WorldSpace;
        canvas.worldCamera = camera;
        canvas.sortingOrder = 31000;
        var marker = new GameObject("Pose marker",typeof(RectTransform),typeof(Image)).GetComponent<Image>();
        marker.transform.SetParent(canvas.transform,false);
        marker.rectTransform.sizeDelta = Vector2.one * .16f;
        marker.color = Color.magenta;
        marker.raycastTarget = false;
        LayerHelper.SetLayerRecursive(canvas.transform,LayerHelper.GetVrUiLayer());
        float x = -.5f;
        int applied = -1;
        void Pose()
        {
            canvas.transform.SetPositionAndRotation(camera.transform.position + camera.transform.forward*4,camera.transform.rotation);
            marker.rectTransform.localPosition = new Vector3(x,0,0);
            applied = Time.frameCount;
        }
        Application.onBeforeRender += Pose;
        try
        {
            using var log = File.CreateText(Path.Combine(_output,"canvas-pose.csv"));
            log.WriteLine("step,eye,expectedX,otherX,expectedY");
            for (int i=0;i<6;i++) yield return end;
            for (int i=0;i<4;i++)
            {
                if (i>0) x = -x;
                yield return end;
                if (applied != Time.frameCount) { _surveyFailure = "Missing before-render marker update"; yield break; }
                for (int eye=0;eye<2;eye++)
                {
                    display.GetRenderPass(eye,out var pass);
                    pass.GetRenderParameter(camera,0,out var data);
                    var vp = data.projection * data.view;
                    var now = vp.MultiplyPoint(marker.transform.position);
                    var other = vp.MultiplyPoint(canvas.transform.TransformPoint(-x,0,0));
                    log.WriteLine(FormattableString.Invariant($"{i},{eye},{now.x},{other.x},{now.y}"));
                    SaveEye(display,eye,$"pose{i}");
                }
            }
        }
        finally
        {
            Application.onBeforeRender -= Pose;
            Destroy(canvas.gameObject);
        }
    }
}

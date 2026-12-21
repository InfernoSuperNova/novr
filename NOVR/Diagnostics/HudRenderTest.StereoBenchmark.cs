using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.Universal;

namespace NOVR.Diagnostics;

internal sealed partial class HudRenderTest
{
    // Invoke the whole stock stack twice in one URP frame. This is a load proxy:
    // both views resolve to the window, without XR shader variants or a compositor.
    private sealed class StereoBenchmark : ScriptableRenderPass, IDisposable
    {
        private const string PatchId = "novr.diagnostics.perf.stereo";
        private static Camera? _main;
        private readonly Camera _cockpit;
        private readonly Camera _post;
        private readonly Harmony _patch = new(PatchId);
        private int _frame = -1;
        private int _eyes, _cockpits, _posts;
        private Matrix4x4 _originalView, _originalProjection;
        private Camera? _adjusted;
        private float _firstX;
        private bool _valid;
        internal float Separation { get; private set; }
        internal bool Complete => _frame == Time.frameCount && _valid && _eyes == 2 && _cockpits == 2 && _posts == 2;
        public override string ToString() => $"views {_eyes}/{_cockpits}/{_posts}, baseline {Separation:F4}m, valid {_valid}";

        internal StereoBenchmark(Camera main)
        {
            _main = main;
            var stack = main.GetUniversalAdditionalCameraData().cameraStack;
            _cockpit = stack.Find(c => c != null && c.name == "cockpitRenderer");
            _post = stack.Find(c => c != null && c.name == "postProcessingRenderer");
            renderPassEvent = RenderPassEvent.BeforeRenderingOpaques;
            var render = AccessTools.Method(typeof(UniversalRenderPipeline), "Render",
                new[] { typeof(ScriptableRenderContext), typeof(List<Camera>) });
            _patch.Patch(render, prefix: new HarmonyMethod(typeof(StereoBenchmark), nameof(Duplicate)));
            RenderPipelineManager.beginCameraRendering += Begin;
            RenderPipelineManager.endCameraRendering += End;
        }

        // URP snapshots Count before beginContextRendering, so insert before Render.
        private static void Duplicate(List<Camera> cameras)
        {
            var index = cameras.IndexOf(_main!);
            if (index >= 0) cameras.Insert(index, _main!);
        }

        private void Begin(ScriptableRenderContext context, Camera camera)
        {
            if (camera != _main && camera != _cockpit && camera != _post) return;
            if (_frame != Time.frameCount)
            {
                _frame = Time.frameCount;
                _eyes = _cockpits = _posts = 0;
                _valid = true;
            }
            if (camera == _main) _eyes++;
            else if (camera == _cockpit) _cockpits++;
            else _posts++;
            _adjusted = camera;
            _originalView = camera.worldToCameraMatrix;
            _originalProjection = camera.projectionMatrix;
            var view = _originalView;
            view.m03 += _eyes == 1 ? .032f : -.032f;
            camera.worldToCameraMatrix = view;
            camera.projectionMatrix = Matrix4x4.Perspective(90f, camera.aspect, camera.nearClipPlane, camera.farClipPlane);
            camera.GetUniversalAdditionalCameraData().scriptableRenderer.EnqueuePass(this);
        }

        public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
        {
            var data = frameData.Get<UniversalCameraData>();
            var view = data.GetViewMatrix();
            _valid &= Mathf.Abs(data.GetProjectionMatrix().m11 - 1) < .001f;
            if (data.camera != _main) return;
            if (_eyes == 1) _firstX = view.m03;
            else
            {
                Separation = _firstX - view.m03;
                _valid &= Mathf.Abs(Separation - .064f) < .002f;
            }
        }

        private void End(ScriptableRenderContext context, Camera camera)
        {
            if (camera != _adjusted) return;
            camera.ResetWorldToCameraMatrix();
            camera.ResetProjectionMatrix();
            if (camera.worldToCameraMatrix != _originalView) camera.worldToCameraMatrix = _originalView;
            if (camera.projectionMatrix != _originalProjection) camera.projectionMatrix = _originalProjection;
            _adjusted = null;
        }

        public void Dispose()
        {
            RenderPipelineManager.beginCameraRendering -= Begin;
            RenderPipelineManager.endCameraRendering -= End;
            _patch.UnpatchSelf();
            _main = null;
        }
    }
}

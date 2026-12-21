using System.Reflection;
using HarmonyLib;
using NuclearOption.Effects.VolumetricClouds;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.Universal;

namespace NOVR.VrCamera;

// Both eyes trace from the midpoint, clipped against their own scene depth.
// Reconstruction skips redundant right rays only where both eyes see sky.
internal static class MonoCloudTrial
{
    private static object? _pass;
    private static Camera? _camera;
    private static Matrix4x4 _projection;
    private static int _ready = -1, _eye = -1;
    private static bool? _reported;
    private static bool _packed;
    private static int _centerFrame = -1;
    private static Vector3 _restorePosition, _center;
    private static Matrix4x4 _original, _centered;
    private static readonly int CameraId = Shader.PropertyToID("_WorldSpaceCameraPos");
    private static readonly int InverseId = Shader.PropertyToID("unity_MatrixInvVP");
    internal static bool Centering => _centerFrame == Time.frameCount;
    internal static Matrix4x4 Centered => _centered;
    internal static Vector3 LastOrigin => _center;
    internal static int Pairs { get; private set; }
    internal static int LastPair { get; private set; } = -1;
    internal static bool Requested => ModConfiguration.Instance?.MonoClouds.Value == true;

    internal static void Release()
    {
        _draw = -1;
        _centerFrame = _ready = _eye = -1;
        _camera = null;
        _pass = null;
        _reported = null;
    }

    private static readonly System.Type PassType = AccessTools.Inner(typeof(VolumetricCloudFeature), "CloudPass");

    [HarmonyPatch]
    private static class Scope
    {
        private static MethodBase TargetMethod() => AccessTools.Method(PassType,"RecordRenderGraph");
        private static void Prefix(object __instance, ContextContainer __1)
        {
            _eye = -1;
            if (!Requested ||
                CameraStateManager.cameraMode != CameraMode.cockpit ||
                SystemInfo.graphicsDeviceType != GraphicsDeviceType.Direct3D11) return;
            var view = __1.Get<UniversalCameraData>();
            if (!view.xr.enabled || view.xr.singlePassEnabled || view.camera != APIBus.MainCamera ||
                view.camera.targetTexture != null || !CloudController.Accepts(view)) return;
            var rotation = view.GetViewMatrix();
            rotation.m03 = rotation.m13 = rotation.m23 = 0;
            var projection = view.GetProjectionMatrix() * rotation;
            int side = view.cameraTargetDescriptor.width / 4;
            if (view.xr.multipassId == 0)
            {
                _ready = -1;
                _centerFrame = -1;
                var display = VrUi.HudLayerRendering.GetRunningDisplay();
                if (display == null || display.GetRenderPassCount() != 2) return;
                display.GetRenderPass(1, out var right);
                if (right.GetRenderParameterCount() != 1) return;
                right.GetRenderParameter(view.camera, 0, out var other);
                var r = other.view;
                Vector3 rightPos = r.inverse.GetColumn(3);
                r.m03 = r.m13 = r.m23 = 0;
                var rightProjection = other.projection * r;
                for (int i = 0; i < 16; i++)
                    if (!(Mathf.Abs(rightProjection[i] - projection[i]) <= 1e-5f)) return;
                var pose = view.GetViewMatrix().inverse;
                _restorePosition = pose.GetColumn(3);
                var separation = Vector3.Distance(_restorePosition, rightPos);
                if (!(separation > .01f && separation < .2f)) return;
                _center = (_restorePosition + rightPos) * .5f;
                var invProjection = GL.GetGPUProjectionMatrix(view.GetProjectionMatrix(), true).inverse;
                _original = pose * invProjection;
                pose.SetColumn(3, new Vector4(_center.x, _center.y, _center.z, 1));
                _centered = pose * invProjection;
                _centerFrame = Time.frameCount;
                _pass = __instance;
                _camera = view.camera;
                _projection = projection;
                _eye = 0;
                _side = side;
                return;
            }
            if (_ready != Time.frameCount || !ReferenceEquals(__instance,_pass) || _camera != view.camera ||
                _side != side || _packed != CloudReconstruction.Enabled) return;
            for (int i = 0; i < 16; i++)
                if (!(Mathf.Abs(_projection[i] - projection[i]) <= 1e-5f)) return;
            var rightPose = view.GetViewMatrix().inverse;
            _restorePosition = rightPose.GetColumn(3);
            _original = rightPose * GL.GetGPUProjectionMatrix(view.GetProjectionMatrix(), true).inverse;
            _centerFrame = Time.frameCount;
            _eye = 1;
        }
        private static void Finalizer()
        {
            _eye = -1;
            _centerFrame = -1;
        }
    }

    private static int _side;
    private static int _draw = -1;

    // The URP multipass camera globals are eye-specific. Limit the
    // midpoint to the raymarch, leaving the composite in eye space.
    [HarmonyPatch]
    private static class Midpoint
    {
        private static MethodBase TargetMethod() => AccessTools.Method(PassType, "ExecuteRaymarch");
        private static void Prefix(RasterGraphContext __1, out bool __state)
        {
            __state = _draw == Time.frameCount;
            if (!__state) return;
            _draw = -1;
            __1.cmd.SetGlobalVector(CameraId, _center);
            if (!_packed || CloudReconstruction.FullGrid) __1.cmd.SetGlobalMatrix(InverseId, _centered);
        }

        private static void Postfix(RasterGraphContext __1, bool __state)
        {
            if (!__state) return;
            __1.cmd.SetGlobalVector(CameraId, _restorePosition);
            if (!_packed || CloudReconstruction.FullGrid) __1.cmd.SetGlobalMatrix(InverseId, _original);
            if (_drawEye == 0)
            {
                _ready = Time.frameCount;
                return;
            }
            _ready = -1;
            Pairs++;
            LastPair = Time.frameCount;
            if (_reported == _packed) return;
            _reported = _packed;
            Debug.Log($"[NOVR.Cloud] Midpoint {_side}x{_side}, packed={_packed}, fixed={CloudReconstruction.FixedSamples}, per-eye depth");
        }
    }

    private static int _drawEye;

    [HarmonyPatch]
    private static class Raymarch
    {
        private static MethodBase TargetMethod() => AccessTools.Method(PassType, "RecordRaymarchPass");

        private static void Prefix(RenderGraph __0, TextureHandle __1)
        {
            int eye = _eye;
            _eye = -1; // Only the first stock draw, never diagnostic rerenders.
            if (eye < 0) return;
            var desc = __0.GetTextureDesc(__1);
            if (!CloudReconstruction.Packed && desc.scale != Vector2.one * .25f) return;
            if (desc.dimension != TextureDimension.Tex2D ||
                desc.colorFormat != UnityEngine.Experimental.Rendering.GraphicsFormat.R16G16B16A16_SFloat ||
                desc.msaaSamples != MSAASamples.None) return;
            _packed = CloudReconstruction.Packed;
            _drawEye = eye;
            _draw = Time.frameCount;
        }
    }
}

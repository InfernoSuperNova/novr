using System;
using System.Collections.Generic;
using System.IO;
using HarmonyLib;
using NuclearOption.Effects;
using UnityEngine;

namespace NOVR.Diagnostics;

internal sealed partial class HudRenderTest
{
    private static bool StereoDetail => ModConfiguration.Instance.StereoVegetation.Value;
    private static int StereoDetailFrames => VrCamera.StereoVegetationPatch.AppliedFrames;

    // Store the game's GPU culling inputs during the flight. Defer all ray
    // tests until after timing. No changes to the camera or the tree draws.
    private sealed class DetailSurvey
    {
        private readonly List<Vector4> _planes = new(6);
        private readonly Vector4[] _history;
        private readonly Matrix4x4[] _views;
        private readonly Vector3[] _eyes;
        private int _count;

        internal DetailSurvey(int capacity)
        {
            _history = new Vector4[capacity * 6];
            _views = new Matrix4x4[capacity * 2];
            _eyes = new Vector3[capacity * 2];
        }

        internal void Record(BenchmarkTargetProbe probe)
        {
            Shader.GetGlobalVectorArray(ShaderGlobalManager.ID_Global_FrustumPlanes, _planes);
            if (_planes.Count != 6) throw new InvalidOperationException("Missing GPU detail planes");
            _planes.CopyTo(_history, _count * 6);
            int i = _count++ * 2;
            _views[i] = probe.LeftVP;
            _views[i+1] = probe.RightVP;
            _eyes[i] = probe.LeftEye;
            _eyes[i+1] = probe.RightEye;
        }

        internal void Save(string directory)
        {
            using var log = File.CreateText(Path.Combine(directory, "detail-rays.csv"));
            var trees = (TreeRenderer[])AccessTools.Field(typeof(DetailRenderer), "treeRenderers").GetValue(DetailRenderer.i);
            float range = float.PositiveInfinity, radius = 0;
            foreach (var tree in trees)
            {
                float r = (float)AccessTools.Field(typeof(TreeRenderer), "viewRadius").GetValue(tree) * tree.TreeRangeMultiplier;
                float m = (float)AccessTools.Field(typeof(TreeRenderer), "meshRadius").GetValue(tree);
                log.WriteLine(FormattableString.Invariant($"# range={r} radius={m}"));
                range = Mathf.Min(range, r);
                radius = Mathf.Max(radius, m);
            }
            if (float.IsInfinity(range) || float.IsNaN(range) || range <= radius) throw new InvalidOperationException("No tree range");
            log.WriteLine("frame,eye,left,right,bottom,top,missed,downwardMissed,worstMetres");
            var misses = new int[4];
            for (int i = 0; i < _count * 2; i++)
            {
                var inv = _views[i].inverse;
                var origin = _eyes[i];
                int missed = 0, down = 0;
                float worst = 0;
                Array.Clear(misses, 0, misses.Length);
                for (int y = 0; y < 64; y++)
                for (int x = 0; x < 64; x++)
                {
                    var p = inv.MultiplyPoint(new Vector3((x+.5f)/32-1, (y+.5f)/32-1, .99f));
                    var ray = (p-origin).normalized;
                    Vector4 point = origin + ray * (.9f * range);
                    point.w = 1;
                    bool outside = false;
                    for (int k = 0; k < 4; k++)
                    {
                        float gap = -Vector4.Dot(_history[i/2*6+k], point) - radius;
                        if (gap <= 0) continue;
                        worst = Mathf.Max(worst, gap);
                        misses[k]++;
                        outside = true;
                    }
                    if (!outside) continue;
                    missed++;
                    if (ray.y < 0) down++;
                }
                log.WriteLine(FormattableString.Invariant($"{i/2},{i%2},{misses[0]},{misses[1]},{misses[2]},{misses[3]},{missed},{down},{worst:F2}"));
            }
        }
    }
}

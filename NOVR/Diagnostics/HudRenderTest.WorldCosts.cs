using System;
using System.Collections.Generic;
using System.IO;
using HarmonyLib;
using NuclearOption.Effects;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using NOVR.VrCamera;

namespace NOVR.Diagnostics;

internal sealed partial class HudRenderTest
{
    // A single omission between adjacent complete frames. Measures the net
    // opaque pass change, including any newly exposed surfaces.
    private sealed class WorldCosts : IDisposable
    {
        private readonly Harmony _patch = new("novr.diagnostics.world-costs");
        private readonly List<MeshRenderer> _terrain = new(), _scenery = new(), _solar = new(), _hidden = new();
        private readonly StreamWriter _log;
        private readonly SceneryPartitionTrial? _split;
        private readonly int _start = Time.frameCount + 1;
        private static readonly string[] Groups = { "near","far","scenery","solar","trees","placebo" };
        private string _group = "full";
        private bool _done;
        private readonly bool _depth = Environment.GetEnvironmentVariable("NOVR_WORLD_COSTS") == "depth";
        private readonly List<(MeshRenderer tile, Material material, int pass)> _near = new();
        private int _eyes;

        private bool DrawDepth(RasterCommandBuffer cmd, UniversalCameraData data)
        {
            if (_group != "depth" || data.camera != APIBus.MainCamera) return true;
            foreach (var (tile,material,pass) in _near)
                cmd.DrawRenderer(tile,material,0,pass);
            _eyes |= 1 << data.xr.multipassId;
            return true;
        }

        internal WorldCosts(string directory)
        {
            foreach (var r in FindObjectsByType<MeshRenderer>(FindObjectsSortMode.None))
            {
                if (!r.enabled || r.forceRenderingOff || r.gameObject.layer != 6) continue;
                if (r.name == "NOVR terrain tile") _terrain.Add(r);
                else if (r.name == "NOVR scenery tile") _scenery.Add(r);
                else if (r.TryGetComponent<MeshFilter>(out var f) && f.sharedMesh &&
                         f.sharedMesh.name == "terrain_inland1_solarfarm1") _solar.Add(r);
            }
            if (_terrain.Count != 558 || _scenery.Count != 193 || (!_depth && _solar.Count != 1))
                throw new InvalidOperationException($"Unexpected world sets {_terrain.Count}/{_scenery.Count}/{_solar.Count}");
            if (Environment.GetEnvironmentVariable("NOVR_WORLD_COSTS") == "solar")
            {
                _split = new SceneryPartitionTrial();
                using var report = File.CreateText(Path.Combine(directory,"solar-partition.txt"));
                var mesh = _solar[0].GetComponent<MeshFilter>().sharedMesh;
                report.WriteLine($"vertices={mesh.vertexCount} stride={mesh.GetVertexBufferStride(0)} submeshes={mesh.subMeshCount} propertyBlock={_solar[0].HasPropertyBlock()}");
                _split.Add(_solar[0],report);
            }
            _log = File.CreateText(Path.Combine(directory,"world-costs.csv"));
            _log.WriteLine("frame,group,hidden,trees,yaw");
            _patch.Patch(AccessTools.Method(typeof(TreeRenderer),"Render"),
                prefix:new HarmonyMethod(typeof(HudRenderTest),nameof(TreeDrawProbe)));
            _treeDrawCalls = 0;
            if (_depth)
            {
                if (CockpitOcclusionPatch.Diagnostic != null) throw new InvalidOperationException("Conflicting depth trial");
                CockpitOcclusionPatch.Diagnostic = DrawDepth;
            }
        }

        internal void Advance(Vector3 forward)
        {
            int n = Time.frameCount - _start;
            if (n % 30 > 2 || n / 30 >= 42) return;
            if (_treeDrawCalls == 0 || (_group == "trees") != _omitTreeDraw)
                throw new InvalidOperationException("Tree submission was not observed");
            if (_split != null && (!_split.Valid(_group == "split") || _solar[0].forceRenderingOff != (_group == "split")))
                throw new InvalidOperationException("Solar state changed");
            if (_eyes != (_group == "depth" ? 3 : 0)) throw new InvalidOperationException("Missing depth pair");
            float yaw = Mathf.Atan2(forward.x,forward.z)*Mathf.Rad2Deg;
            _log.WriteLine(FormattableString.Invariant($"{Time.frameCount},{_group},{_hidden.Count},{_treeDrawCalls},{yaw:F3}"));
            _treeDrawCalls = 0;
            Restore();
            if (n % 30 != 0) return;
            int block = n / 30;
            if (_depth)
            {
                if (block % 4 == 0) { _group = "placebo"; return; }
                _group = "depth";
                _near.Clear();
                foreach (var r in _terrain)
                {
                    var m = r.sharedMaterial;
                    if (m.shader.name != "Shader Graphs/TerrainShader2") continue;
                    int pass = m.FindPass("DepthOnly");
                    if (pass < 0 || !m.GetShaderPassEnabled("DepthOnly"))
                        throw new InvalidOperationException("Missing terrain depth pass");
                    _near.Add((r,m,pass));
                }
                if (_near.Count == 0) throw new InvalidOperationException("No near tiles");
                return;
            }
            if (_split != null)
            {
                if (block % 4 == 0) { _group = "placebo"; return; }
                _group = "split";
                _hidden.Add(_solar[0]);
                _solar[0].forceRenderingOff = true;
                _split.Apply(true);
                return;
            }
            _group = Groups[(block + block/Groups.Length) % Groups.Length];
            if (_group == "trees") _omitTreeDraw = true;
            if (_group is "trees" or "placebo") return;
            var targets = _group == "solar" ? _solar : _group == "scenery" ? _scenery : _terrain;
            foreach (var r in targets)
            {
                if (!r || !r.enabled || r.forceRenderingOff) throw new InvalidOperationException("Lost world renderer");
                if (targets == _terrain)
                {
                    var shader = r.sharedMaterial.shader.name;
                    if (shader is not ("Shader Graphs/TerrainShader2" or "Universal Render Pipeline/Lit"))
                        throw new InvalidOperationException(shader);
                    if ((shader == "Shader Graphs/TerrainShader2") != (_group == "near")) continue;
                }
                _hidden.Add(r);
                r.forceRenderingOff = true;
            }
            if (_hidden.Count == 0) throw new InvalidOperationException("Empty world group");
        }

        private void Restore()
        {
            if (_group == "split") _split!.Apply(false);
            _eyes = 0;
            _omitTreeDraw = false;
            foreach (var r in _hidden) if (r) r.forceRenderingOff = false;
            _hidden.Clear();
            _group = "full";
        }

        public void Dispose()
        {
            if (_done) return;
            _done = true;
            Restore();
            if (_depth) CockpitOcclusionPatch.Diagnostic = null;
            _split?.Dispose();
            _patch.UnpatchSelf();
            _log.Dispose();
        }
    }
}

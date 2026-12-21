using System;
using System.IO;
using HarmonyLib;
using NuclearOption.Effects;
using UnityEngine;
using UnityEngine.Rendering;

namespace NOVR.Diagnostics;

// Test whether tree cutouts can reject ground shading without a second
// depth draw. Keep the stock forward shader and its MSAA coverage.
internal sealed class TreeOrderTrial : IDisposable
{
    private readonly Material _material;
    private readonly int _original, _early;

    internal TreeOrderTrial(string output)
    {
        var trees = (TreeRenderer[])AccessTools.Field(typeof(DetailRenderer), "treeRenderers").GetValue(DetailRenderer.i);
        if (trees.Length != 1) throw new InvalidOperationException("Expected one tree batch");
        _material = (Material)AccessTools.Field(typeof(TreeRenderer), "material").GetValue(trees[0]);
        _original = _material.rawRenderQueue;
        var ground = Array.Find(Resources.FindObjectsOfTypeAll<Material>(),
            m => m.shader.name == "Shader Graphs/TerrainShader2");
        if (!ground || _material.renderQueue > (int)RenderQueue.GeometryLast)
            throw new InvalidOperationException("Expected opaque terrain and trees");
        _early = ground.renderQueue - 1;
        File.WriteAllText(Path.Combine(output, "tree-order.txt"),
            $"tree={_material.renderQueue} raw={_original} ground={ground.renderQueue} trial={_early}\n");
    }

    internal void Apply(bool active) => _material.renderQueue = active ? _early : _original;
    internal bool Valid(bool active) => _material.rawRenderQueue == (active ? _early : _original);
    public void Dispose() => Apply(false);
}

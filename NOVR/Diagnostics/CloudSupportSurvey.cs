using System;
using System.IO;
using System.Collections.Generic;
using UnityEngine.Rendering.Universal;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;
using NuclearOption.Effects.VolumetricClouds;

namespace NOVR.Diagnostics;

// Offline estimate of the stock shader's early branch before shape sampling.
// This is not a bound on haze, illumination, flythrough or the final RGBA.
internal static class CloudSupportSurvey
{
    private const int Bands = 16;

    internal static void Save(string directory, Camera main, Matrix4x4 left, Matrix4x4 right,
        Vector3 leftEye, Vector3 rightEye, int width, int height)
    {
        var renderer = main.GetUniversalAdditionalCameraData().scriptableRenderer;
        var features = (List<ScriptableRendererFeature>)AccessTools.Property(typeof(ScriptableRenderer), "rendererFeatures").GetValue(renderer);
        var feature = features.Find(f => f is VolumetricCloudFeature && f.isActive);
        var quality = (VolumetricCloudQualitySettings)AccessTools.Field(typeof(VolumetricCloudFeature), "qualitySettings").GetValue(feature);
        if (quality == null || quality.maxRaymarchStride != 8 || quality.maxRaymarchSteps != 1024 ||
            quality.rayStep != 30 || quality.renderScale != .25f || quality.renderDistance <= 0)
            throw new InvalidOperationException("Adaptive survey requires stock High cloud settings");
        var pass = AccessTools.Field(typeof(VolumetricCloudFeature), "cloudPass").GetValue(feature);
        var properties = (MaterialPropertyBlock)AccessTools.Field(pass.GetType(), "raymarchProperties").GetValue(pass);
        var flythrough = properties.GetVector("_VC_FlythroughParams").z;
        var fog = properties.GetVector("_VC_FogParams").x;
        var viewport = properties.GetVector("_VC_CloudViewportSize");
        var size = new Vector2Int(Mathf.RoundToInt(width * quality.renderScale), Mathf.RoundToInt(height * quality.renderScale));
        if (viewport.x != size.x || viewport.y != size.y ||
            properties.GetFloat("_VC_MaxDistance") != quality.renderDistance ||
            properties.GetFloat("_VC_RayStep") != quality.rayStep ||
            properties.GetInt("_VC_MaxRaymarchStride") != quality.maxRaymarchStride ||
            properties.GetInt("_VC_MaxRaymarchSteps") != quality.maxRaymarchSteps)
            throw new InvalidOperationException("Unexpected cloud material properties");
        var level = LevelInfo.i;
        var settings = level.volumetricCloudSettings;
        var generation = settings.generation;
        var macro = generation.macroField;
        var lut = (Texture2D)AccessTools.Field(typeof(VolumetricCloudGenerationSettings), "profileLut").GetValue(generation);
        var weather = level.GetVolumetricCloudWeather();
        using var log = File.CreateText(Path.Combine(directory, "cloud-support.txt"));
        log.WriteLine($"weather={level.conditions} coverage={weather.baseCoverage}/{weather.tallCoverage} thickness={weather.thickness} " +
            $"macro={macro.width}x{macro.height} {macro.graphicsFormat} {macro.wrapMode} {macro.filterMode} period={generation.macroHorizontalPeriod} " +
            $"profile={lut.width} {lut.wrapMode} {lut.filterMode}");
        if (macro.wrapModeU != TextureWrapMode.Repeat || macro.wrapModeV != TextureWrapMode.Repeat ||
            lut.height != 1 || lut.wrapModeU != TextureWrapMode.Clamp || weather.thickness <= 0)
            throw new InvalidOperationException("Unexpected cloud sampler or weather");
        var read = AsyncGPUReadback.Request(macro, 0, TextureFormat.RGBAFloat);
        read.WaitForCompletion();
        if (read.hasError) throw new InvalidOperationException("Macro readback failed");
        var pixels = read.GetData<Color>().ToArray();
        if (pixels.Length != macro.width * macro.height) throw new InvalidOperationException("Invalid macro size");
        var profile = lut.GetPixels();
        var origin = Datum.originPosition + Vector3.up * (level.cloudHeight - 250);
        var drift = level.volumetricCloudOffset;
        origin += new Vector3(drift.x, 0, drift.y);
        log.WriteLine($"viewport={size} distance={quality.renderDistance} spacing={quality.rayStep} steps={quality.maxRaymarchSteps} stride={quality.maxRaymarchStride}");
        log.WriteLine($"flythrough={flythrough} fog={fog}");
        if (flythrough <= .0001f && fog <= 0) throw new InvalidOperationException("Expected aligned cockpit sampling");
        foreach (int n in new[] { 64, 128 })
        {
            if (macro.width % n != 0 || macro.height % n != 0) continue;
            var columns = Maxima(pixels, macro.width, macro.height, n, n, true);
            var heights = Maxima(profile, lut.width, 1, Bands, 1, false);
            var grid = new ushort[columns.Length];
            int empty = 0, full = 0;
            for (int i = 0; i < columns.Length; i++)
            {
                // Upper bound both channels independently. For a base in [0,1]
                // the smallest possible exponent yields the largest blend.
                float coverage = Mathf.Clamp01(Mathf.Clamp01(columns[i].x + 2*weather.baseCoverage - 1) /
                    Mathf.Max(Mathf.Clamp01(2*weather.baseCoverage), .0001f));
                float tall = Mathf.Min(coverage, Mathf.Clamp01(columns[i].y + 2*weather.tallCoverage - 1));
                for (int j = 0; j < Bands; j++)
                {
                    var h = heights[j];
                    float blend = Mathf.Pow(tall, 1 + 2f*j/Bands);
                    float upper = h.x + Mathf.Max(0, h.y-h.x)*blend - .65f*(1-coverage);
                    if (!(upper < -.001f)) continue;
                    grid[i] |= (ushort)(1 << j);
                    empty++;
                }
                if (grid[i] == ushort.MaxValue) full++;
            }
            log.WriteLine($"grid={n} cell={generation.macroHorizontalPeriod/n}m bands={Bands} allEmptyColumns={full}/{grid.Length} emptyCells={empty}/{grid.Length*Bands}");
            // Private benchmark inputs only. Keep the game textures in the
            // isolated run directory alongside the other readbacks.
            if (n == 128 && macro.width == n && macro.height == n && profile.Length == 64)
            {
                using var output = new BinaryWriter(File.Create(Path.Combine(directory, "support.bin")));
                void Write3(Vector3 v) { output.Write(v.x); output.Write(v.y); output.Write(v.z); }
                void WriteView(Matrix4x4 vp, Vector3 eye)
                {
                    Write3(vp.GetRow(0));
                    Write3(vp.GetRow(1));
                    Write3(vp.GetRow(3));
                    Write3(eye - origin);
                    Write3(eye - (Vector3)properties.GetVector("_VC_OriginOffset"));
                }
                output.Write(0x3352434e);
                output.Write(size.x);
                output.Write(size.y);
                output.Write(quality.renderDistance * 1f);
                output.Write(weather.thickness);
                output.Write(generation.macroHorizontalPeriod);
                Write3(properties.GetVector("_VC_DensitySupportParams"));
                float haze = properties.GetFloat("_VC_WeatherHazeDensity");
                float hazeEnd = properties.GetVector("_VC_WeatherHazeDistances").y;
                float fogTop = properties.GetVector("_VC_FogParams").y;
                log.WriteLine($"haze={haze} hazeEnd={hazeEnd} fogTop={fogTop}");
                float overlap = properties.GetFloat("_VC_WeatherHazeCloudOverlap");
                log.WriteLine($"hazeOverlap={overlap}");
                output.Write(haze > 0 ? weather.thickness * overlap : 0f);
                output.Write(hazeEnd);
                output.Write(fog > 0 ? fogTop : 0f);
                WriteView(left, leftEye);
                WriteView(right, rightEye);
                foreach (var c in pixels) { output.Write(c.r); output.Write(c.g); }
                foreach (var c in profile) { output.Write(c.r); output.Write(c.g); }
                foreach (var column in grid) output.Write(column);
            }
            Sample(log, "left", left, origin, weather.thickness, generation.macroHorizontalPeriod, grid, n);
            Sample(log, "right", right, origin, weather.thickness, generation.macroHorizontalPeriod, grid, n);
            Adaptive(log, "left", left, leftEye, origin, weather.thickness, generation.macroHorizontalPeriod, grid, n, size, quality.renderDistance);
            Adaptive(log, "right", right, rightEye, origin, weather.thickness, generation.macroHorizontalPeriod, grid, n, size, quality.renderDistance);
        }
    }

    // Include both sides of a bilinear footprint, including the texture seam.
    private static Vector2[] Maxima(Color[] data, int w, int h, int nx, int ny, bool repeat)
    {
        int Address(int a, int size) => repeat ? (a+size)%size : Mathf.Clamp(a,0,size-1);
        var result = new Vector2[nx*ny];
        for (int y = 0; y < ny; y++)
        for (int x = 0; x < nx; x++)
        {
            Vector2 high = Vector2.zero;
            for (int v = y*h/ny-1; v <= (y+1)*h/ny; v++)
            for (int u = x*w/nx-1; u <= (x+1)*w/nx; u++)
            {
                var c = data[Address(v,h)*w + Address(u,w)];
                if (!(c.r >= 0 && c.r <= 1 && c.g >= 0 && c.g <= 1))
                    throw new InvalidOperationException("Non-normalized cloud input");
                high.x = Mathf.Max(high.x,c.r);
                high.y = Mathf.Max(high.y,c.g);
            }
            result[y*nx+x] = high;
        }
        return result;
    }

    // Model the perspective, aligned High lattice in the main cloud slab.
    // No opacity, scene-depth or mask termination. The empty-region test
    // never changes the stride, sample phase or termination of this model.
    private static void Adaptive(TextWriter log, string eye, Matrix4x4 vp, Vector3 camera, Vector3 origin,
        float thickness, float period, ushort[] grid, int n, Vector2Int size, float distance)
    {
        const int side = 96;
        Vector3 forward = vp.GetRow(3), horizontal = vp.GetRow(0), vertical = vp.GetRow(1);
        if (Mathf.Abs(forward.sqrMagnitude - 1) > .001f) throw new InvalidOperationException("Expected perspective projection");
        // Invert the two projection planes directly to avoid subtracting far
        // points at large world coordinates. Scale to unit forward depth.
        Vector3 Ray(float x, float y)
        {
            var d = Vector3.Cross(horizontal - x*forward, vertical - y*forward);
            return d / Vector3.Dot(d, forward);
        }
        var footprint = Mathf.Max((Ray(2f/size.x,0)-Ray(0,0)).magnitude, (Ray(0,2f/size.y)-Ray(0,0)).magnitude);
        int total = 0, clear = 0, interiors = 0, rays = 0, budget = 0, eligible16 = 0;
        var histogram = new int[9];
        var p = camera-origin;
        var relative = camera - (Datum.originPosition + Vector3.up * (LevelInfo.i.cloudHeight - 250));
        void March(int px, int py, int[]? counts = null)
        {
            var ray = Ray((px+.5f)*2/size.x-1, (py+.5f)*2/size.y-1);
            float length = ray.magnitude;
            var dir = ray / length;
            if (Mathf.Abs(dir.y) < 1e-5f) return;
            float a = -p.y/dir.y, b = (thickness-p.y)/dir.y;
            float t = Mathf.Max(0, Mathf.Min(a,b)), end = Mathf.Min(distance, Mathf.Max(a,b));
            if (t >= end) return;
            rays++;
            float jitter = Mathf.Repeat(52.9829178f * Mathf.Repeat((px+23)*.0671105608f+(py+47)*.00583714992f,1),1)-.5f;
            float phase = (t/length + Vector3.Dot(relative, forward))/30 + jitter;
            int index = Mathf.FloorToInt(phase)+1;
            float step = 30 * length;
            bool stretched = false;
            int run = 0;
            for (int i = 0; i < 1024 && t < end; i++)
            {
                float ratio = t/length * footprint / step;
                float area = ratio*ratio;
                int stride = 1;
                if (i > 0 && !stretched)
                {
                    if (area >= 32 && (index & 15) == 0) eligible16++;
                    if (area >= 8 && (index & 7) == 0) stride = 8;
                    else if (area >= 2 && (index & 3) == 0) stride = 4;
                    else if (area >= .5f && (index & 1) == 0) stride = 2;
                }
                float dt = i == 0 ? (index-phase)*step : stride*step;
                float minimum = i >= 512 ? (end-t)/(1024-i) : 0;
                if (minimum > dt && !stretched) { stretched = true; budget++; }
                dt = Mathf.Min(end-t, Mathf.Max(dt, minimum));
                var q = p + dir*(t + .5f*dt);
                int u = Mathf.FloorToInt(q.x*n/period) & (n-1);
                int v = Mathf.FloorToInt(q.z*n/period) & (n-1);
                int band = Mathf.Clamp((int)(q.y*Bands/thickness),0,Bands-1);
                bool vacant = (grid[v*n+u] & (1<<band)) != 0;
                if (counts != null)
                {
                    // -1 means at least one lane needs a real sample.
                    if (!vacant) counts[i] = -1;
                    else if (counts[i] >= 0) counts[i]++;
                }
                total++;
                histogram[stride]++;
                if (vacant) { clear++; run++; }
                else { interiors += Mathf.Max(0,run-2); run = 0; }
                if (i != 0) index += stride;
                t += dt;
            }
            interiors += Mathf.Max(0,run-2);
        }
        for (int y = 0; y < side; y++)
        for (int x = 0; x < side; x++)
            March((int)((x+.5f)*size.x/side), (int)((y+.5f)*size.y/side));
        if (total == 0 || !(footprint > 0 && footprint < 1)) throw new InvalidOperationException("Invalid adaptive rays");
        log.WriteLine($"{eye} adaptive rays={rays} footprint={footprint} vacant={clear}/{total} runInteriors={interiors} " +
            $"stride1/2/4/8={histogram[1]}/{histogram[2]}/{histogram[4]}/{histogram[8]} eligible16={eligible16} stretchedRays={budget}");

        // Adjacent pixel groups are a spatial proxy. The actual mapping
        // of a pixel shader invocation to a hardware lane is driver-specific.
        if (n != 128) return;
        const int groups = 24;
        int active = 0, unanimous = 0, complete = 0, longRuns = 0;
        var lanes = new int[1024];
        for (int y = 0; y < groups; y++)
        for (int x = 0; x < groups; x++)
        {
            Array.Clear(lanes, 0, lanes.Length);
            int x0 = (int)((x+.5f)*(size.x/8)/groups)*8;
            int y0 = (int)((y+.5f)*(size.y/4)/groups)*4;
            for (int j = 0; j < 4; j++)
            for (int k = 0; k < 8; k++)
                March(x0+k, y0+j, lanes);
            int run = 0;
            foreach (int count in lanes)
            {
                if (count == 0) break;
                active++;
                if (count > 0) unanimous++;
                if (count == 32) { complete++; run++; }
                else { if (run >= 8) longRuns += run; run = 0; }
            }
            if (run >= 8) longRuns += run;
        }
        if (active == 0 || longRuns > complete || complete > unanimous || unanimous > active)
            throw new InvalidOperationException("Invalid coherent sample counts");
        log.WriteLine($"{eye} groups8x4={groups*groups} iterations={active} activeClear={unanimous} all32Clear={complete} all32InRuns8Plus={longRuns}");
    }

    // A fixed 30 m sampling lattice through the slab, before scene depth,
    // adaptive stride, opacity termination or any lens distortion mask.
    private static void Sample(TextWriter log, string eye, Matrix4x4 vp, Vector3 origin, float thickness,
        float period, ushort[] grid, int n)
    {
        const int side = 96;
        var inv = vp.inverse;
        int total = 0, clear = 0, longRuns = 0, rays = 0;
        for (int y = 0; y < side; y++)
        for (int x = 0; x < side; x++)
        {
            var ndc = new Vector3((x+.5f)*2/side-1, (y+.5f)*2/side-1, -1);
            var near = inv.MultiplyPoint(ndc);
            ndc.z = .99f;
            var dir = (inv.MultiplyPoint(ndc)-near).normalized;
            var p = near-origin;
            if (Mathf.Abs(dir.y)<1e-7f) continue;
            float a = -p.y/dir.y, b = (thickness-p.y)/dir.y;
            float start = Mathf.Max(0,Mathf.Min(a,b)), end = Mathf.Min(80000,Mathf.Max(a,b));
            if (start >= end) continue;
            rays++;
            int run = 0;
            for (float t = start + 15; t < end; t += 30)
            {
                var q = p + dir*t;
                int u = Mathf.FloorToInt(q.x*n/period) & (n-1);
                int v = Mathf.FloorToInt(q.z*n/period) & (n-1);
                int band = Mathf.Clamp((int)(q.y*Bands/thickness),0,Bands-1);
                total++;
                if ((grid[v*n+u] & (1<<band)) != 0) { clear++; run++; continue; }
                if (run >= 8) longRuns += run;
                run = 0;
            }
            if (run >= 8) longRuns += run;
        }
        log.WriteLine($"{eye} rays={rays} vacant={clear}/{total} inRuns8Plus={longRuns}");
        if (total == 0) throw new InvalidOperationException("No cloud slab samples");
    }
}

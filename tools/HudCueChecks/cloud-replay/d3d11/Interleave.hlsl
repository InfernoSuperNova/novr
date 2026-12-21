// RowX.w selects phase-aligned scene depth. RowW.w is negative for
// depth preparation, positive for reconstruction, magnitude 1 for
// shared sky or 2 for a private eye. Zero means no preparation.
Texture2D<float4> Clouds : register(t0);
Texture2D<float> Scene : register(t1);
Texture2D<float4> Previous : register(t2);
Texture2D<float4> Left : register(t3);
RWTexture2D<float> TraceDepth : register(u2);
RWTexture2D<float4> Rebuilt : register(u0);
RWTexture2D<float4> Next : register(u1);
cbuffer Reprojection : register(b0)
{
    float4 RowX, RowY, RowW;
    float4 GridInverse; // CPU reciprocals, as in the stock viewport uniforms
    float4 Phase; // x, y, history valid, history weight
};

// Full grid only. Both passes must make exactly the same visibility decision.
// Positive RowX.w indicates a horizontal projection change on parallel eyes.
// Phase.xy maps right texel centers to left texel centers in pixel units.
float4 skySample(int2 p, uint width)
{
    float4 result = float4(0,0,0,-1);
    if (RowX.w == 0) result = Left.Load(int3(p,0));
    else
    {
        float x = (p.x + .5) * Phase.x + Phase.y - .5;
        if (x >= 0. && x < float(width) - 1.)
        {
            int first = int(floor(x));
            float4 a = Left.Load(int3(first,p.y,0));
            float4 b = Left.Load(int3(first+1,p.y,0));
            if (a.a >= 0 && b.a >= 0) result = lerp(a,b,x-first);
        }
    }
    return result;
}

[numthreads(8,8,1)]
void main(uint3 thread : SV_DispatchThreadID)
{
    uint2 inputSize, outputSize, sceneSize;
    Clouds.GetDimensions(inputSize.x, inputSize.y);
    Rebuilt.GetDimensions(outputSize.x, outputSize.y);
    Scene.GetDimensions(sceneSize.x, sceneSize.y);
    float2 invInput = GridInverse.xy;
    float2 invOutput = GridInverse.zw;
    int2 p = thread.xy;
    // Native High grid. Retain every stock ray over geometry. The other
    // eye is eligible only at the same unobstructed sample in this frame.
    if (all(inputSize == outputSize))
    {
        if (any(p >= int2(outputSize))) return;
        // Preserve the two multiplies used by the stock Load. Combining the
        // scales can round a terrain boundary to the adjacent depth pixel.
        precise float2 uvCenter = (p+.5)*invOutput;
        precise float2 pixelCenter = uvCenter*sceneSize;
        int2 xy = int2(pixelCenter);
        float z = Scene.Load(int3(xy,0));
        if (RowW.w < 0)
        {
            TraceDepth[xy] = RowW.w == -1 && z == 0 && skySample(p,outputSize.x).a >= 0 ? 1. : z;
            return;
        }
        // Only the harness requests this after the trace has consumed its
        // depth mask. Copy the exact shader depth before the next eye starts.
        if (RowY.w == 1) TraceDepth[p] = z;
        float4 value = Clouds.Load(int3(p,0));
        if (RowW.w == 1 && z == 0)
        {
            float4 left = skySample(p,outputSize.x);
            if (left.a >= 0) value = left;
        }
        // The one-texture path leaves the original left image in Unity.
        // Negative flags are reserved for the full grid with shared_grid_init.
        if (Phase.w != -1.) Rebuilt[p] = value;
        if (Phase.w != -2.) Next[p] = z == 0 ? value : float4(0,0,0,-1);
        return;
    }
    // Only the raymarch reads this texture, at one Load coordinate per
    // packed ray. A near depth ends a redundant ray immediately.
    if (RowW.w < 0)
    {
        if (any(p >= int2(inputSize))) return;
        int2 coord = int2(((p+.5)*invInput)*sceneSize);
        int2 q = 2*p+(int2)Phase.xy;
        // The odd final row/column is unused when the phase starts at 1.
        if (any(q >= int2(outputSize))) { TraceDepth[coord] = 1.; return; }
        int2 source = RowX.w > 0 ? int2(((q+.5)*invOutput)*sceneSize) : coord;
        float z = Scene.Load(int3(source,0));
        bool share = RowW.w == -1 && z == 0 && Left.Load(int3(q,0)).a >= 0;
        TraceDepth[coord] = share ? 1. : z;
        return;
    }
    if (any(p >= int2(outputSize))) return;
    float2 uv = (p+.5)*invOutput;
    float2 packed = (float2(p)-Phase.xy)*.5;
    int2 base = (int2)floor(packed);
    float2 fraction = frac(packed);
    float depth = Scene.Load(int3(int2(uv*sceneSize),0));
    float4 sum = 0, fallback = 0, lo = 65504, hi = -65504;
    float total = 0;
    bool clear = depth == 0;
    [unroll] for (uint k=0; k<4; k++)
    {
        int2 offset = int2(k&1,k>>1);
        int2 tap = clamp(base+offset,0,(int2(outputSize)-1-int2(Phase.xy)) >> 1);
        float2 w = lerp(1.-fraction,fraction,float2(offset));
        float weight = w.x*w.y;
        float4 c = Clouds.Load(int3(tap,0));
        int2 coord = int2(((tap+.5)*invInput)*sceneSize);
        int2 qtap = 2*tap+(int2)Phase.xy;
        if (RowX.w > 0) coord = int2(((qtap+.5)*invOutput)*sceneSize);
        float other = Scene.Load(int3(coord,0));
        if (RowW.w == 1 && other == 0)
        {
            float4 fresh = Left.Load(int3(qtap,0));
            if (fresh.a >= 0) c = fresh;
        }
        lo = min(lo,c);
        hi = max(hi,c);
        clear = clear && other == 0;
        fallback += weight*c;
        if ((depth == 0.) == (other == 0.) && abs(other-depth) <= .15*(depth+6.25e-6))
        {
            sum += c*weight;
            total += weight;
        }
    }
    float4 color = total > .00001 ? sum/max(total,.00001) : fallback;
    if (clear && Phase.z > 0 && any(fraction > 0))
    {
        float3 st = float3(uv*2.-1.,1.);
        float3 h = float3(dot(RowX.xyz,st),dot(RowY.xyz,st),dot(RowW.xyz,st));
        float2 pos = (h.xy/max(h.z,.001)+1.)*(.5*outputSize)-.5;
        int2 q = (int2)floor(pos);
        if (h.z > 0 && all(q >= 0) && all(q < int2(outputSize)-1))
        {
            float2 f = frac(pos);
            float4 a = Previous.Load(int3(q,0)), b = Previous.Load(int3(q+int2(1,0),0));
            float4 c = Previous.Load(int3(q+int2(0,1),0)), d = Previous.Load(int3(q+1,0));
            if (min(min(a.a,b.a),min(c.a,d.a)) >= 0)
            {
                float4 history = lerp(lerp(a,b,f.x),lerp(c,d,f.x),f.y);
                color = lerp(color,clamp(history,lo,hi),Phase.w);
            }
        }
    }
    Rebuilt[p] = color;
    Next[p] = clear ? color : float4(0,0,0,-1);
}

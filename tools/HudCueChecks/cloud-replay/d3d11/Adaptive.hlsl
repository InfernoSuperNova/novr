// Two independent eyes. The first dispatch selects stock rays and stores
// interpolated color or a negative-alpha marker in temporary storage.
Texture2D<float4> Coarse : register(t0);
Texture2D<float> Scene : register(t1);
Texture2D<float4> Candidate : register(t2);
Texture2D<float4> Fine : register(t3);
RWTexture2D<float4> Result : register(u0);
RWTexture2D<float4> Pending : register(u1);
RWTexture2D<float> TraceDepth : register(u2);
cbuffer Params : register(b0)
{
    float4 RowX, RowY, RowW, GridInverse, Phase;
};

[numthreads(8,8,1)]
void main(uint3 id : SV_DispatchThreadID)
{
    uint2 size;
    Result.GetDimensions(size.x,size.y);
    if (any(id.xy >= size)) return;
    int2 p = id.xy;
    if (RowW.w > 0)
    {
        float4 c = Candidate.Load(int3(p,0));
        Result[p] = c.a < 0 ? Fine.Load(int3(p,0)) : c;
        return;
    }
    uint2 scene;
    Scene.GetDimensions(scene.x,scene.y);
    int2 coord = int2(((p+.5)*GridInverse.zw)*scene);
    float depth = Scene.Load(int3(coord,0));
    int2 last = (int2(size)-1-int2(Phase.xy)) >> 2;
    float2 cell = (float2(p)-Phase.xy)*.25;
    int2 centre = int2(floor(cell+.5));
    float2 lo = 65504, hi = -65504;
    [unroll] for (int j=-1;j<=1;j++)
    [unroll] for (int i=-1;i<=1;i++)
    {
        float4 c = Coarse.Load(int3(clamp(centre+int2(i,j),0,last),0));
        float2 pair = float2(c.a,dot(c.rgb,float3(.2126,.7152,.0722)));
        lo = min(lo,pair);
        hi = max(hi,pair);
    }
    bool edge = any(hi-lo > .2);
    int2 base = int2(floor(cell));
    float2 f = frac(cell);
    float4 color = 0;
    [unroll] for(uint k=0;k<4;k++)
    {
        int2 off=int2(k&1,k>>1);
        int2 tap=clamp(base+off,0,last);
        float2 w=lerp(1-f,f,float2(off));
        color += Coarse.Load(int3(tap,0)) * (w.x*w.y);
        int2 other=int2(((tap+.5)*GridInverse.xy)*scene);
        edge = edge || ((depth==0)!=(Scene.Load(int3(other,0))==0));
    }
    // Coarse rays use the unshifted packed depth lookup. A geometry
    // boundary may therefore need retracing even at an exact color tap.
    TraceDepth[coord] = edge ? depth : 1.;
    Pending[p] = edge ? float4(0,0,0,-1) : color;
}

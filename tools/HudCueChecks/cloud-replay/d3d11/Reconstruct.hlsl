// Harness-only spatial reconstruction for the High preset.
// Read the scene depth at each actual low-rate ray, including the odd edge.
Texture2D<float4> Clouds : register(t0);
Texture2D<float> Scene : register(t1);
RWTexture2D<float4> Rebuilt : register(u0);

[numthreads(8,8,1)]
void main(uint3 thread : SV_DispatchThreadID)
{
    uint2 inputSize, outputSize, sceneSize;
    Clouds.GetDimensions(inputSize.x, inputSize.y);
    Rebuilt.GetDimensions(outputSize.x, outputSize.y);
    Scene.GetDimensions(sceneSize.x, sceneSize.y);
    float2 invInput = rcp(float2(inputSize));
    float2 invOutput = rcp(float2(outputSize));
    int2 p = thread.xy;
    if (any(p >= int2(outputSize))) return;
    float2 uv = (p+.5)*invOutput;
    float2 packed = uv*inputSize-.5;
    int2 base = (int2)floor(packed);
    float2 fraction = frac(packed);
    float depth = Scene.Load(int3(int2(uv*sceneSize),0));
    float4 sum = 0, fallback = 0;
    float total = 0;
    [unroll] for (uint k=0; k<4; k++)
    {
        int2 offset = int2(k&1,k>>1);
        int2 tap = clamp(base+offset,0,int2(inputSize)-1);
        float2 w = lerp(1.-fraction,fraction,float2(offset));
        float weight = w.x*w.y;
        float4 c = Clouds.Load(int3(tap,0));
        int2 coord = int2(((tap+.5)*invInput)*sceneSize);
        float other = Scene.Load(int3(coord,0));
        fallback += weight*c;
        if ((depth == 0.) == (other == 0.) && abs(other-depth) <= .15*(depth+6.25e-6))
        {
            sum += c*weight;
            total += weight;
        }
    }
    Rebuilt[p] = total > .00001 ? sum/max(total,.00001) : fallback;
}

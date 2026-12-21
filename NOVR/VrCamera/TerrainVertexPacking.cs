using System;
using System.Threading;
using UnityEngine.Rendering;

namespace NOVR.VrCamera;

// Keep XYZ and UV0 bit-identical. Only the two unit vectors are quantized.
internal static class TerrainVertexPacking
{
    internal const int Stride = 36;
    internal static readonly VertexAttributeDescriptor[] Layout =
    {
        new(VertexAttribute.Position),
        new(VertexAttribute.Normal, VertexAttributeFormat.SNorm16, 4),
        new(VertexAttribute.Tangent, VertexAttributeFormat.SNorm16, 4),
        new(VertexAttribute.TexCoord0, VertexAttributeFormat.Float32, 2)
    };

    internal static unsafe byte[] Pack(byte[] input, CancellationToken token)
    {
        if (input.Length % 48 != 0) throw new ArgumentException("Unexpected terrain stride");
        int count = input.Length / 48;
        var result = new byte[count * Stride];
        fixed (byte* first = input, output = result)
        {
            for (int i=0; i<count; i++)
            {
                if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                var src = (float*)(first + i * 48);
                var dst = (float*)(output + i * Stride);
                dst[0] = src[0];
                dst[1] = src[1];
                dst[2] = src[2];
                var normal = (short*)(dst + 3);
                for (int j=0; j<7; j++)
                {
                    float f = src[3+j];
                    if (!(f >= -1 && f <= 1)) throw new ArgumentException("Invalid terrain unit vector");
                    normal[j < 3 ? j : j+1] = (short)(f * 32767f + (f < 0 ? -.5f : .5f));
                }
                dst[7] = src[10];
                dst[8] = src[11];
            }
        }
        return result;
    }
}

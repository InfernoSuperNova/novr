using System;
using System.Threading;

namespace NOVR.VrCamera;

// Opaque sRGB terrain. Encode one complete mip chain, padding the last
// two levels by repeating their edge texels. No Unity calls on the worker.
internal static class TerrainBc1
{
    private static int Pack(int r, int g, int b) =>
        ((r*31+127)/255 << 11) | ((g*63+127)/255 << 5) | (b*31+127)/255;

    internal static unsafe int Encode(IntPtr[] levels, int side, byte[] output, CancellationToken token)
    {
        int offset = 0, occupied = 0;
        for (int mip=0; side>0; mip++, side>>=1)
        {
            var data = (byte*)levels[mip];
            int count = (side+3)/4;
            if (data == null || output.Length-offset < count*count*8)
                throw new ArgumentException("Invalid terrain mip");
            for (int y=0; y<side; y+=4)
            {
                token.ThrowIfCancellationRequested();
                for (int x=0; x<side; x+=4)
                {
                    int r0=255, g0=255, b0=255, r1=0, g1=0, b1=0;
                    for (int j=0;j<4;j++)
                    {
                        var row = data + 4*(Math.Min(y+j,side-1)*side+x);
                        for (int i=0;i<4;i++)
                        {
                            var p = row + 4*Math.Min(i,side-1);
                            int r=p[0], g=p[1], b=p[2];
                            if (side==64 && (r|g|b)!=0) occupied++;
                            r0=Math.Min(r0,r); g0=Math.Min(g0,g); b0=Math.Min(b0,b);
                            r1=Math.Max(r1,r); g1=Math.Max(g1,g); b1=Math.Max(b1,b);
                        }
                    }
                    int hi=Pack(r1,g1,b1), lo=Pack(r0,g0,b0);
                    output[offset++]=(byte)hi; output[offset++]=(byte)(hi>>8);
                    output[offset++]=(byte)lo; output[offset++]=(byte)(lo>>8);
                    // Project onto the quantized endpoint segment. Equal
                    // endpoints require index zero to avoid BC1 transparency.
                    int dr=(hi>>11)-(lo>>11), dg=((hi>>5)&63)-((lo>>5)&63), db=(hi&31)-(lo&31);
                    int length=4*dr*dr+dg*dg+4*db*db;
                    int origin=4*dr*(lo>>11)+dg*((lo>>5)&63)+4*db*(lo&31);
                    for (int j=0;j<4;j++)
                    {
                        int bits=0;
                        if (length!=0)
                        {
                            var row = data + 4*(Math.Min(y+j,side-1)*side+x);
                            for (int i=0;i<4;i++)
                            {
                                var p = row + 4*Math.Min(i,side-1);
                                int t=6*(124*(dr*p[0]+db*p[2])+63*dg*p[1]-255*origin);
                                int k=t<255*length ? 1 : t<765*length ? 3 : t<1275*length ? 2 : 0;
                                bits |= k << (2*i);
                            }
                        }
                        output[offset++]=(byte)bits;
                    }
                }
            }
        }
        if (offset != output.Length) throw new ArgumentException("Unexpected BC1 size");
        return occupied;
    }
}

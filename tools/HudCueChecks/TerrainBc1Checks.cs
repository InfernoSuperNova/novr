using System;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;

internal static class TerrainBc1Checks
{
    internal static void Run(Assembly plugin)
    {
        var encode = plugin.GetType("NOVR.VrCamera.TerrainBc1",true)!
            .GetMethod("Encode",BindingFlags.Static | BindingFlags.NonPublic)!
            .CreateDelegate<Func<IntPtr[],int,byte[],CancellationToken,int>>();
        // Each row spans black, one third, two thirds, white. The 2x2
        // mip alternates black and white. The final mip is solid red.
        var pixels = new byte[84];
        for (int i=0;i<20;i++)
        {
            var value = (byte)(i<16 ? 85*(i%4) : 255*(i%2));
            pixels[4*i] = pixels[4*i+1] = pixels[4*i+2] = value;
        }
        pixels[80] = 255;
        var pin = GCHandle.Alloc(pixels,GCHandleType.Pinned);
        try
        {
            var data = pin.AddrOfPinnedObject();
            var levels = new[] { data, data+64, data+80 };
            var output = new byte[24];
            encode(levels,4,output,CancellationToken.None);
            byte[] expected = {
                255,255,0,0,45,45,45,45,
                255,255,0,0,1,1,1,1,
                0,248,0,248,0,0,0,0
            };
            if (!output.AsSpan().SequenceEqual(expected))
                throw new InvalidOperationException("BC1 encoding mismatch " + Convert.ToHexString(output));
            try
            {
                encode(levels,4,output,new CancellationToken(true));
                throw new InvalidOperationException("BC1 ignored cancellation");
            }
            catch (OperationCanceledException) { }
            Console.WriteLine("BC1 endpoint, palette, mip padding and cancellation checks passed.");
        }
        finally { pin.Free(); }
    }
}

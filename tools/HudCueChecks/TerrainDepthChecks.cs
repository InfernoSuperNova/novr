using System;
using System.Reflection;
using UnityEngine;

internal static class TerrainDepthChecks
{
    internal static void Run(Assembly plugin)
    {
        var type = plugin.GetType("NOVR.VrCamera.TerrainDepth",true)!;
        var depth = Activator.CreateInstance(type)!;
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var sides = (Vector4[])type.GetField("_sides",flags)!.GetValue(depth)!;
        var reject = type.GetMethod("Outside",flags)!.CreateDelegate<Func<Bounds,bool>>(depth);
        var random = new System.Random(711);
        float Sample(float scale) => (float)(random.NextDouble()*2-1)*scale;
        int culled=0;
        for (int frame=0; frame<10000; frame++)
        {
            var c = new Vector3(Sample(5000), Sample(5000), Sample(5000));
            var e = new Vector3(Math.Abs(Sample(1500)), Math.Abs(Sample(100)), Math.Abs(Sample(1500)));
            var box = new Bounds(c,e*2);
            bool outside = false;
            for (int side=0; side<sides.Length; side++)
            {
                var p = sides[side] = new Vector4(Sample(2), Sample(2), Sample(2), Sample(10000));
                bool negative=true;
                for (int i=0; i<8; i++)
                {
                    double x = c.x + ((i&1)==0 ? e.x : -e.x);
                    double y = c.y + ((i&2)==0 ? e.y : -e.y);
                    double z = c.z + ((i&4)==0 ? e.z : -e.z);
                    negative &= p.x*x + p.y*y + p.z*z + p.w < 0;
                }
                outside |= negative;
            }
            if (outside != reject(box)) throw new InvalidOperationException("Terrain bounds rejection mismatch");
            if (outside) culled++;
        }
        if (culled==0 || culled==10000) throw new InvalidOperationException("Degenerate terrain test");
        Console.WriteLine($"10,000 terrain bounds checked against all corners ({culled} rejected).");
    }
}

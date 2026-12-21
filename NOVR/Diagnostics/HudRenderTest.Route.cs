using System;
using System.Collections;
using System.IO;
using UnityEngine;

namespace NOVR.Diagnostics;

internal sealed partial class HudRenderTest
{
    private IEnumerator AlignRoute(Aircraft aircraft)
    {
        var deadline = Time.realtimeSinceStartupAsDouble + 20;
        var end = new WaitForEndOfFrame();
        while (Time.fixedTimeAsDouble - _airStartTime < 15 && Time.realtimeSinceStartupAsDouble < deadline)
            yield return end;
        if (Math.Abs(Time.fixedTimeAsDouble - _airStartTime - 15) > .1)
            throw new InvalidOperationException("Missed the 15 second route checkpoint");
        RecordRoute(aircraft, "start");
    }

    private void RecordRoute(Aircraft aircraft, string marker)
    {
        var p = aircraft.cockpit.rb.transform.GlobalPosition().AsVector3();
        File.AppendAllText(Path.Combine(_output, "route.csv"), FormattableString.Invariant(
            $"{marker},{Time.fixedTimeAsDouble - _airStartTime:F4},{p.x:F3},{p.y:F3},{p.z:F3}\n"));
    }
}

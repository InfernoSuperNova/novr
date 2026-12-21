using System.Collections;
using System.IO;
using UnityEngine;
using UnityEngine.UI;

namespace NOVR.Diagnostics;

internal sealed partial class HudRenderTest
{
    private IEnumerator CheckGearCycle(FlightHud flight, Camera camera)
    {
        var report = Path.Combine(_output, "gear-cycle.txt");
        var aircraft = flight.CurrentAircraft;
        var icon = SceneSingleton<HUDAppManager>.i?.transform.Find("GearIndicator/gearIcon")?.GetComponent<Image>();
        var controller = icon?.GetComponentInParent<GearIndicator>();
        if (aircraft == null || icon == null || controller == null)
        {
            Finish(false, "Missing aircraft or gear indicator.");
            yield break;
        }

        var passed = true;
        for (var step = 0; step < 4; step++)
        {
            var down = step % 2 == 1;
            var expected = down ? LandingGear.GearState.LockedExtended : LandingGear.GearState.LockedRetracted;
            aircraft.SetGear(down);
            var deadline = Time.realtimeSinceStartup + 12f;
            bool lit = false, dark = false, stopped = false;
            while (aircraft.gearState != expected && Time.realtimeSinceStartup < deadline)
            {
                yield return new WaitForEndOfFrame();
                if (aircraft.gearState is LandingGear.GearState.Extending or LandingGear.GearState.Retracting)
                {
                    lit |= icon.isActiveAndEnabled;
                    dark |= !icon.isActiveAndEnabled;
                    stopped |= !controller.isActiveAndEnabled;
                }
            }
            yield return null;
            yield return new WaitForEndOfFrame();
            File.AppendAllText(report, $"{step}: {aircraft.gearState}, controller={controller.isActiveAndEnabled}, " +
                $"icon={icon.isActiveAndEnabled}, travel lit={lit} dark={dark} stopped={stopped}\n");
            passed &= aircraft.gearState == expected && controller.isActiveAndEnabled &&
                icon.isActiveAndEnabled == down && (step == 0 || (lit && dark && !stopped));
            if (!down || !icon.isActiveAndEnabled) continue;
            var scale = Time.timeScale;
            try
            {
                Time.timeScale = 0;
                yield return CaptureCanvasGroup($"gear-down-{step}", icon.transform, camera, report, ok => passed &= ok);
            }
            finally
            {
                Time.timeScale = scale;
            }
        }
        Finish(passed, $"Gear cycle and icon visibility: {passed}.");
    }
}

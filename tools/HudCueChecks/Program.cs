using System;
using System.Linq;
using Mono.Cecil;
using System.IO;
using System.Reflection;
using UnityEngine;

if (args.Length != 2)
    throw new ArgumentException("Provide Assembly-CSharp.dll and the built NOVR.dll.");

using var game = ModuleDefinition.ReadModule(args[0]);
using var mod = ModuleDefinition.ReadModule(args[1]);

CheckHook("HUDBoresightStatePatch", "UpdateWeaponDisplay", "HUDBoresightState", "UpdateWeaponDisplay", "PatchPostfixAttribute");
CheckHook("HUDBombingStatePatch", "PrepareDisplay", "HUDBombingState", "UpdateWeaponDisplay", "PatchPrefixAttribute");
CheckHook("HUDBombingStatePatch", "UpdateWeaponDisplay", "HUDBombingState", "UpdateWeaponDisplay", "PatchPostfixAttribute");
CheckHook("HUDBombingStatePatch", "UpdateCcipDisplay", "HUDBombingState", "UpdatePipperPosition", "PatchPostfixAttribute");
CheckHook("FlightHudPatch", "Update", "FlightHud", "Update", "PatchPostfixAttribute");
foreach (var (type, patch) in new[] { ("NozzleGauge", "NozzleVisibility"), ("WingAngleGauge", "WingVisibility") })
{
    CheckHook("FlightHudPatch", patch, type, "Refresh", "PatchPrefixAttribute");
    Require(game.GetType(type).Fields.Any(f => f.Name == "lastChange" && f.FieldType.FullName == "System.Single"),
        type + " fade timer");
}
Require(game.GetType("TargetCam").Fields.Any(f => f.Name == "cam" && f.FieldType.FullName == "UnityEngine.Camera"),
    "drone display camera binding");
var flightHudUpdate = game.GetType("FlightHud").Methods.Single(x => x.Name == "Update");
Require(flightHudUpdate.Body.Instructions.Any(x => x.Operand is MethodReference m && m.Name == "set_position"),
    "stock desktop HUD placement");
var restoreHud = mod.GetType("NOVR.Patches.HUD.FlightHudPatch").Methods.Single(x => x.Name == "Update");
Require(restoreHud.Body.Instructions.Any(x => x.Operand is MethodReference m && m.Name == "PlaceAircraftHud"),
    "restore VR HUD parents after stock update");
CheckHook("HUDSightLayerPatch", "ShowWeaponStation", "CombatHUD", "ShowWeaponStation", "PatchPostfixAttribute");
CheckHook("HUDUnitMarkerPatch", "HasLiveUnit", "HUDUnitMarker", "UpdateVisibility", "PatchPrefixAttribute");
CheckHook("HUDUnitMarkerPatch", "UpdatePosition", "HUDUnitMarker", "UpdatePosition", "PatchPrefixAttribute");
CheckHook("HUDUnitMarkerPatch", "UpdateMaximized", "HUDUnitMarker", "UpdateMaximized", "PatchPostfixAttribute");
CheckHook("HUDUnitMarkerPatch", "SelectMarker", "HUDUnitMarker", "SelectMarker", "PatchPostfixAttribute");
CheckHook("HUDUnitMarkerPatch", "ScaleTargetInfo", "CombatHUD", "ShowTargetInfo", "PatchPostfixAttribute");

var plugin = Assembly.LoadFrom(Path.GetFullPath(args[1]));
HudLayoutChecks.Run();
TerrainBc1Checks.Run(plugin);
TerrainDepthChecks.Run(plugin);
var projection = Bind<ProjectCue>("HudCueProjection", "TryProject");
var radius = Bind<Func<float, float, float, float>>("HudLayoutMath", "InstrumentRadius");
var contactRadius = Bind<Func<float, bool, float>>("HudCueProjection", "ContactRadius");
var bearing = Bind<Func<float, float>>("HudLayoutMath", "BearingTextureStart");
var map = Bind<Func<Vector3, float, float, Vector3>>("HudLayoutMath", "MapOffset");

T Bind<T>(string type, string method) where T : Delegate =>
    plugin.GetType("NOVR.VrUi.HarmonyPatches." + type, throwOnError: true)!
        .GetMethod(method, BindingFlags.Static | BindingFlags.NonPublic)!.CreateDelegate<T>();

var fixation = Bind<Func<Vector3, Vector3, float?>>("HudLayoutMath", "FixationDistance");
var mount = Bind<Func<Quaternion, float, Quaternion, Quaternion?, float?, (Quaternion, float)>>("HudLayoutMath", "EyeMount");
var rawHead = new Quaternion(0, .6f, 0, .8f);
var amplified = new Quaternion(0, .8f, 0, .6f);
var glance = new Quaternion(0, -.6f, 0, .8f);
var depthSample = fixation(new Vector3(.6f, 0, .8f), new Vector3(.6f, 0, .8f));
var tracked = mount(amplified, 4, rawHead, glance, depthSample);
Require(tracked.Item1 == Quaternion.identity && tracked.Item2 == 1, "raw head plus gaze with convergence");
Require(mount(amplified, 4, rawHead, glance, null) == (Quaternion.identity, 4f), "direction only");
Require(mount(amplified, 4, rawHead, null, depthSample) == (amplified, 4f), "tracking loss restores gain and depth");
foreach (var invalid in new[] { Vector3.zero, Vector3.back, Vector3.right, new Vector3(0, 0, float.NaN),
                               new Vector3(0, 0, float.PositiveInfinity) })
    Require(fixation(invalid, Vector3.forward) == null, "invalid fixation rejected");
Require(fixation(Vector3.forward * 2000, Vector3.forward) == 1000, "far fixation cap");

Require(Mathf.Abs(radius(100, 4, 0) - 100) < .001f, "aircraft-attached depth");
Require(Mathf.Abs(radius(100, 4, 1) - 4) < .001f, "head-following depth");
Require(Mathf.Abs(radius(100, 4, .5f) - 2 / (.01f + .25f)) < .001f, "disparity midpoint");
foreach (var (range, depth) in new[] { (10f, 6f), (140.625f, 6f), (250f, 8f), (1000f, 16f),
                                     (4000f, 32f), (16000f, 64f), (64000f, 128f), (250000f, 128f) })
    Require(Mathf.Abs(contactRadius(range, false) - depth) < .001f, $"square-root contact depth at {range} m");
foreach (var (range, depth) in new[] { (250f, 6f), (600f, 6f), (1000f, 10f), (4000f, 40f),
                                     (12800f, 128f), (16000f, 128f) })
    Require(Mathf.Abs(contactRadius(range, true) - depth) < .001f, $"linear contact depth at {range} m");
for (int heading = -360; heading <= 360; heading++)
{
    float start = bearing(heading);
    Require(start >= 0 && start < 1 && Mathf.Abs(start - bearing(heading + 360)) < .00001f,
        "bearing wrap");
}
var mapForward = Bind<Func<Quaternion, Quaternion, Quaternion, Vector3>>("HudLayoutMath", "MapForward");
var aircraftYaw = new Quaternion(0, .8f, 0, .6f);
var worldView = aircraftYaw * rawHead;
foreach (var basis in new[] { Quaternion.identity, rawHead, amplified, rawHead * glance, new Quaternion(0, .28f, 0, .96f) })
    Require(Vector3.Distance(mapForward(worldView, glance, basis), aircraftYaw * (basis * Vector3.forward)) < .001f,
        "map inherits resolved mount without double-counting head rotation");
var horizontal = Bind<Func<Vector3, Vector3, Vector3>>("HudLayoutMath", "HorizontalHeading");
Require(horizontal(Vector3.up, Vector3.left) == Vector3.left, "vertical map retains last mount heading");
Require(horizontal(new Vector3(1, 1, 0), Vector3.forward) == Vector3.right, "map ignores pitch");
foreach (var heading in new[] { -125f, -45f, 0f, 70f, 165f })
{
    var radians = heading * Mathf.Deg2Rad;
    var forward = new Vector3(Mathf.Sin(radians), 0, Mathf.Cos(radians));
    Require(Vector3.Distance(map(forward * 4000, heading, 1), new Vector3(0, -4000, 0)) < .01f,
        "map look-ahead follows mount heading");
}
Require(Vector3.Distance(map(new Vector3(3, 7, 5), 0, 2), new Vector3(-6, -10, 0)) < .001f,
    "north-up map pan");
Require(Vector3.Distance(map(new Vector3(3, 7, 5), 90, 2), new Vector3(10, -6, 0)) < .001f,
    "turned map pan");
new PitchProbe().Run();
Console.WriteLine("17,575 pitch orientations, 721 bearing wraps, map pan, docking and contact depth checks passed.");

var bombingUpdate = game.GetType("HUDBombingState").Methods.Single(x => x.Name == "UpdateWeaponDisplay");
Require(bombingUpdate.Body.Instructions.Any(x => x.Operand is MethodReference method &&
    method.DeclaringType.Name == "HUDBombingState" && method.Name == "UpdatePipperPosition"), "CCIP game call");

Vector3 origin = new(.24f, -.15f, .3f);
Quaternion rotation = new(0, .70710678f, 0, .70710678f);
int checks = 0;
foreach (float magnitude in new[] { 1e-10f, 1f, 1000f, 1e20f })
foreach (float x in new[] { -2f, -.3f, 0, .3f, 2f })
foreach (float y in new[] { -1f, 0, 1f })
{
    Vector3 ray = new(x, y, 1);
    Vector3 expected = rotation * ray.normalized;
    Require(projection(ray * magnitude, origin, rotation, out var point), "visible projection");
    Require(Vector3.Distance(point, origin + expected * 1000) < .002f, "recentered placement");
    Require(!projection(ray * -magnitude, origin, rotation, out _), "behind eye");
    Require(projection(ray * magnitude, origin, rotation, out _), "visible again");
    checks++;
}
foreach (var invalid in new[] { Vector3.zero, Vector3.right, new Vector3(float.NaN, 0, 1),
                              new Vector3(0, 0, float.PositiveInfinity) })
    Require(!projection(invalid, origin, rotation, out _), "invalid projection");
Console.WriteLine($"{checks} projection cases and game hook bindings passed.");

void CheckHook(string patchName, string patchMethod, string gameType, string gameMethod, string attributeName)
{
    var body = mod.GetType("NOVR.Patches.HUD." + patchName).Methods.Single(x => x.Name == patchMethod);
    var attribute = body.CustomAttributes.Single(x => x.AttributeType.Name == attributeName);
    Require(((TypeReference)attribute.ConstructorArguments[0].Value).FullName == gameType &&
        (string)attribute.ConstructorArguments[1].Value == gameMethod, patchName + " target");
    var target = game.GetType(gameType).Methods.Single(x => x.Name == gameMethod);
    foreach (var parameter in body.Parameters.Where(x => !x.Name.StartsWith("__", StringComparison.Ordinal)))
        Require(target.Parameters.Any(x => x.Name == parameter.Name && x.ParameterType.FullName ==
            parameter.ParameterType.FullName), patchName + " argument " + parameter.Name);
}

static void Require(bool condition, string check)
{
    if (!condition) throw new InvalidOperationException("Failed " + check);
}

delegate bool ProjectCue(Vector3 viewPoint, Vector3 hudOrigin, Quaternion rotation, out Vector3 position);

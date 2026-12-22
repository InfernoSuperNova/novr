using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using NOVR.VrUi.SpecialBehavior;
using Rewired.UI.ControlMapper;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UIElements;

namespace NOVR.VrUi;

public class UIBehaviorPatcher : NOVRBehaviour
{

    private static Dictionary<Type, Type> _patchMap = new()
    {
        { typeof(FlightHud), typeof(NOVRFlightHudBehavior) },
        { typeof(GameplayUI), typeof(NOVRGameplayUIBehaviour) },
        { typeof(MessageUI), typeof(NOVRGameplayUIBehaviour) },
        { typeof(StatusDisplay), typeof(NOVRStatusDisplayBehavior) },
        { typeof(DynamicMap), typeof(NOVRDynamicMapBehavior) },
        { typeof(ControlMapper), typeof(NOVRControlMapperBehaviour) },
    };

    private static Dictionary<string, List<Type>> _sceneLoadPatchMap = new() // We patch gameobjects by name the first time a scene is loaded (yes we iterate the tree recursively)
    {
        { "MainCanvas", new() { typeof(NOVRMainMenuBehavior) } },
        { "MenuCanvas", new() { typeof(NOVRGameplayUIBehaviour) } },
        { "MaximizedMapCanvas", new() { typeof(NOVRGameplayUIBehaviour) } },
        { "BlackoutCanvas", new() { typeof(NOVRBlackoutCanvasBehavior) } }, //Template.ForCanvas("BlackoutCanvas", UiTranslationSpace.ScreenSpace, GameUiRegion.Absolute),
        { "SceneEssentials", new() { typeof(PositionZeroBehavior) } },
        { "Canvas", new() { typeof(PositionZeroBehavior) } },
    };


    private static Dictionary<Component, Type> _toPatch_component = new();
    private static Dictionary<string, List<Type>> _toPatch_name = new();
    private static List<GameObject> _toReactivate = new();
    private static readonly object ComponentGate = new();
    private static Dictionary<Component, Type> _processing = new();


    static UIBehaviorPatcher()
    {
        SceneManager.sceneLoaded += SceneLoaded;
    }

    private static void SceneLoaded(Scene arg0, LoadSceneMode arg1)
    {
        Debug.Log("UIBehaviorPatcher: Scene loaded");
        foreach (var kvp in _sceneLoadPatchMap) _toPatch_name[kvp.Key] = new List<Type>(kvp.Value);
    }


    public static void DoPatching()
    {
        var harmony = new Harmony("novr.vrui.behavioradder");

        var postfixMethod = typeof(UIBehaviorPatcher).GetMethod(nameof(UniversalPostfix), BindingFlags.Static | BindingFlags.NonPublic);

        foreach (var entry in _patchMap)
        {
            Type targetType = entry.Key;

            ConstructorInfo ctor = targetType.GetConstructor(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);

            if (ctor != null)
            {
                harmony.Patch(ctor, postfix: new HarmonyMethod(postfixMethod));
            }
        }
    }

    static void UniversalPostfix(object __instance)
    {
        if (__instance is Component comp)
        {
            EnqueueForAddition(comp);
        }
    }

    // Adding components directly from the constructor scope is risky so we defer it till the next update
    static void EnqueueForAddition(Component comp)
    {
        var toAddComp = _patchMap[comp.GetType()];
        lock (ComponentGate) _toPatch_component[comp] = toAddComp;
    }


    private void Start()
    {
        foreach (var kvp in _sceneLoadPatchMap) _toPatch_name[kvp.Key] = new List<Type>(kvp.Value);
    }

    private void FixedUpdate()
    {
        if (_toReactivate.Count > 0)
        {
            for (var i = 0; i < _toReactivate.Count; i++)
            {
                var go = _toReactivate[i];
                if (go == null) continue;
                Debug.Log($"UIBehaviorPatcher: Reactivating {go.name}");
                go.SetActive(true);
            }

            _toReactivate.Clear();
        }

        // Constructors can run before the scene is activated. Adding behaviours
        // then can leave them attached without Awake/OnEnable. Rediscover loaded
        // instances once per scene change, including initially hidden HUDs.
        if (_toPatch_name.Count != 0)
        {
            foreach (var type in _patchMap.Keys)
                foreach (var obj in FindObjectsByType(type, FindObjectsInactive.Include, FindObjectsSortMode.None))
                    if (obj is Component component && component.GetType() == type)
                        EnqueueForAddition(component);
        }

        // Constructors can enqueue while scene loading or AddComponent runs.
        // Swap queues under the lock and keep Unity calls outside it.
        lock (ComponentGate)
            (_processing, _toPatch_component) = (_toPatch_component, _processing);
        if (_processing.Count > 0)
        {
            foreach (var kvp in _processing)
            {
                var comp = kvp.Key;
                if (comp == null) continue;
                // The managed component can exist before its GameObject is bound.
                var owner = comp.gameObject;
                if (owner == null || !owner.scene.isLoaded) continue;
                if (string.IsNullOrEmpty(comp.name))
                {
                    EnqueueForAddition(comp);
                    continue;
                }
                var toAdd = kvp.Value;
                if (comp is ControlMapper controlMapper)
                {
                    var canvas = FindChildByName(controlMapper.transform, "Canvas");
                    if (canvas == null)
                    {
                        EnqueueForAddition(comp);
                        continue;
                    }

                    if (!canvas.gameObject.TryGetComponent(toAdd, out Component _))
                        AddAndBounceIfActive(canvas.gameObject, toAdd);
                    continue;
                }

                if (!owner.TryGetComponent(toAdd, out Component _))
                {
                    AddAndBounceIfActive(owner, toAdd);
                }
            }
            _processing.Clear();
        }

        if (_toPatch_name.Count > 0)
        {
            foreach (var go in Resources.FindObjectsOfTypeAll(typeof(GameObject)) as GameObject[])
            {
                if (go == null || !go.scene.isLoaded || go.hideFlags != HideFlags.None)
                    continue;

                var name = go.name;
                if (_toPatch_name.TryGetValue(name, out var toAddList))
                {
                    foreach (var toAdd in toAddList)
                    {
                        if (toAdd == typeof(PositionZeroBehavior) && go.GetComponentInParent<ControlMapper>(true) != null)
                            continue;
                        Debug.Log($"UIBehaviorPatcher: Adding {toAdd.Name} to {name} (name patch)");
                        if (!go.TryGetComponent(toAdd, out Component _)) AddAndBounceIfActive(go, toAdd);
                    }
                }
            }
            _toPatch_name.Clear();
        }
    }
    
    private static void AddAndBounceIfActive(GameObject go, Type toAdd)
    {
        var wasActive = go.activeInHierarchy;
        go.AddComponent(toAdd);

        // PositionZeroBehavior only uses Update. Bouncing SceneEssentials here
        // stops the dynamic music sources scheduled during scene startup.
        if (!wasActive || toAdd == typeof(PositionZeroBehavior)) return;
        
        Debug.Log($"UIBehaviorPatcher: Deactivating {go.name} for one frame to force lifecycle callbacks");
        go.SetActive(false);
        _toReactivate.Add(go);
    }

    private static Transform? FindChildByName(Transform root, string childName)
    {
        for (var i = 0; i < root.childCount; i++)
        {
            var child = root.GetChild(i);
            if (child.name == childName)
                return child;

            var nestedChild = FindChildByName(child, childName);
            if (nestedChild != null)
                return nestedChild;
        }

        return null;
    }
}

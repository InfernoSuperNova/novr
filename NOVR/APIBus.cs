using System;
using NOVR.VrUi;
using UnityEngine;
using UnityEngine.XR;

namespace NOVR;

public class APIBus : MonoBehaviour
{
    #region API Properties
    public static Camera MainCamera => SyntheticSceneCamera ?? _previousMainCamera;
    public static Camera CockpitHudCamera => SyntheticHudCamera ?? NOUIManager.I.CockpitHudCamera;
    internal static Camera? SyntheticSceneCamera { get; set; }
    internal static Camera? SyntheticHudCamera { get; set; }
    internal static bool UsesVrHudProjection => XRSettings.enabled || SyntheticHudCamera != null;
    public static GameObject CockpitHudReference => NOUIManager.I.CockpitHudReference;
    public static double AngleFromZero;
    //public static Vector3 TrackingCalibrationOffset => NOVRPoseDriver.TranslationCalibrationOffset;
    #endregion
    
    
    public static Action<Camera?, Camera?> OnMainCameraChanged;       
    private static Camera? _previousMainCamera; 
    
    

    
    private static APIBus? _current;


    private bool _loggedExtraEventsError = false;
    private HandoffState _state = HandoffState.NoState;
    
    public void Update()
    {
        if (!CheckExtraDispatchers()) return;


        var newMainCamera = Camera.main;                                                         
        if (newMainCamera != _previousMainCamera)                                                
        {                                                                                        
            OnMainCameraChanged(_previousMainCamera, newMainCamera);                             
            _previousMainCamera = newMainCamera;                                                 
        }                                                                                        
        
    }

    /// <summary>
    /// 
    /// </summary>
    /// <returns>Should continue executing</returns>
    /// <exception cref="Exception">If internal state is deemed impossible</exception>
    private bool CheckExtraDispatchers()
    {
        var oldState = _state;
        _state = GetDispatcherHandoffState(_state);
        switch (_state)
        {
            case HandoffState.NoState:
            case HandoffState.GodFuckingKnows:
                throw new Exception($"Invalid state in {typeof(APIBus)}! State: {_state}");
            case HandoffState.InitialDispatcher:
                _current = this;
                return true;
            case HandoffState.AwaitingPreviousDisposal:
                LogExtraDispatcher();
                return false;
            case HandoffState.ProperHandoff:
                _current = this;
                return true;
            case HandoffState.ImproperHandoff:
                _current = this;
                if (oldState == HandoffState.AwaitingPreviousDisposal)
                    Debug.LogWarning($"{typeof(APIBus)}: Successful handoff after suspicious state");
                return true;
        }
        throw new Exception("How did we get here?");
    }

    private HandoffState GetDispatcherHandoffState(HandoffState current)
    {
        bool isNull = _current is null;                             
        

        if (isNull) return HandoffState.InitialDispatcher;
        bool unityDisposed = _current != null;
        bool isUs = _current == this;
        if (isUs) return current;   
        if (unityDisposed)
        {
            if (current == HandoffState.NoState) return HandoffState.ProperHandoff;
            if (current == HandoffState.AwaitingPreviousDisposal) return HandoffState.ImproperHandoff;
        }

        return HandoffState.GodFuckingKnows;
    }

    private void LogExtraDispatcher()
    {
        if (!_loggedExtraEventsError) return;
        Debug.LogError($"Additional instances of {typeof(APIBus)}. This should not happen!");
        
        _loggedExtraEventsError = true;
    }



    private enum HandoffState
    {
        NoState,
        InitialDispatcher,          
        AwaitingPreviousDisposal,   
        ProperHandoff,                            
        ImproperHandoff,                   
        GodFuckingKnows = -1
    }
 
 
}
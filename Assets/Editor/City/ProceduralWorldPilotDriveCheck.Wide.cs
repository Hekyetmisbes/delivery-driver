using System;
using UnityEditor;
using UnityEngine;

namespace DeliveryDriver.EditorTools
{
    internal static partial class ProceduralWorldPilotDriveCheck
    {
        private const string WideLoopMenu="Tools/Delivery Driver/City/Run Wide District Minivan Closed Loop";
        private const string WideManualMenu="Tools/Delivery Driver/City/Open Wide District Manual Drive";

        [MenuItem(WideLoopMenu,false,19)]
        private static void RunWideDistrictLoop()
        {
            try{Check(dynamicTest:true,loopTest:true,wide:true);}
            catch(OperationCanceledException){Debug.Log("[ProceduralWorld] V9.1 wide loop cancelled; temporary objects removed.");}
            catch(Exception ex){Debug.LogError("[ProceduralWorld] V9.1 WIDE DRIVE BLOCKED: "+ex.Message);Debug.LogException(ex);}
            finally{EditorUtility.ClearProgressBar();}
        }

        [MenuItem(WideLoopMenu,true)]
        private static bool CanRunWideLoop()=>CanRun()&&!PilotManualDriveWindow.HasLiveSession;

        [MenuItem(WideManualMenu,false,20)]
        private static void RunWideDistrictManual()
        {
            if(PilotManualDriveWindow.HasLiveSession){PilotManualDriveWindow.FocusLiveSession();return;}
            try{Check(dynamicTest:true,manualTest:true,wide:true);}
            catch(OperationCanceledException){Debug.Log("[ProceduralWorld] V9.1 wide manual setup cancelled.");}
            catch(Exception ex){Debug.LogError("[ProceduralWorld] V9.1 WIDE MANUAL DRIVE BLOCKED: "+ex.Message);Debug.LogException(ex);}
            finally{EditorUtility.ClearProgressBar();}
        }

        [MenuItem(WideManualMenu,true)]
        private static bool CanRunWideManual()=>CanRun();
    }
}

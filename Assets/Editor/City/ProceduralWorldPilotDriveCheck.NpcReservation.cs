using System;
using System.Collections.Generic;
using System.Linq;
using TrafficSystem;
using TrafficSystem.Spline;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace DeliveryDriver.EditorTools
{
    internal static partial class ProceduralWorldPilotDriveCheck
    {
        private const string NpcReservationMenu="Tools/Delivery Driver/City/Developer Diagnostics/NPC/Turnaround and Planning/Run NPC Play Mode Terminal Reservation Pilot";
        private static NpcReservationProbe activeReservationProbe;

        [MenuItem(NpcReservationMenu,true)]
        private static bool CanRunNpcReservation()=>Application.isPlaying&&!EditorApplication.isPaused&&
            activeReservationProbe==null&&activeFrameSchedulerProbe==null&&activePoolProbe==null;

        [MenuItem(NpcReservationMenu,false,44)]
        private static void RunNpcReservation()
        {
            if(!CanRunNpcReservation())return;
            var name=SceneManager.GetActiveScene().name;
            if(name=="Game"||name=="MainMenu"||name.StartsWith("RoadRepairPilot_",StringComparison.Ordinal)||
                (RoadNetworkManager.Instance!=null&&RoadNetworkManager.Instance.roads.Count!=0)||
                UnityEngine.Object.FindObjectsByType<NpcCarAgent>(FindObjectsInactive.Exclude,FindObjectsSortMode.None).Length!=0)
            {
                Debug.LogError("[ProceduralWorld] V9.2e4i1 RESERVATION STOPPED: use a separate empty scene in Play Mode.");
                return;
            }
            activeReservationProbe=new NpcReservationProbe();
            activeReservationProbe.Begin();
        }

        // Native FixedUpdate hold on actual prefab clones; synthetic repeated
        // legs share one node. Local physics deliberately NOT simulated.
        private sealed class NpcReservationProbe
        {
            private sealed class Fixture
            {
                public NpcCarAgent Agent;
                public Rigidbody Body;
                public SplineRoad Road;
                public Vector3 Position;
                public Quaternion Rotation;
            }
            private Scene scene;
            private RoadIntersection node;
            private readonly Fixture[] vehicles=new Fixture[3];
            private int phase;
            private double started;
            private float fixedAt;
            private Func<bool> oldGuard;
            private AsyncOperation unloading;
            private bool cleaning,passed;
            private string failure;

            private static void Require(bool condition,string message)
            {
                if(!condition)throw new InvalidOperationException(message);
            }

            private GameObject NewObject(string name)
            {
                var obj=new GameObject(name);
                SceneManager.MoveGameObjectToScene(obj,scene);
                return obj;
            }

            public void Begin()
            {
                started=EditorApplication.timeSinceStartup;
                EditorApplication.update+=Tick;
                EditorApplication.playModeStateChanged+=PlayStateChanged;
                try
                {
                    Require(Time.timeScale>0f,"Positive timeScale required.");
                    var prefab=AssetDatabase.LoadAssetAtPath<GameObject>(NpcPilotPrefab);
                    Require(prefab!=null&&prefab.activeSelf&&prefab.GetComponent<NpcCarAgent>()!=null&&
                        prefab.GetComponentsInChildren<MonoBehaviour>(true).All(m=>m!=null&&(m is NpcCarAgent||m is NpcRecovery)),
                        "Expected existing NPC prefab.");
                    scene=SceneManager.CreateScene("PW Terminal Reservation "+Guid.NewGuid().ToString("N"),
                        new CreateSceneParameters(LocalPhysicsMode.Physics3D));
                    Require(scene.IsValid()&&scene.isLoaded&&scene.GetPhysicsScene().IsValid()&&
                        !scene.GetPhysicsScene().Equals(Physics.defaultPhysicsScene),"No isolated physics scene.");
                    var center=new Vector3(100f,0f,100f);
                    node=NewObject("Shared terminal").AddComponent<RoadIntersection>();
                    node.transform.position=center;
                    var routeField=typeof(NpcCarAgent).GetField("plannedRoute",
                        System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic);
                    for(int j=0;j<vehicles.Length;j++)
                    {
                        var heading=Quaternion.Euler(0f,j*120f,0f)*Vector3.forward;
                        var origin=center-heading*60f;
                        var road=NewObject("Incoming "+j).AddComponent<SplineRoad>();
                        road.laneWidth=2.1f;
                        road.SetLinearPath(new[]{origin,center});
                        road.startIntersection=NewObject("Start "+j).AddComponent<RoadIntersection>();
                        road.startIntersection.transform.position=origin;
                        road.endIntersection=node;
                        road.startIntersection.RegisterConnectedRoad(road);
                        node.RegisterConnectedRoad(road);
                        float t=road.DistanceToT(road.GetTotalLength()-6.7f);
                        var lane=road.GetLanePosition(t,true);
                        var npc=UnityEngine.Object.Instantiate(prefab,lane+Vector3.up*.3f,Quaternion.identity);
                        SceneManager.MoveGameObjectToScene(npc,scene);
                        var agent=npc.GetComponent<NpcCarAgent>();
                        var recovery=npc.GetComponent<NpcRecovery>();
                        if(recovery!=null)recovery.enabled=false;
                        var body=npc.GetComponent<Rigidbody>();
                        Require(agent.isActiveAndEnabled&&body!=null&&!body.isKinematic&&
                            npc.GetComponentsInChildren<WheelCollider>(false).Length==4,"Expected four-wheel dynamic clone.");
                        agent.InitializeOnRoad(road,t,true,false);
                        var route=routeField?.GetValue(agent) as List<SplineRoad>;
                        Require(route!=null,"Missing route list.");
                        route.Clear();route.Add(road);route.Add(road);
                        // Initial fixture placement only.
                        body.position=lane+Vector3.up*agent.GetGroundClearanceOffset();
                        body.rotation=Quaternion.LookRotation(road.GetTangent(t),Vector3.up);
                        vehicles[j]=new Fixture{Agent=agent,Body=body,Road=road,Position=body.position,Rotation=body.rotation};
                    }
                    Physics.SyncTransforms();
                    fixedAt=Time.fixedTime;
                    Debug.Log("[ProceduralWorld] V9.2e4i1 RESERVATION READY: three isolated prefab fixtures, one shared node.");
                }
                catch(Exception ex){Finish(false,ex.ToString());}
            }

            private void CheckHeld(Fixture v)
            {
                Require(v.Agent.isActiveAndEnabled&&v.Agent.IsWaitingForTurnaround&&
                    v.Agent.CurrentRoad==v.Road&&v.Agent.IsDrivingForwardOnRoad&&v.Agent.EditorPilotRouteCount==2&&
                    Vector3.Distance(v.Body.position,v.Position)<=.001f&&Quaternion.Angle(v.Body.rotation,v.Rotation)<=.05f&&
                    v.Body.linearVelocity.magnitude<.15f&&v.Body.angularVelocity.magnitude<.1f,
                    "Held pose, route or direction changed.");
                Require(v.Agent.GetComponentsInChildren<WheelCollider>(false).All(w=>Mathf.Abs(w.motorTorque)<.001f),
                    "Held NPC issued motor torque.");
            }

            private void Tick()
            {
                if(!Application.isPlaying)return;
                try
                {
                    if(cleaning)
                    {
                        if(unloading!=null&&!unloading.isDone)return;
                        Require(!scene.IsValid()||!scene.isLoaded,"Owned runtime scene did not unload.");
                        if(passed)Debug.Log("[ProceduralWorld] V9.2e4i1 NPC TERMINAL RESERVATION PILOT PASS: shared FIFO/mode exclusion, native hold, cancellation and lifecycle; no physics simulation or turnaround activation. Temporary runtime scene unloaded. Full Generate locked.");
                        else Debug.LogError("[ProceduralWorld] V9.2e4i1 RESERVATION STOPPED: "+failure);
                        Detach();return;
                    }
                    Require(EditorApplication.timeSinceStartup-started<60.0,"Reservation pilot timeout.");
                    if(Time.fixedTime<=fixedAt)return;
                    var a=vehicles[0].Agent;var b=vehicles[1].Agent;var c=vehicles[2].Agent;
                    if(phase==0)
                    {
                        if(!vehicles.All(v=>v.Agent.IsWaitingForTurnaround))return;
                        foreach(var v in vehicles)CheckHeld(v);
                        oldGuard=a.CaptureTurnaroundPlanningGuard();
                        Require(oldGuard()&&!a.HasTerminalTurnaroundReservation&&!a.HasQueuedTerminalTurnaroundReservation,
                            "Planning guard must not confer ownership.");
                        Require(node.RequestEntry(c),"Normal first owner rejected.");
                        Require(!a.TryRequestTerminalTurnaroundReservation()&&a.HasQueuedTerminalTurnaroundReservation&&
                            !b.TryRequestTerminalTurnaroundReservation()&&b.HasQueuedTerminalTurnaroundReservation&&
                            !oldGuard(),"Normal owner did not exclude terminal requests or planning guard survived request.");
                        Require(!node.RequestEntry(a),"Terminal waiter converted to normal.");
                        node.ExitIntersection(a);
                        Require(a.HasQueuedTerminalTurnaroundReservation,"Normal exit cancelled terminal queue.");
                        node.ExitIntersection(c);
                        Require(!b.TryRequestTerminalTurnaroundReservation()&&a.TryRequestTerminalTurnaroundReservation()&&
                            a.HasTerminalTurnaroundReservation&&!b.HasTerminalTurnaroundReservation,
                            "Shared FIFO bypass or duplicate owner.");
                        Require(a.TryRequestTerminalTurnaroundReservation()&&!node.RequestEntry(a)&&!node.RequestEntry(c),
                            "Terminal owner failed idempotency or normal exclusion.");
                        Require(!c.TryRequestTerminalTurnaroundReservation()&&!c.HasQueuedTerminalTurnaroundReservation,
                            "Normal waiter converted to terminal.");
                        node.ExitIntersection(a);
                        Require(a.HasTerminalTurnaroundReservation,"Normal exit cancelled terminal owner.");
                        Debug.Log("[ProceduralWorld] V9.2e4i1 SHARED FIFO AND MODE EXCLUSION PASS.");
                        fixedAt=Time.fixedTime;phase=1;return;
                    }
                    if(phase==1)
                    {
                        foreach(var v in vehicles)CheckHeld(v);
                        Require(a.HasTerminalTurnaroundReservation&&b.HasQueuedTerminalTurnaroundReservation&&
                            !node.RequestEntry(c),"Native terminal hold cleared reservation or allowed conflict.");
                        // Invalidate queued intent; its next native FixedUpdate
                        // must remove the waiter. Do not change vehicle pose.
                        b.IsControlledExternally=true;
                        fixedAt=Time.fixedTime;phase=2;return;
                    }
                    if(phase==2)
                    {
                        Require(a.HasTerminalTurnaroundReservation&&!b.HasQueuedTerminalTurnaroundReservation&&
                            !b.HasTerminalTurnaroundReservation&&!node.RequestEntry(c),
                            "Queued invalidation or owner hold failed.");
                        b.IsControlledExternally=false;
                        Require(!b.TryRequestTerminalTurnaroundReservation()&&b.HasQueuedTerminalTurnaroundReservation,
                            "Fresh waiter not queued behind normal claimant.");
                        b.CancelTerminalTurnaroundReservation();
                        Require(!b.HasQueuedTerminalTurnaroundReservation&&!b.HasTerminalTurnaroundReservation&&
                            !b.TryRequestTerminalTurnaroundReservation()&&b.HasQueuedTerminalTurnaroundReservation,
                            "Explicit queued cancellation/requeue failed.");
                        a.CancelTerminalTurnaroundReservation();
                        Require(!a.HasTerminalTurnaroundReservation&&!b.TryRequestTerminalTurnaroundReservation()&&
                            node.RequestEntry(c),"Cancellation did not preserve shared normal FIFO.");
                        node.ExitIntersection(c);
                        Require(b.TryRequestTerminalTurnaroundReservation()&&b.HasTerminalTurnaroundReservation,
                            "Terminal waiter not granted after normal exit.");
                        b.CancelTerminalTurnaroundReservation();
                        Require(a.TryRequestTerminalTurnaroundReservation()&&!b.TryRequestTerminalTurnaroundReservation(),
                            "Reacquisition failed.");
                        // Invalid held owner must remain exclusive until
                        // explicit cancellation/lifecycle, not auto-transfer.
                        a.IsControlledExternally=true;
                        fixedAt=Time.fixedTime;phase=3;return;
                    }
                    if(phase==3)
                    {
                        Require(a.HasTerminalTurnaroundReservation&&!a.TryRequestTerminalTurnaroundReservation()&&
                            !b.TryRequestTerminalTurnaroundReservation()&&!node.RequestEntry(c),
                            "Invalid owner transferred automatically.");
                        a.IsControlledExternally=false;
                        foreach(var v in vehicles)CheckHeld(v);
                        Debug.Log("[ProceduralWorld] V9.2e4i1 TERMINAL HOLD AND CANCELLATION PASS: invalid queue removed; invalid owner retained until lifecycle.");
                        a.ResetForPoolReturn();
                        Require(!a.HasTerminalTurnaroundReservation&&!a.HasQueuedTerminalTurnaroundReservation&&
                            b.TryRequestTerminalTurnaroundReservation(),"Pool reset failed to release owner.");
                        b.enabled=false;
                        Require(!b.HasTerminalTurnaroundReservation&&!b.HasQueuedTerminalTurnaroundReservation&&
                            node.RequestEntry(c),"OnDisable failed to release owner.");
                        node.ExitIntersection(c);
                        Require(c.TryRequestTerminalTurnaroundReservation(),"Final owner request failed.");
                        c.InitializeOnRoad(vehicles[2].Road,c.CurrentT,true,false);
                        Require(!c.HasTerminalTurnaroundReservation&&!c.HasQueuedTerminalTurnaroundReservation&&
                            node.RequestEntry(a),"InitializeOnRoad failed to clear owner.");
                        node.ExitIntersection(a);
                        Require(!node.HasEditorPilotEntry(a)&&!node.HasEditorPilotEntry(b)&&!node.HasEditorPilotEntry(c),
                            "Stale owner after lifecycle checks.");
                        Debug.Log("[ProceduralWorld] V9.2e4i1 RESERVATION LIFECYCLE PASS: reset, disable and reinitialize.");
                        Finish(true,null);
                    }
                }
                catch(Exception ex)
                {
                    if(cleaning){Debug.LogError("[ProceduralWorld] V9.2e4i1 RESERVATION STOPPED: "+ex);Detach();}
                    else Finish(false,ex.ToString());
                }
            }

            private void Finish(bool success,string reason)
            {
                passed=success;failure=reason;cleaning=true;
                foreach(var v in vehicles)if(v!=null&&v.Agent!=null)
                {
                    v.Agent.CancelTerminalTurnaroundReservation();
                    if(node!=null)node.ExitIntersection(v.Agent);
                    v.Agent.gameObject.SetActive(false);
                }
                if(scene.IsValid()&&scene.isLoaded)unloading=SceneManager.UnloadSceneAsync(scene);
            }

            private void PlayStateChanged(PlayModeStateChange state)
            {
                if(state==PlayModeStateChange.ExitingPlayMode)
                {
                    if(activeReservationProbe==this)
                        Debug.LogWarning("[ProceduralWorld] V9.2e4i1 RESERVATION STOPPED: exited Play Mode before final verification.");
                    Detach();
                }
            }

            private void Detach()
            {
                EditorApplication.update-=Tick;
                EditorApplication.playModeStateChanged-=PlayStateChanged;
                if(activeReservationProbe==this)activeReservationProbe=null;
            }
        }
    }
}

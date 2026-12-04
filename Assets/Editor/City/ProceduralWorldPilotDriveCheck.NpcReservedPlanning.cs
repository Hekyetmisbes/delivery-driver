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
        private const string NpcReservedPlanningMenu="Tools/Delivery Driver/City/Developer Diagnostics/NPC/Turnaround and Planning/Run NPC Play Mode Reserved Turnaround Planning Pilot";
        private static NpcReservedPlanningProbe activeReservedPlanningProbe;

        [MenuItem(NpcReservedPlanningMenu,true)]
        private static bool CanRunNpcReservedPlanning()=>Application.isPlaying&&!EditorApplication.isPaused&&
            activeReservedPlanningProbe==null&&activeReservationProbe==null&&activeFrameSchedulerProbe==null&&activePoolProbe==null;

        [MenuItem(NpcReservedPlanningMenu,false,45)]
        private static void RunNpcReservedPlanning()
        {
            if(!CanRunNpcReservedPlanning())return;
            var name=SceneManager.GetActiveScene().name;
            if(name=="Game"||name=="MainMenu"||name.StartsWith("RoadRepairPilot_",StringComparison.Ordinal)||
                (RoadNetworkManager.Instance!=null&&RoadNetworkManager.Instance.roads.Count!=0)||
                UnityEngine.Object.FindObjectsByType<NpcCarAgent>(FindObjectsInactive.Exclude,FindObjectsSortMode.None).Length!=0||
                UnityEngine.Object.FindObjectsByType<NpcTurnaroundPlanningScheduler>(FindObjectsInactive.Exclude,FindObjectsSortMode.None).Length!=0)
            {
                Debug.LogError("[ProceduralWorld] V9.2e4i2 RESERVED PLANNING STOPPED: use a separate empty scene in Play Mode.");
                return;
            }
            activeReservedPlanningProbe=new NpcReservedPlanningProbe();
            activeReservedPlanningProbe.Begin();
        }

        // Same stationary synthetic road dimensions as the measured
        // scheduler pilot; actual prefab/native hold, no local simulation.
        private sealed class NpcReservedPlanningProbe
        {
            private Scene scene;
            private Mesh mesh;
            private NpcCarAgent agent;
            private Rigidbody rb;
            private BoxCollider body;
            private WheelCollider[] wheels;
            private SplineRoad road;
            private NpcTurnaroundSurfaceSource source;
            private NpcTurnaroundPlanningScheduler scheduler;
            private NpcTurnaroundPlanningScheduler.Ticket ticket;
            private NpcTurnaroundPlanningSession prior;
            private NpcTurnaroundGeometry.SearchResult reference;
            private Vector3 position;
            private Quaternion rotation;
            private float fixedAt;
            private double started;
            private int phase,clearSamples;
            private double clearMs,blockedMs,freshMs;
            private int blockedSamples;
            private long firstUnits;
            private bool cleaning,passed;
            private string failure;
            private AsyncOperation unloading;

            private static void Require(bool condition,string message)
            {
                if(!condition)throw new InvalidOperationException(message);
            }

            private static void RequireRejected(Action action,string message)
            {
                bool rejected=false;
                try{action();}
                catch(InvalidOperationException){rejected=true;}
                Require(rejected,message);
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
                        "Expected existing active NPC prefab.");
                    int layer=LayerMask.NameToLayer("Road");
                    Require(layer>=0,"Missing Road layer.");
                    scene=SceneManager.CreateScene("PW Reserved Planning "+Guid.NewGuid().ToString("N"),
                        new CreateSceneParameters(LocalPhysicsMode.Physics3D));
                    Require(scene.IsValid()&&scene.isLoaded&&scene.GetPhysicsScene().IsValid()&&
                        !scene.GetPhysicsScene().Equals(Physics.defaultPhysicsScene),"No isolated local physics scene.");
                    var offset=Vector3.right*100f;
                    var root=NewObject("Reserved planning asphalt root");
                    var surface=NewObject("Asphalt");
                    surface.transform.SetParent(root.transform,false);
                    surface.transform.position=offset;surface.layer=layer;
                    mesh=new Mesh{name="PW temporary reserved planning asphalt"};
                    mesh.vertices=new[]{new Vector3(-7f,0f,-32f),new Vector3(7f,0f,-32f),
                        new Vector3(-7f,0f,32f),new Vector3(7f,0f,32f)};
                    mesh.triangles=new[]{0,2,1,1,2,3};mesh.RecalculateBounds();
                    surface.AddComponent<MeshCollider>().sharedMesh=mesh;
                    road=NewObject("Reserved road").AddComponent<SplineRoad>();
                    road.laneWidth=2.1f;
                    road.SetLinearPath(new[]{offset+Vector3.back*30f,offset+Vector3.forward*30f});
                    road.startIntersection=NewObject("Start").AddComponent<RoadIntersection>();
                    road.endIntersection=NewObject("Terminal").AddComponent<RoadIntersection>();
                    road.startIntersection.transform.position=offset+Vector3.back*30f;
                    road.endIntersection.transform.position=offset+Vector3.forward*30f;
                    road.startIntersection.RegisterConnectedRoad(road);
                    road.endIntersection.RegisterConnectedRoad(road);
                    float t=road.DistanceToT(road.GetTotalLength()-6.7f);
                    var lane=road.GetLanePosition(t,true);
                    var npc=UnityEngine.Object.Instantiate(prefab,lane+Vector3.up*.3f,Quaternion.identity);
                    SceneManager.MoveGameObjectToScene(npc,scene);
                    agent=npc.GetComponent<NpcCarAgent>();rb=npc.GetComponent<Rigidbody>();
                    body=npc.GetComponent<BoxCollider>();wheels=npc.GetComponentsInChildren<WheelCollider>(false);
                    var recovery=npc.GetComponent<NpcRecovery>();
                    if(recovery!=null)recovery.enabled=false;
                    Require(agent.isActiveAndEnabled&&rb!=null&&!rb.isKinematic&&body!=null&&wheels.Length==4,
                        "Expected dynamic four-wheel prefab.");
                    agent.InitializeOnRoad(road,t,true,false);
                    var routeField=typeof(NpcCarAgent).GetField("plannedRoute",
                        System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic);
                    var route=routeField?.GetValue(agent) as List<SplineRoad>;
                    Require(route!=null,"Missing route list.");
                    route.Clear();route.Add(road);route.Add(road);
                    // Initial fixture placement only.
                    rb.position=lane+Vector3.up*agent.GetGroundClearanceOffset();
                    rb.rotation=Quaternion.LookRotation(road.GetTangent(t),Vector3.up);
                    position=rb.position;rotation=rb.rotation;
                    Physics.SyncTransforms();
                    source=NpcTurnaroundSurfaceSource.Capture(root.transform);
                    Require(source.Count==1,"Expected one explicit asphalt surface.");
                    scheduler=NewObject("PW shared reserved planning scheduler").AddComponent<NpcTurnaroundPlanningScheduler>();
                    Require(scheduler.isActiveAndEnabled,"Scheduler not active.");
                    fixedAt=Time.fixedTime;
                    Debug.Log("[ProceduralWorld] V9.2e4i2 RESERVED PLANNING READY: isolated prefab, native hold and explicit asphalt.");
                }
                catch(Exception ex){Finish(false,ex.ToString());}
            }

            private void CheckHeld(bool owned)
            {
                Require(agent!=null&&agent.isActiveAndEnabled&&agent.IsWaitingForTurnaround&&
                    !agent.IsControlledExternally&&agent.CurrentRoad==road&&agent.IsDrivingForwardOnRoad&&
                    agent.EditorPilotRouteCount==2&&agent.HasTerminalTurnaroundReservation==owned&&
                    !agent.HasQueuedTerminalTurnaroundReservation&&
                    Vector3.Distance(rb.position,position)<=.001f&&Quaternion.Angle(rb.rotation,rotation)<=.05f&&
                    rb.linearVelocity.magnitude<.15f&&rb.angularVelocity.magnitude<.1f&&
                    wheels.All(w=>Mathf.Abs(w.motorTorque)<.001f),"Held pose, route, ownership or motor torque changed.");
            }

            private static bool SamePlan(NpcTurnaroundGeometry.SearchResult a,NpcTurnaroundGeometry.SearchResult b)
            {
                return a!=null&&b!=null&&a.Total==b.Total&&a.GoalRejected==b.GoalRejected&&
                    a.AsphaltRejected==b.AsphaltRejected&&a.OverlapRejected==b.OverlapRejected&&a.Passed==b.Passed&&
                    a.Steer==b.Steer&&a.Side==b.Side&&a.Angles!=null&&b.Angles!=null&&a.Angles.SequenceEqual(b.Angles)&&
                    Mathf.Abs(a.Length-b.Length)<.0001f&&Mathf.Abs(a.GoalError-b.GoalError)<.0001f&&
                    Mathf.Abs(a.HeadingError-b.HeadingError)<.0001f;
            }

            private double Recheck(NpcTurnaroundPlanningScheduler.Ticket t,out int samples,out int reason,out bool clear)
            {
                var clock=System.Diagnostics.Stopwatch.StartNew();
                clear=t.TryRevalidateSelected(out samples,out reason);
                return clock.Elapsed.TotalMilliseconds;
            }

            private void RejectLateOccupancy()
            {
                var heading=Vector3.ProjectOnPlane(rb.rotation*Vector3.forward,Vector3.up).normalized;
                var right=Vector3.Cross(Vector3.up,heading);
                var clearance=new NpcTurnaroundClearance(scene.GetPhysicsScene(),rb,body,wheels,
                    source.GetCurrentSurfaces(),rb.position,heading);
                var initialRear=rb.position+right*clearance.RearX+heading*clearance.RearZ;
                var rear=initialRear;float yaw=0f;
                float k=Mathf.Tan(reference.Steer*Mathf.Deg2Rad)/clearance.Wheelbase;
                for(int i=0;i<3;i++)
                {
                    float sign=i==1?-1f:1f;
                    NpcTurnaroundGeometry.AdvanceRearAxle(heading,right,rear,yaw,
                        reference.Angles[i]*Mathf.Deg2Rad/k*sign,k*reference.Side*sign,out Vector3 next,out float nextYaw);
                    rear=next;yaw=nextYaw;
                }
                var endpoint=clearance.RootAt(rear,yaw);
                Require(clearance.TryAsphaltHeight(endpoint,out float endHeight)&&
                    clearance.TryAsphaltHeight(rb.position,out _),"Missing endpoint asphalt.");
                Require(clearance.TryAsphaltHeight(rb.position,out float startHeight),"Missing start asphalt.");
                endpoint.y=endHeight+rb.position.y-startHeight;
                var endRotation=Quaternion.LookRotation(heading*Mathf.Cos(yaw)+right*Mathf.Sin(yaw),Vector3.up);
                var blocker=NewObject("PW reserved late foreign body");
                blocker.transform.SetPositionAndRotation(endpoint+endRotation*body.center+Vector3.up*20f,endRotation);
                var collider=blocker.AddComponent<BoxCollider>();collider.size=Vector3.one*.5f;
                var foreign=blocker.AddComponent<Rigidbody>();foreign.isKinematic=true;foreign.useGravity=false;
                try
                {
                    Physics.SyncTransforms();
                    Require(ticket.TryRevalidateSelected(out int outside,out int outsideReason)&&
                        outside==clearSamples&&outsideReason==0,"Unrelated body changed clearance.");
                    // Only obstacle position changes, not NPC.
                    foreign.position=endpoint+endRotation*body.center;
                    Physics.SyncTransforms();
                    Require(clearance.CheckPose(initialRear,0f)==0&&clearance.CheckPose(rear,yaw)==2,
                        "Blocker did not isolate late endpoint overlap.");
                    blockedMs=Recheck(ticket,out blockedSamples,out int reason,out bool clear);
                    Require(!clear&&reason==2&&blockedSamples>0&&blockedSamples<=clearSamples&&ticket.Cancelled&&
                        !ticket.TryGetResult(out _)&&agent.HasTerminalTurnaroundReservation,
                        "Blocked ticket not revoked or reservation implicitly released.");
                }
                finally
                {
                    collider.enabled=false;
                    UnityEngine.Object.Destroy(blocker);
                    Physics.SyncTransforms();
                }
                Require(!ticket.TryGetResult(out _)&&!ticket.TryRevalidateSelected(out _,out _)&&ticket.WorkUnits==firstUnits,
                    "Blocked ticket revived after obstacle removal.");
            }

            private void Tick()
            {
                if(!Application.isPlaying)return;
                try
                {
                    if(cleaning)
                    {
                        if(unloading!=null&&!unloading.isDone)return;
                        Require(!scene.IsValid()||!scene.isLoaded,"Owned scene did not unload.");
                        if(mesh!=null)UnityEngine.Object.Destroy(mesh);
                        if(passed)Debug.Log("[ProceduralWorld] V9.2e4i2 NPC RESERVED TURNAROUND PLANNING PILOT PASS: "+
                            "clear "+clearSamples+" samples/"+clearMs.ToString("F3")+" ms, blocked "+blockedSamples+
                            " samples/"+blockedMs.ToString("F3")+" ms, fresh "+freshMs.ToString("F3")+" ms; "+
                            "scheduler max "+schedulerMax.ToString("F3")+" ms; reservation-bound tickets, stale grant revocation, "+
                            "explicit cleanup and native hold; no motion, dynamic prediction or runtime activation. Temporary runtime scene unloaded. Full Generate locked.");
                        else Debug.LogError("[ProceduralWorld] V9.2e4i2 RESERVED PLANNING STOPPED: "+failure);
                        Detach();return;
                    }
                    Require(EditorApplication.timeSinceStartup-started<120.0,"Reserved planning pilot timeout.");
                    if(phase==0)
                    {
                        if(Time.fixedTime<=fixedAt||!agent.IsWaitingForTurnaround)return;
                        CheckHeld(false);
                        RequireRejected(()=>scheduler.EnqueueReserved(agent,source,body,wheels),"Unreserved ticket accepted.");
                        prior=NpcTurnaroundPlanningSession.Begin(agent,source,body,wheels);
                        Require(prior.Advance(1,2.0)>0,"Unreserved advisory search not started.");
                        Require(agent.TryRequestTerminalTurnaroundReservation(),"Reservation not granted.");
                        Require(prior.Advance(32,2.0)==0&&prior.IsInvalidated&&!prior.TryGetResult(out _),
                            "Unreserved advisory work survived grant.");
                        prior.Dispose();prior=null;
                        RequireRejected(()=>scheduler.Enqueue(agent,source,body,wheels),"Unreserved ticket accepted under grant.");
                        ticket=scheduler.EnqueueReserved(agent,source,body,wheels);
                        RequireRejected(()=>scheduler.EnqueueReserved(agent,source,body,wheels),"Duplicate ticket accepted.");
                        CheckHeld(true);
                        phase=1;
                        Debug.Log("[ProceduralWorld] V9.2e4i2 RESERVED REQUEST GUARD PASS: unreserved work revoked; explicit granted ticket queued.");
                        return;
                    }
                    if(phase==1)
                    {
                        CheckHeld(true);
                        Require(!ticket.Cancelled,"Reserved ticket unexpectedly cancelled.");
                        if(!ticket.Finished)return;
                        Require(ticket.TryGetResult(out reference)&&reference.Total==1782&&reference.Passed>0&&
                            ticket.WorkUnits>0&&ticket.Slices>1,"No valid scheduled reserved plan.");
                        firstUnits=ticket.WorkUnits;
                        clearMs=Recheck(ticket,out clearSamples,out int reason,out bool clear);
                        Require(clear&&clearSamples>0&&reason==0,"Clear reserved ticket recheck rejected.");
                        Debug.Log("[ProceduralWorld] V9.2e4i2 RESERVED TICKET REVALIDATION PASS: "+reference.Passed+
                            " accepted candidates, "+firstUnits+" work units, "+clearSamples+" samples/"+clearMs.ToString("F3")+" ms.");
                        RejectLateOccupancy();
                        CheckHeld(true);
                        scheduler.Cancel(ticket);
                        agent.CancelTerminalTurnaroundReservation();
                        CheckHeld(false);
                        Require(agent.TryRequestTerminalTurnaroundReservation(),"Fresh reservation denied.");
                        ticket=scheduler.EnqueueReserved(agent,source,body,wheels);
                        phase=2;
                        Debug.Log("[ProceduralWorld] V9.2e4i2 RESERVED LATE OCCUPANCY PASS: overlap reason 2, sticky ticket revocation and explicit pre-motion cleanup.");
                        return;
                    }
                    if(phase==2)
                    {
                        CheckHeld(true);
                        Require(!ticket.Cancelled,"Fresh ticket unexpectedly cancelled.");
                        if(!ticket.Finished)return;
                        Require(ticket.TryGetResult(out var fresh)&&SamePlan(reference,fresh)&&ticket.WorkUnits==firstUnits,
                            "Fresh reservation geometry differs.");
                        freshMs=Recheck(ticket,out int samples,out int reason,out bool clear);
                        Require(clear&&samples==clearSamples&&reason==0,"Fresh recheck differs.");
                        // Release/reacquire before the old completed ticket
                        // observes either transition. Exact grant binding must
                        // reject it even though pose, route and node match.
                        agent.CancelTerminalTurnaroundReservation();
                        Require(agent.TryRequestTerminalTurnaroundReservation(),"Same-node reacquisition failed.");
                        Require(!ticket.TryGetResult(out _)&&ticket.Cancelled&&!ticket.TryRevalidateSelected(out _,out _)&&
                            agent.HasTerminalTurnaroundReservation,"Old ticket survived reacquisition.");
                        scheduler.Cancel(ticket);
                        CheckHeld(true);
                        ticket=scheduler.EnqueueReserved(agent,source,body,wheels);
                        agent.CancelTerminalTurnaroundReservation();
                        phase=3;return;
                    }
                    if(phase==3)
                    {
                        CheckHeld(false);
                        if(!ticket.Cancelled)return;
                        Require(!ticket.Finished&&scheduler.PendingCount==0&&!ticket.TryGetResult(out _)&&
                            !ticket.TryRevalidateSelected(out _,out _),"Pending ticket survived release.");
                        Require(scheduler.MaxFrameUnits<=NpcTurnaroundPlanningScheduler.WorkBudget,
                            "Shared scheduler work budget exceeded.");
                        schedulerMax=scheduler.MaxFrameMilliseconds;
                        Debug.Log("[ProceduralWorld] V9.2e4i2 RESERVATION GENERATION AND CLEANUP PASS: completed and pending ticket revocation; max "+
                            scheduler.MaxFrameUnits+" units/frame, "+schedulerMax.ToString("F3")+" ms, "+
                            scheduler.OverSoftFrames+" frames above soft target.");
                        Finish(true,null);
                    }
                }
                catch(Exception ex)
                {
                    if(cleaning){Debug.LogError("[ProceduralWorld] V9.2e4i2 RESERVED PLANNING STOPPED: "+ex);Detach();}
                    else Finish(false,ex.ToString());
                }
            }

            private double schedulerMax;

            private void Finish(bool success,string reason)
            {
                passed=success;failure=reason;cleaning=true;
                if(prior!=null){prior.Dispose();prior=null;}
                if(scheduler!=null){scheduler.Cancel(ticket);scheduler.enabled=false;}
                if(agent!=null){agent.CancelTerminalTurnaroundReservation();agent.gameObject.SetActive(false);}
                if(scene.IsValid()&&scene.isLoaded)unloading=SceneManager.UnloadSceneAsync(scene);
            }

            private void PlayStateChanged(PlayModeStateChange state)
            {
                if(state==PlayModeStateChange.ExitingPlayMode)
                {
                    if(activeReservedPlanningProbe==this)
                        Debug.LogWarning("[ProceduralWorld] V9.2e4i2 RESERVED PLANNING STOPPED: exited Play Mode before final verification.");
                    Detach();
                }
            }

            private void Detach()
            {
                EditorApplication.update-=Tick;
                EditorApplication.playModeStateChanged-=PlayStateChanged;
                if(activeReservedPlanningProbe==this)activeReservedPlanningProbe=null;
            }
        }
    }
}

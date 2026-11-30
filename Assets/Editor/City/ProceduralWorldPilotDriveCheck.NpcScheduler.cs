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
        private const string NpcFrameSchedulerMenu="Tools/Delivery Driver/City/Run NPC Play Mode Turnaround Scheduler Pilot";
        private static NpcFrameSchedulerProbe activeFrameSchedulerProbe;

        [MenuItem(NpcFrameSchedulerMenu,true)]
        private static bool CanRunNpcFrameScheduler()=>Application.isPlaying&&!EditorApplication.isPaused&&
            activeFrameSchedulerProbe==null&&activePoolProbe==null;

        [MenuItem(NpcFrameSchedulerMenu,false,43)]
        private static void RunNpcFrameScheduler()
        {
            if(!CanRunNpcFrameScheduler())return;
            var sceneName=SceneManager.GetActiveScene().name;
            if(sceneName=="Game"||sceneName=="MainMenu"||sceneName.StartsWith("RoadRepairPilot_",StringComparison.Ordinal)||
                (RoadNetworkManager.Instance!=null&&RoadNetworkManager.Instance.roads.Count!=0)||
                UnityEngine.Object.FindObjectsByType<NpcCarAgent>(FindObjectsInactive.Exclude,FindObjectsSortMode.None).Length!=0)
            {
                Debug.LogError("[ProceduralWorld] V9.2e4g SCHEDULER STOPPED: use a separate empty scene in Play Mode.");
                return;
            }
            activeFrameSchedulerProbe=new NpcFrameSchedulerProbe();
            activeFrameSchedulerProbe.Begin();
        }

        // Scheduler-only runtime fixture: actual prefab and native held
        // agent Update/FixedUpdate, but deliberately no local physics simulation.
        // Synthetic separated roads, no driving/traffic certification.
        private sealed class NpcFrameSchedulerProbe
        {
            private sealed class Vehicle
            {
                public NpcCarAgent Agent;
                public Rigidbody Body;
                public BoxCollider Box;
                public WheelCollider[] Wheels;
                public SplineRoad Road;
                public Vector3 Position;
                public Quaternion Rotation;
                public NpcTurnaroundGeometry.SearchResult Reference;
                public NpcTurnaroundPlanningScheduler.Ticket Ticket;
            }

            private Scene scene;
            private Mesh asphaltMesh;
            private NpcTurnaroundSurfaceSource source;
            private NpcTurnaroundPlanningScheduler scheduler;
            private readonly List<Vehicle> vehicles=new List<Vehicle>();
            private int phase,readyFrame,lastObservedFrame=-1,maxUnits,observedFrames,overSoft;
            private double wallStart,cumulativeMs,maxMs;
            private AsyncOperation unloading;
            private string outcome;
            private NpcTurnaroundPlanningScheduler.Ticket staleTicket,shutdownTicket;
            private long staleUnits;

            private static void Require(bool condition,string message)
            {
                if(!condition)throw new InvalidOperationException(message);
            }

            private GameObject NewObject(string label)
            {
                var obj=new GameObject(label);
                SceneManager.MoveGameObjectToScene(obj,scene);
                return obj;
            }

            public void Begin()
            {
                wallStart=EditorApplication.timeSinceStartup;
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
                    scene=SceneManager.CreateScene("PW NPC Turnaround Scheduler "+Guid.NewGuid().ToString("N"),
                        new CreateSceneParameters(LocalPhysicsMode.Physics3D));
                    Require(scene.IsValid()&&scene.isLoaded&&scene.GetPhysicsScene().IsValid()&&
                        !scene.GetPhysicsScene().Equals(Physics.defaultPhysicsScene),"No isolated runtime physics scene.");
                    var root=NewObject("Scheduler asphalt fixture");
                    asphaltMesh=new Mesh{name="PW temporary scheduler asphalt"};
                    asphaltMesh.vertices=new[]{new Vector3(-7f,0f,-32f),new Vector3(7f,0f,-32f),
                        new Vector3(-7f,0f,32f),new Vector3(7f,0f,32f)};
                    asphaltMesh.triangles=new[]{0,2,1,1,2,3};
                    asphaltMesh.RecalculateBounds();
                    for(int i=0;i<2;i++)
                    {
                        var offset=Vector3.right*(100f+i*100f);
                        var surfaceObject=NewObject("Asphalt");
                        surfaceObject.transform.SetParent(root.transform,false);
                        surfaceObject.transform.position=offset;
                        surfaceObject.layer=layer;
                        surfaceObject.AddComponent<MeshCollider>().sharedMesh=asphaltMesh;

                        var road=NewObject("Scheduler road "+i).AddComponent<SplineRoad>();
                        road.laneWidth=2.1f;
                        road.SetLinearPath(new[]{offset+Vector3.back*30f,offset+Vector3.forward*30f});
                        road.startIntersection=NewObject("Start "+i).AddComponent<RoadIntersection>();
                        road.endIntersection=NewObject("Terminal "+i).AddComponent<RoadIntersection>();
                        road.startIntersection.transform.position=offset+Vector3.back*30f;
                        road.endIntersection.transform.position=offset+Vector3.forward*30f;
                        road.startIntersection.RegisterConnectedRoad(road);
                        road.endIntersection.RegisterConnectedRoad(road);
                        float t=road.DistanceToT(road.GetTotalLength()-6.7f);
                        var lane=road.GetLanePosition(t,true);
                        var npc=UnityEngine.Object.Instantiate(prefab,lane+Vector3.up*.3f,Quaternion.identity);
                        SceneManager.MoveGameObjectToScene(npc,scene);
                        var agent=npc.GetComponent<NpcCarAgent>();
                        var recovery=npc.GetComponent<NpcRecovery>();
                        if(recovery!=null)recovery.enabled=false;
                        var rb=npc.GetComponent<Rigidbody>();
                        var wheels=npc.GetComponentsInChildren<WheelCollider>(false);
                        var box=npc.GetComponent<BoxCollider>();
                        Require(agent.isActiveAndEnabled&&rb!=null&&!rb.isKinematic&&box!=null&&wheels.Length==4,
                            "Expected existing dynamic four-wheel NPC with root body.");
                        agent.InitializeOnRoad(road,t,true,false);
                        // Explicit fixture route seed only; actual FixedUpdate
                        // decides the terminal hold. No private hold flag write.
                        var routeField=typeof(NpcCarAgent).GetField("plannedRoute",
                            System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic);
                        var route=routeField?.GetValue(agent) as List<SplineRoad>;
                        Require(route!=null,"Missing existing route list.");
                        route.Clear();route.Add(road);route.Add(road);
                        rb.position=lane+Vector3.up*agent.GetGroundClearanceOffset();
                        rb.rotation=Quaternion.LookRotation(road.GetTangent(t),Vector3.up);
                        vehicles.Add(new Vehicle{Agent=agent,Body=rb,Box=box,Wheels=wheels,Road=road});
                    }
                    Physics.SyncTransforms();
                    source=NpcTurnaroundSurfaceSource.Capture(root.transform);
                    Require(source.Count==2,"Expected two explicit asphalt surfaces.");
                    scheduler=NewObject("PW shared planning scheduler").AddComponent<NpcTurnaroundPlanningScheduler>();
                    Require(scheduler.isActiveAndEnabled,"Scheduler is not active.");
                    readyFrame=Time.frameCount;
                    Debug.Log("[ProceduralWorld] V9.2e4g PLAY MODE SCHEDULER READY: two isolated stationary NPC fixtures; waiting for native terminal hold.");
                }
                catch(Exception ex){Fail(ex);}
            }

            private static bool SamePlan(NpcTurnaroundGeometry.SearchResult a,NpcTurnaroundGeometry.SearchResult b)
            {
                return a!=null&&b!=null&&a.Total==b.Total&&a.GoalRejected==b.GoalRejected&&
                    a.AsphaltRejected==b.AsphaltRejected&&a.OverlapRejected==b.OverlapRejected&&a.Passed==b.Passed&&
                    a.Steer==b.Steer&&a.Side==b.Side&&a.Angles!=null&&b.Angles!=null&&a.Angles.SequenceEqual(b.Angles)&&
                    Mathf.Abs(a.Length-b.Length)<.0001f&&Mathf.Abs(a.GoalError-b.GoalError)<.0001f&&
                    Mathf.Abs(a.HeadingError-b.HeadingError)<.0001f;
            }

            private void CheckHeld(Vehicle v)
            {
                Require(v.Agent!=null&&v.Agent.gameObject.scene==scene&&v.Agent.IsWaitingForTurnaround&&
                    !v.Agent.IsControlledExternally&&v.Agent.CurrentRoad==v.Road&&v.Agent.IsDrivingForwardOnRoad&&
                    v.Agent.EditorPilotRouteCount==2&&Vector3.Distance(v.Body.position,v.Position)<=.001f&&
                    Quaternion.Angle(v.Body.rotation,v.Rotation)<=.05f&&v.Body.linearVelocity.magnitude<.15f&&
                    v.Body.angularVelocity.magnitude<.1f,"Held fixture changed pose/route or ownership.");
            }

            private void Tick()
            {
                if(!Application.isPlaying)return;
                try
                {
                    Require(EditorApplication.timeSinceStartup-wallStart<120.0,"Scheduler pilot wall-clock timeout.");
                    if(phase==4)
                    {
                        if(unloading!=null&&!unloading.isDone)return;
                        Require(!scene.IsValid()||!scene.isLoaded,"Owned runtime scene did not unload.");
                        if(asphaltMesh!=null)UnityEngine.Object.Destroy(asphaltMesh);
                        Debug.Log(outcome+" Temporary runtime scene unloaded. Full Generate locked.");
                        Detach();return;
                    }
                    if(phase==0)
                    {
                        if(Time.frameCount<=readyFrame||!vehicles.All(v=>v.Agent.IsWaitingForTurnaround))return;
                        foreach(var v in vehicles)
                        {
                            v.Position=v.Body.position;v.Rotation=v.Body.rotation;
                            CheckHeld(v);
                            using(var reference=NpcTurnaroundPlanningSession.Begin(v.Agent,source,v.Box,v.Wheels))
                            {
                                Require(reference.Advance(int.MaxValue,double.MaxValue)>0&&
                                    reference.TryGetResult(out v.Reference)&&v.Reference.Total==1782&&v.Reference.Passed>0,
                                    "No valid complete synthetic reference geometry.");
                            }
                            v.Ticket=scheduler.Enqueue(v.Agent,source,v.Box,v.Wheels);
                        }
                        bool duplicateRejected=false;
                        try{scheduler.Enqueue(vehicles[0].Agent,source,vehicles[0].Box,vehicles[0].Wheels);}
                        catch(InvalidOperationException){duplicateRejected=true;}
                        Require(duplicateRejected&&scheduler.PendingCount==2,"Duplicate request was not rejected.");
                        phase=1;
                        Debug.Log("[ProceduralWorld] V9.2e4g TWO GUARDED REQUESTS QUEUED: reference candidates "+
                            vehicles[0].Reference.Passed+"/"+vehicles[1].Reference.Passed+" accepted; duplicate rejected.");
                        return;
                    }
                    if(phase==1)
                    {
                        if(scheduler.LastProcessedFrame!=lastObservedFrame&&scheduler.LastProcessedFrame>=0)
                        {
                            lastObservedFrame=scheduler.LastProcessedFrame;observedFrames++;
                            maxUnits=Mathf.Max(maxUnits,scheduler.LastFrameUnits);
                            maxMs=Math.Max(maxMs,scheduler.LastFrameMilliseconds);
                            cumulativeMs+=scheduler.LastFrameMilliseconds;
                            if(scheduler.LastFrameMilliseconds>NpcTurnaroundPlanningScheduler.SoftMilliseconds)overSoft++;
                            Require(scheduler.LastFrameUnits<=NpcTurnaroundPlanningScheduler.WorkBudget,"Shared per-frame unit budget exceeded.");
                        }
                        foreach(var v in vehicles)
                        {
                            CheckHeld(v);
                            Require(!v.Ticket.Cancelled,"Stable scheduled ticket was cancelled.");
                            if(!v.Ticket.Finished)Require(!v.Ticket.TryGetResult(out _),"Partial plan exposed.");
                        }
                        var first=vehicles[0].Ticket;var second=vehicles[1].Ticket;
                        if(!first.Finished&&!second.Finished)
                            Require(Math.Abs(first.Slices-second.Slices)<=1,"Round-robin fairness failed.");
                        if(!first.Finished||!second.Finished)return;
                        Require(first.Slices>1&&second.Slices>1&&first.LastSliceFrame!=second.LastSliceFrame&&
                            scheduler.ProcessedFrames==first.Slices+second.Slices&&scheduler.PendingCount==0,
                            "One-slice-per-frame accounting failed.");
                        foreach(var v in vehicles)
                            Require(v.Ticket.TryGetResult(out var plan)&&SamePlan(v.Reference,plan),"Scheduled result differs from reference.");
                        Debug.Log("[ProceduralWorld] V9.2e4g TWO REQUEST SCHEDULING PASS: "+
                            first.Slices+"/"+second.Slices+" slices, "+scheduler.ProcessedFrames+
                            " processed Unity frames, "+first.WorkUnits+"/"+second.WorkUnits+" work units; "+
                            "identical reference plans, observed "+observedFrames+" frames, observed max "+maxUnits+
                            "/32 units, cumulative observed "+cumulativeMs.ToString("F3")+" ms, max observed "+
                            maxMs.ToString("F3")+" ms, "+overSoft+" observed frames above 2ms soft target.");
                        scheduler.Cancel(first);scheduler.Cancel(second);
                        var v0=vehicles[0];
                        staleTicket=scheduler.Enqueue(v0.Agent,source,v0.Box,v0.Wheels);
                        phase=2;
                        return;
                    }
                    if(phase==2)
                    {
                        Require(!staleTicket.Finished,"Invalidation probe completed too early.");
                        if(staleTicket.WorkUnits==0)return;
                        staleUnits=staleTicket.WorkUnits;
                        vehicles[0].Agent.IsControlledExternally=true;
                        phase=3;
                        return;
                    }
                    if(!staleTicket.Cancelled)return;
                    Require(staleTicket.WorkUnits==staleUnits&&!staleTicket.TryGetResult(out _)&&scheduler.PendingCount==0,
                        "Stale scheduled ticket continued or exposed a plan.");
                    vehicles[0].Agent.IsControlledExternally=false;
                    var v1=vehicles[1];
                    shutdownTicket=scheduler.Enqueue(v1.Agent,source,v1.Box,v1.Wheels);
                    scheduler.enabled=false;
                    Require(shutdownTicket.Cancelled&&!shutdownTicket.TryGetResult(out _)&&scheduler.PendingCount==0&&
                        shutdownTicket.WorkUnits==0,"Scheduler disable retained pending work.");
                    foreach(var v in vehicles)CheckHeld(v);
                    Debug.Log("[ProceduralWorld] V9.2e4g SCHEDULER INVALIDATION AND DISABLE PASS: stale ownership cancelled, disable discarded queued work.");
                    Finish("[ProceduralWorld] V9.2e4g NPC PLAY MODE TURNAROUND SCHEDULER PILOT PASS: "+
                        "two guarded requests, shared Update budget and round-robin, identical stationary fixture plans, cancellation and disable cleanup; "+
                        "no maneuver, no local physics simulation, no moving traffic or real district FPS certification.");
                }
                catch(Exception ex){Fail(ex);}
            }

            private void Finish(string message)
            {
                outcome=message;phase=4;
                if(scheduler!=null)scheduler.enabled=false;
                if(scene.IsValid()&&scene.isLoaded)unloading=SceneManager.UnloadSceneAsync(scene);
            }

            private void Fail(Exception ex)
            {
                Debug.LogError("[ProceduralWorld] V9.2e4g SCHEDULER STOPPED: "+ex.Message);
                Debug.LogException(ex);
                if(phase==4){Detach();return;}
                try{Finish("[ProceduralWorld] V9.2e4g scheduler cleanup");}
                catch(Exception cleanup){Debug.LogException(cleanup);Detach();}
            }

            private void PlayStateChanged(PlayModeStateChange state)
            {
                if(state!=PlayModeStateChange.ExitingPlayMode)return;
                if(scheduler!=null)scheduler.enabled=false;
                if(asphaltMesh!=null)UnityEngine.Object.Destroy(asphaltMesh);
                Debug.Log("[ProceduralWorld] V9.2e4g SCHEDULER CANCELLED by Play Mode exit.");
                Detach();
            }

            private void Detach()
            {
                EditorApplication.update-=Tick;
                EditorApplication.playModeStateChanged-=PlayStateChanged;
                activeFrameSchedulerProbe=null;
            }
        }
    }
}

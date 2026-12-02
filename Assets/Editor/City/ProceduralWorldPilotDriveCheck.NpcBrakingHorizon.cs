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
        private const string NpcBrakingHorizonMenu="Tools/Delivery Driver/City/Developer Diagnostics/NPC/Turnaround and Planning/Run NPC Play Mode Turnaround Braking Horizon Pilot";
        private static NpcBrakingHorizonProbe activeBrakingHorizonProbe;

        [MenuItem(NpcBrakingHorizonMenu,true)]
        private static bool CanRunNpcBrakingHorizon()=>Application.isPlaying&&!EditorApplication.isPaused&&
            activeBrakingHorizonProbe==null&&activeReservedPlanningProbe==null&&activeReservationProbe==null&&
            activeFrameSchedulerProbe==null&&activePoolProbe==null;

        [MenuItem(NpcBrakingHorizonMenu,false,46)]
        private static void RunNpcBrakingHorizon()
        {
            if(!CanRunNpcBrakingHorizon())return;
            var name=SceneManager.GetActiveScene().name;
            if(name=="Game"||name=="MainMenu"||name.StartsWith("RoadRepairPilot_",StringComparison.Ordinal)||
                (RoadNetworkManager.Instance!=null&&RoadNetworkManager.Instance.roads.Count!=0)||
                UnityEngine.Object.FindObjectsByType<NpcCarAgent>(FindObjectsInactive.Exclude,FindObjectsSortMode.None).Length!=0)
            {
                Debug.LogError("[ProceduralWorld] V9.2e4j1 BRAKING HORIZON STOPPED: use a separate empty scene in Play Mode.");
                return;
            }
            activeBrakingHorizonProbe=new NpcBrakingHorizonProbe();
            activeBrakingHorizonProbe.Begin();
        }

        // Read-only geometry/occupancy probe, not a moving NPC brake test.
        private sealed class NpcBrakingHorizonProbe
        {
            private Scene scene;
            private Mesh mesh;
            private NpcCarAgent agent;
            private Rigidbody rb;
            private BoxCollider body;
            private WheelCollider[] wheels;
            private SplineRoad road;
            private NpcTurnaroundSurfaceSource source;
            private Vector3 position;
            private Quaternion rotation;
            private float fixedAt;
            private double started;
            private bool cleaning,passed;
            private string failure,summary;
            private AsyncOperation unloading;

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
                        "Expected existing active NPC prefab.");
                    int layer=LayerMask.NameToLayer("Road");
                    Require(layer>=0,"Missing Road layer.");
                    scene=SceneManager.CreateScene("PW Braking Horizon "+Guid.NewGuid().ToString("N"),
                        new CreateSceneParameters(LocalPhysicsMode.Physics3D));
                    Require(scene.IsValid()&&scene.isLoaded&&scene.GetPhysicsScene().IsValid()&&
                        !scene.GetPhysicsScene().Equals(Physics.defaultPhysicsScene),"No isolated local physics scene.");
                    var offset=Vector3.right*100f;
                    var root=NewObject("Braking horizon asphalt root");
                    var surface=NewObject("Asphalt");
                    surface.transform.SetParent(root.transform,false);
                    surface.transform.position=offset;surface.layer=layer;
                    mesh=new Mesh{name="PW temporary braking horizon asphalt"};
                    mesh.vertices=new[]{new Vector3(-7f,0f,-32f),new Vector3(7f,0f,-32f),
                        new Vector3(-7f,0f,32f),new Vector3(7f,0f,32f)};
                    mesh.triangles=new[]{0,2,1,1,2,3};mesh.RecalculateBounds();
                    surface.AddComponent<MeshCollider>().sharedMesh=mesh;
                    road=NewObject("Braking horizon road").AddComponent<SplineRoad>();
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
                    fixedAt=Time.fixedTime;
                    Debug.Log("[ProceduralWorld] V9.2e4j1 BRAKING HORIZON READY: isolated prefab, native hold and explicit asphalt.");
                }
                catch(Exception ex){Finish(false,ex.ToString());}
            }


            private void CheckHeld()
            {
                Require(agent!=null&&agent.isActiveAndEnabled&&agent.IsWaitingForTurnaround&&
                    !agent.IsControlledExternally&&agent.CurrentRoad==road&&agent.IsDrivingForwardOnRoad&&
                    agent.EditorPilotRouteCount==2&&!agent.HasTerminalTurnaroundReservation&&
                    !agent.HasQueuedTerminalTurnaroundReservation&&
                    Vector3.Distance(rb.position,position)<=.001f&&Quaternion.Angle(rb.rotation,rotation)<=.05f&&
                    rb.linearVelocity.magnitude<.15f&&rb.angularVelocity.magnitude<.1f&&
                    wheels.All(w=>Mathf.Abs(w.motorTorque)<.001f),"Held pose, route, ownership or motor torque changed.");
            }

            private void CheckSampling(Vector3 heading,Vector3 rear,float wheelbase)
            {
                int calls=0;
                int Clear(Vector3 p,float yaw){calls++;return 0;}
                Require(!NpcTurnaroundGeometry.CheckBrakingHorizon(heading,rear,0f,1.01f,1,0f,wheelbase,Clear,
                    out int invalidCount,out int invalidReason,out _)&&calls==0&&invalidCount==0&&invalidReason==-1,
                    "Out-of-envelope speed not rejected.");
                Require(!NpcTurnaroundGeometry.CheckBrakingHorizon(heading,rear,0f,float.NaN,1,0f,wheelbase,Clear,
                    out _,out _,out _)&&calls==0,"Nonfinite speed accepted.");
                Require(NpcTurnaroundGeometry.CheckBrakingHorizon(heading,rear,0f,0f,1,0f,wheelbase,Clear,
                    out int stoppedCount,out int stoppedReason,out float stoppedHorizon)&&
                    stoppedCount==2&&calls==2&&stoppedReason==0&&Mathf.Abs(stoppedHorizon-.1f)<.0001f,
                    "Stationary pre-command horizon missing.");
                foreach(int direction in new[]{1,-1})
                {
                    float steer=35f*direction;
                    var right=Vector3.Cross(Vector3.up,heading);
                    float curvature=Mathf.Tan(steer*Mathf.Deg2Rad)/wheelbase;
                    int n=0;Vector3 last=rear;float lastYaw=0f;
                    int Record(Vector3 p,float yaw)
                    {
                        if(n==0)Require(Vector3.Distance(p,rear)<.0001f&&Mathf.Abs(yaw)<.0001f,"Missing actual start.");
                        else Require(Vector3.Distance(last,p)<=.2001f,"Intermediate sample spacing exceeded.");
                        last=p;lastYaw=yaw;n++;return 0;
                    }
                    Require(NpcTurnaroundGeometry.CheckBrakingHorizon(heading,rear,0f,1f,direction,steer,wheelbase,Record,
                        out int samples,out int reason,out float horizon)&&samples==n&&n>=4&&n<=5&&reason==0&&
                        Mathf.Abs(horizon-.6f)<.0001f,"Clear braking horizon accounting failed.");
                    NpcTurnaroundGeometry.AdvanceRearAxle(heading,right,rear,0f,horizon*direction,curvature,
                        out Vector3 expected,out float expectedYaw);
                    Require(Vector3.Distance(last,expected)<.0001f&&Mathf.Abs(lastYaw-expectedYaw)<.0001f&&lastYaw>0f,
                        "Signed forward/reverse arc endpoint differs.");
                    n=0;
                    int MiddleBlocked(Vector3 p,float yaw){n++;return n==2?2:0;}
                    Require(!NpcTurnaroundGeometry.CheckBrakingHorizon(heading,rear,0f,1f,direction,steer,wheelbase,MiddleBlocked,
                        out samples,out reason,out _)&&samples==2&&reason==2&&n==2,"Intermediate rejection skipped.");
                }
                Debug.Log("[ProceduralWorld] V9.2e4j1 BRAKING HORIZON SAMPLING PASS: signed arcs, stationary pre-command, intermediate rejection and invalid speed.");
            }

            private string CheckOccupancy()
            {
                var heading=Vector3.ProjectOnPlane(rotation*Vector3.forward,Vector3.up).normalized;
                var right=Vector3.Cross(Vector3.up,heading);
                var clearance=new NpcTurnaroundClearance(scene.GetPhysicsScene(),rb,body,wheels,
                    source.GetCurrentSurfaces(),position,heading);
                var rear=position+right*clearance.RearX+heading*clearance.RearZ;
                CheckSampling(heading,rear,clearance.Wheelbase);
                var blocker=NewObject("PW horizon foreign body");
                var collider=blocker.AddComponent<BoxCollider>();collider.size=Vector3.one*.10f;
                var foreign=blocker.AddComponent<Rigidbody>();foreign.isKinematic=true;foreign.useGravity=false;
                blocker.transform.rotation=rotation;
                var bodyCenter=position+rotation*body.center;
                double maxMs=0;int forwardBlocked=0,reverseBlocked=0;
                bool Probe(int direction,out int samples,out int reason)
                {
                    Physics.SyncTransforms();
                    var clock=System.Diagnostics.Stopwatch.StartNew();
                    // 1 m/s is a projected test input, NOT measured NPC motion.
                    bool clear=NpcTurnaroundGeometry.CheckBrakingHorizon(heading,rear,0f,1f,direction,0f,
                        clearance.Wheelbase,clearance.CheckPose,out samples,out reason,out _);
                    maxMs=Math.Max(maxMs,clock.Elapsed.TotalMilliseconds);
                    return clear;
                }
                try
                {
                    foreach(int direction in new[]{1,-1})
                    {
                        foreign.position=bodyCenter+Vector3.up*20f;
                        Require(Probe(direction,out int clearSamples,out int clearReason)&&clearSamples>=4&&clearReason==0,
                            "Clear projected horizon rejected.");
                        // 0.20 m existing padded body margin; blocker starts
                        // outside current padded box and inside projected box.
                        foreign.position=bodyCenter+heading*direction*(body.size.z*.5f+.20f+.30f);
                        Physics.SyncTransforms();
                        Require(clearance.CheckPose(rear,0f)==0,"Blocker already overlaps actual pose.");
                        Require(!Probe(direction,out int blocked,out int reason)&&reason==2&&blocked>1&&blocked<=clearSamples,
                            "Late foreign body not rejected in projected path.");
                        if(direction==1)forwardBlocked=blocked;else reverseBlocked=blocked;
                        foreign.position=bodyCenter+Vector3.up*20f;
                        Require(Probe(direction,out int restored,out int restoredReason)&&restored==clearSamples&&restoredReason==0,
                            "Current occupancy did not clear after blocker removal.");
                    }
                    // Current pose is tested even if future path is clear.
                    foreign.position=bodyCenter;
                    Require(!Probe(1,out int initialBlocked,out int initialReason)&&initialBlocked==1&&initialReason==2,
                        "Current footprint overlap was missed.");
                }
                finally{collider.enabled=false;UnityEngine.Object.Destroy(blocker);Physics.SyncTransforms();}
                CheckHeld();
                return "forward/reverse overlap samples "+forwardBlocked+"/"+reverseBlocked+
                    ", max synchronous probe "+maxMs.ToString("F3")+" ms";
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
                        if(passed)Debug.Log("[ProceduralWorld] V9.2e4j1 NPC TURNAROUND BRAKING HORIZON PILOT PASS: "+summary+
                            "; no NPC motion, dynamic prediction, physical braking or controller activation. Temporary runtime scene unloaded. Full Generate locked.");
                        else Debug.LogError("[ProceduralWorld] V9.2e4j1 BRAKING HORIZON STOPPED: "+failure);
                        Detach();return;
                    }
                    Require(EditorApplication.timeSinceStartup-started<30.0,"Braking horizon pilot timeout.");
                    if(Time.fixedTime<=fixedAt||!agent.IsWaitingForTurnaround)return;
                    CheckHeld();
                    summary=CheckOccupancy();
                    Debug.Log("[ProceduralWorld] V9.2e4j1 BRAKING HORIZON OCCUPANCY PASS: "+summary+
                        "; actual, forward and reverse projected footprint checks; late foreign body removed and clearance restored.");
                    Finish(true,null);
                }
                catch(Exception ex)
                {
                    if(cleaning){Debug.LogError("[ProceduralWorld] V9.2e4j1 BRAKING HORIZON STOPPED: "+ex);Detach();}
                    else Finish(false,ex.ToString());
                }
            }

            private void Finish(bool success,string reason)
            {
                passed=success;failure=reason;cleaning=true;
                if(agent!=null)agent.gameObject.SetActive(false);
                if(scene.IsValid()&&scene.isLoaded)unloading=SceneManager.UnloadSceneAsync(scene);
            }

            private void PlayStateChanged(PlayModeStateChange state)
            {
                if(state==PlayModeStateChange.ExitingPlayMode)
                {
                    if(activeBrakingHorizonProbe==this)
                        Debug.LogWarning("[ProceduralWorld] V9.2e4j1 BRAKING HORIZON STOPPED: exited before final verification.");
                    Detach();
                }
            }

            private void Detach()
            {
                EditorApplication.update-=Tick;
                EditorApplication.playModeStateChanged-=PlayStateChanged;
                if(activeBrakingHorizonProbe==this)activeBrakingHorizonProbe=null;
            }
        }
    }
}

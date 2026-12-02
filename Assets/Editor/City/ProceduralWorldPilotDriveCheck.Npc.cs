using System;
using System.Collections.Generic;
using System.Linq;
using TrafficSystem;
using TrafficSystem.Spline;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace DeliveryDriver.EditorTools
{
    internal static partial class ProceduralWorldPilotDriveCheck
    {
        private const string NpcPoolLifecycleMenu="Tools/Delivery Driver/City/Developer Diagnostics/NPC/Traffic and Lifecycle/Run NPC Play Mode Pool Lifecycle Pilot";
        private static NpcPoolLifecycleProbe activePoolProbe;

        [MenuItem(NpcPoolLifecycleMenu,true)]
        private static bool CanRunNpcPoolLifecycle()=>Application.isPlaying&&!EditorApplication.isPaused&&activePoolProbe==null;

        [MenuItem(NpcPoolLifecycleMenu,false,38)]
        private static void RunNpcPoolLifecycle()
        {
            if(!CanRunNpcPoolLifecycle())return;
            var name=SceneManager.GetActiveScene().name;
            if(name=="Game"||name=="MainMenu"||name.StartsWith("RoadRepairPilot_",StringComparison.Ordinal))
            {
                Debug.LogError("[ProceduralWorld] V9.2e3b POOL LIFECYCLE STOPPED: use a separate empty temporary scene in Play Mode.");
                return;
            }
            activePoolProbe=new NpcPoolLifecycleProbe();
            activePoolProbe.Begin();
        }

        // Runtime lifecycle fixture, not a road-driving or physics pilot.
        // Call the actual private pool checkout/return, without running the
        // spawner's unrelated player-distance and global-network discovery.
        private sealed class NpcPoolLifecycleProbe
        {
            private const System.Reflection.BindingFlags PrivateInstance=
                System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic;
            private Scene scene;
            private NpcSpawner spawner;
            private GameObject npc;
            private NpcCarAgent agent;
            private NpcRecovery recovery;
            private Rigidbody rb;
            private WheelCollider[] wheels;
            private int instance,phase;
            private float started,timeout,phaseDuration,reusedAt;
            private double wallStart;
            private AsyncOperation unloading;
            private string outcome;

            private static System.Reflection.FieldInfo Field(object target,string name)
            {
                return target.GetType().GetField(name,PrivateInstance)??
                    throw new InvalidOperationException("Missing lifecycle field: "+name);
            }
            private static object Read(object target,string name)=>Field(target,name).GetValue(target);
            private static void Write(object target,string name,object value)=>Field(target,name).SetValue(target,value);
            private object PoolCall(string name,params object[] args)
            {
                var method=typeof(NpcSpawner).GetMethod(name,PrivateInstance)??
                    throw new InvalidOperationException("Missing pool method: "+name);
                return method.Invoke(spawner,args);
            }
            private static void Require(bool condition,string message)
            {
                if(!condition)throw new InvalidOperationException(message);
            }
            private void CheckNeutral()
            {
                Require(wheels.All(w=>Mathf.Abs(w.motorTorque)<.001f&&Mathf.Abs(w.brakeTorque)<.001f&&
                    Mathf.Abs(w.steerAngle)<.001f),"Stale native wheel command.");
                Require((float)Read(agent,"currentMotorTorque")==0f&&(float)Read(agent,"currentBrakeTorque")==0f&&
                    (float)Read(agent,"currentSteerAngle")==0f,"Stale agent torque/steer memory.");
            }
            private void CheckRecoveryIdle()
            {
                Require(Read(recovery,"currentState").ToString()=="Idle"&&(float)Read(recovery,"stuckTimer")==0f&&
                    (int)Read(recovery,"maneuverAttempts")==0&&(float)Read(recovery,"cumulativeYaw")==0f&&
                    (float)Read(recovery,"donutTimer")==0f,"Stale recovery state/history.");
            }

            public void Begin()
            {
                EditorApplication.update+=Tick;
                EditorApplication.playModeStateChanged+=PlayStateChanged;
                wallStart=EditorApplication.timeSinceStartup;
                try
                {
                    Require(Time.timeScale>0f,"Unpaused positive timeScale required.");
                    var prefab=AssetDatabase.LoadAssetAtPath<GameObject>(NpcPilotPrefab);
                    Require(prefab!=null&&prefab.activeSelf&&prefab.GetComponent<NpcCarAgent>()!=null&&
                        prefab.GetComponent<NpcRecovery>()!=null&&prefab.GetComponentsInChildren<WheelCollider>(true).Length==4&&
                        prefab.GetComponentsInChildren<MonoBehaviour>(true).All(m=>m!=null&&(m is NpcCarAgent||m is NpcRecovery)),
                        "Expected existing active four-wheel NPC prefab.");
                    scene=SceneManager.CreateScene("PW NPC Pool Lifecycle "+Guid.NewGuid().ToString("N"),
                        new CreateSceneParameters(LocalPhysicsMode.Physics3D));
                    Require(scene.IsValid()&&scene.isLoaded&&scene.GetPhysicsScene().IsValid()&&
                        !scene.GetPhysicsScene().Equals(Physics.defaultPhysicsScene),"No isolated runtime physics scene.");
                    var root=new GameObject("PW NPC pool fixture");
                    SceneManager.MoveGameObjectToScene(root,scene);
                    spawner=root.AddComponent<NpcSpawner>();
                    spawner.enabled=false; // no Start, global traffic or auto spawn
                    spawner.SetNpcPrefabs(new[]{prefab});
                    Write(spawner,"npcContainer",root.transform);
                    Require((bool)Read(spawner,"enablePooling"),"Pool must be enabled.");
                    npc=(GameObject)PoolCall("GetOrCreateNpc");
                    Require(npc!=null&&!npc.activeSelf&&npc.scene==scene&&spawner.PooledNpcCount==0,
                        "Checkout did not produce an inactive isolated NPC.");
                    instance=npc.GetInstanceID();
                    agent=npc.GetComponent<NpcCarAgent>();recovery=npc.GetComponent<NpcRecovery>();
                    rb=npc.GetComponent<Rigidbody>();wheels=npc.GetComponentsInChildren<WheelCollider>(true);
                    Require(rb!=null&&!rb.isKinematic&&recovery.enabled&&wheels.Length==4,
                        "Expected dynamic Rigidbody and enabled recovery.");
                    // Stationary fixture: don't run driving, network or physics simulation.
                    // Recovery.Update and its coroutine run normally in Play Mode.
                    agent.enabled=false;
                    npc.transform.SetPositionAndRotation(Vector3.zero,Quaternion.identity);
                    rb.position=Vector3.zero;rb.rotation=Quaternion.identity;
                    npc.SetActive(true);
                    recovery.Initialize();
                    timeout=(float)Read(recovery,"stuckTimeSeconds");
                    phaseDuration=(float)Read(recovery,"phaseDuration");
                    Require(timeout>0f&&timeout<30f&&phaseDuration>0f&&phaseDuration<10f,
                        "Unsupported recovery fixture timeout.");
                    started=Time.time;
                    Debug.Log("[ProceduralWorld] V9.2e3b POOL LIFECYCLE READY: instance "+instance+
                        ", actual stuck threshold "+timeout.ToString("F3")+" s; waiting for real Update/coroutine.");
                }
                catch(Exception ex){Fail(ex);}
            }

            private void Tick()
            {
                if(!Application.isPlaying)return;
                try
                {
                    if(phase==3)
                    {
                        if(unloading!=null&&!unloading.isDone)return;
                        Require(!scene.IsValid()||!scene.isLoaded,"Owned scene did not unload.");
                        Debug.Log(outcome+" Temporary runtime scene unloaded. Full Generate locked.");
                        Detach();return;
                    }
                    Require(EditorApplication.timeSinceStartup-wallStart<120.0,"Lifecycle wall-clock timeout.");
                    Require(npc!=null&&npc.scene==scene,"NPC fixture lost isolation.");
                    if(phase==0)
                    {
                        if(Read(recovery,"currentState").ToString()!="Maneuvering")
                        {
                            Require(Time.time-started<timeout+4f,"Real recovery coroutine did not start.");
                            return;
                        }
                        Require(agent.IsControlledExternally&&(int)Read(recovery,"maneuverAttempts")>0,
                            "Recovery did not own control.");
                        if(!wheels.Any(w=>Mathf.Abs(w.motorTorque)>.01f))
                        {
                            Require(Time.time-started<timeout+4f,"Recovery issued no wheel torque.");
                            return;
                        }
                        Debug.Log("[ProceduralWorld] V9.2e3b REAL RECOVERY COROUTINE OBSERVED: instance "+instance+
                            ", elapsed "+(Time.time-started).ToString("F3")+" s, wheel motor command active.");
                        // Seed old-use controller memory and velocity explicitly,
                        // then exercise the genuine production pool return.
                        Write(agent,"currentMotorTorque",123f);
                        Write(agent,"currentBrakeTorque",456f);
                        Write(agent,"currentSteerAngle",12f);
                        rb.linearVelocity=new Vector3(1f,0f,0f);
                        rb.angularVelocity=new Vector3(0f,1f,0f);
                        PoolCall("ReturnNpcToPool",npc);
                        Require(!npc.activeSelf&&spawner.PooledNpcCount==1&&!agent.IsControlledExternally&&
                            rb.linearVelocity.sqrMagnitude<.000001f&&rb.angularVelocity.sqrMagnitude<.000001f,
                            "Actual pool return retained activation, control or velocity.");
                        CheckNeutral();CheckRecoveryIdle();
                        Debug.Log("[ProceduralWorld] V9.2e3b POOL RETURN RESET PASS: actual OnDisable, neutral wheel/agent state, zero velocity.");
                        phase=1;
                        return;
                    }
                    if(phase==1)
                    {
                        var reused=(GameObject)PoolCall("GetOrCreateNpc");
                        Require(reused==npc&&reused.GetInstanceID()==instance&&!reused.activeSelf&&spawner.PooledNpcCount==0,
                            "Pool did not return the same inactive instance.");
                        npc.transform.SetPositionAndRotation(Vector3.zero,Quaternion.identity);
                        rb.position=Vector3.zero;rb.rotation=Quaternion.identity;
                        npc.SetActive(true);
                        recovery.Initialize();
                        CheckNeutral();CheckRecoveryIdle();
                        Require(!agent.IsControlledExternally,"Reactivation retained recovery ownership.");
                        // External owner as controlled stimulus prevents a new
                        // stuck recovery; stale coroutine would change torque or ownership.
                        agent.IsControlledExternally=true;
                        reusedAt=Time.time;phase=2;
                        Debug.Log("[ProceduralWorld] V9.2e3b SAME INSTANCE REACTIVATED: "+instance);
                        return;
                    }
                    CheckNeutral();CheckRecoveryIdle();
                    Require(npc.activeSelf&&agent.IsControlledExternally&&spawner.PooledNpcCount==0,
                        "Stale coroutine or recovery stole new control.");
                    if(Time.time-reusedAt<4f*phaseDuration+2f)return;
                    float watch=Time.time-reusedAt;
                    agent.IsControlledExternally=false;
                    PoolCall("ReturnNpcToPool",npc);
                    CheckNeutral();CheckRecoveryIdle();
                    Require(!npc.activeSelf&&spawner.PooledNpcCount==1&&!agent.IsControlledExternally,
                        "Second pool return failed.");
                    Finish("[ProceduralWorld] V9.2e3b NPC PLAY MODE POOL LIFECYCLE PILOT PASS: instance "+
                        instance+", real recovery coroutine interrupted by actual pool return; same instance reused, "+
                        watch.ToString("F3")+" s no stale ownership or wheel command; second return clean; "+
                        "stationary fixture with agent driving disabled, no road or traffic physics certification.");
                }
                catch(Exception ex){Fail(ex);}
            }

            private void Finish(string message)
            {
                outcome=message;phase=3;
                if(scene.IsValid()&&scene.isLoaded)
                    unloading=SceneManager.UnloadSceneAsync(scene);
            }
            private void Fail(Exception ex)
            {
                Debug.LogError("[ProceduralWorld] V9.2e3b POOL LIFECYCLE STOPPED: "+ex.Message);
                Debug.LogException(ex);
                if(phase==3){Detach();return;}
                try{Finish("[ProceduralWorld] V9.2e3b POOL LIFECYCLE cleanup");}
                catch(Exception cleanup){Debug.LogException(cleanup);Detach();}
            }
            private void PlayStateChanged(PlayModeStateChange state)
            {
                if(state!=PlayModeStateChange.ExitingPlayMode)return;
                Debug.Log("[ProceduralWorld] V9.2e3b POOL LIFECYCLE CANCELLED by Play Mode exit.");
                Detach();
            }
            private void Detach()
            {
                EditorApplication.update-=Tick;
                EditorApplication.playModeStateChanged-=PlayStateChanged;
                activePoolProbe=null;
            }
        }

        private const string NpcPilotMenu="Tools/Delivery Driver/City/Developer Diagnostics/NPC/Traffic and Lifecycle/Run Wide District Single NPC Pilot";
        private const string NpcPilotPrefab="Assets/Prefabs/NPCs/Minivan_NPC.prefab";

        [MenuItem(NpcPilotMenu,false,29)]
        private static void RunWideSingleNpc()
        {
            try{CheckWideSingleNpc();}
            catch(OperationCanceledException){Debug.Log("[ProceduralWorld] V9.2b NPC PILOT CANCELLED; cleanup attempted.");}
            catch(Exception ex){Debug.LogError("[ProceduralWorld] V9.2b NPC PILOT STOPPED: "+ex.Message);Debug.LogException(ex);}
            finally{EditorUtility.ClearProgressBar();}
        }

        [MenuItem(NpcPilotMenu,true)]
        private static bool CanRunWideSingleNpc()=>CanAuditWideTraffic();

        private const string NpcPairMenu="Tools/Delivery Driver/City/Developer Diagnostics/NPC/Traffic and Lifecycle/Run Wide District Two NPC Following Pilot";
        [MenuItem(NpcPairMenu,false,30)]
        private static void RunWideNpcPair()
        {
            try{CheckWideSingleNpc(pair:true);}
            catch(OperationCanceledException){Debug.Log("[ProceduralWorld] V9.2c NPC PAIR CANCELLED; cleanup attempted.");}
            catch(Exception ex){Debug.LogError("[ProceduralWorld] V9.2c NPC PAIR STOPPED: "+ex.Message);Debug.LogException(ex);}
            finally{EditorUtility.ClearProgressBar();}
        }
        [MenuItem(NpcPairMenu,true)]
        private static bool CanRunWideNpcPair()=>CanRunWideSingleNpc();

        private const string NpcJunctionMenu="Tools/Delivery Driver/City/Developer Diagnostics/NPC/Traffic and Lifecycle/Run Wide District NPC Junction Priority Pilot";
        [MenuItem(NpcJunctionMenu,false,31)]
        private static void RunWideNpcJunction()
        {
            try{CheckWideSingleNpc(pair:true,crossTraffic:true);}
            catch(OperationCanceledException){Debug.Log("[ProceduralWorld] V9.2d NPC JUNCTION CANCELLED; cleanup attempted.");}
            catch(Exception ex){Debug.LogError("[ProceduralWorld] V9.2d NPC JUNCTION STOPPED: "+ex.Message);Debug.LogException(ex);}
            finally{EditorUtility.ClearProgressBar();}
        }
        [MenuItem(NpcJunctionMenu,true)]
        private static bool CanRunWideNpcJunction()=>CanRunWideSingleNpc();

        private const string NpcTerminalMenu="Tools/Delivery Driver/City/Developer Diagnostics/NPC/Traffic and Lifecycle/Run Wide District NPC Route and Terminal Pilot";
        [MenuItem(NpcTerminalMenu,false,32)]
        private static void RunWideNpcTerminal()
        {
            try{CheckWideSingleNpc(terminal:true);}
            catch(OperationCanceledException){Debug.Log("[ProceduralWorld] V9.2e1 NPC ROUTE AND TERMINAL CANCELLED; cleanup attempted.");}
            catch(Exception ex){Debug.LogError("[ProceduralWorld] V9.2e1 NPC ROUTE AND TERMINAL STOPPED: "+ex.Message);Debug.LogException(ex);}
            finally{EditorUtility.ClearProgressBar();}
        }
        [MenuItem(NpcTerminalMenu,true)]
        private static bool CanRunWideNpcTerminal()=>CanRunWideSingleNpc();

        private const string NpcTurnaroundGeometryMenu="Tools/Delivery Driver/City/Developer Diagnostics/NPC/Turnaround and Planning/Run Wide District NPC Turnaround Geometry Pilot";
        [MenuItem(NpcTurnaroundGeometryMenu,false,33)]
        private static void RunWideNpcTurnaroundGeometry()
        {
            try{CheckWideSingleNpc(terminal:true,turnaroundGeometry:true);}
            catch(OperationCanceledException){Debug.Log("[ProceduralWorld] V9.2e2a TURNAROUND GEOMETRY CANCELLED; cleanup attempted.");}
            catch(Exception ex){Debug.LogError("[ProceduralWorld] V9.2e2a TURNAROUND GEOMETRY STOPPED: "+ex.Message);Debug.LogException(ex);}
            finally{EditorUtility.ClearProgressBar();}
        }
        [MenuItem(NpcTurnaroundGeometryMenu,true)]
        private static bool CanRunWideNpcTurnaroundGeometry()=>CanRunWideSingleNpc();

        private const string NpcTurnaroundPhysicalMenu="Tools/Delivery Driver/City/Developer Diagnostics/NPC/Turnaround and Planning/Run Wide District NPC Physical Turnaround Pilot";
        [MenuItem(NpcTurnaroundPhysicalMenu,false,34)]
        private static void RunWideNpcTurnaroundPhysical()
        {
            try{CheckWideSingleNpc(terminal:true,turnaroundGeometry:true,turnaroundPhysical:true);}
            catch(OperationCanceledException){Debug.Log("[ProceduralWorld] V9.2e2b PHYSICAL TURNAROUND CANCELLED; cleanup attempted.");}
            catch(Exception ex){Debug.LogError("[ProceduralWorld] V9.2e2b PHYSICAL TURNAROUND STOPPED: "+ex.Message);Debug.LogException(ex);}
            finally{EditorUtility.ClearProgressBar();}
        }
        [MenuItem(NpcTurnaroundPhysicalMenu,true)]
        private static bool CanRunWideNpcTurnaroundPhysical()=>CanRunWideSingleNpc();

        private const string NpcTurnaroundAgentMenu="Tools/Delivery Driver/City/Developer Diagnostics/NPC/Turnaround and Planning/Run Wide District NPC Agent Turnaround and Resume Pilot";
        [MenuItem(NpcTurnaroundAgentMenu,false,35)]
        private static void RunWideNpcTurnaroundAgent()
        {
            try{CheckWideSingleNpc(terminal:true,turnaroundGeometry:true,turnaroundPhysical:true,turnaroundAgent:true);}
            catch(OperationCanceledException){Debug.Log("[ProceduralWorld] V9.2e2c AGENT TURNAROUND CANCELLED; cleanup attempted.");}
            catch(Exception ex){Debug.LogError("[ProceduralWorld] V9.2e2c AGENT TURNAROUND STOPPED: "+ex.Message);Debug.LogException(ex);}
            finally{EditorUtility.ClearProgressBar();}
        }
        [MenuItem(NpcTurnaroundAgentMenu,true)]
        private static bool CanRunWideNpcTurnaroundAgent()=>CanRunWideSingleNpc();

        private const string NpcTurnaroundJunctionMenu="Tools/Delivery Driver/City/Developer Diagnostics/NPC/Turnaround and Planning/Run Wide District NPC Turnaround Junction Pilot";
        [MenuItem(NpcTurnaroundJunctionMenu,false,36)]
        private static void RunWideNpcTurnaroundJunction()
        {
            try{CheckWideSingleNpc(terminal:true,turnaroundGeometry:true,turnaroundPhysical:true,turnaroundAgent:true,turnaroundJunction:true);}
            catch(OperationCanceledException){Debug.Log("[ProceduralWorld] V9.2e2d TURNAROUND JUNCTION CANCELLED; cleanup attempted.");}
            catch(Exception ex){Debug.LogError("[ProceduralWorld] V9.2e2d TURNAROUND JUNCTION STOPPED: "+ex.Message);Debug.LogException(ex);}
            finally{EditorUtility.ClearProgressBar();}
        }
        [MenuItem(NpcTurnaroundJunctionMenu,true)]
        private static bool CanRunWideNpcTurnaroundJunction()=>CanRunWideSingleNpc();

        private const string NpcTerminalRecoveryMenu="Tools/Delivery Driver/City/Developer Diagnostics/NPC/Traffic and Lifecycle/Run Wide District NPC Terminal Recovery Guard Pilot";
        [MenuItem(NpcTerminalRecoveryMenu,false,37)]
        private static void RunWideNpcTerminalRecovery()
        {
            try{CheckWideSingleNpc(terminal:true,terminalRecovery:true);}
            catch(OperationCanceledException){Debug.Log("[ProceduralWorld] V9.2e3a TERMINAL RECOVERY CANCELLED; cleanup attempted.");}
            catch(Exception ex){Debug.LogError("[ProceduralWorld] V9.2e3a TERMINAL RECOVERY STOPPED: "+ex.Message);Debug.LogException(ex);}
            finally{EditorUtility.ClearProgressBar();}
        }
        [MenuItem(NpcTerminalRecoveryMenu,true)]
        private static bool CanRunWideNpcTerminalRecovery()=>CanRunWideSingleNpc();

        private const string NpcTurnaroundClearanceMenu="Tools/Delivery Driver/City/Developer Diagnostics/NPC/Turnaround and Planning/Run Wide District NPC Turnaround Clearance Pilot";
        [MenuItem(NpcTurnaroundClearanceMenu,false,39)]
        private static void RunWideNpcTurnaroundClearance()
        {
            try{CheckWideSingleNpc(terminal:true,turnaroundGeometry:true,turnaroundClearance:true);}
            catch(OperationCanceledException){Debug.Log("[ProceduralWorld] V9.2e4b TURNAROUND CLEARANCE CANCELLED; cleanup attempted.");}
            catch(Exception ex){Debug.LogError("[ProceduralWorld] V9.2e4b TURNAROUND CLEARANCE STOPPED: "+ex.Message);Debug.LogException(ex);}
            finally{EditorUtility.ClearProgressBar();}
        }
        [MenuItem(NpcTurnaroundClearanceMenu,true)]
        private static bool CanRunWideNpcTurnaroundClearance()=>CanRunWideSingleNpc();

        private const string NpcTurnaroundBudgetMenu="Tools/Delivery Driver/City/Developer Diagnostics/NPC/Turnaround and Planning/Run Wide District NPC Turnaround Budget Pilot";
        [MenuItem(NpcTurnaroundBudgetMenu,false,40)]
        private static void RunWideNpcTurnaroundBudget()
        {
            try{CheckWideSingleNpc(terminal:true,turnaroundGeometry:true,turnaroundBudget:true);}
            catch(OperationCanceledException){Debug.Log("[ProceduralWorld] V9.2e4d TURNAROUND PERFORMANCE CANCELLED; cleanup attempted.");}
            catch(Exception ex){Debug.LogError("[ProceduralWorld] V9.2e4d TURNAROUND PERFORMANCE STOPPED: "+ex.Message);Debug.LogException(ex);}
            finally{EditorUtility.ClearProgressBar();}
        }
        [MenuItem(NpcTurnaroundBudgetMenu,true)]
        private static bool CanRunWideNpcTurnaroundBudget()=>CanRunWideSingleNpc();

        private const string NpcTurnaroundSurfaceMenu="Tools/Delivery Driver/City/Developer Diagnostics/NPC/Turnaround and Planning/Run Wide District NPC Turnaround Surface Source Pilot";
        [MenuItem(NpcTurnaroundSurfaceMenu,false,41)]
        private static void RunWideNpcTurnaroundSurface()
        {
            Scene preview=default,staging=default;
            var source=SceneManager.GetActiveScene();
            Action verify=null;
            string result=null;
            try
            {
                if(!CanRunWideSingleNpc()||SceneManager.sceneCount!=1||source.isDirty||
                    !source.name.StartsWith("RoadRepairPilot_",StringComparison.Ordinal))
                    throw new InvalidOperationException("Open only the clean repaired wide pilot.");
                verify=ProceduralWorldGeneratorWindow.RequireWideDriveEvidence(source);
                if(verify==null)throw new InvalidOperationException("Missing audited source evidence.");
                verify();
                var root=source.GetRootGameObjects().Single(o=>o.name=="PW Physical Pilot - Neighborhood and Buildings");
                var visuals=root.transform.Find("Roads and junction visuals");
                if(visuals==null)throw new InvalidOperationException("Missing road visuals.");
                int layer=LayerMask.NameToLayer("Road");
                var expected=visuals.GetComponentsInChildren<MeshCollider>(false).Where(c=>c.enabled&&!c.isTrigger&&
                    c.name=="Asphalt"&&c.gameObject.layer==layer&&c.sharedMesh!=null&&!c.convex).ToArray();
                var capture=NpcTurnaroundSurfaceSource.Capture(visuals);
                if(!capture.IsCurrent()||expected.Length<root.GetComponentsInChildren<SplineRoad>(false).Length||
                    !new HashSet<MeshCollider>(expected).SetEquals(capture.GetCurrentSurfaces()))
                    throw new InvalidOperationException("Runtime-capable surface capture differs from audited editor selector.");
                Debug.Log("[ProceduralWorld] V9.2e4e ASPHALT SOURCE PARITY PASS: "+capture.Count+" active asphalt colliders; explicit audited visual root.");
                preview=EditorSceneManager.NewPreviewScene();
                if(!preview.IsValid()||!preview.isLoaded||!preview.GetPhysicsScene().IsValid()||
                    preview.GetPhysicsScene().Equals(source.GetPhysicsScene()))
                    throw new InvalidOperationException("No isolated preview physics.");
                staging=EditorSceneManager.NewScene(NewSceneSetup.EmptyScene,NewSceneMode.Additive);
                if(!staging.IsValid()||staging==source||staging==preview||
                    (SceneManager.GetActiveScene()!=staging&&!SceneManager.SetActiveScene(staging)))
                    throw new InvalidOperationException("Cannot activate owned staging scene.");
                var fixture=LocalObject(staging,preview,"Roads and junction visuals");
                MeshCollider AddSurface(MeshCollider original,string label,int targetLayer)
                {
                    var c=(MeshCollider)CloneStaticCollider(original,staging,preview);
                    c.transform.SetParent(fixture.transform,true);
                    c.name=label;c.gameObject.layer=targetLayer;
                    return c;
                }
                var first=AddSurface(expected[0],"Asphalt",layer);
                var second=AddSurface(expected[1],"Asphalt",layer);
                var decoy=AddSurface(expected[0],"Curb",layer);
                var outside=(MeshCollider)CloneStaticCollider(expected[0],staging,preview);
                outside.name="Asphalt";outside.gameObject.layer=layer;
                var snapshot=NpcTurnaroundSurfaceSource.Capture(fixture.transform);
                if(snapshot.Count!=2||!new HashSet<MeshCollider>(new[]{first,second}).SetEquals(snapshot.GetCurrentSurfaces()))
                    throw new InvalidOperationException("Scoped surface capture included unrelated geometry.");
                void RequireStale(string reason)
                {
                    if(snapshot.IsCurrent())throw new InvalidOperationException("Capture remained valid after "+reason);
                    bool rejected=false;
                    try{snapshot.GetCurrentSurfaces();}catch(InvalidOperationException){rejected=true;}
                    if(!rejected)throw new InvalidOperationException("Stale capture exposed surfaces after "+reason);
                }
                second.enabled=false;
                RequireStale("disable");
                var reduced=NpcTurnaroundSurfaceSource.Capture(fixture.transform);
                if(reduced.Count!=1||reduced.GetCurrentSurfaces()[0]!=first)
                    throw new InvalidOperationException("Recapture did not reflect disabled surface.");
                second.enabled=true;
                if(!snapshot.IsCurrent()||reduced.IsCurrent())throw new InvalidOperationException("Enable membership check failed.");
                var third=AddSurface(expected[0],"Asphalt",layer);
                RequireStale("addition");
                if(NpcTurnaroundSurfaceSource.Capture(fixture.transform).Count!=3)
                    throw new InvalidOperationException("Added surface missing from fresh capture.");
                UnityEngine.Object.DestroyImmediate(third.gameObject);
                if(!snapshot.IsCurrent())throw new InvalidOperationException("Restored surface membership differs.");
                var position=second.transform.position;
                second.transform.position=position+Vector3.right;
                RequireStale("transform change");
                var moved=NpcTurnaroundSurfaceSource.Capture(fixture.transform);
                second.transform.position=position;
                if(!snapshot.IsCurrent()||moved.IsCurrent())throw new InvalidOperationException("Transform restoration check failed.");
                var originalMesh=second.sharedMesh;
                second.sharedMesh=expected[0].sharedMesh;
                if(second.sharedMesh!=originalMesh)RequireStale("mesh replacement");
                else
                {
                    second.sharedMesh=null;
                    RequireStale("missing mesh");
                }
                second.sharedMesh=originalMesh;
                if(!snapshot.IsCurrent())throw new InvalidOperationException("Mesh restoration failed.");
                if(decoy==null||outside==null||!capture.IsCurrent()||source.isDirty)
                    throw new InvalidOperationException("Source or exclusion fixture changed unexpectedly.");
                result="[ProceduralWorld] V9.2e4e NPC TURNAROUND SURFACE SOURCE PILOT PASS: "+capture.Count+
                    " audited asphalt colliders; scoped 2/2 fixture, curb and outside root excluded; disable, enable, addition, removal, transform and mesh invalidation/recapture passed; "+
                    "read-only source capture, no runtime activation or moving traffic certification.";
            }
            catch(Exception ex)
            {
                Debug.LogError("[ProceduralWorld] V9.2e4e TURNAROUND SURFACE SOURCE STOPPED: "+ex.Message);
                Debug.LogException(ex);
                result=null;
            }
            finally
            {
                bool closed=true;
                if(preview.IsValid()&&!EditorSceneManager.ClosePreviewScene(preview))closed=false;
                if(staging.IsValid()&&staging.isLoaded)
                {
                    if(SceneManager.GetActiveScene()!=source)SceneManager.SetActiveScene(source);
                    if(!EditorSceneManager.CloseScene(staging,true))closed=false;
                }
                if(!closed||source.isDirty||SceneManager.sceneCount!=1||SceneManager.GetActiveScene()!=source)
                {
                    Debug.LogError("[ProceduralWorld] V9.2e4e TURNAROUND SURFACE SOURCE STOPPED: cleanup failed; do not save unexpected changes.");
                    result=null;
                }
                if(result!=null)
                {
                    try{verify();}catch(Exception ex){Debug.LogException(ex);result=null;}
                }
            }
            if(result!=null)Debug.Log(result+" Temporary scenes closed; source unchanged. Full Generate locked.");
        }
        [MenuItem(NpcTurnaroundSurfaceMenu,true)]
        private static bool CanRunWideNpcTurnaroundSurface()=>CanRunWideSingleNpc();

        private const string NpcTurnaroundGuardedMenu="Tools/Delivery Driver/City/Developer Diagnostics/NPC/Turnaround and Planning/Run Wide District NPC Guarded Turnaround Planning Pilot";
        [MenuItem(NpcTurnaroundGuardedMenu,false,42)]
        private static void RunWideNpcGuardedTurnaround()
        {
            try{CheckWideSingleNpc(terminal:true,turnaroundGuarded:true);}
            catch(OperationCanceledException){Debug.Log("[ProceduralWorld] V9.2e4f GUARDED PLANNING CANCELLED; cleanup attempted.");}
            catch(Exception ex){Debug.LogError("[ProceduralWorld] V9.2e4f GUARDED PLANNING STOPPED: "+ex.Message);Debug.LogException(ex);}
            finally{EditorUtility.ClearProgressBar();}
        }
        [MenuItem(NpcTurnaroundGuardedMenu,true)]
        private static bool CanRunWideNpcGuardedTurnaround()=>CanRunWideSingleNpc();

        private const string NpcTurnaroundRecheckMenu="Tools/Delivery Driver/City/Developer Diagnostics/NPC/Turnaround and Planning/Run Wide District NPC Turnaround Revalidation Pilot";
        [MenuItem(NpcTurnaroundRecheckMenu,false,44)]
        private static void RunWideNpcTurnaroundRecheck()
        {
            try{CheckWideSingleNpc(terminal:true,turnaroundRecheck:true);}
            catch(OperationCanceledException){Debug.Log("[ProceduralWorld] V9.2e4h REVALIDATION CANCELLED; cleanup attempted.");}
            catch(Exception ex){Debug.LogError("[ProceduralWorld] V9.2e4h REVALIDATION STOPPED: "+ex.Message);Debug.LogException(ex);}
            finally{EditorUtility.ClearProgressBar();}
        }
        [MenuItem(NpcTurnaroundRecheckMenu,true)]
        private static bool CanRunWideNpcTurnaroundRecheck()=>CanRunWideSingleNpc();

        private const string NpcTurnaroundBrakingMenu="Tools/Delivery Driver/City/Developer Diagnostics/NPC/Turnaround and Planning/Run Wide District NPC Turnaround Native Braking Pilot";
        [MenuItem(NpcTurnaroundBrakingMenu,false,47)]
        private static void RunWideNpcTurnaroundBraking()
        {
            try{CheckWideSingleNpc(terminal:true,turnaroundGeometry:true,turnaroundPhysical:true,turnaroundAgent:true,turnaroundBraking:true);}
            catch(OperationCanceledException){Debug.Log("[ProceduralWorld] V9.2e4j2 NATIVE BRAKING CANCELLED; cleanup attempted.");}
            catch(Exception ex){Debug.LogError("[ProceduralWorld] V9.2e4j2 NATIVE BRAKING STOPPED: "+ex.Message);Debug.LogException(ex);}
            finally{EditorUtility.ClearProgressBar();}
        }
        [MenuItem(NpcTurnaroundBrakingMenu,true)]
        private static bool CanRunWideNpcTurnaroundBraking()=>CanRunWideSingleNpc();

        private const string NpcTurnaroundReverseBrakingMenu="Tools/Delivery Driver/City/Developer Diagnostics/NPC/Turnaround and Planning/Run Wide District NPC Turnaround Reverse Braking Pilot";
        [MenuItem(NpcTurnaroundReverseBrakingMenu,false,48)]
        private static void RunWideNpcTurnaroundReverseBraking()
        {
            try{CheckWideSingleNpc(terminal:true,turnaroundGeometry:true,turnaroundPhysical:true,turnaroundAgent:true,
                turnaroundBraking:true,turnaroundReverseBraking:true);}
            catch(OperationCanceledException){Debug.Log("[ProceduralWorld] V9.2e4j3 REVERSE BRAKING CANCELLED; cleanup attempted.");}
            catch(Exception ex){Debug.LogError("[ProceduralWorld] V9.2e4j3 REVERSE BRAKING STOPPED: "+ex.Message);Debug.LogException(ex);}
            finally{EditorUtility.ClearProgressBar();}
        }
        [MenuItem(NpcTurnaroundReverseBrakingMenu,true)]
        private static bool CanRunWideNpcTurnaroundReverseBraking()=>CanRunWideSingleNpc();

        private const string NpcTurnaroundResumeMenu="Tools/Delivery Driver/City/Developer Diagnostics/NPC/Turnaround and Planning/Run Wide District NPC Turnaround Safe Resume Pilot";
        [MenuItem(NpcTurnaroundResumeMenu,false,49)]
        private static void RunWideNpcTurnaroundResume()
        {
            try{CheckWideSingleNpc(terminal:true,turnaroundGeometry:true,turnaroundPhysical:true,turnaroundAgent:true,
                turnaroundBraking:true,turnaroundResume:true);}
            catch(OperationCanceledException){Debug.Log("[ProceduralWorld] V9.2e4j4 SAFE RESUME CANCELLED; cleanup attempted.");}
            catch(Exception ex){Debug.LogError("[ProceduralWorld] V9.2e4j4 SAFE RESUME STOPPED: "+ex.Message);Debug.LogException(ex);}
            finally{EditorUtility.ClearProgressBar();}
        }
        [MenuItem(NpcTurnaroundResumeMenu,true)]
        private static bool CanRunWideNpcTurnaroundResume()=>CanRunWideSingleNpc();

        private const string NpcTurnaroundReverseResumeMenu="Tools/Delivery Driver/City/Developer Diagnostics/NPC/Turnaround and Planning/Run Wide District NPC Turnaround Reverse Safe Resume Pilot";
        [MenuItem(NpcTurnaroundReverseResumeMenu,false,50)]
        private static void RunWideNpcTurnaroundReverseResume()
        {
            try{CheckWideSingleNpc(terminal:true,turnaroundGeometry:true,turnaroundPhysical:true,turnaroundAgent:true,
                turnaroundBraking:true,turnaroundReverseBraking:true,turnaroundResume:true);}
            catch(OperationCanceledException){Debug.Log("[ProceduralWorld] V9.2e4j5 REVERSE SAFE RESUME CANCELLED; cleanup attempted.");}
            catch(Exception ex){Debug.LogError("[ProceduralWorld] V9.2e4j5 REVERSE SAFE RESUME STOPPED: "+ex.Message);Debug.LogException(ex);}
            finally{EditorUtility.ClearProgressBar();}
        }
        [MenuItem(NpcTurnaroundReverseResumeMenu,true)]
        private static bool CanRunWideNpcTurnaroundReverseResume()=>CanRunWideSingleNpc();

        private const string NpcTurnaroundPoseBoundsMenu="Tools/Delivery Driver/City/Developer Diagnostics/NPC/Turnaround and Planning/Run Wide District NPC Turnaround Clearance Performance Pilot";
        [MenuItem(NpcTurnaroundPoseBoundsMenu,false,51)]
        private static void RunWideNpcTurnaroundPoseBounds()
        {
            try{CheckWideSingleNpc(terminal:true,turnaroundGeometry:true,turnaroundPoseBounds:true);}
            catch(OperationCanceledException){Debug.Log("[ProceduralWorld] V9.2e4k1 CLEARANCE PERFORMANCE CANCELLED; cleanup attempted.");}
            catch(Exception ex){Debug.LogError("[ProceduralWorld] V9.2e4k1 CLEARANCE PERFORMANCE STOPPED: "+ex.Message);Debug.LogException(ex);}
            finally{EditorUtility.ClearProgressBar();}
        }
        [MenuItem(NpcTurnaroundPoseBoundsMenu,true)]
        private static bool CanRunWideNpcTurnaroundPoseBounds()=>CanRunWideSingleNpc();

        private static void CheckWideSingleNpc(bool pair=false,bool crossTraffic=false,bool terminal=false,bool turnaroundGeometry=false,
            bool turnaroundPhysical=false,bool turnaroundAgent=false,bool turnaroundJunction=false,bool terminalRecovery=false,
            bool turnaroundClearance=false,bool turnaroundBudget=false,bool turnaroundGuarded=false,bool turnaroundRecheck=false,
            bool turnaroundBraking=false,bool turnaroundReverseBraking=false,bool turnaroundResume=false,bool turnaroundPoseBounds=false)
        {
            var source=SceneManager.GetActiveScene();
            if(!CanRunWideSingleNpc()||SceneManager.sceneCount!=1||source.isDirty||
                !source.name.StartsWith("RoadRepairPilot_",StringComparison.Ordinal))
                throw new InvalidOperationException("Open only a clean verified wide repaired pilot in Edit Mode.");
            var verify=ProceduralWorldGeneratorWindow.RequireWideDriveEvidence(source);
            if(verify==null)throw new InvalidOperationException("Missing audited source evidence.");
            verify();
            float dt=Time.fixedDeltaTime;
            if(!TrafficFinite(dt)||dt<.005f||dt>.025f)
                throw new InvalidOperationException("Expected a bounded project fixedDeltaTime; no project settings changed.");
            var root=source.GetRootGameObjects().Single(o=>o.name=="PW Physical Pilot - Neighborhood and Buildings");
            var allRoads=root.GetComponentsInChildren<SplineRoad>(false);
            // Restrict the first real agent to adjacent members of the already
            // proven six-road driving loop, avoiding all boundary terminals.
            string[] loopNames={
                "Pilot_Road_1793_1076_piece_1793_1076","Pilot_Road_1793_1120_piece_1793_1120",
                "Pilot_Road_1120_1121_piece_1120_1121","Pilot_Road_1099_1121_piece_1099_1121",
                "Pilot_Road_1077_1099_piece_1077_1099","Pilot_Road_1076_1077_piece_1076_1077"};
            var loop=loopNames.Select(n=>allRoads.Single(r=>r.name==n)).ToArray();
            var visualRoot=root.transform.Find("Roads and junction visuals");
            if(visualRoot==null)throw new InvalidOperationException("Missing road visuals.");
            var originalAsphalt=visualRoot.GetComponentsInChildren<MeshCollider>(false).Where(c=>c.enabled&&!c.isTrigger&&
                c.name=="Asphalt"&&c.gameObject.layer==LayerMask.NameToLayer("Road")&&c.sharedMesh!=null&&!c.convex).ToList();
            if(originalAsphalt.Count<allRoads.Length)throw new InvalidOperationException("Missing road colliders.");
            SplineRoad first=null,second=null;RoadIntersection junction=null;
            bool forward=false,departForward=false;float startT=0f,chosenAngle=0f;
            bool LaneSupported(SplineRoad road,bool direction,float from,float to)
            {
                int steps=Mathf.Max(1,Mathf.CeilToInt(Mathf.Abs(to-from)/.5f));
                for(int i=0;i<=steps;i++)
                {
                    float t=road.DistanceToT(Mathf.Lerp(from,to,i/(float)steps));
                    var p=road.GetLanePosition(t,direction);
                    if(!TrafficFinite(p)||!AsphaltHeight(originalAsphalt,p,out _))return false;
                }
                return true;
            }
            for(int i=0;i<loop.Length;i++)
            {
                var a=loop[i];var b=loop[(i+1)%loop.Length];
                var j=new[]{a.startIntersection,a.endIntersection}.Single(n=>n==b.startIntersection||n==b.endIntersection);
                bool f=a.endIntersection==j,d=b.startIntersection==j;
                float len=a.GetTotalLength(),nextLen=b.GetTotalLength();
                if(len<40f||nextLen<35f)continue;
                Vector3 approach=a.GetTangent(f?1f:0f)*(f?1f:-1f),departure=b.GetTangent(d?0f:1f)*(d?1f:-1f);
                float angle=Vector2.Angle(XZ(approach),XZ(departure));
                if(angle<20f||angle>120f)continue;
                float start=f?len-35f:35f;
                if(!LaneSupported(a,f,start,f?len:0f)||!LaneSupported(b,d,d?0f:nextLen,d?25f:nextLen-25f))continue;
                var path=SplinePathfinder.FindRoadPath(a,j,b);
                if(path==null||path.Count!=2||path[0]!=a||path[1]!=b)continue;
                first=a;second=b;junction=j;forward=f;departForward=d;startT=a.DistanceToT(start);chosenAngle=angle;break;
            }
            if(first==null)throw new InvalidOperationException("No bounded supported adjacent turn found on the six proven roads.");
            if(terminal)
            {
                if(!turnaroundGeometry&&!terminalRecovery)
                {
                int queries=0,repeated=0,immediate=0,truncated=0;
                foreach(var start in allRoads.OrderBy(r=>r.name,StringComparer.Ordinal))
                foreach(bool direction in new[]{true,false})
                foreach(var goal in allRoads)
                {
                    if(start==goal)continue;
                    var exit=direction?start.endIntersection:start.startIntersection;
                    var path=SplinePathfinder.FindRoadPath(start,exit,goal);
                    if(path==null||path.Count<2||path[0]!=start||path[path.Count-1]!=goal)
                        throw new InvalidOperationException("Missing directed path: "+start.name+" -> "+goal.name);
                    var plan=NpcCarAgent.EditorPilotAppendDirectedPath(start,direction,path,out var tail);
                    if(plan.Count!=Mathf.Min(20,path.Count)||!plan.SequenceEqual(path.Take(plan.Count)))
                        throw new InvalidOperationException("Directed append lost or reordered a route leg.");
                    var node=exit;
                    for(int k=1;k<plan.Count;k++)
                    {
                        var leg=plan[k];
                        if(leg.startIntersection==node&&leg.endIntersection!=node)node=leg.endIntersection;
                        else if(leg.endIntersection==node&&leg.startIntersection!=node)node=leg.startIntersection;
                        else throw new InvalidOperationException("Non-contiguous directed leg: "+leg.name);
                    }
                    if(node!=tail)throw new InvalidOperationException("Directed route tail exit mismatch.");
                    if(path.Distinct().Count()!=path.Count)repeated++;
                    if(path.Zip(path.Skip(1),(x,y)=>x==y).Any(x=>x))immediate++;
                    if(plan.Count<path.Count)truncated++;
                    queries++;
                }
                if(queries!=allRoads.Length*2*(allRoads.Length-1)||repeated==0||immediate==0)
                    throw new InvalidOperationException("Expected full route and repeated-leg coverage.");
                Debug.Log("[ProceduralWorld] V9.2e1 DIRECTED ROUTE APPEND PASS: "+queries+" queries; "+repeated+
                    " repeated routes, "+immediate+" immediate turnaround routes, "+truncated+" capacity-limited prefixes; exact order and tail exit retained.");
                }
                first=null;
                foreach(var road in allRoads.OrderBy(r=>r.name.Contains("piece_-")?1:0).ThenBy(r=>r.name,StringComparer.Ordinal))
                {
                    float len=road.GetTotalLength();if(len<22f)continue;
                    foreach(bool direction in new[]{true,false})
                    {
                        var end=direction?road.endIntersection:road.startIntersection;
                        if(end==null||end.connectedRoads==null||end.connectedRoads.Count!=1||end.connectedRoads[0]!=road)continue;
                        float station=direction?len-15f:15f;
                        if(!LaneSupported(road,direction,station,direction?len-3f:3f))continue;
                        first=second=road;junction=end;forward=direction;departForward=!direction;startT=road.DistanceToT(station);chosenAngle=180f;break;
                    }
                    if(first!=null)break;
                }
                if(first==null)throw new InvalidOperationException("No supported graph terminal for bounded physical stop; no turn geometry assumed.");
            }
            SplineRoad side=null;bool sideForward=false;float sideAngle=0f,sideStartT=0f;
            if(crossTraffic)
            {
                // Prefer the proven V9.2b/c junction and approach, then
                // other audited stop-controlled junctions. No source edits.
                var preferredFirst=first;var preferredSecond=second;var preferredJunction=junction;
                var nodes=allRoads.SelectMany(r=>new[]{r.startIntersection,r.endIntersection}).Distinct()
                    .Where(n=>n!=null&&n.isStopSignControlled&&n.connectedRoads!=null&&n.connectedRoads.Count>=3)
                    .OrderBy(n=>n==preferredJunction?0:1).ThenBy(n=>n.name,StringComparer.Ordinal);
                bool supported=false;
                foreach(var n in nodes)
                {
                    var incident=n.connectedRoads.Where(r=>r!=null&&allRoads.Contains(r)&&r.IsUsable&&
                        !r.name.Contains("piece_-")&&!r.name.EndsWith("_-2",StringComparison.Ordinal)&&
                        r.startIntersection.connectedRoads.Count>1&&r.endIntersection.connectedRoads.Count>1)
                        .OrderBy(r=>r.name,StringComparer.Ordinal).ToArray();
                    bool Approach(SplineRoad r,out bool f,out float t,out Vector3 heading)
                    {
                        f=r.endIntersection==n;float len=r.GetTotalLength();
                        t=r.DistanceToT(f?len-9f:9f);heading=r.GetTangent(f?1f:0f)*(f?1f:-1f);
                        return len>=18f&&LaneSupported(r,f,f?len-12f:12f,f?len:0f)&&
                            TrafficFinite(heading)&&XZ(heading).sqrMagnitude>.5f;
                    }
                    foreach(var incoming in incident.OrderBy(r=>r==preferredFirst?0:1))
                    {
                        if(!Approach(incoming,out bool f,out float t,out Vector3 heading))continue;
                        foreach(var outgoing in incident.OrderBy(r=>r==preferredSecond?0:1))
                        {
                            if(outgoing==incoming||outgoing.GetTotalLength()<35f)continue;
                            bool d=outgoing.startIntersection==n;float len=outgoing.GetTotalLength();
                            Vector3 depart=outgoing.GetTangent(d?0f:1f)*(d?1f:-1f);
                            float turn=Vector2.Angle(XZ(heading),XZ(depart));
                            if(turn>105f||!LaneSupported(outgoing,d,d?0f:len,d?30f:len-30f))continue;
                            var p=SplinePathfinder.FindRoadPath(incoming,n,outgoing);
                            if(p==null||p.Count!=2||p[0]!=incoming||p[1]!=outgoing)continue;
                            foreach(var other in incident)
                            {
                                if(other==incoming||other==outgoing||!Approach(other,out bool sf,out float st,out Vector3 sh))continue;
                                float separation=Vector2.Angle(XZ(heading),XZ(sh)),otherTurn=Vector2.Angle(XZ(sh),XZ(depart));
                                if(separation<65f||separation>155f||otherTurn>105f)continue;
                                if(Vector2.Distance(XZ(incoming.GetLanePosition(t,f)),XZ(other.GetLanePosition(st,sf)))<8f)continue;
                                var q=SplinePathfinder.FindRoadPath(other,n,outgoing);
                                if(q==null||q.Count!=2||q[0]!=other||q[1]!=outgoing)continue;
                                first=incoming;second=outgoing;side=other;junction=n;forward=f;departForward=d;
                                startT=t;chosenAngle=turn;sideForward=sf;sideStartT=st;sideAngle=otherTurn;supported=true;break;
                            }
                            if(supported)break;
                        }
                        if(supported)break;
                    }
                    if(supported)break;
                }
                if(!supported)throw new InvalidOperationException("No supported three-arm interior junction for priority pilot.");
            }
            SplineRoad returnContinuation=null;
            if(turnaroundAgent)
            {
                var returnNode=forward?first.startIntersection:first.endIntersection;
                returnContinuation=returnNode.connectedRoads.Where(r=>r!=null&&r!=first&&r.IsUsable&&allRoads.Contains(r)&&
                    (r.startIntersection==returnNode||r.endIntersection==returnNode)&&r.startIntersection!=r.endIntersection)
                    .OrderBy(r=>r.name,StringComparer.Ordinal).FirstOrDefault();
                if(returnContinuation==null)
                    throw new InvalidOperationException("No real connected continuation at opposite terminal road end.");
            }
            var prefab=AssetDatabase.LoadAssetAtPath<GameObject>(NpcPilotPrefab);
            if(prefab==null||prefab.GetComponent<NpcCarAgent>()==null||prefab.GetComponent<Rigidbody>()==null||
                prefab.GetComponentsInChildren<WheelCollider>(true).Length!=4||
                prefab.GetComponentsInChildren<MonoBehaviour>(true).Any(m=>m==null||!(m is NpcCarAgent)&&!(m is NpcRecovery)))
                throw new InvalidOperationException("Expected existing four-wheel NPC prefab with only agent/recovery scripts.");
            var colliders=root.GetComponentsInChildren<Collider>(false).Where(c=>c.enabled&&!c.isTrigger).ToArray();
            var allColliders=source.GetRootGameObjects().SelectMany(g=>g.GetComponentsInChildren<Collider>(false))
                .Where(c=>c.enabled&&!c.isTrigger);
            if(!new HashSet<Collider>(colliders).SetEquals(allColliders)||colliders.Any(c=>c.attachedRigidbody!=null))
                throw new InvalidOperationException("Only accounted static source colliders allowed.");
            Scene local=default,staging=default;
            string result=null;int stepsTaken=0,minGrounded=4,groundSamples=0,transitions=0;
            float minClearance=float.PositiveInfinity,peak=0f,tilt=0f,distance=0f;
            try
            {
                local=EditorSceneManager.NewPreviewScene();
                if(!local.IsValid()||!local.isLoaded)throw new InvalidOperationException("No local preview scene.");
                var physics=local.GetPhysicsScene();
                if(!physics.IsValid()||physics.Equals(Physics.defaultPhysicsScene)||physics.Equals(source.GetPhysicsScene()))
                    throw new InvalidOperationException("Preview physics is not isolated.");
                staging=EditorSceneManager.NewScene(NewSceneSetup.EmptyScene,NewSceneMode.Additive);
                if(!staging.IsValid()||staging==source||staging==local||
                    (SceneManager.GetActiveScene()!=staging&&!SceneManager.SetActiveScene(staging)))
                    throw new InvalidOperationException("Cannot activate owned staging scene.");
                var copies=new Dictionary<Collider,Collider>();
                foreach(var c in colliders)
                {
                    var copy=CloneStaticCollider(c,staging,local);
                    // Preserve the agent's existing ancestor-name obstacle
                    // classification even though colliders are copied flat.
                    var names=new List<string>();
                    for(var t=c.transform;t!=null;t=t.parent)names.Add(t.name);
                    copy.name=string.Join("/",names);
                    copies.Add(c,copy);
                }
                var asphalt=originalAsphalt.Select(c=>(MeshCollider)copies[c]).ToList();
                var asphaltSet=new HashSet<Collider>(asphalt);
                var nodeCopies=new Dictionary<RoadIntersection,RoadIntersection>();
                var localRoadSources=turnaroundAgent?new[]{first,returnContinuation}:crossTraffic?new[]{first,second,side}:new[]{first,second};
                foreach(var node in localRoadSources.SelectMany(r=>new[]{r.startIntersection,r.endIntersection}).Distinct())
                {
                    var obj=LocalObject(staging,local,node.name);obj.transform.position=node.transform.position;
                    var copy=obj.AddComponent<RoadIntersection>();copy.sectorTag=node.sectorTag;
                    copy.isStopSignControlled=node.isStopSignControlled;nodeCopies.Add(node,copy);
                }
                SplineRoad CopyRoad(SplineRoad original)
                {
                    var obj=LocalObject(staging,local,original.name);obj.transform.SetPositionAndRotation(original.transform.position,original.transform.rotation);
                    var road=obj.AddComponent<SplineRoad>();road.SetControlPoints(original.GetAllControlPoints());
                    road.laneWidth=original.laneWidth;road.sectorTag=original.sectorTag;
                    road.startIntersection=nodeCopies[original.startIntersection];road.endIntersection=nodeCopies[original.endIntersection];
                    road.startIntersection.RegisterConnectedRoad(road);road.endIntersection.RegisterConnectedRoad(road);
                    if(Mathf.Abs(road.GetTotalLength()-original.GetTotalLength())>.001f)
                        throw new InvalidOperationException("Copied road length differs.");
                    return road;
                }
                var a=CopyRoad(first);var b=terminal?a:CopyRoad(second);
                var continuation=turnaroundAgent?CopyRoad(returnContinuation):null;
                if(pair)
                    result=CheckNpcFollowingPair(source,staging,local,physics,prefab,a,b,nodeCopies[junction],
                        forward,departForward,startT,chosenAngle,dt,asphalt,asphaltSet,
                        crossTraffic?CopyRoad(side):null,sideForward,sideStartT,sideAngle);
                else
                {
                var npc=UnityEngine.Object.Instantiate(prefab);
                if(npc.scene!=staging)throw new InvalidOperationException("NPC clone must be created in staging.");
                SceneManager.MoveGameObjectToScene(npc,local);
                var agent=npc.GetComponent<NpcCarAgent>();var rb=npc.GetComponent<Rigidbody>();
                // Awake at identity rotation, as existing pool instantiation;
                // no recovery, Start, spawner or global network initialization.
                npc.transform.SetPositionAndRotation(Vector3.zero,Quaternion.identity);
                agent.InitializeEditorPilot(a,startT,forward,b);
                var wheels=npc.GetComponentsInChildren<WheelCollider>(false);
                var bodies=npc.GetComponentsInChildren<Collider>(false).Where(c=>c.enabled&&!c.isTrigger&&!(c is WheelCollider)).ToArray();
                if(wheels.Length!=4||bodies.Length!=1||!(bodies[0] is BoxCollider body)||
                    body.attachedRigidbody!=rb||body.transform!=npc.transform||rb.isKinematic||
                    (npc.transform.lossyScale-Vector3.one).sqrMagnitude>.000001f)
                    throw new InvalidOperationException("Expected one root NPC body box and four native wheels.");
                var settings=new SerializedObject(agent);float brake=ReadFloat(settings,"braking");
                if(brake<=0f)throw new InvalidOperationException("Invalid NPC brake setting.");
                var lane=a.GetLanePosition(startT,forward);
                if(!AsphaltHeight(asphalt,lane,out float surface))throw new InvalidOperationException("Missing copied spawn asphalt.");
                npc.transform.position=new Vector3(lane.x,surface+agent.GetGroundClearanceOffset(),lane.z);
                // The native controller uses transform pose, so remove only
                // render interpolation on this manually stepped clone.
                rb.interpolation=RigidbodyInterpolation.None;
                Physics.SyncTransforms();
                if(staging.rootCount!=0||source.isDirty||npc.scene!=local||!physics.Equals(npc.scene.GetPhysicsScene()))
                    throw new InvalidOperationException("NPC isolation check failed.");
                if(terminal)Debug.Log("[ProceduralWorld] V9.2e1 NPC TERMINAL READY: "+first.name+" -> "+junction.name+
                    "; 15m approach, same-road return intent retained; physical turnaround not enabled.");
                else Debug.Log("[ProceduralWorld] V9.2b NPC PILOT READY: "+NpcPilotPrefab+"; "+first.name+" -> "+junction.name+" -> "+second.name+
                    "; reference turn "+chosenAngle.ToString("F1")+" deg; body "+body.size.ToString("F3")+
                    "; mass "+rb.mass.ToString("F1")+" kg; spring targets "+string.Join("/",wheels.Select(w=>w.suspensionSpring.targetPosition.ToString("F3")))+
                    "; current NPC cruise/curve "+ReadFloat(settings,"targetSpeed").ToString("F1")+"/"+ReadFloat(settings,"curveSpeed").ToString("F1")+
                    " km/h; step "+dt.ToString("F3")+" s; no recovery or global physics.");
                var overlaps=new Collider[128];var previous=rb.position;
                void Sample(bool requireGround)
                {
                    if(!TrafficFinite(rb.position)||!TrafficFinite(rb.linearVelocity))throw new InvalidOperationException("Nonfinite NPC physics state.");
                    int grounded=0;
                    foreach(var wheel in wheels)
                    {
                        if(wheel.GetGroundHit(out WheelHit hit))
                        {
                            if(!asphaltSet.Contains(hit.collider))throw new InvalidOperationException("NPC wheel contacted non-asphalt "+hit.collider.name);
                            grounded++;
                        }
                    }
                    if(requireGround){groundSamples++;minGrounded=Mathf.Min(minGrounded,grounded);
                        if(grounded!=4)throw new InvalidOperationException("NPC lost required asphalt wheel contact: "+grounded+"/4");}
                    float currentTilt=Vector3.Angle(rb.rotation*Vector3.up,Vector3.up);
                    tilt=Mathf.Max(tilt,currentTilt);
                    if(currentTilt>15f)throw new InvalidOperationException("NPC tilt exceeds 15 deg.");
                    float clearance=float.PositiveInfinity;
                    for(int x=-1;x<=1;x++)for(int z=-1;z<=1;z++)
                    {
                        var p=rb.position+rb.rotation*(body.center+new Vector3(x*body.size.x*.5f,-body.size.y*.5f,z*body.size.z*.5f));
                        if(!AsphaltHeight(asphalt,p,out float y))throw new InvalidOperationException("NPC body footprint left asphalt at "+p.ToString("F3"));
                        clearance=Mathf.Min(clearance,p.y-y);
                    }
                    minClearance=Mathf.Min(minClearance,clearance);
                    if(clearance<.01f)throw new InvalidOperationException("NPC sampled body clearance below 0.010m: "+clearance.ToString("F6"));
                    int count=physics.OverlapBox(rb.position+rb.rotation*body.center,body.size*.5f,overlaps,rb.rotation,~0,QueryTriggerInteraction.Ignore);
                    if(count==overlaps.Length)throw new InvalidOperationException("NPC body overlap buffer full.");
                    for(int i=0;i<count;i++)if(overlaps[i].attachedRigidbody!=rb)
                        throw new InvalidOperationException("NPC body overlaps copied "+overlaps[i].name);
                    peak=Mathf.Max(peak,rb.linearVelocity.magnitude*3.6f);
                    distance+=Vector3.Distance(previous,rb.position);previous=rb.position;
                }
                void Tick(bool grounded)
                {
                    physics.Simulate(dt);stepsTaken++;Sample(grounded);
                    if(stepsTaken%50==0&&EditorUtility.DisplayCancelableProgressBar(turnaroundPhysical?"V9.2e2b isolated physical turnaround":"V9.2b isolated single NPC",
                        "Steps "+stepsTaken+", road "+agent.CurrentRoad.name+", speed "+agent.CurrentSpeedKmh.ToString("F1"),
                        Mathf.Clamp01(stepsTaken*dt/70f)))throw new OperationCanceledException();
                }
                agent.SetDriveInputs(0f,brake,0f);
                int stable=0;
                for(int i=0;i<Mathf.CeilToInt(6f/dt);i++)
                {
                    Tick(i*dt>=1f);
                    stable=i*dt>=1f&&rb.linearVelocity.magnitude<.05f&&rb.angularVelocity.magnitude<.05f?stable+1:0;
                    if(stable*dt>=1f)break;
                }
                if(stable*dt<1f)throw new InvalidOperationException("NPC did not settle within six seconds.");
                NpcRecovery recovery=null;
                if(terminalRecovery)
                {
                    recovery=npc.GetComponent<NpcRecovery>();
                    if(recovery==null)throw new InvalidOperationException("NPC prefab lacks NpcRecovery.");
                    recovery.VerifyEditorPilotRecoveryReset();
                    Debug.Log("[ProceduralWorld] V9.2e3a RECOVERY RESET AND STUCK POSITIVE CONTROL PASS: "+
                        "ordinary stationary NPC reaches configured "+recovery.EditorPilotStuckTimeout.ToString("F3")+
                        "s threshold; Initialize and explicit OnDisable method reset history; no recovery coroutine started.");
                }
                distance=0f;previous=rb.position;
                bool reached=false;
                if(terminal)stable=0;
                for(int i=0;i<Mathf.CeilToInt(55f/dt);i++)
                {
                    var before=agent.CurrentRoad;var pose=rb.position;
                    agent.StepEditorPilot();
                    if(Vector3.Distance(pose,rb.position)>.001f)throw new InvalidOperationException("NPC control tick changed position without physics.");
                    if(agent.CurrentRoad!=before)transitions++;
                    if(terminal&&(agent.CurrentRoad!=a||agent.IsDrivingForwardOnRoad!=forward||nodeCopies[junction].HasEditorPilotEntry(agent)))
                        throw new InvalidOperationException("Terminal hold changed road/direction or took terminal reservation.");
                    if(agent.CurrentRoad!=a&&agent.CurrentRoad!=b||transitions>1)
                        throw new InvalidOperationException("NPC left planned two-road corridor.");
                    Tick(true);
                    if(terminal)
                    {
                        float station=a.TToDistance(a.GetClosestT(rb.position));
                        float remaining=forward?a.GetTotalLength()-station:station;
                        if(remaining<3f)throw new InvalidOperationException("Terminal approach entered unsafe last 3m.");
                        stable=agent.IsWaitingForTurnaround&&remaining<=8f&&rb.linearVelocity.magnitude<.15f&&
                            rb.angularVelocity.magnitude<.1f?stable+1:0;
                        if(stable*dt>=1f){reached=true;break;}
                        continue;
                    }
                    if(agent.CurrentRoad==b)
                    {
                        float s=b.TToDistance(b.GetClosestT(rb.position));
                        float progress=departForward?s:b.GetTotalLength()-s;
                        if(agent.IsDrivingForwardOnRoad!=departForward)
                            throw new InvalidOperationException("NPC entered next road in wrong direction.");
                        if(progress>=12f){reached=true;break;}
                    }
                }
                if(terminal)
                {
                    if(!reached||transitions!=0||distance<5f)throw new InvalidOperationException("No sustained autonomous terminal stop after physical approach.");
                    float station=a.TToDistance(a.GetClosestT(rb.position));
                    float remaining=forward?a.GetTotalLength()-station:station;
                    result="[ProceduralWorld] V9.2e1 NPC TERMINAL HOLD PILOT PASS: "+source.path+"; "+first.name+" -> "+junction.name+
                        "; "+stepsTaken+" steps, "+distance.ToString("F2")+" m, peak "+peak.ToString("F2")+" km/h, remaining "+remaining.ToString("F3")+
                        " m, stable native stop "+stable+" samples, 0 road transitions, no direction flip or terminal reservation, asphalt wheels "+minGrounded+
                        "/4 ("+groundSamples+" samples), minimum clearance "+minClearance.ToString("F6")+" m, tilt "+tilt.ToString("F2")+
                        " deg; physical turnaround NOT certified.";
                    if(terminalRecovery)
                    {
                        Debug.Log(result);
                        var held=rb.position;
                        var heldRotation=rb.rotation;
                        float timeout=recovery.EditorPilotStuckTimeout;
                        int holdSteps=Mathf.CeilToInt((timeout+2f)/dt);
                        float maxDrift=0f,maxHoldSpeed=0f;
                        Debug.Log("[ProceduralWorld] V9.2e3a TERMINAL RECOVERY GUARD READY: "+a.name+
                            "; recovery threshold "+timeout.ToString("F3")+" s, protected duration "+
                            (holdSteps*dt).ToString("F3")+" s.");
                        for(int i=0;i<holdSteps;i++)
                        {
                            var pose=rb.position;var rotation=rb.rotation;
                            agent.StepEditorPilot();
                            if(Vector3.Distance(pose,rb.position)>.001f||Quaternion.Angle(rotation,rb.rotation)>.05f||
                                !agent.IsWaitingForTurnaround||agent.IsControlledExternally||
                                agent.CurrentRoad!=a||agent.IsDrivingForwardOnRoad!=forward||
                                agent.EditorPilotRouteCount!=2||nodeCopies[junction].HasEditorPilotEntry(agent))
                                throw new InvalidOperationException("Protected terminal lost native route/hold ownership.");
                            recovery.StepEditorProtectedRecovery(dt);
                            if(Vector3.Distance(pose,rb.position)>.001f||Quaternion.Angle(rotation,rb.rotation)>.05f)
                                throw new InvalidOperationException("Protected recovery changed Rigidbody pose outside physics.");
                            Tick(true);
                            maxDrift=Mathf.Max(maxDrift,Vector3.Distance(held,rb.position));
                            maxHoldSpeed=Mathf.Max(maxHoldSpeed,rb.linearVelocity.magnitude);
                            if(maxDrift>.25f||Quaternion.Angle(heldRotation,rb.rotation)>2f||
                                maxHoldSpeed>=.15f||rb.angularVelocity.magnitude>=.1f)
                                throw new InvalidOperationException("Protected terminal drift/speed exceeded settled hold bounds: "+
                                    maxDrift.ToString("F3")+" m, "+maxHoldSpeed.ToString("F3")+" m/s.");
                        }
                        result="[ProceduralWorld] V9.2e3a NPC TERMINAL RECOVERY GUARD PILOT PASS: "+source.path+
                            "; "+holdSteps+" protected recovery ticks, "+(holdSteps*dt).ToString("F3")+" s vs "+
                            timeout.ToString("F3")+" s configured threshold; maximum hold drift "+maxDrift.ToString("F3")+
                            " m, peak hold speed "+maxHoldSpeed.ToString("F3")+" m/s; no recovery ownership or timer accumulation, "+
                            "same road/direction, route occurrences 2 retained, no terminal reservation or teleport; "+
                            "ordinary stuck positive control and reset method checks passed; total "+stepsTaken+
                            " physics steps, asphalt wheels "+minGrounded+"/4 ("+groundSamples+" samples), minimum clearance "+
                            minClearance.ToString("F6")+" m, maximum tilt "+tilt.ToString("F2")+
                            " deg; isolated manual recovery policy ticks, no Play Mode coroutine/pool certification.";
                    }
                    if(turnaroundGuarded||turnaroundRecheck)
                    {
                        Debug.Log(result);
                        // The driving fixture uses flat clone names for obstacle
                        // classification. Only after the physical hold, group
                        // asphalt copies under an explicit temporary surface root.
                        var planningRoot=LocalObject(staging,local,"PW guarded planning asphalt");
                        foreach(var planningAsphaltCollider in asphalt)
                        {
                            planningAsphaltCollider.transform.SetParent(planningRoot.transform,true);
                            planningAsphaltCollider.name="Asphalt";
                        }
                        Physics.SyncTransforms();
                        result=turnaroundRecheck?
                            VerifyTurnaroundRecheck(source,agent,rb,body,wheels,a,forward,planningRoot.transform,asphalt):
                            VerifyGuardedTurnaroundPlanning(source,agent,rb,body,wheels,a,forward,planningRoot.transform,asphalt);
                    }
                    if(turnaroundGeometry)
                    {
                        Debug.Log(result);
                        result=AuditTerminalTurnaroundGeometry(source,physics,agent,rb,body,wheels,a,forward,asphalt,remaining,
                            turnaroundPhysical,dt,Tick,turnaroundAgent,continuation,turnaroundJunction,turnaroundClearance,turnaroundBudget,turnaroundBraking,turnaroundReverseBraking,turnaroundResume,turnaroundPoseBounds);
                        if(turnaroundPhysical)
                            result+="; total "+stepsTaken+" physics steps including approach, total traveled "+distance.ToString("F2")+
                                " m, asphalt wheels "+minGrounded+"/4 ("+groundSamples+" samples), minimum clearance "+
                                minClearance.ToString("F6")+" m, maximum tilt "+tilt.ToString("F2")+" deg";
                    }
                }
                else
                {
                if(!reached||transitions!=1||distance<40f)
                    throw new InvalidOperationException("NPC did not physically traverse the planned junction and reach 12m of the next lane.");
                agent.SetDriveInputs(0f,brake,0f);stable=0;
                for(int i=0;i<Mathf.CeilToInt(5f/dt);i++)
                {
                    Tick(true);
                    stable=rb.linearVelocity.magnitude<.15f&&rb.angularVelocity.magnitude<.1f?stable+1:0;
                    if(stable*dt>=.5f)break;
                }
                if(stable*dt<.5f)throw new InvalidOperationException("NPC did not stop under native wheel braking.");
                result="[ProceduralWorld] V9.2b SINGLE NPC JUNCTION PILOT PASS: "+source.path+
                    "; one existing agent and NPC prefab, "+stepsTaken+" steps, "+distance.ToString("F2")+" m, speed peak "+peak.ToString("F2")+
                    " km/h, transitions "+transitions+", asphalt wheels "+minGrounded+"/4 ("+groundSamples+" samples), minimum body clearance "+
                    minClearance.ToString("F6")+" m, maximum tilt "+tilt.ToString("F2")+" deg; native stop completed. "+
                    "Predetermined two-road route only; no spawning pool, recovery, traffic contention, following, player or dead-end certification.";
                }
                }
            }
            catch(OperationCanceledException){throw;}
            catch(Exception ex){if(pair)throw;throw new InvalidOperationException("steps "+stepsTaken+", transitions "+transitions+
                ", distance "+distance.ToString("F2")+" m, peak "+peak.ToString("F2")+" km/h, min clearance "+
                (float.IsPositiveInfinity(minClearance)?"unmeasured":minClearance.ToString("F6"))+
                ", grounded samples "+groundSamples+", tilt "+tilt.ToString("F2")+" deg; "+ex.Message,ex);}
            finally
            {
                bool closed=true;
                if(local.IsValid()&&!EditorSceneManager.ClosePreviewScene(local))closed=false;
                if(staging.IsValid()&&staging.isLoaded)
                {
                    if(SceneManager.GetActiveScene()!=source)SceneManager.SetActiveScene(source);
                    if(!EditorSceneManager.CloseScene(staging,true))closed=false;
                }
                if(!closed||source.isDirty||SceneManager.sceneCount!=1||SceneManager.GetActiveScene()!=source)
                    throw new InvalidOperationException("NPC pilot cleanup did not restore the clean source; do not save unexpected changes.");
                verify();
            }
            if(result!=null)Debug.Log(result+" Temporary scenes closed; source unchanged. Full Generate locked.");
        }

        // A moving NPC receives a late foreign body only after physically
        // driving in the selected forward/reverse phase. No synthetic agent motion, inputs,
        // velocity assignment or pose correction. Existing Tick samples
        // actual contact/clearance/tilt after every local simulation step.
        private static string VerifyNativeTurnaroundBraking(Scene source,NpcCarAgent agent,Rigidbody rb,
            BoxCollider body,WheelCollider[] wheels,SplineRoad road,bool forward,NpcTurnaroundClearance clearance,
            Vector3 heading,float steer,float dt,Action<bool> tick,float brake,bool reverse=false,
            bool resume=false,float[] angles=null)
        {
            string stage=resume?(reverse?"V9.2e4j5":"V9.2e4j4"):reverse?"V9.2e4j3":"V9.2e4j2";
            int direction=reverse?-1:1,targetPhase=reverse?1:0;
            steer*=direction;
            var start=rb.position;
            float traveled=0f;
            int driveSteps=0;
            void RequireRoute()
            {
                if(agent.EditorPilotTurnaroundCompleted||agent.CurrentRoad!=road||
                    agent.IsDrivingForwardOnRoad!=forward||agent.EditorPilotRouteCount!=3||
                    !agent.IsWaitingForTurnaround||agent.IsControlledExternally||
                    agent.HasTerminalTurnaroundReservation||agent.HasQueuedTerminalTurnaroundReservation)
                    throw new InvalidOperationException("Interrupted maneuver route or control changed.");
            }
            void Step()
            {
                var pose=rb.position;var rotation=rb.rotation;
                var velocity=rb.linearVelocity;var angular=rb.angularVelocity;
                agent.StepEditorPilot();
                if(Vector3.Distance(pose,rb.position)>.001f||Quaternion.Angle(rotation,rb.rotation)>.05f||
                    Vector3.Distance(velocity,rb.linearVelocity)>.001f||Vector3.Distance(angular,rb.angularVelocity)>.001f)
                    throw new InvalidOperationException("Control changed pose or velocity outside physics.");
                RequireRoute();
            }
            void RequireBrake()
            {
                if(!agent.EditorPilotTurnaroundOccupancyAborted||agent.EditorPilotTurnaroundAbortReason!=2||
                    agent.EditorPilotTurnaroundPhase!=targetPhase||
                    wheels.Any(w=>Mathf.Abs(w.motorTorque)>.001f||Mathf.Abs(w.brakeTorque-brake)>.01f))
                    throw new InvalidOperationException("Expected sticky native zero motor/full brake.");
            }
            if(reverse)
            {
                // Reach the second phase via the existing controller and
                // local physics only; phase handoff must be a real stop.
                int forwardSteps=0;
                for(int i=0;i<Mathf.CeilToInt(50f/dt);i++)
                {
                    Step();
                    if(agent.EditorPilotTurnaroundOccupancyAborted)
                        throw new InvalidOperationException("Unexpected abort during clear first phase.");
                    if(agent.EditorPilotTurnaroundPhase==1)break;
                    if(agent.EditorPilotTurnaroundPhase!=0)
                        throw new InvalidOperationException("Unexpected phase before reverse.");
                    tick(true);forwardSteps++;
                }
                if(agent.EditorPilotTurnaroundPhase!=1||forwardSteps==0||
                    rb.linearVelocity.magnitude>=.05f||rb.angularVelocity.magnitude>=.05f||
                    Vector3.Distance(start,rb.position)<1f)
                    throw new InvalidOperationException("Forward phase did not physically finish at a native stop.");
                Debug.Log("[ProceduralWorld] "+stage+" FORWARD PHASE AND REVERSE ENTRY PASS: "+
                    forwardSteps+" physics steps; native stop before reverse; route unchanged.");
                start=rb.position;
            }
            for(int i=0;i<Mathf.CeilToInt(8f/dt);i++)
            {
                Step();
                if(agent.EditorPilotTurnaroundOccupancyAborted||agent.EditorPilotTurnaroundPhase!=targetPhase)
                    throw new InvalidOperationException("Unexpected obstacle or phase change before late stimulus.");
                var prior=rb.position;
                tick(true);driveSteps++;
                traveled+=Vector3.Distance(prior,rb.position);
                if(traveled>=.30f&&rb.linearVelocity.magnitude>=.45f&&
                    (!reverse||wheels.Any(w=>w.motorTorque<-.001f)))break;
            }
            float speed=rb.linearVelocity.magnitude;
            if(traveled<.30f||speed<.45f||speed>1f||Vector3.Distance(rb.position,start)<.20f||
                !wheels.Any(w=>w.motorTorque*direction>.001f))
                throw new InvalidOperationException("NPC did not physically approach a moving test state.");
            var actualHeading=Vector3.ProjectOnPlane(rb.rotation*Vector3.forward,Vector3.up).normalized;
            float yaw=Vector3.SignedAngle(heading,actualHeading,Vector3.up)*Mathf.Deg2Rad;
            float absoluteYaw=Mathf.Abs(yaw)*Mathf.Rad2Deg;
            if((reverse?(absoluteYaw<45f||absoluteYaw>75f):absoluteYaw>25f)||
                Vector3.Dot(rb.linearVelocity,actualHeading)*direction<.35f)
                throw new InvalidOperationException("Unexpected signed movement/yaw for late occupancy stimulus.");
            var rear=rb.position+actualHeading*clearance.RearZ+Vector3.Cross(Vector3.up,actualHeading)*clearance.RearX;
            if(!NpcTurnaroundGeometry.CheckBrakingHorizon(heading,rear,yaw,speed,direction,steer,clearance.Wheelbase,
                clearance.CheckPose,out _,out _,out float horizon))
                throw new InvalidOperationException("Unobstructed moving horizon rejected.");
            var blocker=new GameObject("PW native braking late foreign body");
            SceneManager.MoveGameObjectToScene(blocker,rb.gameObject.scene);
            var obstacle=blocker.AddComponent<BoxCollider>();obstacle.size=Vector3.one*.04f;
            var foreign=blocker.AddComponent<Rigidbody>();foreign.isKinematic=true;foreign.useGravity=false;
            try
            {
                // Choose the furthest tested position whose small physical
                // collider is outside the current padded footprint but
                // inside a projected sample. This is fixture placement only.
                var planarRotation=Quaternion.LookRotation(actualHeading,Vector3.up);
                var bodyCenter=rb.position+planarRotation*body.center;
                foreign.rotation=planarRotation;
                bool placed=false;int hitSample=0;
                for(int i=0;i<8;i++)
                {
                    float gap=horizon-.02f-i*.025f;
                    if(gap<.075f)break;
                    foreign.position=bodyCenter+actualHeading*direction*(body.size.z*.5f+.20f+gap);
                    Physics.SyncTransforms();
                    if(clearance.CheckPose(rear,yaw)==0&&
                        !NpcTurnaroundGeometry.CheckBrakingHorizon(heading,rear,yaw,speed,direction,steer,clearance.Wheelbase,
                            clearance.CheckPose,out int samples,out int reason,out _)&&reason==2&&samples>1)
                    {placed=true;hitSample=samples;break;}
                }
                if(!placed)throw new InvalidOperationException("Could not isolate a late projected overlap with current footprint clear.");
                Debug.Log("[ProceduralWorld] "+stage+" MOVING OCCUPANCY READY: "+driveSteps+
                    " native steps, "+traveled.ToString("F3")+" m, "+speed.ToString("F3")+" m/s; horizon "+
                    horizon.ToString("F3")+" m, projected overlap sample "+hitSample+"; current padded pose clear; signed speed "+
                    (Vector3.Dot(rb.linearVelocity,actualHeading)).ToString("F3")+" m/s, steer "+steer.ToString("F1")+" deg.");
                var brakingStart=rb.position;
                int stable=0,brakingSteps=0;
                float stopDistance=0f;
                for(int i=0;i<Mathf.CeilToInt(5f/dt);i++)
                {
                    Step();RequireBrake();
                    if(resume&&i==0&&agent.RequestEditorPilotTurnaroundResume())
                        throw new InvalidOperationException("Resume accepted before stable stop.");
                    var prior=rb.position;
                    tick(true);brakingSteps++;
                    stopDistance+=Vector3.Distance(prior,rb.position);
                    if(stopDistance>horizon)
                        throw new InvalidOperationException("Physical stopping travel exceeded sampled horizon.");
                    stable=rb.linearVelocity.magnitude<.05f&&rb.angularVelocity.magnitude<.05f?stable+1:0;
                    if(stable*dt>=.5f)break;
                }
                if(stable*dt<.5f)
                    throw new InvalidOperationException("Native braking did not settle for 0.5 seconds.");
                Debug.Log("[ProceduralWorld] "+stage+" PHYSICAL BRAKING PASS: "+brakingSteps+" steps, "+
                    stopDistance.ToString("F3")+" m traveled, "+Vector3.Distance(brakingStart,rb.position).ToString("F3")+
                    " m displacement, "+stable+" stable samples; zero motor/full brake and route unchanged.");
                if(resume)
                {
                    // The controller's own stable counter is sampled before
                    // physics, so wait additional braked steps before asking.
                    for(int i=0;i<Mathf.CeilToInt(.2f/dt);i++){Step();RequireBrake();tick(true);}
                    if(!agent.RequestEditorPilotTurnaroundResume())
                        throw new InvalidOperationException("Stable blocked resume request not accepted for evaluation.");
                    Step();RequireBrake();
                    if(agent.EditorPilotTurnaroundResumeRejection!=2||agent.EditorPilotTurnaroundResumeSamples<=1)
                        throw new InvalidOperationException("Remaining path did not reject retained obstacle.");
                    tick(true);
                    Debug.Log("[ProceduralWorld] "+stage+" EARLY AND BLOCKED RESUME PASS: moving request denied, retained blocker rejected.");
                }
                obstacle.enabled=false;Physics.SyncTransforms();
                var stopped=rb.position;
                float maxDrift=0f;
                int holdSteps=Mathf.CeilToInt(1f/dt);
                for(int i=0;i<holdSteps;i++)
                {
                    Step();RequireBrake();tick(true);
                    maxDrift=Mathf.Max(maxDrift,Vector3.Distance(stopped,rb.position));
                    if(maxDrift>.02f||rb.linearVelocity.magnitude>=.05f||rb.angularVelocity.magnitude>=.05f)
                        throw new InvalidOperationException("Sticky abort moved or resumed after obstacle removal.");
                }
                Debug.Log("[ProceduralWorld] "+stage+" STICKY ABORT HOLD PASS: "+holdSteps+" steps after removal; max drift "+
                    maxDrift.ToString("F3")+" m, route 3 occurrences and original direction retained.");
                if(resume)
                    return VerifyExplicitTurnaroundResume(source,agent,rb,body,wheels,road,forward,clearance,
                        heading,steer,angles,dt,tick,obstacle,foreign,reverse);
                return "[ProceduralWorld] "+stage+" NPC TURNAROUND "+(reverse?"REVERSE":"NATIVE")+" BRAKING PILOT PASS: "+source.path+
                    "; moving speed "+speed.ToString("F3")+" m/s, sampled horizon "+horizon.ToString("F3")+
                    " m, physical braking travel "+stopDistance.ToString("F3")+" m, stable "+stable+
                    " samples, post-removal hold "+holdSteps+" steps, max drift "+maxDrift.ToString("F3")+
                    " m; actual WheelCollider/Rigidbody movement and braking, no route commit, no automatic resume/runtime activation";
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(blocker);
                Physics.SyncTransforms();
            }
        }

        // Separate distal-occupancy rejection from the short horizon, then
        // explicitly resume and finish with the same native controller.
        private static string VerifyExplicitTurnaroundResume(Scene source,NpcCarAgent agent,Rigidbody rb,
            BoxCollider body,WheelCollider[] wheels,SplineRoad road,bool forward,NpcTurnaroundClearance clearance,
            Vector3 heading,float steer,float[] angles,float dt,Action<bool> tick,BoxCollider obstacle,Rigidbody foreign,
            bool reverse)
        {
            string stage=reverse?"V9.2e4j5":"V9.2e4j4";
            int phase=reverse?1:0,direction=reverse?-1:1;
            if(agent.EditorPilotTurnaroundPhase!=phase||!agent.EditorPilotTurnaroundOccupancyAborted)
                throw new InvalidOperationException("Unexpected interrupted phase before explicit resume.");
            var start=rb.position;
            var h=Vector3.ProjectOnPlane(rb.rotation*Vector3.forward,Vector3.up).normalized;
            var right=Vector3.Cross(Vector3.up,heading);
            float yaw=Vector3.SignedAngle(heading,h,Vector3.up)*Mathf.Deg2Rad;
            int side=steer*direction<0f?-1:1;
            float k=Mathf.Tan(Mathf.Abs(steer)*Mathf.Deg2Rad)/clearance.Wheelbase;
            var rear=start+h*clearance.RearZ+Vector3.Cross(Vector3.up,h)*clearance.RearX;
            var end=rear;float endYaw=yaw;
            float completedGoal=0f;
            for(int i=0;i<phase;i++)completedGoal+=angles[i];
            for(int i=phase;i<3;i++)
            {
                float remaining=i==phase?completedGoal+angles[i]-side*yaw*Mathf.Rad2Deg:angles[i];
                float sign=i==1?-1f:1f;
                NpcTurnaroundGeometry.AdvanceRearAxle(heading,right,end,endYaw,
                    remaining*Mathf.Deg2Rad/k*sign,k*side*sign,out Vector3 next,out float nextYaw);
                end=next;endYaw=nextYaw;
            }
            var endpoint=clearance.RootAt(end,endYaw);
            if(!clearance.TryAsphaltHeight(endpoint,out float endHeight)||
                !clearance.TryAsphaltHeight(start,out float startHeight))
                throw new InvalidOperationException("Resume endpoint lacks asphalt.");
            endpoint.y=endHeight+start.y-startHeight;
            var endRotation=Quaternion.LookRotation(heading*Mathf.Cos(endYaw)+right*Mathf.Sin(endYaw),Vector3.up);
            foreign.position=endpoint+endRotation*body.center;foreign.rotation=endRotation;
            obstacle.enabled=true;Physics.SyncTransforms();
            if(clearance.CheckPose(end,endYaw)!=2||
                !NpcTurnaroundGeometry.CheckBrakingHorizon(heading,rear,yaw,0f,direction,steer,clearance.Wheelbase,
                    clearance.CheckPose,out _,out _,out _))
                throw new InvalidOperationException("Distal blocker did not isolate remaining path from short horizon.");
            void Step(bool allowCommit)
            {
                var pose=rb.position;var rotation=rb.rotation;var v=rb.linearVelocity;var av=rb.angularVelocity;
                agent.StepEditorPilot();
                if(Vector3.Distance(pose,rb.position)>.001f||Quaternion.Angle(rotation,rb.rotation)>.05f||
                    Vector3.Distance(v,rb.linearVelocity)>.001f||Vector3.Distance(av,rb.angularVelocity)>.001f)
                    throw new InvalidOperationException("Resume control changed pose/velocity outside physics.");
                if(agent.CurrentRoad!=road||agent.IsControlledExternally||agent.HasTerminalTurnaroundReservation||
                    agent.HasQueuedTerminalTurnaroundReservation)
                    throw new InvalidOperationException("Resume changed road or ownership.");
                if(!agent.EditorPilotTurnaroundCompleted)
                {
                    if(agent.EditorPilotRouteCount!=3||agent.IsDrivingForwardOnRoad!=forward||!agent.IsWaitingForTurnaround)
                        throw new InvalidOperationException("Resume consumed route before physical completion.");
                }
                else if(!allowCommit||agent.EditorPilotRouteCount!=2||agent.IsDrivingForwardOnRoad==forward||
                    agent.IsWaitingForTurnaround||rb.linearVelocity.magnitude>=.05f||rb.angularVelocity.magnitude>=.05f)
                    throw new InvalidOperationException("Resume committed without verified native stop.");
            }
            if(!agent.RequestEditorPilotTurnaroundResume())throw new InvalidOperationException("Distal resume request denied prematurely.");
            Step(false);
            if(!agent.EditorPilotTurnaroundOccupancyAborted||agent.EditorPilotTurnaroundResumeRejection!=2||
                agent.EditorPilotTurnaroundPhase!=phase||
                agent.EditorPilotTurnaroundResumeSamples<=2||wheels.Any(w=>Mathf.Abs(w.motorTorque)>.001f||w.brakeTorque<=0f))
                throw new InvalidOperationException("Distal blocker failed to prevent resume.");
            tick(true);
            Debug.Log("[ProceduralWorld] "+stage+" DISTAL OCCUPANCY RESUME REJECTION PASS: "+
                agent.EditorPilotTurnaroundResumeSamples+" samples; short horizon clear, remaining path blocked.");
            obstacle.enabled=false;Physics.SyncTransforms();
            // Request alone must not change pose or wheel commands.
            if(!agent.RequestEditorPilotTurnaroundResume()||agent.RequestEditorPilotTurnaroundResume()||
                !agent.EditorPilotTurnaroundOccupancyAborted||wheels.Any(w=>Mathf.Abs(w.motorTorque)>.001f))
                throw new InvalidOperationException("Explicit resume request lifecycle failed.");
            Step(false);
            if(agent.EditorPilotTurnaroundOccupancyAborted||agent.EditorPilotTurnaroundResumeRejection!=0||
                agent.EditorPilotTurnaroundPhase!=phase||
                agent.EditorPilotTurnaroundResumeSamples<=2||!wheels.Any(w=>w.motorTorque*direction>.001f))
                throw new InvalidOperationException("Clear remaining path did not authorize native resume.");
            int samples=agent.EditorPilotTurnaroundResumeSamples,steps=0,lastPhase=phase;
            float travel=0f,reverseTravel=0f;bool reverseMotion=false,reverseExit=false;
            for(int i=0;i<Mathf.CeilToInt(140f/dt);i++)
            {
                var prior=rb.position;
                var priorHeading=Vector3.ProjectOnPlane(rb.rotation*Vector3.forward,Vector3.up).normalized;
                int beforePhase=agent.EditorPilotTurnaroundPhase;
                tick(true);steps++;
                travel+=Vector3.Distance(prior,rb.position);
                if(reverse&&beforePhase==1)
                {
                    reverseTravel+=Mathf.Max(0f,-Vector3.Dot(rb.position-prior,priorHeading));
                    if(Vector3.Dot(rb.linearVelocity,priorHeading)<-.35f&&wheels.Any(w=>w.motorTorque<-.001f))
                        reverseMotion=true;
                }
                Step(true);
                if(agent.EditorPilotTurnaroundCompleted)
                {
                    if(lastPhase!=3)throw new InvalidOperationException("Resume skipped final native stop phase.");
                    break;
                }
                if(agent.EditorPilotTurnaroundOccupancyAborted)throw new InvalidOperationException("Unexpected abort after clear resume.");
                int afterPhase=agent.EditorPilotTurnaroundPhase;
                if(afterPhase<lastPhase||afterPhase>lastPhase+1)
                    throw new InvalidOperationException("Resume reset or skipped maneuver phase.");
                if(reverse&&beforePhase==1&&afterPhase==2)
                {
                    if(!reverseMotion||reverseTravel<.25f||rb.linearVelocity.magnitude>=.05f||
                        rb.angularVelocity.magnitude>=.05f)
                        throw new InvalidOperationException("Reverse resume lacked actual reverse travel or native phase stop.");
                    reverseExit=true;
                    Debug.Log("[ProceduralWorld] V9.2e4j5 REVERSE MOTION AND PHASE EXIT PASS: "+
                        reverseTravel.ToString("F3")+" m signed reverse travel after resume; native stop before final forward phase.");
                }
                lastPhase=afterPhase;
            }
            if(reverse&&!reverseExit)throw new InvalidOperationException("Reverse resume did not complete reverse phase.");
            if(!agent.EditorPilotTurnaroundCompleted||travel<5f)
                throw new InvalidOperationException("Resumed maneuver did not physically finish.");
            Debug.Log("[ProceduralWorld] "+stage+" PHYSICAL RESUME AND ROUTE COMMIT PASS: "+steps+
                " physics steps, "+travel.ToString("F3")+" m after resume; route 3 -> 2; "+agent.EditorPilotTurnaroundSummary);
            return "[ProceduralWorld] "+stage+" NPC TURNAROUND "+(reverse?"REVERSE ":"")+"SAFE RESUME PILOT PASS: "+source.path+
                "; early/retained/distal rejection, explicit clear resume "+samples+" samples, "+
                travel.ToString("F3")+" m after resume, exact native route commit; no runtime activation";
        }

        private static string VerifyTurnaroundRecheck(Scene source,NpcCarAgent agent,Rigidbody rb,BoxCollider body,
            WheelCollider[] wheels,SplineRoad road,bool forward,Transform surfaceRoot,List<MeshCollider> asphalt)
        {
            var start=rb.position;var rotation=rb.rotation;var linear=rb.linearVelocity;var angular=rb.angularVelocity;
            var heading=Vector3.ProjectOnPlane(rotation*Vector3.forward,Vector3.up).normalized;
            var right=Vector3.Cross(Vector3.up,heading);
            var surfaces=NpcTurnaroundSurfaceSource.Capture(surfaceRoot);
            if(!new HashSet<MeshCollider>(asphalt).SetEquals(surfaces.GetCurrentSurfaces()))
                throw new InvalidOperationException("Missing exact copied asphalt source.");
            var clearance=new NpcTurnaroundClearance(rb.gameObject.scene.GetPhysicsScene(),rb,body,wheels,asphalt,start,heading);

            void Complete(NpcTurnaroundPlanningSession session,out NpcTurnaroundGeometry.SearchResult plan)
            {
                int slices=0;
                while(!session.TryGetResult(out plan))
                {
                    if(session.IsInvalidated||++slices>100000)
                        throw new InvalidOperationException("Revalidation fixture planning failed.");
                    session.Advance(32,2.0);
                    if(slices%25==0&&EditorUtility.DisplayCancelableProgressBar("V9.2e4h planning",
                        "Work "+session.WorkUnits,Mathf.Clamp01(session.WorkUnits/4507f)))
                        throw new OperationCanceledException();
                }
                if(plan==null||plan.Total!=1782||plan.GoalRejected!=1661||plan.AsphaltRejected!=114||
                    plan.OverlapRejected!=0||plan.Passed!=7||plan.Steer!=35f||plan.Side!=-1||
                    plan.Angles==null||!plan.Angles.SequenceEqual(new[]{50f,30f,100f})||
                    Mathf.Abs(plan.Length-11.404f)>.002f||session.WorkUnits!=4507)
                    throw new InvalidOperationException("Revalidation fixture plan differs from reference.");
            }
            void RequireHeld()
            {
                if(Vector3.Distance(start,rb.position)>.001f||Quaternion.Angle(rotation,rb.rotation)>.05f||
                    Vector3.Distance(linear,rb.linearVelocity)>.001f||Vector3.Distance(angular,rb.angularVelocity)>.001f||
                    agent.CurrentRoad!=road||agent.IsDrivingForwardOnRoad!=forward||!agent.IsWaitingForTurnaround||
                    agent.IsControlledExternally||agent.EditorPilotRouteCount!=2)
                    throw new InvalidOperationException("Revalidation changed held NPC state.");
            }

            int clearSamples,blockedSamples,restoredSamples;
            double clearMs,blockedMs,restoredMs;
            using(var completed=NpcTurnaroundPlanningSession.Begin(agent,surfaces,body,wheels))
            {
                Complete(completed,out var plan);
                // Mutating a consumer's returned array must not change the
                // internally retained candidate used for safety rechecks.
                float originalAngle=plan.Angles[0];plan.Angles[0]=0f;
                if(!completed.TryGetResult(out plan)||plan.Angles[0]!=originalAngle)
                    throw new InvalidOperationException("Consumer modified internal selected angles.");
                var clock=System.Diagnostics.Stopwatch.StartNew();
                if(!completed.TryRevalidateSelected(out clearSamples,out int clearReason)||clearReason!=0||clearSamples<=0)
                    throw new InvalidOperationException("Clear completed candidate did not revalidate.");
                clearMs=clock.Elapsed.TotalMilliseconds;
                Debug.Log("[ProceduralWorld] V9.2e4h SELECTED PLAN REVALIDATION PASS: "+clearSamples+
                    " pose samples, "+clearMs.ToString("F3")+" ms; defensive result copy.");

                var endpointRear=start+right*clearance.RearX+heading*clearance.RearZ;float endpointYaw=0f;
                float recheckCurvature=Mathf.Tan(plan.Steer*Mathf.Deg2Rad)/clearance.Wheelbase;
                for(int i=0;i<3;i++)
                {
                    float sign=i==1?-1f:1f;
                    NpcTurnaroundGeometry.AdvanceRearAxle(heading,right,endpointRear,endpointYaw,
                        plan.Angles[i]*Mathf.Deg2Rad/recheckCurvature*sign,recheckCurvature*plan.Side*sign,
                        out Vector3 nr,out float ny);
                    endpointRear=nr;endpointYaw=ny;
                }
                var endRoot=clearance.RootAt(endpointRear,endpointYaw);
                if(!clearance.TryAsphaltHeight(endRoot,out float endHeight)||
                    !clearance.TryAsphaltHeight(start,out float startHeight))
                    throw new InvalidOperationException("Missing endpoint asphalt.");
                endRoot.y=endHeight+start.y-startHeight;
                var endRotation=Quaternion.LookRotation(heading*Mathf.Cos(endpointYaw)+right*Mathf.Sin(endpointYaw),Vector3.up);
                GameObject lateBlocker=null;
                long completedUnits=completed.WorkUnits;
                try
                {
                    lateBlocker=new GameObject("PW late occupancy blocker");
                    SceneManager.MoveGameObjectToScene(lateBlocker,rb.gameObject.scene);
                    lateBlocker.transform.SetPositionAndRotation(endRoot+endRotation*body.center+Vector3.up*20f,endRotation);
                    lateBlocker.AddComponent<BoxCollider>().size=Vector3.one*.5f;
                    var foreignBody=lateBlocker.AddComponent<Rigidbody>();foreignBody.isKinematic=true;foreignBody.useGravity=false;
                    Physics.SyncTransforms();
                    if(!completed.TryRevalidateSelected(out int outsideSamples,out _)||outsideSamples!=clearSamples)
                        throw new InvalidOperationException("Unrelated foreign body prevented revalidation.");
                    // Only the isolated obstacle is repositioned as a test
                    // stimulus. The NPC never moves and no simulation occurs.
                    foreignBody.position=endRoot+endRotation*body.center;
                    Physics.SyncTransforms();
                    var initialRear=start+right*clearance.RearX+heading*clearance.RearZ;
                    if(clearance.CheckPose(initialRear,0f)!=0||clearance.CheckPose(endpointRear,endpointYaw)!=2)
                        throw new InvalidOperationException("Late blocker did not isolate candidate occupancy.");
                    if(!completed.TryGetResult(out _))
                        throw new InvalidOperationException("Expected advisory geometry before occupancy recheck.");
                    clock.Restart();
                    if(completed.TryRevalidateSelected(out blockedSamples,out int blockedReason)||blockedReason!=2||
                        blockedSamples<=0||blockedSamples>clearSamples||!completed.IsInvalidated||
                        completed.TryGetResult(out _)||completed.Advance(32,2.0)!=0||completed.WorkUnits!=completedUnits)
                        throw new InvalidOperationException("Late occupancy failed to revoke completed plan.");
                    blockedMs=clock.Elapsed.TotalMilliseconds;
                    Debug.Log("[ProceduralWorld] V9.2e4h LATE OCCUPANCY REJECTED: "+blockedSamples+
                        " samples, "+blockedMs.ToString("F3")+" ms; overlap reason 2; stale plan revoked.");
                }
                finally
                {
                    if(lateBlocker!=null)UnityEngine.Object.DestroyImmediate(lateBlocker);
                    Physics.SyncTransforms();
                }
                if(completed.TryGetResult(out _)||completed.TryRevalidateSelected(out _,out _)||!completed.IsInvalidated)
                    throw new InvalidOperationException("Blocked plan revived after obstacle removal.");
                RequireHeld();
            }

            using(var fresh=NpcTurnaroundPlanningSession.Begin(agent,surfaces,body,wheels))
            {
                Complete(fresh,out _);
                var restoredClock=System.Diagnostics.Stopwatch.StartNew();
                if(!fresh.TryRevalidateSelected(out restoredSamples,out int restoredReason)||restoredReason!=0||
                    restoredSamples!=clearSamples)
                    throw new InvalidOperationException("Fresh search failed after obstruction removal.");
                restoredMs=restoredClock.Elapsed.TotalMilliseconds;
                RequireHeld();
            }
            return "[ProceduralWorld] V9.2e4h NPC TURNAROUND REVALIDATION PILOT PASS: "+source.path+
                "; clear "+clearSamples+" samples/"+clearMs.ToString("F3")+" ms, blocked "+blockedSamples+
                " samples/"+blockedMs.ToString("F3")+" ms, fresh "+restoredSamples+" samples/"+restoredMs.ToString("F3")+
                " ms; advisory angle copy, late foreign body overlap and sticky revocation passed; fresh reference geometry restored; "+
                "no NPC motion, route or control change; sampled occupancy snapshot only, no dynamic prediction, reservation or runtime activation.";
        }

        private static string VerifyGuardedTurnaroundPlanning(Scene source,NpcCarAgent agent,Rigidbody rb,BoxCollider body,
            WheelCollider[] wheels,SplineRoad road,bool forward,Transform surfaceRoot,List<MeshCollider> asphalt)
        {
            const int unitBudget=32;const double timeBudget=2.0;
            var start=rb.position;var rotation=rb.rotation;var linear=rb.linearVelocity;var angular=rb.angularVelocity;
            var surfaces=NpcTurnaroundSurfaceSource.Capture(surfaceRoot);
            if(!new HashSet<MeshCollider>(asphalt).SetEquals(surfaces.GetCurrentSurfaces())||
                !agent.IsWaitingForTurnaround||agent.EditorPilotRouteCount!=2||agent.IsControlledExternally)
                throw new InvalidOperationException("Missing held agent or exact copied asphalt source.");

            NpcTurnaroundPlanningSession Begin()=>NpcTurnaroundPlanningSession.Begin(agent,surfaces,body,wheels);
            void StartProbe(NpcTurnaroundPlanningSession session)
            {
                if(session.Advance(unitBudget,timeBudget)<=0||session.IsInvalidated||session.TryGetResult(out _))
                    throw new InvalidOperationException("Expected in-progress guarded search without a partial result.");
            }
            void RequireInvalid(NpcTurnaroundPlanningSession session,string reason)
            {
                long before=session.WorkUnits;
                if(session.Advance(unitBudget,timeBudget)!=0||!session.IsInvalidated||
                    session.TryGetResult(out _)||session.WorkUnits!=before)
                    throw new InvalidOperationException("Stale planning continued or exposed a result after "+reason+".");
            }

            using(var pending=Begin())
            {
                StartProbe(pending);
                var changed=asphalt[0];changed.enabled=false;
                try{RequireInvalid(pending,"surface disable");}
                finally{changed.enabled=true;}
                if(!surfaces.IsCurrent())throw new InvalidOperationException("Temporary surface not restored.");
                RequireInvalid(pending,"surface restoration");
            }
            Debug.Log("[ProceduralWorld] V9.2e4f SURFACE INVALIDATION PASS: no stale work/result after disable and restoration.");
            using(var pending=Begin())
            {
                StartProbe(pending);agent.IsControlledExternally=true;
                try{RequireInvalid(pending,"external owner");}
                finally{agent.IsControlledExternally=false;}
                RequireInvalid(pending,"ownership restoration");
            }
            Debug.Log("[ProceduralWorld] V9.2e4f OWNERSHIP INVALIDATION PASS: no stale work/result.");
            using(var pending=Begin())
            {
                StartProbe(pending);float width=road.laneWidth;road.laneWidth=width+.1f;
                try{RequireInvalid(pending,"lane width revision");}
                finally{road.laneWidth=width;}
                RequireInvalid(pending,"road restoration");
            }
            Debug.Log("[ProceduralWorld] V9.2e4f ROAD INVALIDATION PASS: no stale work/result.");
            using(var pending=Begin())
            {
                StartProbe(pending);pending.Invalidate();RequireInvalid(pending,"explicit world revision");
            }
            Debug.Log("[ProceduralWorld] V9.2e4f EXPLICIT INVALIDATION PASS: no stale work/result.");

            int slices=0,maxUnits=0;double maxMs=0,cumulativeMs=0;
            using(var complete=Begin())
            {
                NpcTurnaroundGeometry.SearchResult plan;
                while(!complete.TryGetResult(out plan))
                {
                    if(complete.IsInvalidated||++slices>100000)
                        throw new InvalidOperationException("Stable guarded planning did not complete.");
                    int units=complete.Advance(unitBudget,timeBudget);
                    if(units<0||units>unitBudget||complete.IsInvalidated)
                        throw new InvalidOperationException("Guarded search budget or validity failure.");
                    maxUnits=Mathf.Max(maxUnits,units);
                    maxMs=Math.Max(maxMs,complete.LastSliceMilliseconds);
                    cumulativeMs+=complete.LastSliceMilliseconds;
                    if(slices%25==0&&EditorUtility.DisplayCancelableProgressBar("V9.2e4f guarded search",
                        "Work "+complete.WorkUnits,Mathf.Clamp01(complete.WorkUnits/4507f)))
                        throw new OperationCanceledException();
                }
                if(plan==null||plan.Total!=1782||plan.GoalRejected!=1661||plan.AsphaltRejected!=114||
                    plan.OverlapRejected!=0||plan.Passed!=7||plan.Steer!=35f||plan.Side!=-1||
                    plan.Angles==null||!plan.Angles.SequenceEqual(new[]{50f,30f,100f})||
                    Mathf.Abs(plan.Length-11.404f)>.002f||Mathf.Abs(plan.GoalError-.359f)>.002f||
                    Mathf.Abs(plan.HeadingError-.08f)>.02f||complete.WorkUnits!=4507)
                    throw new InvalidOperationException("Guarded search differs from measured repaired-scene geometry reference.");
                if(Vector3.Distance(start,rb.position)>.001f||Quaternion.Angle(rotation,rb.rotation)>.05f||
                    Vector3.Distance(linear,rb.linearVelocity)>.001f||Vector3.Distance(angular,rb.angularVelocity)>.001f||
                    agent.CurrentRoad!=road||agent.IsDrivingForwardOnRoad!=forward||
                    !agent.IsWaitingForTurnaround||agent.IsControlledExternally||agent.EditorPilotRouteCount!=2)
                    throw new InvalidOperationException("Guarded search changed held NPC state.");
                Debug.Log("[ProceduralWorld] V9.2e4f GUARDED PLAN READY: "+plan.Total+" candidates/"+plan.Passed+
                    " accepted, "+complete.WorkUnits+" work units, "+slices+" slices, max "+maxUnits+"/"+unitBudget+
                    " units, cumulative guarded Advance "+cumulativeMs.ToString("F3")+" ms, max guarded Advance "+
                    maxMs.ToString("F3")+" ms; identical reference geometry; no movement or route change.");
                // Deliberate lifecycle stimulus only after the held-state proof.
                // Existing reset API clears the route; no spawn, physics step or
                // pose change. A completed plan must no longer be retrievable.
                agent.ResetForPoolReturn();
                if(complete.TryGetResult(out _)||!complete.IsInvalidated)
                    throw new InvalidOperationException("Completed plan survived NPC route/lifecycle reset.");
                RequireInvalid(complete,"pool reset");
                if(Vector3.Distance(start,rb.position)>.001f||Quaternion.Angle(rotation,rb.rotation)>.05f)
                    throw new InvalidOperationException("Lifecycle reset moved the held NPC.");
                Debug.Log("[ProceduralWorld] V9.2e4f COMPLETED PLAN INVALIDATION PASS: pool reset revoked retrieval.");
            }
            return "[ProceduralWorld] V9.2e4f NPC GUARDED TURNAROUND PLANNING PILOT PASS: "+source.path+
                "; "+surfaces.Count+" surfaces, stable guarded plan matches reference; surface, ownership, road, explicit revision and completed pool-reset invalidation passed; "+
                "no maneuver or route commit, no NPC pose mutation; consecutive Edit Mode slices only, no runtime scheduling or moving traffic certification.";
        }

        // Compare the new pose-level candidate filter to the previous
        // per-point bounds broadphase, not to the slower exhaustive path.
        private static string VerifyTurnaroundPoseBounds(Scene source,PhysicsScene physics,NpcCarAgent agent,Rigidbody rb,
            BoxCollider body,WheelCollider[] wheels,SplineRoad road,bool forward,List<MeshCollider> asphalt,
            Vector3 start,Vector3 heading,NpcTurnaroundClearance optimized,float maxSteer,float remaining)
        {
            var reference=new NpcTurnaroundClearance(physics,rb,body,wheels,asphalt,start,heading,true,false);
            var heldRotation=rb.rotation;var heldV=rb.linearVelocity;var heldAV=rb.angularVelocity;
            var verdicts=new List<int>();
            long rr=reference.AsphaltRaycastCalls,rs=reference.AsphaltHeightSamples,rt=reference.AsphaltBoundsTests;
            long or=optimized.AsphaltRaycastCalls,os=optimized.AsphaltHeightSamples,ot=optimized.AsphaltBoundsTests;
            // Warm the two identical current-pose paths outside timing.
            var right=Vector3.Cross(Vector3.up,heading);
            var initialRear=start+right*optimized.RearX+heading*optimized.RearZ;
            if(reference.CheckPose(initialRear,0f)!=0||optimized.CheckPose(initialRear,0f)!=0)
                throw new InvalidOperationException("Held initial footprint not clear.");
            rr=reference.AsphaltRaycastCalls;rs=reference.AsphaltHeightSamples;rt=reference.AsphaltBoundsTests;
            or=optimized.AsphaltRaycastCalls;os=optimized.AsphaltHeightSamples;ot=optimized.AsphaltBoundsTests;
            var clock=System.Diagnostics.Stopwatch.StartNew();
            var baseline=NpcTurnaroundGeometry.Search(road,forward,start,heading,reference.Wheelbase,reference.RearX,
                reference.RearZ,maxSteer,remaining,(rear,yaw)=>{int v=reference.CheckPose(rear,yaw);verdicts.Add(v);return v;});
            double referenceMs=clock.Elapsed.TotalMilliseconds;
            int index=0;
            clock.Restart();
            var measured=NpcTurnaroundGeometry.Search(road,forward,start,heading,optimized.Wheelbase,optimized.RearX,
                optimized.RearZ,maxSteer,remaining,(rear,yaw)=>
                {
                    int v=optimized.CheckPose(rear,yaw);
                    if(index>=verdicts.Count||v!=verdicts[index++])
                        throw new InvalidOperationException("Pose broadphase verdict mismatch at "+index);
                    return v;
                });
            double optimizedMs=clock.Elapsed.TotalMilliseconds;
            long refTests=reference.AsphaltBoundsTests-rt,optTests=optimized.AsphaltBoundsTests-ot;
            long refRays=reference.AsphaltRaycastCalls-rr,optRays=optimized.AsphaltRaycastCalls-or;
            long refSamples=reference.AsphaltHeightSamples-rs,optSamples=optimized.AsphaltHeightSamples-os;
            if(index!=verdicts.Count||baseline.Total!=1782||baseline.Passed!=7||baseline.GoalRejected!=1661||
                baseline.AsphaltRejected!=114||baseline.OverlapRejected!=0||baseline.Steer!=35f||baseline.Side!=-1||
                baseline.Angles==null||!baseline.Angles.SequenceEqual(new[]{50f,30f,100f})||
                measured.Total!=baseline.Total||measured.Passed!=baseline.Passed||
                measured.GoalRejected!=baseline.GoalRejected||measured.AsphaltRejected!=baseline.AsphaltRejected||
                measured.OverlapRejected!=baseline.OverlapRejected||measured.Steer!=baseline.Steer||measured.Side!=baseline.Side||
                measured.Angles==null||!measured.Angles.SequenceEqual(baseline.Angles)||
                Mathf.Abs(measured.Length-baseline.Length)>.0001f||Mathf.Abs(measured.GoalError-baseline.GoalError)>.0001f||
                Mathf.Abs(measured.HeadingError-baseline.HeadingError)>.0001f||
                refRays!=optRays||refSamples!=optSamples||optTests>=refTests||refTests<=0)
                throw new InvalidOperationException("Full search parity or broadphase work reduction failed.");
            Debug.Log("[ProceduralWorld] V9.2e4k1 FULL SEARCH PARITY PASS: "+index+" identical pose verdicts, "+
                refSamples+" height samples, "+refRays+" exact native rays unchanged, bounds tests "+
                refTests+" -> "+optTests+"; synchronous search "+referenceMs.ToString("F3")+" -> "+
                optimizedMs.ToString("F3")+" ms (single measurement).");
            var poses=new List<Vector3>();var yaws=new List<float>();
            Vector3 rearAt=initialRear;float yawAt=0f;
            float k=Mathf.Tan(measured.Steer*Mathf.Deg2Rad)/optimized.Wheelbase;
            for(int i=0;i<3;i++)
            {
                float sign=i==1?-1f:1f,dist=measured.Angles[i]*Mathf.Deg2Rad/k*sign;
                int intervals=Mathf.Max(1,Mathf.CeilToInt(Mathf.Abs(dist)/.20f));
                for(int j=0;j<=intervals;j++)
                {
                    NpcTurnaroundGeometry.AdvanceRearAxle(heading,right,rearAt,yawAt,dist*j/intervals,k*measured.Side*sign,
                        out Vector3 sample,out float yaw);
                    poses.Add(sample);yaws.Add(yaw);
                }
                NpcTurnaroundGeometry.AdvanceRearAxle(heading,right,rearAt,yawAt,dist,k*measured.Side*sign,
                    out Vector3 next,out float nextYaw);
                rearAt=next;yawAt=nextYaw;
            }
            int Probe(NpcTurnaroundClearance c,out int samples)
            {
                samples=0;
                for(int i=0;i<poses.Count;i++)
                {
                    samples++;
                    int verdict=c.CheckPose(poses[i],yaws[i]);
                    if(verdict!=0)return verdict;
                }
                return 0;
            }
            double Compare(string label,int expected,out int samples)
            {
                const int repeats=9;
                var beforeTimes=new double[repeats];var afterTimes=new double[repeats];
                samples=0;
                for(int i=0;i<repeats;i++)
                {
                    int a,b,sa,sb;
                    if(i%2==0)
                    {
                        clock.Restart();a=Probe(reference,out sa);beforeTimes[i]=clock.Elapsed.TotalMilliseconds;
                        clock.Restart();b=Probe(optimized,out sb);afterTimes[i]=clock.Elapsed.TotalMilliseconds;
                    }
                    else
                    {
                        clock.Restart();b=Probe(optimized,out sb);afterTimes[i]=clock.Elapsed.TotalMilliseconds;
                        clock.Restart();a=Probe(reference,out sa);beforeTimes[i]=clock.Elapsed.TotalMilliseconds;
                    }
                    if(a!=expected||b!=expected||sa!=sb||(i>0&&sa!=samples))
                        throw new InvalidOperationException("Selected path "+label+" parity failed.");
                    samples=sa;
                }
                Array.Sort(beforeTimes);Array.Sort(afterTimes);
                double median=afterTimes[repeats/2];
                Debug.Log("[ProceduralWorld] V9.2e4k1 "+label+" PARITY PASS: "+samples+" samples, reason "+expected+
                    ", "+repeats+" alternating paired runs; median "+beforeTimes[repeats/2].ToString("F3")+" -> "+
                    median.ToString("F3")+" ms; optimized max "+afterTimes[repeats-1].ToString("F3")+" ms; soft target 2ms.");
                return median;
            }
            double clearMs=Compare("CLEAR PATH",0,out int clearSamples);
            double blockedMs,restoredMs;
            var blocker=new GameObject("PW pose bounds late occupancy");
            SceneManager.MoveGameObjectToScene(blocker,rb.gameObject.scene);
            try
            {
                var endRoot=optimized.RootAt(rearAt,yawAt);
                if(!optimized.TryAsphaltHeight(endRoot,out float endHeight)||
                    !optimized.TryAsphaltHeight(start,out float startHeight))
                    throw new InvalidOperationException("Missing endpoint asphalt.");
                endRoot.y=endHeight+start.y-startHeight;
                var rotation=Quaternion.LookRotation(heading*Mathf.Cos(yawAt)+right*Mathf.Sin(yawAt),Vector3.up);
                blocker.transform.SetPositionAndRotation(endRoot+rotation*body.center,rotation);
                var foreign=blocker.AddComponent<Rigidbody>();foreign.isKinematic=true;foreign.useGravity=false;
                var collider=blocker.AddComponent<BoxCollider>();collider.size=Vector3.one*.5f;
                Physics.SyncTransforms();
                if(reference.CheckPose(initialRear,0f)!=0||optimized.CheckPose(initialRear,0f)!=0)
                    throw new InvalidOperationException("Late blocker touched starting footprint.");
                blockedMs=Compare("LATE OCCUPANCY",2,out int blockedSamples);
                if(blockedSamples<=1||blockedSamples>clearSamples)throw new InvalidOperationException("Unexpected late overlap sample.");
                collider.enabled=false;Physics.SyncTransforms();
                restoredMs=Compare("RESTORED PATH",0,out int restoredSamples);
                if(restoredSamples!=clearSamples)throw new InvalidOperationException("Restored sample count differs.");
                var surface=asphalt[0];
                surface.enabled=false;
                try
                {
                    if(reference.CheckPose(initialRear,0f)!=1||optimized.CheckPose(initialRear,0f)!=1)
                        throw new InvalidOperationException("Disabled asphalt did not fail closed.");
                }
                finally{surface.enabled=true;Physics.SyncTransforms();}
                if(reference.CheckPose(initialRear,0f)!=0||optimized.CheckPose(initialRear,0f)!=0)
                    throw new InvalidOperationException("Asphalt restoration failed.");
                var off=initialRear+Vector3.right*(asphalt.Max(c=>c.bounds.max.x)-initialRear.x+20f);
                if(reference.CheckPose(off,0f)!=1||optimized.CheckPose(off,0f)!=1)
                    throw new InvalidOperationException("Outside asphalt did not reject.");
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(blocker);
                Physics.SyncTransforms();
            }
            if(Vector3.Distance(start,rb.position)>.001f||Quaternion.Angle(heldRotation,rb.rotation)>.05f||
                Vector3.Distance(heldV,rb.linearVelocity)>.001f||Vector3.Distance(heldAV,rb.angularVelocity)>.001f||
                agent.CurrentRoad!=road||agent.IsDrivingForwardOnRoad!=forward||!agent.IsWaitingForTurnaround||
                agent.EditorPilotRouteCount!=2||agent.IsControlledExternally)
                throw new InvalidOperationException("Performance pilot changed held vehicle or route.");
            Debug.Log("[ProceduralWorld] V9.2e4k1 FRESH SURFACE VALIDITY PASS: disabled/restored asphalt and off-asphalt rejection.");
            return "[ProceduralWorld] V9.2e4k1 NPC TURNAROUND CLEARANCE PERFORMANCE PILOT PASS: "+source.path+
                "; identical search and selected path verdicts, native rays and height samples unchanged, bounds tests "+
                refTests+" -> "+optTests+", selected clear/blocked/restored median "+clearMs.ToString("F3")+"/"+
                blockedMs.ToString("F3")+"/"+restoredMs.ToString("F3")+" ms; structural work reduction and parity only; "+
                "no movement after hold, no frame-budget certification, no runtime activation";
        }

        private static string VerifyTurnaroundBudget(Scene source,NpcCarAgent agent,Rigidbody rb,SplineRoad road,bool forward,
            Vector3 start,Vector3 heading,float wheelbase,float rearX,float rearZ,float maxSteer,float remaining,
            NpcTurnaroundClearance clearance,NpcTurnaroundGeometry.SearchResult baseline,int baselineCalls,double syncMilliseconds,
            List<int> baselineVerdicts,long referenceRays,long referenceSamples)
        {
            const int unitBudget=32;
            const double timeBudget=2.0;
            var heldRotation=rb.rotation;var heldVelocity=rb.linearVelocity;var heldAngular=rb.angularVelocity;
            int cancelledCalls=0;
            var cancelled=NpcTurnaroundGeometry.BeginSearch(road,forward,start,heading,wheelbase,rearX,rearZ,maxSteer,remaining,
                (rear,yaw)=>{cancelledCalls++;return clearance.CheckPose(rear,yaw);});
            using(cancelled)
            {
                int cancelSlices=0;
                while(cancelledCalls==0&&!cancelled.IsComplete&&cancelSlices++<10000)
                {
                    cancelled.Advance(unitBudget,timeBudget);
                    if(cancelled.Result!=null)throw new InvalidOperationException("Partial search published a result.");
                }
                if(cancelledCalls==0||cancelled.IsComplete)
                    throw new InvalidOperationException("Cancellation probe did not reach real clearance before completion.");
            }
            long cancelledUnits=cancelled.WorkUnits;int callsBeforeCancel=cancelledCalls;
            bool advanceRejected=false;
            try{cancelled.Advance(unitBudget,timeBudget);}
            catch(InvalidOperationException){advanceRejected=true;}
            if(!cancelled.IsCancelled||cancelled.IsComplete||cancelled.Result!=null||!advanceRejected||
                cancelled.WorkUnits!=cancelledUnits||cancelledCalls!=callsBeforeCancel)
                throw new InvalidOperationException("Cancelled search published a plan or continued work.");
            Debug.Log("[ProceduralWorld] V9.2e4c SEARCH CANCELLATION PASS: "+cancelledUnits+
                " work units, "+cancelledCalls+" real clearance calls; no partial result or further work.");

            int slicedCalls=0,slices=0,maxUnits=0,overBudgetSlices=0;
            long raysBefore=clearance.AsphaltRaycastCalls,samplesBefore=clearance.AsphaltHeightSamples;
            double cumulativeMs=0,maxSliceMs=0;
            long expectedUnits=(long)baseline.Total+baselineCalls;
            using(var sliced=NpcTurnaroundGeometry.BeginSearch(road,forward,start,heading,wheelbase,rearX,rearZ,maxSteer,remaining,
                (rear,yaw)=>
                {
                    int verdict=clearance.CheckPose(rear,yaw);
                    if(slicedCalls>=baselineVerdicts.Count||verdict!=baselineVerdicts[slicedCalls])
                        throw new InvalidOperationException("Optimized clearance verdict differs at sample "+slicedCalls+".");
                    slicedCalls++;return verdict;
                }))
            {
                while(!sliced.IsComplete)
                {
                    if(++slices>100000)throw new InvalidOperationException("Budget search slice limit exceeded.");
                    long before=sliced.WorkUnits;
                    int units=sliced.Advance(unitBudget,timeBudget);
                    if(units<0||units>unitBudget||sliced.WorkUnits-before!=units||
                        (!sliced.IsComplete&&(units==0||sliced.Result!=null)))
                        throw new InvalidOperationException("Search work budget or result publication invariant failed.");
                    maxUnits=Mathf.Max(maxUnits,units);
                    double sliceMs=sliced.LastSliceMilliseconds;
                    cumulativeMs+=sliceMs;maxSliceMs=Math.Max(maxSliceMs,sliceMs);
                    if(sliceMs>timeBudget)overBudgetSlices++;
                    if(slices%25==0&&EditorUtility.DisplayCancelableProgressBar("V9.2e4c cooperative geometry",
                        "Work "+sliced.WorkUnits+"/"+expectedUnits,Mathf.Clamp01(sliced.WorkUnits/(float)expectedUnits)))
                        throw new OperationCanceledException();
                }
                var measured=sliced.Result;
                if(slices<2||sliced.WorkUnits!=expectedUnits||slicedCalls!=baselineCalls||
                    measured.Total!=baseline.Total||measured.GoalRejected!=baseline.GoalRejected||
                    measured.AsphaltRejected!=baseline.AsphaltRejected||measured.OverlapRejected!=baseline.OverlapRejected||
                    measured.Passed!=baseline.Passed||measured.Steer!=baseline.Steer||measured.Side!=baseline.Side||
                    measured.Angles==null||!measured.Angles.SequenceEqual(baseline.Angles)||
                    Mathf.Abs(measured.Length-baseline.Length)>.0001f||
                    Mathf.Abs(measured.GoalError-baseline.GoalError)>.0001f||
                    Mathf.Abs(measured.HeadingError-baseline.HeadingError)>.0001f)
                    throw new InvalidOperationException("Sliced search differs from synchronous baseline.");
                if(Vector3.Distance(start,rb.position)>.001f||Quaternion.Angle(heldRotation,rb.rotation)>.05f||
                    Vector3.Distance(heldVelocity,rb.linearVelocity)>.001f||Vector3.Distance(heldAngular,rb.angularVelocity)>.001f||
                    agent.CurrentRoad!=road||agent.IsDrivingForwardOnRoad!=forward||
                    !agent.IsWaitingForTurnaround||agent.EditorPilotRouteCount!=2||agent.IsControlledExternally)
                    throw new InvalidOperationException("Sliced search altered settled vehicle or route.");
                long optimizedRays=clearance.AsphaltRaycastCalls-raysBefore;
                long optimizedSamples=clearance.AsphaltHeightSamples-samplesBefore;
                if(referenceRays<=0||optimizedRays<=0||optimizedRays>=referenceRays||
                    optimizedSamples!=referenceSamples||baselineVerdicts.Count!=slicedCalls)
                    throw new InvalidOperationException("Asphalt broadphase did not reduce native rays with identical sample accounting.");
                Debug.Log("[ProceduralWorld] V9.2e4d ASPHALT BROADPHASE PARITY PASS: "+slicedCalls+
                    " identical pose verdicts, "+optimizedSamples+" height samples, native raycasts "+
                    referenceRays+" -> "+optimizedRays+"; reduction "+
                    (100.0*(1.0-(double)optimizedRays/referenceRays)).ToString("F2")+" percent.");
                return "[ProceduralWorld] V9.2e4d NPC TURNAROUND PERFORMANCE PILOT PASS: "+source.path+
                    "; "+measured.Total+" candidates/"+measured.Passed+" accepted, "+slicedCalls+" clearance calls, "+
                    sliced.WorkUnits+" work units, "+slices+" slices, max "+maxUnits+"/"+unitBudget+
                    " work units per slice; exhaustive reference synchronous "+syncMilliseconds.ToString("F3")+" ms, optimized sliced cumulative "+
                    cumulativeMs.ToString("F3")+" ms, max slice "+maxSliceMs.ToString("F3")+
                    " ms, "+overBudgetSlices+" slices above "+timeBudget.ToString("F1")+
                    " ms soft target; identical selected geometry, cancellation passed, no partial result or vehicle/route mutation; "+
                    "Edit Mode consecutive slices, not frame scheduling or runtime performance certification.";
            }
        }

        // Geometry only: do not move the settled Rigidbody, alter its route,
        // issue wheel inputs or interpret a sampled path as physical proof.
        private static string AuditTerminalTurnaroundGeometry(Scene source,PhysicsScene physics,NpcCarAgent agent,
            Rigidbody rb,BoxCollider body,WheelCollider[] wheels,SplineRoad road,bool forward,
            List<MeshCollider> asphalt,float remaining,bool executePhysical,float dt,Action<bool> tick,
            bool executeAgent=false,SplineRoad continuation=null,bool traverseReturnJunction=false,bool testClearance=false,bool testBudget=false,
            bool testBraking=false,bool testReverseBraking=false,bool testResume=false,bool testPoseBounds=false)
        {
            const float goalError=.60f, goalHeading=10f;
            var settings=new SerializedObject(agent);
            float maxSteer=ReadFloat(settings,"maxSteerAngle");
            if(!TrafficFinite(maxSteer)||maxSteer<10f||maxSteer>55f||wheels.Length!=4||
                body.transform!=agent.transform||rb.linearVelocity.magnitude>=.15f)
                throw new InvalidOperationException("Unsupported terminal geometry or vehicle steering configuration.");
            var start=rb.position;
            var heading=Vector3.ProjectOnPlane(rb.rotation*Vector3.forward,Vector3.up).normalized;
            var right=Vector3.Cross(Vector3.up,heading);
            var clearance=new NpcTurnaroundClearance(physics,rb,body,wheels,asphalt,start,heading);
            float rearX=clearance.RearX,rearZ=clearance.RearZ,wheelbase=clearance.Wheelbase;
            if(testPoseBounds)
                return VerifyTurnaroundPoseBounds(source,physics,agent,rb,body,wheels,road,forward,asphalt,
                    start,heading,clearance,maxSteer,remaining);
            float radius=wheelbase/Mathf.Tan(maxSteer*Mathf.Deg2Rad);
            if(!TrafficFinite(radius)||radius<=0f)throw new InvalidOperationException("Invalid bicycle radius.");
            float length=road.GetTotalLength();
            // Widths are contiguous sampled asphalt around road center, not
            // a claim that every point or an entire maneuver fits.
            var widths=new List<string>();
            for(int k=0;k<=6;k++)
            {
                float rem=k*2f;
                if(rem>length)break;
                float t=road.DistanceToT(forward?length-rem:rem);
                Vector3 center=road.GetPoint(t),side=Vector3.ProjectOnPlane(road.GetRight(t),Vector3.up).normalized;
                float left=0f,r=0f;
                if(AsphaltHeight(asphalt,center,out _))
                {
                    for(int j=1;j<=48&&AsphaltHeight(asphalt,center-side*(j*.25f),out _);j++)left=j*.25f;
                    for(int j=1;j<=48&&AsphaltHeight(asphalt,center+side*(j*.25f),out _);j++)r=j*.25f;
                }
                widths.Add(rem.ToString("F0")+"m:"+left.ToString("F2")+"/"+r.ToString("F2"));
            }
            Debug.Log("[ProceduralWorld] V9.2e2a TERMINAL GEOMETRY READY: "+road.name+
                "; remaining "+remaining.ToString("F3")+" m; wheelbase "+wheelbase.ToString("F3")+
                " m, max steer "+maxSteer.ToString("F1")+" deg, ideal rear-axle min radius "+radius.ToString("F3")+
                " m, footprint "+clearance.FootprintWidth.ToString("F3")+" x "+clearance.FootprintLength.ToString("F3")+
                " m; asphalt cross-sections remaining:left/right m ["+string.Join("; ",widths)+
                "] (.25m increments, each side capped at12m); root "+start.ToString("F3")+
                ", heading "+heading.ToString("F3")+".");

            Vector3 initialRear=start+right*rearX+heading*rearZ;
            // Kinematic constant curvature about rear axle, using signed
            // distance (reverse is negative), positive yaw toward right.
            void Pose(Vector3 rear,float yaw,float signedDistance,float curvature,out Vector3 nextRear,out float nextYaw)
            {
                NpcTurnaroundGeometry.AdvanceRearAxle(heading,right,rear,yaw,signedDistance,curvature,out nextRear,out nextYaw);
            }
            int clearanceCalls=0;
            var referenceClearance=testBudget?new NpcTurnaroundClearance(physics,rb,body,wheels,asphalt,start,heading,false):clearance;
            var referenceVerdicts=testBudget?new List<int>():null;
            long referenceRaysBefore=referenceClearance.AsphaltRaycastCalls,referenceSamplesBefore=referenceClearance.AsphaltHeightSamples;
            int CheckPose(Vector3 rear,float yaw)
            {
                clearanceCalls++;
                int verdict=referenceClearance.CheckPose(rear,yaw);
                referenceVerdicts?.Add(verdict);
                return verdict;
            }
            var baselineClock=System.Diagnostics.Stopwatch.StartNew();
            var search=NpcTurnaroundGeometry.Search(road,forward,start,heading,wheelbase,rearX,rearZ,maxSteer,remaining,
                CheckPose,(totalSoFar,accepted)=>
                {
                    if(!testBudget&&EditorUtility.DisplayCancelableProgressBar("V9.2e4a shared terminal geometry",
                        "Candidates "+totalSoFar+", accepted "+accepted,Mathf.Clamp01(totalSoFar/5000f)))
                        throw new OperationCanceledException();
                });
            baselineClock.Stop();
            int baselineClearanceCalls=clearanceCalls;
            int total=search.Total,goalRejected=search.GoalRejected,asphaltRejected=search.AsphaltRejected,
                overlapRejected=search.OverlapRejected,passed=search.Passed;
            float best=search.Length,bestGoal=search.GoalError,bestHeading=search.HeadingError,bestSteer=search.Steer;
            int bestSide=search.Side;
            float[] bestAngles=search.Angles;
            string bestDescription=search.Description;
            Debug.Log("[ProceduralWorld] V9.2e4a SHARED TURNAROUND SEARCH COMPLETE: "+total+
                " candidates, "+passed+" accepted; runtime-capable search and shared scene clearance; no runtime activation.");
            if(Vector3.Distance(start,rb.position)>.001f||!agent.IsWaitingForTurnaround||
                agent.CurrentRoad!=road||agent.IsDrivingForwardOnRoad!=forward)
                throw new InvalidOperationException("Geometry audit changed settled NPC state.");
            string geometryResult="[ProceduralWorld] V9.2e2a TURNAROUND GEOMETRY AUDIT COMPLETE: "+source.path+
                "; "+road.name+"; candidates "+total+", endpoint rejected "+goalRejected+
                ", asphalt/height rejected "+asphaltRejected+", static overlap rejected "+overlapRejected+
                ", sampled geometry candidates "+passed+"; "+(passed==0?
                    "NO CANDIDATE in bounded forward/three-point family; terminal hold retained.":
                    "CANDIDATE FOUND: "+bestDescription+", total length "+best.ToString("F3")+
                    " m, lane error "+bestGoal.ToString("F3")+" m, heading error "+bestHeading.ToString("F2")+" deg.")+
                " Geometry only; no wheel-driven turnaround, no runtime enablement, no scene mutation.";
            if(testBudget)
            {
                if(executePhysical||testClearance||search.Angles==null||search.Passed<=0)
                    throw new InvalidOperationException("Expected valid stationary budget baseline.");
                Debug.Log(geometryResult);
                return VerifyTurnaroundBudget(source,agent,rb,road,forward,start,heading,wheelbase,rearX,rearZ,maxSteer,remaining,
                    clearance,search,baselineClearanceCalls,baselineClock.Elapsed.TotalMilliseconds,referenceVerdicts,
                    referenceClearance.AsphaltRaycastCalls-referenceRaysBefore,referenceClearance.AsphaltHeightSamples-referenceSamplesBefore);
            }
            if(testClearance)
            {
                if(executePhysical||bestAngles==null||passed<=0||CheckPose(initialRear,0f)!=0)
                    throw new InvalidOperationException("Clearance pilot requires a valid baseline candidate and initial pose.");
                Debug.Log(geometryResult);
                var settledRotation=rb.rotation;var settledVelocity=rb.linearVelocity;var settledAngular=rb.angularVelocity;
                var endRear=initialRear;float endYaw=0f;
                float endpointCurvature=Mathf.Tan(bestSteer*Mathf.Deg2Rad)/wheelbase;
                for(int i=0;i<3;i++)
                {
                    float sign=i==1?-1f:1f;
                    Pose(endRear,endYaw,bestAngles[i]*Mathf.Deg2Rad/endpointCurvature*sign,
                        endpointCurvature*bestSide*sign,out Vector3 nr,out float ny);
                    endRear=nr;endYaw=ny;
                }
                if(CheckPose(endRear,endYaw)!=0)throw new InvalidOperationException("Selected candidate endpoint not clear.");
                var endRoot=clearance.RootAt(endRear,endYaw);
                if(!clearance.TryAsphaltHeight(endRoot,out float endSurface)||
                    !clearance.TryAsphaltHeight(start,out float startSurface))
                    throw new InvalidOperationException("Missing endpoint or initial asphalt.");
                endRoot.y=endSurface+start.y-startSurface;
                var endRotation=Quaternion.LookRotation(heading*Mathf.Cos(endYaw)+right*Mathf.Sin(endYaw),Vector3.up);
                float offX=asphalt.Max(c=>c.bounds.max.x)+20f;
                if(CheckPose(new Vector3(offX,start.y,start.z),0f)!=1)
                    throw new InvalidOperationException("Outside asphalt sample was not rejected.");
                Debug.Log("[ProceduralWorld] V9.2e4b CLEARANCE BASELINE READY: "+total+
                    " candidates, "+passed+" accepted; initial/selected end clear; off-asphalt rejected.");
                GameObject blocker=null;
                NpcTurnaroundGeometry.SearchResult blocked=null;
                try
                {
                    blocker=new GameObject("PW temporary turnaround blocker");
                    SceneManager.MoveGameObjectToScene(blocker,rb.gameObject.scene);
                    blocker.transform.SetPositionAndRotation(endRoot+endRotation*body.center,endRotation);
                    var obstacle=blocker.AddComponent<BoxCollider>();obstacle.size=Vector3.one*.5f;
                    Physics.SyncTransforms();
                    if(CheckPose(initialRear,0f)!=0||CheckPose(endRear,endYaw)!=2)
                        throw new InvalidOperationException("Static blocker failed to reject endpoint independently of initial pose.");
                    Debug.Log("[ProceduralWorld] V9.2e4b STATIC BLOCKER REJECTED: selected endpoint; start clear.");
                    var obstacleRb=blocker.AddComponent<Rigidbody>();obstacleRb.isKinematic=true;obstacleRb.useGravity=false;
                    Physics.SyncTransforms();
                    if(CheckPose(initialRear,0f)!=0||CheckPose(endRear,endYaw)!=2)
                        throw new InvalidOperationException("Foreign Rigidbody blocker failed to reject endpoint.");
                    blocked=NpcTurnaroundGeometry.Search(road,forward,start,heading,wheelbase,rearX,rearZ,maxSteer,remaining,CheckPose,
                        (n,p)=>{if(EditorUtility.DisplayCancelableProgressBar("V9.2e4b blocked search",
                            "Candidates "+n+", accepted "+p,n/(float)total))throw new OperationCanceledException();});
                    if(blocked.Total!=total||blocked.GoalRejected!=goalRejected||blocked.OverlapRejected<=overlapRejected||
                        blocked.Passed>=passed)
                        throw new InvalidOperationException("Blocked search did not reject previously clear candidates.");
                    Debug.Log("[ProceduralWorld] V9.2e4b FOREIGN RIGIDBODY BLOCKER REJECTED: "+blocked.OverlapRejected+
                        " overlap rejects, "+blocked.Passed+" accepted; no movement performed.");
                }
                finally
                {
                    if(blocker!=null)UnityEngine.Object.DestroyImmediate(blocker);
                    Physics.SyncTransforms();
                }
                var restored=NpcTurnaroundGeometry.Search(road,forward,start,heading,wheelbase,rearX,rearZ,maxSteer,remaining,CheckPose,
                    (n,p)=>{if(EditorUtility.DisplayCancelableProgressBar("V9.2e4b restored search",
                        "Candidates "+n+", accepted "+p,n/(float)total))throw new OperationCanceledException();});
                if(restored.Total!=total||restored.GoalRejected!=goalRejected||restored.AsphaltRejected!=asphaltRejected||
                    restored.OverlapRejected!=overlapRejected||restored.Passed!=passed||restored.Steer!=bestSteer||
                    restored.Side!=bestSide||restored.Angles==null||!restored.Angles.SequenceEqual(bestAngles)||
                    Mathf.Abs(restored.Length-best)>.0001f||Mathf.Abs(restored.GoalError-bestGoal)>.0001f||
                    Mathf.Abs(restored.HeadingError-bestHeading)>.0001f||CheckPose(endRear,endYaw)!=0||
                    Vector3.Distance(rb.position,start)>.001f||Quaternion.Angle(rb.rotation,settledRotation)>.05f||
                    Vector3.Distance(rb.linearVelocity,settledVelocity)>.001f||
                    Vector3.Distance(rb.angularVelocity,settledAngular)>.001f||
                    !agent.IsWaitingForTurnaround||agent.CurrentRoad!=road||agent.IsDrivingForwardOnRoad!=forward||
                    agent.EditorPilotRouteCount!=2||agent.IsControlledExternally)
                    throw new InvalidOperationException("Clearance restoration or held agent invariants failed.");
                return "[ProceduralWorld] V9.2e4b NPC TURNAROUND CLEARANCE PILOT PASS: "+source.path+
                    "; baseline "+total+" candidates/"+passed+" accepted, off-asphalt rejected, static and foreign Rigidbody endpoint blocked; "+
                    "blocked search "+blocked.OverlapRejected+" overlap rejects/"+blocked.Passed+" accepted, restored "+restored.Passed+
                    " accepted with identical selected geometry; no movement, route/ownership or velocity change; "+
                    "sampled scene clearance only, explicit asphalt whitelist, no runtime activation or moving traffic certification.";
            }
            if(!executePhysical)return geometryResult;
            Debug.Log(geometryResult);
            if(bestAngles==null)throw new InvalidOperationException("No checked turnaround candidate at actual settled pose; no maneuver attempted.");
            if(executeAgent)
            {
                // Geometry approval only: the agent owns all maneuver commands
                // and the verified route commit inside its isolated FixedUpdate.
                agent.PrepareEditorPilotTurnaround(bestSteer,bestSide,bestAngles,wheelbase,rearX,rearZ,remaining,CheckPose,continuation,testBraking);
                if(testBraking)
                    return VerifyNativeTurnaroundBraking(source,agent,rb,body,wheels,road,forward,clearance,
                        heading,bestSteer*bestSide,dt,tick,ReadFloat(settings,"braking"),testReverseBraking,testResume,bestAngles);
                Debug.Log("[ProceduralWorld] V9.2e2c AGENT TURNAROUND READY: "+road.name+
                    "; "+bestDescription+"; return continuation "+continuation.name+", route occurrences "+agent.EditorPilotRouteCount+
                    "; checked editor-only plan; native NPC FixedUpdate owns maneuver and route commit.");
                int turnSteps=0;
                for(int i=0;i<Mathf.CeilToInt(140f/dt);i++)
                {
                    var pose=rb.position;var rotation=rb.rotation;
                    agent.StepEditorPilot();
                    if(Vector3.Distance(pose,rb.position)>.001f||Quaternion.Angle(rotation,rb.rotation)>.05f)
                        throw new InvalidOperationException("Agent turnaround changed pose outside physics.");
                    if(agent.EditorPilotTurnaroundCompleted)break;
                    if(agent.CurrentRoad!=road||agent.IsDrivingForwardOnRoad!=forward||agent.EditorPilotRouteCount!=3)
                        throw new InvalidOperationException("Agent consumed turnaround leg before physical completion.");
                    tick(true);turnSteps++;
                }
                if(!agent.EditorPilotTurnaroundCompleted||agent.CurrentRoad!=road||
                    agent.IsDrivingForwardOnRoad==forward||agent.EditorPilotRouteCount!=2||agent.IsWaitingForTurnaround||
                    rb.linearVelocity.magnitude>=.05f||rb.angularVelocity.magnitude>=.05f)
                    throw new InvalidOperationException("Agent did not commit verified return direction and consume exactly one occurrence.");
                Debug.Log("[ProceduralWorld] V9.2e2c AGENT TURNAROUND COMMITTED: "+agent.EditorPilotTurnaroundSummary+
                    "; route occurrences 3 -> 2, current road retained, direction reversed after native stop.");
                float returnStart=road.TToDistance(road.GetClosestT(rb.position));
                float available=forward?returnStart:road.GetTotalLength()-returnStart;
                if(available<8f)throw new InvalidOperationException("Insufficient return road for bounded 5m autonomous departure.");
                float returnProgress=0f,returnPeak=0f;
                int resumeSteps=0;
                bool resumed=false;
                for(int i=0;i<Mathf.CeilToInt(25f/dt);i++)
                {
                    var pose=rb.position;var rotation=rb.rotation;
                    agent.StepEditorPilot();
                    if(Vector3.Distance(pose,rb.position)>.001f||Quaternion.Angle(rotation,rb.rotation)>.05f)
                        throw new InvalidOperationException("Return drive changed pose outside physics.");
                    if(agent.CurrentRoad!=road||agent.IsDrivingForwardOnRoad==forward||
                        agent.EditorPilotRouteCount!=2||agent.IsWaitingForTurnaround)
                        throw new InvalidOperationException("Return drive left bounded same-road corridor or lost route suffix.");
                    tick(true);resumeSteps++;
                    float station=road.TToDistance(road.GetClosestT(rb.position));
                    returnProgress=forward?returnStart-station:station-returnStart;
                    float t=road.GetClosestT(rb.position);
                    float laneError=Vector2.Distance(XZ(rb.position),XZ(road.GetLanePosition(t,!forward)));
                    float headingError=Vector2.Angle(XZ(rb.rotation*Vector3.forward),XZ(road.GetTangent(t)*(forward?-1f:1f)));
                    returnPeak=Mathf.Max(returnPeak,rb.linearVelocity.magnitude*3.6f);
                    if(returnProgress<-.25f||laneError>1f||headingError>20f)
                        throw new InvalidOperationException("Return lane tracking rejected: progress "+returnProgress.ToString("F3")+
                            ", lane "+laneError.ToString("F3")+", heading "+headingError.ToString("F2"));
                    if(returnProgress>=5f){resumed=true;break;}
                }
                if(!resumed)throw new InvalidOperationException("Normal NPC FixedUpdate did not resume 5m on return lane.");
                if(traverseReturnJunction)
                {
                    // Continue the proven 5m return without stopping or resetting.
                    var returnNode=forward?road.startIntersection:road.endIntersection;
                    var abandonedNode=forward?road.endIntersection:road.startIntersection;
                    bool nextForward=continuation.startIntersection==returnNode;
                    float nextLength=continuation.GetTotalLength();
                    if(returnNode==null||abandonedNode==null||returnNode==abandonedNode||
                        nextForward==(continuation.endIntersection==returnNode)||nextLength<12f||
                        abandonedNode.HasEditorPilotEntry(agent))
                        throw new InvalidOperationException("Unsupported directed return junction or insufficient 12m suffix.");
                    float releaseDistance=Mathf.Min(8f,nextLength*.5f);
                    float OutgoingProgress()
                    {
                        if(agent.CurrentRoad!=continuation)return 0f;
                        float s=continuation.TToDistance(continuation.GetClosestT(rb.position));
                        return nextForward?s:nextLength-s;
                    }
                    Debug.Log("[ProceduralWorld] V9.2e2d RETURN JUNCTION READY: "+road.name+" -> "+returnNode.name+
                        " -> "+continuation.name+"; 5m native return verified, outgoing length "+nextLength.ToString("F3")+
                        " m, reservation release threshold "+releaseDistance.ToString("F3")+" m.");
                    bool acquired=returnNode.HasEditorPilotEntry(agent),released=false,arrived=false;
                    int junctionSteps=0,transitions=0;
                    float progress=0f,releaseProgress=-1f,junctionPeak=0f;
                    if(acquired)Debug.Log("[ProceduralWorld] V9.2e2d RETURN JUNCTION RESERVED: "+returnNode.name+" (during 5m return)");
                    for(int i=0;i<Mathf.CeilToInt(55f/dt);i++)
                    {
                        var before=agent.CurrentRoad;
                        bool ownedBefore=returnNode.HasEditorPilotEntry(agent);
                        float beforeProgress=OutgoingProgress();
                        var pose=rb.position;var rotation=rb.rotation;
                        agent.StepEditorPilot();
                        if(Vector3.Distance(pose,rb.position)>.001f||Quaternion.Angle(rotation,rb.rotation)>.05f)
                            throw new InvalidOperationException("Return junction tick changed pose outside physics.");
                        bool ownedAfter=returnNode.HasEditorPilotEntry(agent);
                        if(abandonedNode.HasEditorPilotEntry(agent))
                            throw new InvalidOperationException("Return drive acquired abandoned terminal reservation.");
                        if(ownedAfter&&!acquired)
                        {
                            acquired=true;
                            Debug.Log("[ProceduralWorld] V9.2e2d RETURN JUNCTION RESERVED: "+returnNode.name);
                        }
                        if(agent.CurrentRoad!=before)
                        {
                            transitions++;
                            if(before!=road||agent.CurrentRoad!=continuation||transitions!=1||
                                !ownedAfter||!acquired||agent.EditorPilotRouteCount!=1)
                                throw new InvalidOperationException("Return junction handover lacked reservation or exact suffix consumption.");
                            Debug.Log("[ProceduralWorld] V9.2e2d RETURN JUNCTION HANDOVER: "+continuation.name+
                                "; route occurrences 2 -> 1, reservation retained.");
                        }
                        if(agent.CurrentRoad==road)
                        {
                            if(agent.IsDrivingForwardOnRoad==forward||agent.EditorPilotRouteCount!=2||
                                agent.IsWaitingForTurnaround||transitions!=0)
                                throw new InvalidOperationException("Return approach lost directed route.");
                        }
                        else if(agent.CurrentRoad!=continuation||agent.IsDrivingForwardOnRoad!=nextForward||
                            agent.EditorPilotRouteCount!=1||transitions!=1)
                            throw new InvalidOperationException("Return junction left directed suffix.");
                        if(ownedBefore&&!ownedAfter)
                        {
                            if(released||before!=continuation||beforeProgress<releaseDistance-.001f)
                                throw new InvalidOperationException("Return junction reservation released before physical clearance.");
                            released=true;releaseProgress=beforeProgress;
                            Debug.Log("[ProceduralWorld] V9.2e2d RETURN JUNCTION RELEASED: "+returnNode.name+
                                "; physical outgoing progress "+releaseProgress.ToString("F3")+" m.");
                        }
                        if(transitions==1&&(!released&&!ownedAfter||released&&ownedAfter))
                            throw new InvalidOperationException("Unexpected return junction reservation state after handover.");
                        tick(true);junctionSteps++;
                        progress=OutgoingProgress();
                        junctionPeak=Mathf.Max(junctionPeak,rb.linearVelocity.magnitude*3.6f);
                        if(transitions==1&&released&&progress>=12f){arrived=true;break;}
                    }
                    if(!arrived||!acquired||!released||transitions!=1||returnNode.HasEditorPilotEntry(agent))
                        throw new InvalidOperationException("Return junction did not reach 12m with verified reservation lifecycle: "+
                            "steps "+junctionSteps+", transitions "+transitions+", acquired "+acquired+", released "+released+
                            ", outgoing progress "+progress.ToString("F3")+" m; "+agent.EditorPilotObstacleSummary);
                    agent.SetDriveInputs(0f,ReadFloat(settings,"braking"),0f);
                    int stopped=0;
                    for(int i=0;i<Mathf.CeilToInt(5f/dt);i++)
                    {
                        tick(true);
                        stopped=rb.linearVelocity.magnitude<.15f&&rb.angularVelocity.magnitude<.1f?stopped+1:0;
                        if(stopped*dt>=.5f)break;
                    }
                    if(stopped*dt<.5f||agent.CurrentRoad!=continuation||
                        agent.IsDrivingForwardOnRoad!=nextForward||agent.EditorPilotRouteCount!=1||
                        returnNode.HasEditorPilotEntry(agent)||abandonedNode.HasEditorPilotEntry(agent)||
                        OutgoingProgress()<12f)
                        throw new InvalidOperationException("Return junction final native test stop or route/reservation state rejected.");
                    return "[ProceduralWorld] V9.2e2d NPC TURNAROUND JUNCTION PILOT PASS: "+source.path+
                        "; "+agent.EditorPilotTurnaroundSummary+", "+turnSteps+" maneuver physics steps, return "+
                        returnProgress.ToString("F3")+" m, "+resumeSteps+" autonomous return steps, "+junctionSteps+
                        " additional junction steps, peak "+junctionPeak.ToString("F2")+" km/h, one directed transition "+
                        road.name+" -> "+continuation.name+", route occurrences 3 -> 2 -> 1, release at "+
                        releaseProgress.ToString("F3")+" m (threshold "+releaseDistance.ToString("F3")+
                        " m), outgoing progress "+progress.ToString("F3")+" m, final stopped progress "+
                        OutgoingProgress().ToString("F3")+" m, native test stop "+stopped+
                        " samples; editor-checked plan, no runtime enablement or traffic contention certification";
                }
                // Final hold is a test stimulus, not an autonomous stop claim.
                agent.SetDriveInputs(0f,ReadFloat(settings,"braking"),0f);
                int stable=0;
                for(int i=0;i<Mathf.CeilToInt(5f/dt);i++)
                {
                    tick(true);
                    stable=rb.linearVelocity.magnitude<.15f&&rb.angularVelocity.magnitude<.1f?stable+1:0;
                    if(stable*dt>=.5f)break;
                }
                if(stable*dt<.5f)throw new InvalidOperationException("Return drive did not stop under native test braking.");
                return "[ProceduralWorld] V9.2e2c NPC AGENT TURNAROUND AND RESUME PILOT PASS: "+source.path+
                    "; "+agent.EditorPilotTurnaroundSummary+", "+turnSteps+" maneuver physics steps, return "+returnProgress.ToString("F3")+
                    " m, peak "+returnPeak.ToString("F2")+" km/h, "+resumeSteps+" autonomous return steps, route occurrences 3 -> 2, suffix "+
                    continuation.name+" preserved, native test stop; checked editor-only plan, no runtime enablement or next-junction traversal certification";
            }

            // Controlled isolated wheel-input proof, deliberately not an
            // autonomous runtime maneuver controller. No Rigidbody pose or
            // logical lane direction is assigned. Use the measured candidate,
            // actual yaw feedback and native motor/brake/steering only.
            float brake=ReadFloat(settings,"braking"),accel=ReadFloat(settings,"acceleration");
            if(!TrafficFinite(brake)||!TrafficFinite(accel)||brake<=0f||accel<=0f||
                !TrafficFinite(dt)||dt<=0f||tick==null)
                throw new InvalidOperationException("Invalid native wheel inputs or physics step.");
            var terminalNode=forward?road.endIntersection:road.startIntersection;
            if(terminalNode==null||terminalNode.HasEditorPilotEntry(agent))
                throw new InvalidOperationException("Unexpected terminal reservation before physical maneuver.");
            const float maximumSpeed=.60f, maximumAllowedSpeed=1f, yawTolerance=2f, pathTolerance=.50f;
            float yawNow=0f,previousYaw=0f,travel=0f,reverseTravel=0f,peakManeuver=0f,maxPathError=0f;
            float curvature=Mathf.Tan(bestSteer*Mathf.Deg2Rad)/wheelbase;
            Vector3 referenceRear=initialRear;
            float referenceYaw=0f,cumulativeGoal=0f;
            Vector3 priorRoot=rb.position;
            int physicalSteps=0,completed=0;
            Vector3 ActualHeading()=>Vector3.ProjectOnPlane(rb.rotation*Vector3.forward,Vector3.up).normalized;
            Vector3 ActualRear()
            {
                var h=ActualHeading();
                return rb.position+h*rearZ+Vector3.Cross(Vector3.up,h)*rearX;
            }
            void Observe(int phase,float direction,float steer)
            {
                var h=ActualHeading();
                if(h.sqrMagnitude<.99f)throw new InvalidOperationException("Invalid maneuver heading.");
                float raw=Vector3.SignedAngle(heading,h,Vector3.up);
                yawNow+=Mathf.DeltaAngle(previousYaw,raw);previousYaw=raw;
                float speed=rb.linearVelocity.magnitude;
                peakManeuver=Mathf.Max(peakManeuver,speed*3.6f);
                Vector3 movement=rb.position-priorRoot;priorRoot=rb.position;
                travel+=XZ(movement).magnitude;
                if(direction<0f)reverseTravel+=Mathf.Max(0f,-Vector3.Dot(movement,h));
                if(speed>maximumAllowedSpeed||Vector3.Dot(rb.linearVelocity,h)*direction<-.12f)
                    throw new InvalidOperationException("Maneuver speed or signed travel violated at phase "+phase);
                if(!agent.IsWaitingForTurnaround||agent.CurrentRoad!=road||
                    agent.IsDrivingForwardOnRoad!=forward||terminalNode.HasEditorPilotEntry(agent))
                    throw new InvalidOperationException("Physical pilot unexpectedly changed route direction or reservation.");
                float phaseYaw=Mathf.Clamp(bestSide*yawNow-cumulativeGoal,0f,bestAngles[phase]);
                float signedArc=phaseYaw*Mathf.Deg2Rad/curvature*direction;
                Pose(referenceRear,referenceYaw,signedArc,curvature*bestSide*direction,out Vector3 expectedRear,out _);
                float error=Vector2.Distance(XZ(ActualRear()),XZ(expectedRear));
                maxPathError=Mathf.Max(maxPathError,error);
                if(error>pathTolerance)throw new InvalidOperationException("Maneuver phase "+(phase+1)+
                    " rear-axle deviation "+error.ToString("F3")+" m at yaw "+yawNow.ToString("F2")+" deg.");
                // Check actual projected footprint and short native-braking
                // prediction at each tick, in addition to existing Tick's
                // real wheel, body, clearance, tilt and overlap guards.
                float actualYaw=yawNow*Mathf.Deg2Rad;
                Vector3 actualRear=ActualRear();
                int poseCheck=CheckPose(actualRear,actualYaw);
                if(poseCheck!=0)throw new InvalidOperationException("Maneuver phase "+(phase+1)+
                    " current padded footprint rejected "+poseCheck+", yaw "+yawNow.ToString("F2"));
                // While stopped no extrapolated motion is needed. When
                // moving use measured speed, not an assumed ideal velocity.
                if(speed>.05f)
                {
                    float horizon=.10f+speed*.25f+speed*speed/4f;
                    Pose(actualRear,actualYaw,horizon*direction,Mathf.Tan(steer*Mathf.Deg2Rad)/wheelbase,
                        out Vector3 ahead,out float aheadYaw);
                    int aheadCheck=CheckPose(ahead,aheadYaw);
                    if(aheadCheck!=0)throw new InvalidOperationException("Maneuver phase "+(phase+1)+
                        " projected braking footprint rejected "+aheadCheck+", yaw "+yawNow.ToString("F2"));
                }
            }
            Debug.Log("[ProceduralWorld] V9.2e2b PHYSICAL TURNAROUND READY: "+road.name+
                "; "+bestDescription+"; native wheel inputs; target speed 2.16 km/h, max 3.60 km/h; no runtime enablement.");
            try
            {
                for(int phase=0;phase<3;phase++)
                {
                    float angle=bestAngles[phase];
                    if(angle<=.001f)continue;
                    float direction=phase==1?-1f:1f;
                    float steer=bestSteer*bestSide*direction;
                    float goal=cumulativeGoal+angle;
                    float phaseStartTravel=travel;
                    int settled=0;
                    bool finished=false;
                    for(int i=0;i<Mathf.CeilToInt(45f/dt);i++)
                    {
                        float left=goal-bestSide*yawNow;
                        if(left < -yawTolerance)throw new InvalidOperationException("Maneuver phase "+(phase+1)+
                            " yaw overshoot "+(-left).ToString("F2")+" deg.");
                        float desired=Mathf.Min(maximumSpeed,Mathf.Max(.10f,left*.025f));
                        float along=Vector3.Dot(rb.linearVelocity,ActualHeading())*direction;
                        bool stopping=left<=.8f;
                        float motor=0f,brakeInput=0f;
                        if(stopping)brakeInput=brake;
                        else if(along>desired+.06f)brakeInput=brake*.20f;
                        else motor=direction*Mathf.Clamp((desired-along)*accel,accel*.075f,accel*.30f);
                        agent.SetDriveInputs(motor,brakeInput,steer);
                        tick(true);physicalSteps++;
                        Observe(phase,direction,steer);
                        left=goal-bestSide*yawNow;
                        settled=left<=yawTolerance&&left>=-yawTolerance&&
                            rb.linearVelocity.magnitude<.05f&&rb.angularVelocity.magnitude<.05f&&stopping?settled+1:0;
                        if(settled*dt>=.5f){finished=true;break;}
                    }
                    if(!finished)throw new InvalidOperationException("Maneuver phase "+(phase+1)+" timed out; target "+goal.ToString("F2")+
                        " deg, measured "+(bestSide*yawNow).ToString("F2")+" deg.");
                    Pose(referenceRear,referenceYaw,angle*Mathf.Deg2Rad/curvature*direction,curvature*bestSide*direction,
                        out Vector3 nextRear,out float nextYaw);
                    referenceRear=nextRear;referenceYaw=nextYaw;cumulativeGoal=goal;completed++;
                    Debug.Log("[ProceduralWorld] V9.2e2b MANEUVER PHASE COMPLETE: "+(phase+1)+
                        "; "+(direction>0f?"forward":"reverse")+", target cumulative yaw "+goal.ToString("F2")+
                        ", actual "+(bestSide*yawNow).ToString("F2")+" deg, traveled "+
                        (travel-phaseStartTravel).ToString("F3")+" m, stopped samples "+settled+
                        ", max rear-axle error "+maxPathError.ToString("F3")+" m.");
                }
                // Validate opposite lane and heading independently of yaw
                // tracking. Do not consume route until runtime integration.
                agent.SetDriveInputs(0f,brake,0f);
                int finalStable=0;
                for(int i=0;i<Mathf.CeilToInt(3f/dt);i++)
                {
                    tick(true);physicalSteps++;
                    finalStable=rb.linearVelocity.magnitude<.05f&&rb.angularVelocity.magnitude<.05f?finalStable+1:0;
                    if(finalStable*dt>=.5f)break;
                }
                float endT=road.GetClosestT(rb.position),endStation=road.TToDistance(endT);
                float endRemaining=forward?length-endStation:endStation;
                float laneError=Vector2.Distance(XZ(rb.position),XZ(road.GetLanePosition(endT,!forward)));
                float headingError=Vector2.Angle(XZ(ActualHeading()),XZ(road.GetTangent(endT)*(forward?-1f:1f)));
                if(completed!=bestAngles.Count(v=>v>.001f)||Mathf.Abs(bestSide*yawNow-180f)>yawTolerance||
                    finalStable*dt<.5f||laneError>goalError||headingError>goalHeading||
                    endRemaining<3f||endRemaining>Mathf.Min(length-2f,remaining+12f)||
                    (bestAngles[1]>.001f&&reverseTravel<.5f))
                    throw new InvalidOperationException("Physical endpoint rejected: yaw "+yawNow.ToString("F2")+
                        ", lane error "+laneError.ToString("F3")+" m, heading "+headingError.ToString("F2")+
                        " deg, remaining "+endRemaining.ToString("F3")+" m, reverse travel "+reverseTravel.ToString("F3"));
                if(agent.CurrentRoad!=road||agent.IsDrivingForwardOnRoad!=forward||!agent.IsWaitingForTurnaround||
                    terminalNode.HasEditorPilotEntry(agent))
                    throw new InvalidOperationException("Physical pilot changed navigation before runtime integration.");
                return "[ProceduralWorld] V9.2e2b NPC PHYSICAL TURNAROUND PILOT PASS: "+source.path+
                    "; "+road.name+", "+completed+" native wheel phases, "+physicalSteps+" maneuver steps, "+
                    travel.ToString("F3")+" m traveled, reverse "+reverseTravel.ToString("F3")+" m, peak "+
                    peakManeuver.ToString("F2")+" km/h, yaw "+(bestSide*yawNow).ToString("F2")+
                    " deg, lane error "+laneError.ToString("F3")+" m, heading error "+headingError.ToString("F2")+
                    " deg, remaining "+endRemaining.ToString("F3")+" m, max rear-axle deviation "+maxPathError.ToString("F3")+
                    " m, native final stop; controlled pilot inputs only, no logical direction flip, route consumption or runtime enablement";
            }
            catch(Exception ex)
            {
                agent.SetDriveInputs(0f,brake,0f);
                if(ex is OperationCanceledException)throw;
                throw new InvalidOperationException("physical maneuver after "+physicalSteps+" steps, completed "+completed+
                    " phases, yaw "+yawNow.ToString("F2")+", traveled "+travel.ToString("F3")+" m, reverse "+
                    reverseTravel.ToString("F3")+" m, peak "+peakManeuver.ToString("F2")+" km/h, max rear-axle deviation "+
                    maxPathError.ToString("F3")+" m; "+ex.Message,ex);
            }
        }

        private sealed class NpcPairState
        {
            public string name;
            public NpcCarAgent agent;
            public Rigidbody rb;
            public SplineRoad approach;
            public WheelCollider[] wheels;
            public BoxCollider body;
            public float brake, distance, peak, tilt, clearance=float.PositiveInfinity;
            public int grounded=4,samples,transitions,trafficWait,junctionWait;
            public Vector3 previous;
        }

        // Both cars are real existing agents. The leader's deliberate stops
        // are test stimuli, not a change to autonomous driving parameters.
        private static string CheckNpcFollowingPair(Scene source,Scene staging,Scene local,PhysicsScene physics,
            GameObject prefab,SplineRoad a,SplineRoad b,RoadIntersection junction,bool forward,bool departForward,
            float startT,float angle,float dt,List<MeshCollider> asphalt,HashSet<Collider> asphaltSet,
            SplineRoad side=null,bool sideForward=false,float sideStartT=0f,float sideAngle=0f)
        {
            const float initialGap=18f,leadGoal=23f,followGoal=12f;
            bool cross=side!=null;string version=cross?"V9.2d":"V9.2c";
            string phase="setup";int steps=0,holdSamples=0;
            float minGap=float.PositiveInfinity,releaseDistance=0f,heldGap=0f;
            NpcPairState lead=null,follow=null;
            string Describe(NpcPairState car)=>car==null?"not initialized":car.name+" "+car.distance.ToString("F2")+
                " m, peak "+car.peak.ToString("F2")+" km/h, transitions "+car.transitions+
                ", asphalt wheels "+car.grounded+"/4 ("+car.samples+" samples), min clearance "+
                car.clearance.ToString("F6")+" m, tilt "+car.tilt.ToString("F2")+" deg, traffic wait steps "+
                car.trafficWait+", junction wait steps "+car.junctionWait;
            try
            {
                NpcPairState Spawn(string name,SplineRoad approach,float t,bool direction)
                {
                    var obj=UnityEngine.Object.Instantiate(prefab);
                    if(obj.scene!=staging)throw new InvalidOperationException("NPC pair clone must originate in staging.");
                    SceneManager.MoveGameObjectToScene(obj,local);obj.name=name;
                    obj.transform.SetPositionAndRotation(Vector3.zero,Quaternion.identity);
                    var agent=obj.GetComponent<NpcCarAgent>();var rb=obj.GetComponent<Rigidbody>();
                    agent.InitializeEditorPilot(approach,t,direction,b);
                    var wheels=obj.GetComponentsInChildren<WheelCollider>(false);
                    var bodies=obj.GetComponentsInChildren<Collider>(false).Where(c=>c.enabled&&!c.isTrigger&&!(c is WheelCollider)).ToArray();
                    if(wheels.Length!=4||bodies.Length!=1||!(bodies[0] is BoxCollider box)||
                        box.attachedRigidbody!=rb||box.transform!=obj.transform||rb.isKinematic||
                        (obj.transform.lossyScale-Vector3.one).sqrMagnitude>.000001f)
                        throw new InvalidOperationException("Expected one root NPC body and four native wheels: "+name);
                    var lane=approach.GetLanePosition(t,direction);
                    if(!AsphaltHeight(asphalt,lane,out float surface))throw new InvalidOperationException("Missing pair spawn asphalt: "+name);
                    obj.transform.position=new Vector3(lane.x,surface+agent.GetGroundClearanceOffset(),lane.z);
                    rb.interpolation=RigidbodyInterpolation.None;
                    float brake=ReadFloat(new SerializedObject(agent),"braking");
                    if(brake<=0f)throw new InvalidOperationException("Invalid NPC brake setting.");
                    agent.SetDriveInputs(0f,brake,0f);
                    return new NpcPairState{name=name,agent=agent,rb=rb,wheels=wheels,body=box,brake=brake,approach=approach,previous=obj.transform.position};
                }
                if(cross)
                {
                    lead=Spawn("Pilot NPC Priority",a,startT,forward);
                    follow=Spawn("Pilot NPC Yielding",side,sideStartT,sideForward);
                }
                else
                {
                    float followerStation=a.TToDistance(startT);
                    float leaderStation=followerStation+(forward?initialGap:-initialGap);
                    if(leaderStation<=0f||leaderStation>=a.GetTotalLength()||b.GetTotalLength()<35f)
                        throw new InvalidOperationException("Pair route lacks bounded approach/departure distance.");
                    lead=Spawn("Pilot NPC Leader",a,a.DistanceToT(leaderStation),forward);
                    follow=Spawn("Pilot NPC Follower",a,startT,forward);
                }
                var cars=new[]{lead,follow};
                Physics.SyncTransforms();
                foreach(var car in cars)car.previous=car.rb.position;
                if(staging.rootCount!=0||source.isDirty||cars.Any(c=>c.agent.gameObject.scene!=local||
                    !physics.Equals(c.agent.gameObject.scene.GetPhysicsScene())))
                    throw new InvalidOperationException("NPC pair isolation check failed.");
                if(cross)Debug.Log("[ProceduralWorld] V9.2d NPC JUNCTION READY: "+a.name+" and "+side.name+
                    " -> "+junction.name+" -> "+b.name+"; turns "+angle.ToString("F1")+"/"+sideAngle.ToString("F1")+
                    " deg; separate approaches, 9m station before junction; first actual reservation held as controlled stimulus.");
                else Debug.Log("[ProceduralWorld] V9.2c NPC PAIR READY: "+a.name+" -> "+junction.name+" -> "+b.name+
                    "; reference turn "+angle.ToString("F1")+" deg; two existing Minivan_NPC agents, initial station gap "+
                    initialGap.ToString("F1")+" m; leader held then released, follower normal controller; no recovery or global physics.");

                var overlaps=new Collider[128];
                float Gap()=>Vector2.Distance(XZ(lead.rb.position),XZ(follow.rb.position));
                bool Stopped(NpcPairState car,float speed)=>car.rb.linearVelocity.magnitude<speed&&car.rb.angularVelocity.magnitude<.1f;
                void Brake(NpcPairState car)=>car.agent.SetDriveInputs(0f,car.brake,0f);
                float Progress(NpcPairState car)
                {
                    if(car.agent.CurrentRoad!=b)return 0f;
                    float s=b.TToDistance(b.GetClosestT(car.rb.position));
                    return departForward?s:b.GetTotalLength()-s;
                }
                void Step(NpcPairState car)
                {
                    var before=car.agent.CurrentRoad;var pose=car.rb.position;
                    car.agent.StepEditorPilot();
                    if(Vector3.Distance(pose,car.rb.position)>.001f)
                        throw new InvalidOperationException(car.name+" changed position outside physics.");
                    if(car.agent.CurrentRoad!=before)car.transitions++;
                    if((car.agent.CurrentRoad!=car.approach&&car.agent.CurrentRoad!=b)||car.transitions>1||
                        (car.agent.CurrentRoad==b&&car.agent.IsDrivingForwardOnRoad!=departForward))
                        throw new InvalidOperationException(car.name+" left directed two-road corridor.");
                    if(car.agent.IsWaitingInTraffic)car.trafficWait++;
                    if(car.agent.IsWaitingAtIntersection)car.junctionWait++;
                }
                void Sample(NpcPairState car,bool requireGround)
                {
                    var rb=car.rb;var body=car.body;
                    if(!TrafficFinite(rb.position)||!TrafficFinite(rb.linearVelocity))
                        throw new InvalidOperationException(car.name+" nonfinite physics state.");
                    int grounded=0;
                    foreach(var wheel in car.wheels)
                        if(wheel.GetGroundHit(out WheelHit hit))
                        {
                            if(!asphaltSet.Contains(hit.collider))
                                throw new InvalidOperationException(car.name+" wheel contacted non-asphalt "+hit.collider.name);
                            grounded++;
                        }
                    if(requireGround)
                    {
                        car.samples++;car.grounded=Mathf.Min(car.grounded,grounded);
                        if(grounded!=4)throw new InvalidOperationException(car.name+" lost asphalt wheel contact: "+grounded+"/4");
                    }
                    float currentTilt=Vector3.Angle(rb.rotation*Vector3.up,Vector3.up);
                    car.tilt=Mathf.Max(car.tilt,currentTilt);
                    if(currentTilt>15f)throw new InvalidOperationException(car.name+" tilt exceeds 15 deg.");
                    float clearance=float.PositiveInfinity;
                    for(int x=-1;x<=1;x++)for(int z=-1;z<=1;z++)
                    {
                        var p=rb.position+rb.rotation*(body.center+new Vector3(x*body.size.x*.5f,-body.size.y*.5f,z*body.size.z*.5f));
                        if(!AsphaltHeight(asphalt,p,out float y))
                            throw new InvalidOperationException(car.name+" body footprint left asphalt at "+p.ToString("F3"));
                        clearance=Mathf.Min(clearance,p.y-y);
                    }
                    car.clearance=Mathf.Min(car.clearance,clearance);
                    if(clearance<.01f)throw new InvalidOperationException(car.name+" clearance below 0.010m: "+clearance.ToString("F6"));
                    int count=physics.OverlapBox(rb.position+rb.rotation*body.center,body.size*.5f,overlaps,rb.rotation,~0,QueryTriggerInteraction.Ignore);
                    if(count==overlaps.Length)throw new InvalidOperationException(car.name+" body overlap buffer full.");
                    for(int i=0;i<count;i++)if(overlaps[i].attachedRigidbody!=rb)
                        throw new InvalidOperationException(car.name+" body overlaps "+overlaps[i].name);
                    car.peak=Mathf.Max(car.peak,rb.linearVelocity.magnitude*3.6f);
                    car.distance+=Vector3.Distance(car.previous,rb.position);car.previous=rb.position;
                }
                void Tick(bool grounded)
                {
                    physics.Simulate(dt);steps++;
                    foreach(var car in cars)Sample(car,grounded);
                    minGap=Mathf.Min(minGap,Gap());
                    if(steps%50==0&&EditorUtility.DisplayCancelableProgressBar(version+" isolated NPC pair",
                        phase+"; steps "+steps+", gap "+Gap().ToString("F2")+" m",Mathf.Clamp01(steps*dt/90f)))
                        throw new OperationCanceledException();
                }

                phase="settle";int stable=0;
                for(int i=0;i<Mathf.CeilToInt(6f/dt);i++)
                {
                    Tick(i*dt>=1f);
                    stable=i*dt>=1f&&cars.All(c=>Stopped(c,.05f))?stable+1:0;
                    if(stable*dt>=1f)break;
                }
                if(stable*dt<1f)throw new InvalidOperationException("Pair did not settle.");
                foreach(var car in cars){car.distance=0f;car.previous=car.rb.position;}
                if(cross)
                {
                    phase="acquire actual junction reservation";
                    Step(lead);
                    if(lead.transitions!=0||!junction.HasEditorPilotEntry(lead.agent)||junction.HasEditorPilotEntry(follow.agent))
                        throw new InvalidOperationException("First agent did not acquire exclusive actual junction reservation.");
                    Brake(lead);
                }
                Vector3 leadHeldPosition=lead.rb.position;
                phase=cross?"yield to occupied junction":"approach stopped leader";
                for(int i=0;i<Mathf.CeilToInt(25f/dt);i++)
                {
                    Step(follow);Tick(true);
                    if(Vector3.Distance(leadHeldPosition,lead.rb.position)>.2f)
                        throw new InvalidOperationException("Held leader moved more than .20m.");
                    if(follow.transitions!=0||follow.agent.CurrentRoad!=follow.approach)
                        throw new InvalidOperationException("Second agent passed the held priority/lead vehicle or left its approach road.");
                    // The wait must come from the real controller.
                    if(cross&&(!junction.HasEditorPilotEntry(lead.agent)||junction.HasEditorPilotEntry(follow.agent)))
                        throw new InvalidOperationException("Junction reservation exclusivity lost while priority vehicle held.");
                    bool waiting=cross?
                        follow.agent.IsWaitingAtIntersection&&Stopped(follow,.25f):
                        follow.agent.IsWaitingInTraffic&&Stopped(follow,.25f)&&follow.distance>=4f&&Gap()<initialGap-2f;
                    holdSamples=waiting?holdSamples+1:0;
                    if(holdSamples*dt>=.5f){heldGap=Gap();break;}
                }
                if(holdSamples*dt<.5f)
                    throw new InvalidOperationException(cross?"No sustained autonomous junction yield.":"No sustained autonomous follower stop behind held leader.");
                if(cross)Debug.Log("[ProceduralWorld] V9.2d JUNCTION YIELD OBSERVED: exclusive priority reservation, "+
                    holdSamples+" consecutive stopped/junction-wait samples; root gap "+heldGap.ToString("F3")+" m.");
                else Debug.Log("[ProceduralWorld] V9.2c FOLLOWER WAIT OBSERVED: gap "+heldGap.ToString("F3")+
                    " m (planar root-to-root), "+holdSamples+" consecutive stopped/traffic-wait samples; follower moved "+
                    follow.distance.ToString("F2")+" m, leader remains held.");
                releaseDistance=follow.distance;
                phase="release leader and traverse junction";bool leaderBraking=false,reached=false,secondAcquired=false;
                for(int i=0;i<Mathf.CeilToInt(55f/dt);i++)
                {
                    if(!leaderBraking)Step(lead);
                    bool leadOwns=cross&&junction.HasEditorPilotEntry(lead.agent);
                    bool followOwned=cross&&junction.HasEditorPilotEntry(follow.agent);
                    int beforeFollow=follow.transitions;
                    Step(follow);
                    if(cross)
                    {
                        bool followOwns=junction.HasEditorPilotEntry(follow.agent);
                        if(junction.HasEditorPilotEntry(lead.agent)&&followOwns)
                            throw new InvalidOperationException("Both vehicles own the same junction.");
                        if(followOwns)secondAcquired=true;
                        if(follow.transitions!=beforeFollow&&(leadOwns||(!followOwned&&!followOwns)||Progress(lead)<6f))
                            throw new InvalidOperationException("Yielding vehicle handed over without exclusive reservation or before priority vehicle cleared 6m.");
                    }
                    Tick(true);
                    if(!leaderBraking&&lead.transitions==1&&Progress(lead)>=leadGoal)
                    {Brake(lead);leaderBraking=true;}
                    if(follow.transitions>lead.transitions)
                        throw new InvalidOperationException("Follower transitioned before leader.");
                    if(leaderBraking&&follow.transitions==1&&Progress(follow)>=followGoal&&
                        follow.distance-releaseDistance>=(cross?12f:20f))
                    {reached=true;break;}
                }
                if(!reached||lead.transitions!=1||follow.transitions!=1||(cross&&!secondAcquired))
                    throw new InvalidOperationException("Both agents did not reach their directed next-road targets after release.");
                phase="native stop";foreach(var car in cars)Brake(car);stable=0;
                for(int i=0;i<Mathf.CeilToInt(5f/dt);i++)
                {
                    Tick(true);stable=cars.All(c=>Stopped(c,.15f))?stable+1:0;
                    if(stable*dt>=.5f)break;
                }
                if(stable*dt<.5f)throw new InvalidOperationException("Both agents did not reach native stop.");
                if(cross)return "[ProceduralWorld] V9.2d NPC JUNCTION PRIORITY PILOT PASS: "+source.path+
                    "; "+steps+" steps; "+Describe(lead)+"; "+Describe(follow)+
                    "; sensor evidence: priority "+lead.agent.EditorPilotObstacleSummary+"; yielding "+follow.agent.EditorPilotObstacleSummary+
                    "; exclusive reservation, sustained yielding "+holdSamples+" samples, second reservation acquired after release, "+
                    "min planar root gap "+minGap.ToString("F3")+" m, both directed transitions and native stop. "+
                    "Controlled first reservation hold, real yielding controller; no full runtime clock/timeout, pooling, player or dead-end certification.";
                return "[ProceduralWorld] V9.2c TWO NPC FOLLOWING PILOT PASS: "+source.path+
                    "; "+steps+" steps; "+Describe(lead)+"; "+Describe(follow)+
                    "; held gap "+heldGap.ToString("F3")+" m, min planar root gap "+minGap.ToString("F3")+
                    " m; follower resumed "+(follow.distance-releaseDistance).ToString("F2")+" m after release; "+
                    "both completed directed junction and native stop. Controlled lead hold/release, no scripted follower driving. "+
                    "Predetermined routes only; no NpcSpawner/pool, recovery, cross-traffic priority, player or dead-end certification.";
            }
            catch(OperationCanceledException){throw;}
            catch(Exception ex)
            {
                throw new InvalidOperationException("phase "+phase+", steps "+steps+", held gap "+heldGap.ToString("F3")+
                    ", min planar root gap "+(float.IsPositiveInfinity(minGap)?"unmeasured":minGap.ToString("F3"))+
                    "; "+Describe(lead)+"; "+Describe(follow)+
                    (cross&&lead!=null&&follow!=null?"; sensor evidence: priority "+lead.agent.EditorPilotObstacleSummary+
                    "; yielding "+follow.agent.EditorPilotObstacleSummary:"")+"; "+ex.Message,ex);
            }
        }
    }
}

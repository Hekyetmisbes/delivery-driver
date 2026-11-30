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
        private const string NpcPilotMenu="Tools/Delivery Driver/City/Run Wide District Single NPC Pilot";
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

        private static void CheckWideSingleNpc()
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
                foreach(var node in new[]{first.startIntersection,first.endIntersection,second.startIntersection,second.endIntersection}.Distinct())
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
                var a=CopyRoad(first);var b=CopyRoad(second);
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
                Debug.Log("[ProceduralWorld] V9.2b NPC PILOT READY: "+NpcPilotPrefab+"; "+first.name+" -> "+junction.name+" -> "+second.name+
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
                    if(stepsTaken%50==0&&EditorUtility.DisplayCancelableProgressBar("V9.2b isolated single NPC",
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
                distance=0f;previous=rb.position;
                bool reached=false;
                for(int i=0;i<Mathf.CeilToInt(55f/dt);i++)
                {
                    var before=agent.CurrentRoad;var pose=rb.position;
                    agent.StepEditorPilot();
                    if(Vector3.Distance(pose,rb.position)>.001f)throw new InvalidOperationException("NPC control tick changed position without physics.");
                    if(agent.CurrentRoad!=before)transitions++;
                    if(agent.CurrentRoad!=a&&agent.CurrentRoad!=b||transitions>1)
                        throw new InvalidOperationException("NPC left planned two-road corridor.");
                    Tick(true);
                    if(agent.CurrentRoad==b)
                    {
                        float s=b.TToDistance(b.GetClosestT(rb.position));
                        float progress=departForward?s:b.GetTotalLength()-s;
                        if(agent.IsDrivingForwardOnRoad!=departForward)
                            throw new InvalidOperationException("NPC entered next road in wrong direction.");
                        if(progress>=12f){reached=true;break;}
                    }
                }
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
            catch(OperationCanceledException){throw;}
            catch(Exception ex){throw new InvalidOperationException("steps "+stepsTaken+", transitions "+transitions+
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
    }
}

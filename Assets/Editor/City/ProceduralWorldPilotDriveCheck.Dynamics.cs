using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace DeliveryDriver.EditorTools
{
    internal static partial class ProceduralWorldPilotDriveCheck
    {
        private const string DynamicMenu="Tools/Delivery Driver/City/Developer Diagnostics/Player and Physics/Run Pilot Minivan Physics Test";
        private const string LoopMenu="Tools/Delivery Driver/City/Developer Diagnostics/Player and Physics/Run Pilot Minivan Closed Loop Physics Test";
        private const string ManualMenu="Tools/Delivery Driver/City/Developer Diagnostics/Player and Physics/Open Pilot Manual Drive";
        private const float Step=.02f,TestMass=1500f,TargetSpeed=10f/3.6f;
        private sealed class DynamicStats
        {
            public string phase="setup";
            public int steps,groundedMin=4,groundSamples,stableSteps,lastGrounded;
            public float clearance=float.PositiveInfinity,maxSpeed,maxForwardSpeed,maxLateral,maxTilt,distance,stopDistance,settledClearance;
            public float routeProgress,routeLength,maxSteer;
            public int curveSteps;
            public string Summary()=>"phase "+phase+", physics steps "+steps+", distance "+distance.ToString("F2")+
                " m, speed peak "+(maxSpeed*3.6f).ToString("F2")+" km/h, minimum grounded asphalt wheels after initial settling "+
                (groundSamples==0?"unmeasured":groundedMin+"/4")+" ("+groundSamples+" samples), min sampled body clearance "+
                (float.IsPositiveInfinity(clearance)?"unmeasured":clearance.ToString("F3")+" m")+
                (phase=="manual drive"?"":", maximum lateral deviation "+maxLateral.ToString("F3")+" m")+
                ", max tilt "+maxTilt.ToString("F2")+" deg"+
                (routeLength>0f?", closed route progress "+routeProgress.ToString("F2")+"/"+routeLength.ToString("F2")+
                " m, peak front steering "+maxSteer.ToString("F2")+" deg, curve-speed steps "+curveSteps:"");
        }

        [MenuItem(DynamicMenu,false,3)]
        private static void RunDynamicMenu()
        {
            try{Check(true);}
            catch(OperationCanceledException){Debug.Log("[ProceduralWorld] V7.6 Minivan physics test cancelled; temporary objects removed.");}
            catch(Exception ex){Debug.LogException(ex);}
            finally{EditorUtility.ClearProgressBar();}
        }
        [MenuItem(DynamicMenu,true)]
        private static bool CanRunDynamics()=>CanRun();
        [MenuItem(LoopMenu,false,4)]
        private static void RunLoopMenu()
        {
            try{Check(true,true);}
            catch(OperationCanceledException){Debug.Log("[ProceduralWorld] V7.7 Minivan loop cancelled; temporary objects removed.");}
            catch(Exception ex){Debug.LogException(ex);}
            finally{EditorUtility.ClearProgressBar();}
        }
        [MenuItem(LoopMenu,true)]
        private static bool CanRunLoop()=>CanRun();
        [MenuItem(ManualMenu,false,5)]
        private static void OpenManualMenu()
        {
            if(PilotManualDriveWindow.HasLiveSession){PilotManualDriveWindow.FocusLiveSession();return;}
            try{Check(true,false,true);}
            catch(OperationCanceledException){Debug.Log("[ProceduralWorld] V7.8 manual drive setup cancelled.");}
            catch(Exception ex){Debug.LogException(ex);}
            finally{EditorUtility.ClearProgressBar();}
        }
        [MenuItem(ManualMenu,true)]
        private static bool CanRunManual()=>CanRun();

        // Unwrapped arc-distance tracking on the static-proven closed
        // polyline. Local search only after initialization; no jumping
        // across the loop to claim progress.
        internal sealed class PilotLoopTracker
        {
            private readonly List<Vector3> path;
            private readonly float[] cumulative;
            private int cursor;
            private bool initialized;
            public float Progress{get;private set;}
            public float Length=>cumulative[path.Count];
            public PilotLoopTracker(List<Vector3> points)
            {
                if(points==null||points.Count<3)throw new InvalidOperationException("Invalid dynamic loop path.");
                path=new List<Vector3>(points);cumulative=new float[path.Count+1];
                for(int i=0;i<path.Count;i++)
                {
                    float length=Vector2.Distance(XZ(path[i]),XZ(path[(i+1)%path.Count]));
                    if(length<.0001f)throw new InvalidOperationException("Duplicate dynamic loop sample.");
                    cumulative[i+1]=cumulative[i]+length;
                }
            }
            private int Index(int segment)=>((segment%path.Count)+path.Count)%path.Count;
            private float Station(int segment)
            {
                int index=Index(segment);
                return ((segment-index)/path.Count)*Length+cumulative[index];
            }
            public float Project(Vector3 position,bool update,out float station)
            {
                int first=initialized?cursor-16:0,last=initialized?cursor+16:path.Count-1,best=first;
                float distance=float.PositiveInfinity;station=0f;
                for(int i=first;i<=last;i++)
                {
                    int index=Index(i);Vector2 a=XZ(path[index]),d=XZ(path[(index+1)%path.Count])-a;
                    float t=Mathf.Clamp01(Vector2.Dot(XZ(position)-a,d)/d.sqrMagnitude);
                    float error=(XZ(position)-(a+d*t)).sqrMagnitude;
                    if(error<distance){distance=error;best=i;station=Station(i)+d.magnitude*t;}
                }
                if(update)
                {
                    if(initialized&&Mathf.Abs(station-Progress)>.5f)
                        throw new InvalidOperationException("Unexpected route progress jump "+(station-Progress).ToString("F3")+" m.");
                    initialized=true;cursor=best;Progress=station;
                }
                return Mathf.Sqrt(distance);
            }
            public Vector3 At(float station)
            {
                float local=Mathf.Repeat(station,Length);
                int i=Array.BinarySearch(cumulative,local);
                if(i<0)i=~i-1;
                i=Mathf.Clamp(i,0,path.Count-1);
                return Vector3.Lerp(path[i],path[(i+1)%path.Count],(local-cumulative[i])/(cumulative[i+1]-cumulative[i]));
            }
            public bool CurveAhead(float station)
            {
                // Check 8m ahead in 1m windows. Begin slowing before the
                // arc, not after steering has already begun.
                for(int i=0;i<8;i++)
                {
                    Vector2 a=XZ(At(station+i+1f)-At(station+i));
                    Vector2 b=XZ(At(station+i+2f)-At(station+i+1f));
                    if(Vector2.Angle(a,b)>2f)return true;
                }
                return false;
            }
        }

        // Find an already statically verified straight corridor. Leave five
        // metres at each end; never use an open boundary terminal.
        internal static bool TryPilotStraight(List<Vector3> path,out Vector3 start,out Vector3 direction)
        {
            start=direction=Vector3.zero;
            if(path==null||path.Count<2)return false;
            for(int i=0;i<path.Count;i++)
            {
                Vector3 a=path[i],b=path[(i+1)%path.Count];
                Vector2 d=XZ(b-a).normalized;
                if(d.sqrMagnitude<.99f)continue;
                for(int j=1;j<path.Count;j++)
                {
                    Vector3 q=path[(i+j)%path.Count];
                    Vector2 delta=XZ(q-a);float along=Vector2.Dot(delta,d);
                    if(along<0f||Mathf.Abs(Cross(d,delta))>.02f||Mathf.Abs(q.y-a.y)>.02f)break;
                    if(along>=45f)
                    {
                        direction=XYZ(d,0f);start=a+direction*5f;
                        return true;
                    }
                }
            }
            return false;
        }
        private static GameObject LocalObject(Scene staging,Scene target,string name)
        {
            if(SceneManager.GetActiveScene()!=staging)
                throw new InvalidOperationException("Physics staging scene is not active.");
            var obj=new GameObject(name);
            try{SceneManager.MoveGameObjectToScene(obj,target);}
            catch{UnityEngine.Object.DestroyImmediate(obj);throw;}
            if(obj.scene!=target){UnityEngine.Object.DestroyImmediate(obj);throw new InvalidOperationException("Local physics object moved to wrong scene.");}
            return obj;
        }
        private static void CopyCommon(Collider from,Collider to)
        {
            // Native WheelCollider friction is set via its dedicated curves.
            // Unity does not support assigning Collider.sharedMaterial here.
            if(!(to is WheelCollider))to.sharedMaterial=from.sharedMaterial;
            to.contactOffset=from.contactOffset;
            to.includeLayers=from.includeLayers;to.excludeLayers=from.excludeLayers;
            to.layerOverridePriority=from.layerOverridePriority;
            to.isTrigger=false;to.enabled=true;
        }
        private static Collider CloneStaticCollider(Collider source,Scene staging,Scene local)
        {
            if(source.attachedRigidbody!=null||source.isTrigger)
                throw new InvalidOperationException("Unexpected dynamic/trigger source collider "+source.name);
            Transform t=source.transform;
            var matrix=Matrix4x4.TRS(t.position,t.rotation,t.lossyScale);
            for(int i=0;i<16;i++)
                if(Mathf.Abs(matrix[i]-t.localToWorldMatrix[i])>.001f)
                    throw new InvalidOperationException("Cannot faithfully copy sheared collider "+source.name);
            var obj=LocalObject(staging,local,"Static "+source.name);
            obj.layer=source.gameObject.layer;
            obj.transform.SetPositionAndRotation(t.position,t.rotation);obj.transform.localScale=t.lossyScale;
            Collider result;
            if(source is MeshCollider mesh)
            {
                if(mesh.sharedMesh==null||mesh.convex)throw new InvalidOperationException("Unexpected source mesh collider "+mesh.name);
                var copy=obj.AddComponent<MeshCollider>();copy.cookingOptions=mesh.cookingOptions;copy.sharedMesh=mesh.sharedMesh;result=copy;
            }
            else if(source is TerrainCollider terrain)
            {
                if(terrain.terrainData==null)throw new InvalidOperationException("Missing pilot terrain data.");
                var copy=obj.AddComponent<TerrainCollider>();copy.terrainData=terrain.terrainData;result=copy;
            }
            else if(source is BoxCollider box)
            {
                var copy=obj.AddComponent<BoxCollider>();copy.center=box.center;copy.size=box.size;result=copy;
            }
            else throw new InvalidOperationException("Unsupported source collider "+source.GetType().Name);
            CopyCommon(source,result);
            return result;
        }
        private static float ReadFloat(SerializedObject so,string key)
        {
            var p=so.FindProperty(key);
            if(p==null||float.IsNaN(p.floatValue)||float.IsInfinity(p.floatValue))
                throw new InvalidOperationException("Missing vehicle setting "+key);
            return p.floatValue;
        }
        // Independent triangle/OBB separating-axis check. Positive gap is
        // a lower bound on Euclidean separation, not exact closest distance.
        // Includes zero-area triangles and point/edge touches; no area cutoff.
        // Diagnostic only: never suppress a physics guard on this result.
        private static string MeshBoxSeparationReport(MeshCollider meshCollider,Vector3 boxCenter,Vector3 half,Quaternion orientation)
        {
            if(meshCollider==null||meshCollider.sharedMesh==null)return "mesh unavailable";
            var mesh=meshCollider.sharedMesh;
            var vertices=mesh.vertices.Select(v=>Quaternion.Inverse(orientation)*(meshCollider.transform.TransformPoint(v)-boxCenter)).ToArray();
            var indices=mesh.triangles;
            float minimumGap=float.PositiveInfinity;
            int nearest=-1,intersecting=0,near=0,degenerate=0,degenerateNear=0;
            for(int i=0;i<indices.Length;i+=3)
            {
                Vector3 a=vertices[indices[i]],b=vertices[indices[i+1]],c=vertices[indices[i+2]];
                Vector3 ab=b-a,bc=c-b,ca=a-c,normal=Vector3.Cross(ab,c-a);
                bool deg=normal.sqrMagnitude<=1e-14f;
                if(deg)degenerate++;
                float gap=float.NegativeInfinity;
                void Axis(Vector3 axis)
                {
                    float length=axis.magnitude;
                    if(length<=1e-7f)return;
                    axis/=length;
                    float pa=Vector3.Dot(a,axis),pb=Vector3.Dot(b,axis),pc=Vector3.Dot(c,axis);
                    float extent=Vector3.Dot(half,new Vector3(Mathf.Abs(axis.x),Mathf.Abs(axis.y),Mathf.Abs(axis.z)));
                    gap=Mathf.Max(gap,Mathf.Max(Mathf.Min(pa,Mathf.Min(pb,pc))-extent,-extent-Mathf.Max(pa,Mathf.Max(pb,pc))));
                }
                Axis(Vector3.right);Axis(Vector3.up);Axis(Vector3.forward);Axis(normal);
                foreach(var edge in new[]{ab,bc,ca})
                {
                    Axis(Vector3.Cross(edge,Vector3.right));
                    Axis(Vector3.Cross(edge,Vector3.up));
                    Axis(Vector3.Cross(edge,Vector3.forward));
                }
                if(gap<=0f)intersecting++;
                if(gap<=.001f){near++;if(deg)degenerateNear++;}
                if(gap<minimumGap){minimumGap=gap;nearest=i;}
            }
            string nearestText=nearest<0?"none":
                (nearest/3)+" local box vertices "+vertices[indices[nearest]].ToString("F6")+"/"+
                vertices[indices[nearest+1]].ToString("F6")+"/"+vertices[indices[nearest+2]].ToString("F6");
            return "mesh "+mesh.name+", vertices "+vertices.Length+", triangles "+indices.Length/3+
                ", cooking "+meshCollider.cookingOptions+", contactOffset "+meshCollider.contactOffset.ToString("F6")+
                " m; SAT minimum max-axis signed gap "+minimumGap.ToString("F6")+
                " m; triangles touching/intersecting "+intersecting+", within 1mm axis margin "+near+
                ", degenerate total/near "+degenerate+"/"+degenerateNear+"; nearest "+nearestText+
                ". Positive gap proves separation for raw triangles only; nonpositive is a candidate intersection.";
        }

        // Replay the measured V9.1l collision pose without a vehicle, simulation,
        // mesh modification, or scene save. Rounded Console pose is diagnostic only.
        private const string CurbPoseDiagnosticMenu="Tools/Delivery Driver/City/Developer Diagnostics/Player and Physics/Diagnose Node 1793 Curb Contact";
        [MenuItem(CurbPoseDiagnosticMenu,false,23)]
        private static void DiagnoseNode1793CurbContact()
        {
            try
            {
                var scene=SceneManager.GetActiveScene();
                if(!CanDiagnoseWideDynamics()||SceneManager.sceneCount!=1||scene.isDirty||
                    scene.path!="Assets/ProceduralPilotTests/Istanbul_Buildings_Wide_500m_20261129_135838_43031d13/RoadRepairPilot_20261130_152938_d7c4d9d9.unity")
                    throw new InvalidOperationException("Open only the clean V9.1l recorded RoadRepairPilot scene in Edit Mode.");
                Action verify=ProceduralWorldGeneratorWindow.RequireWideDriveEvidence(scene);
                if(verify==null)return;
                var root=scene.GetRootGameObjects().Single(o=>o.name=="PW Physical Pilot - Neighborhood and Buildings");
                var roadRoot=root.transform.Find("Roads and junction visuals");
                var curb=roadRoot?.Find("Intersection_Pilot_Node_1793/SidewalkBase")?.GetComponent<MeshCollider>();
                if(curb==null||!curb.enabled||curb.sharedMesh==null||curb.convex||
                    curb.GetComponent<MeshFilter>()?.sharedMesh!=curb.sharedMesh)
                    throw new InvalidOperationException("Recorded SidewalkBase mesh/collider unavailable or mismatched.");
                var asphalt=roadRoot.GetComponentsInChildren<MeshCollider>(false).Where(c=>c.enabled&&
                    c.name=="Asphalt"&&c.gameObject.layer==LayerMask.NameToLayer("Road")&&c.sharedMesh!=null).ToList();
                if(asphalt.Count==0)throw new InvalidOperationException("Audited asphalt unavailable.");
                var car=ReadVehicle();
                Vector3 pose=new Vector3(-360.1707f,.1512f,-2607.5460f);
                Quaternion tilted=Quaternion.Euler(-.354f,157.26f,2.704f);
                Quaternion upright=Quaternion.Euler(0f,157.26f,0f);
                var vertices=curb.sharedMesh.vertices.Select(v=>curb.transform.TransformPoint(v)).ToArray();
                var indices=curb.sharedMesh.triangles;
                Physics.SyncTransforms();

                List<Vector3> ClipBoxPlane(List<Vector3> polygon,int axis,float sign,float limit)
                {
                    var clipped=new List<Vector3>();
                    if(polygon.Count==0)return clipped;
                    Vector3 prev=polygon[polygon.Count-1];
                    float pd=limit-sign*prev[axis];
                    foreach(var current in polygon)
                    {
                        float cd=limit-sign*current[axis];
                        if((pd>=0f)!=(cd>=0f))
                            clipped.Add(Vector3.LerpUnclamped(prev,current,pd/(pd-cd)));
                        if(cd>=0f)clipped.Add(current);
                        prev=current;pd=cd;
                    }
                    return clipped;
                }

                void InspectPose(string label,Quaternion orientation)
                {
                    Vector3 center=pose+orientation*car.center,half=car.size*.5f;
                    Quaternion inverse=Quaternion.Inverse(orientation);
                    var hits=Physics.OverlapBox(center,half,orientation,~0,QueryTriggerInteraction.Ignore);
                    int undersideRoad=0;
                    float undersideMin=float.PositiveInfinity;
                    for(int z=-1;z<=1;z++)for(int x=-1;x<=1;x++)
                    {
                        Vector3 p=center+orientation*new Vector3(x*half.x,-half.y,z*half.z);
                        if(AsphaltHeight(asphalt,p,out float y))
                        {undersideRoad++;undersideMin=Mathf.Min(undersideMin,p.y-y);}
                    }
                    int triangles=0,onRoad=0,offRoad=0,raisedOnRoad=0;
                    float surfaceArea=0f,projectedArea=0f,maxRaised=float.NegativeInfinity;
                    Vector3 example=default;
                    var details=new List<string>();
                    for(int i=0;i<indices.Length;i+=3)
                    {
                        var polygon=new List<Vector3>{
                            inverse*(vertices[indices[i]]-center),inverse*(vertices[indices[i+1]]-center),
                            inverse*(vertices[indices[i+2]]-center)};
                        for(int axis=0;axis<3&&polygon.Count>=3;axis++)
                        {
                            polygon=ClipBoxPlane(polygon,axis,1f,half[axis]);
                            polygon=ClipBoxPlane(polygon,axis,-1f,half[axis]);
                        }
                        if(polygon.Count<3)continue;
                        float triangleArea=0f,triangleProjection=0f;
                        for(int j=1;j+1<polygon.Count;j++)
                        {
                            Vector3 a=center+orientation*polygon[0],b=center+orientation*polygon[j],c=center+orientation*polygon[j+1];
                            Vector3 cross=Vector3.Cross(b-a,c-a);
                            float area=cross.magnitude*.5f;
                            if(area<=1e-9f)continue;
                            triangleArea+=area;triangleProjection+=Mathf.Abs(cross.y)*.5f;
                            // Barycentric samples on the clipped patch, not an
                            // exhaustive curb/asphalt intersection proof.
                            const int divisions=5;
                            for(int u=0;u<=divisions;u++)for(int v=0;v<=divisions-u;v++)
                            {
                                Vector3 p=a+(b-a)*(u/(float)divisions)+(c-a)*(v/(float)divisions);
                                if(AsphaltHeight(asphalt,p,out float y))
                                {
                                    onRoad++;
                                    float raised=p.y-y;
                                    if(raised>.01f)raisedOnRoad++;
                                    if(raised>maxRaised){maxRaised=raised;example=p;}
                                }
                                else offRoad++;
                            }
                        }
                        if(triangleArea<=1e-9f)continue;
                        triangles++;surfaceArea+=triangleArea;projectedArea+=triangleProjection;
                        if(details.Count<12)details.Add((i/3)+": "+triangleArea.ToString("F6")+" m2");
                    }
                    var sweep=new List<string>();
                    foreach(float margin in new[]{-.05f,-.02f,-.01f,-.005f,-.001f,0f,.001f,.005f,.01f,.02f,.05f})
                    {
                        Vector3 testHalf=half+Vector3.one*margin;
                        bool overlap=Physics.OverlapBox(center,testHalf,orientation,~0,QueryTriggerInteraction.Ignore).Contains(curb);
                        sweep.Add(margin.ToString("F3")+":"+overlap);
                    }
                    Debug.Log("[ProceduralWorld] V9.1n NODE 1793 CURB SEPARATION "+label+": "+
                        MeshBoxSeparationReport(curb,center,half,orientation)+
                        " OverlapBox half-extent margin sweep (m) "+string.Join(", ",sweep)+
                        "; mesh bounds "+curb.bounds.ToString()+". No query margin changed in driving.");
                    Debug.Log("[ProceduralWorld] V9.1m NODE 1793 CURB POSE "+label+
                        ": root "+pose.ToString("F4")+"; rotation "+orientation.ToString("F6")+
                        "; target overlap query "+hits.Contains(curb)+"; total overlaps "+hits.Length+
                        "; underside asphalt probes "+undersideRoad+"/9, minimum "+
                        (undersideRoad==0?"unmeasured":undersideMin.ToString("F6")+" m")+
                        "; clipped curb triangles "+triangles+", surface area "+surfaceArea.ToString("F6")+
                        " m2, summed projected area "+projectedArea.ToString("F6")+" m2"+
                        "; clipped patch samples on/off asphalt "+onRoad+"/"+offRoad+
                        ", on asphalt >10mm raised "+raisedOnRoad+
                        "; maximum sampled curb above asphalt "+(onRoad==0?"unmeasured":maxRaised.ToString("F6")+" m at "+example.ToString("F4"))+
                        "; first triangle indices/areas "+string.Join(", ",details)+
                        ". Approximate recorded pose; projected areas are not union areas, sample coverage is not exhaustive.");
                }
                InspectPose("RECORDED_TILT",tilted);
                InspectPose("UPRIGHT_SAME_ROOT",upright);
                verify();
                Debug.Log("[ProceduralWorld] V9.1m NODE 1793 CURB POSE REVIEW COMPLETE: two static poses inspected; source/evidence unchanged. No vehicle simulation, repair, save or driving PASS. Full Generate locked.");
            }
            catch(Exception ex){Debug.LogError("[ProceduralWorld] V9.1m CURB POSE REVIEW BLOCKED: "+ex.Message);Debug.LogException(ex);}
        }
        [MenuItem(CurbPoseDiagnosticMenu,true)]
        private static bool CanDiagnoseNode1793CurbContact()=>CanDiagnoseWideDynamics();

        private const string DynamicsDiagnosticMenu="Tools/Delivery Driver/City/Developer Diagnostics/Player and Physics/Diagnose Wide Minivan Dynamics";
        private const string ComDiagnosticMenu="Tools/Delivery Driver/City/Developer Diagnostics/Player and Physics/Diagnose Wide Minivan COM Candidate";
        private const string KeyboardDiagnosticMenu="Tools/Delivery Driver/City/Developer Diagnostics/Player and Physics/Verify Wide Minivan Keyboard Handling";
        private const string SuspensionDiagnosticMenu="Tools/Delivery Driver/City/Developer Diagnostics/Player and Physics/Verify Wide Minivan Adopted Suspension";
        [MenuItem(SuspensionDiagnosticMenu,false,27)]
        private static void VerifyWideAdoptedSuspension()=>RunFlatDynamicsDiagnostic(false,true,true);
        [MenuItem(SuspensionDiagnosticMenu,true)]
        private static bool CanVerifyWideAdoptedSuspension()=>CanDiagnoseWideDynamics();
        [MenuItem(KeyboardDiagnosticMenu,false,26)]
        private static void VerifyWideKeyboardHandling()=>RunFlatDynamicsDiagnostic(false,true);
        [MenuItem(KeyboardDiagnosticMenu,true)]
        private static bool CanVerifyWideKeyboardHandling()=>CanDiagnoseWideDynamics();
        [MenuItem(DynamicsDiagnosticMenu,false,21)]
        private static void DiagnoseWideDynamics()=>RunFlatDynamicsDiagnostic(false);
        [MenuItem(ComDiagnosticMenu,false,22)]
        private static void DiagnoseWideComCandidate()=>RunFlatDynamicsDiagnostic(true);
        [MenuItem(ComDiagnosticMenu,true)]
        private static bool CanDiagnoseWideComCandidate()=>CanDiagnoseWideDynamics();

        private static string FlatDiagnosticVersion(bool verifyAdoptedSuspension,bool keyboardProfile,bool candidateCom)=>
            verifyAdoptedSuspension?"V9.1t adopted suspension":keyboardProfile?"V9.1t keyboard (V9.1r controls)":
            candidateCom?"V9.1t COM diagnostic (V9.1k controls)":"V9.1t dynamics (V9.1l controls)";

        private static void RunFlatDynamicsDiagnostic(bool candidateCom,bool keyboardProfile=false,bool verifyAdoptedSuspension=false)
        {
            string version=FlatDiagnosticVersion(verifyAdoptedSuspension,keyboardProfile,candidateCom);
            try
            {
                var source=SceneManager.GetActiveScene();
                if(!CanRun()||PilotManualDriveWindow.HasLiveSession||SceneManager.sceneCount!=1||source.isDirty||
                    !source.path.StartsWith("Assets/ProceduralPilotTests/Istanbul_Buildings_",StringComparison.Ordinal)||
                    !source.name.StartsWith("RoadRepairPilot_",StringComparison.Ordinal))
                    throw new InvalidOperationException("Open only a clean verified RoadRepairPilot in Edit Mode and close any manual session.");
                Action verify=ProceduralWorldGeneratorWindow.RequireWideDriveEvidence(source);
                if(verify==null)return;
                var root=source.GetRootGameObjects().Single(o=>o.name=="PW Physical Pilot - Neighborhood and Buildings");
                var roads=root.transform.Find("Roads and junction visuals");
                if(roads==null)throw new InvalidOperationException("Missing audited road visuals.");
                var asphalt=roads.GetComponentsInChildren<MeshCollider>(false).Where(c=>c.enabled&&c.name=="Asphalt"&&
                    c.gameObject.layer==LayerMask.NameToLayer("Road")&&c.sharedMesh!=null&&!c.convex).ToList();
                if(asphalt.Count==0)throw new InvalidOperationException("Missing audited asphalt settings.");
                var car=ReadVehicle();
                Debug.Log("[ProceduralWorld] "+version+" FLAT DYNAMICS DIAGNOSTIC START: four fresh native-wheel rigs, "+
                    (keyboardProfile?"20 km/h left/right turns and 40/65 km/h assisted slalom with gas held, release and brake; same default optional turn assist as interactive wide driving. ":"40/65 km/h, straight/coast versus slalom, then brake. ")+
                    (candidateCom?"Explicit COM candidate override: local y=0.35m. ":"Current serialized prefab COM; historical V9.1j baseline recorded in DEV_LOG. ")+
                    (verifyAdoptedSuspension?"Verify serialized .30 targets and .30m travel; no spring override. V9.1s temporary candidate and V9.1r .50 baseline are recorded in DEV_LOG. ":"")+
                    "Serialized suspension targets "+string.Join("/",car.target.Select(t=>t.ToString("F3")))+". "+
                    "Synthetic flat surface only; no city driving certification.");
                for(int caseIndex=0;caseIndex<4;caseIndex++)
                    RunIsolatedDynamics(source,root,car,null,asphalt,false,true,true,verify,caseIndex,candidateCom,keyboardProfile,verifyAdoptedSuspension);
                verify();
                Debug.Log("[ProceduralWorld] "+version+" FLAT DYNAMICS DIAGNOSTIC COMPLETE: four cases reported; inspect individual outcomes. Temporary scenes closed; source unchanged; Full Generate locked. Not a blanket PASS.");
            }
            catch(OperationCanceledException){Debug.Log("[ProceduralWorld] "+version+" dynamics diagnostic cancelled; inspect completed cases.");}
            catch(Exception ex){Debug.LogError("[ProceduralWorld] "+version+" DYNAMICS DIAGNOSTIC BLOCKED: "+ex.Message);Debug.LogException(ex);}
            finally{EditorUtility.ClearProgressBar();}
        }
        [MenuItem(DynamicsDiagnosticMenu,true)]
        private static bool CanDiagnoseWideDynamics()=>CanRun()&&!PilotManualDriveWindow.HasLiveSession;

        private static void RunIsolatedDynamics(Scene source,GameObject sourceRoot,Vehicle car,List<Vector3> path,List<MeshCollider> sourceAsphalt,bool loopTest,bool manualTest=false,bool wide=false,Action verifyEvidence=null,int diagnosticCase=-1,bool candidateCom=false,bool keyboardDiagnostic=false,bool verifyAdoptedSuspension=false)
        {
            bool diagnostic=diagnosticCase>=0;
            if(verifyAdoptedSuspension&&(!keyboardDiagnostic||!diagnostic||candidateCom))
                throw new InvalidOperationException("Adopted suspension verification is restricted to the current-COM keyboard flat diagnostic.");
            bool balancedKeyboard=wide&&manualTest&&(!diagnostic||keyboardDiagnostic);
            if(keyboardDiagnostic&&(!diagnostic||candidateCom))
                throw new InvalidOperationException("Keyboard verification requires current prefab COM and flat diagnostic.");
            if(candidateCom&&!diagnostic)throw new InvalidOperationException("COM candidate is diagnostic-only.");
            if(diagnostic&&(!wide||!manualTest||loopTest||diagnosticCase>3))
                throw new InvalidOperationException("Invalid flat dynamics diagnostic case.");
            if(loopTest&&manualTest)throw new InvalidOperationException("Choose either automated loop or manual drive.");
            if(wide&&verifyEvidence==null)throw new InvalidOperationException("Wide district evidence required.");
            verifyEvidence?.Invoke();
            Vector3 start=Vector3.zero,forward=Vector3.forward;
            if(!diagnostic&&!TryPilotStraight(path,out start,out forward))
                throw new InvalidOperationException("V7.6 physics test requires 45m verified straight route; no simulation performed.");
            if(source.isDirty||SceneManager.sceneCount!=1||SceneManager.GetActiveScene()!=source)
                throw new InvalidOperationException("Source pilot must remain the only clean active scene.");
            var sourceColliders=sourceRoot.GetComponentsInChildren<Collider>(false).Where(c=>c.enabled&&!c.isTrigger).ToList();
            var allSceneColliders=source.GetRootGameObjects().SelectMany(g=>g.GetComponentsInChildren<Collider>(false))
                .Where(c=>c.enabled&&!c.isTrigger).ToList();
            if(sourceColliders.Count==0||sourceColliders.Any(c=>c.attachedRigidbody!=null)||
                !new HashSet<Collider>(sourceColliders).SetEquals(allSceneColliders))
                throw new InvalidOperationException("Source pilot must contain only accounted static environment colliders.");
            if(Physics.gravity.y>=0f||Mathf.Abs(Physics.gravity.x)>.001f||Mathf.Abs(Physics.gravity.z)>.001f)
                throw new InvalidOperationException("Expected downward project gravity for upright Minivan test.");
            var prefab=AssetDatabase.LoadAssetAtPath<GameObject>(PrefabPath);
            var controller=prefab.GetComponent<CarController>();
            var settings=new SerializedObject(controller);
            // Current CarController.SetupRigidbody sets mass to 1500kg.
            // This native-component harness intentionally does not execute it.
            var centerOfMass=settings.FindProperty("centerOfMassOffset");
            var driveTrain=settings.FindProperty("driveTrain");
            if(centerOfMass==null||driveTrain==null||driveTrain.enumValueIndex!=0)
                throw new InvalidOperationException("Expected current AWD Minivan configuration.");
            Vector3 appliedCom=centerOfMass.vector3Value;
            if(candidateCom)
            {
                // One deliberately isolated variable: test a low COM inside
                // the original body without moving wheels or raising the rig.
                appliedCom.y=.35f;
                Vector3 comDelta=appliedCom-car.center;
                if(Mathf.Abs(comDelta.x)>=car.size.x*.5f||Mathf.Abs(comDelta.y)>=car.size.y*.5f||
                    Mathf.Abs(comDelta.z)>=car.size.z*.5f)
                    throw new InvalidOperationException("COM candidate must lie inside original body bounds.");
            }
            float motor=ReadFloat(settings,"motorTorque"),brake=ReadFloat(settings,"brakeTorque"),
                bias=ReadFloat(settings,"frontDriveBias"),steerLimit=ReadFloat(settings,"maxSteeringAngle"),
                ackermann=ReadFloat(settings,"ackermannSteerMultiplier");
            if(motor<=0f||brake<=0f||bias<=0f||bias>=1f||steerLimit<=0f)
                throw new InvalidOperationException("Invalid native test drivetrain settings.");
            var originalWheels=new[]{controller.frontLeftCollider,controller.frontRightCollider,
                controller.rearLeftCollider,controller.rearRightCollider};
            // V9.1s measured the temporary .30 target; V9.1t adopts it in
            // the prefab. All rigs now copy serialized springs without overrides.
            if(verifyAdoptedSuspension&&(car.target.Any(t=>Mathf.Abs(t-.30f)>.0001f)||
                car.travel.Any(t=>Mathf.Abs(t-.30f)>.0001f)))
                throw new InvalidOperationException("Expected adopted .30 target and .30m travel on all four Minivan wheels.");
            var stats=new DynamicStats();Scene staging=default,local=default;
            string result=null;bool sessionTransferred=false;Mesh diagnosticMesh=null;
            try
            {
                local=EditorSceneManager.NewPreviewScene();
                if(!local.IsValid()||!local.isLoaded)throw new InvalidOperationException("Could not create preview physics scene.");
                PhysicsScene physics=local.GetPhysicsScene();
                if(!physics.IsValid()||physics.Equals(Physics.defaultPhysicsScene)||physics.Equals(source.GetPhysicsScene()))
                    throw new InvalidOperationException("Editor did not supply a separate local PhysicsScene. No default/global simulation allowed.");
                // Objects are created in an owned temporary staging scene,
                // not in the saved source. Move before adding physics components.
                staging=EditorSceneManager.NewScene(NewSceneSetup.EmptyScene,NewSceneMode.Additive);
                if(!staging.IsValid()||!staging.isLoaded||staging==source||staging==local||
                    (SceneManager.GetActiveScene()!=staging&&!SceneManager.SetActiveScene(staging))||
                    SceneManager.GetActiveScene()!=staging||source.isDirty)
                    throw new InvalidOperationException("Could not activate clean temporary physics staging scene.");
                var copies=new Dictionary<Collider,Collider>();
                if(!diagnostic)
                    foreach(var c in sourceColliders)copies.Add(c,CloneStaticCollider(c,staging,local));
                var originalByCopy=copies.ToDictionary(x=>x.Value,x=>x.Key);
                string OriginalPath(Collider collider)
                {
                    if(!originalByCopy.TryGetValue(collider,out var original))return collider.name;
                    var names=new List<string>();
                    for(var t=original.transform;t!=null;t=t.parent)names.Add(t.name);
                    names.Reverse();return string.Join("/",names);
                }
                var asphalt=new List<MeshCollider>();
                if(diagnostic)
                {
                    // Owned synthetic flat pad, upward-facing triangles. Same
                    // road layer/material/filter settings, no saved asset.
                    var template=sourceAsphalt[0];
                    var pad=LocalObject(staging,local,"Synthetic flat dynamics asphalt");
                    pad.layer=template.gameObject.layer;
                    diagnosticMesh=new Mesh{name="Temporary flat dynamics pad",hideFlags=HideFlags.HideAndDontSave};
                    diagnosticMesh.vertices=new[]{new Vector3(-25f,.15f,-20f),new Vector3(-25f,.15f,300f),
                        new Vector3(25f,.15f,300f),new Vector3(25f,.15f,-20f)};
                    diagnosticMesh.triangles=new[]{0,1,2,0,2,3};
                    diagnosticMesh.RecalculateNormals();diagnosticMesh.RecalculateBounds();
                    var surfaceCollider=pad.AddComponent<MeshCollider>();
                    surfaceCollider.cookingOptions=template.cookingOptions;surfaceCollider.sharedMesh=diagnosticMesh;
                    CopyCommon(template,surfaceCollider);asphalt.Add(surfaceCollider);
                }
                else asphalt.AddRange(sourceAsphalt.Select(c=>(MeshCollider)copies[c]));
                var asphaltSet=new HashSet<Collider>(asphalt);
                Quaternion rotation=Quaternion.LookRotation(forward,Vector3.up);
                Physics.SyncTransforms();
                var surface=new float[4];
                for(int i=0;i<4;i++)
                {
                    Vector3 pos=start+rotation*new Vector3(car.wheels[i].x,0f,car.wheels[i].z);
                    if(!AsphaltHeight(asphalt,pos,out surface[i]))
                        throw new InvalidOperationException("Copied asphalt missing under starting wheel "+i);
                }
                if(!TryPilotSuspensionPose(surface,car.compressedContact,car.travel,car.target,out float nominal,out _,out _))
                    throw new InvalidOperationException("No nominal starting suspension pose.");
                var vehicle=LocalObject(staging,local,"Minivan native physics test rig");
                vehicle.layer=prefab.layer;
                vehicle.transform.SetPositionAndRotation(new Vector3(start.x,nominal,start.z),rotation);
                var body=vehicle.AddComponent<BoxCollider>();body.center=car.center;body.size=car.size;
                var rb=vehicle.AddComponent<Rigidbody>();rb.mass=TestMass;rb.useGravity=true;
                rb.centerOfMass=appliedCom;
                rb.linearDamping=.02f;rb.angularDamping=.4f;rb.sleepThreshold=0f;
                rb.collisionDetectionMode=CollisionDetectionMode.ContinuousDynamic;
                rb.interpolation=RigidbodyInterpolation.None;rb.maxAngularVelocity=30f;
                var wheels=new WheelCollider[4];
                for(int i=0;i<4;i++)
                {
                    var original=originalWheels[i];
                    var wheel=LocalObject(staging,local,"Wheel "+i);
                    wheel.layer=original.gameObject.layer;wheel.transform.SetParent(vehicle.transform,false);
                    wheel.transform.localRotation=Quaternion.Inverse(prefab.transform.rotation)*original.transform.rotation;
                    Vector3 position=prefab.transform.InverseTransformPoint(original.transform.position);
                    position.y+=car.compressedContact[i]-(car.wheels[i].y-original.radius);
                    wheel.transform.localPosition=position;
                    var wc=wheel.AddComponent<WheelCollider>();
                    wc.center=original.center;wc.radius=original.radius;wc.mass=original.mass;
                    wc.suspensionDistance=original.suspensionDistance;
                    wc.suspensionSpring=original.suspensionSpring;
                    wc.forceAppPointDistance=original.forceAppPointDistance;wc.wheelDampingRate=original.wheelDampingRate;
                    wc.forwardFriction=original.forwardFriction;wc.sidewaysFriction=original.sidewaysFriction;
                    CopyCommon(original,wc);wheels[i]=wc;
                }
                rb.centerOfMass=appliedCom;
                wheels[0].ResetSprungMasses();
                Physics.SyncTransforms();
                if(source.isDirty||staging.rootCount!=0||vehicle.scene!=local||
                    local.GetRootGameObjects().SelectMany(g=>g.GetComponentsInChildren<MonoBehaviour>(true)).Any()||
                    !physics.Equals(vehicle.scene.GetPhysicsScene()))
                    throw new InvalidOperationException("Physics isolation verification failed. No simulation started.");
                var contacts=new Collider[128];
                float sampledClearance=0f;
                var tracker=loopTest?new PilotLoopTracker(path):null;
                float rearZ=(car.wheels[2].z+car.wheels[3].z)*.5f;
                float originStation=0f;Vector3 lastPosition=rb.position;
                if(loopTest)
                {
                    tracker.Project(rb.position+rb.rotation*new Vector3(0f,0f,rearZ),true,out originStation);
                    stats.routeLength=tracker.Length;
                }
                void Sample(bool requireGround)
                {
                    int grounded=0;
                    foreach(var w in wheels)
                    {
                        if(w.GetGroundHit(out WheelHit hit))
                        {
                            if(hit.collider==null||!asphaltSet.Contains(hit.collider))
                            {
                                stats.lastGrounded=grounded;
                                throw new InvalidOperationException("Wheel contacted non-asphalt "+(hit.collider==null?"unknown":hit.collider.name));
                            }
                            grounded++;
                        }
                    }
                    stats.lastGrounded=grounded;
                    if(requireGround)
                    {
                        stats.groundSamples++;stats.groundedMin=Mathf.Min(stats.groundedMin,grounded);
                        if(grounded!=4)throw new InvalidOperationException("Lost four-wheel asphalt support ("+grounded+"/4).");
                    }
                    stats.maxSpeed=Mathf.Max(stats.maxSpeed,rb.linearVelocity.magnitude);
                    if(stats.phase=="straight acceleration"||stats.phase=="closed loop"||stats.phase=="manual drive")
                        stats.maxForwardSpeed=Mathf.Max(stats.maxForwardSpeed,Vector3.Dot(rb.linearVelocity,rb.rotation*Vector3.forward));
                    stats.maxTilt=Mathf.Max(stats.maxTilt,Vector3.Angle(rb.rotation*Vector3.up,Vector3.up));
                    Vector3 delta=rb.position-start;
                    float lateral;
                    if(loopTest)
                    {
                        Vector3 rear=rb.position+rb.rotation*new Vector3(0f,0f,rearZ);
                        float rearError=tracker.Project(rear,true,out float station);
                        float rootError=tracker.Project(rb.position,false,out _);
                        lateral=Mathf.Max(rearError,rootError);
                        stats.routeProgress=station-originStation;
                        if(stats.phase!="gravity settling")
                            stats.distance+=Vector2.Distance(XZ(rb.position),XZ(lastPosition));
                        lastPosition=rb.position;
                        Vector3 tangent=tracker.At(station+1f)-tracker.At(station);
                        if(Vector2.Angle(XZ(rb.rotation*Vector3.forward),XZ(tangent))>45f||
                            stats.routeProgress<-.5f||stats.routeProgress>stats.routeLength+10f)
                            throw new InvalidOperationException("Vehicle reversed or left bounded closed route.");
                    }
                    else if(manualTest&&stats.phase=="manual drive")
                    {
                        // Manual driving may use any represented road, not
                        // just the automated centerline loop. All actual
                        // contact, footprint, clearance and collision tests
                        // below remain mandatory; no open-road extrapolation.
                        lateral=0f;
                        stats.distance+=Vector2.Distance(XZ(rb.position),XZ(lastPosition));
                        lastPosition=rb.position;
                    }
                    else
                    {
                        stats.distance=Vector3.Dot(delta,forward);
                        lateral=Mathf.Abs(Vector3.Dot(delta,rotation*Vector3.right));
                    }
                    stats.maxLateral=Mathf.Max(stats.maxLateral,lateral);
                    if(lateral>1f||(!loopTest&&(!manualTest||stats.phase!="manual drive")&&
                        (stats.distance<-.5f||stats.distance>35f))||stats.maxTilt>15f)
                        throw new InvalidOperationException("Vehicle left bounded test corridor or exceeded tilt limit.");
                    float clearance=float.PositiveInfinity;
                    Vector3 minClearancePoint=default;
                    for(int z=-1;z<=1;z++)for(int x=-1;x<=1;x++)
                    {
                        Vector3 point=rb.position+rb.rotation*(car.center+new Vector3(x*car.size.x*.5f,-car.size.y*.5f,z*car.size.z*.5f));
                        if(!AsphaltHeight(asphalt,point,out float y))
                            throw new InvalidOperationException("Body footprint left copied asphalt at "+point.ToString("F3"));
                        float gap=point.y-y;
                        if(gap<clearance)minClearancePoint=point;
                        clearance=Mathf.Min(clearance,gap);
                    }
                    sampledClearance=clearance;stats.clearance=Mathf.Min(stats.clearance,clearance);
                    if(clearance<.01f)
                        throw new InvalidOperationException("Loaded body clearance below 0.010m: "+clearance.ToString(wide&&manualTest?"F6":"F3")+" m."+
                            (wide&&manualTest?" Lowest underside probe "+minClearancePoint.ToString("F4")+".":""));
                    int count=physics.OverlapBox(rb.position+rb.rotation*car.center,car.size*.5f,contacts,rb.rotation,~0,QueryTriggerInteraction.Ignore);
                    if(count==contacts.Length)throw new InvalidOperationException("Body overlap query overflow.");
                    for(int i=0;i<count;i++)
                        if(contacts[i]!=body&&!wheels.Contains(contacts[i] as WheelCollider))
                        {
                            string detail="";
                            if(wide&&manualTest&&stats.phase=="manual drive"&&contacts[i] is MeshCollider hitMesh)
                            {
                                try{detail="; V9.1n "+MeshBoxSeparationReport(hitMesh,rb.position+rb.rotation*car.center,car.size*.5f,rb.rotation);}
                                catch(Exception ex){detail="; mesh separation diagnostic unavailable: "+ex.Message;}
                            }
                            throw new InvalidOperationException("Body overlaps copied environment collider "+contacts[i].name+
                                "; source "+OriginalPath(contacts[i])+"; vehicle "+rb.position.ToString("F3")+
                                "; heading "+rb.rotation.eulerAngles.y.ToString("F2")+" deg; distance "+stats.distance.ToString("F2")+" m."+detail);
                        }
                }
                void Tick(bool grounded)
                {
                    physics.Simulate(Step);stats.steps++;
                    if(float.IsNaN(rb.position.y)||float.IsInfinity(rb.position.y))throw new InvalidOperationException("Invalid physics pose.");
                    Sample(grounded);
                    if(stats.steps%25==0&&EditorUtility.DisplayCancelableProgressBar("V7.6 isolated Minivan physics",
                        stats.Summary(),loopTest?Mathf.Clamp01(stats.routeProgress/stats.routeLength):Mathf.Clamp01(stats.steps/2500f)))
                        throw new OperationCanceledException();
                }
                stats.phase="gravity settling";
                foreach(var w in wheels){w.motorTorque=0f;w.brakeTorque=brake;w.steerAngle=0f;}
                for(int i=0;i<300;i++)
                {
                    Tick(i>=50);
                    bool stable=i>=50&&rb.linearVelocity.magnitude<.05f&&rb.angularVelocity.magnitude<.05f;
                    stats.stableSteps=stable?stats.stableSteps+1:0;
                    if(stats.stableSteps>=50)break;
                }
                if(stats.stableSteps<50)throw new InvalidOperationException("Minivan did not settle under gravity in six simulated seconds.");
                stats.settledClearance=sampledClearance;
                string suspensionReport=wide?"; V9.1t serialized suspension targets "+
                    string.Join("/",car.target.Select(t=>t.ToString("F3")))+
                    "; actual suspension targets "+string.Join("/",wheels.Select(w=>w.suspensionSpring.targetPosition.ToString("F3"))):"";
                if(manualTest)
                {
                    // Transfer only the owned preview PhysicsScene. Close
                    // staging and restore the saved source before the live
                    // editor window can receive any user input.
                    if(!SceneManager.SetActiveScene(source)||SceneManager.GetActiveScene()!=source||
                        !EditorSceneManager.CloseScene(staging,true)||SceneManager.sceneCount!=1||source.isDirty)
                        throw new InvalidOperationException("Could not restore clean source before manual session.");
                    staging=default;
                    stats.phase="manual drive";stats.distance=0f;lastPosition=rb.position;
                    float currentSteer=0f;
                    float steerRate=ReadFloat(settings,"steeringInputRate");
                    float coast=ReadFloat(settings,"coastBrakeTorque");
                    if(steerRate<=0f||coast<0f)
                        throw new InvalidOperationException("Invalid manual steering/coast settings.");
                    // Read only the existing production steering/anti-roll parameters.
                    // Never instantiate or execute CarController and its gameplay hooks.
                    float steerFall=steerRate,reduceStart=0f,reduceFull=1f,highFactor=1f,frontRoll=0f,rearRoll=0f,smoothedSteer=0f;
                    bool sensitive=false;
                    if(wide)
                    {
                        var sensitiveProperty=settings.FindProperty("speedSensitiveSteering");
                        if(sensitiveProperty==null)throw new InvalidOperationException("Missing production steering setting.");
                        sensitive=sensitiveProperty.boolValue;
                        steerFall=ReadFloat(settings,"steeringFallRate");
                        reduceStart=ReadFloat(settings,"steeringReductionStartSpeedKmh");
                        reduceFull=ReadFloat(settings,"steeringReductionFullSpeedKmh");
                        highFactor=ReadFloat(settings,"steeringAtHighSpeedFactor");
                        frontRoll=ReadFloat(settings,"frontAntiRollStiffness");
                        rearRoll=ReadFloat(settings,"rearAntiRollStiffness");
                        if(new[]{steerFall,reduceStart,reduceFull,highFactor,frontRoll,rearRoll}.Any(v=>float.IsNaN(v)||float.IsInfinity(v))||
                            steerFall<=0f||reduceStart<0f||reduceFull<=reduceStart||highFactor<=0f||highFactor>1f||frontRoll<0f||rearRoll<0f)
                            throw new InvalidOperationException("Invalid production steering/anti-roll settings.");
                    }
                    // Keep historical 0.25g COM experiments reproducible.
                    // The balanced keyboard profile scales the full input
                    // range by an intermediate nominal curvature envelope,
                    // rather than saturating small smoothed inputs at a cap.
                    // Nominal bicycle-model targets, not measured tire grip.
                    const float diagnosticLateralGravityFraction=.25f,keyboardLateralGravityFraction=.55f;
                    float manualSteerCap=steerLimit,lastManualSteerInput=0f,manualSpeedFactor=1f;
                    // Optional editor-only city turn aid. No route following,
                    // straight speed limit, direct velocity edit or guard bypass.
                    const float turnAssistTargetKmh=24f;
                    bool turnAssistEnabled=balancedKeyboard;
                    float lastAssistBrake=0f;
                    int assistBrakeSteps=0;
                    void ApplyManualAntiRoll(WheelCollider left,WheelCollider right,float stiffness)
                    {
                        // Shared center-aware extension with the runtime controller;
                        // original axle stiffness and force directions, no retuning.
                        if(stiffness<=0f)return;
                        bool lg=left.GetGroundHit(out WheelHit lh),rg=right.GetGroundHit(out WheelHit rh);
                        float lt=lg?Mathf.Clamp01(CarController.GetRawSuspensionExtension(left,lh.point)):1f;
                        float rt=rg?Mathf.Clamp01(CarController.GetRawSuspensionExtension(right,rh.point)):1f;
                        float force=(lt-rt)*stiffness;
                        if(lg)rb.AddForceAtPosition(left.transform.up*-force,left.transform.position,ForceMode.Force);
                        if(rg)rb.AddForceAtPosition(right.transform.up*force,right.transform.position,ForceMode.Force);
                    }
                    string ManualFailureState(float throttle,float steerInput,bool braking)
                    {
                        Vector3 up=rb.rotation*Vector3.up,bodyForward=rb.rotation*Vector3.forward,right=rb.rotation*Vector3.right;
                        var detail=new System.Text.StringBuilder();
                        detail.Append("; V9.1i failure pose ").Append(rb.position.ToString("F4"))
                            .Append("; exact recorded rotation ").Append(rb.rotation.ToString("F8"))
                            .Append("; heading ").Append(rb.rotation.eulerAngles.y.ToString("F2"))
                            .Append("; instantaneous speed ").Append((rb.linearVelocity.magnitude*3.6f).ToString("F3"))
                            .Append(" km/h; roll/pitch ").Append((Mathf.Atan2(right.y,up.y)*Mathf.Rad2Deg).ToString("F3"))
                            .Append("/").Append((Mathf.Asin(Mathf.Clamp(bodyForward.y,-1f,1f))*Mathf.Rad2Deg).ToString("F3"))
                            .Append(" deg; gas/steer/brake ").Append(throttle.ToString("F2")).Append("/").Append(steerInput.ToString("F2")).Append("/").Append(braking)
                            .Append("; steering profile ").Append(balancedKeyboard?"V9.1q balanced keyboard 0.55g":diagnostic?"historical 0.25g diagnostic":"small pilot")
                            .Append("; turn assist ").Append(turnAssistEnabled)
                            .Append("; assist brake per wheel ").Append(lastAssistBrake.ToString("F2")).Append(" Nm")
                            .Append("; assist brake steps ").Append(assistBrakeSteps)
                            .Append("; speed steering factor ").Append(manualSpeedFactor.ToString("F4"))
                            .Append("; requested steering cap ").Append(manualSteerCap.ToString("F3")).Append(" deg")
                            .Append("; actual FL/FR steer ").Append(wheels[0].steerAngle.ToString("F3")).Append("/").Append(wheels[1].steerAngle.ToString("F3"))
                            .Append("; distance ").Append(stats.distance.ToString("F3")).Append(" m");
                        for(int i=0;i<wheels.Length;i++)
                        {
                            var w=wheels[i];detail.Append("; ").Append(i==0?"FL":i==1?"FR":i==2?"RL":"RR");
                            if(w.GetGroundHit(out WheelHit hit))
                            {
                                float travel=CarController.GetRawSuspensionExtension(w,hit.point);
                                detail.Append(" extension(raw,center-aware)=").Append(travel.ToString("F4"))
                                    .Append(" load=").Append(hit.force.ToString("F1")).Append(" N")
                                    .Append(" contact=").Append(hit.point.ToString("F4"))
                                    .Append(" road=").Append(hit.collider!=null?OriginalPath(hit.collider):"unknown");
                            }
                            else detail.Append(" ungrounded");
                        }
                        return detail.ToString();
                    }
                    void ManualStep(float throttle,float steerInput,bool braking)
                    {
                        if(EditorApplication.isPlayingOrWillChangePlaymode||EditorApplication.isCompiling||
                            !source.IsValid()||!source.isLoaded||source.isDirty||SceneManager.sceneCount!=1||
                            SceneManager.GetActiveScene()!=source||!local.IsValid()||!physics.IsValid()||
                            physics.Equals(Physics.defaultPhysicsScene)||physics.Equals(source.GetPhysicsScene())||
                            vehicle==null||vehicle.scene!=local)
                            throw new InvalidOperationException("Manual drive isolation changed; stopping before next step.");
                        // Wide exploration uses the prefab's serialized AWD torque
                        // without the pilot's 10/5 km/h governor. The small pilot
                        // retains its validated low-speed control. Neither mode
                        // executes CarController or bypasses Sample's guards.
                        float torque,brakingTorque;
                        if(wide)
                        {
                            torque=braking?0f:motor*Mathf.Clamp01(throttle);
                            brakingTorque=braking?brake*.5f:throttle>.01f?0f:coast;
                        }
                        else
                        {
                            float speed=Vector3.Dot(rb.linearVelocity,rb.rotation*Vector3.forward);
                            float desiredSpeed=Mathf.Abs(steerInput)>.05f?5f/3.6f:TargetSpeed;
                            float error=desiredSpeed-speed;
                            torque=braking?0f:Mathf.Clamp(error*180f,0f,motor*.25f)*Mathf.Clamp01(throttle);
                            brakingTorque=braking?brake*.5f:
                                throttle>.01f?Mathf.Clamp(-error*300f,0f,brake*.25f):coast;
                        }
                        if(wide)
                        {
                            float target=Mathf.Clamp(steerInput,-1f,1f);
                            lastManualSteerInput=target;
                            float rate=Mathf.Abs(target)>Mathf.Abs(smoothedSteer)?steerRate:steerFall;
                            if(balancedKeyboard)
                            {
                                // Neutral is responsive; a held or reversed
                                // digital command ramps instead of snapping.
                                rate=Mathf.Abs(target)<.001f?Mathf.Max(steerFall,9f):Mathf.Min(steerRate,3f);
                            }
                            smoothedSteer=Mathf.MoveTowards(smoothedSteer,target,rate*Step);
                            float t=sensitive?Mathf.InverseLerp(reduceStart,reduceFull,rb.linearVelocity.magnitude*3.6f):0f;
                            float factor=Mathf.Lerp(1f,highFactor,t*t*(3f-2f*t));
                            manualSpeedFactor=factor;
                            currentSteer=steerLimit*smoothedSteer*factor;
                            float planarSpeedSquared=XZ(rb.linearVelocity).sqrMagnitude;
                            float lateralFraction=balancedKeyboard?keyboardLateralGravityFraction:diagnosticLateralGravityFraction;
                            manualSteerCap=planarSpeedSquared>.01f
                                ?Mathf.Min(steerLimit,Mathf.Atan(car.wheelbase*Mathf.Abs(Physics.gravity.y)*lateralFraction/planarSpeedSquared)*Mathf.Rad2Deg)
                                :steerLimit;
                            if(balancedKeyboard)
                            {
                                // Full smoothed input maps to the speed-based
                                // range; include Ackermann inside-wheel factor.
                                float baseLimit=Mathf.Min(steerLimit*factor,manualSteerCap/Mathf.Max(1f,ackermann));
                                currentSteer=baseLimit*smoothedSteer;
                            }
                            else currentSteer=Mathf.Clamp(currentSteer,-manualSteerCap,manualSteerCap);
                        }
                        else
                            currentSteer=Mathf.MoveTowards(currentSteer,Mathf.Clamp(steerInput,-1f,1f)*steerLimit,
                                steerRate*steerLimit*Step);
                        wheels[0].steerAngle=currentSteer<0f?Mathf.Max(-steerLimit,currentSteer*ackermann):currentSteer;
                        wheels[1].steerAngle=currentSteer>0f?Mathf.Min(steerLimit,currentSteer*ackermann):currentSteer;
                        if(wide)
                        {
                            wheels[0].steerAngle=Mathf.Clamp(wheels[0].steerAngle,-manualSteerCap,manualSteerCap);
                            wheels[1].steerAngle=Mathf.Clamp(wheels[1].steerAngle,-manualSteerCap,manualSteerCap);
                        }
                        lastAssistBrake=0f;
                        if(balancedKeyboard&&turnAssistEnabled&&!braking&&Mathf.Abs(lastManualSteerInput)>.001f)
                        {
                            float turnSpeedKmh=XZ(rb.linearVelocity).magnitude*3.6f;
                            float demand=Mathf.Clamp01(Mathf.Abs(smoothedSteer)*2f);
                            // Ease off propulsion between 20 and 24 km/h
                            // only while the user requests a turn.
                            torque*=1f-Mathf.Clamp01((turnSpeedKmh-20f)/4f)*demand;
                            // Bounded proportional native wheel braking.
                            // Steering response still follows actual speed.
                            lastAssistBrake=Mathf.Min(brake*.10f,
                                Mathf.Max(0f,(turnSpeedKmh-turnAssistTargetKmh)/3.6f)*90f)*demand;
                            if(lastAssistBrake>0f)
                            {
                                torque=0f;
                                brakingTorque=Mathf.Max(brakingTorque,lastAssistBrake);
                                assistBrakeSteps++;
                            }
                        }
                        stats.maxSteer=Mathf.Max(stats.maxSteer,Mathf.Max(Mathf.Abs(wheels[0].steerAngle),Mathf.Abs(wheels[1].steerAngle)));
                        for(int w=0;w<4;w++)
                        {
                            wheels[w].motorTorque=torque*(w<2?bias:1f-bias)*.5f;
                            wheels[w].brakeTorque=brakingTorque;
                        }
                        if(wide)
                        {
                            ApplyManualAntiRoll(wheels[0],wheels[1],frontRoll);
                            ApplyManualAntiRoll(wheels[2],wheels[3],rearRoll);
                        }
                        physics.Simulate(Step);stats.steps++;
                        if(float.IsNaN(rb.position.y)||float.IsInfinity(rb.position.y))
                            throw new InvalidOperationException("Invalid manual physics pose.");
                        try{Sample(true);}
                        catch(InvalidOperationException ex) when(wide)
                        {
                            throw new InvalidOperationException(ex.Message+ManualFailureState(throttle,steerInput,braking),ex);
                        }
                    }
                    if(diagnostic)
                    {
                        bool keyboardTurn=keyboardDiagnostic&&diagnosticCase<2;
                        float targetKmh=keyboardDiagnostic?(keyboardTurn?20f:diagnosticCase==2?40f:65f):diagnosticCase<2?40f:65f;
                        bool slalom=keyboardDiagnostic?!keyboardTurn:diagnosticCase%2==1;
                        string label=keyboardDiagnostic?(keyboardTurn?(diagnosticCase==0?"TURN_LEFT_20":"TURN_RIGHT_20"):
                            "ASSISTED_SLALOM_BRAKE_"+targetKmh.ToString("F0")):(slalom?"SLALOM_BRAKE":"STRAIGHT_BRAKE")+"_"+targetKmh.ToString("F0");
                        string diagnosticVersion=FlatDiagnosticVersion(verifyAdoptedSuspension,keyboardDiagnostic,candidateCom);
                        string comReport="; prefab COM "+centerOfMass.vector3Value.ToString("F4")+
                            "; applied COM "+rb.centerOfMass.ToString("F4")+
                            "; settled world COM "+rb.worldCenterOfMass.ToString("F4")+
                            "; settled COM above flat asphalt "+(rb.worldCenterOfMass.y-.15f).ToString("F6")+" m"+
                            "; prefab suspension targets "+string.Join("/",car.target.Select(t=>t.ToString("F3")))+
                            "; actual suspension targets "+string.Join("/",wheels.Select(w=>w.suspensionSpring.targetPosition.ToString("F3")))+
                            "; settled raw extensions "+string.Join("/",wheels.Select(w=>w.GetGroundHit(out WheelHit hit)?
                                CarController.GetRawSuspensionExtension(w,hit.point).ToString("F6"):"ungrounded"));
                        string stage="acceleration";
                        float stageMin=float.PositiveInfinity,stageStart=stats.distance,diagnosticBrakingStart=-1f;
                        var stageReports=new List<string>();
                        int diagnosticSteps=0;
                        float keyboardYawDelta=float.NaN,keyboardReleaseAngle=float.NaN,keyboardSpeedBefore=float.NaN,keyboardSpeedAfter=float.NaN;
                        float lastGas=0f,lastSteer=0f;bool lastBrake=false;
                        void MeasureStep(float gas,float steer,bool braking)
                        {
                            if(diagnosticSteps++%50==0&&EditorUtility.DisplayCancelableProgressBar(diagnosticVersion+" flat dynamics diagnostic",
                                label+" / "+stage,Mathf.Clamp01((diagnosticCase+Mathf.Min(.99f,diagnosticSteps/2000f))/4f)))
                                throw new OperationCanceledException();
                            lastGas=gas;lastSteer=steer;lastBrake=braking;
                            ManualStep(gas,steer,braking);
                            stageMin=Mathf.Min(stageMin,sampledClearance);
                        }
                        void RecordStage()
                        {
                            stageReports.Add(stage+" min clearance "+(float.IsPositiveInfinity(stageMin)?"unmeasured":stageMin.ToString("F6")+" m")+
                                ", distance "+(stats.distance-stageStart).ToString("F2")+" m, "+ManualFailureState(lastGas,lastSteer,lastBrake).Replace("V9.1i failure pose","phase end pose"));
                        }
                        void BeginStage(string name)
                        {
                            RecordStage();stage=name;stageMin=float.PositiveInfinity;stageStart=stats.distance;
                        }
                        string Measurement(float value)=>float.IsNaN(value)?"unmeasured":value.ToString("F3");
                        string outcome="COMPLETE";
                        string reason="";
                        try
                        {
                            for(int i=0;i<750&&rb.linearVelocity.magnitude*3.6f<targetKmh;i++)MeasureStep(1f,0f,false);
                            if(rb.linearVelocity.magnitude*3.6f<targetKmh)
                                throw new InvalidOperationException("Target speed not reached within 15 simulated seconds.");
                            if(keyboardDiagnostic)
                            {
                                BeginStage(keyboardTurn?"low speed turn":"assisted slalom, gas held");
                                keyboardSpeedBefore=XZ(rb.linearVelocity).magnitude*3.6f;
                                float initialHeading=rb.rotation.eulerAngles.y;
                                float direction=diagnosticCase==0?-1f:1f;
                                for(int i=0;i<60;i++)
                                {
                                    float steer=keyboardTurn?direction:(i<15||i>=45?1f:-1f);
                                    MeasureStep(keyboardTurn?0f:1f,steer,false);
                                }
                                keyboardYawDelta=Mathf.DeltaAngle(initialHeading,rb.rotation.eulerAngles.y);
                                keyboardSpeedAfter=XZ(rb.linearVelocity).magnitude*3.6f;
                                if(!keyboardTurn&&(assistBrakeSteps==0||keyboardSpeedBefore-keyboardSpeedAfter<2f))
                                    throw new InvalidOperationException("Turn assist did not demonstrate braking and at least 2 km/h speed reduction during powered slalom.");
                                if(keyboardTurn&&keyboardYawDelta*direction<15f)
                                    throw new InvalidOperationException("Low-speed turn did not achieve 15 degrees of requested heading change.");
                                BeginStage("steering release");
                                for(int i=0;i<16;i++)MeasureStep(0f,0f,false);
                                keyboardReleaseAngle=Mathf.Max(Mathf.Abs(wheels[0].steerAngle),Mathf.Abs(wheels[1].steerAngle));
                                if(keyboardReleaseAngle>.1f)
                                    throw new InvalidOperationException("Front steering did not return within 0.1 degrees of center after 0.32s release.");
                            }
                            else
                            {
                                BeginStage(slalom?"slalom coast":"straight coast");
                                for(int i=0;i<60;i++)
                                {
                                    float steer=slalom?(i<15||i>=45?1f:-1f):0f;
                                    MeasureStep(0f,steer,false);
                                }
                            }
                            BeginStage("braking");diagnosticBrakingStart=stats.distance;
                            int stable=0;
                            for(int i=0;i<600;i++)
                            {
                                MeasureStep(0f,!keyboardDiagnostic&&slalom&&i<10?1f:0f,true);
                                stable=rb.linearVelocity.magnitude<.15f&&rb.angularVelocity.magnitude<.1f?stable+1:0;
                                if(stable>=25)break;
                            }
                            if(stable<25)throw new InvalidOperationException("Vehicle did not settle within bounded braking interval.");
                            RecordStage();
                        }
                        catch(InvalidOperationException ex)
                        {
                            outcome="STOPPED";reason="; failed phase "+stage+"; "+ex.Message;
                        }
                        Debug.Log("[ProceduralWorld] "+diagnosticVersion+" FLAT DYNAMICS CASE "+outcome+": "+label+"; "+stats.Summary()+comReport+
                            (keyboardDiagnostic?"; signed maneuver heading change "+Measurement(keyboardYawDelta)+
                                " deg; maneuver speed before/after "+Measurement(keyboardSpeedBefore)+"/"+Measurement(keyboardSpeedAfter)+
                                " km/h; assist brake steps "+assistBrakeSteps+"; post-release front angle "+Measurement(keyboardReleaseAngle)+" deg":"")+
                            "; settled clearance "+stats.settledClearance.ToString("F6")+" m; braking distance "+
                            (diagnosticBrakingStart<0f?"not reached":(stats.distance-diagnosticBrakingStart).ToString("F3")+" m")+
                            "; completed phase snapshots: "+string.Join(" | ",stageReports)+
                            "; last completed-step phase minimum "+(float.IsPositiveInfinity(stageMin)?"unmeasured":stageMin.ToString("F6")+" m")+reason+
                            ". Synthetic flat pad; cleanup follows; no city or gameplay PASS.");
                        return;
                    }
                    string ManualReport()=>"Speed "+(rb.linearVelocity.magnitude*3.6f).ToString("F1")+" km/h | "+
                        "distance "+stats.distance.ToString("F1")+" m | clearance "+sampledClearance.ToString("F3")+
                        " m | last sampled asphalt wheels "+stats.lastGrounded+"/4\n"+stats.Summary()+
                        ", peak steering "+stats.maxSteer.ToString("F1")+" deg"+
                        (wide?"\nV9.1r balanced keyboard; turn assist "+(turnAssistEnabled?"ON":"OFF")+
                            " | assist brake "+lastAssistBrake.ToString("F0")+" Nm/wheel | input "+lastManualSteerInput.ToString("F2")+
                            " | front L/R "+wheels[0].steerAngle.ToString("F1")+"/"+wheels[1].steerAngle.ToString("F1")+" deg | cap "+manualSteerCap.ToString("F1")+" deg":"");
                    void CloseManual()
                    {
                        if(local.IsValid()&&!EditorSceneManager.ClosePreviewScene(local))
                            throw new InvalidOperationException("Could not close manual physics preview scene. Restart the editor without saving temporary changes.");
                        local=default;
                        verifyEvidence?.Invoke();
                        Debug.Log((wide?"[ProceduralWorld] V9.1 WIDE MANUAL DRIVE SESSION ENDED: ":"[ProceduralWorld] V7.8 MANUAL DRIVE SESSION ENDED: ")+source.path+"; "+stats.Summary()+
                            ", peak steering "+stats.maxSteer.ToString("F1")+" deg; assist brake steps "+assistBrakeSteps+suspensionReport+"; temporary preview closed. "+
                            "Source still clean: "+(source.IsValid()&&source.isLoaded&&!source.isDirty)+
                            ". No automated manual-driving PASS, no scene save by tool.");
                    }
                    PilotManualDriveWindow.OpenSession(source,rb,wheels,car.center,car.size,path,ManualStep,ManualReport,CloseManual,wide,
                        wide?(Action<bool>)(enabled=>turnAssistEnabled=enabled):null);
                    sessionTransferred=true;
                    Debug.Log((wide?"[ProceduralWorld] V9.1 WIDE MANUAL DRIVE READY: ":"[ProceduralWorld] V7.8 MANUAL DRIVE READY: ")+source.path+
                        "; settled native 1500kg rig, clearance "+stats.settledClearance.ToString("F3")+
                        " m"+suspensionReport+"; temporary local physics; manual W/A/D, S/Space brake."+
                        (wide?" V9.1r assisted keyboard exploration: serialized local COM "+rb.centerOfMass.ToString("F4")+"; balanced 0.55g profile, optional turn assist defaults ON (24 km/h target only during steering input); no straight speed governor; all physical guards active.":"")+
                        " No Play Mode, no CarController or save initialization.");
                    return;
                }
                if(loopTest)
                {
                    originStation=tracker.Progress;stats.routeProgress=0f;
                    stats.phase="closed loop";
                    // Wide lap only: larger bounded time budget, same physical and speed guards.
                    int maxSteps=wide?Mathf.Clamp(Mathf.CeilToInt(stats.routeLength/(1.15f*Step))+1500,24000,60000):24000;
                    for(int i=0;i<maxSteps&&stats.routeProgress<stats.routeLength;i++)
                    {
                        float station=tracker.Progress;
                        bool curve=tracker.CurveAhead(station);
                        float target=curve?5f/3.6f:TargetSpeed;
                        if(curve)stats.curveSteps++;
                        float error=target-Vector3.Dot(rb.linearVelocity,rb.rotation*Vector3.forward);
                        float torque=Mathf.Clamp(error*180f,0f,motor*.25f);
                        float brakeTorque=Mathf.Clamp(-error*300f,0f,brake*.25f);
                        Vector3 rear=rb.position+rb.rotation*new Vector3(0f,0f,rearZ);
                        Vector3 aim=tracker.At(station+2.5f);
                        Vector3 localAim=Quaternion.Inverse(rb.rotation)*(aim-rear);
                        float curvature=2f*localAim.x/Mathf.Max(.01f,localAim.x*localAim.x+localAim.z*localAim.z);
                        float requested=Mathf.Atan(car.wheelbase*curvature)*Mathf.Rad2Deg;
                        // Bound by actual prefab steering limit; no pose
                        // teleport, forced path velocity or extra grip.
                        float steer=Mathf.Clamp(requested,-steerLimit,steerLimit);
                        wheels[0].steerAngle=steer<0f?Mathf.Max(-steerLimit,steer*ackermann):steer;
                        wheels[1].steerAngle=steer>0f?Mathf.Min(steerLimit,steer*ackermann):steer;
                        stats.maxSteer=Mathf.Max(stats.maxSteer,Mathf.Max(Mathf.Abs(wheels[0].steerAngle),Mathf.Abs(wheels[1].steerAngle)));
                        for(int w=0;w<4;w++){wheels[w].motorTorque=torque*(w<2?bias:1f-bias)*.5f;wheels[w].brakeTorque=brakeTorque;}
                        Tick(true);
                    }
                    if(stats.routeProgress<stats.routeLength||stats.curveSteps==0||stats.maxForwardSpeed<2f||
                        stats.distance<stats.routeLength-2f)
                        throw new InvalidOperationException("Minivan failed to complete one bounded physical lap.");
                }
                else
                {
                stats.phase="straight acceleration";
                for(int i=0;i<1500&&stats.distance<20f;i++)
                {
                    float speed=Vector3.Dot(rb.linearVelocity,forward);
                    float error=TargetSpeed-speed;
                    // Bounded test harness only: no gameplay input, steering
                    // assists, downforce, fuel or CarController FixedUpdate.
                    float torque=Mathf.Clamp(error*180f,0f,motor*.25f);
                    float brakeTorque=Mathf.Clamp(-error*300f,0f,brake*.25f);
                    float lateral=Vector3.Dot(rb.position-start,rotation*Vector3.right);
                    float yaw=Vector3.SignedAngle(rb.rotation*Vector3.forward,forward,Vector3.up);
                    float steer=Mathf.Clamp(yaw*.7f-lateral*8f,-Mathf.Min(steerLimit,12f),Mathf.Min(steerLimit,12f));
                    wheels[0].steerAngle=steer<0f?steer*ackermann:steer;
                    wheels[1].steerAngle=steer>0f?steer*ackermann:steer;
                    for(int w=0;w<4;w++){wheels[w].motorTorque=torque*(w<2?bias:1f-bias)*.5f;wheels[w].brakeTorque=brakeTorque;}
                    Tick(true);
                }
                if(stats.distance<20f||stats.maxForwardSpeed<2f)throw new InvalidOperationException("Minivan failed to accelerate/cover 20m.");
                }
                stats.phase="braking";float brakingStart=stats.distance;stats.stableSteps=0;
                foreach(var w in wheels){w.motorTorque=0f;w.brakeTorque=brake*.5f;w.steerAngle=0f;}
                for(int i=0;i<400;i++)
                {
                    Tick(true);
                    stats.stableSteps=rb.linearVelocity.magnitude<.05f&&rb.angularVelocity.magnitude<.05f?stats.stableSteps+1:0;
                    if(stats.stableSteps>=25)break;
                }
                stats.stopDistance=stats.distance-brakingStart;
                if(stats.stableSteps<25||stats.stopDistance<-.1f||stats.stopDistance>10f)
                    throw new InvalidOperationException("Minivan failed bounded braking and stop.");
                if(source.isDirty||source.GetPhysicsScene().Equals(physics))throw new InvalidOperationException("Source isolation changed during test.");
                result="[ProceduralWorld] "+(wide?"V9.1 WIDE MINIVAN ISOLATED CLOSED LOOP PHYSICS PASS: ":loopTest?"V7.7 MINIVAN ISOLATED CLOSED LOOP PHYSICS PASS: ":"V7.6 MINIVAN ISOLATED STRAIGHT PHYSICS PASS: ")+source.path+
                    "; native wheel rig "+TestMass.ToString("F0")+" kg, original spring/damper/friction, copied static colliders "+copies.Count+
                    "; "+stats.Summary()+(wide?"; serialized local COM "+rb.centerOfMass.ToString("F4")+suspensionReport:"")+", forward speed peak "+(stats.maxForwardSpeed*3.6f).ToString("F2")+
                    " km/h, settled clearance "+stats.settledClearance.ToString("F3")+" m, braking distance "+
                    stats.stopDistance.ToString("F2")+" m; "+(loopTest?
                    "Actual isolated native-wheel closed lap and stop; low-speed centerline test only. No CarController update, cargo, lane routing, user driving or traffic certification.":
                    "Actual simulated acceleration and stop only. No CarController update, cargo, full loop, user driving or traffic certification.");
            }
            catch(OperationCanceledException){throw;}
            catch(Exception ex){throw new InvalidOperationException((wide?(manualTest?"V9.1 WIDE MANUAL DRIVE SETUP BLOCKED: ":"V9.1 WIDE MINIVAN PHYSICS BLOCKED: "):manualTest?"V7.8 MANUAL DRIVE SETUP BLOCKED: ":
                loopTest?"V7.7 MINIVAN ISOLATED CLOSED LOOP PHYSICS BLOCKED: ":
                "V7.6 MINIVAN ISOLATED PHYSICS BLOCKED: ")+stats.Summary()+"; "+ex.Message,ex);}
            finally
            {
                // Never save these temporary scenes or enter Play Mode.
                // Do not clear source dirty state or alter global physics.
                bool closed=true;
                if(!sessionTransferred&&local.IsValid()&&!EditorSceneManager.ClosePreviewScene(local))
                {closed=false;Debug.LogError("[ProceduralWorld] Could not close temporary physics preview scene.");}
                if(closed&&diagnosticMesh!=null)UnityEngine.Object.DestroyImmediate(diagnosticMesh);
                if(staging.IsValid()&&staging.isLoaded)
                {
                    if(SceneManager.GetActiveScene()!=source)SceneManager.SetActiveScene(source);
                    if(!EditorSceneManager.CloseScene(staging,true))
                    {closed=false;Debug.LogError("[ProceduralWorld] Could not close temporary staging scene.");}
                }
                if(!closed||source.isDirty||SceneManager.GetActiveScene()!=source||SceneManager.sceneCount!=1)
                    throw new InvalidOperationException("Physics test cleanup did not restore the original clean source scene. Do not save unexpected changes.");
                if(!sessionTransferred)verifyEvidence?.Invoke();
            }
            if(result!=null)Debug.Log(result+" Temporary scenes closed; source unchanged, no Play Mode or save changes."+(wide?" Full Generate locked.":""));
        }
    }
}

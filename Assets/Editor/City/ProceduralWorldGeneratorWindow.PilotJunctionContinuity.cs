using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using TrafficSystem.Spline;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object=UnityEngine.Object;

namespace DeliveryDriver.EditorTools
{
    public sealed partial class ProceduralWorldGeneratorWindow
    {
        [Serializable] private sealed class JunctionMeshProof
        {
            public string owner,child,mesh,sha256;
        }
        [Serializable] private sealed class JunctionSurfaceProof
        {
            public string node,owner,child;
            public Vector3 a,b,c;
        }
        private sealed class JunctionAppend
        {
            public Transform surface;
            public List<JunctionSurfaceProof> triangles=new List<JunctionSurfaceProof>();
        }

        [MenuItem("Tools/Delivery Driver/City/Repair Wide Junction Continuity",false,24)]
        private static void RunJunctionContinuity()
        {
            try{BuildJunctionContinuity();}
            catch(OperationCanceledException){Debug.Log("[ProceduralWorld] V9.1d junction continuity cancelled.");}
            catch(Exception ex){Debug.LogError("[ProceduralWorld] V9.1f JUNCTION CONTINUITY BLOCKED: "+ex.Message);Debug.LogException(ex);}
            finally{EditorUtility.ClearProgressBar();}
        }

        private static Transform JunctionRoadRoot(GameObject root)=>root.transform.Find("Roads and junction visuals")??
            throw new InvalidOperationException("Missing road visual root.");

        private static MeshCollider JunctionSurface(Transform t)
        {
            var f=t?.GetComponent<MeshFilter>();var c=t?.GetComponent<MeshCollider>();
            if(f==null||c==null||!c.enabled||c.isTrigger||c.convex||!t.gameObject.activeInHierarchy||
                c.sharedMesh==null||f.sharedMesh!=c.sharedMesh)
                throw new InvalidOperationException("Invalid physical road surface: "+(t==null?"missing":t.parent.name+"/"+t.name));
            return c;
        }

        private static IEnumerable<(Transform surface,RoadIntersection node)> JunctionCurbs(GameObject root,SplineRoad[] roads)
        {
            var roadRoot=JunctionRoadRoot(root);
            foreach(var road in roads)
            foreach(var node in new[]{road.startIntersection,road.endIntersection}.Distinct())
                if(node.connectedRoads.Count>=2)yield return (road.transform.Find("Sidewalks"),node);
            foreach(var node in roads.SelectMany(r=>new[]{r.startIntersection,r.endIntersection}).Distinct().Where(n=>n.connectedRoads.Count>=3))
                yield return (roadRoot.Find("Intersection_"+node.name+"/SidewalkBase"),node);
        }

        private static CurbCutter[] JunctionAsphaltCuts(GameObject root,RoadIntersection n)
        {
            var cuts=n.connectedRoads.SelectMany(r=>JunctionCutters(r.transform.Find("Asphalt"),n)).ToList();
            if(n.connectedRoads.Count>=3)
                cuts.AddRange(JunctionCutters(JunctionRoadRoot(root).Find("Intersection_"+n.name+"/Asphalt"),n));
            return cuts.ToArray();
        }

        private static List<Rect> JunctionProtectedPaths(GameObject root)
        {
            var names=new[]{"Pedestrian approaches - verified local mesh","V8.2 Supplemental pedestrian approaches",
                "V8.4 Physical court axes and branches","V8.5 Neighborhood pedestrian axes and branches","V8.6 Oriented urban pedestrian axes and branches",
                "V8.7 Direct residential court links","V8.9 Mixed use pedestrian approaches"};
            return names.SelectMany(n=>{
                var t=root.transform.Find(n)??throw new InvalidOperationException("Missing protected path group "+n);
                return t.Cast<Transform>().Select(child=>InfillPad(InfillBounds(DistrictPath(child).bounds),.05f));
            }).ToList();
        }

        // Actual existing mesh row at a degree-two endpoint. Use referenced
        // vertices only; fail closed rather than guessing a seam position.
        private static Vector3 JunctionMouthVertex(Transform surface,Vector3 expected)
        {
            var mesh=JunctionSurface(surface).sharedMesh;
            var vertices=mesh.vertices;
            var actual=mesh.triangles.Distinct().Select(i=>surface.TransformPoint(vertices[i]))
                .OrderBy(v=>(v-expected).sqrMagnitude).First();
            if(Vector3.Distance(expected,actual)>.025f)
                throw new InvalidOperationException("Could not match actual road mouth at "+surface.parent.name+"/"+surface.name+
                    "; expected "+expected.ToString("F3")+", nearest "+actual.ToString("F3"));
            return actual;
        }
        private static Vector3 JunctionDirection(SplineRoad r,RoadIntersection n)
        {
            bool start=r.startIntersection==n;
            if(!start&&r.endIntersection!=n)throw new InvalidOperationException("Invalid junction membership.");
            var a=r.GetControlPoint(start?0:r.ControlPointCount-1);
            var b=r.GetControlPoint(start?1:r.ControlPointCount-2);
            var dir=b-a;dir.y=0;
            if(dir.sqrMagnitude<.0001f||Vector3.Distance(a,n.transform.position)>.025f)
                throw new InvalidOperationException("Invalid degree-two mouth direction at "+n.name);
            return dir.normalized;
        }

        private static float JunctionProjectedArea(Vector3 a,Vector3 b,Vector3 c)=>
            Mathf.Abs(CurbCross(PilotXZ(b-a),PilotXZ(c-a)))*.5f;

        private static void JunctionCheckPatch(Vector3 a,Vector3 b,Vector3 c,TerrainCollider terrain,Rect[] obstacles,string node)
        {
            if(JunctionProjectedArea(a,b,c)<.0001f)return;
            var bounds=PilotBox(new[]{PilotXZ(a),PilotXZ(b),PilotXZ(c)});
            if(obstacles.Any(r=>InfillTouch(r,bounds)&&PilotTriangleOverlapsRect(PilotXZ(a),PilotXZ(b),PilotXZ(c),r)))
                throw new InvalidOperationException("Corner patch conflicts with retained non-road geometry at "+node);
            if(PilotTriangleGrade(a,b,c)>.35f)
                throw new InvalidOperationException("Corner patch exceeds 35% local surface grade at "+node+
                    "; measured "+(PilotTriangleGrade(a,b,c)*100f).ToString("F2")+"%; vertices "+
                    a.ToString("F4")+" / "+b.ToString("F4")+" / "+c.ToString("F4"));
            int steps=Mathf.Max(1,Mathf.CeilToInt(Mathf.Max(Vector3.Distance(a,b),Mathf.Max(Vector3.Distance(b,c),Vector3.Distance(c,a)))/.5f));
            for(int i=0;i<=steps;i++)for(int j=0;j<=steps-i;j++)
            {
                Vector3 q=a+(b-a)*(i/(float)steps)+(c-a)*(j/(float)steps);
                if(!PilotSurfaceRay(terrain,PilotXZ(q),q.y,out float y)||q.y<y-.001f||q.y-y>.5f)
                    throw new InvalidOperationException("Corner patch unsupported by terrain at "+node+" "+q.ToString("F3"));
            }
        }

        private static void JunctionAddTriangle(Dictionary<Transform,JunctionAppend> appends,Transform surface,RoadIntersection node,
            Vector3 a,Vector3 b,Vector3 c,TerrainCollider terrain,Rect[] obstacles)
        {
            if(JunctionProjectedArea(a,b,c)<.0001f)return;
            if(surface.name=="Asphalt"&&PilotTriangleGrade(a,b,c)>.15f)
                throw new InvalidOperationException("Asphalt corner exceeds 15% grade at "+node.name);
            JunctionCheckPatch(a,b,c,terrain,obstacles,node.name);
            if(Vector3.Cross(b-a,c-a).y<0){var t=b;b=c;c=t;}
            if(!appends.TryGetValue(surface,out var edit)){edit=new JunctionAppend{surface=surface};appends.Add(surface,edit);}
            edit.triangles.Add(new JunctionSurfaceProof{node=node.name,owner=surface.parent.name,child=surface.name,a=a,b=b,c=c});
        }

        private static List<List<CurbVertex>> JunctionUncovered(Vector3 a,Vector3 b,Vector3 c,CurbCutter[] cuts)
        {
            var pieces=new List<List<CurbVertex>>{new List<CurbVertex>{new CurbVertex{p=a},new CurbVertex{p=b},new CurbVertex{p=c}}};
            foreach(var cut in cuts)
            {
                var next=new List<List<CurbVertex>>();
                foreach(var p in pieces)
                    if(CurbSubtract(p,cut,out var outside,out _))next.AddRange(outside);else next.Add(p);
                pieces=next;
                if(pieces.Count>256)throw new InvalidOperationException("Corner patch fragmentation limit.");
                if(pieces.Count==0)break;
            }
            return pieces;
        }

        private static Dictionary<Transform,JunctionAppend> PlanJunctionCorners(GameObject root,SplineRoad[] roads,RoadRepairReport report)
        {
            var result=new Dictionary<Transform,JunctionAppend>();
            var roadRoot=JunctionRoadRoot(root);
            var terrain=root.GetComponentsInChildren<TerrainCollider>(false).Single();
            var obstacles=root.GetComponentsInChildren<Collider>(false)
                .Where(c=>c.enabled&&c!=terrain&&!c.transform.IsChildOf(roadRoot))
                .Select(c=>InfillPad(InfillBounds(c.bounds),.025f)).ToArray();
            var nodes=roads.SelectMany(r=>new[]{r.startIntersection,r.endIntersection}).Distinct()
                .Where(n=>n.connectedRoads.Count==2).OrderBy(n=>n.name,StringComparer.Ordinal).ToArray();
            var rejected=new List<string>();
            foreach(var node in nodes)
            {
                try
                {
                var pair=node.connectedRoads.OrderBy(r=>r.name,StringComparer.Ordinal).ToArray();
                var d=new[]{JunctionDirection(pair[0],node),JunctionDirection(pair[1],node)};
                float dot=Vector3.Dot(d[0],d[1]);
                if(dot<-.99999f)continue; // straight shared cross-section, no wedge
                if(dot>.98f)throw new InvalidOperationException("Near-reversing road corner requires redesign: "+node.name);
                var asphalt=pair.Select(r=>r.transform.Find("Asphalt")).ToArray();
                var curb=pair.Select(r=>r.transform.Find("Sidewalks")).ToArray();
                var middle=node.transform.position+Vector3.up*.03f;
                var outer=new Vector3[2];var sidewalkRows=new Vector3[2][];
                for(int i=0;i<2;i++)
                {
                    Vector3 side=Vector3.Cross(Vector3.up,d[i]).normalized;
                    if(Vector3.Dot(side,d[1-i])>0f)side=-side;
                    outer[i]=JunctionMouthVertex(asphalt[i],middle+side*4.25f);
                    sidewalkRows[i]=new Vector3[4];
                    for(int j=0;j<4;j++)
                    {
                        float offset=2.2f*j/3f;
                        float lift=Mathf.SmoothStep(0f,.15f,Mathf.Clamp01(offset/.25f));
                        sidewalkRows[i][j]=JunctionMouthVertex(curb[i],middle+side*(4.25f+offset)+Vector3.up*lift);
                    }
                }
                middle=JunctionMouthVertex(asphalt[0],middle);
                var middleOther=JunctionMouthVertex(asphalt[1],middle);
                if(Vector3.Distance(middle,middleOther)>.005f)throw new InvalidOperationException("Road center seam differs at "+node.name);
                if(JunctionProjectedArea(middle,outer[0],outer[1])<.001f)continue;
                var cuts=JunctionAsphaltCuts(root,node);
                // Check nearby foreign road and sidewalk geometry, not their long
                // overall road AABBs. Do not extend an existing corner into
                // a different road or intersection.
                var owned=new HashSet<Transform>(asphalt.Concat(curb));
                var foreign=roadRoot.GetComponentsInChildren<MeshCollider>(false)
                    .Where(c=>c.enabled&&(c.name=="Asphalt"||c.name=="Sidewalks"||c.name=="SidewalkBase")&&
                        !owned.Contains(c.transform)&&
                        InfillTouch(InfillBounds(c.bounds),new Rect(middle.x-7f,middle.z-7f,14f,14f)))
                    .SelectMany(c=>JunctionCutters(c.transform,node)).ToArray();
                void CheckForeign(Vector3 a,Vector3 b,Vector3 c)
                {
                    var polygon=new List<CurbVertex>{new CurbVertex{p=a},new CurbVertex{p=b},new CurbVertex{p=c}};
                    if(foreign.Any(cut=>CurbSubtract(polygon,cut,out _,out var intersection)&&CurbArea(intersection)>.002f))
                        throw new InvalidOperationException("Corner patch conflicts with unrelated road geometry at "+node.name);
                }
                var pieces=JunctionUncovered(middle,outer[0],outer[1],cuts);
                if(pieces.Sum(CurbArea)<.001f)continue;
                // Preserve the measured mouth rows at each end. A single chord
                // across a wide outer bend compresses the bevel in XZ, causing
                // an artificially steep triangle even on perfectly flat roads.
                // Use a common radial sector for asphalt and all curb rings.
                for(int i=0;i<2;i++)
                    if(Vector3.Distance(outer[i],sidewalkRows[i][0])>.005f)
                        throw new InvalidOperationException("Asphalt/sidewalk mouth seam differs at "+node.name);
                Vector3 FlatRadial(Vector3 v)
                {
                    var q=v-middle;q.y=0f;return q;
                }
                var r0=FlatRadial(outer[0]);var r1=FlatRadial(outer[1]);
                if(r0.sqrMagnitude<1f||r1.sqrMagnitude<1f)
                    throw new InvalidOperationException("Invalid outer corner radius at "+node.name);
                float angle=Vector3.Angle(r0,r1);
                if(angle>=179f)throw new InvalidOperationException("Ambiguous outer corner sweep at "+node.name);
                int slices=Mathf.Max(1,Mathf.CeilToInt(angle/15f));
                var rows=new Vector3[slices+1][];
                for(int k=0;k<=slices;k++)
                {
                    rows[k]=new Vector3[4];
                    if(k==0||k==slices)
                    {
                        int end=k==0?0:1;
                        rows[k][0]=outer[end];
                        for(int j=1;j<4;j++)rows[k][j]=sidewalkRows[end][j];
                        continue;
                    }
                    float u=k/(float)slices;
                    Vector3 dir=Vector3.Slerp(r0.normalized,r1.normalized,u).normalized;
                    for(int j=0;j<4;j++)
                    {
                        Vector3 a=j==0?outer[0]:sidewalkRows[0][j],b=j==0?outer[1]:sidewalkRows[1][j];
                        float radius=Mathf.Lerp(FlatRadial(a).magnitude,FlatRadial(b).magnitude,u);
                        rows[k][j]=middle+dir*radius;
                        rows[k][j].y=Mathf.Lerp(a.y,b.y,u);
                    }
                }
                int asphaltBefore=result.TryGetValue(asphalt[0],out var previous)?previous.triangles.Count:0;
                for(int k=0;k<slices;k++)
                {
                    // Same exact inner edge for both surfaces. Subtract existing
                    // asphalt so the expanded fan does not double-cover the road.
                    foreach(var p in JunctionUncovered(middle,rows[k][0],rows[k+1][0],cuts))
                    for(int j=1;j+1<p.Count;j++)
                    {
                        CheckForeign(p[0].p,p[j].p,p[j+1].p);
                        JunctionAddTriangle(result,asphalt[0],node,p[0].p,p[j].p,p[j+1].p,terrain,obstacles);
                    }
                    for(int j=0;j<3;j++)
                    {
                        var a=rows[k][j];var b=rows[k+1][j];
                        var c=rows[k][j+1];var e=rows[k+1][j+1];
                        CheckForeign(a,b,c);CheckForeign(c,b,e);
                        JunctionAddTriangle(result,curb[0],node,a,b,c,terrain,obstacles);
                        JunctionAddTriangle(result,curb[0],node,c,b,e,terrain,obstacles);
                    }
                }
                if(!result.TryGetValue(asphalt[0],out var after)||after.triangles.Count<=asphaltBefore)
                    throw new InvalidOperationException("Outer wedge was not filled at "+node.name);
                report.continuityNodes++;
                }
                catch(InvalidOperationException ex)
                {
                    // Collect all local planning failures, but commit none of
                    // the partial plan if any corner is unsafe.
                    rejected.Add(node.name+": "+ex.Message);
                }
            }
            if(rejected.Count>0)
                throw new InvalidOperationException("Corner preflight rejected "+rejected.Count+" of "+nodes.Length+
                    " degree-two nodes; no partial repair applied. "+string.Join(" | ",rejected));
            return result;
        }

        private static Mesh AppendJunctionTriangles(JunctionAppend edit)
        {
            var t=edit.surface;var mesh=JunctionSurface(t).sharedMesh;
            var v=mesh.vertices.ToList();var n=mesh.normals.ToList();var uv=mesh.uv.ToList();var tris=mesh.triangles.ToList();
            if(mesh.subMeshCount!=1||v.Count!=n.Count||v.Count!=uv.Count)
                throw new InvalidOperationException("Unsupported road mesh layout "+t.parent.name+"/"+t.name);
            foreach(var p in edit.triangles)
            {
                var a=t.InverseTransformPoint(p.a);var b=t.InverseTransformPoint(p.b);var c=t.InverseTransformPoint(p.c);
                var normal=Vector3.Cross(b-a,c-a).normalized;int first=v.Count;
                foreach(var q in new[]{a,b,c}){v.Add(q);n.Add(normal);uv.Add(new Vector2(q.x,q.z)/4f);}
                tris.Add(first);tris.Add(first+1);tris.Add(first+2);
            }
            var result=new Mesh{name=mesh.name+" - V9.1d corner continuity"};
            try
            {
                if(v.Count>65535)result.indexFormat=UnityEngine.Rendering.IndexFormat.UInt32;
                result.SetVertices(v);result.SetNormals(n);result.SetUVs(0,uv);result.SetTriangles(tris,0);result.RecalculateBounds();
                return result;
            }
            catch{Object.DestroyImmediate(result);throw;}
        }

        private static IEnumerable<string> JunctionProofFiles(RoadRepairReport r,string dir,string suffix)
        {
            if(string.IsNullOrEmpty(r.parentRepairScene)||!r.parentRepairScene.StartsWith(dir+"/RoadRepairPilot_",StringComparison.Ordinal)||
                r.parentRepairScene==r.scene||!File.Exists(r.parentRepairScene)||InfillHash(r.parentRepairScene)!=r.parentRepairSceneSha256||
                string.IsNullOrEmpty(r.parentRepairReport)||string.IsNullOrEmpty(r.parentGapReport)||
                !File.Exists(r.parentRepairReport)||InfillHash(r.parentRepairReport)!=r.parentRepairReportSha256||
                !File.Exists(r.parentGapReport)||InfillHash(r.parentGapReport)!=r.parentGapReportSha256||
                r.continuityMeshes==null||r.continuityMeshes.Count<1||r.continuitySurfaces==null||
                r.continuityAsphaltTriangles!=r.continuitySurfaces.Count(x=>x.child=="Asphalt")||
                r.continuitySidewalkTriangles!=r.continuitySurfaces.Count(x=>x.child=="Sidewalks")||
                r.continuityProbes!=r.continuitySurfaces.Count*3||
                r.continuityNodes<0||r.continuityClippedTriangles<0||
                !LandscapeFinite(r.continuityRemovedArea)||r.continuityRemovedArea<0f||
                r.continuityAsphaltTriangles+r.continuityClippedTriangles<1)
                throw new InvalidOperationException("Invalid V9.1d continuation proof.");
            string parentSuffix=Path.GetFileNameWithoutExtension(r.parentRepairScene).Substring("RoadRepairPilot_".Length);
            if(r.parentRepairReport!=dir+"/RoadRepairReport_"+parentSuffix+".json"||
                r.parentGapReport!=dir+"/SourceRoadGapReview_"+parentSuffix+".json")
                throw new InvalidOperationException("Parent repair proof identity differs.");
            var parent=JsonUtility.FromJson<RoadRepairReport>(File.ReadAllText(r.parentRepairReport));
            var gap=JsonUtility.FromJson<SourceGapReport>(File.ReadAllText(r.parentGapReport));
            if(parent==null||gap==null||!string.IsNullOrEmpty(parent.parentRepairScene)||parent.scene!=r.parentRepairScene||
                parent.sceneSha256!=r.parentRepairSceneSha256||parent.sourceScene!=r.sourceScene||parent.sourceSha256!=r.sourceSha256||
                parent.roads!=r.roads||parent.retainedBuildings!=r.retainedBuildings||parent.retainedProps!=r.retainedProps||
                parent.retainedAccessMeshes!=r.retainedAccessMeshes||gap.scene!=parent.scene||gap.sceneSha256!=parent.sceneSha256||
                gap.repairReportSha256!=r.parentRepairReportSha256||gap.unresolved!=0)
                throw new InvalidOperationException("Parent road repair/source review differs.");
            yield return r.parentRepairScene;yield return r.parentRepairReport;yield return r.parentGapReport;
            var seen=new HashSet<string>();
            foreach(var m in r.continuityMeshes)
            {
                if(m==null||string.IsNullOrEmpty(m.owner)||string.IsNullOrEmpty(m.child)||!seen.Add(m.owner+"/"+m.child)||
                    string.IsNullOrEmpty(m.mesh)||!m.mesh.StartsWith(dir+"/RoadRepairAssets_"+suffix+"/",StringComparison.Ordinal)||
                    !File.Exists(m.mesh)||InfillHash(m.mesh)!=m.sha256)
                    throw new InvalidOperationException("V9.1d mesh asset differs.");
                yield return m.mesh;
            }
        }

        private static int VerifyJunctionSurfaces(GameObject root,RoadRepairReport report)
        {
            int probes=0;var roadRoot=JunctionRoadRoot(root);
            foreach(var p in report.continuitySurfaces)
            {
                if(p==null||(p.child!="Asphalt"&&p.child!="Sidewalks")||
                    !report.continuityMeshes.Any(m=>m.owner==p.owner&&m.child==p.child))
                    throw new InvalidOperationException("Missing corner surface proof.");
                float grade=PilotTriangleGrade(p.a,p.b,p.c);
                if(!LandscapeFinite(grade)||grade>(p.child=="Asphalt" ? .15f : .35f))
                    throw new InvalidOperationException("Stored corner grade exceeds limit at "+p.node);
                var collider=JunctionSurface(roadRoot.Find(p.owner+"/"+p.child));
                foreach(var q in new[]{(p.a+p.b+p.c)/3f,p.a*.2f+p.b*.6f+p.c*.2f,p.a*.2f+p.b*.2f+p.c*.6f})
                {
                    if(!PilotSurfaceRay(collider,PilotXZ(q),q.y,out float y)||Mathf.Abs(y-q.y)>.005f)
                        throw new InvalidOperationException("Corner collider seam/sample mismatch at "+p.node+" "+p.child);
                    probes++;
                }
            }
            return probes;
        }

        private static void VerifyJunctionContinuity(GameObject root,SplineRoad[] roads,RoadRepairReport report,List<Rect> protectedPaths)
        {
            var rr=JunctionRoadRoot(root);
            foreach(var m in report.continuityMeshes)
                if(AssetDatabase.GetAssetPath(JunctionSurface(rr.Find(m.owner+"/"+m.child)).sharedMesh)!=m.mesh)
                    throw new InvalidOperationException("Continuity mesh identity differs "+m.owner+"/"+m.child);
            if(VerifyJunctionSurfaces(root,report)!=report.continuityProbes)
                throw new InvalidOperationException("Corner sample accounting differs.");
            foreach(var group in JunctionCurbs(root,roads).GroupBy(x=>x.surface))
            {
                var cuts=group.SelectMany(x=>JunctionAsphaltCuts(root,x.node)).ToArray();
                var check=PlanCurbSurface(group.Key,group.Key.parent.name+"/"+group.Key.name,cuts,protectedPaths,new RoadRepairReport(),junction:true);
                if(check==null)continue;
                Object.DestroyImmediate(check.replacement);
                if(check.info.removedSurfaceArea>.002f)throw new InvalidOperationException("Residual junction curb intrusion "+group.Key.parent.name);
            }
        }

        private const string Node1793SliverMenu="Tools/Delivery Driver/City/Repair Recorded Node 1793 Curb Sliver";
        [MenuItem(Node1793SliverMenu,false,25)]
        private static void RepairRecordedNode1793CurbSliver()
        {
            try{BuildRecordedNode1793CurbSliver();}
            catch(Exception ex){Debug.LogError("[ProceduralWorld] V9.1o NODE 1793 SLIVER REPAIR BLOCKED: "+ex.Message);Debug.LogException(ex);}
            finally{EditorUtility.ClearProgressBar();}
        }
        [MenuItem(Node1793SliverMenu,true)]
        private static bool CanRepairRecordedNode1793CurbSliver()=>!EditorApplication.isPlayingOrWillChangePlaymode&&
            !EditorApplication.isCompiling&&!PilotManualDriveWindow.HasLiveSession;

        // Bounded follow-up to the measured V9.1n overlap. A new sibling
        // continuation of the original V9.1a proof, not a mutation of V9.1f.
        // Never delete a normal curb triangle to make a driving guard pass.
        private static void BuildRecordedNode1793CurbSliver()
        {
            var source=SceneManager.GetActiveScene();
            if(!CanRepairRecordedNode1793CurbSliver()||PrefabStageUtility.GetCurrentPrefabStage()!=null||
                SceneManager.sceneCount!=1||source.isDirty||
                source.path!="Assets/ProceduralPilotTests/Istanbul_Buildings_Wide_500m_20261129_135838_43031d13/RoadRepairPilot_20261130_152938_d7c4d9d9.unity")
                throw new InvalidOperationException("Open the exact clean recorded V9.1f repaired pilot in Edit Mode.");
            Action verify=RequireWideDriveEvidence(source);
            if(verify==null)return;
            string dir=Path.GetDirectoryName(source.path).Replace('\\','/');
            var report=ReadRoadRepairProof(source,dir,out string oldReport,out string oldGap);
            var sourceGap=JsonUtility.FromJson<SourceGapReport>(File.ReadAllText(oldGap));
            var checkpoint=JsonUtility.FromJson<ProceduralWorldPlanner.PreviewSnapshot>(File.ReadAllText(sourceGap.checkpoint));
            if(string.IsNullOrEmpty(report.parentRepairScene)||sourceGap.unresolved!=0||checkpoint==null||
                checkpoint.fingerprint!=sourceGap.fingerprint||InfillHash(sourceGap.checkpoint)!=sourceGap.checkpointSha256)
                throw new InvalidOperationException("Matching V9.1f continuation and source gap proof required.");
            const string owner="Intersection_Pilot_Node_1793",child="SidewalkBase";
            var proof=report.continuityMeshes.Single(m=>m.owner==owner&&m.child==child);
            if(Path.GetFileName(proof.mesh)!="Surface_013.asset")
                throw new InvalidOperationException("Recorded mesh identity differs.");
            var rootSource=source.GetRootGameObjects().Single(g=>g.name=="PW Physical Pilot - Neighborhood and Buildings");
            var curbSource=JunctionSurface(JunctionRoadRoot(rootSource).Find(owner+"/"+child));
            var original=curbSource.sharedMesh;
            var indices=original.triangles;
            var vertices=original.vertices;
            if(original.subMeshCount!=1||vertices.Length!=318||indices.Length!=492||
                AssetDatabase.GetAssetPath(original)!=proof.mesh)
                throw new InvalidOperationException("Recorded triangle inventory differs.");
            Vector3 a=vertices[indices[0]],b=vertices[indices[1]],c=vertices[indices[2]];
            Vector3 ab=curbSource.transform.TransformVector(b-a),ac=curbSource.transform.TransformVector(c-a),
                bc=curbSource.transform.TransformVector(c-b);
            float shortest=Mathf.Min(ab.magnitude,Mathf.Min(ac.magnitude,bc.magnitude)),
                longest=Mathf.Max(ab.magnitude,Mathf.Max(ac.magnitude,bc.magnitude)),
                area=Vector3.Cross(ab,ac).magnitude*.5f;
            // Conservative eligibility: only the exact recorded needle-like
            // face, never general small-triangle deletion or welding.
            if(!LandscapeFinite(area)||!LandscapeFinite(shortest)||!LandscapeFinite(longest)||
                shortest>.0002f||longest<.3f||longest>.8f||area>.00005f||shortest/longest>.001f)
                throw new InvalidOperationException("Recorded face is not an eligible microscopic sliver: edge "+shortest.ToString("F8")+
                    " m, length "+longest.ToString("F6")+" m, area "+area.ToString("F9")+" m2.");
            var triangleBounds=PilotBox(new[]{a,b,c}.Select(v=>PilotXZ(curbSource.transform.TransformPoint(v))));
            if(JunctionProtectedPaths(rootSource).Any(p=>InfillTouch(p,triangleBounds)))
                throw new InvalidOperationException("Recorded sliver touches protected pedestrian approach bounds.");
            var prefab=AssetDatabase.LoadAssetAtPath<GameObject>("Assets/Resources/Company/Vehicles/Minivan.prefab");
            var controller=prefab!=null?prefab.GetComponent<CarController>():null;
            if(controller==null)throw new InvalidOperationException("Minivan settings unavailable.");
            var settings=new SerializedObject(controller);
            var centerProperty=settings.FindProperty("simpleBodyColliderCenter");
            var sizeProperty=settings.FindProperty("simpleBodyColliderSize");
            var useSimple=settings.FindProperty("useSimpleBodyCollider");
            if(centerProperty==null||sizeProperty==null||useSimple==null||!useSimple.boolValue)
                throw new InvalidOperationException("Expected original simple Minivan body.");
            Vector3 bodyCenter=centerProperty.vector3Value,bodyHalf=sizeProperty.vector3Value*.5f;
            if(Vector3.Distance(bodyCenter,new Vector3(0f,.75f,.05f))>.0001f||
                Vector3.Distance(bodyHalf,new Vector3(.925f,.675f,2.175f))>.0001f)
                throw new InvalidOperationException("Recorded Minivan body dimensions changed.");
            Vector3 pose=new Vector3(-360.1707f,.1512f,-2607.5460f);
            Quaternion[] rotations={Quaternion.Euler(-.354f,157.26f,2.704f),Quaternion.Euler(0f,157.26f,0f)};
            bool[] Overlaps(MeshCollider target)=>rotations.Select(q=>Physics.OverlapBox(pose+q*bodyCenter,bodyHalf,q,~0,
                QueryTriggerInteraction.Ignore).Contains(target)).ToArray();
            Physics.SyncTransforms();
            if(!Overlaps(curbSource).All(x=>x))
                throw new InvalidOperationException("Recorded two-pose overlap no longer reproduces; no repair.");
            if(!EditorUtility.DisplayDialog("Repair recorded curb sliver?",
                "Create a separate pilot. Remove only the measured microscopic triangle after all eligibility checks; retain all other geometry. Save only if both recorded overlap queries clear and existing evidence checks pass.",
                "Build separate scene","Cancel"))return;
            verify();
            string sourceHash=InfillHash(source.path),oldReportHash=InfillHash(oldReport),oldGapHash=InfillHash(oldGap);
            string suffix=DateTime.UtcNow.ToString("yyyyMMdd_HHmmss")+"_"+Guid.NewGuid().ToString("N").Substring(0,8);
            string dest=dir+"/RoadRepairPilot_"+suffix+".unity",folder=dir+"/RoadRepairAssets_"+suffix,
                json=dir+"/RoadRepairReport_"+suffix+".json",gapJson=dir+"/SourceRoadGapReview_"+suffix+".json";
            Scene copy=default;Mesh candidate=null;
            bool owned=false,folderOwned=false,jsonOwned=false,gapOwned=false,saved=false;
            try
            {
                if(!AssetDatabase.CopyAsset(source.path,dest))throw new InvalidOperationException("Could not copy recorded pilot.");
                owned=true;copy=EditorSceneManager.OpenScene(dest,OpenSceneMode.Additive);
                if(copy==source||!copy.IsValid()||!copy.isLoaded||SceneManager.sceneCount!=2||!SceneManager.SetActiveScene(copy))
                    throw new InvalidOperationException("Invalid sliver repair copy.");
                var root=copy.GetRootGameObjects().Single(g=>g.name=="PW Physical Pilot - Neighborhood and Buildings");
                var rr=JunctionRoadRoot(root);
                var roads=root.GetComponentsInChildren<SplineRoad>(false).OrderBy(r=>r.name,StringComparer.Ordinal).ToArray();
                var target=JunctionSurface(rr.Find(owner+"/"+child));
                if(target.sharedMesh!=original)throw new InvalidOperationException("Copied target mesh identity differs.");
                var oldFilters=root.GetComponentsInChildren<MeshFilter>(false).ToDictionary(x=>x,x=>x.sharedMesh);
                int colliderCount=root.GetComponentsInChildren<Collider>(false).Count(x=>x.enabled),
                    rendererCount=root.GetComponentsInChildren<Renderer>(false).Count(x=>x.enabled);
                string[] roadState=roads.Select(r=>r.name+"|"+r.startIntersection.name+"|"+r.endIntersection.name+"|"+
                    string.Join(";",Enumerable.Range(0,r.ControlPointCount).Select(i=>r.GetControlPoint(i).ToString("F6")))).ToArray();
                candidate=Object.Instantiate(original);
                candidate.name=original.name+" - V9.1o recorded sliver removed";
                int[] retained=indices.Skip(3).ToArray();
                candidate.SetTriangles(retained,0);candidate.RecalculateBounds();
                if(candidate.vertexCount!=original.vertexCount||!candidate.vertices.SequenceEqual(vertices)||
                    !candidate.triangles.SequenceEqual(retained))
                    throw new InvalidOperationException("Unexpected candidate vertex/index change.");
                target.GetComponent<MeshFilter>().sharedMesh=candidate;
                target.sharedMesh=null;target.sharedMesh=candidate;
                Physics.SyncTransforms();
                if(Overlaps(target).Any(x=>x))
                    throw new InvalidOperationException("Removing the sliver did not clear both original-size recorded queries. No repair saved.");
                if(!Overlaps(curbSource).All(x=>x)||curbSource.sharedMesh!=original)
                    throw new InvalidOperationException("Original target unexpectedly changed.");
                if(string.IsNullOrEmpty(AssetDatabase.CreateFolder(dir,Path.GetFileName(folder))))
                    throw new InvalidOperationException("Could not create sibling repair assets folder.");
                folderOwned=true;
                var changed=new HashSet<Transform>();
                foreach(var m in report.continuityMeshes)
                {
                    var t=rr.Find(m.owner+"/"+m.child);
                    var col=JunctionSurface(t);var filter=t.GetComponent<MeshFilter>();
                    string newPath=folder+"/"+Path.GetFileName(m.mesh);
                    if(m==proof)
                    {
                        AssetDatabase.CreateAsset(candidate,newPath);AssetDatabase.SaveAssetIfDirty(candidate);
                    }
                    else
                    {
                        if(AssetDatabase.GetAssetPath(col.sharedMesh)!=m.mesh||!AssetDatabase.CopyAsset(m.mesh,newPath))
                            throw new InvalidOperationException("Could not preserve existing continuity mesh "+m.mesh);
                    }
                    var persisted=AssetDatabase.LoadAssetAtPath<Mesh>(newPath);
                    if(persisted==null)throw new InvalidOperationException("Persisted mesh unavailable "+newPath);
                    if(m!=proof&&InfillHash(m.mesh)!=InfillHash(newPath))
                        throw new InvalidOperationException("Copied continuity asset bytes differ "+m.mesh);
                    filter.sharedMesh=persisted;col.sharedMesh=null;col.sharedMesh=persisted;
                    changed.Add(t);m.mesh=newPath;m.sha256=InfillHash(newPath);
                    foreach(var e in report.repairs.Where(e=>e.road==m.owner&&m.child=="Sidewalks"))e.mesh=newPath;
                }
                report.limitation+=" V9.1o removed only recorded Surface_013 triangle 0; prior continuation "+source.path+
                    " sha256 "+sourceHash+"; prior repair report sha256 "+oldReportHash+"; prior gap report sha256 "+oldGapHash+
                    "; no new roads or driving certification.";
                Physics.SyncTransforms();
                if(Overlaps(target).Any(x=>x)||!Overlaps(curbSource).All(x=>x)||
                    !target.sharedMesh.triangles.SequenceEqual(retained)||!target.sharedMesh.vertices.SequenceEqual(vertices)||
                    oldFilters.Any(x=>!changed.Contains(x.Key.transform)&&x.Key.sharedMesh!=x.Value)||
                    colliderCount!=root.GetComponentsInChildren<Collider>(false).Count(x=>x.enabled)||
                    rendererCount!=root.GetComponentsInChildren<Renderer>(false).Count(x=>x.enabled)||
                    !roadState.SequenceEqual(roads.Select(r=>r.name+"|"+r.startIntersection.name+"|"+r.endIntersection.name+"|"+
                        string.Join(";",Enumerable.Range(0,r.ControlPointCount).Select(i=>r.GetControlPoint(i).ToString("F6"))))))
                    throw new InvalidOperationException("Persisted sliver repair or retained geometry check failed.");
                VerifyRepairGeometry(root,roads,report);
                if(source.isDirty||InfillHash(source.path)!=sourceHash||InfillHash(oldReport)!=oldReportHash||
                    InfillHash(oldGap)!=oldGapHash)
                    throw new InvalidOperationException("Recorded source/evidence changed.");
                report.scene=dest;
                if(!EditorSceneManager.SaveScene(copy,dest))throw new InvalidOperationException("Sliver repair scene save failed.");
                report.sceneSha256=InfillHash(dest);
                jsonOwned=true;File.WriteAllText(json,JsonUtility.ToJson(report,true));AssetDatabase.ImportAsset(json);
                JunctionProofFiles(report,dir,suffix).ToArray();
                var result=AnalyzeSourceGaps(copy,root,roads,report,json,sourceGap.checkpoint,checkpoint);
                if(result.unresolved!=0)throw new InvalidOperationException("Source gap proof no longer resolved.");
                gapOwned=true;File.WriteAllText(gapJson,JsonUtility.ToJson(result,true));AssetDatabase.ImportAsset(gapJson);
                saved=true;
            }
            finally
            {
                bool clean=true;
                if(source.IsValid()&&source.isLoaded&&SceneManager.GetActiveScene()!=source)SceneManager.SetActiveScene(source);
                if(copy.IsValid()&&copy.isLoaded&&!EditorSceneManager.CloseScene(copy,true))clean=false;
                if(candidate!=null&&!AssetDatabase.Contains(candidate))Object.DestroyImmediate(candidate);
                if(!saved)
                {
                    if(owned&&!AssetDatabase.DeleteAsset(dest))clean=false;
                    if(folderOwned&&!AssetDatabase.DeleteAsset(folder))clean=false;
                    if(jsonOwned&&File.Exists(json)&&!AssetDatabase.DeleteAsset(json))clean=false;
                    if(gapOwned&&File.Exists(gapJson)&&!AssetDatabase.DeleteAsset(gapJson))clean=false;
                }
                verify();
                if(!clean)throw new InvalidOperationException("Sliver repair cleanup failed.");
            }
            Debug.Log("[ProceduralWorld] V9.1o NODE 1793 SLIVER REPAIR PASS: "+dest+
                "; removed exactly triangle 0, 164 -> 163 triangles; shortest edge "+shortest.ToString("F8")+
                " m, longest edge "+longest.ToString("F6")+" m, area "+area.ToString("F9")+
                " m2; both recorded full-size overlap queries true -> false; source still overlaps, retained geometry and evidence checked; "+
                json+"; "+gapJson+"; no driving PASS. Full Generate locked.");
            Selection.activeObject=AssetDatabase.LoadAssetAtPath<SceneAsset>(dest);
        }

        private static void BuildJunctionContinuity()
        {
            var source=SceneManager.GetActiveScene();
            if(EditorApplication.isPlayingOrWillChangePlaymode||EditorApplication.isCompiling||PilotManualDriveWindow.HasLiveSession||
                PrefabStageUtility.GetCurrentPrefabStage()!=null||SceneManager.sceneCount!=1||source.isDirty||
                !source.name.StartsWith("RoadRepairPilot_",StringComparison.Ordinal))
                throw new InvalidOperationException("Open only the saved verified V9.1a RoadRepairPilot in Edit Mode.");
            Action verify=RequireWideDriveEvidence(source);
            string dir=Path.GetDirectoryName(source.path).Replace('\\','/');
            var report=ReadRoadRepairProof(source,dir,out string parentReport,out string parentGap);
            if(!string.IsNullOrEmpty(report.parentRepairScene))throw new InvalidOperationException("This is already a V9.1d continuation.");
            var gap=JsonUtility.FromJson<SourceGapReport>(File.ReadAllText(parentGap));
            var checkpoint=JsonUtility.FromJson<ProceduralWorldPlanner.PreviewSnapshot>(File.ReadAllText(gap.checkpoint));
            if(gap.unresolved!=0||checkpoint==null||checkpoint.fingerprint!=gap.fingerprint||InfillHash(gap.checkpoint)!=gap.checkpointSha256)
                throw new InvalidOperationException("Matching resolved source gap evidence required.");
            if(!EditorUtility.DisplayDialog("Repair junction continuity?","Fill local degree-two outer road wedges and remove curb intrusion at existing junctions in a separate scene. No new road or source scene changes.","Build separate scene","Cancel"))return;
            verify();
            report.continuityMeshes=new List<JunctionMeshProof>();
            report.continuitySurfaces=new List<JunctionSurfaceProof>();
            report.parentRepairScene=source.path;report.parentRepairSceneSha256=InfillHash(source.path);
            report.parentRepairReport=parentReport;report.parentRepairReportSha256=InfillHash(parentReport);
            report.parentGapReport=parentGap;report.parentGapReportSha256=InfillHash(parentGap);
            report.limitation="V9.1a proof retained; V9.1f uses shared radial outer surface sectors and bounded junction curb partition/cleanup. No new graph links, markings, full junction redesign or dynamic certification.";
            string suffix=DateTime.UtcNow.ToString("yyyyMMdd_HHmmss")+"_"+Guid.NewGuid().ToString("N").Substring(0,8);
            string dest=dir+"/RoadRepairPilot_"+suffix+".unity",folder=dir+"/RoadRepairAssets_"+suffix,
                json=dir+"/RoadRepairReport_"+suffix+".json",gapJson=dir+"/SourceRoadGapReview_"+suffix+".json";
            Scene copy=default;bool owned=false,folderOwned=false,jsonOwned=false,gapOwned=false,saved=false;
            var temporary=new HashSet<Mesh>();
            try
            {
                if(!AssetDatabase.CopyAsset(source.path,dest))throw new InvalidOperationException("Could not copy repaired pilot.");
                owned=true;copy=EditorSceneManager.OpenScene(dest,OpenSceneMode.Additive);
                if(copy==source||!copy.IsValid()||!copy.isLoaded||SceneManager.sceneCount!=2||!SceneManager.SetActiveScene(copy))
                    throw new InvalidOperationException("Invalid continuity scene copy.");
                var root=copy.GetRootGameObjects().Single(x=>x.name=="PW Physical Pilot - Neighborhood and Buildings");
                var rr=JunctionRoadRoot(root);
                var roads=root.GetComponentsInChildren<SplineRoad>(false).OrderBy(x=>x.name,StringComparer.Ordinal).ToArray();
                Physics.SyncTransforms();
                var protectedPaths=JunctionProtectedPaths(root);
                VerifyRepairGeometry(root,roads,JsonUtility.FromJson<RoadRepairReport>(File.ReadAllText(parentReport)));
                var oldFilters=root.GetComponentsInChildren<MeshFilter>(false).ToDictionary(f=>f,f=>f.sharedMesh);
                var oldColliders=root.GetComponentsInChildren<Collider>(false).Where(c=>c.enabled).ToArray();
                var oldRenderers=root.GetComponentsInChildren<Renderer>(false).Count(r=>r.enabled);
                var roadState=roads.Select(r=>r.name+"|"+r.startIntersection.name+"|"+r.endIntersection.name+"|"+
                    string.Join(";",Enumerable.Range(0,r.ControlPointCount).Select(i=>r.GetControlPoint(i).ToString("F6")))).ToArray();
                var changed=new HashSet<Transform>();
                void Replace(Transform t,Mesh mesh)
                {
                    temporary.Add(mesh);var col=JunctionSurface(t);var f=t.GetComponent<MeshFilter>();
                    f.sharedMesh=mesh;col.sharedMesh=null;col.sharedMesh=mesh;changed.Add(t);
                }
                // Plan all corner fills from the original persisted meshes.
                var appends=PlanJunctionCorners(root,roads,report);
                foreach(var edit in appends.Values.OrderBy(e=>e.surface.parent.name,StringComparer.Ordinal).ThenBy(e=>e.surface.name,StringComparer.Ordinal))
                {
                    Replace(edit.surface,AppendJunctionTriangles(edit));
                    if(edit.surface.name=="Asphalt")report.continuityAsphaltTriangles+=edit.triangles.Count;
                    else report.continuitySidewalkTriangles+=edit.triangles.Count;
                    report.continuitySurfaces.AddRange(edit.triangles);
                }
                Physics.SyncTransforms();
                var groups=JunctionCurbs(root,roads).GroupBy(x=>x.surface).ToArray();
                for(int i=0;i<groups.Length;i++)
                {
                    var group=groups[i];var t=group.Key;
                    if(EditorUtility.DisplayCancelableProgressBar("V9.1d junction curb cleanup",t.parent.name,i/(float)groups.Length))
                        throw new OperationCanceledException();
                    var cuts=group.SelectMany(x=>JunctionAsphaltCuts(root,x.node)).ToArray();
                    var e=PlanCurbSurface(t,t.parent.name+"/"+t.name,cuts,protectedPaths,new RoadRepairReport(),junction:true);
                    if(e==null)continue;
                    Replace(t,e.replacement);report.continuityClippedTriangles+=e.info.changedTriangles;report.continuityRemovedArea+=e.info.removedSurfaceArea;
                }
                if(changed.Count==0)throw new InvalidOperationException("No measurable junction continuity repairs found.");
                // Copy the V9.1a repaired mesh assets into the new evidence folder,
                // even if their actual geometry did not need another edit.
                foreach(var e in report.repairs)
                {
                    var t=rr.Find(e.road+"/Sidewalks");
                    if(!changed.Contains(t))Replace(t,Object.Instantiate(JunctionSurface(t).sharedMesh));
                }
                if(string.IsNullOrEmpty(AssetDatabase.CreateFolder(dir,Path.GetFileName(folder))))
                    throw new InvalidOperationException("Could not create continuity assets folder.");
                folderOwned=true;int index=0;
                foreach(var t in changed.OrderBy(x=>x.parent.name,StringComparer.Ordinal).ThenBy(x=>x.name,StringComparer.Ordinal))
                {
                    var mesh=JunctionSurface(t).sharedMesh;string path=folder+"/Surface_"+(index++).ToString("D3")+".asset";
                    if(AssetDatabase.Contains(mesh))throw new InvalidOperationException("Unexpected shared mesh mutation.");
                    AssetDatabase.CreateAsset(mesh,path);AssetDatabase.SaveAssetIfDirty(mesh);
                    report.continuityMeshes.Add(new JunctionMeshProof{owner=t.parent.name,child=t.name,mesh=path,sha256=InfillHash(path)});
                    foreach(var e in report.repairs.Where(e=>e.road==t.parent.name&&t.name=="Sidewalks"))e.mesh=path;
                }
                Physics.SyncTransforms();
                if(oldFilters.Any(x=>x.Key.sharedMesh!=x.Value&&!changed.Contains(x.Key.transform))||
                    oldColliders.Length!=root.GetComponentsInChildren<Collider>(false).Count(c=>c.enabled)||
                    oldRenderers!=root.GetComponentsInChildren<Renderer>(false).Count(r=>r.enabled)||
                    !roadState.SequenceEqual(roads.Select(r=>r.name+"|"+r.startIntersection.name+"|"+r.endIntersection.name+"|"+
                        string.Join(";",Enumerable.Range(0,r.ControlPointCount).Select(i=>r.GetControlPoint(i).ToString("F6")))))||
                    JunctionProtectedPaths(root).Count!=report.retainedAccessMeshes)
                    throw new InvalidOperationException("Unexpected retained geometry/graph change.");
                report.continuityProbes=VerifyJunctionSurfaces(root,report);
                VerifyRepairGeometry(root,roads,report);
                if(source.isDirty||InfillHash(source.path)!=report.parentRepairSceneSha256||
                    InfillHash(parentReport)!=report.parentRepairReportSha256||InfillHash(parentGap)!=report.parentGapReportSha256)
                    throw new InvalidOperationException("Parent proof changed.");
                report.scene=dest;
                if(!EditorSceneManager.SaveScene(copy,dest))throw new InvalidOperationException("Continuity scene save failed.");
                report.sceneSha256=InfillHash(dest);
                jsonOwned=true;File.WriteAllText(json,JsonUtility.ToJson(report,true));AssetDatabase.ImportAsset(json);
                JunctionProofFiles(report,dir,suffix).ToArray();
                var result=AnalyzeSourceGaps(copy,root,roads,report,json,gap.checkpoint,checkpoint);
                if(result.unresolved!=0)throw new InvalidOperationException("Source gap evidence no longer resolved.");
                gapOwned=true;File.WriteAllText(gapJson,JsonUtility.ToJson(result,true));AssetDatabase.ImportAsset(gapJson);
                saved=true;
            }
            finally
            {
                bool clean=true;
                if(source.IsValid()&&source.isLoaded&&SceneManager.GetActiveScene()!=source)SceneManager.SetActiveScene(source);
                if(copy.IsValid()&&copy.isLoaded&&!EditorSceneManager.CloseScene(copy,true))clean=false;
                foreach(var mesh in temporary)if(mesh!=null&&!AssetDatabase.Contains(mesh))Object.DestroyImmediate(mesh);
                if(!saved)
                {
                    if(owned&&!AssetDatabase.DeleteAsset(dest))clean=false;
                    if(folderOwned&&!AssetDatabase.DeleteAsset(folder))clean=false;
                    if(jsonOwned&&File.Exists(json)&&!AssetDatabase.DeleteAsset(json))clean=false;
                    if(gapOwned&&File.Exists(gapJson)&&!AssetDatabase.DeleteAsset(gapJson))clean=false;
                }
                verify();
                if(!clean)throw new InvalidOperationException("Junction continuity cleanup failed.");
            }
            Debug.Log("[ProceduralWorld] V9.1f JUNCTION CONTINUITY PASS: "+dest+"; outer corners "+report.continuityNodes+
                ", asphalt triangles "+report.continuityAsphaltTriangles+", sidewalk triangles "+report.continuitySidewalkTriangles+
                ", clipped curb triangles "+report.continuityClippedTriangles+", removed area "+report.continuityRemovedArea.ToString("F3")+
                " m2, physical probes "+report.continuityProbes+
                ", max asphalt/sidewalk patch grade "+(100f*report.continuitySurfaces.Where(p=>p.child=="Asphalt").Select(p=>PilotTriangleGrade(p.a,p.b,p.c)).DefaultIfEmpty(0f).Max()).ToString("F2")+
                "%/"+(100f*report.continuitySurfaces.Where(p=>p.child=="Sidewalks").Select(p=>PilotTriangleGrade(p.a,p.b,p.c)).DefaultIfEmpty(0f).Max()).ToString("F2")+
                "%, retained buildings "+report.retainedBuildings+", props "+report.retainedProps+
                ", roads "+report.roads+", access meshes "+report.retainedAccessMeshes+"; "+json+"; "+gapJson+
                "; graph/source unchanged. Not a driving PASS. Full Generate locked.");
            Selection.activeObject=AssetDatabase.LoadAssetAtPath<SceneAsset>(dest);
        }
    }
}

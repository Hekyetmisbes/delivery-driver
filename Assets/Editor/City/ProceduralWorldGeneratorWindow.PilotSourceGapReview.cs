using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using TrafficSystem.Spline;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object=UnityEngine.Object;

namespace DeliveryDriver.EditorTools
{
    public sealed partial class ProceduralWorldGeneratorWindow
    {
        [Serializable] private sealed class SourceGapEdge
        {
            public string kind;
            public int a,b,sourceIndexA,sourceIndexB;
            public Vector3 opposite;
            public bool represented;
        }
        [Serializable] private sealed class SourceGapFinding
        {
            public string node,road,targetRoad,classification;
            public Vector3 start,target;
            public int sourceNodeId,sourceNodeIndex,sourceIdMatches,sourcePositionMatches,sourceStoredDegree,connectedDegree,detachedDegree,authoredDegree;
            public float distance,estimatedAsphaltGap,maxSampledGrade;
            public int terrainSamples,missingTerrainSamples,reservationHits,otherColliderHits,otherRoadHits;
            public List<string> obstacleNames=new List<string>();
            public List<SourceGapEdge> incidentEdges=new List<SourceGapEdge>();
        }
        [Serializable] private sealed class SourceGapReport
        {
            public string scene,sceneSha256,repairReportSha256,checkpoint,checkpointSha256,fingerprint,limitation;
            public int roads,findings,confirmedSourceDeadEnds,unresolved,sourceNodes,duplicateIdGroups,duplicateNegativeIdGroups;
            public List<SourceGapFinding> gaps=new List<SourceGapFinding>();
        }

        private static RoadRepairReport ReadRoadRepairProof(Scene scene,string dir,out string repairPath,out string gapPath)
        {
            string suffix=scene.name.Substring("RoadRepairPilot_".Length);
            repairPath=dir+"/RoadRepairReport_"+suffix+".json";
            gapPath=dir+"/SourceRoadGapReview_"+suffix+".json";
            var r=JsonUtility.FromJson<RoadRepairReport>(File.ReadAllText(repairPath));
            if(r==null||r.scene!=scene.path||r.sceneSha256!=InfillHash(scene.path)||
                string.IsNullOrEmpty(r.sourceScene)||!r.sourceScene.StartsWith(dir+"/MixedUsePilot_",StringComparison.Ordinal)||
                !File.Exists(r.sourceScene)||InfillHash(r.sourceScene)!=r.sourceSha256||
                r.repairs==null||r.gaps==null||r.changedSidewalks<1||r.repairs.Count!=r.changedSidewalks||
                r.repairs.Select(x=>x.road).Distinct().Count()!=r.changedSidewalks||
                r.repairs.Sum(x=>x.changedTriangles)!=r.changedTriangles||r.protectedConflicts!=0||
                !LandscapeFinite(r.removedSurfaceArea)||r.removedSurfaceArea<=0||
                Mathf.Abs(r.repairs.Sum(x=>x.removedSurfaceArea)-r.removedSurfaceArea)>.01f||
                r.repairs.Any(x=>x==null||x.changedTriangles<1||!LandscapeFinite(x.removedSurfaceArea)||x.removedSurfaceArea<=0||
                    x.nodes==null||x.nodes.Count<1||string.IsNullOrEmpty(x.mesh)||
                    !x.mesh.StartsWith(dir+"/RoadRepairAssets_"+suffix+"/",StringComparison.Ordinal)||!File.Exists(x.mesh)))
                throw new InvalidOperationException("Matching V9.1a repair report, source hash and persisted curb assets required.");
            if(!string.IsNullOrEmpty(r.parentRepairScene))JunctionProofFiles(r,dir,suffix).ToArray();
            return r;
        }

        private static void VerifyRepairGeometry(GameObject root,SplineRoad[] roads,RoadRepairReport r)
        {
            if(roads.Length!=r.roads||roads.SelectMany(x=>new[]{x.startIntersection,x.endIntersection}).Any(n=>n==null)||
                roads.SelectMany(x=>new[]{x.startIntersection,x.endIntersection}).Distinct().Count(n=>n.connectedRoads.Count==2)!=r.degreeTwoNodes)
                throw new InvalidOperationException("Repaired road scope changed.");
            var names=new[]{"Buildings - verified pilot lots","V8.2 Supplemental compact buildings","V8.4 Residential court houses",
                "V8.5 Neighborhood residential houses","V8.6 Oriented urban houses","V8.9 Mixed use commercial buildings"};
            int CountGroups(string[] groups)
            {
                int count=0;
                foreach(var name in groups)
                {
                    var t=root.transform.Find(name);
                    if(t==null)throw new InvalidOperationException("Missing retained group "+name);
                    count+=t.childCount;
                }
                return count;
            }
            var paths=new[]{"Pedestrian approaches - verified local mesh","V8.2 Supplemental pedestrian approaches",
                "V8.4 Physical court axes and branches","V8.5 Neighborhood pedestrian axes and branches","V8.6 Oriented urban pedestrian axes and branches",
                "V8.7 Direct residential court links","V8.9 Mixed use pedestrian approaches"};
            var protectedPaths=new List<Rect>();
            foreach(var name in paths)
            {
                var t=root.transform.Find(name);
                if(t==null)throw new InvalidOperationException("Missing retained access group "+name);
                foreach(Transform child in t)protectedPaths.Add(InfillPad(InfillBounds(DistrictPath(child).bounds),.05f));
            }
            if(CountGroups(names)!=r.retainedBuildings||protectedPaths.Count!=r.retainedAccessMeshes)
                throw new InvalidOperationException("Retained building/access inventory differs.");
            foreach(var e in r.repairs)
            {
                var road=roads.Single(x=>x.name==e.road);
                var t=road.transform.Find("Sidewalks");
                if(t==null||AssetDatabase.GetAssetPath(DistrictPath(t).sharedMesh)!=e.mesh)
                    throw new InvalidOperationException("Repaired sidewalk asset identity changed: "+e.road);
            }
            if(!string.IsNullOrEmpty(r.parentRepairScene))
                VerifyJunctionContinuity(root,roads,r,protectedPaths);
            // Repeat the previous residual-overlap test on the persisted scene.
            foreach(var road in roads)
            {
                var check=PlanCurbEdit(road,protectedPaths,new RoadRepairReport());
                if(check==null)continue;
                Object.DestroyImmediate(check.replacement);
                if(check.info.removedSurfaceArea>.002f)
                    throw new InvalidOperationException("Residual curb intrusion: "+road.name);
            }
        }

        private static SourceGapReport AnalyzeSourceGaps(Scene scene,GameObject root,SplineRoad[] roads,RoadRepairReport repair,
            string repairPath,string checkpointPath,ProceduralWorldPlanner.PreviewSnapshot p)
        {
            // Capture/Restore use node-list indices as graph identity, not Node.id.
            // Authored road proposals deliberately reuse id=-1 for distinct anchors.
            if(p==null)throw new InvalidOperationException("Missing source checkpoint.");
            var missing=new List<string>();
            if(p.nodes==null)missing.Add("nodes");
            if(p.edges==null)missing.Add("edges");
            if(p.detached==null)missing.Add("detached");
            if(p.links==null)missing.Add("links");
            if(p.lots==null)missing.Add("lots");
            if(p.parks==null)missing.Add("parks");
            if(p.protectedAreas==null)missing.Add("protectedAreas");
            if(missing.Count>0)throw new InvalidOperationException("Missing source topology lists: "+string.Join(", ",missing));
            bool FinitePoint(Vector3 v)=>LandscapeFinite(v.x)&&LandscapeFinite(v.y)&&LandscapeFinite(v.z);
            if(p.nodes.Count==0||p.edges.Count==0||p.nodes.Any(n=>n==null||!FinitePoint(n.position)||n.degree<0))
                throw new InvalidOperationException("Invalid source node inventory.");
            if(p.lots.Concat(p.parks).Any(x=>x==null||!InfillFinite(x.bounds))||p.protectedAreas.Any(x=>!InfillFinite(x)))
                throw new InvalidOperationException("Invalid source reservation geometry.");
            var duplicateIds=p.nodes.GroupBy(n=>n.id).Where(g=>g.Count()>1).ToArray();
            var groups=new[]{("connected",p.edges),("detached",p.detached),("authored",p.links)};
            var all=groups.SelectMany(g=>g.Item2.Select(e=>(kind:g.Item1,edge:e))).ToArray();
            if(all.Any(x=>x.edge==null||x.edge.a<0||x.edge.b<0||x.edge.a>=p.nodes.Count||x.edge.b>=p.nodes.Count||
                x.edge.a==x.edge.b||x.edge.points==null||x.edge.points.Count<2||x.edge.points.Any(v=>!FinitePoint(v))))
                throw new InvalidOperationException("Invalid source road topology (edge indices or points).");
            if(all.Any(x=>Vector3.Distance(x.edge.points[0],p.nodes[x.edge.a].position)>.001f||
                Vector3.Distance(x.edge.points[x.edge.points.Count-1],p.nodes[x.edge.b].position)>.001f))
                throw new InvalidOperationException("Source edge endpoint does not match its indexed node.");
            var names=roads.ToDictionary(r=>r.name,StringComparer.Ordinal);
            var roadRoot=root.transform.Find("Roads and junction visuals");
            if(roadRoot==null)throw new InvalidOperationException("Missing road root.");
            var terrain=root.GetComponentsInChildren<TerrainCollider>(false).Single();
            var report=new SourceGapReport{scene=scene.path,sceneSha256=InfillHash(scene.path),repairReportSha256=InfillHash(repairPath),
                checkpoint=checkpointPath,checkpointSha256=InfillHash(checkpointPath),fingerprint=p.fingerprint,roads=roads.Length,
                sourceNodes=p.nodes.Count,duplicateIdGroups=duplicateIds.Length,duplicateNegativeIdGroups=duplicateIds.Count(g=>g.Key<0),
                limitation="Source topology comparison and hypothetical corridor screen only. No road built, no junction or traffic certification. Corridor uses conservative bounds and approximate samples."};
            var detected=FindRoadGaps(roads.OrderBy(x=>x.name,StringComparer.Ordinal).ToArray());
            if(detected.Count!=repair.gaps.Count||!detected.Select(x=>JsonUtility.ToJson(x)).SequenceEqual(repair.gaps.Select(x=>JsonUtility.ToJson(x))))
                throw new InvalidOperationException("Repaired gap candidate set changed.");
            int[] RoadIds(string name)
            {
                var match=Regex.Match(name,@"^Pilot_Road_(\d+)_(\d+)_piece_(-?\d+)_(-?\d+)$");
                if(!match.Success)throw new InvalidOperationException("Unrecognized pilot road identity: "+name);
                return new[]{int.Parse(match.Groups[1].Value),int.Parse(match.Groups[2].Value)};
            }
            bool Pair(ProceduralWorldPlanner.SavedEdge e,int a,int b)=>
                (p.nodes[e.a].id==a&&p.nodes[e.b].id==b)||(p.nodes[e.a].id==b&&p.nodes[e.b].id==a);
            float DistanceToSource(Vector3 q,ProceduralWorldPlanner.SavedEdge e)
            {
                float best=float.PositiveInfinity;
                for(int j=1;j<e.points.Count;j++)
                {
                    Vector3 a=e.points[j-1],d=e.points[j]-a;
                    if(d.sqrMagnitude<1e-10f)continue;
                    best=Mathf.Min(best,Vector3.Distance(q,a+d*Mathf.Clamp01(Vector3.Dot(q-a,d)/d.sqrMagnitude)));
                }
                return best;
            }
            foreach(var g in detected)
            {
                var road=names[g.road];var target=names[g.targetRoad];
                var node=new[]{road.startIntersection,road.endIntersection}.Single(n=>n.name==g.node);
                var finding=new SourceGapFinding{node=g.node,road=g.road,targetRoad=g.targetRoad,start=g.start,target=g.target,
                    distance=g.centerlineDistance,estimatedAsphaltGap=g.estimatedAsphaltGap,sourceNodeId=-1,sourceNodeIndex=-1,sourceStoredDegree=-1};
                var m=Regex.Match(node.name,@"^Pilot_Node_(\d+)$");
                if(!m.Success||g.boundaryTerminal)finding.classification="pilot_boundary_or_omitted_branch";
                else
                {
                    int id=int.Parse(m.Groups[1].Value);
                    finding.sourceNodeId=id;
                    var idMatches=Enumerable.Range(0,p.nodes.Count).Where(i=>p.nodes[i].id==id).ToArray();
                    var positionMatches=idMatches.Where(i=>Vector3.Distance(p.nodes[i].position,g.start)<=.05f&&
                        Vector3.Distance(p.nodes[i].position,node.transform.position)<=.05f).ToArray();
                    finding.sourceIdMatches=idMatches.Length;finding.sourcePositionMatches=positionMatches.Length;
                    if(positionMatches.Length!=1)
                        finding.classification="source_node_identity_unresolved";
                    else
                    {
                        int index=positionMatches[0];
                        finding.sourceNodeIndex=index;
                        finding.sourceStoredDegree=p.nodes[index].degree;
                        var incident=all.Where(x=>x.edge.a==index||x.edge.b==index).ToArray();
                        finding.connectedDegree=incident.Count(x=>x.kind=="connected");
                        finding.detachedDegree=incident.Count(x=>x.kind=="detached");
                        finding.authoredDegree=incident.Count(x=>x.kind=="authored");
                        foreach(var x in incident)
                        {
                            var e=x.edge;int a=p.nodes[e.a].id,b=p.nodes[e.b].id;
                            bool represented=roads.Any(r=>{
                                var ids=RoadIds(r.name);
                                return Pair(e,ids[0],ids[1])&&
                                    (r.startIntersection==node||r.endIntersection==node);});
                            finding.incidentEdges.Add(new SourceGapEdge{kind=x.kind,a=a,b=b,sourceIndexA=e.a,sourceIndexB=e.b,
                                opposite=p.nodes[e.a==index?e.b:e.a].position,represented=represented});
                        }
                        var ids=RoadIds(road.name);var targetIds=RoadIds(target.name);
                        var targetSource=all.Where(x=>x.kind=="connected"&&Pair(x.edge,targetIds[0],targetIds[1])&&DistanceToSource(g.target,x.edge)<=.05f).ToArray();
                        bool own=incident.Count(x=>x.kind=="connected"&&Pair(x.edge,ids[0],ids[1])&&DistanceToSource(g.start,x.edge)<=.05f)==1;
                        if(!own||targetSource.Length!=1)finding.classification="source_road_identity_unresolved";
                        else if(incident.Length==1&&finding.connectedDegree==1&&finding.sourceStoredDegree==1&&finding.incidentEdges[0].represented)
                            finding.classification="source_graph_dead_end";
                        else finding.classification="source_has_additional_or_inconsistent_branches";
                    }
                }
                // Broad feasibility screen of a possible 8.5m road + 2.2m
                // sidewalks + .25m on each side; never a construction approval.
                var strip=CourtFootprint.Strip(PilotXZ(g.start),PilotXZ(g.target),13.4f);
                finding.reservationHits=p.lots.Concat(p.parks).Select(x=>x.bounds).Concat(p.protectedAreas).Count(r=>strip.Hits(r));
                foreach(var c in root.GetComponentsInChildren<Collider>(false))
                {
                    if(!c.enabled||c==terrain)continue;
                    if(c.transform.IsChildOf(roadRoot))
                    {
                        if(c.transform.IsChildOf(road.transform)||c.transform.IsChildOf(target.transform))continue;
                        if(strip.Hits(InfillBounds(c.bounds))){finding.otherRoadHits++;if(finding.obstacleNames.Count<80)finding.obstacleNames.Add(c.transform.parent.name+"/"+c.name);}
                    }
                    else if(strip.Hits(InfillBounds(c.bounds)))
                    {finding.otherColliderHits++;if(finding.obstacleNames.Count<80)finding.obstacleNames.Add(c.transform.parent.name+"/"+c.name);}
                }
                int steps=Mathf.Max(1,Mathf.CeilToInt(g.centerlineDistance));
                for(int side=-1;side<=1;side++)
                {
                    float prev=0;bool prevValid=false;
                    for(int k=0;k<=steps;k++)
                    {
                        var q=Vector2.Lerp(PilotXZ(g.start),PilotXZ(g.target),k/(float)steps)+strip.right*(side*6.45f);
                        finding.terrainSamples++;
                        bool valid=PilotSurfaceRay(terrain,q,Mathf.Lerp(g.start.y,g.target.y,k/(float)steps),out float y);
                        if(!valid)finding.missingTerrainSamples++;
                        if(valid&&prevValid)finding.maxSampledGrade=Mathf.Max(finding.maxSampledGrade,Mathf.Abs(y-prev)/(g.centerlineDistance/steps));
                        prev=y;prevValid=valid;
                    }
                }
                finding.obstacleNames.Sort(StringComparer.Ordinal);
                report.gaps.Add(finding);
            }
            report.findings=report.gaps.Count;
            report.confirmedSourceDeadEnds=report.gaps.Count(x=>x.classification=="source_graph_dead_end");
            report.unresolved=report.findings-report.confirmedSourceDeadEnds;
            return report;
        }

        private static void VerifyRepairedRoadDriveProof(Scene scene,GameObject root,SplineRoad[] roads,RoadRepairReport repair,
            DistrictAuditReport audit,ProceduralWorldPlanner.PreviewSnapshot checkpoint,string gapPath)
        {
            if(repair.retainedBuildings!=audit.buildings||repair.retainedProps!=audit.props||repair.retainedAccessMeshes!=audit.accessMeshes)
                throw new InvalidOperationException("Repair and original district audit disagree.");
            if(!File.Exists(gapPath))throw new InvalidOperationException("Run Review Repaired Road Gaps Against Source first.");
            var stored=JsonUtility.FromJson<SourceGapReport>(File.ReadAllText(gapPath));
            string dir=Path.GetDirectoryName(scene.path).Replace('\\','/');
            string repairPath=dir+"/RoadRepairReport_"+scene.name.Substring("RoadRepairPilot_".Length)+".json";
            Physics.SyncTransforms();
            VerifyRepairGeometry(root,roads,repair);
            var actual=AnalyzeSourceGaps(scene,root,roads,repair:repair,repairPath:repairPath,checkpointPath:audit.checkpoint,p:checkpoint);
            if(stored==null||JsonUtility.ToJson(actual)!=JsonUtility.ToJson(stored)||actual.unresolved!=0)
                throw new InvalidOperationException("Source road-gap review unresolved or changed; wide driving remains blocked on repair.");
            Debug.Log("[ProceduralWorld] V9.1b REPAIRED DRIVE EVIDENCE READY: "+gapPath+"; "+actual.confirmedSourceDeadEnds+" source graph dead ends; repaired curbs rechecked. Static/dynamic driving checks still required.");
        }

        [MenuItem("Tools/Delivery Driver/City/District Validation/Review Repaired Road Gaps Against Source",false,23)]
        private static void RunSourceGapReview()
        {
            try
            {
                var scene=SceneManager.GetActiveScene();
                if(EditorApplication.isPlayingOrWillChangePlaymode||EditorApplication.isCompiling||PilotManualDriveWindow.HasLiveSession||
                    SceneManager.sceneCount!=1||scene.isDirty||!scene.name.StartsWith("RoadRepairPilot_",StringComparison.Ordinal)||
                    !scene.path.StartsWith("Assets/ProceduralPilotTests/Istanbul_Buildings_Wide_",StringComparison.Ordinal))
                    throw new InvalidOperationException("Open only the clean saved RoadRepairPilot in Edit Mode.");
                string dir=Path.GetDirectoryName(scene.path).Replace('\\','/');
                var repair=ReadRoadRepairProof(scene,dir,out string repairPath,out string output);
                var shops=ReadDistrictMixed(repair.sourceScene,dir,out _,out _);
                var audits=Directory.GetFiles(dir,"DistrictAudit_*.json").OrderByDescending(x=>x,StringComparer.Ordinal)
                    .Select(x=>JsonUtility.FromJson<DistrictAuditReport>(File.ReadAllText(x)));
                var audit=audits.FirstOrDefault(a=>a!=null&&a.sourceScene==repair.sourceScene&&a.sourceSha256==repair.sourceSha256);
                if(audit==null||audit.fingerprint!=shops.fingerprint||audit.buildings!=repair.retainedBuildings||audit.props!=repair.retainedProps||
                    audit.accessMeshes!=repair.retainedAccessMeshes||audit.roads!=repair.roads||audit.roadComponents!=1||
                    string.IsNullOrEmpty(audit.checkpoint)||!File.Exists(audit.checkpoint)||new FileInfo(audit.checkpoint).Length>150L*1024*1024)
                    throw new InvalidOperationException("Matching original district audit and local checkpoint required.");
                var checkpoint=JsonUtility.FromJson<ProceduralWorldPlanner.PreviewSnapshot>(File.ReadAllText(audit.checkpoint));
                if(checkpoint==null||checkpoint.format!=1||checkpoint.fingerprint!=audit.fingerprint||checkpoint.scenePath!="Assets/Scenes/GameScene.unity")
                    throw new InvalidOperationException("Source checkpoint fingerprint differs.");
                var root=scene.GetRootGameObjects().Single(x=>x.name=="PW Physical Pilot - Neighborhood and Buildings");
                var roads=root.GetComponentsInChildren<SplineRoad>(false);
                Physics.SyncTransforms();VerifyRepairGeometry(root,roads,repair);
                var result=AnalyzeSourceGaps(scene,root,roads,repair,repairPath,audit.checkpoint,checkpoint);
                if(scene.isDirty||InfillHash(scene.path)!=result.sceneSha256||InfillHash(repairPath)!=result.repairReportSha256||
                    InfillHash(audit.checkpoint)!=result.checkpointSha256)
                    throw new InvalidOperationException("Source changed during road-gap review.");
                File.WriteAllText(output,JsonUtility.ToJson(result,true));AssetDatabase.ImportAsset(output);
                Debug.Log("[ProceduralWorld] V9.1b SOURCE ROAD GAP REVIEW "+(result.unresolved==0?"COMPLETE: ":"UNRESOLVED: ")+output+
                    "; source nodes "+result.sourceNodes+", duplicate ID groups "+result.duplicateIdGroups+" (negative "+result.duplicateNegativeIdGroups+"); "+
                    string.Join(" | ",result.gaps.Select(g=>g.node+" "+g.classification+" index "+g.sourceNodeIndex+" ID/position matches "+
                    g.sourceIdMatches+"/"+g.sourcePositionMatches+" source degree "+g.connectedDegree+
                    "/"+g.detachedDegree+"/"+g.authoredDegree+", corridor reservation/collider/other road "+g.reservationHits+"/"+g.otherColliderHits+"/"+g.otherRoadHits+
                    ", sampled grade "+(g.maxSampledGrade*100).ToString("F2")+"%"))+
                    "; no road added, source unchanged. Full Generate locked.");
                Selection.activeObject=AssetDatabase.LoadAssetAtPath<TextAsset>(output);
            }
            catch(Exception ex){Debug.LogError("[ProceduralWorld] V9.1b SOURCE GAP REVIEW BLOCKED: "+ex.Message);Debug.LogException(ex);}
        }
    }
}

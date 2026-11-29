using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using TrafficSystem.Spline;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace DeliveryDriver.EditorTools
{
    public sealed partial class ProceduralWorldGeneratorWindow
    {
        private const string BlockMenu="Tools/Delivery Driver/City/Plan Residential Courts in Dense Pilot";
        private const string ClearBlockMenu="Tools/Delivery Driver/City/Hide Residential Court Plan";
        // Design only. A proposal is not a physical pedestrian connection,
        // a new road, a building instance or permission to unlock Generate.
        [Serializable] private sealed class CourtHouse
        {
            public string prefab;
            public Vector3 position;
            public float yaw,width,depth;
            public Vector2[] footprint,approach;
            public float groundRelief;
        }
        [Serializable] private sealed class CourtProposal
        {
            public string entranceRoad;
            public Vector3 sidewalkEntry,axisEnd;
            public float length,width,groundRelief,entryHeightDifference,entryTransitionLength;
            public Vector2[] corridor;
            public List<CourtHouse> houses=new List<CourtHouse>();
        }
        [Serializable] private sealed class UrbanBlockDesign
        {
            public int number;
            public float centerlineArea;
            public Vector2[] boundary;
            public string[] boundaryRoads;
            public int checkedCourts,entryRejected,corridorRejected,groundRejected,seamRejected,houseFitRejected,physicalAxisRejected,layoutPass;
            public int stationRejected,footprintRejected,branchSpaceRejected,packingOverlapRejected,houseGroundRejected,branchGroundRejected;
            public string status;
            public CourtProposal proposal;
        }
        [Serializable] private sealed class UrbanBlockReport
        {
            public string sourceScene,sourceSha256,fingerprint,checkpoint,limitation,modelPolicy;
            public int originalBuildings,existingInfill,closedBlocks,measuredResidentialModels,proposedCourts,proposedHouses,priorCourts,priorHouses;
            public List<UrbanBlockDesign> blocks=new List<UrbanBlockDesign>();
        }
        private sealed class BlockArc
        {
            public int from,to;
            public SplineRoad road;
            public bool forward;
            public List<Vector2> points;
            public BlockArc reverse;
            public float Angle=>Mathf.Atan2(points[1].y-points[0].y,points[1].x-points[0].x);
        }
        private sealed class BlockFace
        {
            public List<BlockArc> arcs;
            public Vector2[] polygon;
            public float area;
        }
        private static UrbanBlockReport displayedBlocks;
        [MenuItem(BlockMenu,false,9)]
        private static void RunBlockDesign()
        {
            try{PlanBlockDesign();}
            catch(OperationCanceledException){Debug.Log("[ProceduralWorld] V8.3 court design cancelled.");}
            catch(Exception ex){Debug.LogException(ex);}
            finally{EditorUtility.ClearProgressBar();}
        }
        [MenuItem(ClearBlockMenu,false,10)]
        private static void ClearBlockDesign()
        {
            SceneView.duringSceneGui-=DrawBlockDesign;
            displayedBlocks=null;SceneView.RepaintAll();
        }
        private static float BlockSignedArea(IReadOnlyList<Vector2> points)
        {
            if(points.Count<3)return 0f;
            Vector2 origin=points[0];double sum=0;
            for(int i=0;i<points.Count;i++)
            {
                Vector2 a=points[i]-origin,b=points[(i+1)%points.Count]-origin;
                sum+=(double)a.x*b.y-(double)a.y*b.x;
            }
            return (float)(sum*.5);
        }
        private static bool BlockContains(Vector2[] polygon,Vector2 p)
        {
            bool inside=false;
            for(int i=0,j=polygon.Length-1;i<polygon.Length;j=i++)
            {
                Vector2 a=polygon[i],b=polygon[j];
                if((a.y>p.y)!=(b.y>p.y)&&p.x<(b.x-a.x)*(p.y-a.y)/(b.y-a.y)+a.x)inside=!inside;
            }
            return inside;
        }
        private static Vector2[] BlockCorners(Vector2 center,Vector2 across,Vector2 along,float halfWidth,float halfLength)=>
            new[]{center-across*halfWidth-along*halfLength,center+across*halfWidth-along*halfLength,
                center+across*halfWidth+along*halfLength,center-across*halfWidth+along*halfLength};
        private static bool BlockContainsRect(Vector2[] polygon,Rect rect)
        {
            var corners=BlockCorners(rect.center,Vector2.right,Vector2.up,rect.width*.5f,rect.height*.5f);
            if(corners.Any(p=>!BlockContains(polygon,p)))return false;
            // Corners alone are insufficient for concave blocks.
            for(int i=0;i<polygon.Length;i++)
                if(ProceduralWorldPlanner.SegmentHitsRect(polygon[i],polygon[(i+1)%polygon.Length],rect,0f))return false;
            return true;
        }
        private static List<BlockFace> ExtractBlockFaces(IEnumerable<BlockArc> edges)
        {
            var arcs=edges.ToList();
            var at=arcs.GroupBy(e=>e.from).ToDictionary(g=>g.Key,g=>g.OrderBy(e=>e.Angle).ThenBy(e=>e.to).ToList());
            var visited=new HashSet<BlockArc>();
            var faces=new List<BlockFace>();
            foreach(var first in arcs)
            {
                if(visited.Contains(first))continue;
                var ring=new List<BlockArc>();var seen=new HashSet<BlockArc>();var current=first;
                bool closed=false;
                while(current!=null&&seen.Add(current)&&!visited.Contains(current))
                {
                    ring.Add(current);visited.Add(current);
                    var next=at[current.to];int reverse=next.IndexOf(current.reverse);
                    if(reverse<0)throw new InvalidOperationException("Missing reverse block arc.");
                    current=next[(reverse+next.Count-1)%next.Count];
                    if(current==first){closed=true;break;}
                }
                // Exterior / spur walks can revisit nodes. Do not invent a
                // face from them or from the artificial crop boundary.
                if(!closed||ring.Count<3||ring.Select(e=>e.from).Distinct().Count()!=ring.Count)continue;
                var poly=ring.SelectMany(e=>e.points.Take(e.points.Count-1)).ToArray();
                float area=BlockSignedArea(poly);
                if(area<100f)continue;
                faces.Add(new BlockFace{arcs=ring,polygon=poly,area=area});
            }
            return faces.OrderByDescending(f=>f.area).ThenBy(f=>f.arcs.Min(a=>a.from)).ToList();
        }
        internal static bool PilotBlockDesignSmoke()
        {
            var points=new[]{new Vector2(0,0),new Vector2(20,0),new Vector2(20,20),new Vector2(0,20),new Vector2(-10,0)};
            var arcs=new List<BlockArc>();
            void Edge(int a,int b)
            {
                var f=new BlockArc{from=a,to=b,points=new List<Vector2>{points[a],points[b]}};
                var r=new BlockArc{from=b,to=a,points=new List<Vector2>{points[b],points[a]}};
                f.reverse=r;r.reverse=f;arcs.Add(f);arcs.Add(r);
            }
            Edge(0,1);Edge(1,2);Edge(2,3);Edge(3,0);Edge(0,2);Edge(0,4);
            var faces=ExtractBlockFaces(arcs);
            var concave=new[]{new Vector2(0,0),new Vector2(20,0),new Vector2(20,20),
                new Vector2(12,20),new Vector2(12,8),new Vector2(8,8),new Vector2(8,20),new Vector2(0,20)};
            return faces.Count==2&&faces.All(f=>Mathf.Abs(f.area-200f)<.01f)&&
                BlockContainsRect(concave,new Rect(1,1,5,5))&&!BlockContainsRect(concave,new Rect(4,12,12,4));
        }
        private static void PlanBlockDesign(UrbanBlockReport accepted=null, string acceptedPath=null,bool expand=false,bool precise=false)
        {
            Scene source=SceneManager.GetActiveScene();
            if(EditorApplication.isPlayingOrWillChangePlaymode||EditorApplication.isCompiling||PilotManualDriveWindow.HasLiveSession||
                PrefabStageUtility.GetCurrentPrefabStage()!=null||SceneManager.sceneCount!=1||source.isDirty||
                !source.name.StartsWith(precise?"NeighborhoodPilot_":expand?"CourtPilot_":"DensePilot_",StringComparison.Ordinal)||
                !source.path.StartsWith("Assets/ProceduralPilotTests/Istanbul_Buildings_Wide_",StringComparison.Ordinal))
                throw new InvalidOperationException(precise?"Open only the clean saved V8.5 NeighborhoodPilot in Edit Mode.":expand?"Open only the clean saved V8.4 CourtPilot in Edit Mode.":"Open only the clean saved DensePilot scene in Edit Mode.");
            ClearBlockDesign();
            string dir=Path.GetDirectoryName(source.path).Replace('\\','/');
            string evidence=File.ReadAllText(dir+"/PilotReport.txt");
            PhysicalCourtReport earlier=null;
            var prior=precise?ReadPriorNeighborhoodReport(source,dir,out earlier):expand?ReadPriorCourtReport(source,dir):null;
            string densePath=expand?(earlier??prior).sourceScene:source.path;
            var infill=JsonUtility.FromJson<InfillReport>(File.ReadAllText(dir+"/InfillReport_"+Path.GetFileNameWithoutExtension(densePath).Substring("DensePilot_".Length)+".json"));
            var fp=Regex.Match(evidence,@"source fingerprint ([A-F0-9]{64});");
            var bounds=Regex.Match(evidence,@"tile \[\d+,\d+\] \(x:(-?[0-9.]+), y:(-?[0-9.]+), width:([0-9.]+), height:([0-9.]+)\)");
            if(!fp.Success||!bounds.Success||infill==null||infill.scene!=densePath||infill.fingerprint!=fp.Groups[1].Value||
                infill.placed<1||infill.records==null||infill.records.Count!=infill.candidates||
                infill.records.Count(r=>r.placed)!=infill.placed||
                !evidence.StartsWith("V7.4 PHYSICAL BUILDING PILOT PASS: "+dir+"/PhysicalPilot.unity;")||
                !evidence.Contains("V7.9 wide district"))
                throw new InvalidOperationException("Matching original and infill evidence required.");
            float Num(int i)=>float.Parse(bounds.Groups[i].Value,CultureInfo.InvariantCulture);
            Rect region=new Rect(Num(1)+1f,Num(2)+1f,Num(3)-2f,Num(4)-2f);
            if(!InfillFinite(region)||(Num(3)!=500f&&Num(3)!=375f)||Num(4)!=Num(3))throw new InvalidOperationException("Invalid district bounds.");
            string fingerprint=fp.Groups[1].Value,checkpoints=Path.Combine("Library","ProceduralWorldCheckpoints"),snapshot=null;
            if(accepted!=null&&(accepted.sourceScene!=source.path||accepted.sourceSha256!=InfillHash(source.path)||accepted.fingerprint!=fingerprint||
                accepted.blocks==null||accepted.proposedCourts<1||accepted.proposedHouses<2||accepted.originalBuildings!=infill.originalBuildings||accepted.existingInfill!=infill.placed||
                (!string.IsNullOrEmpty(accepted.modelPolicy)&&accepted.modelPolicy!="family-first-v1")))
                throw new InvalidOperationException("BlockPlan source hash, evidence or policy mismatch.");
            if(prior!=null&&File.Exists(prior.checkpoint))snapshot=prior.checkpoint;
            if(accepted!=null&&!string.IsNullOrEmpty(accepted.checkpoint)&&File.Exists(accepted.checkpoint))snapshot=accepted.checkpoint;
            if(snapshot==null&&Directory.Exists(checkpoints))
                snapshot=Directory.GetDirectories(checkpoints).Where(d=>Path.GetFileName(d).EndsWith(fingerprint.Substring(0,8),StringComparison.Ordinal))
                    .OrderByDescending(d=>d,StringComparer.Ordinal).Select(d=>Path.Combine(d,"final.json")).FirstOrDefault(File.Exists);
            if(snapshot==null)snapshot=EditorUtility.OpenFilePanel("Choose matching final.json",checkpoints,"json");
            if(string.IsNullOrEmpty(snapshot)){if(accepted!=null)throw new OperationCanceledException();return;}
            if(new FileInfo(snapshot).Length>150L*1024*1024)throw new InvalidOperationException("Preview checkpoint too large.");
            var plan=JsonUtility.FromJson<ProceduralWorldPlanner.PreviewSnapshot>(File.ReadAllText(snapshot));
            if(plan==null||plan.format!=1||plan.fingerprint!=fingerprint||plan.scenePath!="Assets/Scenes/GameScene.unity"||
                plan.nodes==null||plan.edges==null||plan.detached==null||plan.links==null||plan.parks==null||plan.lots==null||
                plan.protectedAreas==null||plan.settingsDescription==null)
                throw new InvalidOperationException("Matching complete checkpoint required.");
            var settingsText=plan.settingsDescription.Split('\n').Select(x=>x.Trim()).ToHashSet();
            if(!settingsText.Contains("width=8.5")||!settingsText.Contains("sidewalk=2.2")||!settingsText.Contains("parcelAccessGrade=0.15"))
                throw new InvalidOperationException("Expected verified 8.5m/2.2m road profile.");
            if(plan.lots.Concat(plan.parks).Any(a=>a==null||!InfillFinite(a.bounds))||plan.protectedAreas.Any(a=>!InfillFinite(a)))
                throw new InvalidOperationException("Invalid reservation bounds.");
            var reserved=plan.lots.Concat(plan.parks).Select(a=>a.bounds).Concat(plan.protectedAreas)
                .Where(r=>InfillTouch(region,r)).ToList();
            var sourceEdges=new Dictionary<(int,int),List<Vector3>>();
            var retained=new HashSet<ProceduralWorldPlanner.SavedEdge>(plan.edges);
            var segments=new List<(int a,int b,Vector2 p,Vector2 q)>();
            foreach(var e in plan.edges.Concat(plan.detached).Concat(plan.links))
            {
                if(e==null||e.a<0||e.b<0||e.a>=plan.nodes.Count||e.b>=plan.nodes.Count||
                    e.points==null||e.points.Count<2||e.points.Any(v=>new[]{v.x,v.y,v.z}.Any(f=>float.IsNaN(f)||float.IsInfinity(f))))
                    throw new InvalidOperationException("Invalid checkpoint road.");
                int a=plan.nodes[e.a].id,b=plan.nodes[e.b].id;
                if(retained.Contains(e)&&e.sector=="İstanbul")
                {
                    if(sourceEdges.ContainsKey((a,b)))throw new InvalidOperationException("Duplicate source road key.");
                    sourceEdges.Add((a,b),e.points);
                }
                for(int i=1;i<e.points.Count;i++)
                {
                    Vector2 x=PilotXZ(e.points[i-1]),y=PilotXZ(e.points[i]);
                    if(InfillTouch(InfillPad(PilotBox(new[]{x,y}),10f),region))segments.Add((a,b,x,y));
                }
            }
            var root=source.GetRootGameObjects().Single(o=>o.name=="PW Physical Pilot - Neighborhood and Buildings");
            var roadRoot=root.transform.Find("Roads and junction visuals");
            var old=root.transform.Find("Buildings - verified pilot lots");
            var extra=root.transform.Find("V8.2 Supplemental compact buildings");
            var oldAccess=root.transform.Find("Pedestrian approaches - verified local mesh");
            var extraAccess=root.transform.Find("V8.2 Supplemental pedestrian approaches");
            var props=root.transform.Find("V8.0 Roadside decoration - verified footprints");
            var parks=root.transform.Find("V8.1 Planned park interiors");
            if(new[]{roadRoot,old,extra,oldAccess,extraAccess,props,parks}.Any(t=>t==null)||
                old.childCount!=infill.originalBuildings||extra.childCount!=infill.placed||
                oldAccess.childCount!=old.childCount||extraAccess.childCount!=extra.childCount||
                props.childCount!=infill.originalProps||parks.GetComponentsInChildren<BoxCollider>(false).Count(c=>c.enabled)!=infill.originalParkProps)
                throw new InvalidOperationException("Existing dense pilot counts differ from evidence.");
            var roads=roadRoot.GetComponentsInChildren<SplineRoad>(false).OrderBy(r=>r.name,StringComparer.Ordinal).ToArray();
            if(roads.Length!=InfillCount(evidence,@"; roads (\d+) \(")||roads.Any(r=>!r.IsUsable))throw new InvalidOperationException("Road scope differs.");
            var terrain=root.GetComponentsInChildren<TerrainCollider>(false).Single();
            Physics.SyncTransforms();
            var priorRoots=expand?VerifyAllPriorCourtRoots(root.transform,prior,earlier,infill,roads.Length):Array.Empty<Transform>();
            var occupied=new[]{old,extra,oldAccess,extraAccess,props,parks}.Concat(priorRoots).SelectMany(t=>t.GetComponentsInChildren<Collider>(false))
                .Where(c=>c.enabled).Select(c=>InfillPad(InfillBounds(c.bounds),.5f)).ToList();
            var triangles=new List<PavedTriangle>();
            foreach(var f in roadRoot.GetComponentsInChildren<MeshFilter>(false))
            {
                if(f.sharedMesh==null)continue;
                var v=f.sharedMesh.vertices.Select(x=>PilotXZ(f.transform.TransformPoint(x))).ToArray();var idx=f.sharedMesh.triangles;
                for(int i=0;i<idx.Length;i+=3)
                {
                    Vector2 a=v[idx[i]],b=v[idx[i+1]],c=v[idx[i+2]];
                    triangles.Add(new PavedTriangle{a=a,b=b,c=c,bounds=PilotBox(new[]{a,b,c})});
                }
            }
            if(triangles.Count==0)throw new InvalidOperationException("Missing actual paved geometry.");
            var arcs=new List<BlockArc>();
            foreach(var road in roads)
            {
                var id=Regex.Match(road.name,@"^Pilot_Road_(-?\d+)_(-?\d+)_piece_(-?\d+)_(-?\d+)$");
                if(!id.Success)throw new InvalidOperationException("Unknown pilot road identity "+road.name);
                int a=int.Parse(id.Groups[1].Value),b=int.Parse(id.Groups[2].Value);
                if(!sourceEdges.TryGetValue((a,b),out var original))throw new InvalidOperationException("Missing exact source road "+road.name);
                if(a!=int.Parse(id.Groups[3].Value)||b!=int.Parse(id.Groups[4].Value))continue;
                if(road.ControlPointCount!=1+3*(original.Count-1))throw new InvalidOperationException("Whole road anchor count differs "+road.name);
                for(int i=0;i<original.Count;i++)
                    if(Vector3.Distance(road.GetControlPoint(3*i),original[i])>.01f)
                        throw new InvalidOperationException("Whole road anchor differs "+road.name);
                var points=original.Select(PilotXZ).ToList();
                if(points.Zip(points.Skip(1),(x,y)=>Vector2.Distance(x,y)).Any(d=>d<.001f))throw new InvalidOperationException("Degenerate block edge.");
                var f=new BlockArc{from=a,to=b,road=road,forward=true,points=points};
                var rev=new BlockArc{from=b,to=a,road=road,forward=false,points=points.AsEnumerable().Reverse().ToList()};
                f.reverse=rev;rev.reverse=f;arcs.Add(f);arcs.Add(rev);
            }
            var faces=ExtractBlockFaces(arcs);
            var models=new List<PilotPrefab>();
            foreach(var item in RoadsideBuildingPlacementTool.ReadPreviewFootprints().OrderBy(x=>x.name,StringComparer.Ordinal))
            {
                // Only explicitly residential-named catalogue assets;
                // no commercial substitution or arbitrary resizing.
                string name=Path.GetFileNameWithoutExtension(item.name);
                if(!name.StartsWith("Building_House",StringComparison.OrdinalIgnoreCase)&&
                    !name.StartsWith("Building_Apartment",StringComparison.OrdinalIgnoreCase))continue;
                var asset=AssetDatabase.LoadAssetAtPath<GameObject>(item.name);
                if(asset==null||!asset.activeSelf||asset.GetComponentsInChildren<MonoBehaviour>(true).Length>0||
                    asset.GetComponentsInChildren<Rigidbody>(true).Length>0||asset.GetComponentsInChildren<Animator>(true).Length>0||
                    !asset.GetComponentsInChildren<MeshRenderer>(true).Any(r=>r.enabled)||
                    !RoadsideBuildingPlacementTool.TryCalculatePreciseLocalBounds(asset.transform,out Bounds b))continue;
                Vector3 scale=asset.transform.localScale;float w=b.size.x*scale.x,d=b.size.z*scale.z;
                if(scale.x<=0||scale.y<=0||scale.z<=0||b.size.y*scale.y<1f||w<1.2f||w>24f||d<2f||d>24f)continue;
                models.Add(new PilotPrefab{path=item.name,asset=asset,bounds=b,scale=scale,width=w,depth=d});
            }
            string hash=InfillHash(source.path);
            bool familyFirst=accepted==null||accepted.modelPolicy=="family-first-v1";
            var report=new UrbanBlockReport{modelPolicy=precise?"oriented-neighborhood-v1":expand?"neighborhood-v1":familyFirst?"family-first-v1":null,
                priorCourts=(prior?.courts??0)+(earlier?.courts??0),priorHouses=(prior?.houses??0)+(earlier?.houses??0),sourceScene=source.path,sourceSha256=hash,fingerprint=fingerprint,checkpoint=snapshot,
                originalBuildings=infill.originalBuildings,existingInfill=infill.placed,closedBlocks=faces.Count,
                measuredResidentialModels=models.Count,limitation="Design proposals only; no constructed access, building, mesh, collider or driving validation. Closed whole-road faces only."};
            var chosenShapes=new List<CourtFootprint>();
            bool Free(BlockFace face,Rect r,int entranceA=-1,int entranceB=-1)
            {
                return PilotRectInside(region,r)&&BlockContainsRect(face.polygon,r)&&
                    !reserved.Any(x=>InfillTouch(x,r))&&!occupied.Any(x=>InfillTouch(x,r))&&
                    !triangles.Any(t=>InfillTouch(t.bounds,r)&&PilotTriangleOverlapsRect(t.a,t.b,t.c,r))&&
                    !segments.Any(s=>!((s.a==entranceA&&s.b==entranceB)||(s.a==entranceB&&s.b==entranceA))&&
                        ProceduralWorldPlanner.SegmentHitsRect(s.p,s.q,r,6.7f));
            }
            // Screen the long court in its own orientation; a world AABB
            // alone would incorrectly include asphalt at angled entrances.
            bool CourtFree(BlockFace face,Vector2 c,Vector2 x,Vector2 z,float w,float d,int entranceA,int entranceB)
            {
                var corners=BlockCorners(c,x,z,w*.5f,d*.5f);
                Rect box=PilotBox(corners),local=new Rect(-w*.5f,-d*.5f,w,d);
                if(precise)
                {
                    var shape=new CourtFootprint(c,x,z,w*.5f,d*.5f);
                    if(chosenShapes.Any(q=>shape.Hits(q)))return false;
                }
                Vector2 ToLocal(Vector2 q)=>new Vector2(Vector2.Dot(q-c,x),Vector2.Dot(q-c,z));
                if(!PilotRectInside(region,box)||corners.Any(q=>!BlockContains(face.polygon,q)))return false;
                for(int i=0;i<face.polygon.Length;i++)
                    if(ProceduralWorldPlanner.SegmentHitsRect(ToLocal(face.polygon[i]),ToLocal(face.polygon[(i+1)%face.polygon.Length]),local,0f))return false;
                foreach(var obstacle in reserved.Concat(occupied))
                {
                    if(!InfillTouch(box,obstacle))continue;
                    var a=ToLocal(new Vector2(obstacle.xMin,obstacle.yMin));
                    var b=ToLocal(new Vector2(obstacle.xMax,obstacle.yMin));
                    var q=ToLocal(new Vector2(obstacle.xMax,obstacle.yMax));
                    var e=ToLocal(new Vector2(obstacle.xMin,obstacle.yMax));
                    if(PilotTriangleOverlapsRect(a,b,q,local)||PilotTriangleOverlapsRect(a,q,e,local))return false;
                }
                if(triangles.Any(t=>InfillTouch(t.bounds,box)&&PilotTriangleOverlapsRect(ToLocal(t.a),ToLocal(t.b),ToLocal(t.c),local)))return false;
                return !segments.Any(s=>!((s.a==entranceA&&s.b==entranceB)||(s.a==entranceB&&s.b==entranceA))&&
                    ProceduralWorldPlanner.SegmentHitsRect(ToLocal(s.p),ToLocal(s.q),local,6.7f));
            }
            bool GroundGrid(Vector2 c,Vector2 x,Vector2 z,float w,float d,float reference,out float lo,out float hi)
            {
                lo=float.PositiveInfinity;hi=float.NegativeInfinity;
                int nx=Mathf.Max(1,Mathf.CeilToInt(w)),nz=Mathf.Max(1,Mathf.CeilToInt(d));
                for(int j=0;j<=nz;j++)for(int i=0;i<=nx;i++)
                {
                    Vector2 q=c+x*Mathf.Lerp(-w*.5f,w*.5f,i/(float)nx)+z*Mathf.Lerp(-d*.5f,d*.5f,j/(float)nz);
                    if(!PilotSurfaceRay(terrain,q,reference,out float y))return false;
                    lo=Mathf.Min(lo,y);hi=Mathf.Max(hi,y);
                }
                return true;
            }
            if(accepted!=null&&(accepted.closedBlocks!=faces.Count||accepted.blocks.Count!=faces.Count||accepted.measuredResidentialModels!=models.Count))
                throw new InvalidOperationException("BlockPlan face/catalogue scope changed.");
            var neighborhoodFamilies=new Dictionary<string,int>(StringComparer.OrdinalIgnoreCase);
            foreach(var previous in new[]{earlier,prior}.Where(x=>x!=null))foreach(var h in previous.builtHouses){string f=CourtModelFamily(h.prefab);neighborhoodFamilies.TryGetValue(f,out int n);neighborhoodFamilies[f]=n+1;}
            for(int layoutPass=1;layoutPass<=(expand?2:1);layoutPass++)
            foreach(var face in faces)
            {
                int faceNumber=faces.IndexOf(face)+1;
                if(expand&&layoutPass>1&&!report.blocks.Any(r=>r.number==faceNumber&&r.proposal!=null))continue;
                var rec=new UrbanBlockDesign{number=faceNumber,layoutPass=layoutPass,centerlineArea=face.area,boundary=face.polygon,
                    boundaryRoads=face.arcs.Select(a=>a.road.name).ToArray(),status="No screened residential court proposal"};
                report.blocks.Add(rec);
                UrbanBlockDesign requested=accepted==null?null:accepted.blocks[rec.number-1];
                if(accepted!=null)
                {
                    if(requested==null||requested.number!=rec.number||Mathf.Abs(requested.centerlineArea-rec.centerlineArea)>.01f||
                        requested.boundaryRoads==null||!requested.boundaryRoads.SequenceEqual(rec.boundaryRoads)||requested.boundary==null||
                        !requested.boundary.SequenceEqual(rec.boundary))throw new InvalidOperationException("BlockPlan face changed: "+rec.number);
                    if(requested.proposal?.houses==null||requested.proposal.houses.Count==0)continue;
                }
                if(face.area<10000f||models.Count==0){rec.status=face.area<10000f?"Small block: keep existing street frontage":"No measured residential model";continue;}
                if(EditorUtility.DisplayCancelableProgressBar("V8.3 urban court design","Block "+rec.number,rec.number/(float)faces.Count))
                    throw new OperationCanceledException();
                CourtProposal best=null;
                foreach(var arc in face.arcs)
                {
                    float len=arc.road.GetTotalLength();
                    var sidewalk=arc.road.transform.Find("Sidewalks")?.GetComponent<MeshCollider>();
                    for(float d=25f;d<=len-25f;d+=expand?4f:8f)
                    {
                        float t=arc.road.DistanceToT(arc.forward?d:len-d);Vector3 center=arc.road.GetPoint(t);
                        if(Vector2.Distance(PilotXZ(center),arc.points[0])<25f-.01f||
                            Vector2.Distance(PilotXZ(center),arc.points[arc.points.Count-1])<25f-.01f)continue;
                        Vector2 tangent=PilotXZ(arc.road.GetTangent(t)).normalized*(arc.forward?1f:-1f);
                        if(tangent.sqrMagnitude<.99f)continue;
                        Vector2 inward=new Vector2(-tangent.y,tangent.x);
                        Vector2 entry=PilotXZ(center)+inward*6.4f;
                        if(!PilotSurfaceRay(sidewalk,entry,center.y,out float entryY)||
                            !PilotSurfaceRay(sidewalk,entry-tangent*1.5f,center.y,out float leftY)||
                            !PilotSurfaceRay(sidewalk,entry+tangent*1.5f,center.y,out float rightY)||
                            Mathf.Max(entryY,Mathf.Max(leftY,rightY))-Mathf.Min(entryY,Mathf.Min(leftY,rightY))>.02f){rec.entryRejected++;continue;}
                        foreach(float length in expand?new[]{60f,50f,45f,35f,30f,25f}:new[]{60f,45f,30f})
                        {
                            if(requested!=null&&(requested.proposal.entranceRoad!=arc.road.name||requested.proposal.length!=length||
                                Vector2.Distance(PilotXZ(requested.proposal.sidewalkEntry),entry)>.001f))continue;
                            rec.checkedCourts++;
                            if(rec.checkedCourts%24==0&&EditorUtility.DisplayCancelableProgressBar("V8.3 urban court design",
                                "Block "+rec.number+", candidates "+rec.checkedCourts,rec.number/(float)faces.Count))
                                throw new OperationCanceledException();
                            Vector2 start=entry+inward*.35f,end=start+inward*length,mid=(start+end)*.5f;
                            Vector2[] strip=BlockCorners(mid,tangent,inward,1.5f,length*.5f);
                            Rect stripBox=PilotBox(strip);
                            if(!CourtFree(face,mid,tangent,inward,3f,length,arc.from,arc.to)){rec.corridorRejected++;continue;}
                            if(!GroundGrid(mid,tangent,inward,3f,length,center.y,out float lo,out float hi)||hi-lo>.10f||
                                Mathf.Max(Mathf.Abs(entryY-(hi+.02f)),Mathf.Max(Mathf.Abs(leftY-(hi+.02f)),Mathf.Abs(rightY-(hi+.02f))))/3f>.15f){rec.groundRejected++;continue;}
                            // Verify the remaining short seam zone against
                            // reservations/objects, not the intentional sidewalk overlap.
                            Rect seam=PilotBox(BlockCorners((entry+start)*.5f,tangent,inward,1.5f,.175f));
                            if(reserved.Any(r=>InfillTouch(r,seam))||occupied.Any(r=>InfillTouch(r,seam))||
                                (precise&&chosenShapes.Any(q=>q.Hits(CourtFootprint.Strip(entry,start,3f))))||
                                (expand&&!CourtEntryPavementClear(roadRoot,arc.road,entry,inward))){rec.seamRejected++;continue;}
                            // Compare two deterministic packing layouts on the same screened corridor.
                            foreach(bool compact in expand?new[]{false,true}:new[]{false})
                            {
                            var proposal=new CourtProposal{entranceRoad=arc.road.name,sidewalkEntry=new Vector3(entry.x,entryY,entry.y),
                                axisEnd=new Vector3(end.x,hi+.02f,end.y),length=length,width=3f,corridor=strip,
                                groundRelief=hi-lo,entryHeightDifference=Mathf.Abs(entryY-(hi+.02f)),entryTransitionLength=3f};
                            var used=new List<Rect>{stripBox};
                            var usedShapes=new List<CourtFootprint>{CourtFootprint.Strip(entry,end,3f)};
                            var uses=new Dictionary<string,int>();
                            var familyUses=new Dictionary<string,int>();
                            foreach(int side in new[]{-1,1})
                            {
                                Vector2 outward=tangent*side;
                                for(float station=expand?10f:14f;station<length-5f;station+=expand?2f:4f)
                                {
                                    Vector2 anchor=start+inward*station;
                                    foreach(var model in models.OrderBy(m=>familyFirst&&familyUses.TryGetValue(CourtModelFamily(m.path),out int familyCount)?familyCount:0)
                                        .ThenBy(m=>expand&&neighborhoodFamilies.TryGetValue(CourtModelFamily(m.path),out int priorCount)?priorCount:0)
                                        .ThenBy(m=>uses.TryGetValue(m.path,out int n)?n:0).ThenByDescending(m=>(compact?-1f:1f)*m.width*m.depth).ThenBy(m=>m.path,StringComparer.Ordinal))
                                    {
                                        if(station-model.width*.5f<5f||station+model.width*.5f>length-1f){rec.stationRejected++;continue;}
                                        // Try longer private approaches only if the near placement fails.
                                        bool fitted=false;
                                        foreach(float branchLength in expand?new[]{3f,5f,7f}:new[]{3f})
                                        {
                                        float front=1.5f+branchLength,branchCenter=1.5f+branchLength*.5f;
                                        Vector2 footprintCenter=anchor+outward*(front+model.depth*.5f);
                                        var footprint=BlockCorners(footprintCenter,inward,outward,model.width*.5f,model.depth*.5f);
                                        Rect padded=InfillPad(PilotBox(footprint),1f);
                                        // A short proposed branch from the
                                        // court edge to the nominal facade.
                                        var branch=BlockCorners(anchor+outward*branchCenter,inward,outward,.6f,branchLength*.5f);
                                        Rect branchBox=PilotBox(branch);
                                        var houseShape=new CourtFootprint(footprintCenter,inward,outward,model.width*.5f+1f,model.depth*.5f+1f);
                                        // Screen the real physical branch, including its intentional 5cm overlap.
                                        var branchShape=CourtFootprint.Strip(anchor+outward*1.45f,anchor+outward*front,1.2f);
                                        if(!(precise?CourtFree(face,houseShape.center,houseShape.right,houseShape.along,houseShape.halfWidth*2f,houseShape.halfLength*2f,-1,-1):Free(face,padded)))
                                        {rec.footprintRejected++;continue;}
                                        if(!(precise?CourtFree(face,branchShape.center,branchShape.right,branchShape.along,branchShape.halfWidth*2f,branchShape.halfLength*2f,-1,-1):Free(face,branchBox)))
                                        {rec.branchSpaceRejected++;continue;}
                                        if(precise?usedShapes.Any(q=>q.Hits(houseShape))||usedShapes.Skip(1).Any(q=>q.Hits(branchShape)):
                                            used.Any(r=>InfillTouch(r,padded))||used.Skip(1).Any(r=>InfillTouch(r,branchBox)))
                                        {rec.packingOverlapRejected++;continue;}
                                        if(!GroundGrid(footprintCenter,inward,outward,model.width,model.depth,center.y,out float bh0,out float bh1)||
                                            bh1-bh0>PilotFoundationRelief){rec.houseGroundRejected++;continue;}
                                        if(!GroundGrid(anchor+outward*branchCenter,inward,outward,1.2f,branchLength,center.y,out float al,out float ah)||
                                            ah-al>.10f||Mathf.Abs(bh1-hi)>.30f||
                                            (expand&&!CourtBranchGroundClear(terrain,anchor,outward,inward,branchLength,hi+.02f,bh1+.02f)))
                                        {rec.branchGroundRejected++;continue;}
                                        Quaternion rot=Quaternion.LookRotation(new Vector3(-outward.x,0,-outward.y),Vector3.up);
                                        Vector3 offset=rot*Vector3.Scale(new Vector3(model.bounds.center.x,model.bounds.min.y,model.bounds.center.z),model.scale);
                                        proposal.houses.Add(new CourtHouse{prefab=model.path,
                                            position=new Vector3(footprintCenter.x,bh1+.02f,footprintCenter.y)-offset,
                                            yaw=rot.eulerAngles.y,width=model.width,depth=model.depth,footprint=footprint,approach=branch,groundRelief=bh1-bh0});
                                        used.Add(padded);used.Add(branchBox);usedShapes.Add(houseShape);usedShapes.Add(branchShape);uses.TryGetValue(model.path,out int count);uses[model.path]=count+1;
                                        string family=CourtModelFamily(model.path);familyUses.TryGetValue(family,out int fc);familyUses[family]=fc+1;
                                        fitted=true;break;
                                        }
                                        if(fitted)break;
                                    }
                                }
                            }
                            if(proposal.houses.Count<2){rec.houseFitRejected++;continue;}
                            if(best==null||proposal.houses.Count>best.houses.Count||
                                (proposal.houses.Count==best.houses.Count&&((familyFirst&&CourtFamilyCount(proposal)>CourtFamilyCount(best))||
                                 ((!familyFirst||CourtFamilyCount(proposal)==CourtFamilyCount(best))&&proposal.length<best.length))))
                            {
                                if(expand)
                                {
                                    try{PlanPhysicalCourtAxis(proposal,sidewalk,terrain,region,true);}
                                    catch(InvalidOperationException){rec.physicalAxisRejected++;continue;}
                                }
                                best=proposal;
                            }
                            }
                        }
                    }
                }
                if(requested!=null&&(best==null||JsonUtility.ToJson(best)!=JsonUtility.ToJson(requested.proposal)))
                    throw new InvalidOperationException("Accepted court no longer reproduces exactly in block "+rec.number+"; no scene created.");
                if(best!=null)
                {
                    rec.proposal=best;rec.status="Screened local residential court design, physical build pending";
                    report.proposedCourts++;report.proposedHouses+=best.houses.Count;
                    if(precise)chosenShapes.Add(CourtFootprint.Strip(PilotXZ(best.sidewalkEntry),PilotXZ(best.axisEnd),3f).Inflated(.5f));
                    else occupied.Add(expand?InfillPad(PilotBox(best.corridor.Concat(new[]{PilotXZ(best.sidewalkEntry)})),.5f):PilotBox(best.corridor));
                    if(expand&&!precise)
                    {
                        var entry=PilotXZ(best.sidewalkEntry);var direction=(PilotXZ(best.axisEnd)-entry).normalized;var across=new Vector2(-direction.y,direction.x);
                        occupied.Add(InfillPad(PilotBox(BlockCorners(entry+direction*.175f,across,direction,1.5f,.175f)),.5f));
                    }
                    foreach(var h in best.houses)
                    {
                        if(precise)
                        {
                            chosenShapes.Add(CourtFootprint.House(h));
                            chosenShapes.Add(CourtFootprint.Branch(h).Inflated(.5f));
                        }
                        else{occupied.Add(InfillPad(PilotBox(h.footprint),1f));occupied.Add(expand?InfillPad(PilotBox(h.approach),.5f):PilotBox(h.approach));}
                        if(expand){string f=CourtModelFamily(h.prefab);neighborhoodFamilies.TryGetValue(f,out int n);neighborhoodFamilies[f]=n+1;}
                    }
                }
            }
            if(source.isDirty||SceneManager.GetActiveScene()!=source||SceneManager.sceneCount!=1||InfillHash(source.path)!=hash)
                throw new InvalidOperationException("Source changed during read-only design.");
            if(accepted!=null)
            {
                if(report.proposedCourts!=accepted.proposedCourts||report.proposedHouses!=accepted.proposedHouses)
                    throw new InvalidOperationException("Accepted court totals changed.");
                // The short seam is intentionally adjacent to the entrance sidewalk only.
                // Recheck all other actual paved meshes and reserved/occupied footprints before building.
                foreach(var b in report.blocks.Where(x=>x.proposal!=null&&x.proposal.houses.Count>0))
                {
                    var p=b.proposal;var entry=PilotXZ(p.sidewalkEntry);var inward=(PilotXZ(p.axisEnd)-entry).normalized;
                    var across=new Vector2(-inward.y,inward.x);var mid=entry+inward*.175f;
                    var local=new Rect(-1.5f,-.175f,3f,.35f);Vector2 Local(Vector2 q)=>new Vector2(Vector2.Dot(q-mid,across),Vector2.Dot(q-mid,inward));
                    var allowed=roads.Single(r=>r.name==p.entranceRoad).transform.Find("Sidewalks");
                    foreach(var f in roadRoot.GetComponentsInChildren<MeshFilter>(false))
                    {
                        if(f.transform==allowed||f.sharedMesh==null)continue;
                        var verts=f.sharedMesh.vertices.Select(v=>Local(PilotXZ(f.transform.TransformPoint(v)))).ToArray();var ids=f.sharedMesh.triangles;
                        for(int i=0;i<ids.Length;i+=3)if(PilotTriangleOverlapsRect(verts[ids[i]],verts[ids[i+1]],verts[ids[i+2]],local))
                            throw new InvalidOperationException("Court entry seam overlaps non-entrance pavement: "+f.name);
                    }
                }
                BuildAcceptedCourts(source,dir,region,report,acceptedPath,infill,evidence);
                return;
            }
            string output=dir+(precise?"/UrbanPlan_":expand?"/NeighborhoodPlan_":"/BlockPlan_")+DateTime.UtcNow.ToString("yyyyMMdd_HHmmss")+"_"+Guid.NewGuid().ToString("N").Substring(0,8)+".json";
            File.WriteAllText(output,JsonUtility.ToJson(report,true));AssetDatabase.ImportAsset(output);
            if(expand)
            {
                Debug.Log((precise?"[ProceduralWorld] V8.6 ORIENTED URBAN PLAN ":"[ProceduralWorld] V8.5 NEIGHBORHOOD PLAN ")+(report.proposedCourts>0?"READY: ":"NONE: ")+output+
                    "; new courts "+report.proposedCourts+", new houses "+report.proposedHouses+"; "+string.Join(" | ",report.blocks.Select(r=>
                        "block "+r.number+" pass "+r.layoutPass+": "+r.checkedCourts+" axes, entry "+r.entryRejected+", corridor "+r.corridorRejected+", ground "+r.groundRejected+
                        ", seam "+r.seamRejected+", packing "+r.houseFitRejected+" layouts, physical axis "+r.physicalAxisRejected+", houses "+(r.proposal?.houses.Count??0)+
                        (precise?", house space/branch space/packing overlap/house ground/branch ground "+r.footprintRejected+"/"+r.branchSpaceRejected+"/"+r.packingOverlapRejected+"/"+r.houseGroundRejected+"/"+r.branchGroundRejected:"")))+"; source unchanged. Full Generate locked.");
                if(report.proposedCourts>0)BuildAcceptedCourts(source,dir,region,report,output,infill,evidence,prior,earlier);
                else Selection.activeObject=AssetDatabase.LoadAssetAtPath<TextAsset>(output);
                return;
            }
            displayedBlocks=report;SceneView.duringSceneGui+=DrawBlockDesign;SceneView.RepaintAll();
            Debug.Log("[ProceduralWorld] V8.3 RESIDENTIAL COURT PLAN READY: "+output+
                "; closed whole-road blocks "+report.closedBlocks+", residential models "+report.measuredResidentialModels+
                ", proposed courts "+report.proposedCourts+", proposed houses "+report.proposedHouses+
                "; "+string.Join(" | ",report.blocks.Select(b=>"block "+b.number+" "+b.centerlineArea.ToString("F0")+" m2: "+b.status+
                    (b.proposal==null?"":", "+b.proposal.houses.Count+" houses / "+b.proposal.length.ToString("F0")+"m court")))+
                "; design only, no scene or source plan modifications; physical build pending. Full Generate locked.");
            Selection.activeObject=AssetDatabase.LoadAssetAtPath<TextAsset>(output);
            if(Selection.activeObject!=null)EditorGUIUtility.PingObject(Selection.activeObject);
        }
        private static string CourtModelFamily(string path)=>Regex.Replace(Path.GetFileNameWithoutExtension(path),@"_color\d+$","",RegexOptions.IgnoreCase);
        private static int CourtFamilyCount(CourtProposal p)=>p.houses.Select(h=>CourtModelFamily(h.prefab)).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        private static void DrawBlockDesign(SceneView view)
        {
            var report=displayedBlocks;
            if(report==null||SceneManager.GetActiveScene().path!=report.sourceScene||SceneManager.GetActiveScene().isDirty||
                SceneManager.sceneCount!=1||EditorApplication.isPlayingOrWillChangePlaymode)
            {ClearBlockDesign();return;}
            if(Event.current.type!=EventType.Repaint)return;
            Color old=Handles.color;var matrix=Handles.matrix;
            try
            {
                Handles.matrix=Matrix4x4.identity;
                void Outline(Vector2[] points,float y,Color color)
                {
                    Handles.color=color;
                    for(int i=0;i<points.Length;i++)
                    {
                        var a=points[i];var b=points[(i+1)%points.Length];
                        Handles.DrawLine(new Vector3(a.x,y,a.y),new Vector3(b.x,y,b.y));
                    }
                }
                foreach(var b in report.blocks)
                {
                    float y=b.proposal==null?.6f:b.proposal.sidewalkEntry.y+.5f;
                    Outline(b.boundary,y,new Color(.9f,.7f,.2f,1f));
                    var c=PilotBox(b.boundary).center;
                    Handles.Label(new Vector3(c.x,y+2f,c.y),"Block "+b.number+" / "+b.centerlineArea.ToString("F0")+" m2");
                    if(b.proposal==null)continue;
                    Outline(b.proposal.corridor,y,Color.cyan);
                    Handles.color=Color.cyan;Handles.DrawLine(b.proposal.sidewalkEntry+Vector3.up*.5f,b.proposal.axisEnd+Vector3.up*.5f);
                    foreach(var h in b.proposal.houses)
                    {
                        Outline(h.footprint,y,new Color(.2f,1f,.45f,1f));Outline(h.approach,y,Color.cyan);
                    }
                }
            }
            finally{Handles.color=old;Handles.matrix=matrix;}
        }
    }
}

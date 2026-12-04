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
using Object=UnityEngine.Object;

namespace DeliveryDriver.EditorTools
{
    public sealed partial class ProceduralWorldGeneratorWindow
    {
        private const float UrbanLinkWidth=2f;
        [Serializable] private sealed class UrbanLink
        {
            public int from,to,block;
            public Vector2 start,end;
            public float length,grade,seam;
            public int probes;
        }
        [Serializable] private sealed class UrbanLinkReport
        {
            public string sourceScene,sourceSha256,scene,fingerprint,checkpoint,limitation;
            public int buildings,existingCourts,existingAccessMeshes,roadsideProps,parkProps,roads;
            public int pairs,candidates,geometryRejected,groundRejected,selected,componentsBefore,componentsAfter,probes;
            public float totalLength,maxGrade,maxSeam;
            public List<UrbanLink> links=new List<UrbanLink>();
        }
        private sealed class UrbanLinkAxis
        {
            public int block;
            public CourtProposal proposal;
            public Vector2[] boundary;
            public MeshCollider collider;
            public Vector2 Start=>PilotXZ(proposal.sidewalkEntry);
            public Vector2 End=>PilotXZ(proposal.axisEnd);
            public Vector2 Direction=Vector2.zero;
            public CourtFootprint Shape=>CourtFootprint.Strip(Start,End,3f);
        }
        private sealed class UrbanLinkContext
        {
            public Transform root;
            public TerrainCollider terrain;
            public Material material;
            public Rect region;
            public List<UrbanLinkAxis> axes=new List<UrbanLinkAxis>();
            public List<Rect> obstacles=new List<Rect>();
            public List<PavedTriangle> pavement=new List<PavedTriangle>();
            public List<(Vector2 a,Vector2 b)> roadSegments=new List<(Vector2,Vector2)>();
        }

        [MenuItem("Tools/Delivery Driver/City/Connect Residential Courts in Urban Pilot",false,14)]
        private static void RunUrbanLinks()
        {
            try{BuildUrbanLinks();}
            catch(OperationCanceledException){Debug.Log("[ProceduralWorld] V8.7 urban links cancelled.");}
            catch(Exception ex){Debug.LogError("[ProceduralWorld] V8.7 URBAN LINKS BLOCKED: "+ex.Message);Debug.LogException(ex);}
            finally{EditorUtility.ClearProgressBar();}
        }

        private static PhysicalCourtReport ReadUrbanLinkSource(Scene source,string dir,out PhysicalCourtReport middle,out PhysicalCourtReport first)=>
            ReadUrbanLinkSource(source.path,dir,out middle,out first);

        private static PhysicalCourtReport ReadUrbanLinkSource(string scenePath,string dir,out PhysicalCourtReport middle,out PhysicalCourtReport first)
        {
            string path=dir+"/UrbanReport_"+Path.GetFileNameWithoutExtension(scenePath).Substring("UrbanPilot_".Length)+".json";
            var r=JsonUtility.FromJson<PhysicalCourtReport>(File.ReadAllText(path));
            if(r==null||r.scene!=scenePath||string.IsNullOrEmpty(r.sourceScene)||
                !r.sourceScene.StartsWith(dir+"/NeighborhoodPilot_",StringComparison.Ordinal)||
                !File.Exists(r.sourceScene)||InfillHash(r.sourceScene)!=r.sourceSha256||
                string.IsNullOrEmpty(r.blockPlan)||!r.blockPlan.StartsWith(dir+"/UrbanPlan_",StringComparison.Ordinal)||
                !File.Exists(r.blockPlan)||InfillHash(r.blockPlan)!=r.blockPlanSha256||
                r.courts<1||r.houses<2*r.courts||r.accessMeshes!=r.courts+r.houses||r.probes<1||
                r.builtHouses==null||r.builtHouses.Count!=r.houses||r.builtBlocks==null||r.builtBlocks.Count!=r.courts||
                float.IsNaN(r.maxGrade)||r.maxGrade<0||r.maxGrade>.15f||
                float.IsNaN(r.maxSeam)||r.maxSeam<0||r.maxSeam>.02f||
                float.IsNaN(r.maxFoundationRelief)||r.maxFoundationRelief<0||r.maxFoundationRelief>PilotFoundationRelief||
                string.IsNullOrEmpty(r.checkpoint))
                throw new InvalidOperationException("Matching V8.6 UrbanReport, NeighborhoodPilot and UrbanPlan required.");
            middle=ReadPriorNeighborhoodReport(r.sourceScene,dir,out first);
            if(r.fingerprint!=middle.fingerprint||r.priorCourts!=first.courts+middle.courts||r.priorHouses!=first.houses+middle.houses||
                r.priorAccessMeshes!=first.accessMeshes+middle.accessMeshes||r.totalBuildings!=r.originalBuildings+r.existingInfill+r.priorHouses+r.houses)
                throw new InvalidOperationException("V8.4 through V8.6 evidence chain differs.");
            return r;
        }

        private static UrbanLinkContext PrepareUrbanLinks(Scene scene,PhysicalCourtReport[] reports,InfillReport infill,Rect region,
            ProceduralWorldPlanner.PreviewSnapshot checkpoint)
        {
            var c=new UrbanLinkContext{region=region};
            c.root=scene.GetRootGameObjects().Single(o=>o.name=="PW Physical Pilot - Neighborhood and Buildings").transform;
            var old=c.root.Find("Buildings - verified pilot lots");var extra=c.root.Find("V8.2 Supplemental compact buildings");
            var access=c.root.Find("Pedestrian approaches - verified local mesh");var extraAccess=c.root.Find("V8.2 Supplemental pedestrian approaches");
            var props=c.root.Find("V8.0 Roadside decoration - verified footprints");var parks=c.root.Find("V8.1 Planned park interiors");
            var roadRoot=c.root.Find("Roads and junction visuals");
            if(new[]{old,extra,access,extraAccess,props,parks,roadRoot}.Any(t=>t==null)||
                old.childCount!=infill.originalBuildings||extra.childCount!=infill.placed||access.childCount!=old.childCount||
                extraAccess.childCount!=extra.childCount||props.childCount!=infill.originalProps||
                parks.GetComponentsInChildren<BoxCollider>(false).Count(x=>x.enabled)!=infill.originalParkProps)
                throw new InvalidOperationException("Original pilot scope differs.");
            var roads=roadRoot.GetComponentsInChildren<SplineRoad>(false);
            if(roads.Any(r=>!r.IsUsable))throw new InvalidOperationException("Unusable source road.");
            c.terrain=c.root.GetComponentsInChildren<TerrainCollider>(false).Single();
            c.material=access.GetComponentInChildren<MeshRenderer>(false)?.sharedMaterial;
            if(c.material==null||!AssetDatabase.Contains(c.material))throw new InvalidOperationException("Missing persisted path material.");
            var protectedRoots=new List<Transform>{old,extra,access,extraAccess,props,parks};
            for(int k=0;k<reports.Length;k++)
            {
                var r=reports[k];
                var roots=VerifyPriorCourtRoots(c.root,r,infill,roads.Length,k==1,k==2);
                protectedRoots.AddRange(roots);
                if(InfillHash(r.blockPlan)!=r.blockPlanSha256)throw new InvalidOperationException("Prior plan changed.");
                var plan=JsonUtility.FromJson<UrbanBlockReport>(File.ReadAllText(r.blockPlan));
                if(plan==null||plan.sourceScene!=r.sourceScene||plan.sourceSha256!=r.sourceSha256||plan.fingerprint!=r.fingerprint||
                    plan.blocks==null||plan.proposedCourts!=r.courts||plan.proposedHouses!=r.houses||
                    (k==2&&plan.modelPolicy!="oriented-neighborhood-v1"))
                    throw new InvalidOperationException("Court plan evidence mismatch.");
                var blocks=plan.blocks.Where(b=>b.proposal!=null&&b.proposal.houses!=null&&b.proposal.houses.Count>0).ToArray();
                if(blocks.Length!=r.courts||!blocks.Select(b=>b.number).SequenceEqual(r.builtBlocks)||
                    !blocks.SelectMany(b=>b.proposal.houses).Select(h=>JsonUtility.ToJson(h)).SequenceEqual(r.builtHouses.Select(h=>JsonUtility.ToJson(h))))
                    throw new InvalidOperationException("Court plan and built house accounting differ.");
                int index=0;
                foreach(var block in blocks)
                {
                    var p=block.proposal;
                    var mesh=roots[1].GetChild(index).GetComponent<MeshCollider>();
                    var axis=new UrbanLinkAxis{block=block.number,proposal=p,boundary=block.boundary,collider=mesh};
                    axis.Direction=(axis.End-axis.Start).normalized;
                    if(p.width!=3f||p.length<25f||p.length>60f||axis.Direction.sqrMagnitude<.99f||block.boundary==null||block.boundary.Length<3||
                        !axis.Shape.Inside(axis.boundary)||mesh==null||!mesh.gameObject.name.EndsWith(" - 3m pedestrian axis",StringComparison.Ordinal))
                        throw new InvalidOperationException("Prior axis identity or geometry differs.");
                    // Verify the actual persisted axis against the plan across its length.
                    var road=roads.Single(x=>x.name==p.entranceRoad);
                    var expected=PlanPhysicalCourtAxis(p,road.transform.Find("Sidewalks")?.GetComponent<MeshCollider>(),c.terrain,region,k>0);
                    expected.collider=mesh;ValidatePhysicalCourtAxis(expected,c.terrain,out _);
                    // Check mesh extents as well, so a larger unreported mesh cannot be ignored.
                    var box=InfillBounds(mesh.bounds);var wanted=axis.Shape.Bounds;
                    if(Vector2.Distance(box.min,wanted.min)>.01f||Vector2.Distance(box.max,wanted.max)>.01f)
                        throw new InvalidOperationException("Prior axis collider bounds differ.");
                    c.axes.Add(axis);index+=1+p.houses.Count;
                }
                if(index!=roots[1].childCount)throw new InvalidOperationException("Prior axis/branch ordering mismatch.");
            }
            var known=new HashSet<Collider>(c.axes.Select(x=>(Collider)x.collider));
            // Preserve conservative AABBs of all non-axis old structures.
            c.obstacles.AddRange(protectedRoots.SelectMany(t=>t.GetComponentsInChildren<Collider>(false))
                .Where(x=>x.enabled&&!known.Contains(x)).Select(x=>InfillPad(InfillBounds(x.bounds),.5f)));
            c.obstacles.AddRange(checkpoint.lots.Concat(checkpoint.parks).Select(a=>a.bounds).Concat(checkpoint.protectedAreas)
                .Where(r=>InfillTouch(region,r)));
            foreach(var e in checkpoint.edges.Concat(checkpoint.detached).Concat(checkpoint.links))
            {
                if(e==null||e.points==null||e.points.Count<2||e.points.Any(v=>float.IsNaN(v.x)||float.IsInfinity(v.x)||float.IsNaN(v.z)||float.IsInfinity(v.z)))
                    throw new InvalidOperationException("Invalid checkpoint road points.");
                for(int i=1;i<e.points.Count;i++)
                {
                    Vector2 a=PilotXZ(e.points[i-1]),b=PilotXZ(e.points[i]);
                    if(InfillTouch(InfillPad(PilotBox(new[]{a,b}),10f),region))c.roadSegments.Add((a,b));
                }
            }
            foreach(var f in roadRoot.GetComponentsInChildren<MeshFilter>(false))
            {
                if(f.sharedMesh==null)continue;
                var v=f.sharedMesh.vertices.Select(x=>PilotXZ(f.transform.TransformPoint(x))).ToArray();var ids=f.sharedMesh.triangles;
                for(int i=0;i<ids.Length;i+=3)
                {
                    var a=v[ids[i]];var b=v[ids[i+1]];var d=v[ids[i+2]];
                    c.pavement.Add(new PavedTriangle{a=a,b=b,c=d,bounds=PilotBox(new[]{a,b,d})});
                }
            }
            if(c.pavement.Count==0)throw new InvalidOperationException("Missing actual road geometry.");
            return c;
        }

        private static bool UrbanLinkGeometry(UrbanLinkContext c,UrbanLink link,List<CourtFootprint> chosen)
        {
            var a=c.axes[link.from];var b=c.axes[link.to];
            if(a.block!=b.block||a.block!=link.block||!a.boundary.SequenceEqual(b.boundary)||link.length<5f||link.length>80f)
                return false;
            var shape=CourtFootprint.Strip(link.start,link.end,UrbanLinkWidth);
            if(!PilotRectInside(c.region,shape.Bounds)||!shape.Inside(a.boundary)||c.obstacles.Any(r=>shape.Hits(r))||chosen.Any(s=>shape.Hits(s)))return false;
            Vector2 Local(Vector2 q)=>new Vector2(Vector2.Dot(q-shape.center,shape.right),Vector2.Dot(q-shape.center,shape.along));
            var rect=new Rect(-shape.halfWidth,-shape.halfLength,shape.halfWidth*2,shape.halfLength*2);
            if(c.pavement.Any(t=>InfillTouch(t.bounds,shape.Bounds)&&PilotTriangleOverlapsRect(Local(t.a),Local(t.b),Local(t.c),rect))||
                c.roadSegments.Any(s=>ProceduralWorldPlanner.SegmentHitsRect(Local(s.a),Local(s.b),rect,6.7f)))return false;
            for(int i=0;i<c.axes.Count;i++)
            {
                var axis=c.axes[i];
                if(i!=link.from&&i!=link.to){if(shape.Hits(axis.Shape.Inflated(.5f)))return false;continue;}
                Vector2 anchor=i==link.from?link.start:link.end;
                float run=Vector2.Distance(axis.Start,axis.End),station=Vector2.Dot(anchor-axis.Start,axis.Direction);
                if(station<7.99f||station>run-1.49f||Vector2.Distance(anchor,axis.Start+axis.Direction*station)>.005f)return false;
                // Only the local +/-4m junction on each intended axis is exempt.
                // A link must not run along, recross or cut another part of that axis.
                float lo=station-4f,hi=station+4f;
                if(lo>0f&&shape.Hits(CourtFootprint.Strip(axis.Start,axis.Start+axis.Direction*lo,3f).Inflated(.5f)))return false;
                if(hi<run&&shape.Hits(CourtFootprint.Strip(axis.Start+axis.Direction*hi,axis.End,3f).Inflated(.5f)))return false;
            }
            return true;
        }

        private static bool TryUrbanLinkMesh(UrbanLinkContext c,UrbanLink link,out PilotApproach result)
        {
            result=null;
            var a=c.axes[link.from];var b=c.axes[link.to];
            var direction=(link.end-link.start).normalized;var across=new Vector2(-direction.y,direction.x);
            int steps=Mathf.CeilToInt(link.length/.5f);
            var top=new Vector3[(steps+1)*3];var bottom=new Vector3[top.Length];var tris=new List<int>();
            var y0=new float[3];var y1=new float[3];float grade=0f;
            for(int j=0;j<3;j++)
            {
                var offset=across*((j-1)*UrbanLinkWidth*.5f);
                if(!PilotSurfaceRay(a.collider,link.start+offset,a.proposal.axisEnd.y,out y0[j])||
                    !PilotSurfaceRay(b.collider,link.end+offset,b.proposal.axisEnd.y,out y1[j]))return false;
            }
            for(int i=0;i<=steps;i++)for(int j=0;j<3;j++)
            {
                float t=i/(float)steps;Vector2 q=Vector2.Lerp(link.start,link.end,t)+across*((j-1)*UrbanLinkWidth*.5f);
                float y=Mathf.Lerp(y0[j],y1[j],t)+.003f;
                if(!PilotSurfaceRay(c.terrain,q,y,out float g)||y<g-.001f||y-g>.35f)return false;
                // Wherever this link overlaps either intended surface, preserve its level.
                foreach(var axis in new[]{a,b})
                    if(PilotSurfaceRay(axis.collider,q,y,out float oldY)&&Mathf.Abs(oldY-y)>.02f)return false;
                int k=i*3+j;top[k]=new Vector3(q.x,y,q.y);bottom[k]=new Vector3(q.x,Mathf.Min(y-.005f,g-.02f),q.y);
            }
            void Tri(int a0,int b0,int c0)
            {
                if(Vector3.Cross(top[b0]-top[a0],top[c0]-top[a0]).y<0){int swap=b0;b0=c0;c0=swap;}
                tris.Add(a0);tris.Add(b0);tris.Add(c0);
                grade=Mathf.Max(grade,PilotTriangleGrade(top[a0],top[b0],top[c0]));
            }
            for(int i=0;i<steps;i++)for(int j=0;j<2;j++){int k=i*3+j;Tri(k,k+1,k+3);Tri(k+1,k+4,k+3);}
            if(grade>.15f)return false;
            for(int i=0;i<tris.Count;i+=3)
            {
                var x=top[tris[i]];var y=top[tris[i+1]];var z=top[tris[i+2]];
                foreach(var q in new[]{(x+y+z)/3f,(x+y)*.5f,(x+z)*.5f,(y+z)*.5f})
                {
                    if(!PilotSurfaceRay(c.terrain,PilotXZ(q),q.y,out float g)||q.y<g-.001f||q.y-g>.35f)return false;
                    foreach(var axis in new[]{a,b})
                        if(PilotSurfaceRay(axis.collider,PilotXZ(q),q.y,out float oldY)&&Mathf.Abs(oldY-q.y)>.02f)return false;
                }
            }
            result=new PilotApproach{top=top,bottom=bottom,triangles=tris.ToArray(),bounds=PilotBox(top.Select(PilotXZ)),
                length=link.length,grade=grade,sidewalk=a.collider};
            return true;
        }

        private static int ValidateUrbanLink(UrbanLinkContext c,UrbanLink link,PilotApproach mesh,out float seam)
        {
            int probes=ValidatePhysicalCourtAxis(mesh,c.terrain,out seam);
            var end=c.axes[link.to].collider;
            int n=mesh.top.Length;
            for(int col=0;col<2;col++)
            {
                var a=(mesh.top[n-3+col]+mesh.top[n-2+col])*.5f;var b=(mesh.top[n-6+col]+mesh.top[n-5+col])*.5f;
                var q=Vector3.Lerp(a,b,.02f);
                if(!PilotSurfaceRay(mesh.collider,PilotXZ(q),q.y,out float y)||!PilotSurfaceRay(end,PilotXZ(q),q.y,out float sy))
                    throw new InvalidOperationException("Second court link seam missing.");
                seam=Mathf.Max(seam,Mathf.Abs(y-sy));probes++;
            }
            // Probe transition surfaces along both junctions, not just the endpoints.
            foreach(var axis in new[]{c.axes[link.from],c.axes[link.to]})
                for(int i=0;i<mesh.triangles.Length;i+=3)
                {
                    Vector3 q=(mesh.top[mesh.triangles[i]]+mesh.top[mesh.triangles[i+1]]+mesh.top[mesh.triangles[i+2]])/3f;
                    if(!PilotSurfaceRay(axis.collider,PilotXZ(q),q.y,out float sy))continue;
                    if(!PilotSurfaceRay(mesh.collider,PilotXZ(q),q.y,out float y))throw new InvalidOperationException("Link junction surface missing.");
                    seam=Mathf.Max(seam,Mathf.Abs(y-sy));probes++;
                }
            if(seam>.02f)throw new InvalidOperationException("Court link seam exceeds 2cm.");
            return probes;
        }

        private static IEnumerable<Vector2> UrbanLinkAnchors(UrbanLinkAxis a)
        {
            float run=Vector2.Distance(a.Start,a.End);
            for(float d=8f;d<run-1.5f;d+=4f)yield return a.Start+a.Direction*d;
            yield return a.End-a.Direction*1.5f;
        }

        private static void BuildUrbanLinks()
        {
            var source=SceneManager.GetActiveScene();
            if(EditorApplication.isPlayingOrWillChangePlaymode||EditorApplication.isCompiling||PilotManualDriveWindow.HasLiveSession||
                PrefabStageUtility.GetCurrentPrefabStage()!=null||SceneManager.sceneCount!=1||source.isDirty||
                !source.name.StartsWith("UrbanPilot_",StringComparison.Ordinal)||!source.path.StartsWith("Assets/ProceduralPilotTests/Istanbul_Buildings_Wide_",StringComparison.Ordinal))
                throw new InvalidOperationException("Open only the clean saved V8.6 UrbanPilot in Edit Mode.");
            string dir=Path.GetDirectoryName(source.path).Replace('\\','/'),hash=InfillHash(source.path);
            var last=ReadUrbanLinkSource(source,dir,out var middle,out var first);
            var reports=new[]{first,middle,last};
            string infillPath=dir+"/InfillReport_"+Path.GetFileNameWithoutExtension(first.sourceScene).Substring("DensePilot_".Length)+".json";
            var infill=JsonUtility.FromJson<InfillReport>(File.ReadAllText(infillPath));
            string evidencePath=dir+"/PilotReport.txt",evidence=File.ReadAllText(evidencePath);
            var fp=Regex.Match(evidence,@"source fingerprint ([A-F0-9]{64});");
            var bounds=Regex.Match(evidence,@"tile \[\d+,\d+\] \(x:(-?[0-9.]+), y:(-?[0-9.]+), width:([0-9.]+), height:([0-9.]+)\)");
            if(infill==null||infill.scene!=first.sourceScene||infill.fingerprint!=last.fingerprint||!fp.Success||fp.Groups[1].Value!=last.fingerprint||
                !bounds.Success||!evidence.StartsWith("V7.4 PHYSICAL BUILDING PILOT PASS: "+dir+"/PhysicalPilot.unity;")||!evidence.Contains("V7.9 wide district"))
                throw new InvalidOperationException("Missing original pilot scope evidence.");
            float Num(int i)=>float.Parse(bounds.Groups[i].Value,CultureInfo.InvariantCulture);
            var region=new Rect(Num(1)+1,Num(2)+1,Num(3)-2,Num(4)-2);
            if(!InfillFinite(region)||(Num(3)!=500f&&Num(3)!=375f)||Num(3)!=Num(4))throw new InvalidOperationException("Invalid region.");
            string checkpointPath=last.checkpoint;
            if(!File.Exists(checkpointPath))checkpointPath=EditorUtility.OpenFilePanel("Choose matching final.json","Library/ProceduralWorldCheckpoints","json");
            if(string.IsNullOrEmpty(checkpointPath))return;
            if(new FileInfo(checkpointPath).Length>150L*1024*1024)throw new InvalidOperationException("Checkpoint too large.");
            var checkpoint=JsonUtility.FromJson<ProceduralWorldPlanner.PreviewSnapshot>(File.ReadAllText(checkpointPath));
            if(checkpoint==null||checkpoint.format!=1||checkpoint.fingerprint!=last.fingerprint||checkpoint.scenePath!="Assets/Scenes/GameScene.unity"||
                checkpoint.lots==null||checkpoint.parks==null||checkpoint.protectedAreas==null||checkpoint.edges==null||checkpoint.detached==null||checkpoint.links==null||
                checkpoint.settingsDescription==null||checkpoint.lots.Concat(checkpoint.parks).Any(a=>a==null||!InfillFinite(a.bounds))||
                checkpoint.protectedAreas.Any(r=>!InfillFinite(r)))throw new InvalidOperationException("Matching complete checkpoint required.");
            var profile=checkpoint.settingsDescription.Split('\n').Select(x=>x.Trim()).ToHashSet();
            if(!profile.Contains("width=8.5")||!profile.Contains("sidewalk=2.2")||!profile.Contains("parcelAccessGrade=0.15"))
                throw new InvalidOperationException("Unexpected road profile.");
            var evidenceFiles=reports.SelectMany((r,i)=>new[]{r.sourceScene,r.blockPlan,dir+"/"+new[]{"CourtReport_","NeighborhoodReport_","UrbanReport_"}[i]+
                Path.GetFileNameWithoutExtension(r.scene).Substring(new[]{"CourtPilot_","NeighborhoodPilot_","UrbanPilot_"}[i].Length)+".json"})
                .Concat(new[]{source.path,checkpointPath,infillPath,evidencePath}).Distinct().ToDictionary(x=>x,x=>InfillHash(x));
            void CheckEvidence()
            {
                if(source.isDirty||evidenceFiles.Any(e=>InfillHash(e.Key)!=e.Value))throw new InvalidOperationException("Source or evidence changed.");
            }
            Physics.SyncTransforms();
            var context=PrepareUrbanLinks(source,reports,infill,region,checkpoint);
            var report=new UrbanLinkReport{sourceScene=source.path,sourceSha256=hash,fingerprint=last.fingerprint,checkpoint=checkpointPath,
                buildings=last.totalBuildings,existingCourts=context.axes.Count,existingAccessMeshes=reports.Sum(r=>r.accessMeshes),
                roadsideProps=infill.originalProps,parkProps=infill.originalParkProps,roads=last.roads,componentsBefore=context.axes.Count,
                limitation="Interior direct pedestrian links only. Components count court axes linked by new connectors, excluding existing street sidewalk routes. No agent, traffic, delivery or driving validation."};
            var viable=new List<UrbanLink>();
            for(int i=0;i<context.axes.Count;i++)for(int j=i+1;j<context.axes.Count;j++)
            {
                if(context.axes[i].block!=context.axes[j].block)continue;
                report.pairs++;
                if(EditorUtility.DisplayCancelableProgressBar("V8.7 direct court links","Court pair "+report.pairs,report.pairs/(float)(context.axes.Count*context.axes.Count)))
                    throw new OperationCanceledException();
                foreach(var a in UrbanLinkAnchors(context.axes[i]))foreach(var b in UrbanLinkAnchors(context.axes[j]))
                {
                    var link=new UrbanLink{from=i,to=j,block=context.axes[i].block,start=a,end=b,length=Vector2.Distance(a,b)};
                    report.candidates++;
                    if(!UrbanLinkGeometry(context,link,new List<CourtFootprint>())){report.geometryRejected++;continue;}
                    if(!TryUrbanLinkMesh(context,link,out var mesh)){report.groundRejected++;continue;}
                    link.grade=mesh.grade;viable.Add(link);
                }
            }
            // Shortest feasible independent links first; no loops or crossing connectors.
            var selectedShapes=new List<CourtFootprint>();var parent=Enumerable.Range(0,context.axes.Count).ToArray();
            int Find(int i){while(parent[i]!=i)i=parent[i];return i;}
            foreach(var link in viable.OrderBy(x=>x.length).ThenBy(x=>x.from).ThenBy(x=>x.to))
            {
                int a=Find(link.from),b=Find(link.to);
                if(a==b||!UrbanLinkGeometry(context,link,selectedShapes))continue;
                selectedShapes.Add(CourtFootprint.Strip(link.start,link.end,UrbanLinkWidth).Inflated(.5f));
                parent[a]=b;report.links.Add(link);report.totalLength+=link.length;
            }
            report.selected=report.links.Count;report.componentsAfter=report.componentsBefore-report.selected;
            CheckEvidence();
            string suffix=DateTime.UtcNow.ToString("yyyyMMdd_HHmmss")+"_"+Guid.NewGuid().ToString("N").Substring(0,8);
            string planPath=dir+"/LinkPlan_"+suffix+".json";
            File.WriteAllText(planPath,JsonUtility.ToJson(report,true));AssetDatabase.ImportAsset(planPath);
            string planHash=InfillHash(planPath);
            Debug.Log("[ProceduralWorld] V8.7 URBAN LINK PLAN "+(report.selected>0?"READY: ":"NONE: ")+planPath+
                "; pairs "+report.pairs+", candidates "+report.candidates+", geometry rejected "+report.geometryRejected+", surface rejected "+report.groundRejected+
                ", selected "+report.selected+", total length "+report.totalLength.ToString("F2")+"m, interior components "+report.componentsBefore+" -> "+report.componentsAfter+
                "; Full Generate locked.");
            if(report.selected==0){Selection.activeObject=AssetDatabase.LoadAssetAtPath<TextAsset>(planPath);return;}
            if(!EditorUtility.DisplayDialog("Build direct court links?","Build "+report.selected+" screened pedestrian links in a separate scene. All existing buildings and assets remain unchanged.",
                "Build separate scene","Cancel"))return;
            CheckEvidence();
            string dest=dir+"/ConnectedUrbanPilot_"+suffix+".unity",folder=dir+"/LinkAssets_"+suffix,json=dir+"/LinkReport_"+suffix+".json";
            Scene copy=default;bool owned=false,folderOwned=false,jsonOwned=false,saved=false;
            var built=new List<PilotApproach>();
            try
            {
                if(SceneManager.GetActiveScene()!=source||SceneManager.sceneCount!=1||InfillHash(planPath)!=planHash)
                    throw new InvalidOperationException("Source or plan changed after confirmation.");
                if(!AssetDatabase.CopyAsset(source.path,dest))throw new InvalidOperationException("Could not copy UrbanPilot.");
                owned=true;copy=EditorSceneManager.OpenScene(dest,OpenSceneMode.Additive);
                if(copy==source||!copy.IsValid()||!copy.isLoaded||SceneManager.sceneCount!=2||!SceneManager.SetActiveScene(copy))
                    throw new InvalidOperationException("Invalid scene copy.");
                Physics.SyncTransforms();
                var cc=PrepareUrbanLinks(copy,reports,infill,region,checkpoint);
                var watched=cc.root.GetComponentsInChildren<MeshFilter>(false).Select(f=>(Object)f.sharedMesh)
                    .Concat(cc.root.GetComponentsInChildren<MeshRenderer>(false).SelectMany(r=>r.sharedMaterials).Cast<Object>())
                    .Concat(new Object[]{cc.terrain.terrainData}).Where(x=>x!=null).Distinct().ToArray();
                if(watched.Any(x=>!AssetDatabase.Contains(x)||EditorUtility.IsDirty(x)))throw new InvalidOperationException("Existing shared assets not clean.");
                if(cc.axes.Count!=report.existingCourts)throw new InvalidOperationException("Copied court count changed.");
                if(string.IsNullOrEmpty(AssetDatabase.CreateFolder(dir,Path.GetFileName(folder))))throw new InvalidOperationException("Could not create link folder.");
                folderOwned=true;
                var root=NewRoot(copy,"V8.7 Direct residential court links",cc.root).transform;
                var shapes=new List<CourtFootprint>();
                foreach(var link in report.links)
                {
                    if(!UrbanLinkGeometry(cc,link,shapes)||!TryUrbanLinkMesh(cc,link,out var mesh))
                        throw new InvalidOperationException("Link clearance or terrain changed in copy.");
                    BuildPilotApproach(copy,root,cc.material,mesh,built.Count);
                    mesh.collider.gameObject.name="Block "+link.block+" - court "+link.from+" to "+link.to;
                    Physics.SyncTransforms();ValidateUrbanLink(cc,link,mesh,out _);
                    built.Add(mesh);shapes.Add(CourtFootprint.Strip(link.start,link.end,UrbanLinkWidth).Inflated(.5f));
                }
                if(PersistPilotMeshes(root.gameObject,folder,"AccessMeshes")!=report.selected||root.childCount!=report.selected)
                    throw new InvalidOperationException("Link persistence/accounting mismatch.");
                Physics.SyncTransforms();
                for(int i=0;i<built.Count;i++)
                {
                    var link=report.links[i];var mesh=built[i];
                    link.probes=ValidateUrbanLink(cc,link,mesh,out float seam);link.seam=seam;link.grade=mesh.grade;
                    report.probes+=link.probes;report.maxSeam=Mathf.Max(report.maxSeam,seam);report.maxGrade=Mathf.Max(report.maxGrade,mesh.grade);
                }
                for(int i=0;i<reports.Length;i++)VerifyPriorCourtRoots(cc.root,reports[i],infill,report.roads,i==1,i==2);
                CheckEvidence();
                if(InfillHash(planPath)!=planHash||watched.Any(x=>x==null||EditorUtility.IsDirty(x)))throw new InvalidOperationException("Existing assets or link plan changed.");
                report.scene=dest;
                if(!EditorSceneManager.SaveScene(copy,dest))throw new InvalidOperationException("Link scene save failed.");
                jsonOwned=true;File.WriteAllText(json,JsonUtility.ToJson(report,true));AssetDatabase.ImportAsset(json);saved=true;
            }
            finally
            {
                bool clean=true;
                if(source.IsValid()&&source.isLoaded&&SceneManager.GetActiveScene()!=source)SceneManager.SetActiveScene(source);
                var loose=(!saved&&copy.IsValid()&&copy.isLoaded)?copy.GetRootGameObjects().SelectMany(g=>g.GetComponentsInChildren<MeshFilter>(true))
                    .Select(f=>f.sharedMesh).Where(m=>m!=null&&!AssetDatabase.Contains(m)).Distinct().ToArray():Array.Empty<Mesh>();
                if(copy.IsValid()&&copy.isLoaded&&!EditorSceneManager.CloseScene(copy,true))clean=false;
                if(!saved)
                {
                    foreach(var mesh in loose)if(mesh!=null)Object.DestroyImmediate(mesh);
                    if(owned&&!AssetDatabase.DeleteAsset(dest))clean=false;
                    if(folderOwned&&!AssetDatabase.DeleteAsset(folder))clean=false;
                    if(jsonOwned&&File.Exists(json)&&!AssetDatabase.DeleteAsset(json))clean=false;
                }
                CheckEvidence();
                if(!clean||!source.IsValid()||SceneManager.GetActiveScene()!=source||SceneManager.sceneCount!=1||InfillHash(planPath)!=planHash)
                    throw new InvalidOperationException("Link cleanup/source verification failed.");
            }
            Debug.Log("[ProceduralWorld] V8.7 PHYSICAL URBAN LINKS PASS: "+dest+"; retained buildings "+report.buildings+
                ", courts "+report.existingCourts+", direct links "+report.selected+", length "+report.totalLength.ToString("F2")+" m, interior components "+
                report.componentsBefore+" -> "+report.componentsAfter+", probes "+report.probes+", max grade "+(report.maxGrade*100f).ToString("F2")+
                "%, max seam "+report.maxSeam.ToString("F4")+" m; "+json+"; source unchanged. Full Generate locked.");
            Selection.activeObject=AssetDatabase.LoadAssetAtPath<SceneAsset>(dest);
            if(Selection.activeObject!=null)EditorGUIUtility.PingObject(Selection.activeObject);
        }
    }
}

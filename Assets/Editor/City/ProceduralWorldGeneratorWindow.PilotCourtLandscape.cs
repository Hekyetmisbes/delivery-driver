using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object=UnityEngine.Object;

namespace DeliveryDriver.EditorTools
{
    public sealed partial class ProceduralWorldGeneratorWindow
    {
        [Serializable] private sealed class CourtLandscapeProp
        {
            public string kind,prefab;
            public int court,block;
            public Vector2 center;
            public Vector3 position;
            public float yaw,width,depth,height,groundMin,groundMax;
        }
        [Serializable] private sealed class CourtLandscapeReport
        {
            public string sourceScene,sourceSha256,scene,fingerprint,checkpoint,linkReport,linkReportSha256,limitation;
            public int buildings,roads,existingCourts,existingLinks,existingAccessMeshes,existingProps;
            public int candidates,geometryRejected,groundRejected,groundProbes,colliderProbes,trees,benches,bushes,landscapedCourts;
            public float maxGroundRelief;
            public List<CourtLandscapeProp> props=new List<CourtLandscapeProp>();
        }
        private sealed class CourtLandscapeModel
        {
            public string kind,path;
            public GameObject asset;
            public Bounds bounds;
            public Vector3 scale;
            public float Width=>bounds.size.x*scale.x;
            public float Depth=>bounds.size.z*scale.z;
            public float Height=>bounds.size.y*scale.y;
        }

        [MenuItem("Tools/Delivery Driver/City/Landscape Connected Residential Courts",false,15)]
        private static void RunCourtLandscape()
        {
            try{BuildCourtLandscape();}
            catch(OperationCanceledException){Debug.Log("[ProceduralWorld] V8.8 court landscape cancelled.");}
            catch(Exception ex){Debug.LogError("[ProceduralWorld] V8.8 COURT LANDSCAPE BLOCKED: "+ex.Message);Debug.LogException(ex);}
            finally{EditorUtility.ClearProgressBar();}
        }

        private static bool LandscapeFinite(float f)=>!float.IsNaN(f)&&!float.IsInfinity(f);
        private static List<CourtLandscapeModel> CourtLandscapeModels()
        {
            var result=new List<CourtLandscapeModel>();
            // Same native-scale, previously used LowPolyCity decoration catalogue.
            foreach(var item in new[]{
                ("tree","Natures/Natures_Cube Tree.prefab"),("tree","Natures/Natures_Fir Tree.prefab"),
                ("tree","Natures/Natures_Big Tree.prefab"),("bench","Props/Props_Bench_1.prefab"),
                ("bench","Props/Props_Bench_2.prefab"),("bush","Natures/Natures_Bush_01.prefab"),
                ("bush","Natures/Natures_Bush_02.prefab")})
            {
                string path="Assets/ThirdParty/LowPolyCity/Prefab/"+item.Item2;
                var asset=AssetDatabase.LoadAssetAtPath<GameObject>(path);
                if(asset==null||!asset.activeSelf||asset.GetComponentsInChildren<MonoBehaviour>(true).Length>0||
                    asset.GetComponentsInChildren<Rigidbody>(true).Length>0||asset.GetComponentsInChildren<Animator>(true).Length>0||
                    asset.GetComponentsInChildren<LODGroup>(true).Length>0||
                    !asset.GetComponentsInChildren<MeshRenderer>(true).Any(r=>r.enabled)||
                    !RoadsideBuildingPlacementTool.TryCalculatePreciseLocalBounds(asset.transform,out Bounds bounds))continue;
                var m=new CourtLandscapeModel{kind=item.Item1,path=path,asset=asset,bounds=bounds,scale=asset.transform.localScale};
                if(new[]{m.Width,m.Depth,m.Height,m.scale.x,m.scale.y,m.scale.z}.Any(v=>!LandscapeFinite(v)||v<=0f)||
                    m.Width<.05f||m.Depth<.05f||m.Height<.1f||m.Width>16f||m.Depth>16f||m.Height>24f)continue;
                result.Add(m);
            }
            if(!new[]{"tree","bench","bush"}.All(k=>result.Any(m=>m.kind==k)))
                throw new InvalidOperationException("Measured native tree, bench and bush catalogue required.");
            return result;
        }

        private static UrbanLinkReport ReadLandscapeLinks(Scene source,string dir,out string planPath,out string reportPath)=>
            ReadLandscapeLinks(source.path,dir,out planPath,out reportPath);

        private static UrbanLinkReport ReadLandscapeLinks(string scenePath,string dir,out string planPath,out string reportPath)
        {
            string suffix=Path.GetFileNameWithoutExtension(scenePath).Substring("ConnectedUrbanPilot_".Length);
            planPath=dir+"/LinkPlan_"+suffix+".json";reportPath=dir+"/LinkReport_"+suffix+".json";
            var plan=JsonUtility.FromJson<UrbanLinkReport>(File.ReadAllText(planPath));
            var r=JsonUtility.FromJson<UrbanLinkReport>(File.ReadAllText(reportPath));
            if(plan==null||r==null||r.scene!=scenePath||!string.IsNullOrEmpty(plan.scene)||
                string.IsNullOrEmpty(r.sourceScene)||!r.sourceScene.StartsWith(dir+"/UrbanPilot_",StringComparison.Ordinal)||
                !File.Exists(r.sourceScene)||InfillHash(r.sourceScene)!=r.sourceSha256||
                plan.sourceScene!=r.sourceScene||plan.sourceSha256!=r.sourceSha256||plan.fingerprint!=r.fingerprint||
                plan.checkpoint!=r.checkpoint||plan.buildings!=r.buildings||plan.roads!=r.roads||
                plan.roadsideProps!=r.roadsideProps||plan.parkProps!=r.parkProps||plan.existingCourts!=r.existingCourts||
                plan.existingAccessMeshes!=r.existingAccessMeshes||r.selected<1||r.probes<1||plan.selected!=r.selected||
                plan.componentsBefore!=r.componentsBefore||plan.componentsAfter!=r.componentsAfter||
                r.componentsBefore!=r.existingCourts||r.componentsAfter!=r.componentsBefore-r.selected||
                r.componentsAfter<1||r.links==null||plan.links==null||r.links.Count!=r.selected||plan.links.Count!=r.selected||
                !LandscapeFinite(r.maxGrade)||r.maxGrade<0f||r.maxGrade>.15f||!LandscapeFinite(r.maxSeam)||r.maxSeam<0f||r.maxSeam>.02f)
                throw new InvalidOperationException("Matching successful V8.7 LinkPlan and LinkReport required.");
            for(int i=0;i<r.links.Count;i++)
            {
                var a=plan.links[i];var b=r.links[i];
                if(a==null||b==null||a.from!=b.from||a.to!=b.to||a.block!=b.block||a.start!=b.start||a.end!=b.end||
                    !LandscapeFinite(b.length)||Mathf.Abs(a.length-b.length)>.001f||
                    Mathf.Abs(Vector2.Distance(b.start,b.end)-b.length)>.001f||
                    b.from<0||b.to<=b.from||b.to>=r.existingCourts||b.length<5f||b.length>80f||
                    b.probes<1||!LandscapeFinite(b.grade)||b.grade<0f||b.grade>.15f||
                    !LandscapeFinite(b.seam)||b.seam<0f||b.seam>.02f)
                    throw new InvalidOperationException("Prior link plan and physical result differ.");
            }
            if(r.links.Sum(l=>l.probes)!=r.probes||Mathf.Abs(r.links.Sum(l=>l.length)-r.totalLength)>.01f)
                throw new InvalidOperationException("Prior link accounting differs.");
            return r;
        }

        private static List<CourtFootprint> VerifyLandscapeLinks(UrbanLinkContext c,UrbanLinkReport r)
        {
            var root=c.root.Find("V8.7 Direct residential court links");
            if(root==null||root.childCount!=r.selected||c.axes.Count!=r.existingCourts)
                throw new InvalidOperationException("Existing link scope differs.");
            var shapes=new List<CourtFootprint>();
            for(int i=0;i<r.links.Count;i++)
            {
                var l=r.links[i];
                var child=root.GetChild(i);var mesh=child.GetComponent<MeshCollider>();
                if(mesh==null||mesh.sharedMesh==null||!AssetDatabase.Contains(mesh.sharedMesh)||EditorUtility.IsDirty(mesh.sharedMesh)||
                    child.name!="Block "+l.block+" - court "+l.from+" to "+l.to||
                    !UrbanLinkGeometry(c,l,shapes)||!TryUrbanLinkMesh(c,l,out var expected))
                    throw new InvalidOperationException("Prior physical connector changed.");
                expected.collider=mesh;ValidateUrbanLink(c,l,expected,out _);
                var shape=CourtFootprint.Strip(l.start,l.end,UrbanLinkWidth);
                Rect actual=InfillBounds(mesh.bounds);
                if(Vector2.Distance(actual.min,shape.Bounds.min)>.01f||Vector2.Distance(actual.max,shape.Bounds.max)>.01f)
                    throw new InvalidOperationException("Prior connector bounds changed.");
                shapes.Add(shape.Inflated(.5f));
            }
            return shapes;
        }

        private static CourtFootprint LandscapeShape(Vector2 center,float yaw,float width,float depth,float pad)
        {
            var q=Quaternion.Euler(0,yaw,0);
            return new CourtFootprint(center,PilotXZ(q*Vector3.right),PilotXZ(q*Vector3.forward),width*.5f+pad,depth*.5f+pad);
        }

        private static bool LandscapeClear(UrbanLinkContext c,int court,CourtFootprint shape,List<CourtFootprint> links,List<CourtFootprint> chosen)
        {
            if(!PilotRectInside(c.region,shape.Bounds)||!shape.Inside(c.axes[court].boundary)||
                c.obstacles.Any(r=>shape.Hits(r))||c.axes.Any(a=>shape.Hits(a.Shape.Inflated(.5f)))||
                links.Any(a=>shape.Hits(a))||chosen.Any(a=>shape.Hits(a)))return false;
            Vector2 Local(Vector2 p)=>new Vector2(Vector2.Dot(p-shape.center,shape.right),Vector2.Dot(p-shape.center,shape.along));
            var rect=new Rect(-shape.halfWidth,-shape.halfLength,2f*shape.halfWidth,2f*shape.halfLength);
            return !c.pavement.Any(t=>InfillTouch(t.bounds,shape.Bounds)&&PilotTriangleOverlapsRect(Local(t.a),Local(t.b),Local(t.c),rect))&&
                !c.roadSegments.Any(s=>ProceduralWorldPlanner.SegmentHitsRect(Local(s.a),Local(s.b),rect,6.7f));
        }

        private static bool LandscapeGround(UrbanLinkContext c,int court,CourtFootprint shape,CourtLandscapeReport report,out float lo,out float hi)
        {
            lo=float.PositiveInfinity;hi=float.NegativeInfinity;
            int nx=Mathf.Max(1,Mathf.CeilToInt(shape.halfWidth*4f)),nz=Mathf.Max(1,Mathf.CeilToInt(shape.halfLength*4f));
            for(int j=0;j<=nz;j++)for(int i=0;i<=nx;i++)
            {
                var q=shape.center+shape.right*Mathf.Lerp(-shape.halfWidth,shape.halfWidth,i/(float)nx)+
                    shape.along*Mathf.Lerp(-shape.halfLength,shape.halfLength,j/(float)nz);
                report.groundProbes++;
                if(!PilotSurfaceRay(c.terrain,q,c.axes[court].proposal.axisEnd.y,out float y))return false;
                lo=Mathf.Min(lo,y);hi=Mathf.Max(hi,y);
            }
            return hi-lo<=.10f;
        }

        private static void PlanCourtLandscape(UrbanLinkContext c,List<CourtFootprint> links,List<CourtLandscapeModel> models,CourtLandscapeReport report)
        {
            var chosen=new List<CourtFootprint>();
            var uses=new Dictionary<string,int>();
            // First plant rhythmic tree rows, then place seating near paths,
            // then smaller planting groups in remaining pockets. No random scatter.
            foreach(string kind in new[]{"tree","bench","bush"})
            for(int i=0;i<c.axes.Count;i++)
            {
                var axis=c.axes[i];float run=Vector2.Distance(axis.Start,axis.End);
                if(EditorUtility.DisplayCancelableProgressBar("V8.8 residential landscape",kind+" / court "+(i+1),(i+1f)/c.axes.Count))
                    throw new OperationCanceledException();
                var tangent=axis.Direction;var across=new Vector2(-tangent.y,tangent.x);
                float step=kind=="tree"?10f:kind=="bench"?14f:7f;
                float first=kind=="tree"?9f:kind=="bench"?15f:12f;
                int limit=kind=="tree"?10:kind=="bench"?6:12,placed=0;
                for(float d=first;d<=run-3f&&placed<limit;d+=step)
                foreach(int side in new[]{-1,1})
                {
                    if(placed>=limit)break;
                    Vector2 outward=across*side;
                    float yaw=kind=="bench"?Quaternion.LookRotation(new Vector3(-outward.x,0,-outward.y),Vector3.up).eulerAngles.y:
                        Quaternion.LookRotation(new Vector3(tangent.x,0,tangent.y),Vector3.up).eulerAngles.y;
                    bool fit=false;
                    foreach(var m in models.Where(m=>m.kind==kind).OrderBy(m=>uses.TryGetValue(m.path,out int n)?n:0).ThenBy(m=>m.path,StringComparer.Ordinal))
                    {
                        var unit=LandscapeShape(Vector2.zero,yaw,m.Width,m.Depth,.5f);
                        float radius=unit.halfWidth*Mathf.Abs(Vector2.Dot(unit.right,outward))+unit.halfLength*Mathf.Abs(Vector2.Dot(unit.along,outward));
                        // Keep at least 1m between padded axis edge and prop footprint.
                        // Benches stay close to their associated axis; trees and bushes can use deeper planting pockets.
                        foreach(float extra in kind=="bench"?new[]{0f,1f}:kind=="tree"?new[]{0f,3f,6f,9f}:new[]{0f,2f,4f,6f,9f})
                        {
                            var center=axis.Start+tangent*d+outward*(2.5f+radius+extra);
                            var padded=LandscapeShape(center,yaw,m.Width,m.Depth,.5f);
                            report.candidates++;
                            if(!LandscapeClear(c,i,padded,links,chosen)){report.geometryRejected++;continue;}
                            var bare=LandscapeShape(center,yaw,m.Width,m.Depth,0f);
                            if(!LandscapeGround(c,i,bare,report,out float lo,out float hi)){report.groundRejected++;continue;}
                            Quaternion rot=Quaternion.Euler(0,yaw,0);
                            Vector3 offset=rot*Vector3.Scale(new Vector3(m.bounds.center.x,m.bounds.min.y,m.bounds.center.z),m.scale);
                            report.props.Add(new CourtLandscapeProp{kind=kind,prefab=m.path,court=i,block=axis.block,center=center,
                                position=new Vector3(center.x,hi+.02f,center.y)-offset,yaw=yaw,width=m.Width,depth=m.Depth,height=m.Height,
                                groundMin=lo,groundMax=hi});
                            chosen.Add(padded);uses.TryGetValue(m.path,out int count);uses[m.path]=count+1;
                            placed++;fit=true;break;
                        }
                        if(fit)break;
                    }
                }
            }
            report.trees=report.props.Count(p=>p.kind=="tree");report.benches=report.props.Count(p=>p.kind=="bench");
            report.bushes=report.props.Count(p=>p.kind=="bush");report.landscapedCourts=report.props.Select(p=>p.court).Distinct().Count();
        }

        private static int VerifyLandscapeProp(UrbanLinkContext c,CourtLandscapeProp p,CourtLandscapeModel m,GameObject obj,
            List<CourtFootprint> links,List<CourtFootprint> placed,CourtLandscapeReport report)
        {
            var box=obj.GetComponent<BoxCollider>();
            var shape=LandscapeShape(p.center,p.yaw,m.Width,m.Depth,.5f);var bare=LandscapeShape(p.center,p.yaw,m.Width,m.Depth,0f);
            if(box==null||!box.enabled||!obj.activeInHierarchy||
                obj.GetComponentsInChildren<Collider>(true).Count(x=>x.enabled)!=1||
                !obj.GetComponentsInChildren<MeshRenderer>(false).Any(x=>x.enabled)||
                PrefabUtility.GetCorrespondingObjectFromSource(obj)!=m.asset||
                Vector3.Distance(obj.transform.position,p.position)>.002f||
                Quaternion.Angle(obj.transform.rotation,Quaternion.Euler(0,p.yaw,0))>.05f||
                Vector3.Distance(obj.transform.localScale,m.scale)>.001f||
                !RoadsideBuildingPlacementTool.TryCalculatePreciseLocalBounds(obj.transform,out Bounds measured)||
                (measured.center-m.bounds.center).sqrMagnitude>.0001f||(measured.size-m.bounds.size).sqrMagnitude>.0001f||
                !LandscapeClear(c,p.court,shape,links,placed)||
                !LandscapeGround(c,p.court,bare,report,out float lo,out float hi)||
                Mathf.Abs(lo-p.groundMin)>.002f||Mathf.Abs(hi-p.groundMax)>.002f)
                throw new InvalidOperationException("Landscape prefab or clearance changed: "+p.prefab);
            Rect actual=InfillBounds(box.bounds);
            if(Vector2.Distance(actual.min,bare.Bounds.min)>.01f||Vector2.Distance(actual.max,bare.Bounds.max)>.01f||
                Mathf.Abs(box.bounds.min.y-hi-.02f)>.002f||Mathf.Abs(box.bounds.size.y-m.Height)>.002f)
                throw new InvalidOperationException("Landscape collider footprint or foundation mismatch.");
            int probes=0;
            foreach(float x in new[]{-.75f,0f,.75f})foreach(float z in new[]{-.75f,0f,.75f})
            {
                Vector2 point=bare.center+bare.right*(bare.halfWidth*x)+bare.along*(bare.halfLength*z);
                if(!PilotSurfaceRay(box,point,box.bounds.max.y,out float y)||Mathf.Abs(y-box.bounds.max.y)>.01f)
                    throw new InvalidOperationException("Landscape collider surface mismatch.");
                probes++;
            }
            report.maxGroundRelief=Mathf.Max(report.maxGroundRelief,hi-lo);placed.Add(shape);
            return probes;
        }

        private static void BuildCourtLandscape(bool mixed=false,bool audit=false)
        {
            var source=SceneManager.GetActiveScene();
            if(EditorApplication.isPlayingOrWillChangePlaymode||EditorApplication.isCompiling||PilotManualDriveWindow.HasLiveSession||
                PrefabStageUtility.GetCurrentPrefabStage()!=null||SceneManager.sceneCount!=1||source.isDirty||
                !source.name.StartsWith(audit?"MixedUsePilot_":mixed?"LandscapeUrbanPilot_":"ConnectedUrbanPilot_",StringComparison.Ordinal)||
                !source.path.StartsWith("Assets/ProceduralPilotTests/Istanbul_Buildings_Wide_",StringComparison.Ordinal))
                throw new InvalidOperationException(audit?"Open only the clean saved V8.9 MixedUsePilot in Edit Mode.":mixed?"Open only the clean saved V8.8 LandscapeUrbanPilot in Edit Mode.":"Open only the clean saved V8.7 ConnectedUrbanPilot in Edit Mode.");
            string dir=Path.GetDirectoryName(source.path).Replace('\\','/'),hash=InfillHash(source.path);
            string landscapePlan=null,landscapeReport=null;
            string mixedPlan=null,mixedReport=null;
            var shops=audit?ReadDistrictMixed(source,dir,out mixedPlan,out mixedReport):null;
            var previous=mixed?ReadMixedLandscape(shops?.sourceScene??source.path,dir,out landscapePlan,out landscapeReport):null;
            if(audit&&(shops.fingerprint!=previous.fingerprint||shops.retainedBuildings!=previous.buildings||
                shops.retainedProps!=previous.existingProps+previous.props.Count||shops.roads!=previous.roads||shops.courts!=previous.existingCourts||
                shops.links!=previous.existingLinks||shops.retainedCourtAccessMeshes!=previous.existingAccessMeshes))
                throw new InvalidOperationException("Mixed-use/landscape evidence differs.");
            var linkReport=ReadLandscapeLinks(previous?.sourceScene??source.path,dir,out string linkPlanPath,out string linkReportPath);
            if(mixed&&(previous.linkReport!=linkReportPath||previous.linkReportSha256!=InfillHash(linkReportPath)||
                previous.fingerprint!=linkReport.fingerprint||previous.buildings!=linkReport.buildings||previous.roads!=linkReport.roads||
                previous.existingCourts!=linkReport.existingCourts||previous.existingLinks!=linkReport.selected||
                previous.existingAccessMeshes!=linkReport.existingAccessMeshes+linkReport.selected||
                previous.existingProps!=linkReport.roadsideProps+linkReport.parkProps))throw new InvalidOperationException("Landscape/link evidence differs.");
            var last=ReadUrbanLinkSource(linkReport.sourceScene,dir,out var middle,out var first);
            var reports=new[]{first,middle,last};
            if(linkReport.fingerprint!=last.fingerprint||linkReport.buildings!=last.totalBuildings||
                linkReport.existingCourts!=reports.Sum(r=>r.courts)||linkReport.existingAccessMeshes!=reports.Sum(r=>r.accessMeshes)||
                linkReport.roads!=last.roads||linkReport.roadsideProps!=last.originalRoadsideProps||linkReport.parkProps!=last.originalParkProps)
                throw new InvalidOperationException("V8.7 retained physical scope differs.");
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
            string checkpointPath=linkReport.checkpoint;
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
                .Concat(new[]{source.path,linkReport.sourceScene,checkpointPath,infillPath,evidencePath,linkPlanPath,linkReportPath})
                .Concat(mixed?new[]{previous.sourceScene,landscapePlan,landscapeReport}:Array.Empty<string>())
                .Concat(audit?new[]{shops.sourceScene,mixedPlan,mixedReport}:Array.Empty<string>())
                .Distinct().ToDictionary(x=>x,x=>InfillHash(x));
            void CheckEvidence()
            {
                if(source.isDirty||evidenceFiles.Any(e=>InfillHash(e.Key)!=e.Value))throw new InvalidOperationException("Source or evidence changed.");
            }
            Physics.SyncTransforms();
            var context=PrepareUrbanLinks(source,reports,infill,region,checkpoint);
            var linkShapes=VerifyLandscapeLinks(context,linkReport);
            if(audit)
            {
                AuditFinalDistrict(source,dir,context,linkShapes,previous,shops,reports,checkpoint,checkpointPath,evidenceFiles);
                return;
            }
            if(mixed)
            {
                BuildMixedUse(source,dir,context,linkShapes,previous,linkReport,reports,infill,checkpoint,checkpointPath,evidenceFiles);
                return;
            }
            var models=CourtLandscapeModels();
            var report=new CourtLandscapeReport{sourceScene=source.path,sourceSha256=hash,fingerprint=last.fingerprint,checkpoint=checkpointPath,
                linkReport=linkReportPath,linkReportSha256=InfillHash(linkReportPath),buildings=last.totalBuildings,roads=last.roads,
                existingCourts=linkReport.existingCourts,existingLinks=linkReport.selected,existingAccessMeshes=linkReport.existingAccessMeshes+linkReport.selected,
                existingProps=linkReport.roadsideProps+linkReport.parkProps,
                limitation="Local native-scale planting and seating beside verified court axes only. No new paths, public park reservation, seat interaction, navigation, traffic, delivery or driving certification."};
            PlanCourtLandscape(context,linkShapes,models,report);
            CheckEvidence();
            string suffix=DateTime.UtcNow.ToString("yyyyMMdd_HHmmss")+"_"+Guid.NewGuid().ToString("N").Substring(0,8);
            string planPath=dir+"/LandscapePlan_"+suffix+".json";
            File.WriteAllText(planPath,JsonUtility.ToJson(report,true));AssetDatabase.ImportAsset(planPath);
            string planHash=InfillHash(planPath);
            Debug.Log("[ProceduralWorld] V8.8 COURT LANDSCAPE PLAN "+(report.props.Count>0?"READY: ":"NONE: ")+planPath+
                "; courts "+report.landscapedCourts+"/"+report.existingCourts+", trees "+report.trees+", benches "+report.benches+", bushes "+report.bushes+
                ", candidates "+report.candidates+", geometry rejected "+report.geometryRejected+", ground rejected "+report.groundRejected+"; Full Generate locked.");
            if(report.props.Count==0){Selection.activeObject=AssetDatabase.LoadAssetAtPath<TextAsset>(planPath);return;}
            if(!EditorUtility.DisplayDialog("Build residential landscape?","Place "+report.props.Count+" screened native props in a separate scene. Existing roads, buildings, paths, park and terrain stay unchanged.",
                "Build separate scene","Cancel"))return;
            CheckEvidence();
            string dest=dir+"/LandscapeUrbanPilot_"+suffix+".unity",json=dir+"/LandscapeReport_"+suffix+".json";
            Scene copy=default;bool owned=false,jsonOwned=false,saved=false;
            try
            {
                if(SceneManager.GetActiveScene()!=source||SceneManager.sceneCount!=1||InfillHash(planPath)!=planHash)
                    throw new InvalidOperationException("Source or plan changed after confirmation.");
                if(!AssetDatabase.CopyAsset(source.path,dest))throw new InvalidOperationException("Could not copy ConnectedUrbanPilot.");
                owned=true;copy=EditorSceneManager.OpenScene(dest,OpenSceneMode.Additive);
                if(copy==source||!copy.IsValid()||!copy.isLoaded||SceneManager.sceneCount!=2||!SceneManager.SetActiveScene(copy))
                    throw new InvalidOperationException("Invalid landscape scene copy.");
                Physics.SyncTransforms();
                var cc=PrepareUrbanLinks(copy,reports,infill,region,checkpoint);var copiedLinks=VerifyLandscapeLinks(cc,linkReport);
                var watched=cc.root.GetComponentsInChildren<MeshFilter>(false).Select(f=>(Object)f.sharedMesh)
                    .Concat(cc.root.GetComponentsInChildren<MeshRenderer>(false).SelectMany(r=>r.sharedMaterials).Cast<Object>())
                    .Concat(new Object[]{cc.terrain.terrainData}).Concat(models.Select(m=>(Object)m.asset)).Where(x=>x!=null).Distinct().ToArray();
                if(watched.Any(x=>!AssetDatabase.Contains(x)||EditorUtility.IsDirty(x)))throw new InvalidOperationException("Existing assets not clean.");
                var root=NewRoot(copy,"V8.8 Residential court landscape",cc.root).transform;
                var groups=new Dictionary<int,Transform>();var built=new List<GameObject>();var chosen=new List<CourtFootprint>();
                foreach(var p in report.props)
                {
                    if(EditorUtility.DisplayCancelableProgressBar("V8.8 physical landscape","Prop "+(built.Count+1)+"/"+report.props.Count,built.Count/(float)report.props.Count))
                        throw new OperationCanceledException();
                    var m=models.Single(x=>x.path==p.prefab&&x.kind==p.kind);
                    if(!groups.TryGetValue(p.court,out var group))
                    {
                        group=NewRoot(copy,"Block "+p.block+" - Court "+p.court+" landscape",root).transform;groups.Add(p.court,group);
                    }
                    var obj=PrefabUtility.InstantiatePrefab(m.asset,group) as GameObject;
                    if(obj==null||obj.scene!=copy)throw new InvalidOperationException("Landscape prefab ownership failed.");
                    obj.name=p.kind+" "+built.Count.ToString("D3")+" - "+m.asset.name;
                    obj.transform.localScale=m.scale;obj.transform.SetPositionAndRotation(p.position,Quaternion.Euler(0,p.yaw,0));
                    foreach(var collider in obj.GetComponentsInChildren<Collider>(true))collider.enabled=false;
                    var box=obj.AddComponent<BoxCollider>();box.center=m.bounds.center;box.size=m.bounds.size;box.isTrigger=false;
                    Physics.SyncTransforms();VerifyLandscapeProp(cc,p,m,obj,copiedLinks,chosen,report);built.Add(obj);
                }
                if(built.Count!=report.props.Count||groups.Count!=report.landscapedCourts||
                    root.GetComponentsInChildren<BoxCollider>(false).Count(x=>x.enabled)!=report.props.Count)
                    throw new InvalidOperationException("Landscape object accounting differs.");
                chosen.Clear();Physics.SyncTransforms();
                for(int i=0;i<built.Count;i++)
                {
                    var p=report.props[i];var m=models.Single(x=>x.path==p.prefab&&x.kind==p.kind);
                    report.colliderProbes+=VerifyLandscapeProp(cc,p,m,built[i],copiedLinks,chosen,report);
                }
                for(int i=0;i<reports.Length;i++)VerifyPriorCourtRoots(cc.root,reports[i],infill,report.roads,i==1,i==2);
                VerifyLandscapeLinks(cc,linkReport);CheckEvidence();
                if(InfillHash(planPath)!=planHash||watched.Any(x=>x==null||EditorUtility.IsDirty(x)))throw new InvalidOperationException("Existing assets or landscape plan changed.");
                report.scene=dest;
                if(!EditorSceneManager.SaveScene(copy,dest))throw new InvalidOperationException("Landscape scene save failed.");
                jsonOwned=true;File.WriteAllText(json,JsonUtility.ToJson(report,true));AssetDatabase.ImportAsset(json);saved=true;
            }
            finally
            {
                bool clean=true;
                if(source.IsValid()&&source.isLoaded&&SceneManager.GetActiveScene()!=source)SceneManager.SetActiveScene(source);
                if(copy.IsValid()&&copy.isLoaded&&!EditorSceneManager.CloseScene(copy,true))clean=false;
                if(!saved)
                {
                    if(owned&&!AssetDatabase.DeleteAsset(dest))clean=false;
                    if(jsonOwned&&File.Exists(json)&&!AssetDatabase.DeleteAsset(json))clean=false;
                }
                CheckEvidence();
                if(!clean||!source.IsValid()||SceneManager.GetActiveScene()!=source||SceneManager.sceneCount!=1||InfillHash(planPath)!=planHash)
                    throw new InvalidOperationException("Landscape cleanup/source verification failed.");
            }
            Debug.Log("[ProceduralWorld] V8.8 PHYSICAL COURT LANDSCAPE PASS: "+dest+"; retained buildings "+report.buildings+
                ", courts "+report.existingCourts+", links "+report.existingLinks+", landscaped courts "+report.landscapedCourts+
                ", trees "+report.trees+", benches "+report.benches+", bushes "+report.bushes+
                ", total props "+(report.existingProps+report.props.Count)+", ground probes "+report.groundProbes+", collider probes "+report.colliderProbes+
                ", max ground relief "+report.maxGroundRelief.ToString("F3")+" m; "+json+"; source unchanged. Full Generate locked.");
            Selection.activeObject=AssetDatabase.LoadAssetAtPath<SceneAsset>(dest);
            if(Selection.activeObject!=null)EditorGUIUtility.PingObject(Selection.activeObject);
        }
    }
}

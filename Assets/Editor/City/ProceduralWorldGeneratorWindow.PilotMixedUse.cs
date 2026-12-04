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
        [Serializable] private sealed class MixedShop
        {
            public string prefab,road,frontage;
            public int block,court;
            public Vector2 center,start,end;
            public Vector3 position;
            public float yaw,width,depth,height,groundMin,groundMax,grade,seam;
            public int probes;
        }
        [Serializable] private sealed class MixedUseReport
        {
            public string sourceScene,sourceSha256,scene,fingerprint,checkpoint,limitation;
            public int retainedBuildings,retainedProps,roads,courts,links,retainedCourtAccessMeshes,totalBuildings,shops,streetShops,courtShops,models,distinctModels;
            public int candidates,spaceRejected,groundRejected,approachRejected,groundProbes,colliderProbes,accessMeshes,approachProbes;
            public float maxGrade,maxSeam,maxFoundationRelief;
            public List<MixedShop> records=new List<MixedShop>();
        }
        private sealed class MixedFrontage
        {
            public string road,kind;
            public int block,court;
            public Vector2 start,outward;
            public float reference;
            public Collider support;
        }

        [MenuItem("Tools/Delivery Driver/City/Build Mixed Use Shops in Landscaped Pilot",false,16)]
        private static void RunMixedUse()
        {
            try{BuildCourtLandscape(mixed:true);}
            catch(OperationCanceledException){Debug.Log("[ProceduralWorld] V8.9 mixed use cancelled.");}
            catch(Exception ex){Debug.LogError("[ProceduralWorld] V8.9 MIXED USE BLOCKED: "+ex.Message);Debug.LogException(ex);}
            finally{EditorUtility.ClearProgressBar();}
        }

        private static CourtLandscapeReport ReadMixedLandscape(Scene source,string dir,out string planPath,out string reportPath)=>
            ReadMixedLandscape(source.path,dir,out planPath,out reportPath);

        private static CourtLandscapeReport ReadMixedLandscape(string scenePath,string dir,out string planPath,out string reportPath)
        {
            string suffix=Path.GetFileNameWithoutExtension(scenePath).Substring("LandscapeUrbanPilot_".Length);
            planPath=dir+"/LandscapePlan_"+suffix+".json";reportPath=dir+"/LandscapeReport_"+suffix+".json";
            var p=JsonUtility.FromJson<CourtLandscapeReport>(File.ReadAllText(planPath));
            var r=JsonUtility.FromJson<CourtLandscapeReport>(File.ReadAllText(reportPath));
            if(p==null||r==null||r.scene!=scenePath||!string.IsNullOrEmpty(p.scene)||
                string.IsNullOrEmpty(r.sourceScene)||!r.sourceScene.StartsWith(dir+"/ConnectedUrbanPilot_",StringComparison.Ordinal)||
                !File.Exists(r.sourceScene)||InfillHash(r.sourceScene)!=r.sourceSha256||
                p.sourceScene!=r.sourceScene||p.sourceSha256!=r.sourceSha256||p.fingerprint!=r.fingerprint||
                p.linkReport!=r.linkReport||p.linkReportSha256!=r.linkReportSha256||p.checkpoint!=r.checkpoint||
                p.buildings!=r.buildings||p.roads!=r.roads||p.existingCourts!=r.existingCourts||p.existingLinks!=r.existingLinks||
                p.existingAccessMeshes!=r.existingAccessMeshes||p.existingProps!=r.existingProps||
                r.props==null||p.props==null||r.props.Count<1||r.props.Count!=r.trees+r.benches+r.bushes||
                r.props.Count!=p.props.Count||r.colliderProbes!=9*r.props.Count||
                !LandscapeFinite(r.maxGroundRelief)||r.maxGroundRelief<0f||r.maxGroundRelief>.10f||
                !p.props.Select(x=>JsonUtility.ToJson(x)).SequenceEqual(r.props.Select(x=>JsonUtility.ToJson(x))))
                throw new InvalidOperationException("Matching successful V8.8 landscape plan/report required.");
            return r;
        }

        private static void ProtectMixedLandscape(UrbanLinkContext c,List<CourtFootprint> links,CourtLandscapeReport prior)
        {
            var root=c.root.Find("V8.8 Residential court landscape");
            if(root==null||root.childCount!=prior.landscapedCourts||
                root.GetComponentsInChildren<BoxCollider>(false).Count(x=>x.enabled)!=prior.props.Count)
                throw new InvalidOperationException("Prior landscape scope differs.");
            var catalogue=CourtLandscapeModels();var shapes=new List<CourtFootprint>();
            var objects=new List<BoxCollider>();var check=new CourtLandscapeReport();
            for(int i=0;i<prior.props.Count;i++)
            {
                var p=prior.props[i];
                if(p.court<0||p.court>=c.axes.Count||p.block!=c.axes[p.court].block)throw new InvalidOperationException("Prior landscape court mismatch.");
                var m=catalogue.Single(x=>x.path==p.prefab&&x.kind==p.kind);
                var group=root.Find("Block "+p.block+" - Court "+p.court+" landscape");
                var obj=group?.Find(p.kind+" "+i.ToString("D3")+" - "+m.asset.name)?.gameObject;
                if(obj==null||Mathf.Abs(m.Width-p.width)>.001f||Mathf.Abs(m.Depth-p.depth)>.001f||Mathf.Abs(m.Height-p.height)>.001f)
                    throw new InvalidOperationException("Prior landscape model identity changed.");
                VerifyLandscapeProp(c,p,m,obj,links,shapes,check);objects.Add(obj.GetComponent<BoxCollider>());
            }
            c.obstacles.AddRange(objects.Select(x=>InfillPad(InfillBounds(x.bounds),.5f)));
        }

        private static List<CourtLandscapeModel> MixedShopModels()
        {
            var result=new List<CourtLandscapeModel>();
            // Explicitly avoid the five V8.2 repetitive shop models.
            // Name-based role is visual only, not functional business metadata.
            foreach(string name in new[]{"Bakery","Books Shop","Clothing","Coffee Shop","Fruits  Shop","Music Store","Pizza","Shoes Shop","Super Market"})
            {
                string path="Assets/ThirdParty/LowPolyCity/Prefab/Buildings/Building_"+name+".prefab";
                var asset=AssetDatabase.LoadAssetAtPath<GameObject>(path);
                if(asset==null||!asset.activeSelf||asset.GetComponentsInChildren<MonoBehaviour>(true).Length>0||
                    asset.GetComponentsInChildren<Rigidbody>(true).Length>0||asset.GetComponentsInChildren<Animator>(true).Length>0||
                    !asset.GetComponentsInChildren<MeshRenderer>(false).Any(r=>r.enabled)||
                    !RoadsideBuildingPlacementTool.TryCalculatePreciseLocalBounds(asset.transform,out Bounds bounds))continue;
                var m=new CourtLandscapeModel{kind="shop",path=path,asset=asset,bounds=bounds,scale=asset.transform.localScale};
                if(new[]{m.Width,m.Depth,m.Height,m.scale.x,m.scale.y,m.scale.z}.Any(v=>!LandscapeFinite(v)||v<=0f)||
                    m.Width<1.2f||m.Width>24f||m.Depth<2f||m.Depth>24f||m.Height<1f||m.Height>30f)continue;
                result.Add(m);
            }
            if(result.Count==0)throw new InvalidOperationException("No eligible measured new commercial model.");
            return result;
        }

        private static bool MixedPavedHit(UrbanLinkContext c,CourtFootprint s)
        {
            Vector2 Local(Vector2 p)=>new Vector2(Vector2.Dot(p-s.center,s.right),Vector2.Dot(p-s.center,s.along));
            var r=new Rect(-s.halfWidth,-s.halfLength,2*s.halfWidth,2*s.halfLength);
            return c.pavement.Any(t=>InfillTouch(t.bounds,s.Bounds)&&PilotTriangleOverlapsRect(Local(t.a),Local(t.b),Local(t.c),r));
        }

        private static bool MixedRoadHit(UrbanLinkContext c,CourtFootprint s,float margin)
        {
            Vector2 Local(Vector2 p)=>new Vector2(Vector2.Dot(p-s.center,s.right),Vector2.Dot(p-s.center,s.along));
            var r=new Rect(-s.halfWidth,-s.halfLength,2*s.halfWidth,2*s.halfLength);
            return c.roadSegments.Any(t=>ProceduralWorldPlanner.SegmentHitsRect(Local(t.a),Local(t.b),r,margin));
        }

        private static bool MixedGeometry(UrbanLinkContext c,MixedFrontage f,CourtFootprint house,Vector2 end,
            List<CourtFootprint> links,List<CourtFootprint> selected)
        {
            var branch=CourtFootprint.Strip(f.start,end,1.2f);
            var boundary=c.axes.First(a=>a.block==f.block).boundary;
            if(!PilotRectInside(c.region,house.Bounds)||!house.Inside(boundary)||!PilotRectInside(c.region,branch.Bounds)||!branch.Inside(boundary)||
                c.obstacles.Any(r=>house.Hits(r)||branch.Hits(r))||links.Any(s=>house.Hits(s)||branch.Hits(s))||
                selected.Any(s=>house.Hits(s)||branch.Hits(s))||c.axes.Any(a=>house.Hits(a.Shape.Inflated(.5f)))||
                MixedPavedHit(c,house)||MixedRoadHit(c,house,8.45f))return false;
            if(f.kind=="street")
            {
                if(c.axes.Any(a=>branch.Hits(a.Shape.Inflated(.5f))))return false;
                // Only the verified owning sidewalk's short entry overlap is permitted.
                var roadRoot=c.root.Find("Roads and junction visuals");
                var road=roadRoot.GetComponentsInChildren<SplineRoad>(false).Single(x=>x.name==f.road);
                if(!CourtEntryPavementClear(roadRoot,road,f.start,f.outward)||
                    MixedPavedHit(c,CourtFootprint.Strip(f.start+f.outward*.15f,end,1.2f))||
                    MixedRoadHit(c,CourtFootprint.Strip(f.start+f.outward*1.1f,end,1.2f),6.7f))return false;
            }
            else
            {
                // The owning axis receives exactly the 5cm intentional overlap.
                if(MixedPavedHit(c,branch)||MixedRoadHit(c,branch,6.7f))return false;
                for(int i=0;i<c.axes.Count;i++)
                    if(i!=f.court&&branch.Hits(c.axes[i].Shape.Inflated(.5f)))return false;
                if(CourtFootprint.Strip(f.start+f.outward*.10f,end,1.2f).Hits(c.axes[f.court].Shape))return false;
            }
            return true;
        }

        private static bool MixedGround(UrbanLinkContext c,CourtFootprint shape,float reference,MixedUseReport report,out float lo,out float hi)
        {
            lo=float.PositiveInfinity;hi=float.NegativeInfinity;
            int nx=Mathf.Max(1,Mathf.CeilToInt(shape.halfWidth*2f)),nz=Mathf.Max(1,Mathf.CeilToInt(shape.halfLength*2f));
            for(int j=0;j<=nz;j++)for(int i=0;i<=nx;i++)
            {
                Vector2 q=shape.center+shape.right*Mathf.Lerp(-shape.halfWidth,shape.halfWidth,i/(float)nx)+
                    shape.along*Mathf.Lerp(-shape.halfLength,shape.halfLength,j/(float)nz);
                report.groundProbes++;
                if(!PilotSurfaceRay(c.terrain,q,reference,out float y))return false;
                lo=Mathf.Min(lo,y);hi=Mathf.Max(hi,y);
            }
            return hi-lo<=PilotFoundationRelief;
        }

        private static IEnumerable<MixedFrontage> MixedFrontages(UrbanLinkContext c)
        {
            var faces=c.axes.GroupBy(a=>a.block).Select(g=>g.First()).OrderBy(a=>a.block).ToArray();
            var roadRoot=c.root.Find("Roads and junction visuals");
            // Road-facing uses first, on blocks already containing residential courts.
            foreach(var road in roadRoot.GetComponentsInChildren<SplineRoad>(false).OrderBy(x=>x.name,StringComparer.Ordinal))
            {
                float length=road.GetTotalLength();
                Vector2 first=PilotXZ(road.GetControlPoint(0)),last=PilotXZ(road.GetControlPoint(road.ControlPointCount-1));
                var sidewalk=road.transform.Find("Sidewalks")?.GetComponent<MeshCollider>();
                var asphalt=road.transform.Find("Asphalt")?.GetComponent<MeshCollider>();
                for(float d=25f;d<=length-25f;d+=6f)
                {
                    float t=road.DistanceToT(d);var center=road.GetPoint(t);var p=PilotXZ(center);
                    if(Vector2.Distance(p,first)<24.99f||Vector2.Distance(p,last)<24.99f||
                        !PilotSurfaceRay(asphalt,p,center.y,out float y)||Mathf.Abs(y-center.y-.03f)>.15f)continue;
                    var tangent=PilotXZ(road.GetTangent(t)).normalized;
                    if(tangent.sqrMagnitude<.99f)continue;
                    foreach(int side in new[]{-1,1})
                    {
                        var outward=new Vector2(-tangent.y,tangent.x)*side;var start=p+outward*6.4f;
                        var face=faces.FirstOrDefault(a=>BlockContains(a.boundary,start)&&BlockContains(a.boundary,start+outward*7.05f));
                        if(face==null||!PilotSurfaceRay(sidewalk,start,y,out _))continue;
                        yield return new MixedFrontage{road=road.name,kind="street",block=face.block,court=-1,start=start,outward=outward,reference=y,support=sidewalk};
                    }
                }
            }
            // Small walk-up local shops can also use already verified interior axes.
            for(int i=0;i<c.axes.Count;i++)
            {
                var a=c.axes[i];float run=Vector2.Distance(a.Start,a.End);
                var across=new Vector2(-a.Direction.y,a.Direction.x);
                for(float d=12f;d<=run-7f;d+=6f)foreach(int side in new[]{-1,1})
                {
                    var outward=across*side;var start=a.Start+a.Direction*d+outward*1.45f;
                    yield return new MixedFrontage{kind="court",road=a.proposal.entranceRoad,block=a.block,court=i,start=start,
                        outward=outward,reference=a.proposal.axisEnd.y,support=a.collider};
                }
            }
        }

        private static void PlanMixedUse(UrbanLinkContext c,List<CourtFootprint> links,List<CourtLandscapeModel> catalogue,MixedUseReport report)
        {
            var used=new List<CourtFootprint>();var uses=new Dictionary<string,int>();var blocks=new Dictionary<int,int>();
            foreach(var f in MixedFrontages(c))
            {
                if(report.records.Count>=24)break;
                if(blocks.TryGetValue(f.block,out int count)&&count>=8)continue;
                if(EditorUtility.DisplayCancelableProgressBar("V8.9 mixed-use frontage","Block "+f.block+" / "+report.records.Count+" shops",report.records.Count/24f))
                    throw new OperationCanceledException();
                bool fitted=false;
                foreach(var m in catalogue.OrderBy(m=>uses.TryGetValue(m.path,out int n)?n:0).ThenBy(m=>m.Width*m.Depth).ThenBy(m=>m.path,StringComparer.Ordinal))
                {
                    if(uses.TryGetValue(m.path,out int n)&&n>=3)continue;
                    foreach(float length in f.kind=="street"?new[]{7.05f,9.05f,12.05f}:new[]{3.05f,5.05f,7.05f})
                    {
                        report.candidates++;
                        var end=f.start+f.outward*length;var center=end+f.outward*(m.Depth*.5f);
                        var rot=Quaternion.LookRotation(new Vector3(-f.outward.x,0,-f.outward.y),Vector3.up);
                        float yaw=rot.eulerAngles.y;var house=LandscapeShape(center,yaw,m.Width,m.Depth,1f);
                        if(!MixedGeometry(c,f,house,end,links,used)){report.spaceRejected++;continue;}
                        if(!MixedGround(c,LandscapeShape(center,yaw,m.Width,m.Depth,0f),f.reference,report,out float lo,out float hi))
                        {report.groundRejected++;continue;}
                        if(!TryPlanPilotApproachWithGrade(f.start,end,PilotXZ(rot*Vector3.right),hi+.02f,f.reference,f.support,c.terrain,c.region,.15f,out var approach,out _)||
                            approach.grade>.15f){report.approachRejected++;continue;}
                        Vector3 offset=rot*Vector3.Scale(new Vector3(m.bounds.center.x,m.bounds.min.y,m.bounds.center.z),m.scale);
                        report.records.Add(new MixedShop{prefab=m.path,road=f.road,frontage=f.kind,block=f.block,court=f.court,
                            center=center,start=f.start,end=end,position=new Vector3(center.x,hi+.02f,center.y)-offset,yaw=yaw,width=m.Width,
                            depth=m.Depth,height=m.Height,groundMin=lo,groundMax=hi,grade=approach.grade});
                        used.Add(house);used.Add(CourtFootprint.Strip(f.start,end,1.2f).Inflated(.5f));
                        uses.TryGetValue(m.path,out int u);uses[m.path]=u+1;
                        blocks.TryGetValue(f.block,out int b);blocks[f.block]=b+1;
                        fitted=true;break;
                    }
                    if(fitted)break;
                }
            }
            report.shops=report.records.Count;report.streetShops=report.records.Count(x=>x.frontage=="street");
            report.courtShops=report.shops-report.streetShops;report.distinctModels=report.records.Select(x=>x.prefab).Distinct().Count();
            report.totalBuildings=report.retainedBuildings+report.shops;
        }

        private static MixedFrontage RestoreMixedFrontage(UrbanLinkContext c,MixedShop p)
        {
            // Reproduce the exact sampled frontage on the copied source, not a guessed sidewalk.
            return MixedFrontages(c).First(f=>f.kind==p.frontage&&f.road==p.road&&f.court==p.court&&f.block==p.block&&
                Vector2.Distance(f.start,p.start)<.002f&&Vector2.Distance(f.outward,(p.end-p.start).normalized)<.002f);
        }

        private static void BuildMixedUse(Scene source,string dir,UrbanLinkContext context,List<CourtFootprint> linkShapes,
            CourtLandscapeReport previous,UrbanLinkReport linkReport,PhysicalCourtReport[] reports,InfillReport infill,
            ProceduralWorldPlanner.PreviewSnapshot checkpoint,string checkpointPath,Dictionary<string,string> evidence)
        {
            void CheckEvidence()
            {
                if(source.isDirty||evidence.Any(e=>InfillHash(e.Key)!=e.Value))throw new InvalidOperationException("Mixed use source/evidence changed.");
            }
            ProtectMixedLandscape(context,linkShapes,previous);
            var catalogue=MixedShopModels();
            var report=new MixedUseReport{sourceScene=source.path,sourceSha256=InfillHash(source.path),fingerprint=previous.fingerprint,
                checkpoint=checkpointPath,retainedBuildings=previous.buildings,retainedProps=previous.existingProps+previous.props.Count,
                roads=previous.roads,courts=previous.existingCourts,links=previous.existingLinks,retainedCourtAccessMeshes=previous.existingAccessMeshes,
                models=catalogue.Count,limitation="Local visually commercial native prefabs with nominal facade access only. No business interiors, doors, delivery targets, traffic or driving certification."};
            PlanMixedUse(context,linkShapes,catalogue,report);CheckEvidence();
            string suffix=DateTime.UtcNow.ToString("yyyyMMdd_HHmmss")+"_"+Guid.NewGuid().ToString("N").Substring(0,8);
            string planPath=dir+"/MixedUsePlan_"+suffix+".json";
            File.WriteAllText(planPath,JsonUtility.ToJson(report,true));AssetDatabase.ImportAsset(planPath);
            string planHash=InfillHash(planPath);
            Debug.Log("[ProceduralWorld] V8.9 MIXED USE PLAN "+(report.shops>0?"READY: ":"NONE: ")+planPath+
                "; shops "+report.shops+", street/court "+report.streetShops+"/"+report.courtShops+", models "+report.distinctModels+"/"+report.models+
                ", candidates "+report.candidates+", space "+report.spaceRejected+", ground "+report.groundRejected+", approach "+report.approachRejected+
                "; Full Generate locked.");
            if(report.shops==0){Selection.activeObject=AssetDatabase.LoadAssetAtPath<TextAsset>(planPath);return;}
            if(!EditorUtility.DisplayDialog("Build mixed-use shops?","Create "+report.shops+" screened commercial buildings with their own pedestrian approaches in a separate scene.",
                "Build separate scene","Cancel"))return;
            CheckEvidence();
            string dest=dir+"/MixedUsePilot_"+suffix+".unity",folder=dir+"/MixedUseAssets_"+suffix,json=dir+"/MixedUseReport_"+suffix+".json";
            Scene copy=default;bool owned=false,folderOwned=false,jsonOwned=false,saved=false;
            var approaches=new List<PilotApproach>();
            try
            {
                if(SceneManager.GetActiveScene()!=source||SceneManager.sceneCount!=1||InfillHash(planPath)!=planHash)
                    throw new InvalidOperationException("Mixed-use plan or source changed.");
                if(!AssetDatabase.CopyAsset(source.path,dest))throw new InvalidOperationException("Could not copy landscape scene.");
                owned=true;copy=EditorSceneManager.OpenScene(dest,OpenSceneMode.Additive);
                if(copy==source||!copy.IsValid()||!copy.isLoaded||SceneManager.sceneCount!=2||!SceneManager.SetActiveScene(copy))
                    throw new InvalidOperationException("Invalid mixed-use scene copy.");
                Physics.SyncTransforms();
                var c=PrepareUrbanLinks(copy,reports,infill,context.region,checkpoint);
                var links=VerifyLandscapeLinks(c,linkReport);ProtectMixedLandscape(c,links,previous);
                var watched=c.root.GetComponentsInChildren<MeshFilter>(false).Select(f=>(Object)f.sharedMesh)
                    .Concat(c.root.GetComponentsInChildren<MeshRenderer>(false).SelectMany(r=>r.sharedMaterials).Cast<Object>())
                    .Concat(new Object[]{c.terrain.terrainData}).Concat(catalogue.Select(m=>(Object)m.asset)).Where(x=>x!=null).Distinct().ToArray();
                if(watched.Any(x=>!AssetDatabase.Contains(x)||EditorUtility.IsDirty(x)))throw new InvalidOperationException("Existing assets not clean.");
                if(string.IsNullOrEmpty(AssetDatabase.CreateFolder(dir,Path.GetFileName(folder))))throw new InvalidOperationException("Could not create mixed-use assets.");
                folderOwned=true;
                var buildings=NewRoot(copy,"V8.9 Mixed use commercial buildings",c.root).transform;
                var paths=NewRoot(copy,"V8.9 Mixed use pedestrian approaches",c.root).transform;
                var used=new List<CourtFootprint>();
                foreach(var p in report.records)
                {
                    if(EditorUtility.DisplayCancelableProgressBar("V8.9 physical shops","Shop "+(approaches.Count+1),approaches.Count/(float)report.shops))
                        throw new OperationCanceledException();
                    var m=catalogue.Single(x=>x.path==p.prefab);var f=RestoreMixedFrontage(c,p);
                    var rot=Quaternion.Euler(0,p.yaw,0);
                    var bare=LandscapeShape(p.center,p.yaw,m.Width,m.Depth,0f);var house=bare.Inflated(1f);
                    Vector2 facade=p.center+PilotXZ(rot*Vector3.forward)*m.Depth*.5f;
                    Vector3 offset=rot*Vector3.Scale(new Vector3(m.bounds.center.x,m.bounds.min.y,m.bounds.center.z),m.scale);
                    if(Vector2.Distance(facade,p.end)>.002f||Mathf.Abs(m.Width-p.width)>.001f||Mathf.Abs(m.Depth-p.depth)>.001f||
                        Mathf.Abs(m.Height-p.height)>.001f||!MixedGeometry(c,f,house,p.end,links,used)||
                        !MixedGround(c,bare,f.reference,report,out float lo,out float hi)||Mathf.Abs(lo-p.groundMin)>.002f||Mathf.Abs(hi-p.groundMax)>.002f||
                        Vector3.Distance(new Vector3(p.center.x,hi+.02f,p.center.y)-offset,p.position)>.002f||
                        !TryPlanPilotApproachWithGrade(p.start,p.end,PilotXZ(rot*Vector3.right),hi+.02f,f.reference,f.support,c.terrain,c.region,.15f,out var approach,out _)||
                        approach.grade>.15f)
                        throw new InvalidOperationException("Shop foundation/access changed: "+p.prefab);
                    var obj=PrefabUtility.InstantiatePrefab(m.asset,buildings) as GameObject;
                    if(obj==null||obj.scene!=copy)throw new InvalidOperationException("Shop ownership failed.");
                    obj.name="Block "+p.block+" "+p.frontage+" "+approaches.Count.ToString("D3")+" - "+m.asset.name;
                    obj.transform.localScale=m.scale;obj.transform.SetPositionAndRotation(p.position,rot);
                    foreach(var col in obj.GetComponentsInChildren<Collider>(true))col.enabled=false;
                    var box=obj.AddComponent<BoxCollider>();box.center=m.bounds.center;box.size=m.bounds.size;box.isTrigger=false;
                    Physics.SyncTransforms();
                    var actual=InfillBounds(box.bounds);
                    if(!obj.GetComponentsInChildren<MeshRenderer>(false).Any(x=>x.enabled)||
                        !RoadsideBuildingPlacementTool.TryCalculatePreciseLocalBounds(obj.transform,out Bounds measured)||
                        (measured.center-m.bounds.center).sqrMagnitude>.0001f||(measured.size-m.bounds.size).sqrMagnitude>.0001f||
                        Vector2.Distance(actual.min,bare.Bounds.min)>.01f||Vector2.Distance(actual.max,bare.Bounds.max)>.01f||
                        Mathf.Abs(box.bounds.min.y-hi-.02f)>.002f)
                        throw new InvalidOperationException("Shop actual model/collider mismatch.");
                    foreach(float x in new[]{-.75f,0f,.75f})foreach(float z in new[]{-.75f,0f,.75f})
                    {
                        var q=bare.center+bare.right*(bare.halfWidth*x)+bare.along*(bare.halfLength*z);
                        if(!PilotSurfaceRay(box,q,box.bounds.max.y,out float y)||Mathf.Abs(y-box.bounds.max.y)>.01f)
                            throw new InvalidOperationException("Shop collider ray mismatch.");
                        report.colliderProbes++;
                    }
                    approach.facade=box;BuildPilotApproach(copy,paths,c.material,approach,approaches.Count);
                    Physics.SyncTransforms();ValidatePilotApproach(approach,c.terrain,out _);approaches.Add(approach);
                    used.Add(house);used.Add(CourtFootprint.Strip(p.start,p.end,1.2f).Inflated(.5f));
                    report.maxFoundationRelief=Mathf.Max(report.maxFoundationRelief,hi-lo);
                }
                report.accessMeshes=PersistPilotMeshes(paths.gameObject,folder,"AccessMeshes");
                if(report.accessMeshes!=report.shops||buildings.childCount!=report.shops||paths.childCount!=report.shops||approaches.Count!=report.shops)
                    throw new InvalidOperationException("Mixed-use accounting mismatch.");
                Physics.SyncTransforms();
                for(int i=0;i<approaches.Count;i++)
                {
                    var p=report.records[i];var a=approaches[i];
                    p.probes=ValidatePilotApproach(a,c.terrain,out float seam);p.seam=seam;p.grade=a.grade;
                    report.approachProbes+=p.probes;report.maxSeam=Mathf.Max(report.maxSeam,seam);report.maxGrade=Mathf.Max(report.maxGrade,a.grade);
                }
                // Reconstruct the old physical scope independently before committing outputs.
                var retained=PrepareUrbanLinks(copy,reports,infill,context.region,checkpoint);
                ProtectMixedLandscape(retained,VerifyLandscapeLinks(retained,linkReport),previous);
                CheckEvidence();
                if(InfillHash(planPath)!=planHash||watched.Any(x=>x==null||EditorUtility.IsDirty(x)))throw new InvalidOperationException("Existing shared assets or plan changed.");
                report.scene=dest;
                if(!EditorSceneManager.SaveScene(copy,dest))throw new InvalidOperationException("Mixed-use scene save failed.");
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
                    foreach(var m in loose)if(m!=null)Object.DestroyImmediate(m);
                    if(owned&&!AssetDatabase.DeleteAsset(dest))clean=false;
                    if(folderOwned&&!AssetDatabase.DeleteAsset(folder))clean=false;
                    if(jsonOwned&&File.Exists(json)&&!AssetDatabase.DeleteAsset(json))clean=false;
                }
                CheckEvidence();
                if(!clean||!source.IsValid()||SceneManager.GetActiveScene()!=source||SceneManager.sceneCount!=1||InfillHash(planPath)!=planHash)
                    throw new InvalidOperationException("Mixed-use cleanup/source verification failed.");
            }
            Debug.Log("[ProceduralWorld] V8.9 PHYSICAL MIXED USE PASS: "+dest+"; shops "+report.shops+", street/court "+
                report.streetShops+"/"+report.courtShops+", distinct models "+report.distinctModels+", total buildings "+report.totalBuildings+
                ", retained props "+report.retainedProps+", access meshes "+report.accessMeshes+", probes "+report.approachProbes+
                ", max grade "+(report.maxGrade*100f).ToString("F2")+"%, max seam "+report.maxSeam.ToString("F4")+" m, foundation relief "+
                report.maxFoundationRelief.ToString("F3")+" m; "+json+"; source unchanged. Full Generate locked.");
            Selection.activeObject=AssetDatabase.LoadAssetAtPath<SceneAsset>(dest);
            if(Selection.activeObject!=null)EditorGUIUtility.PingObject(Selection.activeObject);
        }
    }
}

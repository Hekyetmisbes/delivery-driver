using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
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
        private const string InfillMenu="Tools/Delivery Driver/City/Densify Saved Park Pilot";
        [Serializable] private sealed class InfillReport
        {
            public string sourceScene,scene,fingerprint;
            public int originalBuildings,originalProps,originalParkProps,candidates,placed,skipped,approachProbes;
            public float maxGrade,maxSeam;
            public List<InfillEntry> records=new List<InfillEntry>();
        }
        [Serializable] private sealed class InfillParkEvidence
        {
            public string sourceScene,scene,fingerprint;
            public int built,trees,benches;
        }
        [Serializable] private sealed class InfillDecorationEvidence
        {
            public string sourceScene,decoratedScene;
            public int placed;
        }
        [Serializable] private sealed class InfillEntry
        {
            public string road,prefab,reason;
            public Vector3 position;
            public Rect footprint;
            public bool placed;
        }
        [MenuItem(InfillMenu,false,8)]
        private static void RunInfill()
        {
            try{BuildInfill();}
            catch(OperationCanceledException){Debug.Log("[ProceduralWorld] V8.2 infill cancelled.");}
            catch(Exception ex){Debug.LogException(ex);}
            finally{EditorUtility.ClearProgressBar();}
        }
        private static string InfillHash(string path)
        {
            using(var stream=File.OpenRead(path))
            using(var sha=SHA256.Create())return Convert.ToBase64String(sha.ComputeHash(stream));
        }
        private static bool InfillTouch(Rect a,Rect b)=>a.xMin<=b.xMax&&a.xMax>=b.xMin&&a.yMin<=b.yMax&&a.yMax>=b.yMin;
        private static Rect InfillPad(Rect r,float p)=>Rect.MinMaxRect(r.xMin-p,r.yMin-p,r.xMax+p,r.yMax+p);
        private static Rect InfillBounds(Bounds b)=>Rect.MinMaxRect(b.min.x,b.min.z,b.max.x,b.max.z);
        private static bool InfillFinite(Rect r)=>r.width>0f&&r.height>0f&&new[]{r.xMin,r.xMax,r.yMin,r.yMax}.All(v=>!float.IsNaN(v)&&!float.IsInfinity(v));
        private static int InfillCount(string s,string pattern)
        {
            var m=Regex.Match(s,pattern);if(!m.Success)throw new InvalidOperationException("Missing pilot evidence: "+pattern);
            return int.Parse(m.Groups[1].Value,CultureInfo.InvariantCulture);
        }
        private static void BuildInfill()
        {
            Scene source=SceneManager.GetActiveScene();
            if(EditorApplication.isPlayingOrWillChangePlaymode||EditorApplication.isCompiling||PilotManualDriveWindow.HasLiveSession||
                PrefabStageUtility.GetCurrentPrefabStage()!=null||SceneManager.sceneCount!=1||source.isDirty||
                !source.name.StartsWith("ParkPilot_",StringComparison.Ordinal)||
                !source.path.StartsWith("Assets/ProceduralPilotTests/Istanbul_Buildings_Wide_",StringComparison.Ordinal))
                throw new InvalidOperationException("Open only the clean saved ParkPilot scene in Edit Mode.");
            string dir=Path.GetDirectoryName(source.path).Replace('\\','/');
            string evidence=File.ReadAllText(dir+"/PilotReport.txt"),park=File.ReadAllText(dir+"/ParkReport_"+source.name.Substring("ParkPilot_".Length)+".json");
            var parkEvidence=JsonUtility.FromJson<InfillParkEvidence>(park);
            var fp=Regex.Match(evidence,@"source fingerprint ([A-F0-9]{64});");
            var bounds=Regex.Match(evidence,@"tile \[\d+,\d+\] \(x:(-?[0-9.]+), y:(-?[0-9.]+), width:([0-9.]+), height:([0-9.]+)\)");
            if(!fp.Success||!bounds.Success||!evidence.StartsWith("V7.4 PHYSICAL BUILDING PILOT PASS: "+dir+"/PhysicalPilot.unity;")||
                !evidence.Contains("V7.9 wide district")||parkEvidence==null||parkEvidence.scene!=source.path||
                parkEvidence.fingerprint!=fp.Groups[1].Value||parkEvidence.built<1||
                string.IsNullOrEmpty(parkEvidence.sourceScene)||!parkEvidence.sourceScene.StartsWith(dir+"/DecoratedPilot_",StringComparison.Ordinal))
                throw new InvalidOperationException("Matching saved park and original pilot evidence required.");
            string decorName=Path.GetFileNameWithoutExtension(parkEvidence.sourceScene);
            var decorEvidence=JsonUtility.FromJson<InfillDecorationEvidence>(File.ReadAllText(dir+"/DecorationReport_"+decorName.Substring("DecoratedPilot_".Length)+".json"));
            if(decorEvidence==null||decorEvidence.decoratedScene!=parkEvidence.sourceScene||decorEvidence.sourceScene!=dir+"/PhysicalPilot.unity"||
                decorEvidence.placed<1||!File.Exists(parkEvidence.sourceScene))
                throw new InvalidOperationException("Matching original decoration evidence required.");
            float Num(int i)=>float.Parse(bounds.Groups[i].Value,CultureInfo.InvariantCulture);
            Rect region=new Rect(Num(1)+1f,Num(2)+1f,Num(3)-2f,Num(4)-2f);
            if(!InfillFinite(region)||(Num(3)!=500f&&Num(3)!=375f)||Num(4)!=Num(3))throw new InvalidOperationException("Invalid pilot district.");
            string fingerprint=fp.Groups[1].Value;
            string checkpoints=Path.Combine("Library","ProceduralWorldCheckpoints"),snapshot=null;
            if(Directory.Exists(checkpoints))
                snapshot=Directory.GetDirectories(checkpoints).Where(d=>Path.GetFileName(d).EndsWith(fingerprint.Substring(0,8),StringComparison.Ordinal))
                    .OrderByDescending(d=>d,StringComparer.Ordinal).Select(d=>Path.Combine(d,"final.json")).FirstOrDefault(File.Exists);
            if(snapshot==null)snapshot=EditorUtility.OpenFilePanel("Choose matching final.json preview checkpoint",checkpoints,"json");
            if(string.IsNullOrEmpty(snapshot))return;
            if(new FileInfo(snapshot).Length>150L*1024*1024)throw new InvalidOperationException("Preview checkpoint too large.");
            var plan=JsonUtility.FromJson<ProceduralWorldPlanner.PreviewSnapshot>(File.ReadAllText(snapshot));
            if(plan==null||plan.format!=1||plan.fingerprint!=fingerprint||plan.scenePath!="Assets/Scenes/GameScene.unity"||
                plan.parks==null||plan.lots==null||plan.protectedAreas==null||plan.nodes==null||plan.edges==null||
                plan.detached==null||plan.links==null||plan.settingsDescription==null)
                throw new InvalidOperationException("Matching complete preview checkpoint required.");
            var settingsText=plan.settingsDescription.Split('\n').Select(x=>x.Trim()).ToHashSet();
            if(!settingsText.Contains("width=8.5")||!settingsText.Contains("sidewalk=2.2")||!settingsText.Contains("parcelAccessGrade=0.15"))
                throw new InvalidOperationException("Infill supports the verified 8.5m / 2.2m / 15% profile only.");
            if(plan.lots.Concat(plan.parks).Any(a=>a==null||!InfillFinite(a.bounds))||plan.protectedAreas.Any(a=>!InfillFinite(a)))
                throw new InvalidOperationException("Invalid reservation bounds.");
            var reservations=plan.lots.Concat(plan.parks).Select(a=>a.bounds).Concat(plan.protectedAreas)
                .Where(r=>InfillTouch(region,r)).ToList();
            // Retain corridors even for source roads not represented in the
            // current crop; do not fill a missing/omitted future road.
            var corridors=new List<(int a,int b,Vector2 p,Vector2 q)>();
            foreach(var edge in plan.edges.Concat(plan.detached).Concat(plan.links))
            {
                if(edge==null||edge.a<0||edge.a>=plan.nodes.Count||edge.b<0||edge.b>=plan.nodes.Count||
                    plan.nodes[edge.a]==null||plan.nodes[edge.b]==null||edge.points==null||edge.points.Count<2||
                    edge.points.Any(v=>new[]{v.x,v.y,v.z}.Any(f=>float.IsNaN(f)||float.IsInfinity(f))))
                    throw new InvalidOperationException("Invalid source road geometry.");
                for(int i=1;i<edge.points.Count;i++)
                {
                    Vector2 a=PilotXZ(edge.points[i-1]),b=PilotXZ(edge.points[i]);
                    if(InfillTouch(InfillPad(PilotBox(new[]{a,b}),10f),region))
                        corridors.Add((plan.nodes[edge.a].id,plan.nodes[edge.b].id,a,b));
                }
            }
            var catalogue=new List<PilotPrefab>();
            foreach(var item in RoadsideBuildingPlacementTool.ReadPreviewFootprints().OrderBy(x=>x.name,StringComparer.Ordinal))
            {
                var asset=AssetDatabase.LoadAssetAtPath<GameObject>(item.name);
                if(asset==null||!asset.activeSelf||asset.GetComponentsInChildren<MonoBehaviour>(true).Length>0||
                    asset.GetComponentsInChildren<Rigidbody>(true).Length>0||asset.GetComponentsInChildren<Animator>(true).Length>0||
                    !RoadsideBuildingPlacementTool.TryCalculatePreciseLocalBounds(asset.transform,out Bounds b))continue;
                Vector3 scale=asset.transform.localScale;
                float w=b.size.x*scale.x,d=b.size.z*scale.z;
                if(scale.x<=0||scale.y<=0||scale.z<=0||b.size.y*scale.y<1f||w<1.2f||w>12f||d<2f||d>16f)continue;
                catalogue.Add(new PilotPrefab{path=item.name,asset=asset,bounds=b,scale=scale,width=w,depth=d});
            }
            if(catalogue.Count==0)throw new InvalidOperationException("No compact measured building prefab fits 12x16m catalogue cap.");
            if(!EditorUtility.DisplayDialog("Create denser city scene?",
                "Try supplemental compact roadside buildings between existing reserved lots, keeping all old buildings, parks, props and roads. "+
                "New buildings get their own verified pedestrian approaches. This is a local infill experiment, not a change to the city plan. "+
                "Save a separate scene copy; no terrain grading.","Build separate infill scene","Cancel"))return;
            string hash=InfillHash(source.path);
            string suffix=DateTime.UtcNow.ToString("yyyyMMdd_HHmmss")+"_"+Guid.NewGuid().ToString("N").Substring(0,8);
            string dest=dir+"/DensePilot_"+suffix+".unity",folder=dir+"/InfillAssets_"+suffix,json=dir+"/InfillReport_"+suffix+".json";
            var report=new InfillReport{sourceScene=source.path,scene=dest,fingerprint=fingerprint};
            Scene copy=default;bool owned=false,folderOwned=false,saved=false;
            var approaches=new List<PilotApproach>();
            try
            {
                if(source.isDirty||SceneManager.GetActiveScene()!=source||SceneManager.sceneCount!=1)
                    throw new InvalidOperationException("Source changed during confirmation.");
                if(!AssetDatabase.CopyAsset(source.path,dest))throw new InvalidOperationException("Could not copy park scene.");
                owned=true;copy=EditorSceneManager.OpenScene(dest,OpenSceneMode.Additive);
                if(copy==source||!copy.IsValid()||!copy.isLoaded||SceneManager.sceneCount!=2)throw new InvalidOperationException("Invalid infill scene copy.");
                if(SceneManager.GetActiveScene()!=copy)SceneManager.SetActiveScene(copy);
                if(SceneManager.GetActiveScene()!=copy||source.isDirty)throw new InvalidOperationException("Could not activate infill scene.");
                var root=copy.GetRootGameObjects().Single(o=>o.name=="PW Physical Pilot - Neighborhood and Buildings");
                var roadsRoot=root.transform.Find("Roads and junction visuals");
                var buildings=root.transform.Find("Buildings - verified pilot lots");
                var access=root.transform.Find("Pedestrian approaches - verified local mesh");
                var props=root.transform.Find("V8.0 Roadside decoration - verified footprints");
                var parks=root.transform.Find("V8.1 Planned park interiors");
                if(roadsRoot==null||buildings==null||access==null||props==null||parks==null||
                    buildings.childCount!=InfillCount(evidence,@"Buildings placed / eligible plan lots (\d+)/")||
                    access.childCount!=buildings.childCount||parks.childCount!=parkEvidence.built||props.childCount!=decorEvidence.placed||
                    parks.GetComponentsInChildren<BoxCollider>(false).Count(c=>c.enabled)!=parkEvidence.trees+parkEvidence.benches)
                    throw new InvalidOperationException("Source scope differs from verified pilot.");
                report.originalBuildings=buildings.childCount;report.originalProps=props.childCount;
                report.originalParkProps=parks.GetComponentsInChildren<BoxCollider>(false).Count(c=>c.enabled);
                var roads=roadsRoot.GetComponentsInChildren<SplineRoad>(false).OrderBy(r=>r.name,StringComparer.Ordinal).ToArray();
                if(roads.Length!=InfillCount(evidence,@"; roads (\d+) \(")||roads.Any(r=>!r.IsUsable))throw new InvalidOperationException("Source road count differs.");
                var terrain=root.GetComponentsInChildren<TerrainCollider>(false).Single();
                var watched=root.GetComponentsInChildren<MeshFilter>(false).Select(f=>(Object)f.sharedMesh)
                    .Concat(new Object[]{terrain.terrainData}).Where(a=>a!=null).Distinct().ToDictionary(a=>a,a=>EditorUtility.IsDirty(a));
                if(watched.Keys.Any(a=>!AssetDatabase.Contains(a))||watched.Values.Any(x=>x))throw new InvalidOperationException("Existing geometry assets must be clean.");
                Physics.SyncTransforms();
                var occupied=new[]{buildings,access,props,parks}.SelectMany(t=>t.GetComponentsInChildren<Collider>(false))
                    .Where(c=>c.enabled).Select(c=>InfillPad(InfillBounds(c.bounds),.25f)).ToList();
                var triangles=new List<PavedTriangle>();
                foreach(var f in roadsRoot.GetComponentsInChildren<MeshFilter>(false))
                {
                    if(f.sharedMesh==null)continue;
                    var v=f.sharedMesh.vertices.Select(x=>PilotXZ(f.transform.TransformPoint(x))).ToArray();
                    var idx=f.sharedMesh.triangles;
                    for(int i=0;i<idx.Length;i+=3)
                    {
                        Vector2 a=v[idx[i]],b=v[idx[i+1]],c=v[idx[i+2]];
                        triangles.Add(new PavedTriangle{a=a,b=b,c=c,bounds=PilotBox(new[]{a,b,c})});
                    }
                }
                if(triangles.Count==0)throw new InvalidOperationException("Missing paved geometry.");
                bool Reserved(Rect b)=>reservations.Any(r=>InfillTouch(r,b))||occupied.Any(r=>InfillTouch(r,b));
                bool PavedHit(Rect b)=>triangles.Any(t=>InfillTouch(t.bounds,b)&&PilotTriangleOverlapsRect(t.a,t.b,t.c,b));
                if(string.IsNullOrEmpty(AssetDatabase.CreateFolder(dir,Path.GetFileName(folder))))throw new InvalidOperationException("Could not create infill asset folder.");
                folderOwned=true;
                var rootNew=NewRoot(copy,"V8.2 Supplemental compact buildings",root.transform).transform;
                var accessNew=NewRoot(copy,"V8.2 Supplemental pedestrian approaches",root.transform).transform;
                var material=access.GetComponentInChildren<MeshRenderer>(false)?.sharedMaterial;
                if(material==null||!AssetDatabase.Contains(material))throw new InvalidOperationException("Missing persisted approach material.");
                var uses=new Dictionary<string,int>();
                const float paved=6.45f,frontage=12.45f;
                foreach(var road in roads)
                {
                    if(report.placed>=120)break;
                    var id=Regex.Match(road.name,@"^Pilot_Road_(-?\d+)_(-?\d+)_piece_");
                    if(!id.Success)throw new InvalidOperationException("Unknown source road identity "+road.name);
                    int sa=int.Parse(id.Groups[1].Value),sb=int.Parse(id.Groups[2].Value);
                    if(!corridors.Any(c=>c.a==sa&&c.b==sb||c.a==sb&&c.b==sa))
                        throw new InvalidOperationException("Road missing from checkpoint "+road.name);
                    var asphalt=road.transform.Find("Asphalt")?.GetComponent<MeshCollider>();
                    var sidewalk=road.transform.Find("Sidewalks")?.GetComponent<MeshCollider>();
                    float length=road.GetTotalLength();
                    Vector2 startNode=PilotXZ(road.GetControlPoint(0)),endNode=PilotXZ(road.GetControlPoint(road.ControlPointCount-1));
                    // 8m candidate spacing, actual padded footprints decide
                    // what fits. 25m junction exclusion remains unchanged.
                    for(float d=25f;d<=length-25f&&report.placed<120;d+=8f)
                    {
                        float t=road.DistanceToT(d);Vector3 center=road.GetPoint(t);
                        if(Vector2.Distance(PilotXZ(center),startNode)<25f-.01f||
                            Vector2.Distance(PilotXZ(center),endNode)<25f-.01f)continue;
                        Vector2 tangent=PilotXZ(road.GetTangent(t)).normalized;
                        if(tangent.sqrMagnitude<.99f)continue;
                        Vector2 normal=new Vector2(-tangent.y,tangent.x);
                        foreach(int sign in new[]{-1,1})
                        {
                            if(report.placed>=120)break;
                            var rec=new InfillEntry{road=road.name,reason="No safe compact building/approach fit"};
                            report.records.Add(rec);report.candidates++;
                            if(report.candidates%16==0&&EditorUtility.DisplayCancelableProgressBar("V8.2 local building infill",
                                "Candidates "+report.candidates+", additional buildings "+report.placed,Array.IndexOf(roads,road)/(float)roads.Length))
                                throw new OperationCanceledException();
                            Vector2 inward=normal*sign,p=PilotXZ(center),front=p+inward*frontage;
                            Vector2 start=p+inward*(paved-.05f),end=front+inward;
                            Quaternion rotation=Quaternion.LookRotation(new Vector3(-inward.x,0,-inward.y),Vector3.up);
                            Vector2 right=PilotXZ(rotation*Vector3.right);
                            Rect accessBox=PilotBox(new[]{start-right*.6f,start+right*.6f,end-right*.6f,end+right*.6f});
                            if(!PilotRectInside(region,accessBox)||Reserved(accessBox)||
                                corridors.Any(c=>!(c.a==sa&&c.b==sb||c.a==sb&&c.b==sa)&&
                                    ProceduralWorldPlanner.SegmentHitsRect(c.p,c.q,accessBox,paved)))
                            {rec.reason="Access conflicts with reservation, existing object or other road";continue;}
                            Vector2 middle=(start+end)*.5f;
                            Vector2 Local(Vector2 q)=>new Vector2(Vector2.Dot(q-middle,right),Vector2.Dot(q-middle,inward));
                            float run=Vector2.Distance(start,end);
                            Rect strip=new Rect(-.6f,-run*.5f+.15f,1.2f,run-.15f);
                            if(triangles.Any(q=>InfillTouch(q.bounds,accessBox)&&PilotTriangleOverlapsRect(Local(q.a),Local(q.b),Local(q.c),strip))||
                                !PilotSurfaceRay(asphalt,p,center.y,out float roadY)||Mathf.Abs(roadY-center.y-.03f)>.15f||
                                !PilotSurfaceRay(sidewalk,p+inward*(paved-.1f),roadY,out _))
                            {rec.reason="Actual paved frontage or access screen failed";continue;}
                            foreach(var model in catalogue.OrderBy(m=>uses.TryGetValue(m.path,out int n)?n:0)
                                .ThenByDescending(m=>m.width*m.depth).ThenBy(m=>m.path,StringComparer.Ordinal))
                            {
                                float hw=model.width*.5f,hd=model.depth*.5f;
                                Vector2 f=front+inward*(1f+hd);
                                Rect box=PilotBox(new[]{f-right*hw-inward*hd,f+right*hw-inward*hd,f+right*hw+inward*hd,f-right*hw+inward*hd});
                                Rect padded=InfillPad(box,1f);
                                if(!PilotRectInside(region,padded)||Reserved(padded)||PavedHit(padded)||
                                    corridors.Any(c=>ProceduralWorldPlanner.SegmentHitsRect(c.p,c.q,padded,paved+2f)))continue;
                                float low=float.PositiveInfinity,high=float.NegativeInfinity;bool ok=true;
                                int nx=Mathf.Max(1,Mathf.CeilToInt(model.width)),nz=Mathf.Max(1,Mathf.CeilToInt(model.depth));
                                for(int z=0;z<=nz&&ok;z++)for(int x=0;x<=nx;x++)
                                {
                                    Vector2 q=f+right*Mathf.Lerp(-hw,hw,x/(float)nx)+inward*Mathf.Lerp(-hd,hd,z/(float)nz);
                                    if(!PilotSurfaceRay(terrain,q,roadY,out float y)){ok=false;break;}
                                    low=Mathf.Min(low,y);high=Mathf.Max(high,y);
                                }
                                if(!ok||high-low>PilotFoundationRelief)continue;
                                if(!TryPlanPilotApproachWithGrade(start,end,right,high+.02f,roadY,sidewalk,terrain,region,.15f,out var approach,out string reason))
                                {rec.reason=reason;continue;}
                                var instance=PrefabUtility.InstantiatePrefab(model.asset,rootNew) as GameObject;
                                if(instance==null||instance.scene!=copy)throw new InvalidOperationException("Infill instance ownership failed.");
                                instance.name="Infill_"+report.placed.ToString("D3")+"_"+model.asset.name;
                                instance.transform.localScale=model.scale;instance.transform.rotation=rotation;
                                Vector3 offset=rotation*Vector3.Scale(new Vector3(model.bounds.center.x,model.bounds.min.y,model.bounds.center.z),model.scale);
                                instance.transform.position=new Vector3(f.x,high+.02f,f.y)-offset;
                                foreach(var col in instance.GetComponentsInChildren<Collider>(true))col.enabled=false;
                                var collider=instance.AddComponent<BoxCollider>();collider.center=model.bounds.center;collider.size=model.bounds.size;
                                Physics.SyncTransforms();
                                if(!instance.GetComponentsInChildren<MeshRenderer>(false).Any(v=>v.enabled)||
                                    !RoadsideBuildingPlacementTool.TryCalculatePreciseLocalBounds(instance.transform,out Bounds measured)||
                                    (measured.center-model.bounds.center).sqrMagnitude>.0001f||(measured.size-model.bounds.size).sqrMagnitude>.0001f||
                                    !PilotRectInside(padded,InfillBounds(collider.bounds)))
                                    throw new InvalidOperationException("Infill building footprint validation failed.");
                                approach.facade=collider;BuildPilotApproach(copy,accessNew,material,approach,report.placed);
                                Physics.SyncTransforms();ValidatePilotApproach(approach,terrain,out float seam);approach.seam=seam;
                                approaches.Add(approach);occupied.Add(padded);occupied.Add(InfillPad(approach.bounds,.25f));
                                uses.TryGetValue(model.path,out int count);uses[model.path]=count+1;
                                rec.placed=true;rec.prefab=model.path;rec.position=instance.transform.position;rec.footprint=box;
                                rec.reason="Placed; actual foundation and approach checked";
                                report.placed++;report.maxGrade=Mathf.Max(report.maxGrade,approach.grade);break;
                            }
                        }
                    }
                }
                report.skipped=report.candidates-report.placed;
                if(report.placed==0)throw new InvalidOperationException("V8.2 INFILL BLOCKED: no safe extra buildings. "+
                    string.Join(" | ",report.records.GroupBy(x=>x.reason).Select(g=>g.Count()+"x "+g.Key)));
                if(PersistPilotMeshes(accessNew.gameObject,folder,"AccessMeshes")!=report.placed||
                    rootNew.childCount!=report.placed||accessNew.childCount!=report.placed||approaches.Count!=report.placed)
                    throw new InvalidOperationException("Infill accounting mismatch.");
                Physics.SyncTransforms();
                foreach(var approach in approaches)
                {
                    report.approachProbes+=ValidatePilotApproach(approach,terrain,out float seam);
                    if(Mathf.Abs(seam-approach.seam)>.0001f)throw new InvalidOperationException("Infill seam changed after persistence.");
                    report.maxSeam=Mathf.Max(report.maxSeam,seam);
                }
                if(source.isDirty||InfillHash(source.path)!=hash||watched.Any(a=>a.Key==null||EditorUtility.IsDirty(a.Key)!=a.Value)||
                    buildings.childCount!=report.originalBuildings||props.childCount!=report.originalProps||
                    parks.GetComponentsInChildren<BoxCollider>(false).Count(c=>c.enabled)!=report.originalParkProps)
                    throw new InvalidOperationException("Existing source or geometry changed.");
                File.WriteAllText(json,JsonUtility.ToJson(report,true));AssetDatabase.ImportAsset(json);
                if(!EditorSceneManager.SaveScene(copy,dest))throw new InvalidOperationException("Infill scene save failed.");
                saved=true;
            }
            finally
            {
                bool clean=true;
                if(source.IsValid()&&source.isLoaded&&SceneManager.GetActiveScene()!=source)SceneManager.SetActiveScene(source);
                var loose=(!saved&&copy.IsValid()&&copy.isLoaded)?copy.GetRootGameObjects()
                    .SelectMany(g=>g.GetComponentsInChildren<MeshFilter>(true)).Select(f=>f.sharedMesh)
                    .Where(m=>m!=null&&!AssetDatabase.Contains(m)).Distinct().ToArray():Array.Empty<Mesh>();
                if(copy.IsValid()&&copy.isLoaded&&!EditorSceneManager.CloseScene(copy,true))clean=false;
                if(!saved)
                {
                    foreach(var mesh in loose)if(mesh!=null)Object.DestroyImmediate(mesh);
                    if(owned&&!AssetDatabase.DeleteAsset(dest))clean=false;
                    if(folderOwned&&!AssetDatabase.DeleteAsset(folder))clean=false;
                    if(File.Exists(json)&&!AssetDatabase.DeleteAsset(json))clean=false;
                }
                if(!clean||!source.IsValid()||source.isDirty||SceneManager.GetActiveScene()!=source||SceneManager.sceneCount!=1||InfillHash(source.path)!=hash)
                    throw new InvalidOperationException("Infill cleanup/source verification failed.");
            }
            Debug.Log("[ProceduralWorld] V8.2 LOCAL BUILDING INFILL PASS: "+dest+"; original buildings "+report.originalBuildings+
                ", additional "+report.placed+"/"+report.candidates+", total "+(report.originalBuildings+report.placed)+", skipped "+report.skipped+
                ", original roadside/park props "+report.originalProps+"/"+report.originalParkProps+", approach probes "+report.approachProbes+
                ", max grade "+(report.maxGrade*100f).ToString("F1")+"%, max seam "+report.maxSeam.ToString("F3")+" m; "+json+
                "; original plan and source scene unchanged. Supplemental local lots only, no actual doors, driveways or driving certification. Full Generate locked.");
            Selection.activeObject=AssetDatabase.LoadAssetAtPath<SceneAsset>(dest);
            if(Selection.activeObject!=null)EditorGUIUtility.PingObject(Selection.activeObject);
        }
    }
}

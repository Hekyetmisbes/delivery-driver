using System;
using System.Collections.Generic;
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
    internal static partial class ProceduralWorldPilotDecoration
    {
        private const string ParkMenu="Tools/Delivery Driver/City/Build Planned Parks in Decorated Pilot";
        [Serializable] private sealed class ParkRecord
        {
            public string kind,district,reason;
            public Rect reservationBounds,bounds;
            public bool built,clipped;
            public float reservationArea,builtArea,builtFraction,physicalInset;
            public int groundProbes,trees,benches;
        }
        [Serializable] private sealed class ParkReport
        {
            public string sourceScene,scene,fingerprint;
            public int intersecting,contained,clippedEligible,built,clippedBuilt,trees,benches;
            public float builtArea;
            public List<ParkRecord> records=new List<ParkRecord>();
        }
        [MenuItem(ParkMenu,false,7)]
        private static void RunParks()
        {
            try{BuildParks();}
            catch(OperationCanceledException){Debug.Log("[ProceduralWorld] V8.1 parks cancelled.");}
            catch(Exception ex){Debug.LogException(ex);}
            finally{EditorUtility.ClearProgressBar();}
        }
        [MenuItem(ParkMenu,true)]
        private static bool CanRunParks()=>CanRun();
        private static bool FiniteRect(Rect r)=>r.width>0f&&r.height>0f&&
            new[]{r.xMin,r.xMax,r.yMin,r.yMax}.All(v=>!float.IsNaN(v)&&!float.IsInfinity(v));

        // Intersect only with the already inset verified district. Never
        // expand a reservation, invent a new one, or modify the source plan.
        internal static bool TryClipPark(Rect reservation,Rect region,out Rect result)
        {
            result=Rect.MinMaxRect(Mathf.Max(reservation.xMin,region.xMin),Mathf.Max(reservation.yMin,region.yMin),
                Mathf.Min(reservation.xMax,region.xMax),Mathf.Min(reservation.yMax,region.yMax));
            return FiniteRect(reservation)&&FiniteRect(region)&&FiniteRect(result)&&result.width>=12f&&result.height>=12f;
        }

        private static void BuildParks()
        {
            Scene source=SceneManager.GetActiveScene();
            if(!CanRun()||PilotManualDriveWindow.HasLiveSession||PrefabStageUtility.GetCurrentPrefabStage()!=null||
                SceneManager.sceneCount!=1||source.isDirty||!source.name.StartsWith("DecoratedPilot_",StringComparison.Ordinal)||
                !source.path.StartsWith("Assets/ProceduralPilotTests/Istanbul_Buildings_Wide_",StringComparison.Ordinal))
                throw new InvalidOperationException("Open only the clean saved DecoratedPilot in Edit Mode.");
            string dir=Path.GetDirectoryName(source.path).Replace('\\','/');
            string original=dir+"/PhysicalPilot.unity",pilotReport=dir+"/PilotReport.txt";
            string decorReport=dir+"/DecorationReport_"+source.name.Substring("DecoratedPilot_".Length)+".json";
            if(!File.Exists(original)||!File.Exists(pilotReport)||!File.Exists(decorReport))
                throw new InvalidOperationException("Original pilot and matching decoration reports required.");
            string evidence=File.ReadAllText(pilotReport);
            var decorated=JsonUtility.FromJson<Report>(File.ReadAllText(decorReport));
            if(!evidence.StartsWith("V7.4 PHYSICAL BUILDING PILOT PASS: "+original+";",StringComparison.Ordinal)||
                !evidence.Contains("V7.9 wide district")||decorated==null||decorated.sourceScene!=original||
                decorated.decoratedScene!=source.path||decorated.placed<=0)
                throw new InvalidOperationException("Saved pilot/decoration evidence does not match.");
            var match=Regex.Match(evidence,@"source fingerprint ([A-F0-9]{64});");
            if(!match.Success)throw new InvalidOperationException("Missing pilot input fingerprint.");
            string fingerprint=match.Groups[1].Value;
            // Search only local planner checkpoints; prefer exact fingerprint,
            // never a different city's or a different preview's reservations.
            string checkpointRoot=Path.Combine("Library","ProceduralWorldCheckpoints");
            string snapshot=null;
            if(Directory.Exists(checkpointRoot))
                snapshot=Directory.GetDirectories(checkpointRoot).Where(d=>Path.GetFileName(d).EndsWith(fingerprint.Substring(0,8),StringComparison.Ordinal))
                    .OrderByDescending(d=>d,StringComparer.Ordinal).Select(d=>Path.Combine(d,"final.json")).FirstOrDefault(File.Exists);
            if(snapshot==null)snapshot=EditorUtility.OpenFilePanel("Choose matching final.json preview checkpoint",checkpointRoot,"json");
            if(string.IsNullOrEmpty(snapshot))return;
            if(new FileInfo(snapshot).Length>150L*1024*1024)throw new InvalidOperationException("Preview checkpoint too large.");
            var plan=JsonUtility.FromJson<ProceduralWorldPlanner.PreviewSnapshot>(File.ReadAllText(snapshot));
            if(plan==null||plan.format!=1||plan.fingerprint!=fingerprint||plan.scenePath!="Assets/Scenes/GameScene.unity"||
                plan.parks==null||plan.lots==null||plan.protectedAreas==null)
                throw new InvalidOperationException("Checkpoint fingerprint or reservation data does not match the saved pilot. No parks generated.");
            if(plan.parks.Concat(plan.lots).Any(a=>a==null||!FiniteRect(a.bounds))||
                plan.parks.Any(a=>a.corners==null||a.corners.Length!=4||a.corners.Any(v=>
                    new[]{v.x,v.y,v.z}.Any(f=>float.IsNaN(f)||float.IsInfinity(f))))||
                plan.protectedAreas.Any(r=>!FiniteRect(r)))
                throw new InvalidOperationException("Invalid plan reservation geometry.");
            Rect region=ReadRegion(evidence);
            var parks=plan.parks.Where(a=>a.sector=="İstanbul"&&Touch(region,a.bounds)).ToList();
            var report=new ParkReport{sourceScene=source.path,fingerprint=fingerprint,intersecting=parks.Count};
            foreach(var park in parks)
            {
                var rec=new ParkRecord{kind=park.kind.ToString(),district=park.district,reservationBounds=park.bounds,
                    bounds=park.bounds,reservationArea=park.bounds.width*park.bounds.height,clipped=!Inside(region,park.bounds)};
                report.records.Add(rec);
                bool fit=TryClipPark(park.bounds,region,out Rect portion);
                rec.bounds=portion;
                if(!fit)rec.reason="District intersection smaller than 12m in at least one dimension";
                else if(!park.accessible)rec.reason="Plan access screen did not pass";
                else if(park.kind!=ProceduralWorldPlanner.AreaKind.Park&&park.kind!=ProceduralWorldPlanner.AreaKind.Plaza)rec.reason="Not a park or plaza";
                else if(plan.protectedAreas.Any(r=>Touch(r,park.bounds))||plan.lots.Any(l=>Touch(l.bounds,park.bounds)))rec.reason="Protected area or lot overlap";
                else
                {
                    if(rec.clipped)report.clippedEligible++;else report.contained++;
                }
            }
            if(report.contained+report.clippedEligible==0)
            {
                Debug.LogWarning("[ProceduralWorld] V8.1a PLANNED PARKS NONE: "+source.path+"; intersecting "+report.intersecting+
                    ", eligible contained/clipped 0/0; "+string.Join(" | ",report.records.Select(r=>r.kind+" original "+r.reservationBounds+
                    ", district portion "+r.bounds+": "+r.reason))+
                    ". No scene or plan changes.");
                return;
            }
            if(!EditorUtility.DisplayDialog("Build planned park interiors?",
                report.contained+" contained and "+report.clippedEligible+" clipped eligible reservations. "+
                "Only portions inside the verified district will be built. A clipped portion is not a complete park. "+
                "Try a bounded interior inset (0, 2, 4, 6m for clipped portions only) if actual footprints conflict. "+
                "Create a separate scene copy with internal surfaces and paths. No external access or boundary connection claimed; "+
                "existing roads, buildings, decoration and source assets remain unchanged.","Build separate park copy","Cancel"))return;
            string hash=HashFile(source.path);
            string suffix=DateTime.UtcNow.ToString("yyyyMMdd_HHmmss")+"_"+Guid.NewGuid().ToString("N").Substring(0,8);
            string dest=dir+"/ParkPilot_"+suffix+".unity",json=dir+"/ParkReport_"+suffix+".json",assets=dir+"/ParkAssets_"+suffix;
            report.scene=dest;
            Scene copy=default;bool owned=false,assetOwned=false,saved=false;
            try
            {
                if(source.isDirty||SceneManager.sceneCount!=1||SceneManager.GetActiveScene()!=source)
                    throw new InvalidOperationException("Source changed during confirmation.");
                if(!AssetDatabase.CopyAsset(source.path,dest))throw new InvalidOperationException("Scene copy failed.");
                owned=true;copy=EditorSceneManager.OpenScene(dest,OpenSceneMode.Additive);
                if(copy==source||!copy.IsValid()||!copy.isLoaded||SceneManager.sceneCount!=2)
                    throw new InvalidOperationException("Invalid park scene copy.");
                if(SceneManager.GetActiveScene()!=copy)SceneManager.SetActiveScene(copy);
                if(SceneManager.GetActiveScene()!=copy||source.isDirty)throw new InvalidOperationException("Park scene activation failed.");
                var root=copy.GetRootGameObjects().Single(o=>o.name=="PW Physical Pilot - Neighborhood and Buildings");
                var roads=root.transform.Find("Roads and junction visuals");
                var access=root.transform.Find("Pedestrian approaches - verified local mesh");
                var buildings=root.transform.Find("Buildings - verified pilot lots");
                var props=root.transform.Find("V8.0 Roadside decoration - verified footprints");
                if(roads==null||access==null||buildings==null||props==null||props.childCount!=decorated.placed||
                    buildings.childCount!=Count(evidence,@"Buildings placed / eligible plan lots (\d+)/")||access.childCount!=buildings.childCount||
                    roads.GetComponentsInChildren<TrafficSystem.Spline.SplineRoad>(false).Length!=Count(evidence,@"; roads (\d+) \("))
                    throw new InvalidOperationException("Source scene counts differ from reports.");
                var terrain=root.GetComponentsInChildren<TerrainCollider>(false).Single();
                var watched=root.GetComponentsInChildren<MeshFilter>(false).Select(f=>(Object)f.sharedMesh)
                    .Concat(new Object[]{terrain.terrainData}).Where(a=>a!=null).Distinct().ToDictionary(a=>a,a=>EditorUtility.IsDirty(a));
                if(watched.Keys.Any(a=>!AssetDatabase.Contains(a))||watched.Values.Any(x=>x))
                    throw new InvalidOperationException("Existing geometry must be persisted and clean.");
                Physics.SyncTransforms();
                var paved=PavedTriangles(roads,access);
                var occupied=buildings.GetComponentsInChildren<Collider>(false).Concat(props.GetComponentsInChildren<Collider>(false))
                    .Where(c=>c.enabled).Select(c=>Footprint(c.bounds,.25f)).ToList();
                if(string.IsNullOrEmpty(AssetDatabase.CreateFolder(dir,Path.GetFileName(assets))))
                    throw new InvalidOperationException("Could not create park asset folder.");
                assetOwned=true;
                var shader=Shader.Find("Universal Render Pipeline/Lit")??Shader.Find("Standard");
                if(shader==null)throw new InvalidOperationException("Park material shader unavailable.");
                Material Mat(string name,Color color)
                {
                    var m=new Material(shader){name=name,color=color};
                    if(m.HasProperty("_BaseColor"))m.SetColor("_BaseColor",color);
                    AssetDatabase.CreateAsset(m,assets+"/"+name+".mat");return m;
                }
                var green=Mat("ParkGreen",new Color(.29f,.49f,.21f));
                var stone=Mat("PlazaStone",new Color(.58f,.56f,.49f));
                var pathMat=Mat("ParkPath",new Color(.70f,.65f,.52f));
                var parent=new GameObject("V8.1 Planned park interiors");
                parent.transform.SetParent(root.transform,false);
                void Surface(Transform group,string name,Rect rect,float y,Material mat,int index,bool physical)
                {
                    var obj=new GameObject(name);obj.transform.SetParent(group,false);
                    obj.transform.position=XYZ(rect.center,y);
                    float x=rect.width*.5f,z=rect.height*.5f;
                    var mesh=new Mesh{name=name,vertices=new[]{new Vector3(-x,0,-z),new Vector3(-x,0,z),new Vector3(x,0,z),new Vector3(x,0,-z)},
                        triangles=new[]{0,1,2,0,2,3},uv=new[]{Vector2.zero,Vector2.up,Vector2.one,Vector2.right}};
                    mesh.RecalculateNormals();mesh.RecalculateBounds();
                    AssetDatabase.CreateAsset(mesh,assets+"/"+index.ToString("D3")+"_"+name+".asset");
                    obj.AddComponent<MeshFilter>().sharedMesh=mesh;obj.AddComponent<MeshRenderer>().sharedMaterial=mat;
                    if(!AssetDatabase.Contains(mesh))throw new InvalidOperationException("Park mesh persistence failed.");
                    AssetDatabase.SaveAssetIfDirty(mesh);
                    // Paths are a visual finish over the single physical
                    // park surface; avoid nearly coincident colliders.
                    if(physical)
                    {
                        var collider=obj.AddComponent<MeshCollider>();collider.sharedMesh=mesh;
                        Physics.SyncTransforms();
                        foreach(var q in new[]{rect.center,new Vector2(rect.xMin+.1f,rect.yMin+.1f),
                            new Vector2(rect.xMax-.1f,rect.yMin+.1f),new Vector2(rect.xMin+.1f,rect.yMax-.1f),
                            new Vector2(rect.xMax-.1f,rect.yMax-.1f)})
                            if(!GroundLike(collider,q,y,out float hit)||Mathf.Abs(hit-y)>.005f)
                                throw new InvalidOperationException("Park surface collider validation failed.");
                    }
                }
                var models=Models().Where(m=>m.kind=="tree"||m.kind=="bench").ToList();
                for(int i=0;i<report.records.Count;i++)
                {
                    var rec=report.records[i];if(rec.reason!=null)continue;
                    if(EditorUtility.DisplayCancelableProgressBar("V8.1 planned parks","Reservation "+(i+1)+"/"+report.records.Count,i/(float)report.records.Count))
                        throw new OperationCanceledException();
                    Rect r=rec.bounds;bool clear=false;
                    foreach(float inset in rec.clipped?new[]{0f,2f,4f,6f}:new[]{0f})
                    {
                        Rect trial=new Rect(rec.bounds.xMin+inset,rec.bounds.yMin+inset,
                            rec.bounds.width-2f*inset,rec.bounds.height-2f*inset);
                        if(trial.width<12f||trial.height<12f||!Inside(region,trial)||!Inside(rec.reservationBounds,trial))continue;
                        if(occupied.Any(b=>Touch(b,trial))||paved.Any(tr=>Touch(tr.box,trial)&&
                            ProceduralWorldGeneratorWindow.PilotTriangleOverlapsRect(tr.a,tr.b,tr.c,trial)))continue;
                        r=trial;rec.physicalInset=inset;clear=true;break;
                    }
                    if(!clear){rec.reason="Actual road/access/building/decoration footprint overlap after bounded inset search";continue;}
                    rec.bounds=r;
                    float lo=float.PositiveInfinity,hi=float.NegativeInfinity;bool ok=true;
                    int nx=Mathf.CeilToInt(r.width),nz=Mathf.CeilToInt(r.height);
                    if((long)(nx+1)*(nz+1)>250000){rec.reason="Native park sampling budget";continue;}
                    for(int z=0;z<=nz;z++)for(int x=0;x<=nx;x++)
                    {
                        var q=new Vector2(Mathf.Lerp(r.xMin,r.xMax,x/(float)nx),Mathf.Lerp(r.yMin,r.yMax,z/(float)nz));
                        rec.groundProbes++;
                        if(!Ground(terrain,q,parks[i].corners[0].y,out float y)){ok=false;continue;}
                        lo=Mathf.Min(lo,y);hi=Mathf.Max(hi,y);
                    }
                    if(!ok||hi-lo>.02f){rec.reason="Terrain not flat enough for zero-grading park surface";continue;}
                    var group=new GameObject(rec.kind+" "+i+(rec.clipped?" - partial district reservation":""));group.transform.SetParent(parent.transform,false);
                    Surface(group.transform,"Ground",r,hi+.02f,rec.kind=="Park"?green:stone,i,true);
                    // Non-overlapping cross-shaped visual interior paths.
                    // No external street/curb connection or entrance claim.
                    var c=r.center;
                    var paths=new[]{new Rect(r.xMin+1f,c.y-1f,r.width-2f,2f),
                        new Rect(c.x-1f,c.y+1f,2f,r.yMax-c.y-2f),new Rect(c.x-1f,r.yMin+1f,2f,c.y-r.yMin-2f)};
                    string[] names={"PathEastWest","PathNorth","PathSouth"};
                    for(int k=0;k<paths.Length;k++)Surface(group.transform,names[k],paths[k],hi+.03f,pathMat,i,false);
                    var used=new List<Rect>(paths);
                    int slot=0;
                    for(float z=r.yMin+4f;z<=r.yMax-4f;z+=12f)
                    for(float x=r.xMin+4f;x<=r.xMax-4f;x+=12f)
                    {
                        string kind=rec.kind=="Park"&&slot++%3!=2?"tree":"bench";
                        Vector2 pos=new Vector2(x,z);
                        foreach(var m in models.Where(m=>m.kind==kind))
                        {
                            Vector3 scale=m.asset.transform.localScale;
                            Vector3 half=Vector3.Scale(m.bounds.extents,scale);
                            Vector2 ext=new Vector2(half.x+.5f,half.z+.5f);
                            Rect box=Box(pos-ext,pos+ext);
                            if(!Inside(new Rect(r.xMin+.5f,r.yMin+.5f,r.width-1f,r.height-1f),box)||
                                used.Any(b=>Touch(b,box)))continue;
                            var instance=PrefabUtility.InstantiatePrefab(m.asset,group.transform) as GameObject;
                            if(instance==null||instance.scene!=copy)throw new InvalidOperationException("Park prop ownership failed.");
                            Vector3 offset=Vector3.Scale(m.bounds.center,scale);offset.y=m.bounds.min.y*scale.y;
                            instance.transform.SetPositionAndRotation(XYZ(pos,hi+.03f)-offset,Quaternion.identity);
                            instance.transform.localScale=scale;
                            foreach(var col in instance.GetComponentsInChildren<Collider>(true))col.enabled=false;
                            var collider=instance.AddComponent<BoxCollider>();collider.center=m.bounds.center;collider.size=m.bounds.size;
                            Physics.SyncTransforms();
                            if(!Inside(box,Footprint(collider.bounds))||!instance.GetComponentsInChildren<MeshRenderer>(false).Any(v=>v.enabled))
                                throw new InvalidOperationException("Park prop footprint validation failed.");
                            used.Add(box);
                            if(kind=="tree"){rec.trees++;report.trees++;}else{rec.benches++;report.benches++;}
                            break;
                        }
                    }
                    rec.built=true;rec.builtArea=r.width*r.height;rec.builtFraction=rec.builtArea/rec.reservationArea;
                    rec.reason=rec.clipped?"Partial reservation only; continuation and external access not built":"Interior surfaces only; external access not built";
                    report.built++;if(rec.clipped)report.clippedBuilt++;report.builtArea+=rec.builtArea;occupied.Add(r);
                }
                if(report.built==0)throw new InvalidOperationException("V8.1a PLANNED PARKS BLOCKED: "+string.Join(" | ",report.records.Select(r=>r.kind+
                    " original "+r.reservationBounds+", district portion "+r.bounds+": "+r.reason)));
                if(source.isDirty||HashFile(source.path)!=hash||watched.Any(a=>a.Key==null||EditorUtility.IsDirty(a.Key)!=a.Value))
                    throw new InvalidOperationException("Existing source or geometry changed.");
                File.WriteAllText(json,JsonUtility.ToJson(report,true));AssetDatabase.ImportAsset(json);
                if(!EditorSceneManager.SaveScene(copy,dest))throw new InvalidOperationException("Could not save park scene.");
                saved=true;
            }
            finally
            {
                bool clean=true;
                if(source.IsValid()&&source.isLoaded&&SceneManager.GetActiveScene()!=source)SceneManager.SetActiveScene(source);
                if(copy.IsValid()&&copy.isLoaded&&!EditorSceneManager.CloseScene(copy,true))clean=false;
                if(!saved)
                {
                    if(owned&&!AssetDatabase.DeleteAsset(dest))clean=false;
                    if(assetOwned&&!AssetDatabase.DeleteAsset(assets))clean=false;
                    if(File.Exists(json)&&!AssetDatabase.DeleteAsset(json))clean=false;
                }
                if(!clean||!source.IsValid()||source.isDirty||SceneManager.GetActiveScene()!=source||SceneManager.sceneCount!=1||HashFile(source.path)!=hash)
                    throw new InvalidOperationException("Park copy cleanup/source verification failed.");
            }
            Debug.Log("[ProceduralWorld] V8.1a PLANNED PARK INTERIORS PASS: "+dest+"; intersecting "+report.intersecting+
                ", eligible contained/clipped "+report.contained+"/"+report.clippedEligible+", built "+report.built+
                ", partial parks "+report.clippedBuilt+", built area "+report.builtArea.ToString("F1")+" m2, trees "+report.trees+", benches "+report.benches+
                "; "+string.Join(" | ",report.records.Select(r=>r.kind+" original "+r.reservationBounds+", portion "+r.bounds+
                    ", built "+r.built+", area "+r.builtArea.ToString("F1")+" m2, reservation fraction "+(r.builtFraction*100f).ToString("F1")+
                    "%, physical inset "+r.physicalInset.ToString("F1")+" m: "+r.reason))+"; "+json+
                "; existing roads/buildings/props retained. Partial parks are not complete reservations; no external pedestrian access, boundary connection or driving certification. Full Generate locked.");
            Selection.activeObject=AssetDatabase.LoadAssetAtPath<SceneAsset>(dest);
            if(Selection.activeObject!=null)EditorGUIUtility.PingObject(Selection.activeObject);
        }
        private static bool GroundLike(Collider c,Vector2 p,float y,out float height)
        {
            height=0f;if(!c.Raycast(new Ray(XYZ(p,y+5f),Vector3.down),out RaycastHit hit,10f))return false;
            height=hit.point.y;return true;
        }
    }
}

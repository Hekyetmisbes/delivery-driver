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
    // Decorate a separate saved pilot scene copy. Never edit the plan,
    // source scene, road meshes, terrain data or third-party prefab assets.
    internal static partial class ProceduralWorldPilotDecoration
    {
        private const string Menu="Tools/Delivery Driver/City/Decorate Saved Wide Pilot";
        private const string Catalogue="Assets/ThirdParty/LowPolyCity/Prefab/";
        private const float Paved=6.45f,Frontage=12.45f;
        private sealed class Model
        {
            public string kind,path;public GameObject asset;public Bounds bounds;
        }
        private struct Triangle
        {
            public Vector2 a,b,c;public Rect box;
        }
        private struct RoadSegment
        {
            public Vector2 a,b;
        }
        [Serializable] private sealed class Record
        {
            public string kind,prefab,road;public Vector3 position;public float groundRelief;
        }
        [Serializable] private sealed class Report
        {
            public string sourceScene,decoratedScene;
            public int candidates,placed,trees,bushes,benches,lamps,groundSamples,skipped;
            public List<Record> records=new List<Record>();
            public List<string> reasons=new List<string>();
        }
        private static Vector2 XZ(Vector3 p)=>new Vector2(p.x,p.z);
        private static Vector3 XYZ(Vector2 p,float y)=>new Vector3(p.x,y,p.y);
        private static Rect Box(Vector2 a,Vector2 b)=>Rect.MinMaxRect(Mathf.Min(a.x,b.x),Mathf.Min(a.y,b.y),Mathf.Max(a.x,b.x),Mathf.Max(a.y,b.y));
        private static Rect Footprint(Bounds b,float pad=0f)=>Rect.MinMaxRect(b.min.x-pad,b.min.z-pad,b.max.x+pad,b.max.z+pad);
        private static bool Inside(Rect a,Rect b)=>b.xMin>=a.xMin&&b.xMax<=a.xMax&&b.yMin>=a.yMin&&b.yMax<=a.yMax;
        private static bool Touch(Rect a,Rect b)=>a.xMin<=b.xMax&&a.xMax>=b.xMin&&a.yMin<=b.yMax&&a.yMax>=b.yMin;
        private static float Distance(Vector2 p,RoadSegment s)
        {
            Vector2 d=s.b-s.a;
            return Vector2.Distance(p,s.a+d*Mathf.Clamp01(Vector2.Dot(p-s.a,d)/Mathf.Max(.000001f,d.sqrMagnitude)));
        }
        private static string HashFile(string path)
        {
            using(var stream=File.OpenRead(path))
            using(var sha=SHA256.Create())return Convert.ToBase64String(sha.ComputeHash(stream));
        }
        [MenuItem(Menu,false,6)]
        private static void Run()
        {
            try{Build();}
            catch(OperationCanceledException){Debug.Log("[ProceduralWorld] V8.0 decoration cancelled.");}
            catch(Exception ex){Debug.LogException(ex);}
            finally{EditorUtility.ClearProgressBar();}
        }
        [MenuItem(Menu,true)]
        private static bool CanRun()=>!EditorApplication.isPlayingOrWillChangePlaymode&&!EditorApplication.isCompiling;

        private static List<Model> Models()
        {
            var list=new List<Model>();
            foreach(var entry in new[]{
                ("tree","Natures/Natures_Cube Tree.prefab"),("tree","Natures/Natures_Fir Tree.prefab"),
                ("tree","Natures/Natures_Big Tree.prefab"),("bush","Natures/Natures_Bush_01.prefab"),
                ("bush","Natures/Natures_Bush_02.prefab"),("bench","Props/Props_Bench_1.prefab"),
                ("bench","Props/Props_Bench_2.prefab"),("lamp","Props/Props_Street Light.prefab")})
            {
                string path=Catalogue+entry.Item2;
                var asset=AssetDatabase.LoadAssetAtPath<GameObject>(path);
                if(asset==null||!asset.activeSelf||asset.GetComponentsInChildren<MonoBehaviour>(true).Length!=0||
                    asset.GetComponentsInChildren<Rigidbody>(true).Length!=0||
                    asset.GetComponentsInChildren<Animator>(true).Length!=0||
                    asset.GetComponentsInChildren<LODGroup>(true).Length!=0||
                    !asset.GetComponentsInChildren<MeshRenderer>(true).Any(r=>r.enabled)||
                    !RoadsideBuildingPlacementTool.TryCalculatePreciseLocalBounds(asset.transform,out Bounds b))continue;
                Vector3 scale=asset.transform.localScale;
                if(scale.x<=0f||scale.y<=0f||scale.z<=0f||b.size.y*scale.y<.1f||
                    b.size.x*scale.x<.05f||b.size.z*scale.z<.05f)continue;
                list.Add(new Model{kind=entry.Item1,path=path,asset=asset,bounds=b});
            }
            if(list.Count==0)throw new InvalidOperationException("No safe measured decoration catalogue assets.");
            return list;
        }
        private static Rect ReadRegion(string text)
        {
            var m=Regex.Match(text,@"tile \[\d+,\d+\] \(x:(-?[0-9.]+), y:(-?[0-9.]+), width:([0-9.]+), height:([0-9.]+)\)");
            if(!m.Success)throw new InvalidOperationException("Could not read verified district bounds.");
            float Read(int i)=>float.Parse(m.Groups[i].Value,CultureInfo.InvariantCulture);
            float x=Read(1),z=Read(2),w=Read(3),h=Read(4);
            if((w!=500f&&w!=375f)||h!=w)throw new InvalidOperationException("Expected verified wide district.");
            // Report is rounded to 0.1m; leave a full metre inside it.
            return new Rect(x+1f,z+1f,w-2f,h-2f);
        }
        private static int Count(string text,string pattern)
        {
            var m=Regex.Match(text,pattern);
            if(!m.Success)throw new InvalidOperationException("Missing source pilot evidence: "+pattern);
            return int.Parse(m.Groups[1].Value,CultureInfo.InvariantCulture);
        }
        private static bool Ground(TerrainCollider terrain,Vector2 p,float y,out float height)
        {
            height=0f;
            if(!terrain.Raycast(new Ray(XYZ(p,y+10f),Vector3.down),out RaycastHit hit,20f))return false;
            height=hit.point.y;return true;
        }
        private static List<Triangle> PavedTriangles(params Transform[] roots)
        {
            var list=new List<Triangle>();
            foreach(var root in roots)
            foreach(var f in root.GetComponentsInChildren<MeshFilter>(false))
            {
                if(f.sharedMesh==null)continue;
                var v=f.sharedMesh.vertices.Select(x=>XZ(f.transform.TransformPoint(x))).ToArray();
                var t=f.sharedMesh.triangles;
                for(int i=0;i<t.Length;i+=3)
                {
                    Vector2 a=v[t[i]],b=v[t[i+1]],c=v[t[i+2]];
                    list.Add(new Triangle{a=a,b=b,c=c,box=Rect.MinMaxRect(Mathf.Min(a.x,Mathf.Min(b.x,c.x)),
                        Mathf.Min(a.y,Mathf.Min(b.y,c.y)),Mathf.Max(a.x,Mathf.Max(b.x,c.x)),Mathf.Max(a.y,Mathf.Max(b.y,c.y)))});
                }
            }
            if(list.Count==0)throw new InvalidOperationException("Missing physical paved/access meshes.");
            return list;
        }
        private static void Build()
        {
            Scene source=SceneManager.GetActiveScene();
            if(!CanRun()||PilotManualDriveWindow.HasLiveSession||PrefabStageUtility.GetCurrentPrefabStage()!=null||
                SceneManager.sceneCount!=1||source.isDirty||source.name!="PhysicalPilot"||
                !source.path.StartsWith("Assets/ProceduralPilotTests/Istanbul_Buildings_Wide_",StringComparison.Ordinal))
                throw new InvalidOperationException("Open only the saved, unchanged wide PhysicalPilot scene in Edit Mode; end manual driving.");
            string dir=Path.GetDirectoryName(source.path).Replace('\\','/');
            string reportPath=dir+"/PilotReport.txt";
            if(!File.Exists(reportPath)||!File.Exists(dir+"/BuildingReport.json"))
                throw new InvalidOperationException("Original saved building pilot reports required.");
            string evidence=File.ReadAllText(reportPath);
            if(!evidence.StartsWith("V7.4 PHYSICAL BUILDING PILOT PASS: "+source.path+";",StringComparison.Ordinal)||
                !evidence.Contains("V7.9 wide district")||!evidence.Contains("terrain original clone, zero grading"))
                throw new InvalidOperationException("Matching wide building PASS required.");
            Rect region=ReadRegion(evidence);
            int expectedRoads=Count(evidence,@"; roads (\d+) \("),expectedBuildings=Count(evidence,@"Buildings placed / eligible plan lots (\d+)/");
            var models=Models();
            if(!EditorUtility.DisplayDialog("Decorate a separate wide pilot copy?",
                "Place measured roadside trees, bushes, benches and lamps where existing asphalt, sidewalks, approaches and buildings stay clear. "+
                "The original scene and geometry assets remain unchanged; the new scene references the same verified meshes and terrain. "+
                "No park generation or gameplay. Continue?","Create decorated copy","Cancel"))return;
            string hash=HashFile(source.path);
            string suffix=DateTime.UtcNow.ToString("yyyyMMdd_HHmmss")+"_"+Guid.NewGuid().ToString("N").Substring(0,8);
            string destination=dir+"/DecoratedPilot_"+suffix+".unity",json=dir+"/DecorationReport_"+suffix+".json";
            var report=new Report{sourceScene=source.path,decoratedScene=destination};
            Scene copy=default;bool owned=false,saved=false;
            try
            {
                if(source.isDirty||SceneManager.GetActiveScene()!=source||SceneManager.sceneCount!=1)
                    throw new InvalidOperationException("Source changed during confirmation.");
                if(!AssetDatabase.CopyAsset(source.path,destination))
                    throw new InvalidOperationException("Could not copy saved pilot scene.");
                owned=true;
                copy=EditorSceneManager.OpenScene(destination,OpenSceneMode.Additive);
                if(!copy.IsValid()||!copy.isLoaded||copy==source||SceneManager.sceneCount!=2||source.isDirty)
                    throw new InvalidOperationException("Could not open independent decoration scene.");
                if(SceneManager.GetActiveScene()!=copy)SceneManager.SetActiveScene(copy);
                if(SceneManager.GetActiveScene()!=copy)throw new InvalidOperationException("Could not activate decoration scene.");
                var root=copy.GetRootGameObjects().Single(o=>o.name=="PW Physical Pilot - Neighborhood and Buildings");
                var roadsRoot=root.transform.Find("Roads and junction visuals");
                var buildings=root.transform.Find("Buildings - verified pilot lots");
                var access=root.transform.Find("Pedestrian approaches - verified local mesh");
                if(roadsRoot==null||buildings==null||access==null||buildings.childCount!=expectedBuildings||access.childCount!=expectedBuildings)
                    throw new InvalidOperationException("Saved building/approach scope differs from PASS.");
                var roads=roadsRoot.GetComponentsInChildren<SplineRoad>(false).OrderBy(r=>r.name,StringComparer.Ordinal).ToArray();
                var terrain=root.GetComponentsInChildren<TerrainCollider>(false).Single();
                if(roads.Length!=expectedRoads||roads.Any(r=>!r.IsUsable))throw new InvalidOperationException("Road scope differs from PASS.");
                var existing=root.GetComponentsInChildren<Collider>(false).Where(c=>c.enabled).ToArray();
                var originalMesh=existing.OfType<MeshCollider>().Select(c=>c.sharedMesh).ToArray();
                var terrainData=terrain.terrainData;
                if(terrainData==null||originalMesh.Any(m=>m==null||!AssetDatabase.Contains(m))||!AssetDatabase.Contains(terrainData))
                    throw new InvalidOperationException("Expected persisted geometry and terrain assets.");
                var watched=originalMesh.Cast<Object>().Concat(new Object[]{terrainData}).Distinct()
                    .ToDictionary(a=>a,a=>EditorUtility.IsDirty(a));
                if(watched.Values.Any(d=>d))throw new InvalidOperationException("Original geometry assets must be clean.");
                Physics.SyncTransforms();
                var paved=PavedTriangles(roadsRoot,access);
                var occupied=buildings.GetComponentsInChildren<BoxCollider>(false).Where(c=>c.enabled).Select(c=>Footprint(c.bounds,.35f)).ToList();
                if(occupied.Count!=expectedBuildings)throw new InvalidOperationException("Building collider scope differs from PASS.");
                var segments=new List<RoadSegment>();
                foreach(var road in roads)
                for(int i=0;i<road.ControlPointCount-1;i+=3)
                {
                    Vector3 a=road.GetControlPoint(i),b=road.GetControlPoint(i+3);
                    if(Vector3.Distance(road.GetControlPoint(i+1),Vector3.Lerp(a,b,1f/3f))>.001f||
                        Vector3.Distance(road.GetControlPoint(i+2),Vector3.Lerp(a,b,2f/3f))>.001f)
                        throw new InvalidOperationException("Nonlinear road unsupported by decoration strip.");
                    segments.Add(new RoadSegment{a=XZ(a),b=XZ(b)});
                }
                var decor=new GameObject("V8.0 Roadside decoration - verified footprints");
                if(decor.scene!=copy){Object.DestroyImmediate(decor);throw new InvalidOperationException("Decoration root in wrong scene.");}
                decor.transform.SetParent(root.transform,false);
                Physics.SyncTransforms();
                string[] sequence={"tree","lamp","bush","bench"};
                int slot=0;
                foreach(var road in roads)
                {
                    float length=road.GetTotalLength();
                    for(float d=25f;d<=length-25f;d+=20f)
                    {
                        float t=road.DistanceToT(d);Vector3 center=road.GetPoint(t),tan=road.GetTangent(t);
                        Vector2 forward=XZ(tan).normalized;
                        if(forward.sqrMagnitude<.99f)continue;
                        Vector2 right=new Vector2(-forward.y,forward.x);
                        foreach(int side in new[]{-1,1})
                        {
                            report.candidates++;
                            if(report.candidates%16==0&&EditorUtility.DisplayCancelableProgressBar("V8.0 roadside decoration",
                                "Candidates "+report.candidates+", placed "+report.placed,Array.IndexOf(roads,road)/(float)roads.Length))
                                throw new OperationCanceledException();
                            string kind=sequence[slot++%sequence.Length];
                            bool placed=false;
                            // Require an actual sidewalk at the expected
                            // 8.5m road / 2.2m sidewalk outer edge. This
                            // version is explicitly for the proven profile.
                            var sidewalk=road.transform.Find("Sidewalks")?.GetComponent<MeshCollider>();
                            if(sidewalk==null||!sidewalk.enabled||
                                !sidewalk.Raycast(new Ray(XYZ(XZ(center)+right*(side*(Paved-.10f)),center.y+5f),Vector3.down),out _,10f)||
                                sidewalk.Raycast(new Ray(XYZ(XZ(center)+right*(side*(Paved+.35f)),center.y+5f),Vector3.down),out _,10f))
                            {
                                report.skipped++;report.reasons.Add(road.name+" at "+d.ToString("F1")+"m side "+side+": expected sidewalk profile not verified");
                                continue;
                            }
                            foreach(var model in models.Where(m=>m.kind==kind))
                            {
                                Vector3 scale=model.asset.transform.localScale;
                                Vector2 pos=XZ(center)+right*(side*9.45f);
                                Quaternion rot=Quaternion.LookRotation(XYZ(-right*side,0f),Vector3.up);
                                Vector3 half=Vector3.Scale(model.bounds.extents,scale);
                                Vector3 dx=rot*new Vector3(half.x,0,0),dz=rot*new Vector3(0,0,half.z);
                                Vector2 extent=new Vector2(Mathf.Abs(dx.x)+Mathf.Abs(dz.x),Mathf.Abs(dx.z)+Mathf.Abs(dz.z));
                                var footprint=Box(pos-extent-Vector2.one*.25f,pos+extent+Vector2.one*.25f);
                                // Entire conservative footprint must stay in the
                                // roadside strip before the planned lot frontage.
                                float radial=extent.magnitude+.25f;
                                if(9.45f-radial<Paved+.25f||9.45f+radial>Frontage-.25f||
                                    !Inside(region,footprint)||occupied.Any(b=>Touch(b,footprint)))continue;
                                if(segments.Any(seg=>Distance(pos,seg)<Paved+radial+.25f))continue;
                                if(paved.Any(tr=>Touch(tr.box,footprint)&&ProceduralWorldGeneratorWindow.PilotTriangleOverlapsRect(tr.a,tr.b,tr.c,footprint)))continue;
                                float lo=float.PositiveInfinity,hi=float.NegativeInfinity;bool groundOk=true;
                                int nx=Mathf.Max(1,Mathf.CeilToInt(footprint.width)),nz=Mathf.Max(1,Mathf.CeilToInt(footprint.height));
                                for(int z=0;z<=nz;z++)for(int x=0;x<=nx;x++)
                                {
                                    Vector2 q=new Vector2(Mathf.Lerp(footprint.xMin,footprint.xMax,x/(float)nx),
                                        Mathf.Lerp(footprint.yMin,footprint.yMax,z/(float)nz));
                                    report.groundSamples++;
                                    if(!Ground(terrain,q,center.y,out float y)){groundOk=false;continue;}
                                    lo=Mathf.Min(lo,y);hi=Mathf.Max(hi,y);
                                }
                                if(!groundOk||hi-lo>.10f)continue;
                                var instance=PrefabUtility.InstantiatePrefab(model.asset,decor.transform) as GameObject;
                                if(instance==null||instance.scene!=copy)throw new InvalidOperationException("Decoration instance ownership failed.");
                                Vector3 localCenter=Vector3.Scale(model.bounds.center,scale);localCenter.y=model.bounds.min.y*scale.y;
                                instance.transform.SetPositionAndRotation(XYZ(pos,hi+.01f)-rot*localCenter,rot);
                                instance.transform.localScale=scale;
                                foreach(var c in instance.GetComponentsInChildren<Collider>(true))c.enabled=false;
                                var box=instance.AddComponent<BoxCollider>();box.center=model.bounds.center;box.size=model.bounds.size;
                                Physics.SyncTransforms();
                                if(!box.enabled||!Inside(footprint,Footprint(box.bounds))||
                                    !instance.GetComponentsInChildren<MeshRenderer>(false).Any(x=>x.enabled))
                                    throw new InvalidOperationException("Placed decoration bounds/visibility validation failed.");
                                occupied.Add(footprint);report.placed++;placed=true;
                                if(kind=="tree")report.trees++;else if(kind=="bush")report.bushes++;
                                else if(kind=="bench")report.benches++;else report.lamps++;
                                report.records.Add(new Record{kind=kind,prefab=model.path,road=road.name,position=instance.transform.position,groundRelief=hi-lo});
                                break;
                            }
                            if(!placed){report.skipped++;report.reasons.Add(road.name+" at "+d.ToString("F1")+"m side "+side+": no safe "+kind+" footprint");}
                        }
                    }
                }
                if(report.placed==0||report.records.Count!=report.placed||decor.transform.childCount!=report.placed||
                    report.candidates!=report.placed+report.skipped)
                    throw new InvalidOperationException("No safe decoration placements or count mismatch.");
                if(source.isDirty||HashFile(source.path)!=hash||terrain.terrainData!=terrainData||
                    !existing.OfType<MeshCollider>().Select(c=>c.sharedMesh).SequenceEqual(originalMesh)||
                    existing.Any(c=>c==null||!c.enabled)||watched.Any(a=>a.Key==null||EditorUtility.IsDirty(a.Key)!=a.Value)||
                    SceneManager.GetActiveScene()!=copy)
                    throw new InvalidOperationException("Original source or existing geometry changed; abort decoration.");
                File.WriteAllText(json,JsonUtility.ToJson(report,true));AssetDatabase.ImportAsset(json);
                if(!EditorSceneManager.SaveScene(copy,destination))throw new InvalidOperationException("Could not save decorated pilot copy.");
                saved=true;
            }
            finally
            {
                bool cleaned=true;
                if(source.IsValid()&&source.isLoaded&&SceneManager.GetActiveScene()!=source)SceneManager.SetActiveScene(source);
                if(copy.IsValid()&&copy.isLoaded&&!EditorSceneManager.CloseScene(copy,true))cleaned=false;
                if(!saved)
                {
                    if(owned&&!AssetDatabase.DeleteAsset(destination))cleaned=false;
                    if(File.Exists(json)&&!AssetDatabase.DeleteAsset(json))cleaned=false;
                }
                if(!cleaned||!source.IsValid()||source.isDirty||SceneManager.GetActiveScene()!=source||
                    SceneManager.sceneCount!=1||HashFile(source.path)!=hash)
                    throw new InvalidOperationException("Decoration cleanup/source verification failed; do not save unexpected changes.");
            }
            Debug.Log("[ProceduralWorld] V8.0 ROADSIDE DECORATION PASS: "+destination+
                "; source "+source.path+"; placements "+report.placed+"/"+report.candidates+", skipped "+report.skipped+
                ", trees "+report.trees+", bushes "+report.bushes+", benches "+report.benches+", lamps "+report.lamps+
                ", ground probes "+report.groundSamples+"; "+expectedRoads+" roads and "+expectedBuildings+
                " buildings retained; source scene unchanged; shared original geometry read-only. "+json+
                "; roadside footprints only, not parks, actual entrances, traffic or driving certification. Full Generate locked.");
            Selection.activeObject=AssetDatabase.LoadAssetAtPath<SceneAsset>(destination);
            if(Selection.activeObject!=null)EditorGUIUtility.PingObject(Selection.activeObject);
        }
    }
}

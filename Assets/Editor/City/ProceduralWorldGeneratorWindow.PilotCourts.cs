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
        private const string CourtBuildMenu="Tools/Delivery Driver/City/Build Residential Courts in Dense Pilot";
        [Serializable] private sealed class PhysicalCourtReport
        {
            public string sourceScene,scene,sourceSha256,fingerprint,blockPlan,blockPlanSha256,checkpoint,limitation;
            public int originalBuildings,existingInfill,originalRoadsideProps,originalParkProps,roads,courts,houses,accessMeshes,probes,distinctPrefabAssets,distinctModelFamilies,priorCourts,priorHouses,priorAccessMeshes,totalBuildings;
            public float maxGrade,maxSeam,maxFoundationRelief;
            public List<CourtHouse> builtHouses=new List<CourtHouse>();
            public List<int> builtBlocks=new List<int>();
        }

        [MenuItem(CourtBuildMenu,false,11)]
        private static void RunPhysicalCourts()
        {
            try
            {
                Scene source=SceneManager.GetActiveScene();
                if(EditorApplication.isPlayingOrWillChangePlaymode||EditorApplication.isCompiling||PilotManualDriveWindow.HasLiveSession||
                    PrefabStageUtility.GetCurrentPrefabStage()!=null||SceneManager.sceneCount!=1||source.isDirty||
                    !source.name.StartsWith("DensePilot_",StringComparison.Ordinal)||
                    !source.path.StartsWith("Assets/ProceduralPilotTests/Istanbul_Buildings_Wide_",StringComparison.Ordinal))
                    throw new InvalidOperationException("Open only the clean saved DensePilot in Edit Mode.");
                string dir=Path.GetDirectoryName(source.path);
                string path=EditorUtility.OpenFilePanel("Choose accepted BlockPlan JSON",dir,"json");
                if(string.IsNullOrEmpty(path))return;
                if(Path.GetFullPath(Path.GetDirectoryName(path))!=Path.GetFullPath(dir)||
                    !Path.GetFileName(path).StartsWith("BlockPlan_",StringComparison.Ordinal)||new FileInfo(path).Length>10L*1024*1024)
                    throw new InvalidOperationException("Choose the BlockPlan from the open DensePilot folder.");
                string relative=dir.Replace('\\','/')+"/"+Path.GetFileName(path);
                var plan=JsonUtility.FromJson<UrbanBlockReport>(File.ReadAllText(relative));
                if(plan==null||plan.proposedCourts<1||plan.proposedHouses<2)
                    throw new InvalidOperationException("No accepted residential court in BlockPlan; no scene created.");
                // Reproduce only the accepted candidates using the original
                // exact reservation, road, terrain and occupied-footprint screen.
                PlanBlockDesign(plan,relative);
            }
            catch(OperationCanceledException){Debug.Log("[ProceduralWorld] V8.4 residential court build cancelled.");}
            catch(Exception ex){Debug.LogError("[ProceduralWorld] V8.4 RESIDENTIAL COURTS BLOCKED: "+ex.Message);Debug.LogException(ex);}
            finally{EditorUtility.ClearProgressBar();}
        }

        private static PilotApproach PlanPhysicalCourtAxis(CourtProposal p,Collider sidewalk,TerrainCollider terrain,Rect region,bool expand=false)
        {
            Vector2 start=PilotXZ(p.sidewalkEntry),end=PilotXZ(p.axisEnd),direction=(end-start).normalized;
            Vector2 across=new Vector2(-direction.y,direction.x);
            float run=Vector2.Distance(start,end);
            if(p.width!=3f||p.entryTransitionLength!=3f||Mathf.Abs(run-p.length-.35f)>.01f||
                p.length<(expand?25f:30f)||p.length>60f)throw new InvalidOperationException("Unexpected accepted court dimensions.");
            // Explicit 3m transition, not a shallow ramp spread over 60m.
            int steps=Mathf.CeilToInt(run/.5f);
            var top=new Vector3[(steps+1)*3];var bottom=new Vector3[top.Length];
            var starts=new float[3];var triangles=new List<int>();float grade=0f;
            for(int c=0;c<3;c++)
                if(!PilotSurfaceRay(sidewalk,start+across*((c-1)*1.5f),p.sidewalkEntry.y,out starts[c])||
                    Mathf.Abs(starts[c]-p.sidewalkEntry.y)>.02f)
                    throw new InvalidOperationException("Court sidewalk entry missing or changed across width.");
            for(int i=0;i<=steps;i++)for(int c=0;c<3;c++)
            {
                float distance=run*i/steps;
                Vector2 q=start+direction*distance+across*((c-1)*1.5f);
                if(!ProceduralWorldPlanner.Contains(region,q)||!PilotSurfaceRay(terrain,q,p.axisEnd.y,out float ground))
                    throw new InvalidOperationException("Court axis outside region or unsupported.");
                float y=Mathf.Lerp(starts[c],p.axisEnd.y,Mathf.Clamp01(distance/p.entryTransitionLength));
                if(y<ground-.001f||y-ground>.35f)
                    throw new InvalidOperationException("Court axis terrain penetration or excessive support height.");
                int k=i*3+c;top[k]=new Vector3(q.x,y,q.y);bottom[k]=new Vector3(q.x,Mathf.Min(y-.005f,ground-.02f),q.y);
            }
            void Tri(int a,int b,int c)
            {
                if(Vector3.Cross(top[b]-top[a],top[c]-top[a]).y<0f){int swap=b;b=c;c=swap;}
                triangles.Add(a);triangles.Add(b);triangles.Add(c);
                grade=Mathf.Max(grade,PilotTriangleGrade(top[a],top[b],top[c]));
            }
            for(int i=0;i<steps;i++)for(int c=0;c<2;c++)
            {int a=i*3+c,b=a+1,d=a+3,e=d+1;Tri(a,b,d);Tri(b,e,d);}
            if(grade>.15f)throw new InvalidOperationException("Physical court grade exceeds 15%.");
            for(int i=0;i<triangles.Count;i+=3)
            {
                Vector3 a=top[triangles[i]],b=top[triangles[i+1]],c=top[triangles[i+2]];
                foreach(var q in new[]{(a+b+c)/3f,(a+b)*.5f,(b+c)*.5f,(c+a)*.5f})
                    if(!PilotSurfaceRay(terrain,PilotXZ(q),q.y,out float g)||q.y<g-.001f||q.y-g>.35f)
                        throw new InvalidOperationException("Court triangle terrain screen failed.");
            }
            return new PilotApproach{top=top,bottom=bottom,triangles=triangles.ToArray(),bounds=PilotBox(top.Select(PilotXZ)),
                length=run,grade=grade,sidewalk=sidewalk};
        }

        private static int ValidatePhysicalCourtAxis(PilotApproach axis,TerrainCollider terrain,out float seam)
        {
            var c=axis.collider;
            if(c==null||!c.enabled||c.convex||c.sharedMesh==null||c.GetComponent<MeshFilter>()?.sharedMesh!=c.sharedMesh)
                throw new InvalidOperationException("Court axis collider missing.");
            int probes=0;seam=0f;
            for(int i=0;i<axis.triangles.Length;i+=3)
            {
                Vector3 a=axis.top[axis.triangles[i]],b=axis.top[axis.triangles[i+1]],d=axis.top[axis.triangles[i+2]];
                foreach(var q in new[]{(a+b+d)/3f,(a+b)*.5f,(b+d)*.5f,(d+a)*.5f})
                {
                    // Edge probes are slightly inset to avoid numerical misses on outer mesh boundaries.
                    Vector3 sample=Vector3.Lerp(q,(a+b+d)/3f,.02f);
                    if(!PilotSurfaceRay(c,PilotXZ(sample),sample.y,out float y)||Mathf.Abs(y-sample.y)>.01f||
                        !PilotSurfaceRay(terrain,PilotXZ(sample),sample.y,out float g)||g-y>.001f)
                        throw new InvalidOperationException("Court collider surface mismatch at "+sample.ToString("F3"));
                    probes++;
                }
            }
            for(int col=0;col<2;col++)
            {
                Vector3 a=(axis.top[col]+axis.top[col+1])*.5f,b=(axis.top[col+3]+axis.top[col+4])*.5f;
                Vector3 q=Vector3.Lerp(a,b,.02f);
                if(!PilotSurfaceRay(c,PilotXZ(q),q.y,out float y)||!PilotSurfaceRay(axis.sidewalk,PilotXZ(q),q.y,out float sy))
                    throw new InvalidOperationException("Court/sidewalk physical overlap missing.");
                seam=Mathf.Max(seam,Mathf.Abs(y-sy));probes++;
            }
            if(seam>.02f)throw new InvalidOperationException("Court sidewalk seam exceeds 0.02m.");
            return probes;
        }

        private static void BuildAcceptedCourts(Scene source,string dir,Rect region,UrbanBlockReport plan,string planPath,InfillReport infill,string evidence,PhysicalCourtReport prior=null,PhysicalCourtReport earlier=null)
        {
            bool expand=prior!=null,precise=earlier!=null;
            string hash=plan.sourceSha256,planHash=InfillHash(planPath),checkpointHash=InfillHash(plan.checkpoint);
            string priorReportPath=precise?dir+"/NeighborhoodReport_"+source.name.Substring("NeighborhoodPilot_".Length)+".json":expand?dir+"/CourtReport_"+source.name.Substring("CourtPilot_".Length)+".json":null;
            string priorReportHash=expand?InfillHash(priorReportPath):null;
            var protectedEvidence=precise?new[]{prior.sourceScene,prior.blockPlan,earlier.sourceScene,earlier.blockPlan,
                dir+"/CourtReport_"+Path.GetFileNameWithoutExtension(prior.sourceScene).Substring("CourtPilot_".Length)+".json",priorReportPath}
                .Distinct().ToDictionary(x=>x,x=>InfillHash(x)):new Dictionary<string,string>();
            if(!EditorUtility.DisplayDialog("Build accepted residential courts?",
                "Create a separate physical scene with "+plan.proposedCourts+" court(s) and "+plan.proposedHouses+
                " houses. Existing roads, buildings, park, terrain and source scene stay unchanged. Any failed physical check rolls back the new outputs.",
                "Build separate scene","Cancel"))return;
            if(source.isDirty||SceneManager.GetActiveScene()!=source||SceneManager.sceneCount!=1||InfillHash(source.path)!=hash)
                throw new InvalidOperationException("Source changed during confirmation.");
            string suffix=DateTime.UtcNow.ToString("yyyyMMdd_HHmmss")+"_"+Guid.NewGuid().ToString("N").Substring(0,8);
            string dest=dir+(precise?"/UrbanPilot_":expand?"/NeighborhoodPilot_":"/CourtPilot_")+suffix+".unity",folder=dir+(precise?"/UrbanAssets_":expand?"/NeighborhoodAssets_":"/CourtAssets_")+suffix,json=dir+(precise?"/UrbanReport_":expand?"/NeighborhoodReport_":"/CourtReport_")+suffix+".json";
            var report=new PhysicalCourtReport{sourceScene=source.path,scene=dest,sourceSha256=hash,fingerprint=plan.fingerprint,
                blockPlan=planPath,blockPlanSha256=planHash,checkpoint=plan.checkpoint,
                priorCourts=(prior?.courts??0)+(earlier?.courts??0),priorHouses=(prior?.houses??0)+(earlier?.houses??0),priorAccessMeshes=(prior?.accessMeshes??0)+(earlier?.accessMeshes??0),
                originalBuildings=infill.originalBuildings,existingInfill=infill.placed,originalRoadsideProps=infill.originalProps,
                originalParkProps=infill.originalParkProps,limitation="Local connected pedestrian meshes and nominal facade colliders only; no real door, navigation, traffic, delivery or driving certification."};
            Scene copy=default;bool owned=false,folderOwned=false,saved=false,jsonOwned=false;
            var axes=new List<PilotApproach>();var branches=new List<PilotApproach>();
            try
            {
                if(!AssetDatabase.CopyAsset(source.path,dest))throw new InvalidOperationException("Could not copy DensePilot.");
                owned=true;copy=EditorSceneManager.OpenScene(dest,OpenSceneMode.Additive);
                if(copy==source||!copy.IsValid()||!copy.isLoaded||SceneManager.sceneCount!=2||!SceneManager.SetActiveScene(copy))
                    throw new InvalidOperationException("Invalid court scene copy.");
                var root=copy.GetRootGameObjects().Single(o=>o.name=="PW Physical Pilot - Neighborhood and Buildings");
                var roadRoot=root.transform.Find("Roads and junction visuals");
                var old=root.transform.Find("Buildings - verified pilot lots");
                var extra=root.transform.Find("V8.2 Supplemental compact buildings");
                var oldAccess=root.transform.Find("Pedestrian approaches - verified local mesh");
                var extraAccess=root.transform.Find("V8.2 Supplemental pedestrian approaches");
                var props=root.transform.Find("V8.0 Roadside decoration - verified footprints");
                var parks=root.transform.Find("V8.1 Planned park interiors");
                if(new[]{roadRoot,old,extra,oldAccess,extraAccess,props,parks}.Any(t=>t==null)||
                    old.childCount!=report.originalBuildings||extra.childCount!=report.existingInfill||
                    oldAccess.childCount!=old.childCount||extraAccess.childCount!=extra.childCount||props.childCount!=report.originalRoadsideProps||
                    parks.GetComponentsInChildren<BoxCollider>(false).Count(c=>c.enabled)!=report.originalParkProps)
                    throw new InvalidOperationException("Copied dense pilot counts differ from evidence.");
                var roads=roadRoot.GetComponentsInChildren<SplineRoad>(false);
                report.roads=roads.Length;
                if(report.roads!=InfillCount(evidence,@"; roads (\d+) \(")||roads.Any(r=>!r.IsUsable))
                    throw new InvalidOperationException("Copied road scope differs.");
                var terrain=root.GetComponentsInChildren<TerrainCollider>(false).Single();
                var material=oldAccess.GetComponentInChildren<MeshRenderer>(false)?.sharedMaterial;
                if(material==null||!AssetDatabase.Contains(material))throw new InvalidOperationException("Missing verified approach material.");
                var watched=root.GetComponentsInChildren<MeshFilter>(false).Select(f=>(Object)f.sharedMesh)
                    .Concat(root.GetComponentsInChildren<MeshRenderer>(false).SelectMany(r=>r.sharedMaterials).Cast<Object>())
                    .Concat(new Object[]{terrain.terrainData}).Where(a=>a!=null).Distinct().ToArray();
                if(watched.Any(a=>!AssetDatabase.Contains(a)||EditorUtility.IsDirty(a)))throw new InvalidOperationException("Existing geometry/material assets must be persisted and clean.");
                if(string.IsNullOrEmpty(AssetDatabase.CreateFolder(dir,Path.GetFileName(folder))))throw new InvalidOperationException("Could not create court asset folder.");
                folderOwned=true;
                var priorRoots=expand?VerifyAllPriorCourtRoots(root.transform,prior,earlier,infill,roads.Length):Array.Empty<Transform>();
                var houses=NewRoot(copy,precise?"V8.6 Oriented urban houses":expand?"V8.5 Neighborhood residential houses":"V8.4 Residential court houses",root.transform).transform;
                var paths=NewRoot(copy,precise?"V8.6 Oriented urban pedestrian axes and branches":expand?"V8.5 Neighborhood pedestrian axes and branches":"V8.4 Physical court axes and branches",root.transform).transform;
                Physics.SyncTransforms();
                var existing=new[]{old,extra,oldAccess,extraAccess,props,parks}.Concat(priorRoots).SelectMany(t=>t.GetComponentsInChildren<Collider>(false))
                    .Where(c=>c.enabled).Select(c=>InfillPad(InfillBounds(c.bounds),.5f)).ToList();
                var placed=new List<Rect>();var completedShapes=new List<CourtFootprint>();
                foreach(var block in plan.blocks.Where(b=>b.proposal!=null&&b.proposal.houses.Count>0))
                {
                    if(EditorUtility.DisplayCancelableProgressBar("V8.4 physical residential courts","Block "+block.number,report.courts/(float)plan.proposedCourts))
                        throw new OperationCanceledException();
                    var p=block.proposal;
                    if(p.houses.Count<2)throw new InvalidOperationException("Court requires at least two houses.");
                    var sidewalk=roads.Single(r=>r.name==p.entranceRoad).transform.Find("Sidewalks")?.GetComponent<MeshCollider>();
                    var axis=PlanPhysicalCourtAxis(p,sidewalk,terrain,region,expand);
                    var axisShape=CourtFootprint.Strip(PilotXZ(p.sidewalkEntry),PilotXZ(p.axisEnd),3f);
                    if(precise&&!CourtPhysicalShapeClear(axisShape,region,block.boundary,existing,completedShapes))
                        throw new InvalidOperationException("Physical court axis clearance changed.");
                    var localShapes=new List<CourtFootprint>{axisShape};var nextShapes=new List<CourtFootprint>{axisShape.Inflated(.5f)};
                    // Long rotated axis already passed oriented SAT in the
                    // fresh screen. Only the planned sidewalk overlap is intentional.
                    BuildPilotApproach(copy,paths,material,axis,axes.Count+branches.Count);
                    axis.collider.gameObject.name="Court "+block.number+" - 3m pedestrian axis";
                    Physics.SyncTransforms();ValidatePhysicalCourtAxis(axis,terrain,out _);axes.Add(axis);
                    foreach(var h in p.houses)
                    {
                        var prefab=AssetDatabase.LoadAssetAtPath<GameObject>(h.prefab);
                        string name=Path.GetFileNameWithoutExtension(h.prefab);
                        if(prefab==null||!prefab.activeSelf||(!name.StartsWith("Building_House",StringComparison.OrdinalIgnoreCase)&&!name.StartsWith("Building_Apartment",StringComparison.OrdinalIgnoreCase))||
                            prefab.GetComponentsInChildren<MonoBehaviour>(true).Length>0||prefab.GetComponentsInChildren<Rigidbody>(true).Length>0||
                            prefab.GetComponentsInChildren<Animator>(true).Length>0||
                            !RoadsideBuildingPlacementTool.TryCalculatePreciseLocalBounds(prefab.transform,out Bounds bounds))
                            throw new InvalidOperationException("Accepted residential prefab no longer valid: "+h.prefab);
                        Vector3 scale=prefab.transform.localScale;
                        if(scale.x<=0||scale.y<=0||scale.z<=0||Mathf.Abs(bounds.size.x*scale.x-h.width)>.001f||
                            Mathf.Abs(bounds.size.z*scale.z-h.depth)>.001f||bounds.size.y*scale.y<1f)
                            throw new InvalidOperationException("Accepted model dimensions changed: "+h.prefab);
                        Quaternion rotation=Quaternion.Euler(0,h.yaw,0);
                        Vector2 center=PilotXZ(h.position+rotation*Vector3.Scale(new Vector3(bounds.center.x,bounds.min.y,bounds.center.z),scale));
                        Vector2 right=PilotXZ(rotation*Vector3.right),forward=PilotXZ(rotation*Vector3.forward);
                        var corners=BlockCorners(center,right,forward,h.width*.5f,h.depth*.5f);
                        if(corners.Any(q=>!h.footprint.Any(x=>Vector2.Distance(x,q)<.005f)))
                            throw new InvalidOperationException("Accepted prefab footprint/pose mismatch.");
                        Rect padded=InfillPad(PilotBox(corners),1f);
                        var houseShape=new CourtFootprint(center,right,forward,h.width*.5f+1f,h.depth*.5f+1f);
                        if(precise?(!CourtPhysicalShapeClear(houseShape,region,block.boundary,existing,completedShapes)||localShapes.Any(q=>q.Hits(houseShape))):
                            (!PilotRectInside(region,padded)||!BlockContainsRect(block.boundary,padded)||
                            existing.Any(r=>InfillTouch(r,padded))||placed.Any(r=>InfillTouch(r,padded))))
                            throw new InvalidOperationException("Physical house clearance changed.");
                        float lo=float.PositiveInfinity,hi=float.NegativeInfinity;
                        int nx=Mathf.CeilToInt(h.width),nz=Mathf.CeilToInt(h.depth);
                        for(int j=0;j<=nz;j++)for(int i=0;i<=nx;i++)
                        {
                            Vector2 q=center+right*Mathf.Lerp(-h.width*.5f,h.width*.5f,i/(float)nx)+forward*Mathf.Lerp(-h.depth*.5f,h.depth*.5f,j/(float)nz);
                            if(!PilotSurfaceRay(terrain,q,p.axisEnd.y,out float g))throw new InvalidOperationException("House ground probe missing.");
                            lo=Mathf.Min(lo,g);hi=Mathf.Max(hi,g);
                        }
                        float baseY=(h.position+rotation*Vector3.Scale(new Vector3(bounds.center.x,bounds.min.y,bounds.center.z),scale)).y;
                        if(hi-lo>PilotFoundationRelief||Mathf.Abs(baseY-hi-.02f)>.002f||Mathf.Abs(hi-lo-h.groundRelief)>.002f)
                            throw new InvalidOperationException("House foundation changed or exceeds relief limit.");
                        var instance=PrefabUtility.InstantiatePrefab(prefab,houses) as GameObject;
                        if(instance==null||instance.scene!=copy)throw new InvalidOperationException("Court house ownership failed.");
                        instance.name="Court "+block.number+" - "+report.houses.ToString("D3")+" "+prefab.name;
                        instance.transform.localScale=scale;instance.transform.rotation=rotation;instance.transform.position=h.position;
                        foreach(var col in instance.GetComponentsInChildren<Collider>(true))col.enabled=false;
                        var box=instance.AddComponent<BoxCollider>();box.center=bounds.center;box.size=bounds.size;
                        Physics.SyncTransforms();
                        if(!instance.GetComponentsInChildren<MeshRenderer>(false).Any(r=>r.enabled)||
                            !RoadsideBuildingPlacementTool.TryCalculatePreciseLocalBounds(instance.transform,out Bounds measured)||
                            (measured.center-bounds.center).sqrMagnitude>.0001f||(measured.size-bounds.size).sqrMagnitude>.0001f||
                            !PilotRectInside(precise?houseShape.Bounds:padded,InfillBounds(box.bounds))||Mathf.Abs(box.bounds.min.y-baseY)>.002f||
                            !PilotSurfaceRay(box,center,box.bounds.max.y,out float roof)||Mathf.Abs(roof-box.bounds.max.y)>.01f)
                            throw new InvalidOperationException("Actual court house collider/bounds mismatch.");
                        // Use the accepted branch endpoints, with only a 5cm
                        // intentional overlap into the physical court surface.
                        Vector2 branchStart=(h.approach[0]+h.approach[1])*.5f;
                        Vector2 branchEnd=(h.approach[2]+h.approach[3])*.5f;
                        Vector2 facade=center+forward*h.depth*.5f;
                        float branchLength=Vector2.Distance(branchStart,branchEnd);
                        if(Vector2.Distance(branchEnd,facade)>.005f||!(Mathf.Abs(branchLength-3f)<.005f||
                            (expand&&(Mathf.Abs(branchLength-5f)<.005f||Mathf.Abs(branchLength-7f)<.005f))))
                            throw new InvalidOperationException("Accepted branch does not reach actual nominal facade.");
                        Vector2 start=branchStart+forward*.05f;
                        var branchShape=CourtFootprint.Strip(start,facade,1.2f);
                        if(precise&&(!CourtPhysicalShapeClear(branchShape,region,block.boundary,existing,completedShapes)||localShapes.Skip(1).Any(q=>q.Hits(branchShape))))
                            throw new InvalidOperationException("Physical court branch clearance changed.");
                        if(!TryPlanPilotApproachWithGrade(start,facade,right,baseY,p.axisEnd.y,axis.collider,terrain,region,.15f,out var branch,out string reason))
                            throw new InvalidOperationException("Court branch rejected: "+reason);
                        branch.facade=box;
                        BuildPilotApproach(copy,paths,material,branch,axes.Count+branches.Count);
                        branch.collider.gameObject.name="Court "+block.number+" - facade branch "+report.houses.ToString("D3");
                        Physics.SyncTransforms();ValidatePilotApproach(branch,terrain,out _);
                        branches.Add(branch);placed.Add(padded);report.builtHouses.Add(h);report.houses++;
                        if(precise){localShapes.Add(houseShape);localShapes.Add(branchShape);nextShapes.Add(houseShape);nextShapes.Add(branchShape.Inflated(.5f));}
                        report.maxFoundationRelief=Mathf.Max(report.maxFoundationRelief,hi-lo);
                    }
                    if(precise)completedShapes.AddRange(nextShapes);
                    report.courts++;report.builtBlocks.Add(block.number);
                }
                report.accessMeshes=PersistPilotMeshes(paths.gameObject,folder,"AccessMeshes");
                if(report.houses!=plan.proposedHouses||report.courts!=plan.proposedCourts||houses.childCount!=report.houses||
                    report.accessMeshes!=report.courts+report.houses||paths.childCount!=report.accessMeshes)
                    throw new InvalidOperationException("Court accounting mismatch.");
                Physics.SyncTransforms();
                foreach(var a in axes)
                {
                    report.probes+=ValidatePhysicalCourtAxis(a,terrain,out float seam);
                    report.maxSeam=Mathf.Max(report.maxSeam,seam);report.maxGrade=Mathf.Max(report.maxGrade,a.grade);
                }
                foreach(var b in branches)
                {
                    report.probes+=ValidatePilotApproach(b,terrain,out float seam);
                    report.maxSeam=Mathf.Max(report.maxSeam,seam);report.maxGrade=Mathf.Max(report.maxGrade,b.grade);
                }
                report.totalBuildings=report.originalBuildings+report.existingInfill+report.priorHouses+report.houses;
                if(expand)VerifyAllPriorCourtRoots(root.transform,prior,earlier,infill,roads.Length);
                report.distinctPrefabAssets=report.builtHouses.Select(h=>h.prefab).Distinct().Count();
                report.distinctModelFamilies=report.builtHouses.Select(h=>CourtModelFamily(h.prefab)).Distinct(StringComparer.OrdinalIgnoreCase).Count();
                if(source.isDirty||InfillHash(source.path)!=hash||InfillHash(planPath)!=planHash||InfillHash(plan.checkpoint)!=checkpointHash||
                    (expand&&InfillHash(priorReportPath)!=priorReportHash)||protectedEvidence.Any(e=>InfillHash(e.Key)!=e.Value)||
                    watched.Any(a=>a==null||EditorUtility.IsDirty(a))||old.childCount!=report.originalBuildings||extra.childCount!=report.existingInfill||
                    oldAccess.childCount!=old.childCount||extraAccess.childCount!=extra.childCount||props.childCount!=report.originalRoadsideProps||
                    parks.GetComponentsInChildren<BoxCollider>(false).Count(c=>c.enabled)!=report.originalParkProps)
                    throw new InvalidOperationException("Existing source, plan, counts or shared assets changed.");
                if(!EditorSceneManager.SaveScene(copy,dest))throw new InvalidOperationException("Court scene save failed.");
                jsonOwned=true;File.WriteAllText(json,JsonUtility.ToJson(report,true));AssetDatabase.ImportAsset(json);
                saved=true;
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
                if(!clean||!source.IsValid()||source.isDirty||SceneManager.GetActiveScene()!=source||SceneManager.sceneCount!=1||
                    InfillHash(source.path)!=hash||InfillHash(planPath)!=planHash||InfillHash(plan.checkpoint)!=checkpointHash||
                    (expand&&InfillHash(priorReportPath)!=priorReportHash)||protectedEvidence.Any(e=>InfillHash(e.Key)!=e.Value))
                    throw new InvalidOperationException("Court cleanup/source verification failed.");
            }
            Debug.Log((precise?"[ProceduralWorld] V8.6 PHYSICAL ORIENTED URBAN PASS: ":expand?"[ProceduralWorld] V8.5 PHYSICAL RESIDENTIAL NEIGHBORHOOD PASS: ":"[ProceduralWorld] V8.4 PHYSICAL RESIDENTIAL COURTS PASS: ")+dest+"; courts "+report.courts+
                ", houses "+report.houses+", total buildings "+report.totalBuildings+(expand?", retained courts/houses "+report.priorCourts+"/"+report.priorHouses:"")+
                ", prefab assets/families "+report.distinctPrefabAssets+"/"+report.distinctModelFamilies+
                ", access meshes "+report.accessMeshes+", probes "+report.probes+", max grade "+(report.maxGrade*100f).ToString("F2")+
                "%, max seam "+report.maxSeam.ToString("F4")+" m, max foundation relief "+report.maxFoundationRelief.ToString("F3")+
                " m; "+json+"; source and plan unchanged. Local nominal facade access only. Full Generate locked.");
            Selection.activeObject=AssetDatabase.LoadAssetAtPath<SceneAsset>(dest);
            if(Selection.activeObject!=null)EditorGUIUtility.PingObject(Selection.activeObject);
        }
    }
}

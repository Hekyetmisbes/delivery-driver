using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using TrafficSystem.Spline;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace DeliveryDriver.EditorTools
{
    public sealed partial class ProceduralWorldGeneratorWindow
    {
        [Serializable] private sealed class DistrictBlockAudit
        {
            public int block,buildings,gridSamples,buildingSamples,reservedOpenSamples,otherOpenSamples;
            public float centerlineArea,buildingCoveragePercent,estimatedReservedOpenArea,estimatedOtherOpenArea;
        }
        [Serializable] private sealed class DistrictModelAudit
        {
            public string prefab;
            public int count;
        }
        [Serializable] private sealed class DistrictView
        {
            public string label;
            public Vector3 pivot,forward;
            public float size;
        }
        [Serializable] private sealed class DistrictAuditReport
        {
            public string sourceScene,sourceSha256,fingerprint,checkpoint,limitation;
            public int buildings,props,courts,links,roads,roadGraphNodes,roadComponents,roadDeadEnds,cycleRank;
            public int accessMeshes,distinctPrefabAssets,distinctModelFamilies,outsideClosedBlocks,shopApproachProbes;
            public int rendererCount,enabledColliderCount;
            public float roadLength,gridSpacing=2f;
            public List<DistrictBlockAudit> blocks=new List<DistrictBlockAudit>();
            public List<DistrictModelAudit> models=new List<DistrictModelAudit>();
            public List<DistrictView> views=new List<DistrictView>();
        }
        private static DistrictAuditReport districtPreview;
        private static int districtViewIndex=-1;

        [MenuItem("Tools/Delivery Driver/City/District Validation/Audit Final Mixed Use District",false,17)]
        private static void RunDistrictAudit()
        {
            try{districtPreview=null;districtViewIndex=-1;BuildCourtLandscape(mixed:true,audit:true);}
            catch(OperationCanceledException){Debug.Log("[ProceduralWorld] V9.0 district audit cancelled.");}
            catch(Exception ex){Debug.LogError("[ProceduralWorld] V9.0 DISTRICT AUDIT BLOCKED: "+ex.Message);Debug.LogException(ex);}
            finally{EditorUtility.ClearProgressBar();}
        }

        private static MixedUseReport ReadDistrictMixed(Scene source,string dir,out string planPath,out string reportPath)=>
            ReadDistrictMixed(source.path,dir,out planPath,out reportPath);

        private static MixedUseReport ReadDistrictMixed(string scenePath,string dir,out string planPath,out string reportPath)
        {
            string suffix=Path.GetFileNameWithoutExtension(scenePath).Substring("MixedUsePilot_".Length);
            planPath=dir+"/MixedUsePlan_"+suffix+".json";reportPath=dir+"/MixedUseReport_"+suffix+".json";
            var p=JsonUtility.FromJson<MixedUseReport>(File.ReadAllText(planPath));
            var r=JsonUtility.FromJson<MixedUseReport>(File.ReadAllText(reportPath));
            if(p==null||r==null||r.scene!=scenePath||!string.IsNullOrEmpty(p.scene)||
                string.IsNullOrEmpty(r.sourceScene)||!r.sourceScene.StartsWith(dir+"/LandscapeUrbanPilot_",StringComparison.Ordinal)||
                !File.Exists(r.sourceScene)||InfillHash(r.sourceScene)!=r.sourceSha256||
                p.sourceScene!=r.sourceScene||p.sourceSha256!=r.sourceSha256||p.fingerprint!=r.fingerprint||p.checkpoint!=r.checkpoint||
                p.retainedBuildings!=r.retainedBuildings||p.retainedProps!=r.retainedProps||p.roads!=r.roads||
                p.courts!=r.courts||p.links!=r.links||p.retainedCourtAccessMeshes!=r.retainedCourtAccessMeshes||
                r.records==null||p.records==null||r.shops<1||r.records.Count!=r.shops||p.records.Count!=r.shops||
                r.shops!=p.shops||r.accessMeshes!=r.shops||r.colliderProbes!=9*r.shops||
                r.totalBuildings!=r.retainedBuildings+r.shops||r.streetShops+r.courtShops!=r.shops||
                !LandscapeFinite(r.maxGrade)||r.maxGrade<0f||r.maxGrade>.15f||
                !LandscapeFinite(r.maxSeam)||r.maxSeam<0f||r.maxSeam>.02f||
                !LandscapeFinite(r.maxFoundationRelief)||r.maxFoundationRelief<0f||r.maxFoundationRelief>PilotFoundationRelief)
                throw new InvalidOperationException("Matching successful V8.9 MixedUsePlan and MixedUseReport required.");
            for(int i=0;i<r.shops;i++)
            {
                var a=p.records[i];var b=r.records[i];
                if(a==null||b==null||!LandscapeFinite(b.grade)||b.grade<0||b.grade>.15f||
                    !LandscapeFinite(b.seam)||b.seam<0||b.seam>.02f||b.probes<1)
                    throw new InvalidOperationException("Invalid recorded shop proof.");
                float grade=a.grade,seam=a.seam;int probes=a.probes;
                a.grade=b.grade;a.seam=b.seam;a.probes=b.probes;
                bool same=JsonUtility.ToJson(a)==JsonUtility.ToJson(b);
                a.grade=grade;a.seam=seam;a.probes=probes;
                if(!same)throw new InvalidOperationException("Shop plan/physical pose differs.");
            }
            if(r.records.Sum(x=>x.probes)!=r.approachProbes||
                r.records.Count(x=>x.frontage=="street")!=r.streetShops||r.records.Count(x=>x.frontage=="court")!=r.courtShops)
                throw new InvalidOperationException("Shop accounting differs.");
            return r;
        }

        private static MeshCollider DistrictPath(Transform t)
        {
            var c=t.GetComponent<MeshCollider>();var f=t.GetComponent<MeshFilter>();
            if(!t.gameObject.activeInHierarchy||c==null||!c.enabled||c.isTrigger||c.convex||f==null||
                c.sharedMesh==null||c.sharedMesh!=f.sharedMesh||!AssetDatabase.Contains(c.sharedMesh)||EditorUtility.IsDirty(c.sharedMesh))
                throw new InvalidOperationException("Invalid persisted pedestrian mesh: "+t.name);
            return c;
        }

        private static int AuditMixedShops(UrbanLinkContext c,List<CourtFootprint> links,MixedUseReport r)
        {
            var houses=c.root.Find("V8.9 Mixed use commercial buildings");var paths=c.root.Find("V8.9 Mixed use pedestrian approaches");
            if(houses==null||paths==null||houses.childCount!=r.shops||paths.childCount!=r.shops)throw new InvalidOperationException("Mixed-use roots differ.");
            var models=MixedShopModels();var used=new List<CourtFootprint>();var measurements=new MixedUseReport();int probes=0;
            for(int i=0;i<r.shops;i++)
            {
                var p=r.records[i];var m=models.Single(x=>x.path==p.prefab);
                var h=houses.GetChild(i);var box=h.GetComponent<BoxCollider>();var rot=Quaternion.Euler(0,p.yaw,0);
                var bare=LandscapeShape(p.center,p.yaw,m.Width,m.Depth,0f);var padded=bare.Inflated(1f);
                var f=RestoreMixedFrontage(c,p);
                if(box==null||!box.enabled||box.isTrigger||!h.gameObject.activeInHierarchy||
                    AssetDatabase.GetAssetPath(PrefabUtility.GetCorrespondingObjectFromSource(h.gameObject))!=p.prefab||
                    Vector3.Distance(h.position,p.position)>.002f||Quaternion.Angle(h.rotation,rot)>.05f||
                    Vector3.Distance(h.localScale,m.scale)>.001f||Vector3.Distance(box.center,m.bounds.center)>.001f||
                    Vector3.Distance(box.size,m.bounds.size)>.001f||
                    Mathf.Abs(m.Width-p.width)>.001f||Mathf.Abs(m.Depth-p.depth)>.001f||Mathf.Abs(m.Height-p.height)>.001f||
                    !MixedGeometry(c,f,padded,p.end,links,used)||
                    !MixedGround(c,bare,f.reference,measurements,out float lo,out float hi)||
                    Mathf.Abs(lo-p.groundMin)>.002f||Mathf.Abs(hi-p.groundMax)>.002f||
                    Mathf.Abs(box.bounds.min.y-hi-.02f)>.002f||
                    !TryPlanPilotApproachWithGrade(p.start,p.end,PilotXZ(rot*Vector3.right),hi+.02f,f.reference,f.support,c.terrain,c.region,.15f,out var approach,out _)||
                    approach.grade>.15f)throw new InvalidOperationException("Prior shop pose/foundation/access differs: "+p.prefab);
                approach.facade=box;approach.collider=DistrictPath(paths.GetChild(i));
                probes+=ValidatePilotApproach(approach,c.terrain,out _);
                used.Add(padded);used.Add(CourtFootprint.Strip(p.start,p.end,1.2f).Inflated(.5f));
            }
            return probes;
        }

        private static CourtFootprint DistrictBuildingShape(BoxCollider b)
        {
            var t=b.transform;var x=t.TransformVector(Vector3.right*b.size.x*.5f);
            var z=t.TransformVector(Vector3.forward*b.size.z*.5f);
            if(Mathf.Abs(Vector3.Dot(t.up,Vector3.up)-1f)>.0001f||x.sqrMagnitude<=0f||z.sqrMagnitude<=0f||
                Mathf.Abs(Vector3.Dot(x.normalized,z.normalized))>.001f)
                throw new InvalidOperationException("Unsupported building collider orientation: "+b.name);
            return new CourtFootprint(PilotXZ(t.TransformPoint(b.center)),PilotXZ(x),PilotXZ(z),x.magnitude,z.magnitude);
        }
        private static bool DistrictContains(CourtFootprint shape,Vector2 p)
        {
            var d=p-shape.center;
            return Mathf.Abs(Vector2.Dot(d,shape.right))<=shape.halfWidth&&Mathf.Abs(Vector2.Dot(d,shape.along))<=shape.halfLength;
        }

        private static void AuditFinalDistrict(Scene source,string dir,UrbanLinkContext c,List<CourtFootprint> links,
            CourtLandscapeReport landscape,MixedUseReport shops,PhysicalCourtReport[] reports,
            ProceduralWorldPlanner.PreviewSnapshot checkpoint,string checkpointPath,Dictionary<string,string> evidence)
        {
            void CheckEvidence()
            {
                if(source.isDirty||SceneManager.sceneCount!=1||SceneManager.GetActiveScene()!=source||
                    evidence.Any(e=>InfillHash(e.Key)!=e.Value))throw new InvalidOperationException("District source/evidence changed.");
            }
            ProtectMixedLandscape(c,links,landscape);
            var r=new DistrictAuditReport{sourceScene=source.path,sourceSha256=InfillHash(source.path),fingerprint=shops.fingerprint,
                checkpoint=checkpointPath,props=shops.retainedProps,courts=shops.courts,links=shops.links,
                limitation="Read-only local inventory and sampled centerline-block coverage, not buildable land, city quality certification, road clearance, FPS or driving proof. Graph uses actual road endpoint references; no route dynamics tested."};
            r.shopApproachProbes=AuditMixedShops(c,links,shops);
            var buildingNames=new[]{"Buildings - verified pilot lots","V8.2 Supplemental compact buildings","V8.4 Residential court houses",
                "V8.5 Neighborhood residential houses","V8.6 Oriented urban houses","V8.9 Mixed use commercial buildings"};
            var pathNames=new[]{"Pedestrian approaches - verified local mesh","V8.2 Supplemental pedestrian approaches","V8.4 Physical court axes and branches",
                "V8.5 Neighborhood pedestrian axes and branches","V8.6 Oriented urban pedestrian axes and branches","V8.7 Direct residential court links",
                "V8.9 Mixed use pedestrian approaches"};
            var shapes=new List<CourtFootprint>();var modelPaths=new List<string>();
            foreach(string name in buildingNames)
            {
                var root=c.root.Find(name);if(root==null)throw new InvalidOperationException("Missing building group "+name);
                foreach(Transform t in root)
                {
                    var b=t.GetComponent<BoxCollider>();
                    string path=AssetDatabase.GetAssetPath(PrefabUtility.GetCorrespondingObjectFromSource(t.gameObject));
                    if(b==null||!b.enabled||b.isTrigger||!t.gameObject.activeInHierarchy||string.IsNullOrEmpty(path)||
                        !t.GetComponentsInChildren<MeshRenderer>(false).Any(x=>x.enabled))
                        throw new InvalidOperationException("Missing building geometry or prefab: "+t.name);
                    shapes.Add(DistrictBuildingShape(b));modelPaths.Add(path);
                }
            }
            r.buildings=shapes.Count;
            foreach(string name in pathNames)
            {
                var root=c.root.Find(name);if(root==null)throw new InvalidOperationException("Missing access group "+name);
                foreach(Transform t in root){DistrictPath(t);r.accessMeshes++;}
            }
            if(r.buildings!=shops.totalBuildings||r.accessMeshes!=reports[0].originalBuildings+reports[0].existingInfill+
                shops.retainedCourtAccessMeshes+shops.accessMeshes)throw new InvalidOperationException("District inventory count differs.");
            r.models=modelPaths.GroupBy(x=>x).OrderByDescending(g=>g.Count()).ThenBy(g=>g.Key,StringComparer.Ordinal)
                .Select(g=>new DistrictModelAudit{prefab=g.Key,count=g.Count()}).ToList();
            r.distinctPrefabAssets=r.models.Count;r.distinctModelFamilies=modelPaths.Select(CourtModelFamily).Distinct(StringComparer.OrdinalIgnoreCase).Count();
            r.rendererCount=c.root.GetComponentsInChildren<Renderer>(false).Count(x=>x.enabled);
            r.enabledColliderCount=c.root.GetComponentsInChildren<Collider>(false).Count(x=>x.enabled);
            var original=JsonUtility.FromJson<UrbanBlockReport>(File.ReadAllText(reports[0].blockPlan));
            var faces=original.blocks.OrderBy(b=>b.number).ToArray();
            if(faces.Length!=original.closedBlocks||faces.Select(b=>b.number).Distinct().Count()!=faces.Length||
                faces.Any(b=>b.boundary==null||b.boundary.Length<3||!LandscapeFinite(b.centerlineArea)||b.centerlineArea<=0))
                throw new InvalidOperationException("Closed block inventory differs.");
            var reserved=checkpoint.lots.Concat(checkpoint.parks).Select(x=>x.bounds).Concat(checkpoint.protectedAreas)
                .Where(x=>InfillTouch(c.region,x)).ToArray();
            foreach(var b in faces)
            {
                if(EditorUtility.DisplayCancelableProgressBar("V9.0 district audit","Block "+b.number,r.blocks.Count/(float)faces.Length))
                    throw new OperationCanceledException();
                var rec=new DistrictBlockAudit{block=b.number,centerlineArea=b.centerlineArea,
                    buildings=shapes.Count(x=>BlockContains(b.boundary,x.center))};
                var bounds=PilotBox(b.boundary);var local=shapes.Where(x=>InfillTouch(x.Bounds,bounds)).ToArray();
                var zones=reserved.Where(x=>InfillTouch(x,bounds)).ToArray();
                for(float z=bounds.yMin+1f;z<bounds.yMax;z+=r.gridSpacing)
                for(float x=bounds.xMin+1f;x<bounds.xMax;x+=r.gridSpacing)
                {
                    var q=new Vector2(x,z);if(!BlockContains(b.boundary,q))continue;
                    rec.gridSamples++;
                    if(local.Any(s=>DistrictContains(s,q)))rec.buildingSamples++;
                    else if(zones.Any(s=>s.Contains(q)))rec.reservedOpenSamples++;
                    else rec.otherOpenSamples++;
                }
                if(rec.gridSamples==0)throw new InvalidOperationException("Empty block coverage grid.");
                rec.buildingCoveragePercent=100f*rec.buildingSamples/rec.gridSamples;
                rec.estimatedReservedOpenArea=b.centerlineArea*rec.reservedOpenSamples/rec.gridSamples;
                rec.estimatedOtherOpenArea=b.centerlineArea*rec.otherOpenSamples/rec.gridSamples;
                r.blocks.Add(rec);
            }
            r.outsideClosedBlocks=shapes.Count(s=>!faces.Any(b=>BlockContains(b.boundary,s.center)));
            var roads=c.root.Find("Roads and junction visuals").GetComponentsInChildren<SplineRoad>(false)
                .OrderBy(x=>x.name,StringComparer.Ordinal).ToArray();
            r.roads=roads.Length;
            if(r.roads!=shops.roads||roads.Any(x=>!x.IsUsable||x.startIntersection==null||x.endIntersection==null||
                !LandscapeFinite(x.GetTotalLength())||x.GetTotalLength()<=0||
                x.transform.Find("Asphalt")?.GetComponent<MeshCollider>()==null))
                throw new InvalidOperationException("Road endpoint/geometry inventory differs.");
            var adj=roads.SelectMany(x=>new[]{(node:x.startIntersection,other:x.endIntersection),(node:x.endIntersection,other:x.startIntersection)})
                .GroupBy(x=>x.node).ToDictionary(g=>g.Key,g=>g.Select(x=>x.other).ToArray());
            r.roadGraphNodes=adj.Count;r.roadDeadEnds=adj.Count(x=>x.Value.Length==1);r.roadLength=roads.Sum(x=>x.GetTotalLength());
            var seen=new HashSet<RoadIntersection>();
            foreach(var n in adj.Keys)if(seen.Add(n))
            {
                r.roadComponents++;var q=new Queue<RoadIntersection>();q.Enqueue(n);
                while(q.Count>0)foreach(var v in adj[q.Dequeue()])if(seen.Add(v))q.Enqueue(v);
            }
            r.cycleRank=r.roads-r.roadGraphNodes+r.roadComponents;
            // Scene View only; no camera objects, runtime callbacks or scene changes.
            r.views.Add(new DistrictView{label="District overview",pivot=new Vector3(c.region.center.x,0,c.region.center.y),
                forward=new Vector3(.4f,-.8f,.4f),size=Mathf.Max(c.region.width,c.region.height)*.65f});
            foreach(var b in faces)
            {
                var road=roads.Where(x=>b.boundaryRoads!=null&&b.boundaryRoads.Contains(x.name))
                    .OrderByDescending(x=>x.GetTotalLength()).FirstOrDefault();
                if(road==null)continue;
                float t=road.DistanceToT(road.GetTotalLength()*.5f);var point=road.GetPoint(t);var dir3=road.GetTangent(t);
                dir3.y=0;if(dir3.sqrMagnitude<.01f)continue;dir3.Normalize();
                r.views.Add(new DistrictView{label="Block "+b.number+" street",pivot=point+dir3*12f+Vector3.up*2f,forward=dir3,size=8f});
            }
            foreach(var a in c.axes)
            {
                Vector2 q=(a.Start+a.End)*.5f;var direction=new Vector3(a.Direction.x,0,a.Direction.y);
                r.views.Add(new DistrictView{label="Block "+a.block+" courtyard",pivot=new Vector3(q.x,a.proposal.axisEnd.y+2f,q.y),
                    forward=direction,size=7f});
            }
            CheckEvidence();
            string output=dir+"/DistrictAudit_"+DateTime.UtcNow.ToString("yyyyMMdd_HHmmss")+"_"+Guid.NewGuid().ToString("N").Substring(0,8)+".json";
            File.WriteAllText(output,JsonUtility.ToJson(r,true));AssetDatabase.ImportAsset(output);
            CheckEvidence();districtPreview=r;districtViewIndex=-1;
            Debug.Log("[ProceduralWorld] V9.0 DISTRICT AUDIT PASS: "+output+"; buildings "+r.buildings+", props "+r.props+
                ", models/assets/families "+r.distinctPrefabAssets+"/"+r.distinctModelFamilies+", pedestrian meshes "+r.accessMeshes+
                ", shop approach probes "+r.shopApproachProbes+", road edges/nodes/components/dead ends/cycle rank "+r.roads+"/"+r.roadGraphNodes+
                "/"+r.roadComponents+"/"+r.roadDeadEnds+"/"+r.cycleRank+", road length "+r.roadLength.ToString("F1")+" m; "+
                string.Join(" | ",r.blocks.Select(x=>"block "+x.block+": "+x.buildings+" buildings, "+x.buildingCoveragePercent.ToString("F1")+"% footprint sample"))+
                "; views "+r.views.Count+"; source unchanged. Inventory only, no driving proof. Full Generate locked.");
            Selection.activeObject=AssetDatabase.LoadAssetAtPath<TextAsset>(output);
        }


        [Serializable]
        internal sealed class GeneratorDistrictEvidence
        {
            public string scene, sceneSha256;
            public string sourceAnchorsScene, sourceAnchorsSha256;
            public string sourceDistrictScene, sourceDistrictSha256;
            public string determinismRun1Sha256, determinismRun2Sha256;
            public int roads, roadGraphNodes, multiArmJunctions, degreeTwoNodes, roadDeadEnds;
            public int buildings, props, accessMeshes;
            public int asphaltColliders, curbColliders, enabledColliderCount, rendererCount;
            public int validatorRays;
            public float validatorMaxYError, roadLength;
            public string limitation;
        }

        internal static Action RequireGeneratedDistrictEvidence(Scene scene)
        {
            if (!scene.name.StartsWith("GeneratedDistrictPilot_", StringComparison.Ordinal) ||
                !scene.path.StartsWith("Assets/ProceduralPilotTests/Istanbul_Generator_Wide_", StringComparison.Ordinal) ||
                scene.isDirty)
                throw new InvalidOperationException("Expected clean saved GeneratedDistrictPilot scene.");
            string dir = Path.GetDirectoryName(scene.path).Replace('\\', '/');
            string evidencePath = dir + "/GeneratorDistrictEvidence.json";
            if (!File.Exists(evidencePath))
                throw new InvalidOperationException("Missing GeneratorDistrictEvidence.json for " + scene.path);
            var ev = JsonUtility.FromJson<GeneratorDistrictEvidence>(File.ReadAllText(evidencePath));
            if (ev == null || ev.scene != scene.path || ev.sceneSha256 != InfillHash(scene.path) ||
                string.IsNullOrEmpty(ev.sourceAnchorsScene) || !File.Exists(ev.sourceAnchorsScene) ||
                ev.sourceAnchorsSha256 != InfillHash(ev.sourceAnchorsScene) ||
                string.IsNullOrEmpty(ev.sourceDistrictScene) || !File.Exists(ev.sourceDistrictScene) ||
                ev.sourceDistrictSha256 != InfillHash(ev.sourceDistrictScene) ||
                string.IsNullOrEmpty(ev.determinismRun1Sha256) || ev.determinismRun1Sha256 != ev.determinismRun2Sha256 ||
                ev.roads < 3 || ev.roadGraphNodes < 3 || ev.multiArmJunctions < 1 || ev.buildings < 1 ||
                ev.asphaltColliders < ev.roads || ev.curbColliders < ev.roads || ev.validatorRays < 1000)
                throw new InvalidOperationException("Invalid or stale GeneratorDistrictEvidence.json.");

            var root = scene.GetRootGameObjects().Single(o => o.name == "PW Physical Pilot - Neighborhood and Buildings");
            var roads = root.GetComponentsInChildren<SplineRoad>(false);
            if (roads.Length != ev.roads || roads.Any(r => !r.IsUsable || r.startIntersection == null || r.endIntersection == null))
                throw new InvalidOperationException("Generated district road graph differs from evidence.");
            var nodes = roads.SelectMany(r => new[] { r.startIntersection, r.endIntersection }).GroupBy(n => n).ToArray();
            if (nodes.Length != ev.roadGraphNodes || nodes.Count(g => g.Count() >= 3) != ev.multiArmJunctions ||
                nodes.Count(g => g.Count() == 2) != ev.degreeTwoNodes || nodes.Count(g => g.Count() == 1) != ev.roadDeadEnds ||
                Mathf.Abs(roads.Sum(r => r.GetTotalLength()) - ev.roadLength) > .05f ||
                root.GetComponentsInChildren<Collider>(false).Count(c => c.enabled) != ev.enabledColliderCount ||
                root.GetComponentsInChildren<Renderer>(false).Count(r => r.enabled) != ev.rendererCount)
                throw new InvalidOperationException("Generated district structural inventory differs from evidence.");

            Transform visuals = root.transform.Find("Roads and junction visuals");
            if (visuals == null) throw new InvalidOperationException("Missing road visuals.");
            int asphaltCount = 0, curbCount = 0;
            foreach (var col in visuals.GetComponentsInChildren<MeshCollider>(false))
            {
                if (!col.enabled || col.sharedMesh == null) continue;
                var filter = col.GetComponent<MeshFilter>();
                if (filter == null || filter.sharedMesh != col.sharedMesh)
                    throw new InvalidOperationException("Mismatched render/collider mesh on " + col.name);
                if (col.name == "Asphalt") asphaltCount++;
                else if (col.name == "Sidewalks" || col.name == "SidewalkBase") curbCount++;
            }
            if (asphaltCount != ev.asphaltColliders || curbCount != ev.curbColliders)
                throw new InvalidOperationException("Generated road/curb collider count differs from evidence.");

            var files = new[] { scene.path, evidencePath, ev.sourceAnchorsScene, ev.sourceDistrictScene }
                .Distinct().ToDictionary(x => x, x => InfillHash(x));
            var assets = root.GetComponentsInChildren<MeshFilter>(false).Select(x => (UnityEngine.Object)x.sharedMesh)
                .Concat(root.GetComponentsInChildren<MeshCollider>(false).Select(x => (UnityEngine.Object)x.sharedMesh))
                .Concat(root.GetComponentsInChildren<TerrainCollider>(false).Select(x => (UnityEngine.Object)x.terrainData))
                .Where(x => x != null).Distinct().ToArray();
            if (assets.Any(x => !AssetDatabase.Contains(x) || EditorUtility.IsDirty(x)))
                throw new InvalidOperationException("Generated district shared geometry must be persisted and clean.");

            void Verify()
            {
                if (!scene.IsValid() || !scene.isLoaded || scene.isDirty || SceneManager.sceneCount != 1 || SceneManager.GetActiveScene() != scene ||
                    files.Any(x => InfillHash(x.Key) != x.Value) || assets.Any(x => x == null || EditorUtility.IsDirty(x)))
                    throw new InvalidOperationException("Generated district source, evidence or shared geometry changed.");
            }
            Verify();
            Debug.Log("[ProceduralWorld] STAGE 12.17 GENERATED DISTRICT EVIDENCE READY: " + evidencePath +
                "; roads " + ev.roads + ", multi-arm junctions " + ev.multiArmJunctions + ", buildings " + ev.buildings +
                ", colliders " + ev.enabledColliderCount + ", determinism " + ev.determinismRun1Sha256.Substring(0, 12) +
                ". Full Generate locked.");
            return Verify;
        }

        // V9.1 consumes the saved V9.0 proof; no re-audit or source mutation.
        // A matching scene hash is mandatory, and relevant input files are
        // protected for the whole isolated session.
        internal static Action RequireWideDriveEvidence(Scene scene)
        {
            if (scene.name.StartsWith("GeneratedDistrictPilot_", StringComparison.Ordinal))
                return RequireGeneratedDistrictEvidence(scene);
            bool repaired=scene.name.StartsWith("RoadRepairPilot_",StringComparison.Ordinal);
            if(!scene.path.StartsWith("Assets/ProceduralPilotTests/Istanbul_Buildings_Wide_",StringComparison.Ordinal)||
                (!repaired&&!scene.name.StartsWith("MixedUsePilot_",StringComparison.Ordinal))||scene.isDirty)
                throw new InvalidOperationException("Expected saved wide MixedUsePilot or verified RoadRepairPilot.");
            string dir=Path.GetDirectoryName(scene.path).Replace('\\','/'),hash=InfillHash(scene.path);
            string repairPath=null,gapPath=null;
            var repair=repaired?ReadRoadRepairProof(scene,dir,out repairPath,out gapPath):null;
            string auditedScene=repair?.sourceScene??scene.path,auditedHash=repair?.sourceSha256??hash;
            string chosen=AssetDatabase.GetAssetPath(Selection.activeObject);
            if(string.IsNullOrEmpty(chosen)||!chosen.StartsWith(dir+"/DistrictAudit_",StringComparison.Ordinal)||!chosen.EndsWith(".json",StringComparison.Ordinal))
            {
                // Automatically reuse a matching audit when one exists.
                chosen=Directory.GetFiles(dir,"DistrictAudit_*.json").OrderByDescending(x=>x,StringComparer.Ordinal)
                    .Select(x=>x.Replace('\\','/')).FirstOrDefault(x=>
                    {
                        try{var r=JsonUtility.FromJson<DistrictAuditReport>(File.ReadAllText(x));return r!=null&&r.sourceScene==auditedScene&&r.sourceSha256==auditedHash;}
                        catch(Exception){return false;}
                    });
                if(string.IsNullOrEmpty(chosen))throw new InvalidOperationException("Run V9.0 Audit Final Mixed Use District first.");
            }
            var audit=JsonUtility.FromJson<DistrictAuditReport>(File.ReadAllText(chosen));
            if(audit==null||audit.sourceScene!=auditedScene||audit.sourceSha256!=auditedHash||audit.roadComponents!=1||
                audit.cycleRank<1||audit.roadGraphNodes<3||audit.roads<3||audit.buildings<1||audit.props<0||
                !LandscapeFinite(audit.roadLength)||audit.roadLength<=0||audit.shopApproachProbes<1||
                string.IsNullOrEmpty(audit.checkpoint)||!File.Exists(audit.checkpoint))
                throw new InvalidOperationException("Matching V9.0 connected district audit and checkpoint required.");
            var shops=ReadDistrictMixed(auditedScene,dir,out string mixedPlan,out string mixedReport);
            var land=ReadMixedLandscape(shops.sourceScene,dir,out string landscapePlan,out string landscapeReport);
            var links=ReadLandscapeLinks(land.sourceScene,dir,out string linkPlan,out string linkReport);
            var last=ReadUrbanLinkSource(links.sourceScene,dir,out var middle,out var first);
            var reports=new[]{first,middle,last};
            if(audit.fingerprint!=shops.fingerprint||shops.fingerprint!=land.fingerprint||land.fingerprint!=links.fingerprint||
                links.fingerprint!=last.fingerprint||audit.buildings!=shops.totalBuildings||audit.props!=shops.retainedProps||
                audit.roads!=shops.roads||audit.courts!=shops.courts||audit.links!=shops.links||
                audit.accessMeshes!=first.originalBuildings+first.existingInfill+shops.retainedCourtAccessMeshes+shops.accessMeshes||
                audit.shopApproachProbes!=shops.approachProbes||
                land.linkReport!=linkReport||land.linkReportSha256!=InfillHash(linkReport)||
                land.buildings!=shops.retainedBuildings||land.existingProps+land.props.Count!=shops.retainedProps||
                land.existingCourts!=shops.courts||land.existingLinks!=shops.links)
                throw new InvalidOperationException("District audit and prior physical evidence differ.");
            var checkpoint=JsonUtility.FromJson<ProceduralWorldPlanner.PreviewSnapshot>(File.ReadAllText(audit.checkpoint));
            if(checkpoint==null||checkpoint.format!=1||checkpoint.fingerprint!=audit.fingerprint||
                checkpoint.scenePath!="Assets/Scenes/GameScene.unity")
                throw new InvalidOperationException("District checkpoint identity differs.");
            var root=scene.GetRootGameObjects().Single(o=>o.name=="PW Physical Pilot - Neighborhood and Buildings");
            var roads=root.GetComponentsInChildren<SplineRoad>(false);
            if(roads.Length!=audit.roads||roads.Any(r=>!r.IsUsable||r.startIntersection==null||r.endIntersection==null))
                throw new InvalidOperationException("Audited road graph differs.");
            var nodes=roads.SelectMany(r=>new[]{r.startIntersection,r.endIntersection}).GroupBy(n=>n).ToArray();
            if(nodes.Length!=audit.roadGraphNodes||nodes.Count(g=>g.Count()==1)!=audit.roadDeadEnds||
                Mathf.Abs(roads.Sum(r=>r.GetTotalLength())-audit.roadLength)>.05f||
                root.GetComponentsInChildren<Collider>(false).Count(c=>c.enabled)!=audit.enabledColliderCount||
                root.GetComponentsInChildren<Renderer>(false).Count(r=>r.enabled)!=audit.rendererCount)
                throw new InvalidOperationException("Audited physical inventory differs.");
            string infillPath=dir+"/InfillReport_"+Path.GetFileNameWithoutExtension(first.sourceScene).Substring("DensePilot_".Length)+".json";
            if(repaired)VerifyRepairedRoadDriveProof(scene,root,roads,repair,audit,checkpoint,gapPath);
            var files=reports.SelectMany((r,i)=>new[]{r.sourceScene,r.blockPlan,dir+"/"+new[]{"CourtReport_","NeighborhoodReport_","UrbanReport_"}[i]+
                Path.GetFileNameWithoutExtension(r.scene).Substring(new[]{"CourtPilot_","NeighborhoodPilot_","UrbanPilot_"}[i].Length)+".json"})
                .Concat(new[]{scene.path,chosen,audit.checkpoint,shops.sourceScene,land.sourceScene,links.sourceScene,mixedPlan,mixedReport,
                    landscapePlan,landscapeReport,linkPlan,linkReport,infillPath,dir+"/PilotReport.txt"})
                .Concat(repaired?new[]{auditedScene,repairPath,gapPath}.Concat(repair.repairs.Select(e=>e.mesh)):Enumerable.Empty<string>())
                .Concat(repaired&&!string.IsNullOrEmpty(repair.parentRepairScene)?
                    JunctionProofFiles(repair,dir,scene.name.Substring("RoadRepairPilot_".Length)):Enumerable.Empty<string>())
                .Distinct().ToDictionary(x=>x,x=>InfillHash(x));
            // Watch shared geometry too; no asset is cloned or saved by the gate.
            var assets=root.GetComponentsInChildren<MeshFilter>(false).Select(x=>(UnityEngine.Object)x.sharedMesh)
                .Concat(root.GetComponentsInChildren<MeshCollider>(false).Select(x=>(UnityEngine.Object)x.sharedMesh))
                .Concat(root.GetComponentsInChildren<TerrainCollider>(false).Select(x=>(UnityEngine.Object)x.terrainData))
                .Where(x=>x!=null).Distinct().ToArray();
            if(assets.Any(x=>!AssetDatabase.Contains(x)||EditorUtility.IsDirty(x)))
                throw new InvalidOperationException("Audited shared geometry must be persisted and clean.");
            void Verify()
            {
                if(!scene.IsValid()||!scene.isLoaded||scene.isDirty||SceneManager.sceneCount!=1||SceneManager.GetActiveScene()!=scene||
                    files.Any(x=>InfillHash(x.Key)!=x.Value)||assets.Any(x=>x==null||EditorUtility.IsDirty(x)))
                    throw new InvalidOperationException("Wide drive source, evidence or shared geometry changed.");
            }
            Verify();
            Debug.Log("[ProceduralWorld] V9.1 WIDE DRIVE EVIDENCE READY: "+chosen+"; matching audited source, "+audit.roads+
                " roads, "+audit.buildings+" buildings, "+audit.enabledColliderCount+" enabled colliders. Full Generate locked.");
            return Verify;
        }

        [MenuItem("Tools/Delivery Driver/City/District Validation/Next District Review View",false,18)]
        private static void NextDistrictReviewView()
        {
            var scene=SceneManager.GetActiveScene();
            if(EditorApplication.isPlayingOrWillChangePlaymode||EditorApplication.isCompiling||PilotManualDriveWindow.HasLiveSession||
                SceneManager.sceneCount!=1||scene.isDirty||districtPreview==null||districtPreview.sourceScene!=scene.path||
                districtPreview.sourceSha256!=InfillHash(scene.path)||districtPreview.views.Count==0)
            {Debug.LogWarning("[ProceduralWorld] Run V9.0 district audit on the clean saved scene first.");return;}
            var view=SceneView.lastActiveSceneView;
            if(view==null){Debug.LogWarning("Open a Scene View first.");return;}
            districtViewIndex=(districtViewIndex+1)%districtPreview.views.Count;
            var p=districtPreview.views[districtViewIndex];
            view.orthographic=false;view.drawGizmos=false;
            view.LookAtDirect(p.pivot,Quaternion.LookRotation(p.forward,Vector3.up),p.size);
            view.Repaint();
            Debug.Log("[ProceduralWorld] V9.0 district view "+(districtViewIndex+1)+"/"+districtPreview.views.Count+": "+p.label);
        }
    }
}

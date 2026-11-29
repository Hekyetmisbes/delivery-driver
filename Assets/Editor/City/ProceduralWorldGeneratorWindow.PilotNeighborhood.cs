using System;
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
        [MenuItem("Tools/Delivery Driver/City/Expand Residential Neighborhood in Court Pilot",false,12)]
        private static void RunNeighborhoodExpansion()
        {
            try{PlanBlockDesign(expand:true);}
            catch(OperationCanceledException){Debug.Log("[ProceduralWorld] V8.5 neighborhood expansion cancelled.");}
            catch(Exception ex){Debug.LogError("[ProceduralWorld] V8.5 RESIDENTIAL NEIGHBORHOOD BLOCKED: "+ex.Message);Debug.LogException(ex);}
            finally{EditorUtility.ClearProgressBar();}
        }

        private static PhysicalCourtReport ReadPriorCourtReport(Scene source,string dir)=>ReadPriorCourtReport(source.path,dir);
        private static PhysicalCourtReport ReadPriorCourtReport(string scenePath,string dir)
        {
            var path=dir+"/CourtReport_"+Path.GetFileNameWithoutExtension(scenePath).Substring("CourtPilot_".Length)+".json";
            var prior=JsonUtility.FromJson<PhysicalCourtReport>(File.ReadAllText(path));
            if(prior==null||prior.scene!=scenePath||string.IsNullOrEmpty(prior.sourceScene)||
                !prior.sourceScene.StartsWith(dir+"/DensePilot_",StringComparison.Ordinal)||
                !File.Exists(prior.sourceScene)||InfillHash(prior.sourceScene)!=prior.sourceSha256||
                string.IsNullOrEmpty(prior.blockPlan)||!prior.blockPlan.StartsWith(dir+"/BlockPlan_",StringComparison.Ordinal)||
                !File.Exists(prior.blockPlan)||InfillHash(prior.blockPlan)!=prior.blockPlanSha256||
                prior.courts<1||prior.houses<2*prior.courts||prior.accessMeshes!=prior.courts+prior.houses||
                prior.builtHouses==null||prior.builtHouses.Count!=prior.houses||
                prior.builtBlocks==null||prior.builtBlocks.Count!=prior.courts||prior.probes<1||
                float.IsNaN(prior.maxGrade)||prior.maxGrade<0f||prior.maxGrade>.151f||
                float.IsNaN(prior.maxSeam)||prior.maxSeam<0f||prior.maxSeam>.02f||
                float.IsNaN(prior.maxFoundationRelief)||prior.maxFoundationRelief<0f||prior.maxFoundationRelief>PilotFoundationRelief||
                string.IsNullOrEmpty(prior.checkpoint))
                throw new InvalidOperationException("Matching successful V8.4 CourtReport, DensePilot and BlockPlan required.");
            var original=JsonUtility.FromJson<UrbanBlockReport>(File.ReadAllText(prior.blockPlan));
            if(original==null||original.sourceScene!=prior.sourceScene||original.sourceSha256!=prior.sourceSha256||
                original.fingerprint!=prior.fingerprint||original.proposedCourts!=prior.courts||original.proposedHouses!=prior.houses||
                original.blocks==null||!original.blocks.Where(x=>x.proposal!=null&&x.proposal.houses.Count>0)
                    .SelectMany(x=>x.proposal.houses).Select(h=>JsonUtility.ToJson(h)).SequenceEqual(prior.builtHouses.Select(h=>JsonUtility.ToJson(h))))
                throw new InvalidOperationException("Prior physical report does not match accepted original court plan.");
            return prior;
        }

        private static Transform[] VerifyPriorCourtRoots(Transform root,PhysicalCourtReport prior,InfillReport infill,int roads,bool neighborhood=false,bool urban=false)
        {
            var houses=root.Find(urban?"V8.6 Oriented urban houses":neighborhood?"V8.5 Neighborhood residential houses":"V8.4 Residential court houses");
            var access=root.Find(urban?"V8.6 Oriented urban pedestrian axes and branches":neighborhood?"V8.5 Neighborhood pedestrian axes and branches":"V8.4 Physical court axes and branches");
            if(prior.fingerprint!=infill.fingerprint||prior.originalBuildings!=infill.originalBuildings||
                prior.existingInfill!=infill.placed||prior.originalRoadsideProps!=infill.originalProps||
                prior.originalParkProps!=infill.originalParkProps||prior.roads!=roads||
                houses==null||access==null||houses.childCount!=prior.houses||access.childCount!=prior.accessMeshes)
                throw new InvalidOperationException("Existing verified court scope differs.");
            for(int i=0;i<houses.childCount;i++)
            {
                var h=houses.GetChild(i);var expected=prior.builtHouses[i];var c=h.GetComponent<BoxCollider>();
                var prefab=PrefabUtility.GetCorrespondingObjectFromSource(h.gameObject);
                if(c==null||!c.enabled||!h.gameObject.activeInHierarchy||prefab==null||
                    AssetDatabase.GetAssetPath(prefab)!=expected.prefab||
                    Vector3.Distance(h.position,expected.position)>.002f||Quaternion.Angle(h.rotation,Quaternion.Euler(0,expected.yaw,0))>.05f)
                    throw new InvalidOperationException("Prior court house pose or collider changed.");
            }
            for(int i=0;i<access.childCount;i++)
            {
                var t=access.GetChild(i);var c=t.GetComponent<MeshCollider>();var f=t.GetComponent<MeshFilter>();
                if(!t.gameObject.activeInHierarchy||c==null||!c.enabled||c.convex||f==null||c.sharedMesh==null||
                    c.sharedMesh!=f.sharedMesh||!AssetDatabase.Contains(c.sharedMesh)||EditorUtility.IsDirty(c.sharedMesh))
                    throw new InvalidOperationException("Prior court access mesh changed.");
            }
            return new[]{houses,access};
        }

        private static bool CourtEntryPavementClear(Transform roadRoot,SplineRoad road,Vector2 entry,Vector2 inward)
        {
            var across=new Vector2(-inward.y,inward.x);var mid=entry+inward*.175f;
            var local=new Rect(-1.5f,-.175f,3f,.35f);
            var box=PilotBox(BlockCorners(mid,across,inward,1.5f,.175f));
            Vector2 Local(Vector2 q)=>new Vector2(Vector2.Dot(q-mid,across),Vector2.Dot(q-mid,inward));
            var allowed=road.transform.Find("Sidewalks");
            foreach(var f in roadRoot.GetComponentsInChildren<MeshFilter>(false))
            {
                if(f.transform==allowed||f.sharedMesh==null)continue;
                var renderer=f.GetComponent<MeshRenderer>();
                if(renderer!=null&&!InfillTouch(box,InfillBounds(renderer.bounds)))continue;
                var verts=f.sharedMesh.vertices.Select(v=>Local(PilotXZ(f.transform.TransformPoint(v)))).ToArray();var ids=f.sharedMesh.triangles;
                for(int i=0;i<ids.Length;i+=3)if(PilotTriangleOverlapsRect(verts[ids[i]],verts[ids[i+1]],verts[ids[i+2]],local))return false;
            }
            return true;
        }

        private static bool CourtBranchGroundClear(TerrainCollider terrain,Vector2 anchor,Vector2 outward,Vector2 across,float length,float axisY,float baseY)
        {
            // Same 5cm overlap as the physical V7.4 branch helper, with
            // conservative 0.25m preflight samples. The actual mesh is
            // independently built and checked later; this does not certify it.
            float run=length+.05f;
            if(Mathf.Abs(baseY-axisY)/run>.15f)return false;
            int steps=Mathf.CeilToInt(run/.25f);
            for(int i=0;i<=steps;i++)for(int j=-2;j<=2;j++)
            {
                float t=i/(float)steps,y=Mathf.Lerp(axisY,baseY,t);
                Vector2 q=anchor+outward*(1.45f+run*t)+across*(j*.3f);
                if(!PilotSurfaceRay(terrain,q,y,out float g)||y<g-.001f)return false;
            }
            return true;
        }
    }
}

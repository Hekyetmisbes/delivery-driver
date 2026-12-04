using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace DeliveryDriver.EditorTools
{
    public sealed partial class ProceduralWorldGeneratorWindow
    {
        [MenuItem("Tools/Delivery Driver/City/Build Oriented Urban Blocks in Neighborhood Pilot",false,13)]
        private static void RunOrientedUrbanBlocks()
        {
            try
            {
                if(!CourtFootprintSmoke())throw new InvalidOperationException("Oriented footprint regression fixture failed.");
                PlanBlockDesign(expand:true,precise:true);
            }
            catch(OperationCanceledException){Debug.Log("[ProceduralWorld] V8.6 oriented urban expansion cancelled.");}
            catch(Exception ex){Debug.LogError("[ProceduralWorld] V8.6 ORIENTED URBAN BLOCKS BLOCKED: "+ex.Message);Debug.LogException(ex);}
            finally{EditorUtility.ClearProgressBar();}
        }

        // Native-scale oriented footprint; contact and gaps below 1mm are
        // conflicts. A square 1m inflation contains a full 1m radial buffer.
        private readonly struct CourtFootprint
        {
            public readonly Vector2 center,right,along;
            public readonly float halfWidth,halfLength;
            public CourtFootprint(Vector2 c,Vector2 r,Vector2 a,float w,float d)
            {center=c;right=r.normalized;along=a.normalized;halfWidth=w;halfLength=d;}
            public Rect Bounds
            {
                get
                {
                    Vector2 e=new Vector2(Mathf.Abs(right.x)*halfWidth+Mathf.Abs(along.x)*halfLength,
                        Mathf.Abs(right.y)*halfWidth+Mathf.Abs(along.y)*halfLength);
                    return Rect.MinMaxRect(center.x-e.x,center.y-e.y,center.x+e.x,center.y+e.y);
                }
            }
            public CourtFootprint Inflated(float margin)=>new CourtFootprint(center,right,along,halfWidth+margin,halfLength+margin);
            public static CourtFootprint Strip(Vector2 from,Vector2 to,float width)
            {
                var d=to-from;var a=d.normalized;
                return new CourtFootprint((from+to)*.5f,new Vector2(-a.y,a.x),a,width*.5f,d.magnitude*.5f);
            }
            public static CourtFootprint House(CourtHouse h)
            {
                Vector2 c=(h.footprint[0]+h.footprint[2])*.5f;
                return new CourtFootprint(c,h.footprint[1]-h.footprint[0],h.footprint[3]-h.footprint[0],h.width*.5f+1f,h.depth*.5f+1f);
            }
            public static CourtFootprint Branch(CourtHouse h)
            {
                Vector2 a=(h.approach[0]+h.approach[1])*.5f,b=(h.approach[2]+h.approach[3])*.5f;
                return Strip(a-(b-a).normalized*.05f,b,1.2f);
            }
            private float Radius(Vector2 axis)=>halfWidth*Mathf.Abs(Vector2.Dot(right,axis))+halfLength*Mathf.Abs(Vector2.Dot(along,axis));
            private bool Separates(CourtFootprint other,Vector2 axis)=>
                Mathf.Abs(Vector2.Dot(other.center-center,axis))>Radius(axis)+other.Radius(axis)+.001f;
            public bool Hits(CourtFootprint other)=>!Separates(other,right)&&!Separates(other,along)&&!Separates(other,other.right)&&!Separates(other,other.along);
            public bool Hits(Rect other)=>Hits(new CourtFootprint(other.center,Vector2.right,Vector2.up,other.width*.5f,other.height*.5f));
            public bool Inside(Vector2[] boundary)
            {
                if(BlockCorners(center,right,along,halfWidth,halfLength).Any(q=>!BlockContains(boundary,q)))return false;
                var local=new Rect(-halfWidth,-halfLength,halfWidth*2f,halfLength*2f);
                for(int i=0;i<boundary.Length;i++)
                {
                    Vector2 a=boundary[i]-center,b=boundary[(i+1)%boundary.Length]-center;
                    if(ProceduralWorldPlanner.SegmentHitsRect(new Vector2(Vector2.Dot(a,right),Vector2.Dot(a,along)),
                        new Vector2(Vector2.Dot(b,right),Vector2.Dot(b,along)),local,0f))return false;
                }
                return true;
            }
        }

        private static bool CourtPhysicalShapeClear(CourtFootprint shape,Rect region,Vector2[] boundary,
            List<Rect> old,List<CourtFootprint> built)
        {
            return PilotRectInside(region,shape.Bounds)&&shape.Inside(boundary)&&
                !old.Any(r=>shape.Hits(r))&&!built.Any(q=>shape.Hits(q));
        }

        internal static bool CourtFootprintSmoke()
        {
            Vector2 along=new Vector2(1,1).normalized,right=new Vector2(-along.y,along.x);
            var axis=new CourtFootprint(Vector2.zero,right,along,1.5f,30f);
            // Realistic 17x14m house, 3m branch, 1m house clearance.
            var house=new CourtFootprint(right*11.5f,right,along,8f,9.5f);
            var contact=new CourtFootprint(right*9.5f,right,along,8f,9.5f);
            var overlap=new CourtFootprint(right*8f,right,along,8f,9.5f);
            var opposite=new CourtFootprint(-right*11.5f,right,along,8f,9.5f);
            var near=new CourtFootprint(right*9.5005f,right,along,8f,9.5f);
            var obstacle=new Rect(-1,-1,2,2);
            return InfillTouch(axis.Bounds,house.Bounds)&&!axis.Hits(house)&&!house.Hits(axis)&&
                axis.Hits(contact)&&axis.Hits(overlap)&&axis.Hits(near)&&!house.Hits(opposite)&&
                axis.Hits(obstacle)&&!house.Hits(obstacle);
        }

        private static PhysicalCourtReport ReadPriorNeighborhoodReport(Scene source,string dir,out PhysicalCourtReport earlier)=>
            ReadPriorNeighborhoodReport(source.path,dir,out earlier);
        private static PhysicalCourtReport ReadPriorNeighborhoodReport(string scenePath,string dir,out PhysicalCourtReport earlier)
        {
            string path=dir+"/NeighborhoodReport_"+Path.GetFileNameWithoutExtension(scenePath).Substring("NeighborhoodPilot_".Length)+".json";
            var prior=JsonUtility.FromJson<PhysicalCourtReport>(File.ReadAllText(path));
            if(prior==null||prior.scene!=scenePath||string.IsNullOrEmpty(prior.sourceScene)||
                !prior.sourceScene.StartsWith(dir+"/CourtPilot_",StringComparison.Ordinal)||
                !File.Exists(prior.sourceScene)||InfillHash(prior.sourceScene)!=prior.sourceSha256||
                string.IsNullOrEmpty(prior.blockPlan)||!prior.blockPlan.StartsWith(dir+"/NeighborhoodPlan_",StringComparison.Ordinal)||
                !File.Exists(prior.blockPlan)||InfillHash(prior.blockPlan)!=prior.blockPlanSha256||
                prior.courts<1||prior.houses<2*prior.courts||prior.accessMeshes!=prior.courts+prior.houses||
                prior.builtHouses==null||prior.builtHouses.Count!=prior.houses||prior.builtBlocks==null||prior.builtBlocks.Count!=prior.courts||
                prior.probes<1||float.IsNaN(prior.maxGrade)||prior.maxGrade<0f||prior.maxGrade>.151f||
                float.IsNaN(prior.maxSeam)||prior.maxSeam<0f||prior.maxSeam>.02f||
                float.IsNaN(prior.maxFoundationRelief)||prior.maxFoundationRelief<0f||prior.maxFoundationRelief>PilotFoundationRelief||
                string.IsNullOrEmpty(prior.checkpoint))
                throw new InvalidOperationException("Matching V8.5 physical NeighborhoodReport and source evidence required.");
            earlier=ReadPriorCourtReport(prior.sourceScene,dir);
            if(prior.fingerprint!=earlier.fingerprint||prior.priorHouses!=earlier.houses||prior.priorCourts!=earlier.courts||
                prior.priorAccessMeshes!=earlier.accessMeshes||prior.totalBuildings!=prior.originalBuildings+prior.existingInfill+earlier.houses+prior.houses)
                throw new InvalidOperationException("V8.4/V8.5 physical report chain differs.");
            var plan=JsonUtility.FromJson<UrbanBlockReport>(File.ReadAllText(prior.blockPlan));
            if(plan==null||plan.modelPolicy!="neighborhood-v1"||plan.sourceScene!=prior.sourceScene||plan.sourceSha256!=prior.sourceSha256||
                plan.fingerprint!=prior.fingerprint||plan.priorHouses!=earlier.houses||plan.priorCourts!=earlier.courts||
                plan.proposedHouses!=prior.houses||plan.proposedCourts!=prior.courts||plan.blocks==null||
                !plan.blocks.Where(x=>x.proposal!=null&&x.proposal.houses.Count>0).Select(x=>x.number).SequenceEqual(prior.builtBlocks)||
                !plan.blocks.Where(x=>x.proposal!=null&&x.proposal.houses.Count>0).SelectMany(x=>x.proposal.houses)
                    .Select(h=>JsonUtility.ToJson(h)).SequenceEqual(prior.builtHouses.Select(h=>JsonUtility.ToJson(h))))
                throw new InvalidOperationException("V8.5 accepted neighborhood plan differs from built report.");
            return prior;
        }

        private static Transform[] VerifyAllPriorCourtRoots(Transform root,PhysicalCourtReport prior,PhysicalCourtReport earlier,InfillReport infill,int roads)
        {
            if(earlier==null)return VerifyPriorCourtRoots(root,prior,infill,roads);
            return VerifyPriorCourtRoots(root,earlier,infill,roads).Concat(VerifyPriorCourtRoots(root,prior,infill,roads,true)).ToArray();
        }
    }
}

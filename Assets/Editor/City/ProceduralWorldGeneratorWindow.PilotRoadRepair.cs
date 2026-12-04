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
        private const float CurbClipRadius=16f,CurbClipMinArea=.0001f;
        [Serializable] private sealed class CurbRepairItem
        {
            public string road,mesh;
            public List<string> nodes=new List<string>();
            public float removedSurfaceArea;
            public int changedTriangles;
        }
        [Serializable] private sealed class RoadGapCandidate
        {
            public string node,road,targetRoad,targetStart,targetEnd;
            public Vector3 start,target;
            public float centerlineDistance,estimatedAsphaltGap,facingDot,heightDifference;
            public bool boundaryTerminal;
        }
        [Serializable] private sealed class RoadRepairReport
        {
            public string sourceScene,sourceSha256,scene,sceneSha256,limitation;
            public int roads,degreeTwoNodes,changedSidewalks,changedTriangles,retainedBuildings,retainedProps,retainedAccessMeshes,protectedConflicts;
            public float removedSurfaceArea;
            public List<CurbRepairItem> repairs=new List<CurbRepairItem>();
            public List<RoadGapCandidate> gaps=new List<RoadGapCandidate>();
            // Optional V9.1d continuation; old V9.1a reports remain readable.
            public string parentRepairScene,parentRepairSceneSha256,parentRepairReport,parentRepairReportSha256,parentGapReport,parentGapReportSha256;
            public int continuityNodes,continuityAsphaltTriangles,continuitySidewalkTriangles,continuityClippedTriangles,continuityProbes;
            public float continuityRemovedArea;
            public List<JunctionMeshProof> continuityMeshes=new List<JunctionMeshProof>();
            public List<JunctionSurfaceProof> continuitySurfaces=new List<JunctionSurfaceProof>();
        }
        private struct CurbVertex
        {
            public Vector3 p,n;
            public Vector2 uv;
            public static CurbVertex Lerp(CurbVertex a,CurbVertex b,float t)=>new CurbVertex{
                p=Vector3.LerpUnclamped(a.p,b.p,t),n=Vector3.LerpUnclamped(a.n,b.n,t).normalized,uv=Vector2.LerpUnclamped(a.uv,b.uv,t)};
        }
        private sealed class CurbCutter
        {
            public Vector3 a,b,c,normal,nodePosition;
            public Rect bounds;
            public string node;
        }
        private sealed class CurbEdit
        {
            public MeshFilter filter;
            public MeshCollider collider;
            public Mesh original,replacement;
            public CurbRepairItem info;
        }
        private static float CurbCross(Vector2 a,Vector2 b)=>a.x*b.y-a.y*b.x;
        private static float CurbArea(List<CurbVertex> p)
        {
            float area=0;
            for(int i=1;i+1<p.Count;i++)area+=Vector3.Cross(p[i].p-p[0].p,p[i+1].p-p[0].p).magnitude*.5f;
            return area;
        }
        private static List<CurbVertex> CurbHalf(List<CurbVertex> polygon,Vector2 a,Vector2 b,bool inside)
        {
            var result=new List<CurbVertex>();var d=(b-a).normalized;
            float Signed(CurbVertex v)=>CurbCross(d,PilotXZ(v.p)-a);
            for(int i=0;i<polygon.Count;i++)
            {
                var u=polygon[i];var v=polygon[(i+1)%polygon.Count];
                float x=Signed(u),y=Signed(v);
                bool ix=inside?x>=0:x<=0,iy=inside?y>=0:y<=0;
                if(ix)result.Add(u);
                if(ix!=iy&&Mathf.Abs(x-y)>1e-9f)result.Add(CurbVertex.Lerp(u,v,Mathf.Clamp01(x/(x-y))));
            }
            return result;
        }
        // Exact convex triangle subtraction in XZ, preserving 3D surface
        // interpolation. Do not erase a shared zero-width curb seam.
        private static bool CurbSubtract(List<CurbVertex> polygon,CurbCutter cut,out List<List<CurbVertex>> outside,
            out List<CurbVertex> removed)
        {
            outside=new List<List<CurbVertex>>();removed=null;
            if(!InfillTouch(PilotBox(polygon.Select(x=>PilotXZ(x.p))),cut.bounds))return false;
            var inner=polygon;
            var corners=new[]{PilotXZ(cut.a),PilotXZ(cut.b),PilotXZ(cut.c)};
            for(int i=0;i<3;i++)
            {
                Vector2 a=corners[i],b=corners[(i+1)%3],d=(b-a).normalized;
                // A face lying entirely on the cutter boundary is not an intrusion.
                if(inner.All(v=>Mathf.Abs(CurbCross(d,PilotXZ(v.p)-a))<.0005f))return false;
                var part=CurbHalf(inner,a,b,false);
                if(part.Count>=3&&CurbArea(part)>1e-7f)outside.Add(part);
                inner=CurbHalf(inner,a,b,true);
                if(inner.Count<3||CurbArea(inner)<CurbClipMinArea)return false;
            }
            foreach(var v in inner)
            {
                float y=cut.a.y-(cut.normal.x*(v.p.x-cut.a.x)+cut.normal.z*(v.p.z-cut.a.z))/cut.normal.y;
                // No cutting stacked roads, distant surfaces or outside the local junction.
                if(Mathf.Abs(v.p.y-y)>.45f||Vector2.Distance(PilotXZ(v.p),PilotXZ(cut.nodePosition))>CurbClipRadius)
                    return false;
            }
            float original=CurbArea(polygon),kept=outside.Sum(CurbArea),lost=CurbArea(inner);
            if(Mathf.Abs(original-kept-lost)>Mathf.Max(.002f,original*.002f))
                throw new InvalidOperationException("Curb clipping area conservation failed.");
            removed=inner;return true;
        }
        // Junction-only clipping: partition the overlap by the actual height
        // band and local radius rather than rejecting an entire mixed fragment.
        // Signed distances use double precision relative to the cutter.
        private static List<CurbVertex> CurbHalfPrecise(List<CurbVertex> polygon,Func<Vector3,double> signed,bool inside)
        {
            var result=new List<CurbVertex>();
            for(int i=0;i<polygon.Count;i++)
            {
                var a=polygon[i];var b=polygon[(i+1)%polygon.Count];
                double x=signed(a.p),y=signed(b.p);
                bool ia=inside?x>=0:x<=0,ib=inside?y>=0:y<=0;
                if(ia)result.Add(a);
                if(ia!=ib&&Math.Abs(x-y)>1e-15)
                {
                    double t=Math.Max(0d,Math.Min(1d,x/(x-y)));
                    var v=CurbVertex.Lerp(a,b,(float)t);
                    v.p=new Vector3((float)(a.p.x+((double)b.p.x-a.p.x)*t),
                        (float)(a.p.y+((double)b.p.y-a.p.y)*t),
                        (float)(a.p.z+((double)b.p.z-a.p.z)*t));
                    result.Add(v);
                }
            }
            return result;
        }
        private static bool CurbSubtractJunction(List<CurbVertex> polygon,CurbCutter cut,
            out List<List<CurbVertex>> outside,out List<CurbVertex> removed)
        {
            outside=new List<List<CurbVertex>>();removed=null;
            if(!InfillTouch(PilotBox(polygon.Select(x=>PilotXZ(x.p))),cut.bounds))return false;
            var inner=polygon;var kept=new List<List<CurbVertex>>();
            bool Partition(Func<Vector3,double> signed)
            {
                // A coplanar face belongs to the retained inside partition
                // only; avoid duplicating its entire area on both sides.
                if(inner.All(v=>signed(v.p)>=0d))return true;
                var part=CurbHalfPrecise(inner,signed,false);
                if(part.Count>=3&&CurbArea(part)>1e-7f)kept.Add(part);
                inner=CurbHalfPrecise(inner,signed,true);
                return inner.Count>=3&&CurbArea(inner)>=CurbClipMinArea;
            }
            var corners=new[]{cut.a,cut.b,cut.c};
            for(int i=0;i<3;i++)
            {
                Vector3 a=corners[i],b=corners[(i+1)%3];
                double dx=(double)b.x-a.x,dz=(double)b.z-a.z;
                double length=Math.Sqrt(dx*dx+dz*dz);
                if(length<1e-9)return false;
                double Signed(Vector3 q)=>(dx*((double)q.z-a.z)-dz*((double)q.x-a.x))/length;
                // Preserve a genuine shared edge/skirt, as in the old guard.
                if(inner.All(v=>Math.Abs(Signed(v.p))<.0005d))return false;
                if(!Partition(Signed))return false;
            }
            double Height(Vector3 q)=>(double)q.y-cut.a.y+
                ((double)cut.normal.x*((double)q.x-cut.a.x)+(double)cut.normal.z*((double)q.z-cut.a.z))/cut.normal.y;
            if(!Partition(q=>.449999d-Height(q))||!Partition(q=>.449999d+Height(q)))return false;
            // Only when needed, clip against an inscribed local polygon.
            // It never extends the old 16m radius. The legacy residual test
            // remains mandatory as well, including for the narrow annulus.
            double DistanceSquared(Vector3 q)
            {
                double x=(double)q.x-cut.nodePosition.x,z=(double)q.z-cut.nodePosition.z;
                return x*x+z*z;
            }
            if(inner.Any(v=>DistanceSquared(v.p)>CurbClipRadius*CurbClipRadius))
            {
                const int sides=128;
                double apothem=CurbClipRadius*Math.Cos(Math.PI/sides);
                for(int i=0;i<sides;i++)
                {
                    double angle=(i+.5d)*2d*Math.PI/sides,nx=Math.Cos(angle),nz=Math.Sin(angle);
                    if(!Partition(q=>apothem-nx*((double)q.x-cut.nodePosition.x)-nz*((double)q.z-cut.nodePosition.z)))return false;
                }
            }
            // Float mesh serialization must not move removal outside the old
            // eligibility limits. The legacy path can still handle a fragment
            // that qualifies under its exact original tests.
            foreach(var v in inner)
                if(Math.Abs(Height(v.p))>.45d||DistanceSquared(v.p)>CurbClipRadius*CurbClipRadius)
                    return false;
            float original=CurbArea(polygon),lost=CurbArea(inner),retained=kept.Sum(CurbArea);
            if(Mathf.Abs(original-lost-retained)>Mathf.Max(.002f,original*.002f))
                throw new InvalidOperationException("Junction curb clipping area conservation failed.");
            outside=kept;removed=inner;return true;
        }
        private static bool CurbSubtractForSurface(List<CurbVertex> polygon,CurbCutter cut,bool junction,
            out List<List<CurbVertex>> outside,out List<CurbVertex> removed)
        {
            if(junction&&CurbSubtractJunction(polygon,cut,out outside,out removed))return true;
            return CurbSubtract(polygon,cut,out outside,out removed);
        }
        private static List<CurbCutter> CurbCutters(SplineRoad road,RoadIntersection node)
        {
            var other=node.connectedRoads.Single(x=>x!=road);
            return JunctionCutters(other.transform.Find("Asphalt"),node);
        }
        private static List<CurbCutter> JunctionCutters(Transform a,RoadIntersection node)
        {
            var f=a?.GetComponent<MeshFilter>();var c=a?.GetComponent<MeshCollider>();
            if(f==null||c==null||!c.enabled||c.sharedMesh==null||c.sharedMesh!=f.sharedMesh)
                throw new InvalidOperationException("Missing adjacent road surface at "+node.name);
            Vector3[] vs=f.sharedMesh.vertices.Select(v=>f.transform.TransformPoint(v)).ToArray();
            var ts=f.sharedMesh.triangles;var result=new List<CurbCutter>();
            var center=PilotXZ(node.transform.position);
            var region=new Rect(center.x-CurbClipRadius,center.y-CurbClipRadius,2*CurbClipRadius,2*CurbClipRadius);
            for(int i=0;i<ts.Length;i+=3)
            {
                Vector3 x=vs[ts[i]],y=vs[ts[i+1]],z=vs[ts[i+2]];
                var n=Vector3.Cross(y-x,z-x);
                // Only upwards asphalt surfaces, not skirts/end caps.
                if(n.sqrMagnitude<1e-10f||n.normalized.y<.5f)continue;
                var bounds=PilotBox(new[]{PilotXZ(x),PilotXZ(y),PilotXZ(z)});
                if(!InfillTouch(bounds,region))continue;
                if(CurbCross(PilotXZ(y-x),PilotXZ(z-x))<0){var swap=y;y=z;z=swap;}
                result.Add(new CurbCutter{a=x,b=y,c=z,normal=n,node=node.name,nodePosition=node.transform.position,bounds=bounds});
            }
            return result;
        }
        private static CurbEdit PlanCurbEdit(SplineRoad road,List<Rect> protectedPaths,RoadRepairReport report)
        {
            var nodes=new[]{road.startIntersection,road.endIntersection}.Where(n=>n!=null&&n.connectedRoads.Count==2).Distinct().ToArray();
            if(nodes.Length==0)return null;
            var cuts=nodes.SelectMany(n=>CurbCutters(road,n)).ToArray();
            return PlanCurbSurface(road.transform.Find("Sidewalks"),road.name,cuts,protectedPaths,report);
        }
        private static CurbEdit PlanCurbSurface(Transform t,string label,CurbCutter[] cuts,List<Rect> protectedPaths,RoadRepairReport report,bool junction=false)
        {
            if(cuts.Length==0)return null;
            var f=t?.GetComponent<MeshFilter>();var c=t?.GetComponent<MeshCollider>();
            if(f==null||c==null||!c.enabled||c.sharedMesh==null||f.sharedMesh!=c.sharedMesh)
                throw new InvalidOperationException("Missing matching sidewalk collider: "+label);
            var mesh=f.sharedMesh;
            var vertices=mesh.vertices.ToList();var normals=mesh.normals.ToList();var uv=mesh.uv.ToList();
            if(mesh.subMeshCount!=1||vertices.Count!=normals.Count||vertices.Count!=uv.Count)
                throw new InvalidOperationException("Unsupported pilot curb mesh layout: "+label);
            var indices=mesh.triangles.ToList();
            var info=new CurbRepairItem{road=label};
            var touched=new HashSet<string>();
            List<int> output=null;
            // Re-triangulation can expose a previously mixed fragment. Clean
            // actual emitted triangles before persisting any mesh. The old
            // degree-two path retains its original single-pass behavior.
            int maxPasses=junction?6:1;
            for(int pass=0;pass<maxPasses;pass++)
            {
                var world=vertices.Select(x=>t.TransformPoint(x)).ToArray();
                output=new List<int>();int changedThisPass=0;
                for(int i=0;i<indices.Count;i+=3)
                {
                    var polygon=new List<CurbVertex>();
                    for(int j=0;j<3;j++){int k=indices[i+j];polygon.Add(new CurbVertex{p=world[k],n=normals[k],uv=uv[k]});}
                    var fragments=new List<List<CurbVertex>>{polygon};bool changed=false;
                    var originalBounds=PilotBox(polygon.Select(x=>PilotXZ(x.p)));
                    foreach(var cut in cuts)
                    {
                        if(!InfillTouch(originalBounds,cut.bounds))continue;
                        var next=new List<List<CurbVertex>>();
                        foreach(var piece in fragments)
                        {
                            if(!CurbSubtractForSurface(piece,cut,junction,out var rest,out var removed)){next.Add(piece);continue;}
                            if(protectedPaths.Any(r=>InfillTouch(r,PilotBox(removed.Select(x=>PilotXZ(x.p))))))
                            {
                                report.protectedConflicts++;
                                throw new InvalidOperationException("Curb repair touches an existing physical pedestrian approach on "+label+
                                    " at "+cut.node+". No existing access will be cut.");
                            }
                            changed=true;touched.Add(cut.node);info.removedSurfaceArea+=CurbArea(removed);next.AddRange(rest);
                        }
                        fragments=next;
                        if(fragments.Count>256)throw new InvalidOperationException("Curb triangle fragmentation limit.");
                        if(fragments.Count==0)break;
                    }
                    if(!changed){output.Add(indices[i]);output.Add(indices[i+1]);output.Add(indices[i+2]);continue;}
                    changedThisPass++;
                    foreach(var piece in fragments)
                    {
                        int first=vertices.Count;
                        foreach(var v in piece){vertices.Add(t.InverseTransformPoint(v.p));normals.Add(v.n);uv.Add(v.uv);}
                        for(int j=1;j+1<piece.Count;j++)
                        {
                            if(Vector3.Cross(piece[j].p-piece[0].p,piece[j+1].p-piece[0].p).sqrMagnitude<1e-12f)continue;
                            output.Add(first);output.Add(first+j);output.Add(first+j+1);
                        }
                    }
                }
                info.changedTriangles+=changedThisPass;
                if(info.changedTriangles==0)return null;
                if(output.Count<3||vertices.Count>250000)throw new InvalidOperationException("Invalid repaired curb mesh size.");
                // Independently test both the old and junction-aware eligibility
                // on the exact float vertices that will be persisted.
                float residual=0f,maxResidual=0f;string residualNode="";
                for(int i=0;i<output.Count;i+=3)
                {
                    var polygon=new List<CurbVertex>();
                    for(int j=0;j<3;j++)polygon.Add(new CurbVertex{p=t.TransformPoint(vertices[output[i+j]])});
                    foreach(var cut in cuts)
                    {
                        float area=0f;
                        if(CurbSubtract(polygon,cut,out _,out var oldRemaining))area=CurbArea(oldRemaining);
                        if(junction&&CurbSubtractJunction(polygon,cut,out _,out var newRemaining))
                            area=Mathf.Max(area,CurbArea(newRemaining));
                        residual+=area;
                        if(area>maxResidual){maxResidual=area;residualNode=cut.node;}
                    }
                }
                if(maxResidual<=.002f&&(!junction||residual<=.002f))break;
                if(pass+1==maxPasses||changedThisPass==0)
                    throw new InvalidOperationException("Residual curb/asphalt overlap on "+label+" at "+residualNode+
                        "; max "+maxResidual.ToString("F6")+" m2, summed "+residual.ToString("F6")+" m2, passes "+(pass+1));
                indices=output;
            }
            info.nodes=touched.OrderBy(x=>x,StringComparer.Ordinal).ToList();
            var newMesh=new Mesh{name=mesh.name+" - V9.1a local curb repair"};
            try
            {
                if(vertices.Count>65535)newMesh.indexFormat=UnityEngine.Rendering.IndexFormat.UInt32;
                newMesh.SetVertices(vertices);newMesh.SetNormals(normals);newMesh.SetUVs(0,uv);newMesh.SetTriangles(output,0);
                newMesh.RecalculateBounds();
                return new CurbEdit{filter=f,collider=c,original=mesh,replacement=newMesh,info=info};
            }
            catch{Object.DestroyImmediate(newMesh);throw;}
        }
        private static void ApplyCurbEdit(CurbEdit e)
        {
            e.filter.sharedMesh=e.replacement;e.collider.sharedMesh=null;e.collider.sharedMesh=e.replacement;
            if(e.filter.sharedMesh!=e.collider.sharedMesh||!e.collider.enabled)
                throw new InvalidOperationException("Repaired curb mesh/collider mismatch.");
        }
        // Only new wide pilots. Old saved pilots, manual road tool and production
        // road generation remain unchanged. Called before original ray validation.
        private static void ApplyNewWideCurbRepair(SplineRoad[] roads)
        {
            var report=new RoadRepairReport();var edits=new List<CurbEdit>();
            try
            {
                foreach(var road in roads){var e=PlanCurbEdit(road,new List<Rect>(),report);if(e!=null)edits.Add(e);}
                foreach(var e in edits)ApplyCurbEdit(e);
                foreach(var e in edits)if(!AssetDatabase.Contains(e.original))Object.DestroyImmediate(e.original);
                Debug.Log("[ProceduralWorld] V9.1a wide bake degree-two curb correction: "+edits.Count+" sidewalks.");
            }
            catch
            {
                foreach(var e in edits)
                {
                    if(e.filter.sharedMesh==e.replacement){e.filter.sharedMesh=e.original;e.collider.sharedMesh=e.original;}
                    if(e.replacement!=null&&!AssetDatabase.Contains(e.replacement))Object.DestroyImmediate(e.replacement);
                }
                throw;
            }
        }
        private static List<RoadGapCandidate> FindRoadGaps(SplineRoad[] roads)
        {
            var result=new List<RoadGapCandidate>();
            foreach(var road in roads)
            foreach(bool start in new[]{true,false})
            {
                var node=start?road.startIntersection:road.endIntersection;
                if(node==null||node.connectedRoads.Count!=1)continue;
                var p=road.GetPoint(start?0f:1f);
                var tangent=PilotXZ(road.GetTangent(start?0f:1f)).normalized*(start?-1f:1f);
                if(tangent.sqrMagnitude<.99f)continue;
                RoadGapCandidate best=null;
                foreach(var target in roads)
                {
                    if(target==road||target.startIntersection==node||target.endIntersection==node)continue;
                    int count=target.ControlPointCount;
                    for(int k=1;k<count;k++)
                    {
                        Vector3 a=target.GetControlPoint(k-1),b=target.GetControlPoint(k);Vector2 d=PilotXZ(b-a);
                        if(d.sqrMagnitude<.00001f)continue;
                        float t=Mathf.Clamp01(Vector2.Dot(PilotXZ(p-a),d)/d.sqrMagnitude);
                        Vector3 q=Vector3.Lerp(a,b,t);Vector2 gap=PilotXZ(q-p);float distance=gap.magnitude;
                        if(distance<5f||distance>45f||Mathf.Abs(q.y-p.y)>.5f||Vector2.Dot(gap.normalized,tangent)<.5f||
                            (best!=null&&distance>=best.centerlineDistance))continue;
                        best=new RoadGapCandidate{node=node.name,road=road.name,targetRoad=target.name,targetStart=target.startIntersection.name,
                            targetEnd=target.endIntersection.name,start=p,target=q,centerlineDistance=distance,
                            estimatedAsphaltGap=Mathf.Max(0,distance-4.25f),facingDot=Vector2.Dot(gap.normalized,tangent),
                            heightDifference=q.y-p.y,boundaryTerminal=node.name.Contains("BoundaryTerminal")||node.name.Contains("OpenNode")};
                    }
                }
                if(best!=null)result.Add(best);
            }
            return result.OrderBy(x=>x.centerlineDistance).ThenBy(x=>x.node,StringComparer.Ordinal).ToList();
        }
        private static RoadRepairReport roadRepairPreview;
        private static int roadGapView=-1;
        [MenuItem("Tools/Delivery Driver/City/District Validation/Repair Wide Pilot Road Curbs and Inspect Gaps",false,21)]
        private static void RunWideRoadRepair()
        {
            try{BuildWideRoadRepair();}
            catch(OperationCanceledException){Debug.Log("[ProceduralWorld] V9.1a road repair cancelled.");}
            catch(Exception ex){Debug.LogError("[ProceduralWorld] V9.1a ROAD REPAIR BLOCKED: "+ex.Message);Debug.LogException(ex);}
            finally{EditorUtility.ClearProgressBar();}
        }
        private static void BuildWideRoadRepair()
        {
            var source=SceneManager.GetActiveScene();
            if(EditorApplication.isPlayingOrWillChangePlaymode||EditorApplication.isCompiling||PilotManualDriveWindow.HasLiveSession||
                PrefabStageUtility.GetCurrentPrefabStage()!=null||SceneManager.sceneCount!=1||source.isDirty)
                throw new InvalidOperationException("Open only the saved audited MixedUsePilot in Edit Mode.");
            Action verify=RequireWideDriveEvidence(source);
            string dir=Path.GetDirectoryName(source.path).Replace('\\','/');
            var root=source.GetRootGameObjects().Single(x=>x.name=="PW Physical Pilot - Neighborhood and Buildings");
            var roads=root.GetComponentsInChildren<SplineRoad>(false).OrderBy(x=>x.name,StringComparer.Ordinal).ToArray();
            var report=new RoadRepairReport{sourceScene=source.path,sourceSha256=InfillHash(source.path),roads=roads.Length,
                degreeTwoNodes=roads.SelectMany(r=>new[]{r.startIntersection,r.endIntersection}).Distinct().Count(n=>n.connectedRoads.Count==2),
                gaps=FindRoadGaps(roads),limitation="Local same-level degree-two curb triangle subtraction only. Asphalt, markings and road graph unchanged. Gap candidates are geometric leads, not missing roads or approved connections. No driving proof."};
            var shops=ReadDistrictMixed(source,dir,out _,out _);
            report.retainedBuildings=shops.totalBuildings;report.retainedProps=shops.retainedProps;
            var pathNames=new[]{"Pedestrian approaches - verified local mesh","V8.2 Supplemental pedestrian approaches",
                "V8.4 Physical court axes and branches","V8.5 Neighborhood pedestrian axes and branches","V8.6 Oriented urban pedestrian axes and branches",
                "V8.7 Direct residential court links","V8.9 Mixed use pedestrian approaches"};
            List<Rect> Protected(GameObject r)
            {
                var result=new List<Rect>();
                foreach(var name in pathNames)
                {
                    var t=r.transform.Find(name);if(t==null)throw new InvalidOperationException("Missing protected path group "+name);
                    foreach(Transform child in t)result.Add(InfillPad(InfillBounds(DistrictPath(child).bounds),.05f));
                }
                return result;
            }
            var protection=Protected(root);report.retainedAccessMeshes=protection.Count;
            string suffix=DateTime.UtcNow.ToString("yyyyMMdd_HHmmss")+"_"+Guid.NewGuid().ToString("N").Substring(0,8);
            string dest=dir+"/RoadRepairPilot_"+suffix+".unity",folder=dir+"/RoadRepairAssets_"+suffix,json=dir+"/RoadRepairReport_"+suffix+".json";
            roadRepairPreview=report;roadGapView=-1;
            // Report geometric leads even if no curb can safely be changed.
            string diagnostic=dir+"/RoadGapReview_"+suffix+".json";
            File.WriteAllText(diagnostic,JsonUtility.ToJson(report,true));AssetDatabase.ImportAsset(diagnostic);
            Debug.Log("[ProceduralWorld] V9.1a ROAD GAP REVIEW: "+diagnostic+"; "+report.gaps.Count+" facing terminal candidates; graph unchanged. "+
                string.Join(" | ",report.gaps.Select(g=>g.node+" -> "+g.targetRoad+" "+g.centerlineDistance.ToString("F2")+"m")));
            if(!EditorUtility.DisplayDialog("Repair local road curbs?","Create a separate pilot and trim only sidewalks crossing adjacent asphalt at existing two-road nodes. No new road connections or old asset changes.",
                "Build separate scene","Cancel"))return;
            verify();
            Scene copy=default;bool owned=false,folderOwned=false,jsonOwned=false,saved=false;var edits=new List<CurbEdit>();
            try
            {
                if(!AssetDatabase.CopyAsset(source.path,dest))throw new InvalidOperationException("Could not copy audited district.");
                owned=true;copy=EditorSceneManager.OpenScene(dest,OpenSceneMode.Additive);
                if(copy==source||!copy.IsValid()||!copy.isLoaded||SceneManager.sceneCount!=2||!SceneManager.SetActiveScene(copy))
                    throw new InvalidOperationException("Invalid road repair scene copy.");
                Physics.SyncTransforms();
                var cr=copy.GetRootGameObjects().Single(x=>x.name==root.name);
                var rs=cr.GetComponentsInChildren<SplineRoad>(false).OrderBy(x=>x.name,StringComparer.Ordinal).ToArray();
                var protectedCopy=Protected(cr);
                if(rs.Length!=roads.Length||protectedCopy.Count!=report.retainedAccessMeshes)throw new InvalidOperationException("Copied scope differs.");
                var oldFilters=cr.GetComponentsInChildren<MeshFilter>(false).ToDictionary(f=>f,f=>f.sharedMesh);
                var oldColliders=cr.GetComponentsInChildren<Collider>(false).Where(c=>c.enabled).ToArray();
                var oldRoadState=rs.Select(r=>r.name+"|"+r.startIntersection.name+"|"+r.endIntersection.name+"|"+
                    string.Join(";",Enumerable.Range(0,r.ControlPointCount).Select(i=>r.GetControlPoint(i).ToString("F5")))).ToArray();
                for(int i=0;i<rs.Length;i++)
                {
                    if(EditorUtility.DisplayCancelableProgressBar("V9.1a local curb repair",rs[i].name,i/(float)rs.Length))throw new OperationCanceledException();
                    var e=PlanCurbEdit(rs[i],protectedCopy,report);
                    if(e!=null)edits.Add(e);
                }
                if(edits.Count==0)
                {
                    Debug.LogWarning("[ProceduralWorld] V9.1a ROAD REPAIR NONE: no measurable degree-two curb intrusion found. Inspect gap review; no scene produced.");
                    return;
                }
                if(string.IsNullOrEmpty(AssetDatabase.CreateFolder(dir,Path.GetFileName(folder))))throw new InvalidOperationException("Could not create road repair asset folder.");
                folderOwned=true;
                for(int i=0;i<edits.Count;i++)
                {
                    var e=edits[i];string path=folder+"/Sidewalk_"+i.ToString("D3")+".asset";
                    AssetDatabase.CreateAsset(e.replacement,path);AssetDatabase.SaveAssetIfDirty(e.replacement);
                    ApplyCurbEdit(e);e.info.mesh=path;report.repairs.Add(e.info);
                }
                Physics.SyncTransforms();
                if(oldFilters.Any(k=>k.Key.sharedMesh!=k.Value&&!edits.Any(e=>e.filter==k.Key&&e.replacement==k.Key.sharedMesh))||
                    oldColliders.Length!=cr.GetComponentsInChildren<Collider>(false).Count(c=>c.enabled)||
                    !oldRoadState.SequenceEqual(rs.Select(r=>r.name+"|"+r.startIntersection.name+"|"+r.endIntersection.name+"|"+
                        string.Join(";",Enumerable.Range(0,r.ControlPointCount).Select(i=>r.GetControlPoint(i).ToString("F5")))))||
                    Protected(cr).Count!=report.retainedAccessMeshes||
                    edits.Any(e=>!AssetDatabase.Contains(e.replacement)||e.collider.sharedMesh!=e.replacement))
                    throw new InvalidOperationException("Unexpected changed road or retained geometry.");
                foreach(var r in rs)
                {
                    var check=PlanCurbEdit(r,protectedCopy,new RoadRepairReport());
                    if(check==null)continue;
                    Object.DestroyImmediate(check.replacement);
                    if(check.info.removedSurfaceArea>.002f)throw new InvalidOperationException("Persisted curb overlap remains: "+r.name);
                }
                report.changedSidewalks=edits.Count;report.changedTriangles=edits.Sum(e=>e.info.changedTriangles);
                report.removedSurfaceArea=edits.Sum(e=>e.info.removedSurfaceArea);
                if(source.isDirty||InfillHash(source.path)!=report.sourceSha256)throw new InvalidOperationException("Source changed.");
                report.scene=dest;
                if(!EditorSceneManager.SaveScene(copy,dest))throw new InvalidOperationException("Road repair scene save failed.");
                report.sceneSha256=InfillHash(dest);
                jsonOwned=true;File.WriteAllText(json,JsonUtility.ToJson(report,true));AssetDatabase.ImportAsset(json);saved=true;
            }
            finally
            {
                bool clean=true;
                if(source.IsValid()&&source.isLoaded&&SceneManager.GetActiveScene()!=source)SceneManager.SetActiveScene(source);
                if(copy.IsValid()&&copy.isLoaded&&!EditorSceneManager.CloseScene(copy,true))clean=false;
                if(!saved)
                {
                    foreach(var e in edits)if(e.replacement!=null&&!AssetDatabase.Contains(e.replacement))Object.DestroyImmediate(e.replacement);
                    if(owned&&!AssetDatabase.DeleteAsset(dest))clean=false;
                    if(folderOwned&&!AssetDatabase.DeleteAsset(folder))clean=false;
                    if(jsonOwned&&File.Exists(json)&&!AssetDatabase.DeleteAsset(json))clean=false;
                }
                verify();
                if(!clean)throw new InvalidOperationException("Road repair rollback failed.");
            }
            Debug.Log("[ProceduralWorld] V9.1a LOCAL CURB REPAIR PASS: "+dest+"; sidewalks "+report.changedSidewalks+", triangles "+report.changedTriangles+
                ", removed surface "+report.removedSurfaceArea.ToString("F3")+" m2, retained buildings "+report.retainedBuildings+", props "+report.retainedProps+
                ", access meshes "+report.retainedAccessMeshes+", road gap leads "+report.gaps.Count+"; "+json+
                "; asphalt/graph/source unchanged. Not a driving PASS. Full Generate locked.");
            Selection.activeObject=AssetDatabase.LoadAssetAtPath<SceneAsset>(dest);
        }

        [MenuItem("Tools/Delivery Driver/City/District Validation/Next Wide Road Gap Review",false,22)]
        private static void NextWideRoadGapReview()
        {
            var scene=SceneManager.GetActiveScene();
            if(EditorApplication.isPlayingOrWillChangePlaymode||SceneManager.sceneCount!=1||scene.isDirty||roadRepairPreview==null||
                (scene.path!=roadRepairPreview.sourceScene&&scene.path!=roadRepairPreview.scene)||roadRepairPreview.gaps.Count==0)
            {Debug.LogWarning("Run the wide road repair/gap review first.");return;}
            var view=SceneView.lastActiveSceneView;if(view==null)return;
            roadGapView=(roadGapView+1)%roadRepairPreview.gaps.Count;
            var g=roadRepairPreview.gaps[roadGapView];view.drawGizmos=false;view.orthographic=true;
            view.LookAtDirect((g.start+g.target)*.5f,Quaternion.Euler(90,0,0),Mathf.Max(15f,g.centerlineDistance));
            view.Repaint();
            Debug.Log("[ProceduralWorld] V9.1a GAP "+(roadGapView+1)+"/"+roadRepairPreview.gaps.Count+": "+g.node+
                " / "+g.road+" -> "+g.targetRoad+", centerline "+g.centerlineDistance.ToString("F2")+"m, boundary terminal "+g.boundaryTerminal+
                "; "+g.start.ToString("F2")+" -> "+g.target.ToString("F2")+". Review only; no road added.");
        }
    }
}

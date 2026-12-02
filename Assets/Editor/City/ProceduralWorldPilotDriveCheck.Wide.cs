using System;
using System.Collections.Generic;
using System.Linq;
using TrafficSystem.Spline;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace DeliveryDriver.EditorTools
{
    internal static partial class ProceduralWorldPilotDriveCheck
    {
        private const string WideLoopMenu="Tools/Delivery Driver/City/Developer Diagnostics/Player and Physics/Run Wide District Minivan Closed Loop";
        private const string WideManualMenu="Tools/Delivery Driver/City/Open Wide District Manual Drive";

        [MenuItem(WideLoopMenu,false,19)]
        private static void RunWideDistrictLoop()
        {
            try{Check(dynamicTest:true,loopTest:true,wide:true);}
            catch(OperationCanceledException){Debug.Log("[ProceduralWorld] V9.1 wide loop cancelled; temporary objects removed.");}
            catch(Exception ex){Debug.LogError("[ProceduralWorld] V9.1 WIDE DRIVE BLOCKED: "+ex.Message);Debug.LogException(ex);}
            finally{EditorUtility.ClearProgressBar();}
        }

        [MenuItem(WideLoopMenu,true)]
        private static bool CanRunWideLoop()=>CanRun()&&!PilotManualDriveWindow.HasLiveSession;

        [MenuItem(WideManualMenu,false,20)]
        private static void RunWideDistrictManual()
        {
            if(PilotManualDriveWindow.HasLiveSession){PilotManualDriveWindow.FocusLiveSession();return;}
            try{Check(dynamicTest:true,manualTest:true,wide:true);}
            catch(OperationCanceledException){Debug.Log("[ProceduralWorld] V9.1 wide manual setup cancelled.");}
            catch(Exception ex){Debug.LogError("[ProceduralWorld] V9.1 WIDE MANUAL DRIVE BLOCKED: "+ex.Message);Debug.LogException(ex);}
            finally{EditorUtility.ClearProgressBar();}
        }

        [MenuItem(WideManualMenu,true)]
        private static bool CanRunWideManual()=>CanRun();

        // V9.2a is an Edit Mode preflight of the existing traffic APIs, not
        // a second graph, traffic simulation or permission to spawn NPCs.
        private const string WideTrafficAuditMenu="Tools/Delivery Driver/City/Audit Wide District Traffic Readiness";
        private const float TrafficProbeSpacing=1f;

        [MenuItem(WideTrafficAuditMenu,false,28)]
        private static void AuditWideTraffic()
        {
            try{AuditWideTrafficReadiness();}
            catch(OperationCanceledException){Debug.Log("[ProceduralWorld] V9.2a traffic readiness audit cancelled; no traffic spawned.");}
            catch(Exception ex){Debug.LogError("[ProceduralWorld] V9.2a TRAFFIC READINESS BLOCKED: "+ex.Message);Debug.LogException(ex);}
            finally{EditorUtility.ClearProgressBar();}
        }

        [MenuItem(WideTrafficAuditMenu,true)]
        private static bool CanAuditWideTraffic()=>CanRun()&&!PilotManualDriveWindow.HasLiveSession;

        private static bool TrafficFinite(float v)=>!float.IsNaN(v)&&!float.IsInfinity(v);
        private static bool TrafficFinite(Vector3 v)=>TrafficFinite(v.x)&&TrafficFinite(v.y)&&TrafficFinite(v.z);

        private static void AuditWideTrafficReadiness()
        {
            var scene=SceneManager.GetActiveScene();
            if(!CanAuditWideTraffic()||SceneManager.sceneCount!=1||scene.isDirty||
                !scene.name.StartsWith("RoadRepairPilot_",StringComparison.Ordinal))
                throw new InvalidOperationException("Open only the clean verified wide RoadRepairPilot in Edit Mode.");
            Action verify=ProceduralWorldGeneratorWindow.RequireWideDriveEvidence(scene);
            if(verify==null)throw new InvalidOperationException("Missing wide drive evidence.");
            verify();
            var root=scene.GetRootGameObjects().Single(o=>o.name=="PW Physical Pilot - Neighborhood and Buildings");
            var roads=root.GetComponentsInChildren<SplineRoad>(false).OrderBy(r=>r.name,StringComparer.Ordinal).ToArray();
            if(roads.Length<2||roads.Length>128||roads.Any(r=>!r.IsUsable||!TrafficFinite(r.GetTotalLength())||
                r.startIntersection==null||r.endIntersection==null||r.startIntersection==r.endIntersection||
                r.startIntersection.gameObject.scene!=scene||r.endIntersection.gameObject.scene!=scene||
                !TrafficFinite(r.laneWidth)||r.laneWidth<=0f))
                throw new InvalidOperationException("Invalid or unbounded saved traffic road graph.");
            var roadSet=new HashSet<SplineRoad>(roads);
            var nodes=roads.SelectMany(r=>new[]{r.startIntersection,r.endIntersection}).Distinct()
                .OrderBy(n=>n.name,StringComparer.Ordinal).ToArray();
            foreach(var node in nodes)
            {
                var expected=roads.Where(r=>r.startIntersection==node||r.endIntersection==node).ToArray();
                if(node.connectedRoads==null||node.connectedRoads.Count!=expected.Length||
                    !new HashSet<SplineRoad>(node.connectedRoads).SetEquals(expected))
                    throw new InvalidOperationException("Serialized traffic adjacency differs at "+node.name+". Do not refresh or repair the source in this audit.");
            }
            var visualRoot=root.transform.Find("Roads and junction visuals");
            if(visualRoot==null)throw new InvalidOperationException("Missing audited road visuals.");
            var asphalt=visualRoot.GetComponentsInChildren<MeshCollider>(false).Where(c=>c.enabled&&!c.isTrigger&&
                c.name=="Asphalt"&&c.gameObject.layer==LayerMask.NameToLayer("Road")&&c.sharedMesh!=null&&!c.convex).ToList();
            if(asphalt.Count<roads.Length)throw new InvalidOperationException("Missing audited asphalt colliders.");

            int laneProbes=0,laneMisses=0,badLanes=0,turns=0,turnProbes=0,turnMisses=0,badTurns=0;
            int routes=0,normalRoutes=0,repeatedRoutes=0,invalidRoutes=0,terminalRoutes=0,terminalRepeated=0;
            var laneIssues=new List<string>();
            var turnIssues=new List<string>();
            var routeExamples=new List<string>();
            // Probe lane center targets from exactly the API used by NpcSpawner
            // and NpcCarAgent. No vehicle width, clearance or driving claim.
            bool OnAsphalt(Vector3 p)=>TrafficFinite(p)&&AsphaltHeight(asphalt,p,out _);
            foreach(var road in roads)
            {
                if(EditorUtility.DisplayCancelableProgressBar("V9.2a traffic readiness","Lane targets: "+road.name,
                    .35f*Array.IndexOf(roads,road)/roads.Length))throw new OperationCanceledException();
                int steps=Mathf.CeilToInt(road.GetTotalLength()/TrafficProbeSpacing);
                if(steps<1||steps>10000||laneProbes+2*(steps+1)>100000)
                    throw new InvalidOperationException("Lane probe budget exceeded.");
                foreach(bool forward in new[]{true,false})
                {
                    int misses=0;Vector3 first=default;
                    for(int i=0;i<=steps;i++)
                    {
                        float t=road.DistanceToT(road.GetTotalLength()*i/steps);
                        Vector3 p=road.GetLanePosition(t,forward);
                        Vector3 tangent=road.GetTangent(t);
                        laneProbes++;
                        if(!TrafficFinite(t)||!TrafficFinite(tangent)||XZ(tangent).sqrMagnitude<.01f||!OnAsphalt(p))
                        {if(misses++==0)first=p;laneMisses++;}
                    }
                    if(misses>0){badLanes++;laneIssues.Add(road.name+(forward?" F":" R")+
                        ": "+misses+" missing/invalid targets, first "+first.ToString("F2"));}
                }
            }
            // Same quadratic target construction as the current NPC junction
            // approach; this samples its reference curve, not its actual swept body.
            foreach(var node in nodes)
            {
                var incident=node.connectedRoads.OrderBy(r=>r.name,StringComparer.Ordinal).ToArray();
                foreach(var incoming in incident)
                foreach(var outgoing in incident)
                {
                    if(incoming==outgoing)continue; // dead-end reversal is separate, not a normal turn
                    bool arriveForward=incoming.endIntersection==node,departForward=outgoing.startIntersection==node;
                    Vector3 exit=incoming.GetLanePosition(arriveForward?1f:0f,arriveForward);
                    Vector3 entry=outgoing.GetLanePosition(departForward?0f:1f,departForward);
                    Vector3 control=Vector3.Lerp(Vector3.Lerp(exit,entry,.5f),node.transform.position,.4f);
                    int misses=0;Vector3 first=default;turns++;
                    for(int i=0;i<=16;i++)
                    {
                        Vector3 p=BezierUtility.EvaluateQuadratic(exit,control,entry,i/16f);turnProbes++;
                        if(!OnAsphalt(p)){if(misses++==0)first=p;turnMisses++;}
                    }
                    if(misses>0){badTurns++;turnIssues.Add(node.name+": "+incoming.name+" -> "+outgoing.name+
                        "; "+misses+" missing targets, first "+first.ToString("F2"));}
                }
            }

            // Exercise the production directional overload, which depends
            // only on serialized connectedRoads, not a live singleton.
            // A repeated road is topologically traversable only by reversing;
            // NpcCarAgent currently suppresses repeats in its plannedRoute.
            foreach(var start in roads)
            {
                if(EditorUtility.DisplayCancelableProgressBar("V9.2a traffic readiness","Directional routing: "+start.name,
                    .35f+.65f*Array.IndexOf(roads,start)/roads.Length))throw new OperationCanceledException();
                foreach(var exit in new[]{start.startIntersection,start.endIntersection})
                foreach(var destination in roads)
                {
                    if(start==destination)continue;
                    routes++;
                    bool terminal=exit.connectedRoads.Count==1;
                    if(terminal)terminalRoutes++;
                    var path=SplinePathfinder.FindRoadPath(start,exit,destination);
                    bool valid=path!=null&&path.Count>=2&&path[0]==start&&path[path.Count-1]==destination;
                    var seen=new HashSet<SplineRoad>{start};
                    bool repeated=false;var current=exit;
                    if(valid)
                    {
                        for(int i=1;i<path.Count;i++)
                        {
                            var next=path[i];
                            if(next==null||!roadSet.Contains(next)){valid=false;break;}
                            if(!seen.Add(next))repeated=true;
                            if(next.startIntersection==current)current=next.endIntersection;
                            else if(next.endIntersection==current)current=next.startIntersection;
                            else{valid=false;break;}
                        }
                    }
                    if(!valid){invalidRoutes++;if(routeExamples.Count<12)routeExamples.Add("Invalid: "+start.name+" via "+exit.name+" -> "+destination.name);}
                    else if(repeated){repeatedRoutes++;if(terminal)terminalRepeated++;
                        if(routeExamples.Count<12&&!terminal)routeExamples.Add("Repeated road: "+start.name+" via "+exit.name+" -> "+destination.name);}
                    else normalRoutes++;
                }
            }
            verify();
            Debug.Log("[ProceduralWorld] V9.2a TRAFFIC GRAPH: "+scene.path+"; roads "+roads.Length+", nodes "+nodes.Length+
                ", dead ends "+nodes.Count(n=>n.connectedRoads.Count==1)+", stop-controlled nodes "+nodes.Count(n=>n.isStopSignControlled)+
                "; serialized adjacency matched; directed routes "+routes+", nonrepeating continuous "+normalRoutes+
                ", repeated-road "+repeatedRoutes+", invalid "+invalidRoutes+", terminal-exit routes "+terminalRoutes+
                ", terminal repeated "+terminalRepeated+". Existing SplinePathfinder; repeated routes require separate NPC reversal/route handling.");
            Debug.Log("[ProceduralWorld] V9.2a TRAFFIC LANE TARGETS: "+roads.Length*2+" directions, "+laneProbes+
                " probes, "+laneMisses+" misses, "+badLanes+" affected directions; quadratic reference turns "+turns+
                ", "+turnProbes+" probes, "+turnMisses+" misses, "+badTurns+" affected turns. Point samples only, not swept vehicle proof.");
            foreach(var line in laneIssues)Debug.LogWarning("[ProceduralWorld] V9.2a LANE ISSUE: "+line);
            foreach(var line in turnIssues)Debug.LogWarning("[ProceduralWorld] V9.2a TURN ISSUE: "+line);
            foreach(var line in routeExamples)Debug.LogWarning("[ProceduralWorld] V9.2a ROUTE EXAMPLE: "+line);
            bool issues=invalidRoutes>0||repeatedRoutes>0||laneMisses>0||turnMisses>0;
            Debug.Log("[ProceduralWorld] V9.2a TRAFFIC READINESS "+(issues?"REVIEW REQUIRED":"PREFLIGHT COMPLETE")+
                ": existing graph/lane/reference targets inspected; dead-end reversal, NPC physics, yielding, following and player interaction not certified. "+
                "No NPC spawned, no Play Mode, source unchanged. Full Generate locked.");
        }
    }
}

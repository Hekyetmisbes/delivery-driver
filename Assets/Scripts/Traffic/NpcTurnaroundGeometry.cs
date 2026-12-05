using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine.SceneManagement;
using UnityEngine;
using TrafficSystem.Spline;

namespace TrafficSystem
{
    /// <summary>
    /// Bounded forward/three-point geometry search shared by editor and future
    /// runtime callers. No wheel inputs, pose writes, route changes or automatic
    /// activation. The caller must supply a valid, conservative clearance check.
    /// Sampled geometry is not a dynamic or physical driving guarantee.
    /// </summary>
    public static class NpcTurnaroundGeometry
    {
        public sealed class SearchResult
        {
            public int Total { get; internal set; }
            public int GoalRejected { get; internal set; }
            public int AsphaltRejected { get; internal set; }
            public int OverlapRejected { get; internal set; }
            public int Passed { get; internal set; }
            public float Length { get; internal set; }
            public float GoalError { get; internal set; }
            public float HeadingError { get; internal set; }
            public float Steer { get; internal set; }
            public int Side { get; internal set; }
            public float[] Angles { get; internal set; }
            public string Description { get; internal set; }
        }

        private const float SampleStep=.20f;
        private static bool Finite(float value)=>!float.IsNaN(value)&&!float.IsInfinity(value);
        private static Vector2 XZ(Vector3 value)=>new Vector2(value.x,value.z);

        public static void AdvanceRearAxle(Vector3 heading,Vector3 right,Vector3 rear,float yaw,
            float signedDistance,float curvature,out Vector3 nextRear,out float nextYaw)
        {
            nextYaw=yaw+signedDistance*curvature;
            if(Mathf.Abs(curvature)<.00001f)
                nextRear=rear+signedDistance*(heading*Mathf.Cos(yaw)+right*Mathf.Sin(yaw));
            else
                nextRear=rear+heading*((Mathf.Sin(nextYaw)-Mathf.Sin(yaw))/curvature)+
                    right*((Mathf.Cos(yaw)-Mathf.Cos(nextYaw))/curvature);
        }

        // Read-only current-occupancy probe along the existing controller's
        // braking horizon, including the actual start and intermediate poses.
        // Speed is a caller-supplied magnitude, direction is signed travel,
        // steer is the signed wheel command (do not multiply direction again).
        // The existing editor controller uses .10 + v*.25 + v*v/4 and rejects
        // speeds above 1 m/s. These are not yet certified stopping distances.
        // No movement, prediction of foreign body motion or drive permission.
        public static bool CheckBrakingHorizon(Vector3 heading,Vector3 rear,float yaw,
            float speed,int direction,float steer,float wheelbase,Func<Vector3,float,int> checkPose,
            out int samplesChecked,out int rejection,out float horizon)
        {
            samplesChecked=0;rejection=-1;horizon=0f;
            if(checkPose==null||!Finite(heading.x)||!Finite(heading.y)||!Finite(heading.z)||
                Mathf.Abs(heading.y)>.001f||Mathf.Abs(heading.sqrMagnitude-1f)>.01f||
                !Finite(rear.x)||!Finite(rear.y)||!Finite(rear.z)||!Finite(yaw)||
                !Finite(speed)||speed<0f||speed>1f||(direction!=1&&direction!=-1)||
                !Finite(steer)||Mathf.Abs(steer)>35f||!Finite(wheelbase)||wheelbase<=.5f)
                return false;
            horizon=.10f+speed*.25f+speed*speed/4f;
            float curvature=Mathf.Tan(steer*Mathf.Deg2Rad)/wheelbase;
            if(!Finite(curvature))return false;
            var right=Vector3.Cross(Vector3.up,heading);
            int intervals=Mathf.Max(1,Mathf.CeilToInt(horizon/SampleStep));
            for(int i=0;i<=intervals;i++)
            {
                AdvanceRearAxle(heading,right,rear,yaw,horizon*i/intervals*direction,curvature,
                    out Vector3 sampleRear,out float sampleYaw);
                samplesChecked++;
                rejection=checkPose(sampleRear,sampleYaw);
                if(rejection!=0)return false;
            }
            return true;
        }

        // Recheck only the selected candidate, with the same arc math and
        // sample density as search. Current occupancy snapshot, not prediction.
        internal static bool RecheckSelected(SearchResult plan,Vector3 start,Vector3 heading,
            float wheelbase,float rearX,float rearZ,Func<Vector3,float,int> checkPose,
            out int samplesChecked,out int rejection)
        {
            samplesChecked=0;rejection=0;
            if(plan==null||plan.Passed<=0||plan.Angles==null||plan.Angles.Length!=3||
                !Finite(plan.Steer)||plan.Steer<=0f||(plan.Side!=1&&plan.Side!=-1))
                return false;
            Vector3 right=Vector3.Cross(Vector3.up,heading);
            Vector3 rear=start+right*rearX+heading*rearZ;
            float yaw=0f,k=Mathf.Tan(plan.Steer*Mathf.Deg2Rad)/wheelbase;
            if(!Finite(k)||k<=0f)return false;
            for(int i=0;i<3;i++)
            {
                float sign=i==1?-1f:1f;
                float dist=plan.Angles[i]*Mathf.Deg2Rad/k*sign;
                if(!Finite(dist)||plan.Angles[i]<0f||plan.Angles[i]>180f)return false;
                int samples=Mathf.Max(1,Mathf.CeilToInt(Mathf.Abs(dist)/SampleStep));
                for(int j=0;j<=samples;j++)
                {
                    AdvanceRearAxle(heading,right,rear,yaw,dist*j/samples,k*plan.Side*sign,
                        out Vector3 sampleRear,out float sampleYaw);
                    samplesChecked++;
                    rejection=checkPose(sampleRear,sampleYaw);
                    if(rejection!=0)return false;
                }
                AdvanceRearAxle(heading,right,rear,yaw,dist,k*plan.Side*sign,
                    out Vector3 nr,out float ny);
                rear=nr;yaw=ny;
            }
            return true;
        }

        // Recheck remaining phases from the actual stopped rear axle and yaw.
        // The original phase goals are absolute; never restart the whole turn.
        // Current occupancy only, synchronous and bounded by the three arcs.
        internal static bool RecheckRemaining(Vector3 heading,Vector3 rear,float yaw,
            float steer,int side,float wheelbase,float[] angles,int phase,Func<Vector3,float,int> checkPose,
            out int samplesChecked,out int rejection)
        {
            samplesChecked=0;rejection=-1;
            if(checkPose==null||phase<0||phase>2||angles==null||angles.Length!=3||
                (side!=1&&side!=-1)||!Finite(yaw)||!Finite(steer)||steer<=0f||steer>35f||
                !Finite(wheelbase)||wheelbase<=.5f||
                !Finite(heading.x)||!Finite(heading.y)||!Finite(heading.z)||
                Mathf.Abs(heading.y)>.001f||Mathf.Abs(heading.sqrMagnitude-1f)>.01f||
                !Finite(rear.x)||!Finite(rear.y)||!Finite(rear.z))return false;
            float k=Mathf.Tan(steer*Mathf.Deg2Rad)/wheelbase;
            if(!Finite(k)||k<=0f)return false;
            float goal=0f;
            for(int i=0;i<3;i++)
            {
                if(!Finite(angles[i])||angles[i]<=0f||angles[i]>180f)return false;
                goal+=angles[i];
            }
            if(Mathf.Abs(goal-180f)>.01f)return false;
            goal=0f;
            for(int i=0;i<phase;i++)goal+=angles[i];
            float progressed=side*yaw*Mathf.Rad2Deg-goal;
            // Only resume an interrupted driving phase, not a gear-change
            // stop or overshot phase. Keep the existing reference/deviation.
            if(progressed < -2f || angles[phase]-progressed<=.8f)return false;
            var right=Vector3.Cross(Vector3.up,heading);
            for(int i=phase;i<3;i++)
            {
                float remaining=i==phase?angles[i]-progressed:angles[i];
                float sign=i==1?-1f:1f;
                float dist=remaining*Mathf.Deg2Rad/k*sign;
                if(!Finite(dist)||Mathf.Abs(dist)>100f)return false;
                int intervals=Mathf.Max(1,Mathf.CeilToInt(Mathf.Abs(dist)/SampleStep));
                for(int j=0;j<=intervals;j++)
                {
                    AdvanceRearAxle(heading,right,rear,yaw,dist*j/intervals,k*side*sign,
                        out Vector3 sampleRear,out float sampleYaw);
                    samplesChecked++;
                    rejection=checkPose(sampleRear,sampleYaw);
                    if(rejection!=0)return false;
                }
                AdvanceRearAxle(heading,right,rear,yaw,dist,k*side*sign,out Vector3 next,out float nextYaw);
                rear=next;yaw=nextYaw;
            }
            return true;
        }

        // Cooperative, main-thread search. A work unit is one endpoint
        // evaluation or one sampled clearance callback. A callback is atomic;
        // elapsed budget is soft, checked between units, not a frame guarantee.
        // Keep road, vehicle and clearance inputs stable until completion;
        // a result is not permission to move and must be revalidated.
        public sealed class SearchSession : IDisposable
        {
            private IEnumerator<int> work;
            private SearchResult pending;
            private bool advancing;
            public SearchResult Result { get; private set; }
            public bool IsComplete => Result!=null;
            public bool IsCancelled { get; private set; }
            public long WorkUnits { get; private set; }
            public int LastSliceUnits { get; private set; }
            public double LastSliceMilliseconds { get; private set; }

            internal void SetWork(IEnumerator<int> iterator) { work=iterator; }
            internal void SetPending(SearchResult result) { pending=result; }

            public int Advance(int maxWorkUnits,double softMilliseconds)
            {
                if(maxWorkUnits<=0||double.IsNaN(softMilliseconds)||softMilliseconds<=0)
                    throw new ArgumentOutOfRangeException("Invalid search slice budget.");
                if(advancing||IsCancelled)throw new InvalidOperationException("Search is advancing or cancelled.");
                LastSliceUnits=0;LastSliceMilliseconds=0;
                if(IsComplete)return 0;
                if(work==null)throw new InvalidOperationException("Search not initialized.");
                var clock=System.Diagnostics.Stopwatch.StartNew();
                advancing=true;
                try
                {
                    do
                    {
                        if(!work.MoveNext())
                        {
                            work.Dispose();work=null;
                            if(pending==null)throw new InvalidOperationException("Search completed without accounting.");
                            Result=pending;pending=null;
                            break;
                        }
                        LastSliceUnits++;WorkUnits++;
                    }
                    while(LastSliceUnits<maxWorkUnits&&clock.Elapsed.TotalMilliseconds<softMilliseconds);
                    return LastSliceUnits;
                }
                catch
                {
                    CancelInternal();
                    throw;
                }
                finally
                {
                    LastSliceMilliseconds=clock.Elapsed.TotalMilliseconds;
                    advancing=false;
                }
            }

            private void CancelInternal()
            {
                if(IsComplete)return;
                IsCancelled=true;pending=null;
                if(work!=null){work.Dispose();work=null;}
            }
            public void Dispose()
            {
                if(advancing)throw new InvalidOperationException("Cannot cancel within a search callback.");
                CancelInternal();
            }
        }

        // Clearance contract: 0 accepted, 1 asphalt/height rejected,
        // 2 overlap rejected. The caller owns the scene query and footprint.
        public static SearchSession BeginSearch(SplineRoad road,bool forward,Vector3 start,Vector3 heading,
            float wheelbase,float rearX,float rearZ,float maxSteer,float remaining,
            Func<Vector3,float,int> CheckPose,Action<int,int> progress=null)
        {
            var session=new SearchSession();
            session.SetWork(SearchWork(road,forward,start,heading,wheelbase,rearX,rearZ,maxSteer,remaining,
                CheckPose,progress,session.SetPending).GetEnumerator());
            return session;
        }

        // Existing synchronous API uses exactly the same work iterator.
        public static SearchResult Search(SplineRoad road,bool forward,Vector3 start,Vector3 heading,
            float wheelbase,float rearX,float rearZ,float maxSteer,float remaining,
            Func<Vector3,float,int> CheckPose,Action<int,int> progress=null)
        {
            using(var session=BeginSearch(road,forward,start,heading,wheelbase,rearX,rearZ,maxSteer,remaining,CheckPose,progress))
            {
                while(!session.IsComplete)session.Advance(int.MaxValue,double.MaxValue);
                return session.Result;
            }
        }

        private static IEnumerable<int> SearchWork(SplineRoad road,bool forward,Vector3 start,Vector3 heading,
            float wheelbase,float rearX,float rearZ,float maxSteer,float remaining,
            Func<Vector3,float,int> CheckPose,Action<int,int> progress,Action<SearchResult> finish)
        {
            const float goalError=.60f, goalHeading=10f;
            if(road==null||!road.IsUsable||CheckPose==null||!Finite(wheelbase)||wheelbase<=.5f||
                !Finite(rearX)||Mathf.Abs(rearX)>.15f||!Finite(rearZ)||!Finite(maxSteer)||
                maxSteer<10f||maxSteer>55f||!Finite(remaining)||remaining<0f||
                !Finite(start.x)||!Finite(start.y)||!Finite(start.z)||
                !Finite(heading.x)||!Finite(heading.y)||!Finite(heading.z)||
                Mathf.Abs(heading.y)>.001f||Mathf.Abs(heading.sqrMagnitude-1f)>.01f)
                throw new ArgumentException("Invalid turnaround search input.");
            float length=road.GetTotalLength();
            if(!Finite(length)||length<=0f||remaining>length)
                throw new ArgumentException("Invalid turnaround road length/station.");
            Vector3 right=Vector3.Cross(Vector3.up,heading);
            Vector3 initialRear=start+right*rearX+heading*rearZ;
            int total=0,goalRejected=0,asphaltRejected=0,overlapRejected=0,passed=0;
            float best=float.PositiveInfinity,bestGoal=0f,bestHeading=0f;
            string bestDescription=null;
            float bestSteer=0f;int bestSide=0;float[] bestAngles=null;
            void Pose(Vector3 rear,float yaw,float signedDistance,float curvature,out Vector3 nextRear,out float nextYaw)
            {
                AdvanceRearAxle(heading,right,rear,yaw,signedDistance,curvature,out nextRear,out nextYaw);
            }
            Vector3 RootAt(Vector3 rear,float yaw)
            {
                Vector3 h=heading*Mathf.Cos(yaw)+right*Mathf.Sin(yaw);
                return rear-h*rearZ-Vector3.Cross(Vector3.up,h)*rearX;
            }
            IEnumerable<int> Evaluate(float steer,int side,float a,float b,float c)
            {
                total++;
                if(total%80==0)progress?.Invoke(total,passed);
                float k=Mathf.Tan(steer*Mathf.Deg2Rad)/wheelbase;
                float[] angles={a,b,c};
                float[] signed={1f,-1f,1f};
                Vector3 rear=initialRear;float yaw=0f;
                for(int i=0;i<3;i++)
                {
                    float dist=angles[i]*Mathf.Deg2Rad/k*signed[i];
                    Pose(rear,yaw,dist,k*side*signed[i],out Vector3 nr,out float ny);
                    rear=nr;yaw=ny;
                }
                Vector3 end=RootAt(rear,yaw);
                float t=road.GetClosestT(end),station=road.TToDistance(t);
                float rem=forward?length-station:station;
                Vector3 target=road.GetLanePosition(t,!forward);
                float error=Vector2.Distance(XZ(end),XZ(target));
                Vector3 targetHeading=road.GetTangent(t)*(forward?-1f:1f);
                float angle=Vector2.Angle(XZ(heading*Mathf.Cos(yaw)+right*Mathf.Sin(yaw)),XZ(targetHeading));
                if(rem<3f||rem>Mathf.Min(length-2f,remaining+12f)||error>goalError||angle>goalHeading)
                {goalRejected++;yield return 1;yield break;}
                yield return 1;
                rear=initialRear;yaw=0f;
                float path=0f;
                for(int i=0;i<3;i++)
                {
                    float dist=angles[i]*Mathf.Deg2Rad/k*signed[i];
                    int samples=Mathf.Max(1,Mathf.CeilToInt(Mathf.Abs(dist)/SampleStep));
                    for(int j=0;j<=samples;j++)
                    {
                        Pose(rear,yaw,dist*j/samples,k*side*signed[i],out Vector3 sampleRear,out float sampleYaw);
                        int check=CheckPose(sampleRear,sampleYaw);
                        if(check==1){asphaltRejected++;yield return 1;yield break;}
                        if(check==2){overlapRejected++;yield return 1;yield break;}
                        if(check!=0)throw new InvalidOperationException("Unknown turnaround clearance result.");
                        yield return 1;
                    }
                    Pose(rear,yaw,dist,k*side*signed[i],out Vector3 nr,out float ny);
                    rear=nr;yaw=ny;path+=Mathf.Abs(dist);
                }
                passed++;
                if(path<best)
                {
                    best=path;bestGoal=error;bestHeading=angle;
                    bestSteer=steer;bestSide=side;bestAngles=new[]{a,b,c};
                    bestDescription="steer "+steer.ToString("F1")+" deg, initial "+(side>0?"right":"left")+
                        ", forward/reverse/forward yaw "+a.ToString("F0")+"/"+b.ToString("F0")+"/"+c.ToString("F0")+
                        " deg, end remaining "+rem.ToString("F3")+" m";
                }
            }
            foreach(float steer in new[]{maxSteer,maxSteer*.8f,maxSteer*.6f})
            foreach(int side in new[]{-1,1})
            {
                foreach(int unit in Evaluate(steer,side,180f,0f,0f))yield return unit;
                for(int a=15;a<=100;a+=5)
                for(int c=15;c<=100;c+=5)
                {
                    int b=180-a-c;
                    if(b<15||b>150)continue;
                    foreach(int unit in Evaluate(steer,side,a,b,c))yield return unit;
                }
            }
            if(total!=goalRejected+asphaltRejected+overlapRejected+passed)
                throw new InvalidOperationException("Turnaround candidate accounting mismatch.");
            finish(new SearchResult
            {
                Total=total,GoalRejected=goalRejected,AsphaltRejected=asphaltRejected,
                OverlapRejected=overlapRejected,Passed=passed,Length=best,GoalError=bestGoal,
                HeadingError=bestHeading,Steer=bestSteer,Side=bestSide,Angles=bestAngles,Description=bestDescription
            });
        }
    }

    /// <summary>
    /// Captured active asphalt membership under an explicitly supplied road
    /// visuals root. No name-based global discovery or scene mutation.
    /// A changed membership, mesh reference or transform requires a new
    /// capture and a fresh search. In-place mesh edits need caller invalidation.
    /// Capture/IsCurrent are main-thread operations, not per-pose queries.
    /// </summary>
    public sealed class NpcTurnaroundSurfaceSource
    {
        private readonly Transform visualRoot;
        private readonly Scene scene;
        private readonly PhysicsScene physics;
        private readonly MeshCollider[] surfaces;
        private readonly Mesh[] meshes;
        private readonly Matrix4x4[] transforms;
        public int Count => surfaces.Length;

        private static MeshCollider[] Collect(Transform root)
        {
            if(root==null||!root.gameObject.activeInHierarchy||!root.gameObject.scene.IsValid()||
                !root.gameObject.scene.isLoaded||!root.gameObject.scene.GetPhysicsScene().IsValid())
                throw new ArgumentException("Expected an active road visuals root in a loaded scene.");
            int layer=LayerMask.NameToLayer("Road");
            if(layer<0)throw new InvalidOperationException("Road layer is missing.");
            var result=new List<MeshCollider>();
            foreach(var c in root.GetComponentsInChildren<MeshCollider>(false))
            {
                if(c==null||!c.enabled||c.name!="Asphalt"||c.gameObject.layer!=layer)continue;
                if(c.isTrigger||c.convex||c.sharedMesh==null||c.attachedRigidbody!=null||
                    c.gameObject.scene!=root.gameObject.scene)
                    throw new InvalidOperationException("Unsupported active asphalt collider under supplied road root.");
                result.Add(c);
            }
            if(result.Count==0)throw new InvalidOperationException("No active asphalt surfaces in supplied road root.");
            return result.ToArray();
        }

        private NpcTurnaroundSurfaceSource(Transform root)
        {
            surfaces=Collect(root);
            visualRoot=root;scene=root.gameObject.scene;physics=scene.GetPhysicsScene();
            meshes=new Mesh[surfaces.Length];transforms=new Matrix4x4[surfaces.Length];
            for(int i=0;i<surfaces.Length;i++)
            {
                meshes[i]=surfaces[i].sharedMesh;
                transforms[i]=surfaces[i].transform.localToWorldMatrix;
            }
        }

        public static NpcTurnaroundSurfaceSource Capture(Transform roadVisualRoot)
            =>new NpcTurnaroundSurfaceSource(roadVisualRoot);

        public bool IsCurrent()
        {
            if(visualRoot==null||visualRoot.gameObject.scene!=scene||!scene.IsValid()||
                !scene.isLoaded||!scene.GetPhysicsScene().Equals(physics))return false;
            try
            {
                var current=Collect(visualRoot);
                if(current.Length!=surfaces.Length||!new HashSet<MeshCollider>(surfaces).SetEquals(current))return false;
                for(int i=0;i<surfaces.Length;i++)
                {
                    var c=surfaces[i];
                    if(c==null||c.sharedMesh!=meshes[i]||!c.transform.localToWorldMatrix.Equals(transforms[i]))return false;
                }
                return true;
            }
            catch(ArgumentException){return false;}
            catch(InvalidOperationException){return false;}
        }

        public MeshCollider[] GetCurrentSurfaces()
        {
            if(!IsCurrent())throw new InvalidOperationException("Road surface capture is stale; recapture and restart planning.");
            return (MeshCollider[])surfaces.Clone();
        }
    }

    /// <summary>
    /// Owns one cooperative plan, checking the held agent, current road
    /// geometry and captured asphalt source before/after each slice and
    /// before exposing a completed result. No actuation or reservation.
    /// Caller must explicitly invalidate for in-place mesh or other world
    /// revisions that the point-in-time surface snapshot cannot observe.
    /// </summary>
    public sealed class NpcTurnaroundPlanningSession : IDisposable
    {
        private readonly NpcTurnaroundGeometry.SearchSession search;
        private readonly Func<bool> valid;
        private readonly NpcTurnaroundClearance clearance;
        private readonly Vector3 start,heading;
        private bool disposed;
        public bool IsInvalidated { get; private set; }
        public long WorkUnits => search.WorkUnits;
        public double LastSliceMilliseconds { get; private set; }

        private NpcTurnaroundPlanningSession(NpcTurnaroundGeometry.SearchSession search,Func<bool> valid,
            NpcTurnaroundClearance clearance,Vector3 start,Vector3 heading)
        {
            this.search=search;this.valid=valid;this.clearance=clearance;this.start=start;this.heading=heading;
        }

        public static NpcTurnaroundPlanningSession Begin(NpcCarAgent agent,NpcTurnaroundSurfaceSource source,
            BoxCollider body,WheelCollider[] wheels) => Begin(agent,source,body,wheels,false);

        // Explicit reservation-bound search. The caller still owns the
        // reservation and must cancel it on pre-motion failure/abandonment.
        // Disposing a stale session must never release a newer grant.
        public static NpcTurnaroundPlanningSession BeginReserved(NpcCarAgent agent,NpcTurnaroundSurfaceSource source,
            BoxCollider body,WheelCollider[] wheels) => Begin(agent,source,body,wheels,true);

        private static NpcTurnaroundPlanningSession Begin(NpcCarAgent agent,NpcTurnaroundSurfaceSource source,
            BoxCollider body,WheelCollider[] wheels,bool reserved)
        {
            if(agent==null||source==null||body==null||wheels==null)
                throw new ArgumentException("Missing turnaround planning input.");
            var held=reserved?agent.CaptureReservedTurnaroundPlanningGuard():agent.CaptureTurnaroundPlanningGuard();
            var rb=agent.GetComponent<Rigidbody>();
            var road=agent.CurrentRoad;
            var forward=agent.IsDrivingForwardOnRoad;
            var points=road.GetAllControlPoints();
            float laneWidth=road.laneWidth;
            var from=road.startIntersection;var to=road.endIntersection;
            var roadScene=road.gameObject.scene;
            var roadMatrix=road.transform.localToWorldMatrix;
            var bodyCenter=body.center;var bodySize=body.size;
            var wheelCopy=(WheelCollider[])wheels.Clone();
            var surfaces=source.GetCurrentSurfaces();
            if(roadScene!=agent.gameObject.scene||surfaces.Any(c=>c.gameObject.scene!=roadScene))
                throw new InvalidOperationException("Planning requires one explicit road/vehicle surface scene.");
            var start=rb.position;
            var heading=Vector3.ProjectOnPlane(rb.rotation*Vector3.forward,Vector3.up).normalized;
            float station=road.TToDistance(road.GetClosestT(start));
            float remaining=forward?road.GetTotalLength()-station:station;
            var clearance=new NpcTurnaroundClearance(roadScene.GetPhysicsScene(),rb,body,wheelCopy,surfaces,start,heading);
            var wheelCenters=wheelCopy.Select(w=>rb.transform.InverseTransformPoint(w.transform.TransformPoint(w.center))).ToArray();
            var wheelRadii=wheelCopy.Select(w=>w.radius).ToArray();
            var wheelScales=wheelCopy.Select(w=>w.transform.lossyScale).ToArray();
            bool Valid()
            {
                if(!held()||!source.IsCurrent()||road==null||road.gameObject.scene!=roadScene||
                    agent.gameObject.scene!=roadScene||rb.isKinematic||
                    road.laneWidth!=laneWidth||road.startIntersection!=from||road.endIntersection!=to||
                    !road.transform.localToWorldMatrix.Equals(roadMatrix)||road.ControlPointCount!=points.Count||
                    body==null||!body.enabled||body.isTrigger||body.attachedRigidbody!=rb||body.transform!=rb.transform||
                    !body.center.Equals(bodyCenter)||!body.size.Equals(bodySize)||
                    (body.transform.lossyScale-Vector3.one).sqrMagnitude>.000001f)return false;
                for(int i=0;i<points.Count;i++)if(!road.GetControlPoint(i).Equals(points[i]))return false;
                for(int i=0;i<wheelCopy.Length;i++)
                {
                    var w=wheelCopy[i];
                    if(w==null||!w.enabled||!w.gameObject.activeInHierarchy||w.attachedRigidbody!=rb||
                        w.radius!=wheelRadii[i]||!w.transform.lossyScale.Equals(wheelScales[i])||
                        !(Vector3.Distance(rb.transform.InverseTransformPoint(w.transform.TransformPoint(w.center)),wheelCenters[i])<=.001f))
                        return false;
                }
                return true;
            }
            if(!Valid())throw new InvalidOperationException("Turnaround planning input changed during capture.");
            var work=NpcTurnaroundGeometry.BeginSearch(road,forward,start,heading,clearance.Wheelbase,
                clearance.RearX,clearance.RearZ,agent.TurnaroundPlanningMaxSteer,remaining,clearance.CheckPose);
            return new NpcTurnaroundPlanningSession(work,Valid,clearance,start,heading);
        }

        private bool CheckCurrent()
        {
            if(disposed||IsInvalidated)return false;
            try
            {
                if(valid())return true;
                Invalidate();
                return false;
            }
            catch
            {
                Invalidate();
                throw;
            }
        }

        public int Advance(int maxWorkUnits,double softMilliseconds)
        {
            var clock=System.Diagnostics.Stopwatch.StartNew();
            try
            {
                if(!CheckCurrent())return 0;
                int units=search.Advance(maxWorkUnits,softMilliseconds);
                CheckCurrent();
                return units;
            }
            catch
            {
                Invalidate();
                throw;
            }
            finally{LastSliceMilliseconds=clock.Elapsed.TotalMilliseconds;}
        }

        // Result retrieval rechecks validity even after a completed search.
        // Returned geometry is advisory only; it is not permission to move.
        public bool TryGetResult(out NpcTurnaroundGeometry.SearchResult result)
        {
            result=null;
            if(!CheckCurrent()||!search.IsComplete)return false;
            var original=search.Result;
            // Do not let a consumer mutate the internal selected angle array.
            result=new NpcTurnaroundGeometry.SearchResult
            {
                Total=original.Total,GoalRejected=original.GoalRejected,AsphaltRejected=original.AsphaltRejected,
                OverlapRejected=original.OverlapRejected,Passed=original.Passed,Length=original.Length,
                GoalError=original.GoalError,HeadingError=original.HeadingError,Steer=original.Steer,
                Side=original.Side,Angles=original.Angles==null?null:(float[])original.Angles.Clone(),
                Description=original.Description
            };
            return true;
        }

        // Synchronous selected-path snapshot only; call immediately before
        // any future authorization, after caller synchronizes physics poses.
        // Failure permanently invalidates this session. Success does not
        // reserve space or authorize movement; moving occupancy needs a guard.
        public bool TryRevalidateSelected(out int samplesChecked,out int rejection)
        {
            samplesChecked=0;rejection=0;
            try
            {
                if(!CheckCurrent()||!search.IsComplete)return false;
                bool clear=NpcTurnaroundGeometry.RecheckSelected(search.Result,start,heading,
                    clearance.Wheelbase,clearance.RearX,clearance.RearZ,clearance.CheckPose,
                    out samplesChecked,out rejection);
                if(!clear){Invalidate();return false;}
                return CheckCurrent();
            }
            catch
            {
                Invalidate();
                throw;
            }
        }

        public void Invalidate()
        {
            if(disposed||IsInvalidated)return;
            IsInvalidated=true;
            search.Dispose();
        }

        public void Dispose()
        {
            if(disposed)return;
            search.Dispose();
            disposed=true;
        }
    }

    /// <summary>
    /// Scene-bound sampled clearance for the existing turnaround search.
    /// Explicit asphalt whitelist; callers must supply the audited active road
    /// surfaces. No global discovery, collider/pose writes or drive commands.
    /// Recreate after streaming or vehicle configuration changes.
    /// </summary>
    public sealed class NpcTurnaroundClearance
    {
        private const float Margin=.20f;
        private readonly PhysicsScene physics;
        private readonly Rigidbody rb;
        private readonly BoxCollider body;
        private readonly MeshCollider[] asphalt;
        private readonly Bounds[] asphaltBounds;
        private readonly bool useBoundsBroadphase,usePoseBroadphase;
        private readonly int[] poseCandidates;
        private readonly Vector3[] gridPoints;
        private const float BoundsPadding=.01f;
        public long AsphaltBoundsTests { get; private set; }
        public long AsphaltRaycastCalls { get; private set; }
        public long AsphaltHeightSamples { get; private set; }
        private readonly Collider[] hits=new Collider[128];
        private readonly Vector3 heading,right;
        private readonly float rootHeight,minX,maxX,minZ,maxZ;
        public float RearX { get; }
        public float RearZ { get; }
        public float Wheelbase { get; }
        public float FootprintWidth => maxX-minX;
        public float FootprintLength => maxZ-minZ;

        private static bool Finite(float v)=>!float.IsNaN(v)&&!float.IsInfinity(v);
        private static bool Finite(Vector3 v)=>Finite(v.x)&&Finite(v.y)&&Finite(v.z);
        private bool InScene(Collider c)=>c!=null&&c.enabled&&c.gameObject.activeInHierarchy&&
            c.gameObject.scene.GetPhysicsScene().Equals(physics);

        public NpcTurnaroundClearance(PhysicsScene physics,Rigidbody rb,BoxCollider body,
            WheelCollider[] wheels,IEnumerable<MeshCollider> asphalt,Vector3 start,Vector3 heading,
            bool useBoundsBroadphase=true,bool usePoseBroadphase=true)
        {
            this.physics=physics;this.rb=rb;this.body=body;this.heading=heading;
            this.useBoundsBroadphase=useBoundsBroadphase;
            this.usePoseBroadphase=useBoundsBroadphase&&usePoseBroadphase;
            right=Vector3.Cross(Vector3.up,heading);
            if(!physics.IsValid()||rb==null||body==null||body.attachedRigidbody!=rb||
                body.transform!=rb.transform||!InScene(body)||body.isTrigger||
                !Finite(body.center)||!Finite(body.size)||body.size.x<=0f||body.size.y<=0f||body.size.z<=0f||
                (body.transform.lossyScale-Vector3.one).sqrMagnitude>.000001f||
                !Finite(start)||!Finite(heading)||Mathf.Abs(heading.y)>.001f||
                Mathf.Abs(heading.sqrMagnitude-1f)>.01f||
                wheels==null||wheels.Length!=4||wheels.Distinct().Count()!=4||
                wheels.Any(w=>!InScene(w)||w.attachedRigidbody!=rb||!Finite(w.radius)||w.radius<=0f)||
                asphalt==null)
                throw new ArgumentException("Unsupported turnaround clearance configuration.");
            this.asphalt=asphalt.Distinct().ToArray();
            asphaltBounds=new Bounds[this.asphalt.Length];
            poseCandidates=new int[this.asphalt.Length];
            if(this.asphalt.Length==0||this.asphalt.Any(c=>!InScene(c)||c.isTrigger||
                c.attachedRigidbody!=null||c.sharedMesh==null))
                throw new ArgumentException("Expected active static asphalt colliders in the same physics scene.");
            var wheelLocal=wheels.Select(w=>rb.transform.InverseTransformPoint(w.transform.TransformPoint(w.center))).ToArray();
            if(wheelLocal.Any(v=>!Finite(v)))throw new ArgumentException("Invalid wheel centers.");
            var ordered=wheelLocal.OrderBy(v=>v.z).ToArray();
            RearZ=(ordered[0].z+ordered[1].z)*.5f;
            float frontZ=(ordered[2].z+ordered[3].z)*.5f;
            RearX=(ordered[0].x+ordered[1].x)*.5f;Wheelbase=frontZ-RearZ;
            if(Wheelbase<=.5f||Mathf.Abs(RearX)>.15f)
                throw new ArgumentException("Unsupported wheelbase or asymmetric rear axle.");
            if(!TryAsphaltHeight(start,out float initialSurface))
                throw new ArgumentException("No settled root asphalt.");
            rootHeight=start.y-initialSurface;
            minX=body.center.x-body.size.x*.5f;maxX=body.center.x+body.size.x*.5f;
            minZ=body.center.z-body.size.z*.5f;maxZ=body.center.z+body.size.z*.5f;
            for(int i=0;i<wheels.Length;i++)
            {
                float wr=wheels[i].radius*Mathf.Max(Mathf.Abs(wheels[i].transform.lossyScale.x),
                    Mathf.Abs(wheels[i].transform.lossyScale.z));
                if(!Finite(wr)||wr<=0f)throw new ArgumentException("Invalid wheel envelope.");
                minX=Mathf.Min(minX,wheelLocal[i].x-wr);maxX=Mathf.Max(maxX,wheelLocal[i].x+wr);
                minZ=Mathf.Min(minZ,wheelLocal[i].z-wr);maxZ=Mathf.Max(maxZ,wheelLocal[i].z+wr);
            }
            int nx=Mathf.CeilToInt((maxX-minX+2*Margin)/.4f);
            int nz=Mathf.CeilToInt((maxZ-minZ+2*Margin)/.4f);
            gridPoints=this.usePoseBroadphase?new Vector3[(nx+1)*(nz+1)]:null;
        }

        // Refresh once per atomic pose check. No cached hit heights or stale
        // bounds between calls/slices. Unity scene access remains main-thread.
        private bool RefreshAsphaltBounds()
        {
            if(!physics.IsValid())return false;
            for(int i=0;i<asphalt.Length;i++)
            {
                var c=asphalt[i];
                if(!InScene(c)||c.isTrigger||c.sharedMesh==null||c.attachedRigidbody!=null)return false;
                var bounds=c.bounds;
                if(!Finite(bounds.min)||!Finite(bounds.max))return false;
                asphaltBounds[i]=bounds;
            }
            return true;
        }

        public bool TryAsphaltHeight(Vector3 point,out float height)
        {
            height=float.NegativeInfinity;
            if(useBoundsBroadphase&&!RefreshAsphaltBounds())return false;
            return SampleAsphaltHeight(point,out height);
        }

        private bool SampleAsphaltHeight(Vector3 point,out float height,int candidateCount=-1)
        {
            height=float.NegativeInfinity;
            AsphaltHeightSamples++;
            if(!physics.IsValid()||!Finite(point))return false;
            var ray=new Ray(point+Vector3.up*5f,Vector3.down);
            int count=candidateCount<0?asphalt.Length:candidateCount;
            for(int j=0;j<count;j++)
            {
                int i=candidateCount<0?j:poseCandidates[j];
                var c=asphalt[i];
                if(useBoundsBroadphase)
                {
                    AsphaltBoundsTests++;
                    // A vertical ray cannot hit a mesh outside its world AABB
                    // in X/Z. Keep boundary padding; use exact native Raycast
                    // for every remaining collider, including overlaps.
                    var bounds=asphaltBounds[i];
                    var lo=bounds.min;var hi=bounds.max;
                    if(point.x<lo.x-BoundsPadding||point.x>hi.x+BoundsPadding||
                        point.z<lo.z-BoundsPadding||point.z>hi.z+BoundsPadding)continue;
                }
                else if(!InScene(c)||c.isTrigger||c.sharedMesh==null||c.attachedRigidbody!=null)return false;
                AsphaltRaycastCalls++;
                if(c.Raycast(ray,out RaycastHit hit,10f))height=Mathf.Max(height,hit.point.y);
            }
            return Finite(height);
        }

        public Vector3 RootAt(Vector3 rear,float yaw)
        {
            Vector3 h=heading*Mathf.Cos(yaw)+right*Mathf.Sin(yaw);
            return rear-h*RearZ-Vector3.Cross(Vector3.up,h)*RearX;
        }

        public int CheckPose(Vector3 rear,float yaw) => CheckPoseInternal(rear,yaw,false);

        // Preview-only distinction: a transient rigidbody still blocks the
        // pose, but does not prove that the chosen geometry is impossible.
        public int CheckPreviewConnectorPose(Vector3 rear,float yaw) => CheckPoseInternal(rear,yaw,true);

        private int CheckPoseInternal(Vector3 rear,float yaw,bool distinguishDynamic)
        {
            if(rb==null||!InScene(body)||!Finite(rear)||!Finite(yaw))return 1;
            Vector3 root=RootAt(rear,yaw);
            if(useBoundsBroadphase&&!RefreshAsphaltBounds())return 1;
            if(!SampleAsphaltHeight(root,out float surface))return 1;
            root.y=surface+rootHeight;
            var rotation=Quaternion.LookRotation(heading*Mathf.Cos(yaw)+right*Mathf.Sin(yaw),Vector3.up);
            int nx=Mathf.CeilToInt((maxX-minX+2*Margin)/.4f);
            int nz=Mathf.CeilToInt((maxZ-minZ+2*Margin)/.4f);
            if(usePoseBroadphase)
            {
                // Bound the actual generated sample points, not an approximate
                // rotated box. Preserve point order and every native raycast.
                // Candidate indices live only within this atomic pose call;
                // all asphalt validity and bounds were refreshed above.
                int n=0;
                var lo=new Vector3(float.PositiveInfinity,0f,float.PositiveInfinity);
                var hi=new Vector3(float.NegativeInfinity,0f,float.NegativeInfinity);
                for(int x=0;x<=nx;x++)for(int z=0;z<=nz;z++)
                {
                    var point=root+rotation*new Vector3(Mathf.Lerp(minX-Margin,maxX+Margin,x/(float)nx),0f,
                        Mathf.Lerp(minZ-Margin,maxZ+Margin,z/(float)nz));
                    if(!Finite(point))return 1;
                    gridPoints[n++]=point;
                    lo.x=Mathf.Min(lo.x,point.x);lo.z=Mathf.Min(lo.z,point.z);
                    hi.x=Mathf.Max(hi.x,point.x);hi.z=Mathf.Max(hi.z,point.z);
                }
                int candidates=0;
                for(int i=0;i<asphalt.Length;i++)
                {
                    AsphaltBoundsTests++;
                    var bounds=asphaltBounds[i];
                    var bLo=bounds.min;var bHi=bounds.max;
                    if(hi.x<bLo.x-BoundsPadding||lo.x>bHi.x+BoundsPadding||
                        hi.z<bLo.z-BoundsPadding||lo.z>bHi.z+BoundsPadding)continue;
                    poseCandidates[candidates++]=i;
                }
                for(int i=0;i<n;i++)
                    if(!SampleAsphaltHeight(gridPoints[i],out float ground,candidates)||Mathf.Abs(ground-surface)>.10f)return 1;
            }
            else
            {
                for(int x=0;x<=nx;x++)for(int z=0;z<=nz;z++)
                {
                    var point=root+rotation*new Vector3(Mathf.Lerp(minX-Margin,maxX+Margin,x/(float)nx),0f,
                        Mathf.Lerp(minZ-Margin,maxZ+Margin,z/(float)nz));
                    if(!SampleAsphaltHeight(point,out float ground)||Mathf.Abs(ground-surface)>.10f)return 1;
                }
            }
            Vector3 extents=body.size*.5f+new Vector3(Margin,0f,Margin);
            int count=physics.OverlapBox(root+rotation*body.center,extents,hits,rotation,~0,QueryTriggerInteraction.Ignore);
            if(count>=hits.Length)return 2;
            bool dynamicBlocked=false;
            for(int i=0;i<count;i++)
            {
                if(hits[i]==null)return 2;
                Rigidbody foreign=hits[i].attachedRigidbody;
                if(foreign==rb)continue;
                // Keep the original turnaround check and all static/unknown
                // blockers fail-closed. Only preview reports movable traffic.
                if(!distinguishDynamic||foreign==null||foreign.isKinematic)return 2;
                dynamicBlocked=true;
            }
            return dynamicBlocked?3:0;
        }
    }
}

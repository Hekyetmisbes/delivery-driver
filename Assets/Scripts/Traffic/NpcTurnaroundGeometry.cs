using System;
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

        // Clearance contract: 0 accepted, 1 asphalt/height rejected,
        // 2 overlap rejected. The caller owns the scene query and footprint.
        public static SearchResult Search(SplineRoad road,bool forward,Vector3 start,Vector3 heading,
            float wheelbase,float rearX,float rearZ,float maxSteer,float remaining,
            Func<Vector3,float,int> CheckPose,Action<int,int> progress=null)
        {
            const float sampleStep=.20f, goalError=.60f, goalHeading=10f;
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
            void Evaluate(float steer,int side,float a,float b,float c)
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
                {goalRejected++;return;}
                rear=initialRear;yaw=0f;
                float path=0f;
                for(int i=0;i<3;i++)
                {
                    float dist=angles[i]*Mathf.Deg2Rad/k*signed[i];
                    int samples=Mathf.Max(1,Mathf.CeilToInt(Mathf.Abs(dist)/sampleStep));
                    for(int j=0;j<=samples;j++)
                    {
                        Pose(rear,yaw,dist*j/samples,k*side*signed[i],out Vector3 sampleRear,out float sampleYaw);
                        int check=CheckPose(sampleRear,sampleYaw);
                        if(check==1){asphaltRejected++;return;}
                        if(check==2){overlapRejected++;return;}
                        if(check!=0)throw new InvalidOperationException("Unknown turnaround clearance result.");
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
                Evaluate(steer,side,180f,0f,0f);
                for(int a=15;a<=100;a+=5)
                for(int c=15;c<=100;c+=5)
                {
                    int b=180-a-c;
                    if(b<15||b>150)continue;
                    Evaluate(steer,side,a,b,c);
                }
            }
            if(total!=goalRejected+asphaltRejected+overlapRejected+passed)
                throw new InvalidOperationException("Turnaround candidate accounting mismatch.");
            return new SearchResult
            {
                Total=total,GoalRejected=goalRejected,AsphaltRejected=asphaltRejected,
                OverlapRejected=overlapRejected,Passed=passed,Length=best,GoalError=bestGoal,
                HeadingError=bestHeading,Steer=bestSteer,Side=bestSide,Angles=bestAngles,Description=bestDescription
            };
        }
    }
}

using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using TrafficSystem.Spline;
#if UNITY_EDITOR
using UnityEngine.SceneManagement;
#endif

namespace TrafficSystem
{
    [RequireComponent(typeof(Rigidbody))]
    public class NpcCarAgent : MonoBehaviour
    {
        [Header("References")]
        [SerializeField] private WheelCollider frontLeftCollider;
        [SerializeField] private WheelCollider frontRightCollider;
        [SerializeField] private WheelCollider rearLeftCollider;
        [SerializeField] private WheelCollider rearRightCollider;

        [Header("Wheel Visuals")]
        [SerializeField] private Transform frontLeftWheelVisual;
        [SerializeField] private Transform frontRightWheelVisual;
        [SerializeField] private Transform rearLeftWheelVisual;
        [SerializeField] private Transform rearRightWheelVisual;
        [SerializeField] private bool autoResolveWheelReferences = true;
        [SerializeField] private bool autoCreateWheelVisualsIfMissing = true;

        [Header("Steering Settings")]
        [Tooltip("Lookahead distance for Pure Pursuit (meters)")]
        [SerializeField] private float lookAheadDistance = 10f;
        [Tooltip("Maximum steering angle (degrees)")]
        [SerializeField] private float maxSteerAngle = 35f;

        [Header("Speed Settings")]
        [Tooltip("Target cruise speed (km/h)")]
        [SerializeField] private float targetSpeed = 45f;
        [Tooltip("Speed when turning or near intersections (km/h)")]
        [SerializeField] private float curveSpeed = 25f;
        [Tooltip("Acceleration force")]
        [SerializeField] private float acceleration = 600f;
        [Tooltip("Braking force")]
        [SerializeField] private float braking = 1500f;
        [Tooltip("Torque ramp speed (anti-spin)")]
        [SerializeField] private float torqueRampTime = 0.5f;

        [Header("Obstacle Avoidance")]
        [SerializeField] private float avoidanceRayDistance = 28f;
        [SerializeField] private float followDistance = 12f;
        [SerializeField] private LayerMask obstacleLayerMask = ~0;

        // Spline Navigation State
        private SplineRoad currentRoad;
        private bool isDrivingForwardOnRoad = true;
        private float currentT = 0f;

        // Physics State
        private float currentMotorTorque = 0f;
        private float currentBrakeTorque = 0f;

        // Path Planning
        private List<SplineRoad> plannedRoute = new List<SplineRoad>();
        private SplineRoad finalDestinationRoad;
        private const int MaxPlannedRouteSize = 20;
        private float nextPlanTime = 0f;
        private const float PlanCooldown = 2.0f;

        private Rigidbody rb;
        private float currentSteerAngle;
        private NpcCarWheelVisualService wheelVisualService;

        private bool isWaitingAtIntersection = false;
        private bool isWaitingInTraffic = false;
        private bool isWaitingForTurnaround;
        public bool IsWaitingForTurnaround => isWaitingForTurnaround;
        private uint turnaroundPlanningLifetime;
        public float TurnaroundPlanningMaxSteer => maxSteerAngle;
        private RoadIntersection currentIntersectionReserved = null;
        private RoadIntersection queuedIntersection;
        private SplineRoad reservationExitRoad;
        private SplineRoad reservationApproachRoad;
        private bool reservationApproachForward;
        private bool reservationExitForward;
        // Explicit opt-in request; normal terminal hold clears only normal
        // junction state. This reservation cannot activate a controller.
        private RoadIntersection terminalReservationIntersection;
        private System.Func<bool> terminalReservationGuard;

        public bool HasTerminalTurnaroundReservation => terminalReservationIntersection != null &&
            terminalReservationIntersection.HasTerminalEntry(this);
        public bool HasQueuedTerminalTurnaroundReservation => terminalReservationIntersection != null &&
            terminalReservationIntersection.HasQueuedTerminalEntry(this);
        private Collider[] obstacleBodyColliders;
        private bool crossApproachSensorFiltered;
        private float crossApproachSpeedLimit;
        private const float JunctionFootprintMargin = .5f;
        private const float JunctionCreepSpeed = 10f;
        private static readonly RaycastHit[] obstacleCastBuffer = new RaycastHit[32];
        // Keep the reservation beyond the logical road handover. Short
        // segments need a bounded release point to avoid locking both ends.
        private const float IntersectionExitClearance = 8f;
        private const float JunctionStopBuffer = 6f;

        public SplineRoad CurrentRoad => currentRoad;
        public float CurrentT => currentT;
        public bool IsDrivingForwardOnRoad => isDrivingForwardOnRoad;
        public float CurrentSpeedKmh => rb != null ? rb.linearVelocity.magnitude * 3.6f : 0f;
        public bool IsWaitingAtIntersection => isWaitingAtIntersection;
        public bool IsWaitingInTraffic => isWaitingInTraffic;

        // Read-only guard for a held turnaround planning session. Captures
        // route occurrences, not a deduplicated set. Never grants drive ownership.
        public System.Func<bool> CaptureTurnaroundPlanningGuard() => CaptureHeldTurnaroundGuard(false);

        // Capture one exact granted reservation, never a queued request.
        // Releasing/reacquiring the same node creates a different guard;
        // old sessions cannot be revived even at an identical vehicle pose.
        internal System.Func<bool> CaptureReservedTurnaroundPlanningGuard()
        {
            var node = terminalReservationIntersection;
            var reservation = terminalReservationGuard;
            bool Valid() => node != null && terminalReservationIntersection == node &&
                reservation != null && terminalReservationGuard == reservation &&
                HasTerminalTurnaroundReservation && IsTerminalReservationCurrent();
            if (!Valid())
                throw new System.InvalidOperationException("Reserved planning requires a current granted terminal reservation.");
            return Valid;
        }

        private System.Func<bool> CaptureHeldTurnaroundGuard(bool allowTerminalReservation)
        {
            if(rb==null||currentRoad==null)throw new System.InvalidOperationException("No active turnaround planning vehicle.");
            var heldRb=rb;var heldRoad=currentRoad;var heldForward=isDrivingForwardOnRoad;
            var heldPosition=rb.position;var heldRotation=rb.rotation;
            var heldRoute=plannedRoute.ToArray();var heldSteer=maxSteerAngle;
            var lifetime=turnaroundPlanningLifetime;
            bool IsValid()
            {
                if(this==null||!isActiveAndEnabled||rb==null||rb!=heldRb||heldRoad==null||
                    currentRoad!=heldRoad||!heldRoad.isActiveAndEnabled||!heldRoad.IsUsable||
                    turnaroundPlanningLifetime!=lifetime||isDrivingForwardOnRoad!=heldForward||
                    !isWaitingForTurnaround||IsControlledExternally||currentIntersectionReserved!=null||
                    queuedIntersection!=null||reservationExitRoad!=null||
                    (!allowTerminalReservation&&terminalReservationIntersection!=null)||
                    heldRoute.Length<2||heldRoute[0]!=heldRoad||heldRoute[1]!=heldRoad||
                    plannedRoute.Count!=heldRoute.Length||maxSteerAngle!=heldSteer||
                    !(Vector3.Distance(rb.position,heldPosition)<=.02f)||
                    !(Quaternion.Angle(rb.rotation,heldRotation)<=.5f)||
                    !(rb.linearVelocity.magnitude<.15f)||!(rb.angularVelocity.magnitude<.1f))
                    return false;
                for(int i=0;i<heldRoute.Length;i++)
                    if(heldRoute[i]==null||plannedRoute[i]!=heldRoute[i]||!heldRoute[i].isActiveAndEnabled)return false;
                return true;
            }
            if(!IsValid())throw new System.InvalidOperationException("Turnaround planning requires a settled unreserved repeated road leg.");
            return IsValid;
        }

        // Reservation only. A plan captured before this request is revoked
        // by the lifetime change. Only a fresh reserved session can bind
        // the grant. Never interpret true as drive approval.
        public bool TryRequestTerminalTurnaroundReservation()
        {
#if UNITY_EDITOR
            if (editorTurnaround != null) return false;
#endif
            if (terminalReservationIntersection != null)
            {
                if (!IsTerminalReservationCurrent())
                {
                    if (!HasTerminalTurnaroundReservation) CancelTerminalTurnaroundReservation();
                    else terminalReservationGuard = null;
                    return false;
                }
                return terminalReservationIntersection.RequestTerminalEntry(this);
            }

            var node = DirectedExit(currentRoad, isDrivingForwardOnRoad);
            if (node == null || !node.isActiveAndEnabled || node.gameObject.scene != gameObject.scene ||
                !(Vector3.Distance(node.transform.position, transform.position) < 35f) ||
                !IsWithinTerminalReservationStopBuffer())
                return false;
            try { CaptureHeldTurnaroundGuard(false); }
            catch (System.InvalidOperationException) { return false; }

            unchecked { turnaroundPlanningLifetime++; }
            terminalReservationGuard = CaptureHeldTurnaroundGuard(true);
            terminalReservationIntersection = node;
            bool granted = node.RequestTerminalEntry(this);
            if (!granted && !node.HasQueuedTerminalEntry(this))
                CancelTerminalTurnaroundReservation();
            return granted;
        }

        private bool IsWithinTerminalReservationStopBuffer()
        {
            if (rb == null || rb.isKinematic || currentRoad == null || !currentRoad.IsUsable) return false;
            float station = currentRoad.TToDistance(currentRoad.GetClosestT(rb.position));
            float remaining = isDrivingForwardOnRoad ? currentRoad.GetTotalLength() - station : station;
            return remaining >= 0f && remaining <= JunctionStopBuffer + .8f;
        }

        private bool IsTerminalReservationCurrent() =>
            terminalReservationIntersection != null && terminalReservationIntersection.isActiveAndEnabled &&
            terminalReservationIntersection.gameObject.scene == gameObject.scene &&
            DirectedExit(currentRoad, isDrivingForwardOnRoad) == terminalReservationIntersection &&
            terminalReservationGuard != null && terminalReservationGuard() &&
            IsWithinTerminalReservationStopBuffer();

        // Explicit pre-motion cancellation or lifecycle cleanup only.
        // Future execution must supply physical clearance before release.
        public void CancelTerminalTurnaroundReservation()
        {
            if (terminalReservationIntersection != null)
                terminalReservationIntersection.CancelTerminalEntry(this);
            terminalReservationIntersection = null;
            terminalReservationGuard = null;
        }

        private static readonly Collider[] obstacleOverlapBuffer = new Collider[24];
        internal static readonly List<NpcCarAgent> ActiveAgents = new List<NpcCarAgent>(64);

        internal bool UsesRoadInActiveRoute(SplineRoad road)
        {
            if (road == null || !isActiveAndEnabled) return false;
            if (currentRoad == road || reservationExitRoad == road || reservationApproachRoad == road)
                return true;
            if (previewConnectorGranted && previewConnector != null &&
                (previewConnector.Incoming == road || previewConnector.Outgoing == road))
                return true;
            for (int i = 0; i < plannedRoute.Count; i++)
            {
                if (plannedRoute[i] == road) return true;
            }
            return false;
        }

        internal bool HasActiveRouteOrReservation =>
            currentRoad != null || currentIntersectionReserved != null ||
            queuedIntersection != null || reservationExitRoad != null;

        internal bool UsesIntersectionInActiveRoute(RoadIntersection node)
        {
            if (node == null || !isActiveAndEnabled) return false;
            if (currentIntersectionReserved == node || queuedIntersection == node ||
                terminalReservationIntersection == node)
                return true;
            if (previewConnectorGranted && previewConnector != null && previewConnector.Node == node)
                return true;
            if (currentRoad != null &&
                (currentRoad.startIntersection == node || currentRoad.endIntersection == node))
                return true;
            for (int i = 0; i < plannedRoute.Count; i++)
            {
                SplineRoad r = plannedRoute[i];
                if (r != null && (r.startIntersection == node || r.endIntersection == node))
                    return true;
            }
            return false;
        }

        private void EnsureActiveAgentRegistered()
        {
            if (!ActiveAgents.Contains(this))
                ActiveAgents.Add(this);
        }

        [Header("External Control")]
        public bool IsControlledExternally = false;

        public void SetDriveInputs(float motor, float brake, float steer)
        {
            if (frontLeftCollider == null) return;
            
            ApplyTorqueToWheels(motor, brake);
            
            frontLeftCollider.steerAngle = Mathf.Clamp(steer, -maxSteerAngle, maxSteerAngle);
            frontRightCollider.steerAngle = Mathf.Clamp(steer, -maxSteerAngle, maxSteerAngle);
            
            UpdateWheelVisuals();
        }

        private WheelCollider[] allWheelColliders;

        private void ApplyTorqueToWheels(float motor, float brake)
        {
            if (frontLeftCollider != null) frontLeftCollider.motorTorque = motor;
            if (frontRightCollider != null) frontRightCollider.motorTorque = motor;

            if (allWheelColliders != null && allWheelColliders.Length > 0)
            {
                for (int i = 0; i < allWheelColliders.Length; i++)
                {
                    if (allWheelColliders[i] != null)
                    {
                        allWheelColliders[i].brakeTorque = brake;
                    }
                }
            }
            else
            {
                if (frontLeftCollider != null) frontLeftCollider.brakeTorque = brake;
                if (frontRightCollider != null) frontRightCollider.brakeTorque = brake;
                if (rearLeftCollider != null) rearLeftCollider.brakeTorque = brake;
                if (rearRightCollider != null) rearRightCollider.brakeTorque = brake;
            }
        }

        private void Awake()
        {
            EnsureActiveAgentRegistered();
            rb = GetComponent<Rigidbody>();
            if (rb == null) rb = gameObject.AddComponent<Rigidbody>();

            ResolveWheelCollidersIfNeeded();
            allWheelColliders = GetComponentsInChildren<WheelCollider>();

            // Calculate dynamic Center of Mass based on actual wheel axle heights (prevents flipping / sinking)
            float avgWheelY = 0.35f;
            if (allWheelColliders != null && allWheelColliders.Length > 0)
            {
                float sumY = 0f;
                for (int i = 0; i < allWheelColliders.Length; i++)
                {
                    sumY += transform.InverseTransformPoint(allWheelColliders[i].transform.position).y;
                }
                avgWheelY = sumY / allWheelColliders.Length;
            }

            // Stabilize CoM slightly below the wheel axle level
            rb.centerOfMass = new Vector3(0f, avgWheelY - 0.12f, 0.05f);
            rb.interpolation = RigidbodyInterpolation.Interpolate;
            rb.collisionDetectionMode = CollisionDetectionMode.ContinuousDynamic;

            EnsureBodyCollider(avgWheelY);
            obstacleBodyColliders = GetComponentsInChildren<Collider>();

            wheelVisualService = new NpcCarWheelVisualService(autoResolveWheelReferences, autoCreateWheelVisualsIfMissing);
            NpcCarWheelVisualSet wheelVisuals = wheelVisualService.ResolveWheelVisuals(
                frontLeftCollider,
                frontLeftWheelVisual,
                frontRightCollider,
                frontRightWheelVisual,
                rearLeftCollider,
                rearLeftWheelVisual,
                rearRightCollider,
                rearRightWheelVisual);

            frontLeftWheelVisual = wheelVisuals.FrontLeft;
            frontRightWheelVisual = wheelVisuals.FrontRight;
            rearLeftWheelVisual = wheelVisuals.RearLeft;
            rearRightWheelVisual = wheelVisuals.RearRight;
        }

#if UNITY_EDITOR
        // Editor-only test seam: exercise the real agent on an owned local
        // physics scene, without Start, global network discovery or recovery.
        private bool editorPilotRoute;
        private PhysicsScene editorPilotPhysics;
        private string editorObstacleSensor;
        private Collider editorObstacleCollider;
        private float editorObstacleDistance;
        private int editorCrossApproachFiltered;
        private string editorTrafficStopSensor;
        private Collider editorTrafficStopCollider;
        private float editorTrafficStopDistance;
        private string editorObstacleClassification;
        private string editorTrafficStopClassification;
        private int editorWhiskerCreepHits;
        private float editorLowestWhiskerSpeed = JunctionCreepSpeed;
        private float editorWhiskerHorizon;
        private float editorWhiskerSeparation;
        public string EditorPilotObstacleSummary => "last sensor " + (editorObstacleSensor ?? "none") +
            ", collider " + (editorObstacleCollider != null ? editorObstacleCollider.name : "none") +
            ", body " + (editorObstacleCollider != null && editorObstacleCollider.attachedRigidbody != null ? editorObstacleCollider.attachedRigidbody.name : "none") +
            ", effective distance " + (editorObstacleCollider != null ? editorObstacleDistance.ToString("F3") : "n/a") +
            ", last traffic-stop sensor " + (editorTrafficStopSensor ?? "none") +
            ", traffic-stop collider " + (editorTrafficStopCollider != null ? editorTrafficStopCollider.name : "none") +
            ", traffic-stop body " + (editorTrafficStopCollider != null && editorTrafficStopCollider.attachedRigidbody != null ? editorTrafficStopCollider.attachedRigidbody.name : "none") +
            ", traffic-stop distance " + (editorTrafficStopCollider != null ? editorTrafficStopDistance.ToString("F3") : "n/a") +
            ", traffic-stop classification " + (editorTrafficStopClassification ?? "none") +
            ", clear cross-approach sensor hits filtered " + editorCrossApproachFiltered +
            ", whisker creep hits " + editorWhiskerCreepHits +
            ", lowest whisker cap km/h " + editorLowestWhiskerSpeed.ToString("F1") +
            ", last footprint horizon m " + editorWhiskerHorizon.ToString("F3") +
            ", last footprint SAT separation m " + editorWhiskerSeparation.ToString("F3");

        public void InitializeEditorPilot(SplineRoad start, float t, bool forward, SplineRoad next)
        {
            var physics = gameObject.scene.GetPhysicsScene();
            if (Application.isPlaying || editorPilotRoute || !physics.IsValid() ||
                physics.Equals(Physics.defaultPhysicsScene) || start == null || next == null ||
                start.gameObject.scene != gameObject.scene ||
                next.gameObject.scene != gameObject.scene || !start.IsUsable || !next.IsUsable)
                throw new System.InvalidOperationException("An owned local editor physics scene and two distinct local roads are required.");
            var exit = forward ? start.endIntersection : start.startIntersection;
            if (exit == null || (next.startIntersection != exit && next.endIntersection != exit) ||
                (start == next && HasDistinctExitRoad(start, exit)))
                throw new System.InvalidOperationException("Pilot route is not directionally connected.");
            editorPilotRoute = true;
            editorPilotPhysics = physics;
            Awake();
            if (!HasRequiredWheelColliders() || allWheelColliders.Length != 4 || IsControlledExternally)
                throw new System.InvalidOperationException("Expected four native NPC wheels and normal agent control.");
            InitializeOnRoad(start, t, forward, false);
            if (!TryAppendDirectedPath(plannedRoute, start, forward, new List<SplineRoad> { start, next }))
                throw new System.InvalidOperationException("Pilot route append failed.");
        }

        // Staged integration: only an isolated, geometry-checked editor
        // pilot can supply a turnaround plan. No runtime approval yet.
        private sealed class EditorTurnaroundState
        {
            public SplineRoad road, continuation;
            public uint lifetime;
            public bool incoming, issued, stopping;
            public bool brakingHorizonEnabled, occupancyAborted, resumeRequested;
            public int abortStable, resumeSamples, resumeRejection;
            public float abortSteer, wheelbase;
            public int abortReason;
            public float steer, curvature, rearX, rearZ, initialRemaining;
            public int side, phase, stable, steps;
            public float[] angles;
            public Vector3 heading, right, referenceRear, priorRoot;
            public float referenceYaw, cumulativeGoal, yaw, previousYaw, reverse, distance, peak, maxError, elapsed;
            public System.Func<Vector3,float,int> checkPose;
        }
        private EditorTurnaroundState editorTurnaround;
        public bool EditorPilotTurnaroundCompleted { get; private set; }
        public string EditorPilotTurnaroundSummary { get; private set; }
        public int EditorPilotRouteCount => plannedRoute.Count;
        public bool EditorPilotTurnaroundOccupancyAborted => editorTurnaround != null && editorTurnaround.occupancyAborted;
        public int EditorPilotTurnaroundAbortReason => editorTurnaround != null ? editorTurnaround.abortReason : 0;
        public int EditorPilotTurnaroundPhase => editorTurnaround != null ? editorTurnaround.phase : -1;
        public int EditorPilotTurnaroundResumeSamples => editorTurnaround != null ? editorTurnaround.resumeSamples : 0;
        public int EditorPilotTurnaroundResumeRejection => editorTurnaround != null ? editorTurnaround.resumeRejection : -1;

        // Explicit editor-only request. No clearance result is cached here:
        // the next native step consumes the request and rechecks before torque.
        public bool RequestEditorPilotTurnaroundResume()
        {
            var st=editorTurnaround;
            if (!CanResumeEditorTurnaround(st) || st.resumeRequested) return false;
            st.resumeRequested=true;
            return true;
        }

        private bool CanResumeEditorTurnaround(EditorTurnaroundState st)
        {
            return st!=null&&st.brakingHorizonEnabled&&st.occupancyAborted&&st.abortReason==2&&
                st.phase>=0&&st.phase<3&&st.abortStable*Time.fixedDeltaTime>=.5f&&
                !Application.isPlaying&&editorPilotRoute&&isActiveAndEnabled&&!IsControlledExternally&&
                editorPilotPhysics.IsValid()&&editorPilotPhysics.Equals(gameObject.scene.GetPhysicsScene())&&
                !editorPilotPhysics.Equals(Physics.defaultPhysicsScene)&&rb!=null&&!rb.isKinematic&&
                rb.linearVelocity.magnitude<.05f&&rb.angularVelocity.magnitude<.05f&&
                st.lifetime==turnaroundPlanningLifetime&&currentRoad==st.road&&currentRoad!=null&&
                currentRoad.isActiveAndEnabled&&currentRoad.IsUsable&&isDrivingForwardOnRoad==st.incoming&&
                isWaitingForTurnaround&&currentIntersectionReserved==null&&queuedIntersection==null&&
                reservationExitRoad==null&&terminalReservationIntersection==null&&
                plannedRoute.Count==3&&plannedRoute[0]==st.road&&plannedRoute[1]==st.road&&
                plannedRoute[2]==st.continuation&&st.continuation!=null&&st.continuation.isActiveAndEnabled&&
                st.continuation.IsUsable&&st.continuation.gameObject.scene==gameObject.scene&&
                TryDirectedEntry(st.continuation,DirectedExit(st.road,!st.incoming),out _);
        }

        public void PrepareEditorPilotTurnaround(float steer, int side, float[] angles, float wheelbase,
            float rearX, float rearZ, float remaining, System.Func<Vector3,float,int> checkPose, SplineRoad continuation,
            bool testBrakingHorizon = false)
        {
            if (Application.isPlaying || !editorPilotRoute || IsControlledExternally ||
                !editorPilotPhysics.Equals(gameObject.scene.GetPhysicsScene()) ||
                editorPilotPhysics.Equals(Physics.defaultPhysicsScene) || editorTurnaround != null ||
                EditorPilotTurnaroundCompleted || rb == null || !isWaitingForTurnaround ||
                rb.linearVelocity.magnitude >= .05f || rb.angularVelocity.magnitude >= .05f ||
                currentIntersectionReserved != null || queuedIntersection != null || reservationExitRoad != null ||
                terminalReservationIntersection != null ||
                plannedRoute.Count != 2 || plannedRoute[0] != currentRoad || plannedRoute[1] != currentRoad ||
                currentRoad == null || continuation == null || continuation == currentRoad ||
                continuation.gameObject.scene != gameObject.scene ||
                angles == null || angles.Length != 3 || (side != -1 && side != 1) ||
                !(steer > 0f && steer <= maxSteerAngle && wheelbase > .5f && remaining >= 3f && remaining <= 8f) ||
                (testBrakingHorizon && steer > 35f) ||
                !(angles[0] > 0f && angles[1] > 0f && angles[2] > 0f &&
                  Mathf.Abs(angles[0]+angles[1]+angles[2]-180f)<.01f) || checkPose == null)
                throw new System.InvalidOperationException("Invalid stopped isolated turnaround plan.");
            var heading = Vector3.ProjectOnPlane(rb.rotation * Vector3.forward, Vector3.up).normalized;
            if (heading.sqrMagnitude < .99f) throw new System.InvalidOperationException("Invalid turnaround heading.");
            var right = Vector3.Cross(Vector3.up, heading);
            var rear = rb.position + heading * rearZ + right * rearX;
            if (checkPose(rear, 0f) != 0 ||
                !TryAppendDirectedPath(plannedRoute, currentRoad, isDrivingForwardOnRoad,
                    new List<SplineRoad> { currentRoad, continuation }))
                throw new System.InvalidOperationException("Turnaround start or return continuation rejected.");
            editorTurnaround = new EditorTurnaroundState {
                road=currentRoad, continuation=continuation, lifetime=turnaroundPlanningLifetime,
                incoming=isDrivingForwardOnRoad, steer=steer, side=side,
                brakingHorizonEnabled=testBrakingHorizon, wheelbase=wheelbase,
                curvature=Mathf.Tan(steer*Mathf.Deg2Rad)/wheelbase, rearX=rearX, rearZ=rearZ,
                initialRemaining=remaining, angles=(float[])angles.Clone(), heading=heading, right=right,
                referenceRear=rear, priorRoot=rb.position, checkPose=checkPose
            };
        }

        private static void EditorTurnPose(EditorTurnaroundState state, Vector3 rear, float yaw, float distance,
            float curvature, out Vector3 nextRear, out float nextYaw)
        {
            nextYaw = yaw + distance * curvature;
            nextRear = Mathf.Abs(curvature) < .00001f
                ? rear + distance * (state.heading*Mathf.Cos(yaw)+state.right*Mathf.Sin(yaw))
                : rear + state.heading*((Mathf.Sin(nextYaw)-Mathf.Sin(yaw))/curvature) +
                    state.right*((Mathf.Cos(yaw)-Mathf.Cos(nextYaw))/curvature);
        }

        private void StepEditorTurnaround()
        {
            var st = editorTurnaround;
            try
            {
                if (!editorPilotRoute || Application.isPlaying || currentRoad != st.road ||
                    isDrivingForwardOnRoad != st.incoming || !isWaitingForTurnaround ||
                    currentIntersectionReserved != null || queuedIntersection != null || reservationExitRoad != null)
                    throw new System.InvalidOperationException("Turnaround lost isolated route/ownership state.");
                float dt = Time.fixedDeltaTime;
                Vector3 h = Vector3.ProjectOnPlane(rb.rotation*Vector3.forward, Vector3.up).normalized;
                if (h.sqrMagnitude < .99f) throw new System.InvalidOperationException("Invalid turnaround heading.");
                float raw = Vector3.SignedAngle(st.heading,h,Vector3.up);
                st.yaw += Mathf.DeltaAngle(st.previousYaw,raw);
                st.previousYaw = raw;
                float speed = rb.linearVelocity.magnitude;
                Vector3 movement=rb.position-st.priorRoot;
                st.priorRoot=rb.position;
                st.distance += Vector3.ProjectOnPlane(movement,Vector3.up).magnitude;
                st.peak=Mathf.Max(st.peak,speed*3.6f);
                Vector3 rear = rb.position+h*st.rearZ+Vector3.Cross(Vector3.up,h)*st.rearX;
                if (st.checkPose(rear,st.yaw*Mathf.Deg2Rad)!=0)
                    throw new System.InvalidOperationException("Current padded footprint rejected.");
                if (st.occupancyAborted)
                {
                    SetDriveInputs(0f,braking,st.abortSteer);
                    st.abortStable=speed<.05f&&rb.angularVelocity.magnitude<.05f?
                        st.abortStable+1:0;
                    if(!st.resumeRequested)return;
                    st.resumeRequested=false;
                    st.resumeSamples=0;st.resumeRejection=-1;
                    if(!CanResumeEditorTurnaround(st))return;
                    float phaseYaw=Mathf.Clamp(st.side*st.yaw-st.cumulativeGoal,0f,st.angles[st.phase]);
                    float sign=st.phase==1?-1f:1f;
                    EditorTurnPose(st,st.referenceRear,st.referenceYaw,phaseYaw*Mathf.Deg2Rad/st.curvature*sign,
                        st.curvature*st.side*sign,out Vector3 expected,out _);
                    if(Vector3.ProjectOnPlane(rear-expected,Vector3.up).magnitude>.50f)return;
                    var clock=System.Diagnostics.Stopwatch.StartNew();
                    bool clear=NpcTurnaroundGeometry.RecheckRemaining(st.heading,rear,st.yaw*Mathf.Deg2Rad,
                        st.steer,st.side,st.wheelbase,st.angles,st.phase,st.checkPose,
                        out st.resumeSamples,out st.resumeRejection);
                    if(!clear)
                    {
                        Debug.Log("[ProceduralWorld] V9.2e4j4 RESUME REJECTED: "+st.resumeSamples+
                            " samples, reason "+st.resumeRejection+", "+clock.Elapsed.TotalMilliseconds.ToString("F3")+" ms.");
                        return;
                    }
                    // Do not reset phase/yaw/reference or consume route.
                    // Continue through the existing per-command horizon below.
                    st.occupancyAborted=false;st.abortReason=0;st.abortStable=0;
                    st.stable=0;st.stopping=false;
                    Debug.Log("[ProceduralWorld] V9.2e4j4 REMAINING PATH REVALIDATED: "+st.resumeSamples+
                        " samples, "+clock.Elapsed.TotalMilliseconds.ToString("F3")+" ms; explicit request consumed.");
                }
                if (st.phase == 3)
                {
                    st.stable = speed < .05f && rb.angularVelocity.magnitude < .05f ? st.stable+1 : 0;
                    SetDriveInputs(0f,braking,0f);
                    if (st.stable*dt < .5f)
                    {
                        if ((st.elapsed+=dt)>3f) throw new System.InvalidOperationException("Final native stop timed out.");
                        return;
                    }
                    float t=currentRoad.GetClosestT(rb.position);
                    float length=currentRoad.GetTotalLength(),station=currentRoad.TToDistance(t);
                    float remaining=st.incoming?length-station:station;
                    float lane=Vector3.ProjectOnPlane(rb.position-currentRoad.GetLanePosition(t,!st.incoming),Vector3.up).magnitude;
                    float headingError=Vector3.Angle(h,Vector3.ProjectOnPlane(currentRoad.GetTangent(t)*(st.incoming?-1f:1f),Vector3.up));
                    if (Mathf.Abs(st.side*st.yaw-180f)>2f || lane>.60f || headingError>10f ||
                        remaining<3f || remaining>Mathf.Min(length-2f,st.initialRemaining+12f) || st.reverse<.5f ||
                        plannedRoute.Count!=3 || plannedRoute[0]!=currentRoad || plannedRoute[1]!=currentRoad ||
                        !TryDirectedEntry(plannedRoute[2],DirectedExit(currentRoad,!st.incoming),out _))
                        throw new System.InvalidOperationException("Final alignment/route rejected: yaw "+st.yaw.ToString("F2")+
                            ", lane "+lane.ToString("F3")+", heading "+headingError.ToString("F2"));
                    // Consume exactly the completed incoming occurrence. No
                    // transform or velocity assignment; the remaining same
                    // road is now the physically verified outgoing leg.
                    plannedRoute.RemoveAt(0);
                    isDrivingForwardOnRoad=!st.incoming;
                    currentT=t;
                    isWaitingForTurnaround=false;
                    isWaitingInTraffic=false;
                    currentMotorTorque=0f;currentBrakeTorque=braking;
                    EditorPilotTurnaroundCompleted=true;
                    EditorPilotTurnaroundSummary="3 native phases, "+st.steps+" steps, yaw "+
                        (st.side*st.yaw).ToString("F2")+" deg, lane error "+lane.ToString("F3")+
                        " m, heading error "+headingError.ToString("F2")+" deg, traveled "+st.distance.ToString("F3")+
                        " m, reverse "+st.reverse.ToString("F3")+" m, peak "+st.peak.ToString("F2")+
                        " km/h, max rear-axle error "+st.maxError.ToString("F3")+" m";
                    editorTurnaround=null;
                    return;
                }
                float direction=st.phase==1?-1f:1f, steer=st.steer*st.side*direction;
                if (st.brakingHorizonEnabled)
                {
                    // Check before *any* new maneuver command, including
                    // initial launch. Only future overlap is an expected
                    // sticky abort; invalid input/asphalt remains a failure.
                    if (!NpcTurnaroundGeometry.CheckBrakingHorizon(st.heading,rear,st.yaw*Mathf.Deg2Rad,
                        speed,(int)direction,steer,st.wheelbase,st.checkPose,out int samples,out int reason,out float horizon))
                    {
                        if (reason!=2 || samples<=1)
                            throw new System.InvalidOperationException("Braking horizon invalid or current footprint rejected: "+reason);
                        st.occupancyAborted=true;
                        st.abortStable=0;st.resumeRequested=false;
                        st.abortReason=reason;
                        st.abortSteer=steer;
                        SetDriveInputs(0f,braking,steer);
                        Debug.Log("[ProceduralWorld] "+(st.phase==1?"V9.2e4j3 REVERSE":"V9.2e4j2 NATIVE")+" BRAKING TRIGGERED: "+samples+
                            " samples, horizon "+horizon.ToString("F3")+" m, speed "+speed.ToString("F3")+" m/s; sticky abort.");
                        return;
                    }
                }
                if(st.issued)
                {
                    if(direction<0f)st.reverse+=Mathf.Max(0f,-Vector3.Dot(movement,h));
                    if(speed>1f || Vector3.Dot(rb.linearVelocity,h)*direction<-.12f)
                        throw new System.InvalidOperationException("Maneuver speed/signed motion rejected.");
                    float phaseYaw=Mathf.Clamp(st.side*st.yaw-st.cumulativeGoal,0f,st.angles[st.phase]);
                    EditorTurnPose(st,st.referenceRear,st.referenceYaw,phaseYaw*Mathf.Deg2Rad/st.curvature*direction,
                        st.curvature*st.side*direction,out Vector3 expectedRear,out _);
                    float error=Vector3.ProjectOnPlane(rear-expectedRear,Vector3.up).magnitude;
                    st.maxError=Mathf.Max(st.maxError,error);
                    if(error>.50f)throw new System.InvalidOperationException("Rear-axle deviation "+error.ToString("F3"));
                    if(!st.brakingHorizonEnabled&&speed>.05f)
                    {
                        float horizon=.10f+speed*.25f+speed*speed/4f;
                        EditorTurnPose(st,rear,st.yaw*Mathf.Deg2Rad,horizon*direction,
                            st.curvature*st.side*direction,out Vector3 ahead,out float aheadYaw);
                        if(st.checkPose(ahead,aheadYaw)!=0)
                            throw new System.InvalidOperationException("Projected braking footprint rejected.");
                    }
                    float leftAfter=st.cumulativeGoal+st.angles[st.phase]-st.side*st.yaw;
                    st.stable=st.stopping&&Mathf.Abs(leftAfter)<=2f&&speed<.05f&&rb.angularVelocity.magnitude<.05f?st.stable+1:0;
                    if(st.stable*dt>=.5f)
                    {
                        float angle=st.angles[st.phase];
                        EditorTurnPose(st,st.referenceRear,st.referenceYaw,angle*Mathf.Deg2Rad/st.curvature*direction,
                            st.curvature*st.side*direction,out Vector3 nextRear,out float nextYaw);
                        st.referenceRear=nextRear;st.referenceYaw=nextYaw;st.cumulativeGoal+=angle;
                        Debug.Log("[ProceduralWorld] V9.2e2c AGENT TURNAROUND PHASE COMPLETE: "+(st.phase+1)+
                            "; yaw "+(st.side*st.yaw).ToString("F2")+" deg, max rear-axle error "+st.maxError.ToString("F3")+" m.");
                        st.phase++;st.stable=0;st.elapsed=0f;st.issued=false;st.stopping=false;
                        SetDriveInputs(0f,braking,0f);
                        return;
                    }
                }
                if((st.elapsed+=dt)>45f)throw new System.InvalidOperationException("Turnaround phase timed out.");
                float left=st.cumulativeGoal+st.angles[st.phase]-st.side*st.yaw;
                if(left < -2f)throw new System.InvalidOperationException("Yaw overshoot.");
                float desired=Mathf.Min(.60f,Mathf.Max(.10f,left*.025f));
                float along=Vector3.Dot(rb.linearVelocity,h)*direction;
                st.stopping=left<=.8f;
                float motor=0f,brakeInput=0f;
                if(st.stopping)brakeInput=braking;
                else if(along>desired+.06f)brakeInput=braking*.20f;
                else motor=direction*Mathf.Clamp((desired-along)*acceleration,acceleration*.075f,acceleration*.30f);
                SetDriveInputs(motor,brakeInput,steer);
                st.issued=true;st.steps++;
            }
            catch(System.Exception ex)
            {
                SetDriveInputs(0f,braking,0f);
                throw new System.InvalidOperationException("Agent turnaround phase "+(st.phase+1)+
                    ", yaw "+(st.side*st.yaw).ToString("F2")+", distance "+st.distance.ToString("F3")+
                    ", max error "+st.maxError.ToString("F3")+"; "+ex.Message,ex);
            }
        }

        public void StepEditorPilot()
        {
            if (Application.isPlaying || !editorPilotRoute || currentRoad == null ||
                !editorPilotPhysics.IsValid() || !editorPilotPhysics.Equals(gameObject.scene.GetPhysicsScene()) ||
                editorPilotPhysics.Equals(Physics.defaultPhysicsScene))
                throw new System.InvalidOperationException("Invalid isolated NPC pilot step.");
            FixedUpdate();
        }
#endif

        private void Start()
        {
            InitializeOnNetwork();
        }

        public void InitializeOnNetwork()
        {
            if (RoadNetworkManager.Instance == null || RoadNetworkManager.Instance.roads.Count == 0) return;

            if (currentRoad == null)
            {
                InitializeOnRoad(RoadNetworkManager.Instance.GetRandomRoad(), Random.value, Random.value > 0.5f, true);
            }
        }

        public void InitializeOnRoad(SplineRoad road, float t, bool isForwardDirection, bool snapToRoad)
        {
            EnsureActiveAgentRegistered();
            if (road == null || !road.IsUsable)
            {
                return;
            }

            unchecked { turnaroundPlanningLifetime++; }
            CancelTerminalTurnaroundReservation();
            ClearIntersectionState();
#if UNITY_EDITOR
            editorTurnaround = null;
            EditorPilotTurnaroundCompleted = false;
            EditorPilotTurnaroundSummary = null;
#endif
            isWaitingForTurnaround = false;
            currentRoad = road;
            currentT = Mathf.Clamp01(t);
            isDrivingForwardOnRoad = isForwardDirection;
            nextPlanTime = 0f;

            plannedRoute.Clear();
            plannedRoute.Add(currentRoad);
            finalDestinationRoad = null;
            PlanRouteToRandomDestination();

            Vector3 forward = currentRoad.GetTangent(currentT);
            if (!isDrivingForwardOnRoad)
            {
                forward = -forward;
            }

            if (snapToRoad)
            {
                transform.position = currentRoad.GetLanePosition(currentT, isDrivingForwardOnRoad) + Vector3.up * GetGroundClearanceOffset();
            }

            if (forward.sqrMagnitude > 0.01f)
            {
                transform.rotation = Quaternion.LookRotation(forward, Vector3.up);
            }
        }

        private static RoadIntersection DirectedExit(SplineRoad road, bool forward)
        {
            return road == null ? null : forward ? road.endIntersection : road.startIntersection;
        }

        private static bool TryDirectedEntry(SplineRoad road, RoadIntersection entry, out bool forward)
        {
            forward = false;
            if (road == null || !road.IsUsable || entry == null ||
                road.startIntersection == road.endIntersection) return false;
            if (road.startIntersection == entry) { forward = true; return true; }
            return road.endIntersection == entry;
        }

        private static bool TryRouteTailExit(List<SplineRoad> route, SplineRoad current, bool forward,
            out RoadIntersection exit)
        {
            exit = null;
            if (route == null || route.Count == 0 || route[0] != current || current == null) return false;
            exit = DirectedExit(current, forward);
            for (int i = 1; i < route.Count; i++)
            {
                if (!TryDirectedEntry(route[i], exit, out bool direction)) return false;
                exit = DirectedExit(route[i], direction);
            }
            return true;
        }

        private static bool TryAppendDirectedPath(List<SplineRoad> route, SplineRoad current, bool forward,
            List<SplineRoad> path)
        {
            if (!TryRouteTailExit(route, current, forward, out RoadIntersection exit) ||
                path == null || path.Count == 0 || path[0] != route[route.Count - 1]) return false;
            // Validate the complete extension before mutating the existing
            // plan. Repeated road references are meaningful directed legs.
            for (int i = 1; i < path.Count; i++)
            {
                if (!TryDirectedEntry(path[i], exit, out bool direction)) return false;
                exit = DirectedExit(path[i], direction);
            }
            for (int i = 1; i < path.Count && route.Count < MaxPlannedRouteSize; i++)
                route.Add(path[i]);
            return true;
        }

#if UNITY_EDITOR
        // Exercise the exact production append/tail logic without a scene
        // mutation or random destination selection.
        public static List<SplineRoad> EditorPilotAppendDirectedPath(SplineRoad start, bool forward,
            List<SplineRoad> path, out RoadIntersection tailExit)
        {
            var route = new List<SplineRoad> { start };
            if (!TryAppendDirectedPath(route, start, forward, path) ||
                !TryRouteTailExit(route, start, forward, out tailExit))
                throw new System.InvalidOperationException("NPC directed route append rejected path.");
            return route;
        }
#endif

        private void PlanRouteToRandomDestination()
        {
#if UNITY_EDITOR
            if (editorPilotRoute) return;
#endif
            if (Time.time < nextPlanTime) return;
            if (RoadNetworkManager.Instance == null || RoadNetworkManager.Instance.roads.Count == 0 || currentRoad == null) return;
            nextPlanTime = Time.time + PlanCooldown;

            if (plannedRoute.Count == 0 || plannedRoute[0] != currentRoad ||
                !TryRouteTailExit(plannedRoute, currentRoad, isDrivingForwardOnRoad, out _))
            {
                plannedRoute.Clear();
                plannedRoute.Add(currentRoad);
                finalDestinationRoad = null;
            }
            // Preview traffic must not consume the entire fleet at terminals
            // before runtime physical turnaround has been integrated.
            if (districtPreviewGuard)
            {
                bool valid = districtPreviewOwner != null;
                for (int i = 0; valid && i < plannedRoute.Count; i++)
                    valid = districtPreviewOwner.IsDistrictPreviewThroughRoad(plannedRoute[i]) &&
                        (i == 0 || plannedRoute[i] != plannedRoute[i - 1]);
                if (!valid)
                {
                    plannedRoute.Clear();
                    plannedRoute.Add(currentRoad);
                }
                finalDestinationRoad = null;
                // Reuse the directed tail/neighbor logic. Keep a short
                // non-backtracking continuation, not random terminal goals.
                while (plannedRoute.Count < 5)
                {
                    int priorCount = plannedRoute.Count;
                    AddRandomNeighborToRoute();
                    if (plannedRoute.Count == priorCount) break;
                }
                return;
            }
            if (finalDestinationRoad != null && plannedRoute.Count > 5) return;
            if (plannedRoute.Count == 1 && currentRoad == finalDestinationRoad) finalDestinationRoad = null;

            SplineRoad startRoad = plannedRoute[plannedRoute.Count - 1];
            if (!TryRouteTailExit(plannedRoute, currentRoad, isDrivingForwardOnRoad, out RoadIntersection exitIntersection) ||
                exitIntersection == null) return;
            if (finalDestinationRoad == null) finalDestinationRoad = RoadNetworkManager.Instance.GetRandomRoad();
            if (finalDestinationRoad == null || finalDestinationRoad == startRoad)
            {
                AddRandomNeighborToRoute();
                return;
            }

            List<SplineRoad> path = SplinePathfinder.FindRoadPath(startRoad, exitIntersection, finalDestinationRoad);
            if (!TryAppendDirectedPath(plannedRoute, currentRoad, isDrivingForwardOnRoad, path))
                AddRandomNeighborToRoute();
        }

        private static bool HasDistinctExitRoad(SplineRoad road, RoadIntersection exit)
        {
            if (exit == null || exit.connectedRoads == null) return false;
            foreach (SplineRoad candidate in exit.connectedRoads)
                if (candidate != road && TryDirectedEntry(candidate, exit, out _)) return true;
            return false;
        }

        private void AddRandomNeighborToRoute()
        {
            if (plannedRoute.Count == 0 || plannedRoute.Count >= MaxPlannedRouteSize ||
                !TryRouteTailExit(plannedRoute, currentRoad, isDrivingForwardOnRoad, out RoadIntersection exit) ||
                exit == null) return;
            SplineRoad last = plannedRoute[plannedRoute.Count - 1];
            var options = new List<SplineRoad>();
            if (exit.connectedRoads != null)
                foreach (SplineRoad candidate in exit.connectedRoads)
                    if (candidate != last && TryDirectedEntry(candidate, exit, out _) &&
                        (!districtPreviewGuard || (districtPreviewOwner != null &&
                            districtPreviewOwner.IsDistrictPreviewThroughRoad(candidate)))) options.Add(candidate);
            if (options.Count > 0)
                plannedRoute.Add(options[Random.Range(0, options.Count)]);
            else if (!districtPreviewGuard && TryDirectedEntry(last, exit, out _))
                plannedRoute.Add(last); // pending physical turnaround, never an instantaneous direction flip
        }

        private SplineRoad GetNextRoadForIntersection(RoadIntersection intersection)
        {
            if (intersection == null) return null;
            if (plannedRoute.Count > 1 && plannedRoute[0] == currentRoad)
            {
                SplineRoad next = plannedRoute[1];
                if (next == currentRoad) return null; // turnaround not yet physically implemented
                if (TryDirectedEntry(next, intersection, out _) &&
                    (!districtPreviewGuard || (districtPreviewOwner != null &&
                        districtPreviewOwner.IsDistrictPreviewThroughRoad(next)))) return next;
            }
#if UNITY_EDITOR
            if (editorPilotRoute) return null;
#endif
            // Never insert a fallback in front of a disconnected suffix.
            plannedRoute.Clear();
            plannedRoute.Add(currentRoad);
            finalDestinationRoad = null;
            AddRandomNeighborToRoute();
            return plannedRoute.Count > 1 && plannedRoute[1] != currentRoad ? plannedRoute[1] : null;
        }

        private bool DetermineEnterForward(SplineRoad nextRoad, RoadIntersection junction)
        {
            return nextRoad.startIntersection == junction;
        }

        public float GetGroundClearanceOffset()
        {
            ResolveWheelCollidersIfNeeded();

            float lowestWheelBottomLocalY = float.MaxValue;
            AddWheelBottomLocalY(frontLeftCollider, ref lowestWheelBottomLocalY);
            AddWheelBottomLocalY(frontRightCollider, ref lowestWheelBottomLocalY);
            AddWheelBottomLocalY(rearLeftCollider, ref lowestWheelBottomLocalY);
            AddWheelBottomLocalY(rearRightCollider, ref lowestWheelBottomLocalY);

            if (lowestWheelBottomLocalY == float.MaxValue)
            {
                return 0.5f;
            }

            return Mathf.Clamp(-lowestWheelBottomLocalY + 0.05f, 0.05f, 3f);
        }

        private bool districtPreviewGuard, districtPreviewFault;
        private NpcSpawner districtPreviewOwner;
        private Rigidbody districtPreviewPlayer;
        private Collider[] districtPreviewPlayerColliders;
        // Initial conservative preview tuning, not measured stopping-distance certification.
        private const float PreviewCruiseKmh = 30f;
        private const float PreviewJunctionKmh = 15f;
        // Higher ceiling only for an owned, curvature-checked connector.
        private const float PreviewGrantedJunctionKmh = 18f;
        private const float PreviewDeceleration = 2f;
        private const float PreviewReaction = .25f;
        private const float PreviewSensorRange = 28f;
        private static readonly RaycastHit[] previewCastBuffer = new RaycastHit[128];
        private static readonly Dictionary<long, double> previewLastContactStep = new Dictionary<long, double>();
        public static int DistrictPreviewNpcContacts { get; private set; }
        public static int DistrictPreviewPlayerContacts { get; private set; }
        public static int DistrictPreviewPredictiveBrakeSteps { get; private set; }
        public static int DistrictPreviewSaturatedQueries { get; private set; }
        public static float DistrictPreviewMaxContactSpeed { get; private set; }
        public static long DistrictPreviewFixedSamples { get; private set; }
        public static double DistrictPreviewFixedTotalMs { get; private set; }
        public static double DistrictPreviewFixedMaxMs { get; private set; }
        public static int DistrictPreviewSequentialGrants { get; private set; }
        public static int DistrictPreviewSequentialRejects { get; private set; }
        public static int DistrictPreviewConnectorCompletions { get; private set; }
        public static long DistrictPreviewJunctionPlanSamples { get; private set; }
        public static double DistrictPreviewJunctionPlanTotalMs { get; private set; }
        public static double DistrictPreviewJunctionPlanMaxMs { get; private set; }
        private static readonly double PreviewTickToMs = 1000d / System.Diagnostics.Stopwatch.Frequency;
        public bool HasDistrictPreviewFault => districtPreviewFault;
        public float DistrictPreviewJunctionWaitSeconds => previewJunctionWaitSeconds;
        public float DistrictPreviewLongestStopSeconds => previewLongestStop;
        public float DistrictPreviewMovedMeters => previewDistance;
        public int DistrictPreviewRoadChangesCount => previewRoadChanges;
        public int DistrictPreviewSequentialGrantsCount => previewSequentialGrants;
        private float previewStoppedSeconds, previewLongestStop, previewDistance, previewRemaining, previewCommand, previewTargetZ;
        private int previewRoadChanges;
        private int previewSequentialGrants, previewSequentialRejects, previewJunctionWaits;
        private float previewJunctionWaitSeconds;
        private bool previewWasJunctionWaiting;
        private string previewLastAdmissionReject;
        private bool previewPositionKnown, previewExitBlocked, previewPredictiveStop;
        private Vector3 previewLastPosition;
        private SplineRoad previewIntendedExit;
        private Rigidbody previewExitBlocker, previewPredictiveBlocker;
        private Collider previewObstacle;
        private string previewSensor, previewClassification;
        private float previewObstacleDistance;
        private int previewClearSideHits, previewClearRearHits;
        private int previewRoadCruiseSamples;
        private string previewNeighbourAssessment;
        private float previewNeighbourGap, previewNeighbourBudget;
        private Rigidbody previewFollowBody;
        private float previewFollowGap, previewFollowSpeed, previewFollowClosing, previewFollowDesired, previewFollowCap;
        private int previewFollowSteps, previewFollowComfortSteps, previewFollowEmergencySteps;
        private int previewArrivalGapBlocks;
        private int previewSharedJunctionGrants, previewReservedPathBlocks;
        private float previewNeighbourSpeedCap = PreviewCruiseKmh;
        private int previewLimitedSideSteps;
        private int previewRearResponsibilityHits, previewBrakeStarts;
        private bool previewWasEmergency;
        private string previewLastBrakeReason;
        private float previewLastBrakeTime, previewLastBrakeSpeed;
        private bool previewWasFullBrake;
        private int previewFullBrakeStarts;
        private string previewLastFullBrakeReason;
        private float previewLastFullBrakeTime;

        // Forward-only directed connector; planning is not ownership.
        private sealed class PreviewConnector
        {
            public SplineRoad Incoming, Outgoing;
            public RoadIntersection Node;
            public bool Forward;
            public float StartRemaining, EndStation, Wheelbase, RearX, RearZ, MaxCurvature;
            public Vector3 Heading;
            public Vector3[] Rear, Tangent;
            public NpcTurnaroundClearance Clearance;
            public int Checked, Progress;
        }
        private PreviewConnector previewConnector;
        private bool previewConnectorGranted, previewConnectorTracking;
        private int previewConnectorVariant, previewConnectorRejects, previewConnectorCompleted;
        private float previewConnectorRetry;
        private float previewDynamicBlockedSince = -1f;
        private int previewDynamicPoseRetries;
        private string previewConnectorStatus;
        private int previewEarlyCheckSteps, previewOpposingLaneClearSteps;
        private float previewConnectorSpeedCap;
        private float previewPassSpeed;
        private int previewCruiseSamples;
        private float previewCruiseErrorTotal, previewCruiseErrorMax;

        private void ResetPreviewConnector()
        {
            previewConnector = null;
            previewConnectorGranted = previewConnectorTracking = false;
            previewConnectorVariant = 0;
            previewConnectorRetry = 0f;
            previewDynamicBlockedSince = -1f;
            previewConnectorStatus = null;
            previewConnectorSpeedCap = 0f;
            previewPassSpeed = 0f;
        }

        private static Vector3 PreviewHorizontal(Vector3 p)
        {
            p.y = 0f;
            return p.normalized;
        }

        private Vector3 PreviewRearPosition(PreviewConnector c) =>
            transform.TransformPoint(new Vector3(c.RearX, 0f, c.RearZ));

        private bool TryMakePreviewConnector(RoadIntersection node, SplineRoad outgoing, int variant,
            out PreviewConnector c)
        {
            c = null;
            if (!TryDirectedEntry(outgoing, node, out bool forward) || !HasRequiredWheelColliders() ||
                districtPreviewOwner == null || districtPreviewOwner.DistrictPreviewSurfaces == null ||
                rb == null || !TryGetJunctionFootprint(out _, out _)) return false;
            BoxCollider body = rb.GetComponent<BoxCollider>();
            if (body == null) return false;
            float incomingLength = currentRoad.GetTotalLength(), outgoingLength = outgoing.GetTotalLength();
            float startRemaining = Mathf.Min(incomingLength * .5f,
                Mathf.Min(PreviewQueueStopBuffer(incomingLength) - 1.5f, 6f + 3f * (variant / 4)));
            float endStation = Mathf.Min(outgoingLength * .65f, 8f + 3f * ((variant / 2) % 2));
            if (startRemaining < 2f || endStation < 3f) return false;
            float at = currentRoad.DistanceToT(isDrivingForwardOnRoad ? incomingLength - startRemaining : startRemaining);
            float bt = outgoing.DistanceToT(forward ? endStation : outgoingLength - endStation);
            Vector3 ah = PreviewHorizontal(currentRoad.GetTangent(at) * (isDrivingForwardOnRoad ? 1f : -1f));
            Vector3 bh = PreviewHorizontal(outgoing.GetTangent(bt) * (forward ? 1f : -1f));
            if (ah.sqrMagnitude < .99f || bh.sqrMagnitude < .99f) return false;
            var wheels = new[] { frontLeftCollider, frontRightCollider, rearLeftCollider, rearRightCollider };
            NpcTurnaroundClearance clearance;
            try
            {
                clearance = new NpcTurnaroundClearance(Physics.defaultPhysicsScene, rb, body, wheels,
                    districtPreviewOwner.DistrictPreviewSurfaces.GetCurrentSurfaces(), rb.position, ah);
            }
            catch (System.ArgumentException) { return false; }
            catch (System.InvalidOperationException) { return false; }
            Vector3 a = currentRoad.GetLanePosition(at, isDrivingForwardOnRoad) + ah * clearance.RearZ +
                Vector3.Cross(Vector3.up, ah) * clearance.RearX;
            Vector3 d = outgoing.GetLanePosition(bt, forward) + bh * clearance.RearZ +
                Vector3.Cross(Vector3.up, bh) * clearance.RearX;
            float chord = Vector3.Distance(a, d);
            if (!float.IsFinite(chord) || chord < 2f || chord > 45f) return false;
            float handle = chord * (variant % 2 == 0 ? .35f : .50f);
            Vector3 b = a + ah * handle, cc = d - bh * handle;
            int count = Mathf.Max(12, Mathf.CeilToInt(3f * Mathf.Max(handle, Vector3.Distance(b, cc)) / .65f));
            if (count > 200) return false;
            var points = new Vector3[count + 1];
            var tangents = new Vector3[count + 1];
            float maxCurvature = .9f * Mathf.Tan(maxSteerAngle * Mathf.Deg2Rad) / clearance.Wheelbase;
            float peakCurvature = 0f;
            // Same cubic and derivatives, using local differences rather
            // than summing large absolute city coordinates at each sample.
            Vector3 ab = b-a, bc = cc-b, cd = d-cc, ac = cc-a, ad = d-a;
            Vector3 accStart = bc-ab, accEnd = cd-bc;
            for (int i = 0; i <= count; i++)
            {
                float t = i / (float)count, u = 1f - t;
                Vector3 p = i == count ? d : a + (3f*u*u*t*ab + 3f*u*t*t*ac + t*t*t*ad);
                Vector3 v = 3f*u*u*ab + 6f*u*t*bc + 3f*t*t*cd;
                Vector3 acc = 6f*u*accStart + 6f*t*accEnd;
                v.y = acc.y = 0f;
                float speed = v.magnitude;
                if (!(speed > .1f)) return false;
                float curvature = Mathf.Abs(Vector3.Cross(v, acc).y) / (speed*speed*speed);
                if (!float.IsFinite(curvature) || curvature > maxCurvature) return false;
                peakCurvature = Mathf.Max(peakCurvature, curvature);
                points[i] = p;
                tangents[i] = v / speed;
            }
            c = new PreviewConnector { Incoming = currentRoad, Outgoing = outgoing, Node = node, Forward = forward,
                StartRemaining = startRemaining, EndStation = endStation, Wheelbase = clearance.Wheelbase, RearX = clearance.RearX,
                RearZ = clearance.RearZ, Heading = ah, Rear = points, Tangent = tangents, Clearance = clearance,
                MaxCurvature = peakCurvature };
            return true;
        }

        private void RejectPreviewConnector(RoadIntersection node, SplineRoad outgoing, string reason)
        {
            previewConnector = null;
            previewDynamicBlockedSince = -1f;
            previewConnectorRejects++;
            previewConnectorVariant = (previewConnectorVariant + 1) % 12;
            previewConnectorRetry = Time.time + (previewConnectorVariant == 0 ? 1f : .2f);
            previewConnectorStatus = reason;
            // A different through-route may be feasible. Only change intent
            // before ownership, after all bounded variants failed; never U-turn.
            if (previewConnectorVariant != 0 || currentIntersectionReserved != null ||
                previewConnectorGranted || districtPreviewOwner == null || node == null ||
                node.connectedRoads == null) return;
            // Continue after the failed exit, not always from index zero.
            // At a junction with three or more exits the old first-match
            // rule could repeatedly alternate between two failed exits.
            int failedIndex = node.connectedRoads.IndexOf(outgoing);
            int exitCount = node.connectedRoads.Count;
            for (int offset = 1; offset <= exitCount; offset++)
            {
                SplineRoad alternative = node.connectedRoads[(failedIndex + offset) % exitCount];
                if (alternative == null || alternative == currentRoad || alternative == outgoing ||
                    !TryDirectedEntry(alternative, node, out _) ||
                    !districtPreviewOwner.IsDistrictPreviewThroughRoad(alternative)) continue;
                plannedRoute.Clear();
                plannedRoute.Add(currentRoad);
                plannedRoute.Add(alternative);
                finalDestinationRoad = null;
                previewConnectorStatus = reason + "; alternate through-route " + alternative.name;
                break;
            }
        }

        // The district spawner owns guarded NPC physics, visibility and pooling.
        // Legacy distance-based optimization must not override that ownership.
        internal bool IsDistrictPreviewGuarded => districtPreviewGuard;

        // Keep the order of vehicles approaching in the same directed lane.
        internal bool SharesDistrictPreviewApproach(NpcCarAgent other) => other == null ||
            currentRoad == null || other.currentRoad == null ||
            (currentRoad == other.currentRoad && isDrivingForwardOnRoad == other.isDrivingForwardOnRoad);

        internal bool ProtectsDistrictPreviewJunction(RoadIntersection node) =>
            districtPreviewGuard && node != null && currentIntersectionReserved == node &&
            (previewConnectorGranted || reservationExitRoad != null);

        private bool PreviewConnectorBodyBlocks(PreviewConnector c, JunctionFootprint own,
            Rigidbody other, Collider[] colliders)
        {
            if (other == null || !other.gameObject.activeInHierarchy) return false;
            if (!TryGetBodyFootprint(other, other.transform, colliders, out JunctionFootprint foreign,
                out Vector2 foreignHeading)) return true;
            // One current Rigidbody snapshot per synchronous occupancy query,
            // not one Unity native property read per sampled pose.
            Vector3 otherPosition = other.position;
            Vector2 otherRoot = Planar(otherPosition);
            for (int i = 0; i < c.Rear.Length; i++)
            {
                Vector2 heading = Planar(c.Tangent[i]);
                Vector2 root = Planar(c.Rear[i]) - heading * c.RearZ - RightOf(heading) * c.RearX;
                if (Mathf.Abs(otherPosition.y - c.Rear[i].y) <= 3f &&
                    FootprintSeparation(own, root, heading, .5f, foreign, otherRoot, foreignHeading) <= 0f)
                    return true;
            }
            return false;
        }

        // Admission-only short look ahead. Preserve the full existing
        // current-pose check. A body arriving within the next second can
        // block a new grant even if it does not yet occupy the connector.
        // This is deliberately not a timed reservation or permission to
        // ignore a body predicted to leave.
        private bool PreviewConnectorArrivalBlocks(PreviewConnector c, JunctionFootprint own,
            Rigidbody other, Collider[] colliders)
        {
            if (other == null || !other.gameObject.activeInHierarchy) return false;
            Vector3 position = other.position;
            Vector3 velocity3 = other.linearVelocity;
            float yaw = other.angularVelocity.y;
            Vector2 velocity = Planar(velocity3);
            if (!float.IsFinite(velocity3.x) || !float.IsFinite(velocity3.y) ||
                !float.IsFinite(velocity3.z) || !float.IsFinite(yaw)) return true;
            if (velocity3.sqrMagnitude == 0f && yaw == 0f) return false; // current pose checked already
            if (!TryGetBodyFootprint(other, other.transform, colliders, out JunctionFootprint foreign,
                out Vector2 foreignHeading)) return true;
            const int steps = 4;
            const float dt = .25f;
            Vector2 foreignRoot = Planar(position);
            float reach = own.Radius + foreign.Radius + .5f +
                velocity.magnitude + Mathf.Abs(yaw) * foreign.Radius;
            float pad = .5f + .5f * dt * Mathf.Abs(yaw) * foreign.Radius;
            Vector2 relativeTravel = velocity * (.5f * dt);
            for (int i = 0; i < c.Rear.Length; i++)
            {
                Vector2 heading = Planar(c.Tangent[i]);
                Vector2 root = Planar(c.Rear[i]) - heading * c.RearZ - RightOf(heading) * c.RearX;
                if ((root - foreignRoot).sqrMagnitude > reach * reach ||
                    Mathf.Abs(position.y - c.Rear[i].y) > 3f + Mathf.Abs(velocity3.y)) continue;
                for (int j = 0; j < steps; j++)
                {
                    float t = (j + .5f) * dt;
                    if (PreviewSweptSeparation(own, root, heading, pad, foreign,
                        foreignRoot + velocity * t, RotatePlanar(foreignHeading, yaw * t), relativeTravel) <= 0f) return true;
                }
            }
            return false;
        }

        private bool TryCheckPreviewConnectorGeometry(RoadIntersection node, SplineRoad outgoing)
        {
            if (!districtPreviewGuard || node == null || outgoing == null || outgoing == currentRoad ||
                districtPreviewOwner == null || !districtPreviewOwner.IsDistrictPreviewThroughRoad(outgoing))
                return false;
            if (previewConnectorGranted) return previewConnector != null && previewConnector.Node == node &&
                previewConnector.Outgoing == outgoing && previewConnector.Incoming == currentRoad;
            if (previewConnector != null && (previewConnector.Node != node ||
                previewConnector.Incoming != currentRoad || previewConnector.Outgoing != outgoing))
                ResetPreviewConnector();
            if (Time.time < previewConnectorRetry) return false;
            if (previewConnector == null && !TryMakePreviewConnector(node, outgoing, previewConnectorVariant, out previewConnector))
            {
                RejectPreviewConnector(node, outgoing, "geometry/curvature");
                return false;
            }
            PreviewConnector c = previewConnector;
            if (c.Checked < c.Rear.Length)
            {
                int i = c.Checked;
                float yaw = Vector3.SignedAngle(c.Heading, c.Tangent[i], Vector3.up) * Mathf.Deg2Rad;
                int rejection = c.Clearance.CheckPreviewConnectorPose(c.Rear[i], yaw);
                if (rejection == 3)
                {
                    // Wait briefly for traffic to clear the same sample rather
                    // than throw away an otherwise viable turn. Never grant
                    // while blocked. A bounded retry still permits alternatives.
                    if (previewDynamicBlockedSince < 0f) previewDynamicBlockedSince = Time.time;
                    previewDynamicPoseRetries++;
                    if (Time.time - previewDynamicBlockedSince < 2f)
                    {
                        previewConnectorRetry = Time.time + .25f;
                        previewConnectorStatus = "waiting for moving-body clearance " + i + "/" + c.Rear.Length;
                        return false;
                    }
                    RejectPreviewConnector(node, outgoing, "persistent dynamic body overlap");
                    return false;
                }
                previewDynamicBlockedSince = -1f;
                if (rejection != 0)
                {
                    RejectPreviewConnector(node, outgoing, rejection == 1 ? "asphalt support" : "body overlap");
                    return false;
                }
                c.Checked++;
                previewConnectorStatus = "checking " + c.Checked + "/" + c.Rear.Length;
                if (c.Checked < c.Rear.Length) return false;
            }
            previewConnectorStatus = "geometry ready";
            return true;
        }

        private struct PreviewReservationPose
        {
            public Vector2 Root, Heading;
            public PreviewReservationPose(Vector2 root,Vector2 heading) { Root=root;Heading=heading; }
        }

        private struct PreviewReservationSweep
        {
            public Vector2 Root, Heading;
            public JunctionFootprint Body;
        }

        private static Vector2 PreviewConnectorRootAt(PreviewConnector c,int i)
        {
            Vector2 heading=Planar(c.Tangent[i]);
            return Planar(c.Rear[i])-heading*c.RearZ-RightOf(heading)*c.RearX;
        }

        private static bool AppendPreviewReservationLanePose(List<PreviewReservationPose> path,
            SplineRoad road,float station,bool forward)
        {
            float t=road.DistanceToT(station);
            Vector2 h=Planar(road.GetTangent(t)*(forward?1f:-1f)).normalized;
            if (h.sqrMagnitude<.99f) return false;
            path.Add(new PreviewReservationPose(Planar(road.GetLanePosition(t,forward)),h));
            return true;
        }

        // Include actual pose, incoming approach, connector and exit
        // storage. Keep the owner's connector until its real handover;
        // progress alone must not release a conflicting turn.
        private bool PreviewBuildReservationPath(PreviewConnector c,RoadIntersection node,List<PreviewReservationPose> path)
        {
            path.Clear();
            if (rb==null || currentRoad==null) return false;
            Vector2 actual=Planar(transform.forward).normalized;
            if (actual.sqrMagnitude<.99f) return false;
            SplineRoad exit;
            bool forward;
            float start;
            if (c!=null)
            {
                if (c.Node!=node || c.Rear==null || c.Rear.Length<2) return false;
                if (!previewConnectorTracking || !previewConnectorGranted)
                {
                    path.Add(new PreviewReservationPose(Planar(rb.position),actual));
                    float total=currentRoad.GetTotalLength(),station=currentRoad.TToDistance(currentT);
                    float remaining=isDrivingForwardOnRoad?total-station:station;
                    float span=Mathf.Max(0f,remaining-c.StartRemaining);
                    int steps=Mathf.CeilToInt(span);
                    if (steps>40) return false;
                    for (int i=1;i<=steps;i++)
                    {
                        float dist=station+(isDrivingForwardOnRoad?1f:-1f)*span*i/steps;
                        if (!AppendPreviewReservationLanePose(path,currentRoad,dist,isDrivingForwardOnRoad)) return false;
                    }
                }
                else
                {
                    // The actual body must still be close to its planned
                    // path. If tracking has deviated, no concurrent grant.
                    int nearest=Mathf.Clamp(c.Progress,0,c.Rear.Length-1);
                    if ((Planar(rb.position)-PreviewConnectorRootAt(c,nearest)).sqrMagnitude>.5f*.5f ||
                        Vector2.Dot(actual,Planar(c.Tangent[nearest]))<.998f) return false;
                }
                for (int i=0;i<c.Rear.Length;i++)
                    path.Add(new PreviewReservationPose(PreviewConnectorRootAt(c,i),Planar(c.Tangent[i])));
                exit=c.Outgoing;forward=c.Forward;start=c.EndStation;
            }
            else
            {
                if (reservationExitRoad==null || currentRoad!=reservationExitRoad) return false;
                path.Add(new PreviewReservationPose(Planar(rb.position),actual));
                exit=reservationExitRoad;forward=isDrivingForwardOnRoad;
                float station=exit.TToDistance(exit.GetPreviewClosestT(rb.position));
                start=forward?station:exit.GetTotalLength()-station;
            }
            if (exit==null) return false;
            float length=exit.GetTotalLength();
            float end=Mathf.Min(length,Mathf.Max(start,Mathf.Min(IntersectionExitClearance,length*.5f))+2f);
            int exitSteps=Mathf.Max(1,Mathf.CeilToInt(end-start));
            if (exitSteps>40) return false;
            for (int i=0;i<=exitSteps;i++)
            {
                float dist=Mathf.Lerp(start,end,i/(float)exitSteps);
                if (!AppendPreviewReservationLanePose(path,exit,forward?dist:length-dist,forward)) return false;
            }
            return path.Count>=2;
        }

        // Bound each continuous chord by an oriented swept rectangle.
        // Translation is projected separately on its lateral/longitudinal
        // axes; angular motion of every footprint point is bounded by r*angle.
        // .75m per body reserves tracking and sample deviation. This is
        // deliberately conservative and does not assume time coordination.
        private static bool BuildPreviewReservationSweeps(List<PreviewReservationPose> path,JunctionFootprint body,
            List<PreviewReservationSweep> sweeps)
        {
            sweeps.Clear();
            for (int i=1;i<path.Count;i++)
            {
                var a=path[i-1];var b=path[i];
                Vector2 delta=b.Root-a.Root;
                if (a.Heading.sqrMagnitude<.99f || b.Heading.sqrMagnitude<.99f ||
                    delta.sqrMagnitude>16f) return false;
                float angle=Mathf.Acos(Mathf.Clamp(Vector2.Dot(a.Heading,b.Heading),-1f,1f));
                if (!float.IsFinite(angle) || angle>1f) return false;
                float pad=.75f+body.Radius*angle;
                Vector2 right=RightOf(a.Heading);
                JunctionFootprint swept=body;
                swept.half+=new Vector2(pad+Mathf.Abs(Vector2.Dot(delta,right))*.5f,
                    pad+Mathf.Abs(Vector2.Dot(delta,a.Heading))*.5f);
                sweeps.Add(new PreviewReservationSweep { Root=a.Root+delta*.5f,Heading=a.Heading,Body=swept });
            }
            return sweeps.Count>0;
        }

        private readonly List<PreviewReservationPose> previewReservationPath=new List<PreviewReservationPose>(256);
        private readonly List<PreviewReservationPose> previewOtherReservationPath=new List<PreviewReservationPose>(256);
        private readonly List<PreviewReservationPose> previewExitSamples=new List<PreviewReservationPose>(64);
        private readonly List<PreviewReservationSweep> previewReservationSweeps=new List<PreviewReservationSweep>(256);
        private readonly List<PreviewReservationSweep> previewOtherReservationSweeps=new List<PreviewReservationSweep>(256);

        private bool PreviewReservedPathsClear(PreviewConnector candidate,JunctionFootprint own,
            NpcCarAgent owner,RoadIntersection node)
        {
            if (owner==null || !owner.districtPreviewGuard || !owner.isActiveAndEnabled ||
                owner.currentIntersectionReserved!=node || owner.districtPreviewFault ||
                !owner.TryGetJunctionFootprint(out JunctionFootprint foreign,out _) ||
                !PreviewBuildReservationPath(candidate,node,previewReservationPath) ||
                !owner.PreviewBuildReservationPath(owner.previewConnectorGranted?owner.previewConnector:null,node,previewOtherReservationPath) ||
                !BuildPreviewReservationSweeps(previewReservationPath,own,previewReservationSweeps) ||
                !BuildPreviewReservationSweeps(previewOtherReservationPath,foreign,previewOtherReservationSweeps)) return false;
            foreach (var a in previewReservationSweeps)
                foreach (var b in previewOtherReservationSweeps)
                {
                    float reach=a.Body.Radius+b.Body.Radius;
                    if ((a.Root-b.Root).sqrMagnitude>reach*reach) continue;
                    if (!(FootprintSeparation(a.Body,a.Root,a.Heading,0f,b.Body,b.Root,b.Heading)>0f)) return false;
                }
            return true;
        }

        private bool TryPreparePreviewConnector(RoadIntersection node, SplineRoad outgoing, HashSet<NpcCarAgent> owners,
            NpcCarAgent sameDirLeader = null)
        {
            if (previewConnectorGranted) return previewConnector != null && previewConnector.Node == node &&
                previewConnector.Outgoing == outgoing && previewConnector.Incoming == currentRoad;
            if (!TryCheckPreviewConnectorGeometry(node, outgoing)) return false;
            PreviewConnector c = previewConnector;
            // Recheck live traffic over the sampled connector before admission.
            if (!TryGetJunctionFootprint(out JunctionFootprint own, out _)) return false;
            if (districtPreviewOwner != null)
            {
                foreach (var go in districtPreviewOwner.DistrictPreviewActiveNpcs)
                {
                    if (go == null || go == gameObject || !go.activeInHierarchy) continue;
                    var other = go.GetComponent<NpcCarAgent>();
                    if (other == null || other.rb == null) return false;
                    // Same-direction leader is explicitly verified by PreviewSameDirectionFollowSafe
                    // (rear progress, physical separation, and full braking envelope).
                    if (other == sameDirLeader) continue;
                    if (PreviewConnectorBodyBlocks(c, own, other.rb, other.obstacleBodyColliders))
                    {
                        previewExitBlocker = other.rb;
                        previewConnectorStatus = "live connector occupied";
                        previewLastAdmissionReject = previewConnectorStatus;
                        return false;
                    }
                    if (PreviewConnectorArrivalBlocks(c, own, other.rb, other.obstacleBodyColliders))
                    {
                        previewExitBlocker = other.rb;
                        previewConnectorStatus = "approaching NPC predicted connector conflict";
                        previewLastAdmissionReject = previewConnectorStatus;
                        previewArrivalGapBlocks++;
                        return false;
                    }
                }
            }
            if (districtPreviewPlayer != null && PreviewConnectorBodyBlocks(c, own, districtPreviewPlayer, districtPreviewPlayerColliders))
            {
                previewExitBlocker = districtPreviewPlayer;
                previewConnectorStatus = "player occupies connector";
                previewLastAdmissionReject = previewConnectorStatus;
                return false;
            }
            if (districtPreviewPlayer != null && PreviewConnectorArrivalBlocks(c, own, districtPreviewPlayer, districtPreviewPlayerColliders))
            {
                previewExitBlocker = districtPreviewPlayer;
                previewConnectorStatus = "approaching player predicted connector conflict";
                previewLastAdmissionReject = previewConnectorStatus;
                previewArrivalGapBlocks++;
                return false;
            }
            float station = currentRoad.TToDistance(currentT);
            float remaining = isDrivingForwardOnRoad ? currentRoad.GetTotalLength() - station : station;
            if (remaining + 1f < c.StartRemaining)
            {
                RejectPreviewConnector(node, outgoing, "passed connector start");
                previewLastAdmissionReject = "passed connector start";
                return false;
            }
            // A second grant is permitted only when reserved movement
            // envelopes are disjoint, OR for one safe same-direction follower.
            if (owners != null)
            {
                foreach (var owner in owners)
                {
                    if (owner == sameDirLeader) continue;
                    if (!PreviewReservedPathsClear(c,own,owner,node))
                    {
                        previewExitBlocker = owner != null ? owner.rb : null;
                        previewConnectorStatus = "reserved movement conflict";
                        previewLastAdmissionReject = previewConnectorStatus;
                        previewReservedPathBlocks++;
                        return false;
                    }
                }
                if (owners.Count > 0) previewSharedJunctionGrants++;
            }
            // Pick one conservative speed for this maneuver. The 15% curvature
            // reserve allows ordinary steering corrections without changing it.
            previewPassSpeed = Mathf.Min(targetSpeed, curveSpeed,
                PreviewCurvatureSpeed(c.MaxCurvature * 1.15f));
            previewConnectorGranted = true;
            previewConnectorStatus = sameDirLeader != null ? "granted sequential" : "granted";
            return true;
        }

        private Vector3 PreviewConnectorTarget(float remaining, out bool complete, out bool blocked)
        {
            PreviewConnector c = previewConnector;
            complete = false;
            blocked = false;
            previewConnectorTracking = false;
            Vector3 rear = PreviewRearPosition(c);
            int last = c.Rear.Length - 1;
            if (c.Progress == 0 && remaining > c.StartRemaining + 2f)
            {
                float station = Mathf.Max(c.StartRemaining, remaining - lookAheadDistance);
                float t = currentRoad.DistanceToT(isDrivingForwardOnRoad ? currentRoad.GetTotalLength() - station : station);
                return currentRoad.GetLanePosition(t, isDrivingForwardOnRoad);
            }
            previewConnectorTracking = true;
            int nearest = c.Progress;
            float best = float.PositiveInfinity;
            for (int i = c.Progress; i <= Mathf.Min(last, c.Progress + 12); i++)
            {
                float sq = (Planar(c.Rear[i]) - Planar(rear)).sqrMagnitude;
                if (sq < best) { best = sq; nearest = i; }
            }
            c.Progress = nearest;
            Vector3 heading = PreviewHorizontal(transform.forward);
            float endDistance = Vector2.Distance(Planar(rear), Planar(c.Rear[last]));
            complete = nearest >= last - 3 && endDistance <= 1.6f &&
                Vector3.Dot(heading, c.Tangent[last]) >= .90f;
            if (complete) return c.Rear[last];
            int target = nearest;
            float travel = 0f;
            while (target < last && travel < 4f)
            {
                travel += Vector2.Distance(Planar(c.Rear[target]), Planar(c.Rear[target+1]));
                target++;
            }
            Vector3 p = c.Rear[target];
            if (best > 6.25f || transform.InverseTransformPoint(p).z <= .2f)
            {
                blocked = true;
                previewConnectorStatus = "tracking deviation/target behind";
            }
            else previewConnectorStatus = "tracking " + nearest + "/" + last;
            return p;
        }

        // Provisional lateral acceleration envelope; not measured grip.
        // Existing braking, ACC, prediction and reservation limits still win.
        private static float PreviewCurvatureSpeed(float curvature)
        {
            const float lateralAcceleration = 1.75f;
            return Mathf.Min(PreviewGrantedJunctionKmh,
                3.6f * Mathf.Sqrt(lateralAcceleration / Mathf.Max(.001f, Mathf.Abs(curvature))));
        }

        private float PreviewConnectorSteer(Vector3 target)
        {
            PreviewConnector c = previewConnector;
            Vector3 local = transform.InverseTransformVector(target - PreviewRearPosition(c));
            float sq = local.x * local.x + local.z * local.z;
            if (sq < .01f || local.z <= 0f) return 0f;
            return Mathf.Atan2(2f * c.Wheelbase * local.x, sq) * Mathf.Rad2Deg;
        }

        public string DistrictPreviewTrafficSummary()
        {
            string RoadName(SplineRoad road) => road != null ? road.name : "none";
            string NodeName(RoadIntersection node) => node != null ? node.name : "none";
            string BodyName(Rigidbody body) => body != null ? body.name + "#" + body.GetInstanceID() : "none";
            return "agent " + name + "#" + GetInstanceID() + " body " + BodyName(rb) + " pos " + transform.position.ToString("F1") +
                " road " + RoadName(currentRoad) + (isDrivingForwardOnRoad ? " forward" : " reverse") +
                " remaining " + previewRemaining.ToString("F1") + "m, next " + RoadName(previewIntendedExit) +
                ", speed/command " + CurrentSpeedKmh.ToString("F1") + "/" + previewCommand.ToString("F1") +
                ", targetZ " + previewTargetZ.ToString("F1") + ", stopped/max " +
                previewStoppedSeconds.ToString("F1") + "/" + previewLongestStop.ToString("F1") + "s, moved " +
                previewDistance.ToString("F1") + "m, road changes " + previewRoadChanges +
                ", owner " + NodeName(currentIntersectionReserved) + "/" +
                (currentIntersectionReserved != null && currentIntersectionReserved.HasEntry(this)) +
                ", node owners/bypasses " + (currentIntersectionReserved != null ? currentIntersectionReserved.DistrictPreviewOwnerCount : 0) +
                "/" + (currentIntersectionReserved != null ? currentIntersectionReserved.DistrictPreviewBypassGrants : 0) +
                ", queued " + NodeName(queuedIntersection) + "/" +
                (queuedIntersection != null && queuedIntersection.HasQueuedEntry(this)) +
                ", held exit " + RoadName(reservationExitRoad) + ", wait junction/traffic/terminal/fault " +
                isWaitingAtIntersection + "/" + isWaitingInTraffic + "/" + isWaitingForTurnaround + "/" + districtPreviewFault +
                ", connector " + (previewConnectorStatus ?? "none") + ", rejects/completed " + previewConnectorRejects + "/" + previewConnectorCompleted +
                ", sequential grants/rejects " + previewSequentialGrants + "/" + previewSequentialRejects +
                ", junction waits/time " + previewJunctionWaits + "/" + previewJunctionWaitSeconds.ToString("F1") + "s" +
                ", last reject " + (previewLastAdmissionReject ?? "none") +
                ", early checks/opposing clear " + previewEarlyCheckSteps + "/" + previewOpposingLaneClearSteps +
                ", dynamic pose retries " + previewDynamicPoseRetries +
                ", predicted arrival gap blocks " + previewArrivalGapBlocks +
                ", shared junction grants/path blocks " + previewSharedJunctionGrants + "/" + previewReservedPathBlocks +
                ", connector speed cap " + previewConnectorSpeedCap.ToString("F1") + "km/h" +
                ", clear junction cruise samples/avg/max error " + previewCruiseSamples + "/" +
                (previewCruiseSamples > 0 ? previewCruiseErrorTotal / previewCruiseSamples : 0f).ToString("F2") +
                "/" + previewCruiseErrorMax.ToString("F2") + "km/h" +
                ", exit blocked " + previewExitBlocked + " by " + BodyName(previewExitBlocker) +
                ", predictive " + previewPredictiveStop + " by " + BodyName(previewPredictiveBlocker) +
                ", lane perception clear side/rear hits " + previewClearSideHits + "/" + previewClearRearHits +
                ", last neighbour assessment " + (previewNeighbourAssessment ?? "none") +
                " gap/budget " + previewNeighbourGap.ToString("F2") + "/" + previewNeighbourBudget.ToString("F2") + "m" +
                ", rear-responsibility hits " + previewRearResponsibilityHits +
                ", full brake starts " + previewFullBrakeStarts + " last " + (previewLastFullBrakeReason ?? "none") +
                ", emergency starts " + previewBrakeStarts + ", last brake " + (previewLastBrakeReason ?? "none") +
                " at " + previewLastBrakeTime.ToString("F2") + "s speed " + previewLastBrakeSpeed.ToString("F1") + "km/h" +
                ", side-limited steps/cap " + previewLimitedSideSteps + "/" + previewNeighbourSpeedCap.ToString("F1") + "km/h" +
                ", clear road comfort steps " + previewRoadCruiseSamples +
                ", following steps/comfort/emergency " + previewFollowSteps + "/" + previewFollowComfortSteps + "/" + previewFollowEmergencySteps +
                ", lead " + BodyName(previewFollowBody) + " gap/desired " + previewFollowGap.ToString("F2") + "/" + previewFollowDesired.ToString("F2") + "m" +
                ", lead/closing/cap " + previewFollowSpeed.ToString("F2") + "/" + previewFollowClosing.ToString("F2") + "/" + previewFollowCap.ToString("F2") + "km/h" +
                ", sensor " + (previewSensor ?? "none") + " obstacle " +
                (previewObstacle != null ? previewObstacle.name + "/" + BodyName(previewObstacle.attachedRigidbody) : "none") +
                " " + previewObstacleDistance.ToString("F1") + "m " + (previewClassification ?? "");
        }

        // Request only enough additional queue setback to leave room for
        // the previous reservation's existing outgoing-road clearance.
        private static float PreviewQueueStopBuffer(float length) =>
            Mathf.Max(JunctionStopBuffer, Mathf.Min(14f, length - Mathf.Min(IntersectionExitClearance, length * .5f) - 2f));

        // Admission-only check, called by the existing arbiter before a new
        // grant. Never revoke a live owner, never exempt an obstacle.
        internal bool CanEnterDistrictPreviewExit(RoadIntersection node, SplineRoad outgoing, HashSet<NpcCarAgent> owners = null)
        {
            long planStart = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                return EvaluateDistrictPreviewExit(node, outgoing, owners);
            }
            finally
            {
                double elapsedMs = (System.Diagnostics.Stopwatch.GetTimestamp() - planStart) * PreviewTickToMs;
                DistrictPreviewJunctionPlanSamples++;
                DistrictPreviewJunctionPlanTotalMs += elapsedMs;
                DistrictPreviewJunctionPlanMaxMs = System.Math.Max(DistrictPreviewJunctionPlanMaxMs, elapsedMs);
            }
        }

        private bool IsSameDirectionMovement(NpcCarAgent owner, RoadIntersection node, SplineRoad outgoing, bool exitForward)
        {
            if (owner == null || owner == this || !owner.districtPreviewGuard || !owner.isActiveAndEnabled ||
                owner.currentIntersectionReserved != node || owner.reservationApproachRoad != currentRoad ||
                owner.reservationApproachForward != isDrivingForwardOnRoad || owner.reservationExitForward != exitForward)
                return false;
            SplineRoad ownerExit = owner.previewConnectorGranted && owner.previewConnector != null
                ? owner.previewConnector.Outgoing
                : owner.reservationExitRoad;
            return ownerExit == outgoing;
        }

        private bool PreviewSameDirectionFollowSafe(NpcCarAgent leader, RoadIntersection node, SplineRoad outgoing,
            bool exitForward, float outgoingLength, JunctionFootprint own, Vector2 ownHeading,
            out float extendedExitClear, out string rejectReason)
        {
            extendedExitClear = Mathf.Min(IntersectionExitClearance, outgoingLength * .5f);
            rejectReason = null;

            if (leader == null || leader.districtPreviewFault || leader.isWaitingForTurnaround ||
                leader.IsControlledExternally || leader.rb == null || leader.rb.isKinematic ||
                !leader.TryGetJunctionFootprint(out JunctionFootprint leaderFp, out Vector2 leaderHeading))
            {
                rejectReason = "sequential leader invalid";
                return false;
            }

            float ownLength = own.half.y * 2f;
            float leaderLength = leaderFp.half.y * 2f;
            if (outgoingLength < ownLength + leaderLength + 4.0f)
            {
                rejectReason = "sequential exit capacity";
                return false;
            }

            Vector2 ownRoot = Planar(rb.position);
            Vector2 leaderRoot = Planar(leader.rb.position);
            if (FootprintSeparation(own, ownRoot, ownHeading, JunctionFootprintMargin,
                leaderFp, leaderRoot, leaderHeading) <= 0f)
            {
                rejectReason = "sequential body clearance";
                return false;
            }

            float leaderForwardSpeed = Vector2.Dot(Planar(leader.rb.linearVelocity), leaderHeading);
            if (leaderForwardSpeed < -0.1f)
            {
                rejectReason = "sequential leader reversing";
                return false;
            }
            if (leader.isWaitingInTraffic || leader.previewPredictiveStop || leader.previewExitBlocked)
            {
                rejectReason = "sequential leader braking";
                return false;
            }

            Vector2 ownFrontPos = ownRoot + RightOf(ownHeading) * own.center.x + ownHeading * (own.center.y + own.half.y);
            Vector2 leaderRearPos = leaderRoot + RightOf(leaderHeading) * leaderFp.center.x + leaderHeading * (leaderFp.center.y - leaderFp.half.y);
            Vector2 gapVec = leaderRearPos - ownFrontPos;
            float bumperGap = Vector2.Dot(gapVec, ownHeading);
            float directGap = gapVec.magnitude;
            float effectiveGap = Mathf.Min(bumperGap, directGap);

            float approachSpeed = Mathf.Max(rb.linearVelocity.magnitude, PreviewGrantedJunctionKmh / 3.6f);
            float requiredBrakingGap = PreviewStoppingTravel(approachSpeed) + JunctionFootprintMargin + 2.5f;
            if (bumperGap <= 0f || effectiveGap < requiredBrakingGap)
            {
                rejectReason = "sequential braking envelope";
                return false;
            }

            float combinedCapacitySpan = ownLength + leaderLength + 4.0f;

            // Require actual physical rear progress past the follower's connector approach
            // or cleared onto the outgoing road with enough room to store the follower behind.
            if (leader.currentRoad == currentRoad)
            {
                if (leaderForwardSpeed < 0.5f)
                {
                    rejectReason = "sequential leader stalled";
                    return false;
                }
                float ownStation = currentRoad.TToDistance(currentT);
                float leaderStation = currentRoad.TToDistance(currentRoad.GetPreviewClosestT(leader.rb.position));
                float along = (leaderStation - ownStation) * (isDrivingForwardOnRoad ? 1f : -1f);
                if (along <= own.half.y + leaderFp.half.y + 1.0f)
                {
                    rejectReason = "sequential leader rear progress";
                    return false;
                }
                if (leader.previewConnectorGranted && leader.previewConnector != null && leader.previewConnector.Progress < 2)
                {
                    rejectReason = "sequential leader at connector start";
                    return false;
                }
                extendedExitClear = Mathf.Min(outgoingLength, Mathf.Max(extendedExitClear, combinedCapacitySpan));
            }
            else if (leader.currentRoad == outgoing)
            {
                float leaderExitStation = outgoing.TToDistance(outgoing.GetPreviewClosestT(leader.rb.position));
                float leaderExitProgress = exitForward ? leaderExitStation : outgoingLength - leaderExitStation;
                float leaderRearExit = leaderExitProgress - (leaderFp.half.y - leaderFp.center.y);
                if (leaderRearExit <= 0f)
                {
                    rejectReason = "sequential leader rear at exit entry";
                    return false;
                }
                if (leaderForwardSpeed < 0.5f && leaderRearExit < ownLength + 3.0f)
                {
                    rejectReason = "sequential leader stopped near exit";
                    return false;
                }
                extendedExitClear = Mathf.Min(outgoingLength,
                    Mathf.Max(extendedExitClear, combinedCapacitySpan, leaderRearExit + ownLength + 2.5f));
            }
            else
            {
                rejectReason = "sequential leader road mismatch";
                return false;
            }

            return true;
        }

        private bool EvaluateDistrictPreviewExit(RoadIntersection node, SplineRoad outgoing, HashSet<NpcCarAgent> owners = null)
        {
            previewExitBlocked = true;
            previewExitBlocker = null;
            previewExitSamples.Clear();
            if (!districtPreviewGuard || districtPreviewOwner == null ||
                outgoing == null || outgoing == currentRoad || !districtPreviewOwner.IsDistrictPreviewThroughRoad(outgoing) ||
                !TryDirectedEntry(outgoing, node, out bool forward) ||
                !TryGetJunctionFootprint(out JunctionFootprint own, out Vector2 ownHeading))
            {
                previewLastAdmissionReject = "invalid preview exit state";
                return false;
            }
            float length = outgoing.GetTotalLength();
            float clear = Mathf.Min(IntersectionExitClearance, length * .5f);

            // Detect at most one same-direction leader among current owners.
            NpcCarAgent sameDirLeader = null;
            int sameDirCount = 0;
            if (owners != null)
            {
                foreach (var owner in owners)
                {
                    if (IsSameDirectionMovement(owner, node, outgoing, forward))
                    {
                        sameDirLeader = owner;
                        sameDirCount++;
                    }
                }
            }
            if (sameDirCount > 1)
            {
                previewSequentialRejects++;
                DistrictPreviewSequentialRejects++;
                previewLastAdmissionReject = "sequential depth limit";
                return false;
            }
            if (sameDirLeader != null)
            {
                if (!PreviewSameDirectionFollowSafe(sameDirLeader, node, outgoing, forward, length, own, ownHeading,
                    out float seqClear, out string seqReason))
                {
                    previewExitBlocker = sameDirLeader.rb;
                    previewSequentialRejects++;
                    DistrictPreviewSequentialRejects++;
                    previewLastAdmissionReject = seqReason;
                    return false;
                }
                clear = seqClear;
            }

            Vector3 entry = outgoing.GetLanePosition(forward ? 0f : 1f, forward);
            var active = districtPreviewOwner.DistrictPreviewActiveNpcs;
            for (int i = 0; i < active.Count; i++)
            {
                GameObject go = active[i];
                if (go == null || go == gameObject || !go.activeInHierarchy) continue;
                NpcCarAgent other = go.GetComponent<NpcCarAgent>();
                if (other == null || other.rb == null) return false;
                if (other == sameDirLeader) continue;
                if (PreviewExitBodyBlocks(outgoing, forward, length, clear, entry, own, other.rb, other.obstacleBodyColliders))
                {
                    previewExitBlocker = other.rb;
                    previewLastAdmissionReject = "exit lane occupied";
                    if (sameDirLeader != null) { previewSequentialRejects++; DistrictPreviewSequentialRejects++; }
                    return false;
                }
            }
            if (districtPreviewPlayer != null &&
                PreviewExitBodyBlocks(outgoing, forward, length, clear, entry, own, districtPreviewPlayer, districtPreviewPlayerColliders))
            {
                previewExitBlocker = districtPreviewPlayer;
                previewLastAdmissionReject = "player blocks exit lane";
                if (sameDirLeader != null) { previewSequentialRejects++; DistrictPreviewSequentialRejects++; }
                return false;
            }
            if (!TryPreparePreviewConnector(node, outgoing, owners, sameDirLeader))
            {
                if (sameDirLeader != null) { previewSequentialRejects++; DistrictPreviewSequentialRejects++; }
                return false;
            }
            if (sameDirLeader != null)
            {
                previewSequentialGrants++;
                DistrictPreviewSequentialGrants++;
            }
            previewExitBlocked = false;
            previewLastAdmissionReject = null;
            return true;
        }

        private bool PreviewExitBodyBlocks(SplineRoad road, bool forward, float length, float clear,
            Vector3 entry, JunctionFootprint own, Rigidbody other, Collider[] colliders)
        {
            if (other == null || !other.gameObject.activeInHierarchy) return false;
            if (!TryGetBodyFootprint(other, other.transform, colliders, out JunctionFootprint foreign, out Vector2 foreignHeading))
                return true;
            Vector2 otherRoot = Planar(other.position);
            float reach = clear + own.Radius + foreign.Radius + 1f;
            if ((otherRoot - Planar(entry)).sqrMagnitude > reach * reach || Mathf.Abs(other.position.y - entry.y) > 3f)
                return false;
            if (previewExitSamples.Count == 0)
            {
                int steps = Mathf.Max(1, Mathf.CeilToInt(clear));
                for (int i = 0; i <= steps; i++)
                {
                    float station = clear * i / steps;
                    if (!AppendPreviewReservationLanePose(previewExitSamples, road,
                        forward ? station : length - station, forward)) return true;
                }
            }
            foreach (var pose in previewExitSamples)
            {
                if (FootprintSeparation(own, pose.Root, pose.Heading, .5f,
                    foreign, otherRoot, foreignHeading) <= 0f) return true;
            }
            return false;
        }

        public static void ResetDistrictPreviewTrafficTelemetry()
        {
            DistrictPreviewNpcContacts = DistrictPreviewPlayerContacts = 0;
            DistrictPreviewPredictiveBrakeSteps = DistrictPreviewSaturatedQueries = 0;
            DistrictPreviewMaxContactSpeed = 0f;
            DistrictPreviewFixedSamples = 0;
            DistrictPreviewFixedTotalMs = DistrictPreviewFixedMaxMs = 0d;
            DistrictPreviewSequentialGrants = DistrictPreviewSequentialRejects = 0;
            DistrictPreviewConnectorCompletions = 0;
            DistrictPreviewJunctionPlanSamples = 0;
            DistrictPreviewJunctionPlanTotalMs = DistrictPreviewJunctionPlanMaxMs = 0d;
            previewLastContactStep.Clear();
        }

        internal void SetDistrictPreviewGuard(bool enabled, NpcSpawner owner = null, Rigidbody player = null)
        {
            districtPreviewGuard = enabled;
            districtPreviewFault = false;
            previewStoppedSeconds = previewLongestStop = previewDistance = previewRemaining = previewCommand = previewTargetZ = 0f;
            previewRoadChanges = 0;
            previewSequentialGrants = previewSequentialRejects = previewJunctionWaits = 0;
            previewJunctionWaitSeconds = 0f;
            previewWasJunctionWaiting = false;
            previewLastAdmissionReject = null;
            previewClearSideHits = previewClearRearHits = previewRoadCruiseSamples = 0;
            previewNeighbourAssessment = null;
            previewNeighbourGap = previewNeighbourBudget = 0f;
            ResetPreviewFollowing();
            previewFollowSteps = previewFollowComfortSteps = previewFollowEmergencySteps = 0;
            previewArrivalGapBlocks = 0;
            previewSharedJunctionGrants = previewReservedPathBlocks = 0;
            previewLimitedSideSteps = 0;
            previewRearResponsibilityHits = previewBrakeStarts = 0;
            previewWasEmergency = previewWasFullBrake = false;
            previewFullBrakeStarts = 0;
            previewLastFullBrakeReason = null;
            previewLastFullBrakeTime = 0f;
            previewLastBrakeReason = null;
            previewLastBrakeTime = previewLastBrakeSpeed = 0f;
            previewNeighbourSpeedCap = PreviewCruiseKmh;
            previewConnectorRejects = previewConnectorCompleted = 0;
            previewEarlyCheckSteps = previewOpposingLaneClearSteps = 0;
            previewDynamicPoseRetries = 0;
            previewCruiseSamples = 0;
            previewCruiseErrorTotal = previewCruiseErrorMax = 0f;
            ResetPreviewConnector();
            previewPositionKnown = previewExitBlocked = previewPredictiveStop = false;
            previewIntendedExit = null;
            previewExitBlocker = previewPredictiveBlocker = null;
            previewObstacle = null;
            previewSensor = previewClassification = null;
            previewObstacleDistance = 0f;
            districtPreviewOwner = enabled ? owner : null;
            districtPreviewPlayer = enabled ? player : null;
            districtPreviewPlayerColliders = districtPreviewPlayer != null ?
                districtPreviewPlayer.GetComponentsInChildren<Collider>(true) : null;
        }

        private void OnCollisionEnter(Collision collision)
        {
            if (!districtPreviewGuard || rb == null || collision.rigidbody == null || collision.rigidbody == rb) return;
            Rigidbody other = collision.rigidbody;
            NpcCarAgent npc = other.GetComponent<NpcCarAgent>();
            bool player = other == districtPreviewPlayer || other.GetComponent<CarController>() != null;
            if (npc == null && !player) return;
            int a = rb.GetInstanceID(), b = other.GetInstanceID();
            long key = ((long)Mathf.Min(a, b) << 32) | (uint)Mathf.Max(a, b);
            double step = Time.fixedTimeAsDouble;
            if (previewLastContactStep.TryGetValue(key, out double prior) && prior == step) return;
            previewLastContactStep[key] = step;
            if (player) DistrictPreviewPlayerContacts++;
            else DistrictPreviewNpcContacts++;
            float relative = collision.relativeVelocity.magnitude;
            DistrictPreviewMaxContactSpeed = Mathf.Max(DistrictPreviewMaxContactSpeed, relative);
            if (DistrictPreviewNpcContacts + DistrictPreviewPlayerContacts <= 12)
                Debug.LogWarning("[ProceduralWorld] V10 TRAFFIC CONTACT: " + name + " / " + other.name +
                    "; relative " + relative.ToString("F2") + "m/s; road " + (currentRoad != null ? currentRoad.name : "none") +
                    "; owner " + (currentIntersectionReserved != null ? currentIntersectionReserved.name : "none") +
                    "; yielding " + isWaitingAtIntersection + "; terminal " + isWaitingForTurnaround +
                    "; last full brake " + (previewLastFullBrakeReason ?? "none") + " age " +
                    (Time.time - previewLastFullBrakeTime).ToString("F2") + "s" +
                    "; last emergency " + (previewLastBrakeReason ?? "none") + " age " +
                    (Time.time - previewLastBrakeTime).ToString("F2") + "s speed " + previewLastBrakeSpeed.ToString("F1") +
                    "; command " + previewCommand.ToString("F1") + "; relative local " +
                    transform.InverseTransformDirection(collision.relativeVelocity).ToString("F2") +
                    (npc != null ? "; other road " + (npc.currentRoad != null ? npc.currentRoad.name : "none") +
                    "; other owner " + (npc.currentIntersectionReserved != null ? npc.currentIntersectionReserved.name : "none") +
                    "; other yielding " + npc.isWaitingAtIntersection + "; other terminal " + npc.isWaitingForTurnaround : ""));
        }

        private static float PreviewStoppingTravel(float speed) =>
            PreviewReaction * speed + speed * speed / (2f * PreviewDeceleration);

        private static float PreviewSafeSpeedKmh(float available)
        {
            float reaction = PreviewDeceleration * PreviewReaction;
            return (Mathf.Sqrt(reaction * reaction + 2f * PreviewDeceleration * Mathf.Max(0f, available)) - reaction) * 3.6f;
        }

        private bool PreviewRearClearedJunction()
        {
            if (currentRoad != reservationExitRoad ||
                !TryGetJunctionFootprint(out JunctionFootprint footprint, out Vector2 forward)) return false;
            float entryT = isDrivingForwardOnRoad ? 0f : 1f;
            Vector2 entry = Planar(currentRoad.GetLanePosition(entryT, isDrivingForwardOnRoad));
            Vector2 outgoing = Planar(currentRoad.GetTangent(entryT) * (isDrivingForwardOnRoad ? 1f : -1f)).normalized;
            if (outgoing.sqrMagnitude < .99f) return false;
            Vector2 right = RightOf(forward);
            Vector2 center = Planar(transform.position) + right * footprint.center.x + forward * footprint.center.y;
            float rear = Vector2.Dot(center - entry, outgoing) -
                Mathf.Abs(Vector2.Dot(right, outgoing)) * footprint.half.x -
                Mathf.Abs(Vector2.Dot(forward, outgoing)) * footprint.half.y;
            return rear >= .25f;
        }

        // Reuse the actual oriented vehicle footprints and separating-axis
        // geometry used by the junction exception. This short relative-motion
        // check supplements the normal sensors; it does not arbitrate traffic.
        private bool PreviewMovingConflict(float commandedSpeed)
        {
            if (!TryGetJunctionFootprint(out JunctionFootprint own, out Vector2 heading)) return true;
            if (districtPreviewOwner == null) return true;
            Vector2 root = Planar(transform.position);
            Vector2 velocity = Planar(rb.linearVelocity);
            if (velocity.sqrMagnitude < .04f && commandedSpeed > .1f)
                velocity = heading * Mathf.Min(1.2f, commandedSpeed / 3.6f);

            var active = districtPreviewOwner.DistrictPreviewActiveNpcs;
            for (int i = 0; i < active.Count; i++)
            {
                GameObject go = active[i];
                if (go == null || go == gameObject || !go.activeInHierarchy) continue;
                NpcCarAgent other = go.GetComponent<NpcCarAgent>();
                if (other == null || other.rb == null) continue;
                if (PreviewBodyConflict(own, root, heading, velocity, other.rb, other.obstacleBodyColliders))
                {
                    previewPredictiveBlocker = other.rb;
                    return true;
                }
            }
            bool conflict = districtPreviewPlayer != null &&
                PreviewBodyConflict(own, root, heading, velocity, districtPreviewPlayer, districtPreviewPlayerColliders);
            if (conflict) previewPredictiveBlocker = districtPreviewPlayer;
            return conflict;
        }

        private bool PreviewBodyConflict(JunctionFootprint own, Vector2 root, Vector2 heading, Vector2 velocity,
            Rigidbody other, Collider[] colliders)
        {
            if (other == null || !other.gameObject.activeInHierarchy) return false;
            Vector2 otherRoot = Planar(other.transform.position);
            Vector2 offset = otherRoot - root;
            Vector2 otherVelocity = Planar(other.linearVelocity);
            const float horizon = 2f;
            // Broadphase includes both bodies' possible travel; no dependence
            // on stale communication grid or a single ray hit.
            float reach = own.Radius + 4f + (velocity.magnitude + otherVelocity.magnitude) * horizon;
            if (offset.sqrMagnitude > reach * reach || Mathf.Abs(other.position.y - rb.position.y) > 3f) return false;
            if (!TryGetBodyFootprint(other, other.transform, colliders, out JunctionFootprint foreign, out Vector2 otherHeading))
                return true;
            // Rear responsibility is directional, not a small lateral-speed
            // or yaw coincidence. It never bypasses actual body overlap.
            if (PreviewRearResponsibility(own, root, heading, velocity, foreign, otherRoot, otherHeading, other))
            {
                previewRearResponsibilityHits++;
                return false;
            }
            if (FootprintSeparation(own, root, heading, .15f, foreign, otherRoot, otherHeading) <= 0f) return true;

            const int steps = 10;
            float dt = horizon / steps;
            float ownYaw = rb.angularVelocity.y, otherYaw = other.angularVelocity.y;
            float padding = .2f +
                (Mathf.Abs(ownYaw) * own.Radius + Mathf.Abs(otherYaw) * foreign.Radius) * dt * .5f;
            Vector2 relativeTravel = (otherVelocity - velocity) * (dt * .5f);
            for (int i = 0; i < steps; i++)
            {
                float t = (i + .5f) * dt;
                if (PreviewSweptSeparation(own, root + velocity * t, RotatePlanar(heading, ownYaw * t), padding,
                    foreign, otherRoot + otherVelocity * t, RotatePlanar(otherHeading, otherYaw * t), relativeTravel) <= 0f)
                    return true;
            }
            return false;
        }

        private bool PreviewRearResponsibility(JunctionFootprint own, Vector2 root, Vector2 heading, Vector2 velocity,
            JunctionFootprint foreign, Vector2 otherRoot, Vector2 otherHeading, Rigidbody other)
        {
            if (other.isKinematic || currentIntersectionReserved != null || previewConnectorTracking || previewConnectorGranted ||
                reservationExitRoad != null || Mathf.Abs(currentSteerAngle) > 8f ||
                Vector2.Dot(heading, otherHeading) < .90f ||
                FootprintSeparation(own, root, heading, 0f, foreign, otherRoot, otherHeading) <= 0f) return false;
            Vector2 right = RightOf(heading), otherRight = RightOf(otherHeading);
            Vector2 centers = otherRoot - root + otherRight * foreign.center.x + otherHeading * foreign.center.y -
                right * own.center.x - heading * own.center.y;
            float foreignLength = Mathf.Abs(Vector2.Dot(otherRight, heading)) * foreign.half.x +
                Mathf.Abs(Vector2.Dot(otherHeading, heading)) * foreign.half.y;
            float rearGap = -Vector2.Dot(centers, heading) - own.half.y - foreignLength;
            Vector2 foreignVelocity = Planar(other.linearVelocity);
            float ownForward = Vector2.Dot(velocity, heading);
            float otherForward = Vector2.Dot(foreignVelocity, heading);
            float closing = otherForward - ownForward;
            if (!(rearGap > 0f) || ownForward < -.1f || otherForward < 0f || closing <= .1f) return false;
            // A lateral crossing approach is not a following vehicle even
            // if its nose happens to start behind the rear bumper.
            if (Mathf.Abs(Vector2.Dot(foreignVelocity,right)) > Mathf.Max(.5f,otherForward*.25f) ||
                Mathf.Abs(Vector2.Dot(velocity,right)) > Mathf.Max(.5f,ownForward*.25f)) return false;
            // At the first possible longitudinal encounter, both headings
            // must still be forward aligned. Real turning/crossing paths
            // retain the collision brake. No exemption for future contacts
            // ahead of us or for a car that already overlaps our body.
            float encounter = Mathf.Min(2f, rearGap / closing);
            float ownYaw = rb.angularVelocity.magnitude, otherYaw = other.angularVelocity.magnitude;
            if (!(ownYaw * encounter < .2f && otherYaw * encounter < .35f)) return false;
            return true;
        }

        // Continuous translation bound per separating axis. Longitudinal
        // relative speed must not inflate lateral width. The unchanged
        // rotational and base margin covers the half sample interval.
        private static float PreviewSweptSeparation(JunctionFootprint a, Vector2 aRoot, Vector2 aForward, float padding,
            JunctionFootprint b, Vector2 bRoot, Vector2 bForward, Vector2 relativeTravel)
        {
            Vector2 ar = RightOf(aForward), br = RightOf(bForward);
            Vector2 delta = bRoot + br * b.center.x + bForward * b.center.y -
                aRoot - ar * a.center.x - aForward * a.center.y;
            Vector2 ah = a.half + Vector2.one * padding;
            float Gap(Vector2 axis) => AxisSeparation(delta, axis, ar, aForward, ah, br, bForward, b.half) -
                Mathf.Abs(Vector2.Dot(relativeTravel, axis));
            return Mathf.Max(Mathf.Max(Gap(ar), Gap(aForward)), Mathf.Max(Gap(br), Gap(bForward)));
        }

        private bool PreviewRearSensorClear(Rigidbody other)
        {
            if (other == null || other == rb || other.isKinematic) return false;
            Collider[] colliders;
            if (other == districtPreviewPlayer) colliders = districtPreviewPlayerColliders;
            else
            {
                var agent = other.GetComponent<NpcCarAgent>();
                if (agent == null || !agent.districtPreviewGuard || !agent.isActiveAndEnabled ||
                    agent.IsControlledExternally) return false;
                colliders = agent.obstacleBodyColliders;
            }
            if (!TryGetJunctionFootprint(out JunctionFootprint own, out Vector2 heading) ||
                !TryGetBodyFootprint(other, other.transform, colliders, out JunctionFootprint foreign, out Vector2 otherHeading))
                return false;
            if (!PreviewRearResponsibility(own, Planar(transform.position), heading, Planar(rb.linearVelocity),
                foreign, Planar(other.transform.position), otherHeading, other)) return false;
            previewRearResponsibilityHits++;
            return true;
        }

        private void FixedUpdate()
        {
            if (!districtPreviewGuard)
            {
                TickDriving();
                return;
            }
            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                previewExitBlocked = previewPredictiveStop = false;
                previewExitBlocker = previewPredictiveBlocker = null;
                if (rb != null)
                {
                    Vector3 position = rb.position;
                    if (previewPositionKnown) previewDistance += Vector3.Distance(position, previewLastPosition);
                    previewLastPosition = position;
                    previewPositionKnown = true;
                    previewStoppedSeconds = CurrentSpeedKmh < .9f ? previewStoppedSeconds + Time.fixedDeltaTime : 0f;
                    previewLongestStop = Mathf.Max(previewLongestStop, previewStoppedSeconds);
                }
                TickDriving();
            }
            finally
            {
                double ms = (System.Diagnostics.Stopwatch.GetTimestamp() - started) * PreviewTickToMs;
                DistrictPreviewFixedSamples++;
                DistrictPreviewFixedTotalMs += ms;
                DistrictPreviewFixedMaxMs = System.Math.Max(DistrictPreviewFixedMaxMs, ms);
            }
        }

        private void TickDriving()
        {
            if (districtPreviewGuard && districtPreviewFault)
            {
                if (HasRequiredWheelColliders()) SetDriveInputs(0f, braking, 0f);
                return;
            }
            if (terminalReservationIntersection != null)
            {
                bool owned = HasTerminalTurnaroundReservation;
                if (!IsTerminalReservationCurrent())
                {
                    // Stale queued intent can be cancelled. A live owner is
                    // retained fail-closed until explicit cancellation or
                    // lifecycle cleanup, never transferred on pose drift.
                    if (!owned) CancelTerminalTurnaroundReservation();
                    else
                    {
                        terminalReservationGuard = null;
                        isWaitingForTurnaround = true;
                        if (!IsControlledExternally && HasRequiredWheelColliders())
                        {
                            currentMotorTorque = 0f;
                            currentBrakeTorque = braking;
                            ApplyTorqueToWheels(0f, braking);
                            UpdateWheelVisuals();
                        }
                        return;
                    }
                }
                else if (!owned && !HasQueuedTerminalTurnaroundReservation)
                    CancelTerminalTurnaroundReservation();
            }
            if (IsControlledExternally) return;

            if (currentRoad == null)
            {
                InitializeOnNetwork();
                if (currentRoad == null) return;
            }

            if (!HasRequiredWheelColliders())
            {
                return;
            }

 #if UNITY_EDITOR
            if (editorPilotRoute && editorTurnaround != null)
            {
                StepEditorTurnaround();
                return;
            }
#endif
            if (!previewConnectorGranted && plannedRoute.Count < (districtPreviewGuard ? 4 : 2) && Time.time >= nextPlanTime)
            {
                PlanRouteToRandomDestination();
            }

            // 1. Position on spline
            currentT = districtPreviewGuard ? currentRoad.GetPreviewClosestT(transform.position) :
                currentRoad.GetClosestT(transform.position);

            // Subsurface anti-fall protection: if car sinks below the road lane, rescue it immediately
            Vector3 expectedLanePos = currentRoad.GetLanePosition(currentT, isDrivingForwardOnRoad);
            if (transform.position.y < expectedLanePos.y - 1.4f || transform.position.y < -15f)
            {
                #if UNITY_EDITOR
                if (editorPilotRoute)
                    throw new System.InvalidOperationException("NPC requested subsurface teleport recovery in isolated pilot.");
                #endif
                if (districtPreviewGuard)
                {
                    districtPreviewFault = true;
                    SetDriveInputs(0f, braking, 0f);
                    Debug.LogError("[ProceduralWorld] V10 NPC SUBSURFACE FAULT: " + name +
                        "; native brake, no teleport; road " + currentRoad.name);
                    return;
                }
                transform.position = expectedLanePos + Vector3.up * (GetGroundClearanceOffset() + 0.35f);
                if (rb != null)
                {
                    rb.linearVelocity = Vector3.Project(rb.linearVelocity, transform.forward);
                    rb.angularVelocity = Vector3.zero;
                }
            }

            // 2. Navigation State
            float distanceOnRoad = currentRoad.TToDistance(currentT);
            float totalLength = currentRoad.GetTotalLength();
            float distanceRemaining = isDrivingForwardOnRoad ? (totalLength - distanceOnRoad) : distanceOnRoad;
            if (districtPreviewGuard) previewRemaining = distanceRemaining;

            // Release only after physical progress on the outgoing road,
            // not when the navigation state changes to that road.
            if (reservationExitRoad != null)
            {
                float traveled = isDrivingForwardOnRoad ? distanceOnRoad : totalLength - distanceOnRoad;
                bool logicalClear = currentRoad != reservationExitRoad ||
                    traveled >= Mathf.Min(IntersectionExitClearance, totalLength * 0.5f);
                if (logicalClear && (!districtPreviewGuard || PreviewRearClearedJunction()))
                {
                    if (currentIntersectionReserved != null)
                        currentIntersectionReserved.ExitIntersection(this);
                    currentIntersectionReserved = null;
                    reservationExitRoad = null;
                    reservationApproachRoad = null;
                    reservationApproachForward = false;
                    reservationExitForward = false;
                    previewPassSpeed = 0f;
                }
            }

            // 3. Obtain right of way BEFORE selecting an intersection target
            // or handing over to another road.
            float lookAheadDist = distanceOnRoad + (isDrivingForwardOnRoad ? lookAheadDistance : -lookAheadDistance);
            Vector3 targetPosition;
            RoadIntersection approachingIntersection = null;
            SplineRoad junctionOutgoingRoad = reservationExitRoad;

            bool isApproachingEnd = (lookAheadDist > totalLength || lookAheadDist < 0f || distanceRemaining < lookAheadDistance);
            RoadIntersection directedEnd = DirectedExit(currentRoad, isDrivingForwardOnRoad);
            bool pendingTurnaround = directedEnd == null || !HasDistinctExitRoad(currentRoad, directedEnd) ||
                (plannedRoute.Count > 1 && plannedRoute[0] == currentRoad && plannedRoute[1] == currentRoad);
            float actualSpeed = rb.linearVelocity.magnitude;
            float terminalBrakeHorizon = .5f + actualSpeed * .25f + actualSpeed * actualSpeed / 4f;
            float queueStopBuffer = districtPreviewGuard && !pendingTurnaround && reservationExitRoad == null ?
                PreviewQueueStopBuffer(totalLength) : JunctionStopBuffer;
            if (districtPreviewGuard && !pendingTurnaround && reservationExitRoad == null &&
                distanceRemaining <= queueStopBuffer + 4f) isApproachingEnd = true;
            if (pendingTurnaround && distanceRemaining <= JunctionStopBuffer + terminalBrakeHorizon + lookAheadDistance)
                isApproachingEnd = true;
            if (previewConnectorGranted)
            {
                if (previewConnector == null || currentIntersectionReserved == null ||
                    !currentIntersectionReserved.HasEntry(this) || previewConnector.Node != directedEnd)
                {
                    districtPreviewFault = true;
                    previewConnectorStatus = "lost connector reservation";
                    SetDriveInputs(0f, braking, 0f);
                    return;
                }
                isApproachingEnd = true;
            }
            // Prepare sampled geometry while driving toward the request line,
            // without reserving early. One pose per fixed tick, never twice:
            // admission below runs only when isApproachingEnd is true.
            if (districtPreviewGuard && !isApproachingEnd && !pendingTurnaround &&
                reservationExitRoad == null && currentIntersectionReserved == null &&
                distanceRemaining <= Mathf.Max(32f, queueStopBuffer + 14f))
            {
                SplineRoad earlyExit = GetNextRoadForIntersection(directedEnd);
                if (earlyExit != null && (previewConnector == null || previewConnector.Outgoing != earlyExit ||
                    previewConnector.Node != directedEnd || previewConnector.Incoming != currentRoad ||
                    previewConnector.Checked < previewConnector.Rear.Length) && Time.time >= previewConnectorRetry)
                {
                    previewEarlyCheckSteps++;
                    TryCheckPreviewConnectorGeometry(directedEnd, earlyExit);
                }
            }
            if (isApproachingEnd) approachingIntersection = directedEnd;

            if (queuedIntersection != null && queuedIntersection != approachingIntersection)
            {
                queuedIntersection.ExitIntersection(this);
                queuedIntersection = null;
            }
            if (reservationExitRoad == null && currentIntersectionReserved != null &&
                currentIntersectionReserved != approachingIntersection)
            {
                currentIntersectionReserved.ExitIntersection(this);
                currentIntersectionReserved = null;
                reservationApproachRoad = null;
                reservationApproachForward = false;
                reservationExitForward = false;
            }

            // A repeated immediate leg is a real turnaround intent, not a
            // direction toggle. Hold the incoming lane until a physical
            // turnaround controller is implemented and validated.
            bool terminalHold = isApproachingEnd && pendingTurnaround;
            SplineRoad previewNextRoad = null;
            if (districtPreviewGuard && approachingIntersection != null && !terminalHold && reservationExitRoad == null)
            {
                previewNextRoad = previewConnectorGranted ? previewConnector.Outgoing : GetNextRoadForIntersection(approachingIntersection);
                if (previewNextRoad == null) terminalHold = true;
            }
            if (districtPreviewGuard) previewIntendedExit = reservationExitRoad != null ? reservationExitRoad : previewNextRoad;
            if (terminalHold) queueStopBuffer = JunctionStopBuffer;
            if (terminalHold && reservationExitRoad == null)
                ClearIntersectionState();
            isWaitingForTurnaround = terminalHold;
            bool yieldForIntersection = false;
            bool previewConnectorBlocked = false;
            previewConnectorTracking = false;
            if (approachingIntersection != null && !terminalHold)
            {
                // Never hold two adjacent junction reservations at once.
                bool canEnter = reservationExitRoad == null && (districtPreviewGuard ?
                    approachingIntersection.RequestDistrictPreviewEntry(this, previewNextRoad) :
                    approachingIntersection.RequestEntry(this));
                if (canEnter)
                {
                    currentIntersectionReserved = approachingIntersection;
                    reservationApproachRoad = currentRoad;
                    reservationApproachForward = isDrivingForwardOnRoad;
                    if (districtPreviewGuard && previewNextRoad != null)
                        reservationExitForward = DetermineEnterForward(previewNextRoad, approachingIntersection);
                    queuedIntersection = null;
                }
                else
                {
                    if (reservationExitRoad == null)
                    {
                        currentIntersectionReserved = null;
                        reservationApproachRoad = null;
                        reservationApproachForward = false;
                        reservationExitForward = false;
                        queuedIntersection = approachingIntersection;
                    }
                    yieldForIntersection = true;
                }
            }
            isWaitingAtIntersection = yieldForIntersection;
            if (districtPreviewGuard)
            {
                if (yieldForIntersection)
                {
                    if (!previewWasJunctionWaiting) previewJunctionWaits++;
                    previewJunctionWaitSeconds += Time.fixedDeltaTime;
                }
                previewWasJunctionWaiting = yieldForIntersection;
            }

            if (yieldForIntersection || terminalHold)
            {
                // Stay on the incoming lane until permission is granted.
                // Do not use the outgoing curve or change currentRoad.
                float laneTarget = Mathf.Clamp(lookAheadDist, 0f, totalLength);
                targetPosition = currentRoad.GetLanePosition(currentRoad.DistanceToT(laneTarget), isDrivingForwardOnRoad);
            }
            else if (isApproachingEnd)
            {
                if (approachingIntersection != null)
                {
                    SplineRoad nextRoad = districtPreviewGuard ? previewNextRoad : GetNextRoadForIntersection(approachingIntersection);

                    if (nextRoad != null)
                    {
                        junctionOutgoingRoad = nextRoad;
                        bool enterNextForward = DetermineEnterForward(nextRoad, approachingIntersection);
                        Vector3 exitPoint = currentRoad.GetLanePosition(isDrivingForwardOnRoad ? 1f : 0f, isDrivingForwardOnRoad);
                        Vector3 entryPoint = nextRoad.GetLanePosition(enterNextForward ? 0f : 1f, enterNextForward);

                        float distToExit = Vector3.Distance(transform.position, exitPoint);
                        float distToEntry = Vector3.Distance(transform.position, entryPoint);

                        // Robust handover condition:
                        // Trigger handover if near the exit, near the entry, or closer to the entry than exit
                        bool shouldTransition = (distanceRemaining < 2.5f) ||
                                                 (distToEntry < 3.5f) ||
                                                 (distToEntry < distToExit && distanceRemaining < 5.0f);

                        if (districtPreviewGuard)
                        {
                            if (!previewConnectorGranted || previewConnector == null)
                            {
                                districtPreviewFault = true;
                                SetDriveInputs(0f, braking, 0f);
                                return;
                            }
                            targetPosition = PreviewConnectorTarget(distanceRemaining, out shouldTransition, out previewConnectorBlocked);
                        }
                        else targetPosition = exitPoint;

                        if (shouldTransition)
                        {
                            // The approach was granted above; keep ownership
                            // until actual outgoing-road clearance is measured.
                            reservationExitRoad = nextRoad;
                            isWaitingAtIntersection = false;

                            if (plannedRoute.Count > 0 && plannedRoute[0] == currentRoad)
                                plannedRoute.RemoveAt(0);

                            if (districtPreviewGuard)
                            {
                                previewRoadChanges++;
                                previewConnectorCompleted++;
                                DistrictPreviewConnectorCompletions++;
                                float completedPassSpeed = previewPassSpeed;
                                ResetPreviewConnector();
                                // Retain the same target until physical rear clearance.
                                previewPassSpeed = completedPassSpeed;
                            }
                            currentRoad = nextRoad;
                            isDrivingForwardOnRoad = enterNextForward;
                            currentT = enterNextForward ? 0.02f : 0.98f;

                            // Immediate next-road target
                            float newTotalLen = currentRoad.GetTotalLength();
                            float newTargetDist = enterNextForward ? Mathf.Min(newTotalLen, lookAheadDistance) : Mathf.Max(0f, newTotalLen - lookAheadDistance);
                            if (districtPreviewGuard)
                            {
                                currentT = currentRoad.GetPreviewClosestT(transform.position);
                                distanceOnRoad = currentRoad.TToDistance(currentT);
                                totalLength = newTotalLen;
                                distanceRemaining = enterNextForward ? totalLength - distanceOnRoad : distanceOnRoad;
                                newTargetDist = Mathf.Clamp(distanceOnRoad + (enterNextForward ? lookAheadDistance : -lookAheadDistance), 0f, totalLength);
                            }
                            targetPosition = currentRoad.GetLanePosition(currentRoad.DistanceToT(newTargetDist), enterNextForward);
                        }
                        else if (!districtPreviewGuard)
                        {
                            // Vehicle is still approaching or traversing the intersection:
                            if (distanceRemaining > 3.0f && distToExit > 3.0f)
                            {
                                // Follow lane straight to intersection exit (avoids cutting corner curb)
                                float exitTargetDist = isDrivingForwardOnRoad ? Mathf.Min(totalLength, distanceOnRoad + lookAheadDistance) : Mathf.Max(0f, distanceOnRoad - lookAheadDistance);
                                targetPosition = currentRoad.GetLanePosition(currentRoad.DistanceToT(exitTargetDist), isDrivingForwardOnRoad);
                            }
                            else
                            {
                                // Smooth curve through intersection from exitPoint to entryPoint
                                Vector3 junctionCenter = approachingIntersection.transform.position;
                                Vector3 cornerMid = Vector3.Lerp(exitPoint, entryPoint, 0.5f);
                                Vector3 controlPoint = Vector3.Lerp(cornerMid, junctionCenter, 0.4f);

                                float tInter = Mathf.Clamp01(1f - (distToEntry / Mathf.Max(0.1f, distToExit + distToEntry)));
                                targetPosition = BezierUtility.EvaluateQuadratic(exitPoint, controlPoint, entryPoint, Mathf.Clamp01(tInter + 0.35f));
                            }
                        }
                    }
                    else
                    {
                        // Invalid or missing continuation: stop without changing direction.
                        terminalHold = true;
                        isWaitingForTurnaround = true;
                        if (reservationExitRoad == null) ClearIntersectionState();
                        float safeDist = isDrivingForwardOnRoad ? Mathf.Min(totalLength, distanceOnRoad + lookAheadDistance) : Mathf.Max(0f, distanceOnRoad - lookAheadDistance);
                        targetPosition = currentRoad.GetLanePosition(currentRoad.DistanceToT(safeDist), isDrivingForwardOnRoad);
                    }
                }
                else
                {
                    terminalHold = true;
                    isWaitingForTurnaround = true;
                    if (reservationExitRoad == null) ClearIntersectionState();
                    float safeDist = isDrivingForwardOnRoad ? Mathf.Min(totalLength, distanceOnRoad + lookAheadDistance) : Mathf.Max(0f, distanceOnRoad - lookAheadDistance);
                    targetPosition = currentRoad.GetLanePosition(currentRoad.DistanceToT(safeDist), isDrivingForwardOnRoad);
                }
            }
            else
            {
                targetPosition = currentRoad.GetLanePosition(currentRoad.DistanceToT(lookAheadDist), isDrivingForwardOnRoad);
            }

            // 4. Right of way has already been resolved before navigation.

            // 5. Dynamic Speed Adjustment
            float commandedSpeed = targetSpeed;
            if (distanceRemaining < 15f || yieldForIntersection || terminalHold)
            {
                commandedSpeed = curveSpeed;
            }

            bool previewJunctionMustStop = districtPreviewGuard && reservationExitRoad == null &&
                (terminalHold || yieldForIntersection || currentIntersectionReserved == null);
            float previewStopGap = Mathf.Max(0f, distanceRemaining - queueStopBuffer);
            bool previewPassCruise = districtPreviewGuard && previewPassSpeed > .1f &&
                currentIntersectionReserved != null && currentIntersectionReserved.HasEntry(this) &&
                (previewConnectorGranted || reservationExitRoad != null);
            if (districtPreviewGuard)
            {
                commandedSpeed = Mathf.Min(commandedSpeed, PreviewCruiseKmh);
                if (!previewPassCruise && (distanceRemaining < 22f || currentIntersectionReserved != null))
                    commandedSpeed = Mathf.Min(commandedSpeed, PreviewJunctionKmh);
                previewConnectorSpeedCap = 0f;
                if (previewPassCruise)
                {
                    previewConnectorSpeedCap = previewPassSpeed;
                    commandedSpeed = Mathf.Min(commandedSpeed, previewPassSpeed);
                }
                if (previewJunctionMustStop)
                    commandedSpeed = Mathf.Min(commandedSpeed, PreviewSafeSpeedKmh(previewStopGap));
            }

            if (yieldForIntersection || terminalHold)
            {
                // Decelerate smoothly to the stop line before intersection
                float stopBuffer = Mathf.Max(0f, distanceRemaining - queueStopBuffer);
                if (stopBuffer <= 0.8f)
                {
                    commandedSpeed = 0f;
                }
                else
                {
                    commandedSpeed = Mathf.Min(commandedSpeed, stopBuffer * 3f);
                }
            }

            // 6. Multi-Sensor Obstacle Avoidance & Adaptive Cruise Control (ACC)
            bool emergencyStop = (yieldForIntersection && distanceRemaining <= queueStopBuffer + .8f) ||
                (terminalHold && distanceRemaining <= JunctionStopBuffer + Mathf.Max(.8f, terminalBrakeHorizon));
            if (previewJunctionMustStop && previewStopGap <= PreviewStoppingTravel(actualSpeed) + .5f)
                emergencyStop = true;
            if (previewConnectorBlocked) emergencyStop = true;
            isWaitingInTraffic = false;

            bool rawObstacleAhead = CheckObstaclesAhead(targetPosition, junctionOutgoingRoad, out float closestDist, out Rigidbody leadVehicleRb);
            bool following = districtPreviewGuard && previewFollowBody != null;
            bool obstacleAhead = rawObstacleAhead || following;
            if (districtPreviewGuard && previewNeighbourSpeedCap < PreviewCruiseKmh)
            {
                commandedSpeed = Mathf.Min(commandedSpeed, previewNeighbourSpeedCap);
                previewLimitedSideSteps++;
            }
            if (following)
                ApplyPreviewFollowing(actualSpeed, ref commandedSpeed, ref emergencyStop);
            if (rawObstacleAhead)
            {
                if (districtPreviewGuard)
                {
                    // Cast distances begin near the root, not the front bumper.
                    // Use the actual forward footprint and assume a lead can stop.
                    float front = TryGetJunctionFootprint(out JunctionFootprint footprint, out _) ?
                        Mathf.Max(0f, footprint.center.y + footprint.half.y) : 3f;
                    float available = Mathf.Max(0f, closestDist - front - .8f);
                    commandedSpeed = Mathf.Min(commandedSpeed, PreviewSafeSpeedKmh(available));
                    if (available <= PreviewStoppingTravel(actualSpeed) + .2f)
                    {
                        emergencyStop = true;
                        isWaitingInTraffic = true;
                    }
                }
                if (closestDist < followDistance * 0.45f)
                {
                    commandedSpeed = 0f;
                    emergencyStop = true;
                    isWaitingInTraffic = true;
                }
                else if (closestDist < followDistance)
                {
                    if (leadVehicleRb != null)
                    {
                        // Crossing/oncoming velocity must not be treated as a
                        // forward-moving lead vehicle.
                        float leadSpeedKmh = Mathf.Max(0f,
                            Vector3.Dot(leadVehicleRb.linearVelocity, transform.forward)) * 3.6f;
                        if (leadSpeedKmh < 2f)
                        {
                            // Lead vehicle stopped (in traffic or red light)
                            float gapToStop = closestDist - (followDistance * 0.45f);
                            if (gapToStop <= 1.2f)
                            {
                                commandedSpeed = 0f;
                                emergencyStop = true;
                                isWaitingInTraffic = true;
                            }
                            else
                            {
                                commandedSpeed = Mathf.Min(commandedSpeed, gapToStop * 3.5f);
                            }
                        }
                        else
                        {
                            // Match lead speed smoothly with proportional following distance
                            float gapRatio = (closestDist - followDistance * 0.45f) / (followDistance * 0.55f);
                            float matchedSpeed = Mathf.Lerp(leadSpeedKmh * 0.85f, leadSpeedKmh, gapRatio);
                            commandedSpeed = Mathf.Min(commandedSpeed, matchedSpeed);
                        }
                    }
                    else
                    {
                        float factor = (closestDist - followDistance * 0.45f) / (followDistance * 0.55f);
                        commandedSpeed *= Mathf.Clamp01(factor);
                    }
                }
                else if (closestDist < (districtPreviewGuard ? Mathf.Max(PreviewSensorRange, avoidanceRayDistance) : avoidanceRayDistance))
                {
                    float range = districtPreviewGuard ? Mathf.Max(PreviewSensorRange, avoidanceRayDistance) : avoidanceRayDistance;
                    float t_approach = (closestDist - followDistance) / Mathf.Max(.1f, range - followDistance);
                    // Obstacle-based cruise logic must not increase a
                    // stricter speed cap (in particular a junction yield).
                    commandedSpeed = Mathf.Min(commandedSpeed, Mathf.Lerp(curveSpeed, targetSpeed, t_approach));
                }
            }

#if UNITY_EDITOR
            if (editorPilotRoute && isWaitingInTraffic)
            {
                editorTrafficStopSensor = editorObstacleSensor;
                editorTrafficStopCollider = editorObstacleCollider;
                editorTrafficStopDistance = editorObstacleDistance;
                editorTrafficStopClassification = editorObstacleClassification;
            }
#endif
            // A non-conflicting cross-approach hit is not a following lead.
            // Continue only at low speed while the narrow exception is active.
            if (crossApproachSensorFiltered)
                commandedSpeed = Mathf.Min(commandedSpeed, crossApproachSpeedLimit);

            // 7. Steering (Pure Pursuit with Anti-Donut Safeguard)
            Vector3 localTarget = transform.InverseTransformPoint(targetPosition);

            // ANTI-DONUT SAFEGUARD:
            // If the target point is behind the vehicle's front axle, advance forward along spline
            if (localTarget.z < 0.5f && !previewConnectorTracking)
            {
                float forwardLookahead = distanceOnRoad + (isDrivingForwardOnRoad ? (lookAheadDistance + 8f) : -(lookAheadDistance + 8f));
                forwardLookahead = Mathf.Clamp(forwardLookahead, 0f, totalLength);
                Vector3 altTarget = currentRoad.GetLanePosition(currentRoad.DistanceToT(forwardLookahead), isDrivingForwardOnRoad);
                Vector3 altLocal = transform.InverseTransformPoint(altTarget);
                if (altLocal.z > 0.5f)
                {
                    targetPosition = altTarget;
                    localTarget = altLocal;
                }
            }

            // Using Mathf.Max(0.1f, localTarget.z) ensures the steering angle is always calculated
            // in the forward hemisphere, preventing 360-degree donut orbits.
            float forwardZ = Mathf.Max(0.1f, localTarget.z);
            float targetAngle = previewConnectorTracking ? PreviewConnectorSteer(targetPosition) :
                Mathf.Atan2(localTarget.x, forwardZ) * Mathf.Rad2Deg;
            currentSteerAngle = Mathf.Clamp(targetAngle, -maxSteerAngle, maxSteerAngle);

            frontLeftCollider.steerAngle = currentSteerAngle;
            frontRightCollider.steerAngle = currentSteerAngle;
            bool tighterGeometry = false;
            if (previewPassCruise && previewConnectorTracking && previewConnector != null)
            {
                float liveCurvature = Mathf.Tan(currentSteerAngle * Mathf.Deg2Rad) / previewConnector.Wheelbase;
                float liveCap = PreviewCurvatureSpeed(liveCurvature);
                if (liveCap < previewPassSpeed)
                {
                    previewPassSpeed = liveCap; // never raise the nominal target mid-maneuver
                    tighterGeometry = true;
                }
                previewConnectorSpeedCap = previewPassSpeed;
                commandedSpeed = Mathf.Min(commandedSpeed, previewPassSpeed);
            }

            // 8. Dynamic Cornering Speed & Motor / Brakes
            float absAngle = Mathf.Abs(targetAngle);
            if (absAngle > 15f)
            {
                float turnSeverity = Mathf.Clamp01((absAngle - 15f) / 35f);
                float maxCornerSpeed = Mathf.Lerp(curveSpeed, 10f, turnSeverity); // 10 to 18 km/h on sharp turns
                commandedSpeed = Mathf.Min(commandedSpeed, maxCornerSpeed);
                if (previewPassCruise && maxCornerSpeed < previewPassSpeed)
                {
                    previewPassSpeed = previewConnectorSpeedCap = maxCornerSpeed;
                    tighterGeometry = true;
                }
            }

            // If car is facing backwards relative to target (localTarget.z < 0.2f):
            if (localTarget.z < 0.2f)
            {
                // Brake gently to avoid runaway spin
                commandedSpeed = Mathf.Min(commandedSpeed, 4f);
            }

            // When full native safety braking is already requested, the
            // prediction cannot make the wheel command any safer this tick.
            // All normal sensors and stop logic still execute each step.
            if (districtPreviewGuard && !emergencyStop && PreviewMovingConflict(commandedSpeed))
            {
                emergencyStop = true;
                isWaitingInTraffic = true;
                DistrictPreviewPredictiveBrakeSteps++;
                previewPredictiveStop = true;
            }
            if (districtPreviewGuard)
            {
                if (emergencyStop && !previewWasEmergency)
                {
                    previewBrakeStarts++;
                    previewLastBrakeTime = Time.time;
                    previewLastBrakeSpeed = CurrentSpeedKmh;
                    previewLastBrakeReason = previewPredictiveStop ? "prediction:" + (previewPredictiveBlocker != null ? previewPredictiveBlocker.name : "unknown") :
                        previewConnectorBlocked ? "connector tracking" : yieldForIntersection || terminalHold || previewJunctionMustStop && previewStopGap <= PreviewStoppingTravel(actualSpeed) + .5f ? "junction/terminal" :
                        rawObstacleAhead ? "sensor:" + (previewSensor ?? "saturation") + ":" + (previewObstacle != null ? previewObstacle.name : "unknown") : following ? "following" : "other";
                }
                previewWasEmergency = emergencyStop;
                previewCommand = emergencyStop ? 0f : commandedSpeed;
                previewTargetZ = localTarget.z;
            }

            float speedDiff = commandedSpeed - CurrentSpeedKmh;
            float targetMotor = 0f;
            float targetBrake = 0f;

            // Use the native proportional torque controller on clear owned
            // junction travel and unobstructed midblock cruising only. Every
            // traffic/safety constraint retains the original brake logic.
            bool smoothJunctionCruise = previewPassCruise && !emergencyStop &&
                !yieldForIntersection && !terminalHold && !obstacleAhead && !crossApproachSensorFiltered &&
                !tighterGeometry && localTarget.z > .2f && commandedSpeed > .1f &&
                commandedSpeed >= previewPassSpeed - .01f && speedDiff >= -1.5f;
            bool smoothRoadCruise = districtPreviewGuard && !emergencyStop && !obstacleAhead &&
                !crossApproachSensorFiltered && !yieldForIntersection && !terminalHold &&
                currentIntersectionReserved == null && queuedIntersection == null &&
                !previewConnectorTracking && !previewConnectorGranted && reservationExitRoad == null &&
                distanceRemaining > 22f && localTarget.z > 5f && absAngle < 4f &&
                commandedSpeed >= PreviewCruiseKmh - .01f && speedDiff >= -1.5f;
            bool smoothFollowing = following && !rawObstacleAhead && !emergencyStop &&
                previewNeighbourSpeedCap >= PreviewCruiseKmh &&
                !crossApproachSensorFiltered && !yieldForIntersection && !terminalHold &&
                currentIntersectionReserved == null && queuedIntersection == null &&
                !previewConnectorTracking && !previewConnectorGranted && reservationExitRoad == null &&
                distanceRemaining > 22f && localTarget.z > 5f && absAngle < 4f &&
                commandedSpeed > .1f && speedDiff >= -1.5f &&
                previewFollowGap - .8f > PreviewStoppingTravel(actualSpeed) + .5f;
            if (smoothJunctionCruise || smoothRoadCruise || smoothFollowing)
            {
                if (smoothJunctionCruise)
                {
                    float error = Mathf.Abs(speedDiff);
                    previewCruiseSamples++;
                    previewCruiseErrorTotal += error;
                    previewCruiseErrorMax = Mathf.Max(previewCruiseErrorMax, error);
                }
                else if (smoothRoadCruise) previewRoadCruiseSamples++;
                else previewFollowComfortSteps++;
                // Proportional native wheel torque with a small neutral band.
                // Ease off the throttle rather than applying a full brake for
                // tiny overspeed. No direct Rigidbody speed writes.
                if (speedDiff > .1f)
                    targetMotor = acceleration * Mathf.Clamp01((speedDiff - .1f) / 2f);
                else if (speedDiff < -.15f)
                    targetBrake = braking * .35f * Mathf.Clamp01((-speedDiff - .15f) / 1.35f);
            }
            else if (emergencyStop || speedDiff < (districtPreviewGuard ? -.25f : -2.5f) ||
                (districtPreviewGuard && commandedSpeed <= .1f))
            {
                targetBrake = braking;
                targetMotor = 0f;
            }
            else if (speedDiff > 1f && localTarget.z > 0.1f)
            {
                targetMotor = acceleration;
                targetBrake = 0f;
            }
            else if (localTarget.z <= 0.1f)
            {
                targetBrake = braking * 0.3f;
                targetMotor = 0f;
            }

            if (districtPreviewGuard)
            {
                bool fullBrake = targetBrake >= braking;
                if (fullBrake && !previewWasFullBrake)
                {
                    previewFullBrakeStarts++;
                    previewLastFullBrakeTime = Time.time;
                    previewLastFullBrakeReason = emergencyStop ? previewLastBrakeReason :
                        rawObstacleAhead ? "sensor speed cap:" + (previewSensor ?? "unknown") :
                        following ? "following speed cap" : previewNeighbourSpeedCap < PreviewCruiseKmh ? "side speed cap" :
                        yieldForIntersection || terminalHold ? "junction speed cap" : "speed control";
                }
                previewWasFullBrake = fullBrake;
            }

            // Smoothly ramp torque to prevent skidding
            currentMotorTorque = Mathf.MoveTowards(currentMotorTorque, targetMotor, (acceleration / torqueRampTime) * Time.fixedDeltaTime);
            currentBrakeTorque = Mathf.MoveTowards(currentBrakeTorque, targetBrake, (braking / 0.2f) * Time.fixedDeltaTime);

            if (smoothJunctionCruise || smoothRoadCruise || smoothFollowing)
            {
                // Do not fight the brakes with residual motor torque.
                if (targetBrake > 0f) currentMotorTorque = 0f;
                else if (currentBrakeTorque > 0f) currentMotorTorque = 0f;
            }
            if (districtPreviewGuard && targetBrake >= braking)
            {
                // No residual motor torque or brake ramp on a safety stop.
                currentMotorTorque = 0f;
                currentBrakeTorque = braking;
            }
            else if ((yieldForIntersection || terminalHold) && emergencyStop)
                currentMotorTorque = 0f;

            ApplyTorqueToWheels(currentMotorTorque, currentBrakeTorque);
            ApplyAntiRollBars();
            ApplyUprightStability();
            UpdateWheelVisuals();
        }

        private bool CheckObstaclesAhead(Vector3 targetPosition, SplineRoad junctionOutgoingRoad, out float closestDistance, out Rigidbody leadVehicleRb)
        {
            closestDistance = float.MaxValue;
            leadVehicleRb = null;
            crossApproachSensorFiltered = false;
            crossApproachSpeedLimit = JunctionCreepSpeed;
            if (districtPreviewGuard)
            {
                previewSensor = previewClassification = null;
                previewObstacle = null;
                previewObstacleDistance = 0f;
                ResetPreviewFollowing();
                previewNeighbourSpeedCap = PreviewCruiseKmh;
            }
#if UNITY_EDITOR
            editorObstacleSensor = null;
            editorObstacleCollider = null;
            editorObstacleDistance = 0f;
            editorObstacleClassification = null;
#endif

            Vector3 origin = transform.position + Vector3.up * 0.6f;
            Vector3 forward = transform.forward;
            Vector3 toTarget = (targetPosition - origin).normalized;
            toTarget.y = 0f;
            if (toTarget.sqrMagnitude > 0.01f) toTarget.Normalize();
            else toTarget = forward;

            // 1. Direct Forward SphereCast
            float sensorRange = districtPreviewGuard ? Mathf.Max(PreviewSensorRange, avoidanceRayDistance) : avoidanceRayDistance;
            CheckRay(origin, forward, sensorRange, 0.85f, targetPosition, junctionOutgoingRoad, "forward", false, ref closestDistance, ref leadVehicleRb);

            // 2. Curve Lookahead Cast (follows the spline lane ahead!)
            if (Vector3.Angle(forward, toTarget) > 4f)
            {
                CheckRay(origin, toTarget, sensorRange * 0.85f, 0.75f, targetPosition, junctionOutgoingRoad, "curve", false, ref closestDistance, ref leadVehicleRb);
            }

            // 3 & 4. Left and Right Whiskers (±12 degrees, 12m length) for cut-ins and merging
            Vector3 leftWhisker = Quaternion.Euler(0f, -12f, 0f) * forward;
            Vector3 rightWhisker = Quaternion.Euler(0f, 12f, 0f) * forward;
            CheckRay(origin, leftWhisker, 12f, 0.6f, targetPosition, junctionOutgoingRoad, "left whisker", true, ref closestDistance, ref leadVehicleRb);
            CheckRay(origin, rightWhisker, 12f, 0.6f, targetPosition, junctionOutgoingRoad, "right whisker", true, ref closestDistance, ref leadVehicleRb);

            // 5. Flank / Lateral Proximity Detection (Yielding for Side-by-Side & Merging Traffic)
            int overlapCount =
#if UNITY_EDITOR
                editorPilotRoute ? editorPilotPhysics.OverlapSphere(origin, 4.2f, obstacleOverlapBuffer, obstacleLayerMask, QueryTriggerInteraction.Ignore) :
#endif
                Physics.OverlapSphereNonAlloc(origin, 4.2f, obstacleOverlapBuffer, obstacleLayerMask, QueryTriggerInteraction.Ignore);
            if (districtPreviewGuard && overlapCount >= obstacleOverlapBuffer.Length)
            {
                DistrictPreviewSaturatedQueries++;
                closestDistance = 0f;
                leadVehicleRb = null;
                return true;
            }
            for (int i = 0; i < overlapCount; i++)
            {
                Collider col = obstacleOverlapBuffer[i];
                if (!IsBlockingObstacle(col)) continue;

                Rigidbody otherRb = col.attachedRigidbody;
                if (otherRb == null || otherRb == rb) continue;

                Vector3 localOther = transform.InverseTransformPoint(otherRb.position);
                // Within lateral distance of 3.8m and longitudinal zone (-1.8m to +5.5m)
                if (Mathf.Abs(localOther.x) < 3.8f && localOther.z > -1.8f && localOther.z < 5.5f)
                {
                    // A side/rear detection is not automatically a forward obstacle.
                    if (districtPreviewGuard && (PreviewRearSensorClear(otherRb) || TryRecordPreviewLead(otherRb, targetPosition) ||
                        PreviewClearRoadNeighbour(otherRb, targetPosition))) continue;

                    // Legacy priority remains for unproven conflicts and non-preview traffic.
                    bool otherIsPlayer = otherRb.GetComponent<CarController>() != null || col.GetComponentInParent<CarController>() != null;

                    // If other is ahead of us, or side-by-side and has priority
                    bool shouldYield = otherIsPlayer || localOther.z > 0.25f || (Mathf.Abs(localOther.z) <= 0.25f && otherRb.GetInstanceID() > rb.GetInstanceID());

                    if (shouldYield)
                    {
                        string classification = otherIsPlayer ? "player" : "unresolved flank conflict";
                        if (overlapCount < obstacleOverlapBuffer.Length && !otherIsPlayer &&
                            IsClearStoppedCrossApproach(otherRb, targetPosition, junctionOutgoingRoad, false, out classification))
                        {
                            RecordCrossApproachFilter();
                            continue;
                        }
                        float effectiveDist = Mathf.Max(1.0f, localOther.z + 1.2f);
                        if (effectiveDist < closestDistance)
                        {
                            closestDistance = effectiveDist;
                            leadVehicleRb = otherRb;
                            RecordObstacle("flank", col, effectiveDist, classification);
                        }
                    }
                }
            }

            return closestDistance < float.MaxValue;
        }

        private void ResetPreviewFollowing()
        {
            previewFollowBody = null;
            previewFollowGap = previewFollowSpeed = previewFollowClosing = previewFollowDesired = previewFollowCap = 0f;
        }

        // Keep independently classified leads separate from raw sensor hits.
        // A ray can hit the side of a car or a nearer irrelevant collider;
        // require actual directed-lane and bumper geometry before using ACC.
        private bool TryRecordPreviewLead(Rigidbody other, Vector3 targetPosition)
        {
            if (other == null || other == rb || currentRoad == null ||
                currentIntersectionReserved != null || queuedIntersection != null ||
                previewConnectorTracking || previewConnectorGranted || reservationExitRoad != null ||
                isWaitingForTurnaround || previewRemaining <= 22f ||
                !other.gameObject.activeInHierarchy || other.isKinematic ||
                Mathf.Abs(other.position.y - rb.position.y) > 1.5f) return false;
            Vector3 localTarget = transform.InverseTransformPoint(targetPosition);
            if (localTarget.z < 5f || Mathf.Abs(currentSteerAngle) > 4f ||
                Mathf.Abs(Mathf.Atan2(localTarget.x, localTarget.z) * Mathf.Rad2Deg) > 4f) return false;
            Collider[] colliders;
            if (other == districtPreviewPlayer) colliders = districtPreviewPlayerColliders;
            else
            {
                NpcCarAgent agent = other.GetComponent<NpcCarAgent>();
                if (agent == null || !agent.districtPreviewGuard || !agent.isActiveAndEnabled ||
                    agent.IsControlledExternally || agent.currentRoad != currentRoad ||
                    agent.isDrivingForwardOnRoad != isDrivingForwardOnRoad ||
                    agent.currentIntersectionReserved != null || agent.reservationExitRoad != null ||
                    agent.previewConnectorTracking || agent.previewConnectorGranted) return false;
                colliders = agent.obstacleBodyColliders;
            }
            if (!TryGetJunctionFootprint(out JunctionFootprint own, out Vector2 heading) ||
                !TryGetBodyFootprint(other, other.transform, colliders, out JunctionFootprint foreign, out Vector2 otherHeading) ||
                Vector2.Dot(heading, otherHeading) < .98f) return false;
            Vector2 right = RightOf(heading), otherRight = RightOf(otherHeading);
            Vector2 root = Planar(transform.position), otherRoot = Planar(other.transform.position);
            Vector2 offset = otherRoot - root;
            float along = Vector2.Dot(offset, heading);
            if (!(along > 0f && along <= PreviewSensorRange + 5f)) return false;
            float ownStation = currentRoad.TToDistance(currentT);
            float otherT = currentRoad.GetPreviewClosestT(other.position);
            float otherStation = currentRoad.TToDistance(otherT);
            float stationGap = (otherStation - ownStation) * (isDrivingForwardOnRoad ? 1f : -1f);
            if (!(stationGap > 0f) || Mathf.Abs(stationGap - along) > 1.5f) return false;
            Vector2 ownLane = Planar(currentRoad.GetLanePosition(currentT, isDrivingForwardOnRoad));
            Vector2 otherLane = Planar(currentRoad.GetLanePosition(otherT, isDrivingForwardOnRoad));
            Vector2 tangent = Planar(currentRoad.GetTangent(otherT) * (isDrivingForwardOnRoad ? 1f : -1f)).normalized;
            if (Vector2.Dot(tangent, heading) < .98f || (ownLane - root).sqrMagnitude > .75f * .75f ||
                (otherLane - otherRoot).sqrMagnitude > .75f * .75f) return false;
            Vector2 ownVelocity = Planar(rb.linearVelocity), otherVelocity = Planar(other.linearVelocity);
            float leadSpeed = Vector2.Dot(otherVelocity, heading);
            if (leadSpeed < -.1f || Vector2.Dot(ownVelocity, heading) < -.1f ||
                Mathf.Abs(Vector2.Dot(otherVelocity - ownVelocity, right)) > .35f ||
                other.angularVelocity.magnitude > .1f) return false;
            Vector2 delta = offset + otherRight * foreign.center.x + otherHeading * foreign.center.y -
                right * own.center.x - heading * own.center.y;
            float halfLength = Mathf.Abs(Vector2.Dot(otherRight, heading)) * foreign.half.x +
                Mathf.Abs(Vector2.Dot(otherHeading, heading)) * foreign.half.y;
            float halfWidth = Mathf.Abs(Vector2.Dot(otherRight, right)) * foreign.half.x +
                Mathf.Abs(Vector2.Dot(otherHeading, right)) * foreign.half.y;
            float gap = Vector2.Dot(delta, heading) - own.half.y - halfLength;
            // No classification of a side-only body or an existing overlap.
            if (!(gap > 0f) || Mathf.Abs(Vector2.Dot(delta, right)) >= own.half.x + halfWidth ||
                !float.IsFinite(leadSpeed)) return false;
            if (previewFollowBody == null || gap < previewFollowGap)
            {
                previewFollowBody = other;
                previewFollowGap = gap;
                previewFollowSpeed = Mathf.Max(0f, leadSpeed) * 3.6f;
            }
            return true;
        }

        private void ApplyPreviewFollowing(float actualSpeed, ref float commandedSpeed, ref bool emergencyStop)
        {
            previewFollowSteps++;
            float leadSpeed = previewFollowSpeed / 3.6f;
            float closing = actualSpeed - leadSpeed;
            previewFollowClosing = closing * 3.6f;
            // Provisional comfort tuning: 2m standstill gap, 1.3s headway
            // and extra gap when closing. The independent stationary-lead
            // stopping envelope always wins, even if the lead is moving.
            previewFollowDesired = 2f + 1.3f * actualSpeed + .6f * Mathf.Max(0f, closing);
            float available = Mathf.Max(0f, previewFollowGap - .8f);
            float comfort = Mathf.Max(0f, leadSpeed + (previewFollowGap - previewFollowDesired) / 1.5f) * 3.6f;
            previewFollowCap = Mathf.Min(comfort, PreviewSafeSpeedKmh(available));
            if (leadSpeed < .25f && previewFollowGap <= 2f)
                previewFollowCap = 0f;
            commandedSpeed = Mathf.Min(commandedSpeed, previewFollowCap);
            if (available <= PreviewStoppingTravel(actualSpeed) + .2f)
            {
                emergencyStop = true;
                previewFollowEmergencySteps++;
            }
            if (emergencyStop || commandedSpeed <= .1f)
                isWaitingInTraffic = true;
        }

        // Midblock perception only. The broad sensors collect candidates; a
        // known vehicle is not a lead solely because a wide cast hit its side.
        // Require physical footprint separation and bounded lateral motion,
        // and leave the independent relative-motion collision brake intact.
        private bool PreviewClearRoadNeighbour(Rigidbody other, Vector3 targetPosition)
        {
            if (other == null || other == rb || currentRoad == null ||
                currentIntersectionReserved != null || queuedIntersection != null ||
                previewConnectorTracking || previewConnectorGranted || reservationExitRoad != null ||
                isWaitingForTurnaround || previewRemaining <= 22f ||
                !other.gameObject.activeInHierarchy || other.isKinematic) return false;

            Collider[] otherColliders;
            if (other == districtPreviewPlayer) otherColliders = districtPreviewPlayerColliders;
            else
            {
                NpcCarAgent agent = other.GetComponent<NpcCarAgent>();
                if (agent == null || !agent.districtPreviewGuard || !agent.isActiveAndEnabled ||
                    agent.IsControlledExternally || agent.currentRoad == null ||
                    agent.currentIntersectionReserved != null || agent.previewConnectorTracking ||
                    agent.previewConnectorGranted || agent.reservationExitRoad != null ||
                    agent.previewRemaining <= 22f) return false;
                otherColliders = agent.obstacleBodyColliders;
            }
            if (!TryGetJunctionFootprint(out JunctionFootprint own, out Vector2 heading) ||
                !TryGetBodyFootprint(other, other.transform, otherColliders, out JunctionFootprint foreign, out Vector2 otherHeading))
                return false;
            Vector2 root = Planar(transform.position), otherRoot = Planar(other.transform.position);
            if (!(FootprintSeparation(own, root, heading, JunctionFootprintMargin, foreign, otherRoot, otherHeading) > 0f))
                return false;

            Vector3 localTarget = transform.InverseTransformPoint(targetPosition);
            if (localTarget.z < 5f || Mathf.Abs(Vector2.Dot(heading, otherHeading)) < .98f) return false;
            float desiredSteer = Mathf.Clamp(Mathf.Atan2(localTarget.x, localTarget.z) * Mathf.Rad2Deg, -maxSteerAngle, maxSteerAngle);
            float steer = Mathf.Max(Mathf.Abs(desiredSteer), Mathf.Abs(currentSteerAngle));
            if (steer > 4f) return false;
            Vector2 front = Planar((frontLeftCollider.transform.position + frontRightCollider.transform.position) * .5f);
            Vector2 rear = Planar((rearLeftCollider.transform.position + rearRightCollider.transform.position) * .5f);
            float wheelbase = Vector2.Dot(front - rear, heading);
            if (!(wheelbase > .5f)) return false;

            Vector2 ownVelocity = Planar(rb.linearVelocity), foreignVelocity = Planar(other.linearVelocity);
            if (Vector2.Dot(ownVelocity, heading) < -.1f) return false;
            float speed = Mathf.Max(ownVelocity.magnitude, PreviewCruiseKmh / 3.6f);
            float horizon = Mathf.Max(2f, PreviewReaction + ownVelocity.magnitude / PreviewDeceleration);
            // Do not classify beyond the current road approach or at extreme speeds.
            if (horizon > 5f || speed * horizon + lookAheadDistance > previewRemaining) return false;
            float ownYaw = Mathf.Max(rb.angularVelocity.magnitude, speed * Mathf.Tan(steer * Mathf.Deg2Rad) / wheelbase);
            float foreignYaw = other.angularVelocity.magnitude;
            Vector2 right = RightOf(heading), otherRight = RightOf(otherHeading);
            Vector2 delta = otherRoot - root + otherRight * foreign.center.x +
                otherHeading * foreign.center.y - right * own.center.x - heading * own.center.y;
            float lateral = Vector2.Dot(delta, right);
            float foreignWidth = Mathf.Abs(Vector2.Dot(otherRight, right)) * foreign.half.x +
                Mathf.Abs(Vector2.Dot(otherHeading, right)) * foreign.half.y;
            float gap = Mathf.Abs(lateral) - own.half.x - foreignWidth;
            float signedClosing = -Mathf.Sign(lateral) * Vector2.Dot(foreignVelocity - ownVelocity, right);
            // Bound yaw-induced translation and footprint rotation in addition
            // to measured relative lateral velocity. Unknown/closing geometry
            // keeps normal braking; this proof is repeated on each sensor hit.
            float turnBudget = .5f * horizon * horizon * (speed * ownYaw + foreignVelocity.magnitude * foreignYaw) +
                horizon * (own.Radius * ownYaw + foreign.Radius * foreignYaw);
            float budget = Mathf.Max(0f, signedClosing) * horizon + turnBudget;
            float clearance = gap - budget;
            previewNeighbourAssessment = "lateral clearance not proven";
            previewNeighbourGap = gap;
            previewNeighbourBudget = budget;
            if (clearance > JunctionFootprintMargin)
            {
                previewClearSideHits++;
                previewNeighbourAssessment = "separate lateral corridor";
                return true;
            }

            // Full cruise may not fit beside another same-direction vehicle,
            // while a shorter, slower stopping envelope still fits. Try
            // bounded caps only from near-creep speed, never shrink the
            // physical clearance margin or ignore actual speed/yaw.
            if (gap > JunctionFootprintMargin && Vector2.Dot(heading, otherHeading) > .98f &&
                Vector2.Dot(foreignVelocity, heading) >= 0f && ownVelocity.magnitude <= 10f / 3.6f)
            {
                for (int i = 0; i < 3; i++)
                {
                    float cap = i == 0 ? 10f : i == 1 ? 6f : 4f;
                    float limitedSpeed = Mathf.Max(ownVelocity.magnitude, (cap + 1.5f) / 3.6f);
                    float limitedHorizon = Mathf.Max(2f, PreviewReaction + limitedSpeed / PreviewDeceleration);
                    if (limitedSpeed * limitedHorizon + lookAheadDistance > previewRemaining) continue;
                    float limitedYaw = Mathf.Max(rb.angularVelocity.magnitude,
                        limitedSpeed * Mathf.Tan(steer * Mathf.Deg2Rad) / wheelbase);
                    float limitedBudget = Mathf.Max(0f, signedClosing) * limitedHorizon +
                        .5f * limitedHorizon * limitedHorizon *
                        (limitedSpeed * limitedYaw + foreignVelocity.magnitude * foreignYaw) +
                        limitedHorizon * (own.Radius * limitedYaw + foreign.Radius * foreignYaw);
                    if (!(gap - limitedBudget > JunctionFootprintMargin)) continue;
                    previewNeighbourSpeedCap = Mathf.Min(previewNeighbourSpeedCap, cap);
                    previewClearSideHits++;
                    previewNeighbourAssessment = "separate lateral corridor at limited speed";
                    previewNeighbourBudget = limitedBudget;
                    return true;
                }
            }

            // A genuinely rear-only, aligned follower is responsible for its
            // own stopping distance. Braking its forward-moving leader would
            // make a rear-end encounter worse. Never exempt existing overlap,
            // a cut-in, reverse motion, or a turning/side-by-side body.
            float foreignLength = Mathf.Abs(Vector2.Dot(otherRight, heading)) * foreign.half.x +
                Mathf.Abs(Vector2.Dot(otherHeading, heading)) * foreign.half.y;
            float rearGap = -Vector2.Dot(delta, heading) - own.half.y - foreignLength;
            if (Vector2.Dot(heading, otherHeading) > .98f &&
                Vector2.Dot(foreignVelocity, heading) >= -.1f &&
                rearGap > JunctionFootprintMargin && turnBudget < JunctionFootprintMargin &&
                Mathf.Abs(Vector2.Dot(foreignVelocity - ownVelocity, right)) * horizon < JunctionFootprintMargin)
            {
                previewClearRearHits++;
                previewNeighbourAssessment = "rear-only follower";
                previewNeighbourGap = rearGap;
                previewNeighbourBudget = turnBudget;
                return true;
            }
            return false;
        }

        private void CheckRay(Vector3 origin, Vector3 dir, float distance, float radius,
            Vector3 targetPosition, SplineRoad junctionOutgoingRoad, string sensor, bool whisker,
            ref float closestDist, ref Rigidbody closestRb)
        {
            RaycastHit hit;
            bool found =
#if UNITY_EDITOR
                editorPilotRoute ? editorPilotPhysics.SphereCast(origin, radius, dir, out hit, distance, obstacleLayerMask, QueryTriggerInteraction.Ignore) :
#endif
                Physics.SphereCast(origin, radius, dir, out hit, distance, obstacleLayerMask, QueryTriggerInteraction.Ignore);
            if (!found) return;

            bool blocking = IsBlockingObstacle(hit.collider);
            string classification = "filtered surface or own collider";
            bool clearNeighbour = blocking && districtPreviewGuard &&
                (PreviewRearSensorClear(hit.rigidbody) || TryRecordPreviewLead(hit.rigidbody, targetPosition) || PreviewClearRoadNeighbour(hit.rigidbody, targetPosition));
            if (blocking && !clearNeighbour && !IsClearStoppedCrossApproach(hit.rigidbody, targetPosition, junctionOutgoingRoad, whisker, out classification))
            {
                AcceptObstacle(hit, sensor, classification, ref closestDist, ref closestRb);
                return;
            }

            // The closest hit can be our own body, road geometry or a
            // proven-clear stopped cross approach. Inspect the remaining hits
            // rather than hiding vehicles behind that first collider.
            RaycastHit[] buffer = districtPreviewGuard ? previewCastBuffer : obstacleCastBuffer;
            int count =
#if UNITY_EDITOR
                editorPilotRoute ? editorPilotPhysics.SphereCast(origin, radius, dir, buffer, distance, obstacleLayerMask, QueryTriggerInteraction.Ignore) :
#endif
                Physics.SphereCastNonAlloc(origin, radius, dir, buffer, distance, obstacleLayerMask, QueryTriggerInteraction.Ignore);
            if (count == 0 || count >= buffer.Length)
            {
                if (districtPreviewGuard)
                {
                    DistrictPreviewSaturatedQueries++;
                    closestDist = 0f;
                    closestRb = null;
                    return;
                }
                if (blocking) AcceptObstacle(hit, sensor, "multi-hit buffer unavailable", ref closestDist, ref closestRb);
                return;
            }

            if (blocking && !clearNeighbour) RecordCrossApproachFilter(whisker);
            for (int i = 0; i < count; i++)
            {
                RaycastHit candidate = buffer[i];
                if (!IsBlockingObstacle(candidate.collider)) continue;
                if (blocking && candidate.rigidbody == hit.rigidbody) continue; // Whole body checked above.
                if (districtPreviewGuard && (PreviewRearSensorClear(candidate.rigidbody) || TryRecordPreviewLead(candidate.rigidbody, targetPosition) ||
                    PreviewClearRoadNeighbour(candidate.rigidbody, targetPosition))) continue;
                if (IsClearStoppedCrossApproach(candidate.rigidbody, targetPosition, junctionOutgoingRoad, whisker, out string candidateClassification))
                {
                    RecordCrossApproachFilter(whisker);
                    continue;
                }
                AcceptObstacle(candidate, sensor, candidateClassification, ref closestDist, ref closestRb);
            }
        }

        private void AcceptObstacle(RaycastHit hit, string sensor, string classification, ref float closestDist, ref Rigidbody closestRb)
        {
            if (hit.distance >= closestDist) return;
            closestDist = hit.distance;
            closestRb = hit.rigidbody;
            RecordObstacle(sensor, hit.collider, hit.distance, classification);
        }

        private void RecordObstacle(string sensor, Collider collider, float distance, string classification)
        {
            if (districtPreviewGuard)
            {
                previewSensor = sensor;
                previewObstacle = collider;
                previewObstacleDistance = distance;
                previewClassification = classification;
            }
#if UNITY_EDITOR
            if (!editorPilotRoute) return;
            editorObstacleSensor = sensor;
            editorObstacleCollider = collider;
            editorObstacleDistance = distance;
            editorObstacleClassification = classification;
#endif
        }

        private void RecordCrossApproachFilter(bool whisker = false)
        {
            crossApproachSensorFiltered = true;
#if UNITY_EDITOR
            if (editorPilotRoute)
            {
                editorCrossApproachFiltered++;
                if (whisker)
                {
                    editorWhiskerCreepHits++;
                    editorLowestWhiskerSpeed = Mathf.Min(editorLowestWhiskerSpeed, crossApproachSpeedLimit);
                }
            }
#endif
        }

        private bool IsClearStoppedCrossApproach(Rigidbody otherRb, Vector3 targetPosition, SplineRoad outgoing,
            bool whisker, out string classification)
        {
            // Reservation alone is never an obstacle exemption.
            classification = "no owned directed junction";
            RoadIntersection junction = currentIntersectionReserved;
            if (junction == null || reservationApproachRoad == null || outgoing == null ||
                outgoing == reservationApproachRoad || !junction.HasEntry(this) || rb == null)
                return false;
            classification = "not another rigidbody";
            if (otherRb == null || otherRb == rb) return false;
            classification = "owner speed above 15 km/h";
            if (CurrentSpeedKmh > 15f) return false;
            classification = "other body moving";
            if (otherRb.linearVelocity.sqrMagnitude >= .25f * .25f ||
                otherRb.angularVelocity.sqrMagnitude >= .1f * .1f) return false;
            classification = "target not ahead";
            if (transform.InverseTransformPoint(targetPosition).z < .5f) return false;

            NpcCarAgent other = otherRb.GetComponent<NpcCarAgent>();
            classification = "not a normal enabled NPC";
            if (other == null || other.IsControlledExternally || otherRb.GetComponent<CarController>() != null ||
                !IsObstacleAgentActive(other)) return false;
            classification = "not queued and yielding at owned junction";
            if (other.queuedIntersection != junction || !other.isWaitingAtIntersection || !junction.HasQueuedEntry(other) ||
                junction.HasEntry(other)) return false;
            classification = "not a distinct directed incoming arm";
            if (other.currentRoad == null || other.currentRoad == reservationApproachRoad ||
                (other.isDrivingForwardOnRoad ? other.currentRoad.endIntersection : other.currentRoad.startIntersection) != junction)
                return false;
            // A directed incoming lane can share the same road asset as
            // our outgoing lane. Do not assume separation from that alone.
            bool opposingExitLane = other.currentRoad == outgoing;
            if (opposingExitLane && (!districtPreviewGuard || !other.districtPreviewGuard ||
                !previewConnectorGranted || !previewConnectorTracking || previewConnector == null ||
                previewConnector.Node != junction || previewConnector.Outgoing != outgoing ||
                previewConnector.Forward == other.isDrivingForwardOnRoad))
                return false;

            float otherT = other.districtPreviewGuard ? other.currentRoad.GetPreviewClosestT(otherRb.position) :
                other.currentRoad.GetClosestT(otherRb.position);
            float station = other.currentRoad.TToDistance(otherT);
            float remaining = other.isDrivingForwardOnRoad ? other.currentRoad.GetTotalLength() - station : station;
            classification = "other inside 5m stop buffer";
            if (remaining < JunctionStopBuffer - 1f) return false;

            if (opposingExitLane)
            {
                // Only the stopped, genuinely queued opposing lane, with
                // actual alignment and clearance. Same-direction leads,
                // players, moving cars and distinct arms retain old policy.
                classification = "opposing lane outside audited queue pose";
                if (remaining < PreviewQueueStopBuffer(other.currentRoad.GetTotalLength()) - 1f ||
                    other.reservationExitRoad != null || other.previewConnectorGranted ||
                    other.districtPreviewFault || other.isWaitingForTurnaround) return false;
                Vector3 lane = other.currentRoad.GetLanePosition(otherT, other.isDrivingForwardOnRoad);
                Vector3 tangent = PreviewHorizontal(other.currentRoad.GetTangent(otherT) *
                    (other.isDrivingForwardOnRoad ? 1f : -1f));
                if (tangent.sqrMagnitude < .99f ||
                    Vector3.Dot(tangent, PreviewHorizontal(other.transform.forward)) < .95f ||
                    (Planar(otherRb.position) - Planar(lane)).sqrMagnitude > .75f * .75f)
                    return false;
                classification = "opposing lane connector footprint blocked";
                if (!TryGetJunctionFootprint(out JunctionFootprint own, out _) ||
                    PreviewConnectorBodyBlocks(previewConnector, own, otherRb, other.obstacleBodyColliders))
                    return false;
                // Require the existing oriented arc AND straight/velocity
                // braking sweep from the actual pose, not only the planned
                // centerline. Keep independent predictive braking afterwards.
                if (!CheckWhiskerFootprint(other, targetPosition, out classification)) return false;
                previewOpposingLaneClearSteps++;
                classification = "clear opposing lane connector and braking sweep";
                return true;
            }

            // Side whiskers are not following paths. Evaluate a bounded, oriented
            // footprint prediction instead of expanding world AABBs by a circle.
            if (whisker)
                return CheckWhiskerFootprint(other, targetPosition, out classification);

            // Conservative planar envelope: actual collider bounds and a
            // circumscribed radius about our root, rechecked on every step.
            classification = "missing physical body envelope";
            if (obstacleBodyColliders == null || other.obstacleBodyColliders == null) return false;
            Vector3 root = transform.position;
            float radius = 0f;
            bool hasBody = false;
            foreach (Collider col in obstacleBodyColliders)
            {
                if (col == null || !col.enabled || col.isTrigger || col.attachedRigidbody != rb || !col.gameObject.activeInHierarchy) continue;
                if (!(col is WheelCollider)) hasBody = true;
                Bounds bounds = col.bounds;
                float x = Mathf.Abs(bounds.center.x - root.x) + bounds.extents.x;
                float z = Mathf.Abs(bounds.center.z - root.z) + bounds.extents.z;
                radius = Mathf.Max(radius, Mathf.Sqrt(x * x + z * z));
            }
            if (!hasBody || radius <= 0f) return false;
            radius += .5f;

            // Forward, curve and flank retain the previous full-target guard.
            float speed = rb.linearVelocity.magnitude;
            // Design margin, not a measured braking-distance guarantee.
            float brakeTravel = .5f + speed * .25f + speed * speed / 4f;
            Vector3 heading = Vector3.ProjectOnPlane(transform.forward, Vector3.up).normalized;
            Vector3 velocity = Vector3.ProjectOnPlane(rb.linearVelocity, Vector3.up);
            Vector3 corridorTarget = targetPosition;
            bool otherHasBody = false;
            foreach (Collider col in other.obstacleBodyColliders)
            {
                if (col == null || !col.enabled || col.isTrigger || col.attachedRigidbody != otherRb || !col.gameObject.activeInHierarchy) continue;
                if (!(col is WheelCollider)) otherHasBody = true;
                Bounds bounds = col.bounds;
                bounds.center = new Vector3(bounds.center.x, 0f, bounds.center.z);
                bounds.extents = new Vector3(bounds.extents.x + radius, 1f, bounds.extents.z + radius);
                classification = "full pursuit corridor blocked";
                if (!PlanarSegmentClear(bounds, root, corridorTarget)) return false;
                classification = "forward braking corridor blocked";
                if (!PlanarSegmentClear(bounds, root, root + heading * brakeTravel)) return false;
                classification = "velocity braking corridor blocked";
                if (velocity.sqrMagnitude > .01f && !PlanarSegmentClear(bounds, root, root + velocity.normalized * brakeTravel)) return false;
            }
            classification = otherHasBody ? "clear stopped cross approach" : "missing other physical body";
            return otherHasBody;
        }

        // A planar rectangle expressed in a vehicle's horizontal heading frame.
        // Local offsets account for a body collider not centered on the root.
        private struct JunctionFootprint
        {
            public Vector2 center;
            public Vector2 half;
            public float Radius => center.magnitude + half.magnitude;
        }

        private static Vector2 Planar(Vector3 v) => new Vector2(v.x, v.z);
        private static Vector2 RightOf(Vector2 forward) => new Vector2(forward.y, -forward.x);

        private static void IncludeFootprintProjection(Vector2 center, Vector2 half,
            ref Vector2 min, ref Vector2 max)
        {
            min = Vector2.Min(min, center - half);
            max = Vector2.Max(max, center + half);
        }

        private bool TryGetJunctionFootprint(out JunctionFootprint footprint, out Vector2 forward) =>
            TryGetBodyFootprint(rb, transform, obstacleBodyColliders, out footprint, out forward);

        private static bool TryGetBodyFootprint(Rigidbody body, Transform bodyTransform, Collider[] colliders,
            out JunctionFootprint footprint, out Vector2 forward)
        {
            footprint = default;
            forward = bodyTransform != null ? Planar(bodyTransform.forward).normalized : default;
            if (forward.sqrMagnitude < .99f || colliders == null || body == null) return false;
            Vector2 right = RightOf(forward);
            Vector2 root = Planar(bodyTransform.position);
            Vector2 min = new Vector2(float.PositiveInfinity, float.PositiveInfinity);
            Vector2 max = new Vector2(float.NegativeInfinity, float.NegativeInfinity);
            bool hasBody = false;
            foreach (Collider col in colliders)
            {
                if (col == null || !col.enabled || col.isTrigger || col.attachedRigidbody != body ||
                    !col.gameObject.activeInHierarchy) continue;
                if (col is BoxCollider box)
                {
                    // Project the actual three oriented half-axes, including tilt
                    // and object scale, rather than a world-aligned bounds box.
                    Vector2 center = Planar(box.transform.TransformPoint(box.center)) - root;
                    Vector2 x = Planar(box.transform.TransformVector(Vector3.right * (box.size.x * .5f)));
                    Vector2 y = Planar(box.transform.TransformVector(Vector3.up * (box.size.y * .5f)));
                    Vector2 z = Planar(box.transform.TransformVector(Vector3.forward * (box.size.z * .5f)));
                    Vector2 half = new Vector2(
                        Mathf.Abs(Vector2.Dot(x, right)) + Mathf.Abs(Vector2.Dot(y, right)) + Mathf.Abs(Vector2.Dot(z, right)),
                        Mathf.Abs(Vector2.Dot(x, forward)) + Mathf.Abs(Vector2.Dot(y, forward)) + Mathf.Abs(Vector2.Dot(z, forward)));
                    IncludeFootprintProjection(new Vector2(Vector2.Dot(center, right), Vector2.Dot(center, forward)), half, ref min, ref max);
                    hasBody = true;
                }
                else if (col is WheelCollider wheel)
                {
                    // WheelCollider is a suspension ray; also enclose the
                    // physical wheel radius throughout its suspension travel.
                    Vector3 scale = wheel.transform.lossyScale;
                    float maxScale = Mathf.Max(Mathf.Abs(scale.x), Mathf.Max(Mathf.Abs(scale.y), Mathf.Abs(scale.z)));
                    float radius = wheel.radius * maxScale;
                    Vector2 center = Planar(wheel.transform.TransformPoint(wheel.center)) - root;
                    Vector2 travel = Planar(wheel.transform.TransformVector(Vector3.down * wheel.suspensionDistance));
                    center += travel * .5f;
                    Vector2 half = new Vector2(radius + Mathf.Abs(Vector2.Dot(travel, right)) * .5f,
                        radius + Mathf.Abs(Vector2.Dot(travel, forward)) * .5f);
                    IncludeFootprintProjection(new Vector2(Vector2.Dot(center, right), Vector2.Dot(center, forward)), half, ref min, ref max);
                }
                else
                {
                    // Unknown shape: keep its full world bounds, projected
                    // conservatively into the heading frame.
                    Bounds bounds = col.bounds;
                    if (bounds.size.sqrMagnitude <= .000001f) return false;
                    Vector2 center = Planar(bounds.center) - root;
                    Vector2 e = Planar(bounds.extents);
                    Vector2 half = new Vector2(Mathf.Abs(right.x) * e.x + Mathf.Abs(right.y) * e.y,
                        Mathf.Abs(forward.x) * e.x + Mathf.Abs(forward.y) * e.y);
                    IncludeFootprintProjection(new Vector2(Vector2.Dot(center, right), Vector2.Dot(center, forward)), half, ref min, ref max);
                    hasBody = true;
                }
            }
            if (!hasBody || !(max.x > min.x && max.y > min.y)) return false;
            footprint.center = (min + max) * .5f;
            footprint.half = (max - min) * .5f;
            return true;
        }

        private static float AxisSeparation(Vector2 delta, Vector2 axis, Vector2 aRight, Vector2 aForward,
            Vector2 aHalf, Vector2 bRight, Vector2 bForward, Vector2 bHalf)
        {
            return Mathf.Abs(Vector2.Dot(delta, axis)) -
                (Mathf.Abs(Vector2.Dot(aRight, axis)) * aHalf.x + Mathf.Abs(Vector2.Dot(aForward, axis)) * aHalf.y +
                 Mathf.Abs(Vector2.Dot(bRight, axis)) * bHalf.x + Mathf.Abs(Vector2.Dot(bForward, axis)) * bHalf.y);
        }

        private static float FootprintSeparation(JunctionFootprint a, Vector2 aRoot, Vector2 aForward, float padding,
            JunctionFootprint b, Vector2 bRoot, Vector2 bForward)
        {
            Vector2 ar = RightOf(aForward), br = RightOf(bForward);
            Vector2 ac = aRoot + ar * a.center.x + aForward * a.center.y;
            Vector2 bc = bRoot + br * b.center.x + bForward * b.center.y;
            Vector2 delta = bc - ac;
            Vector2 ah = a.half + Vector2.one * padding;
            Vector2 bh = b.half;
            // A positive separating-axis gap proves the padded rectangles do
            // not overlap; this is not Euclidean bumper distance.
            return Mathf.Max(
                Mathf.Max(AxisSeparation(delta, ar, ar, aForward, ah, br, bForward, bh),
                          AxisSeparation(delta, aForward, ar, aForward, ah, br, bForward, bh)),
                Mathf.Max(AxisSeparation(delta, br, ar, aForward, ah, br, bForward, bh),
                          AxisSeparation(delta, bForward, ar, aForward, ah, br, bForward, bh)));
        }

        private static Vector2 RotatePlanar(Vector2 forward, float radians)
        {
            float c = Mathf.Cos(radians), sin = Mathf.Sin(radians);
            return forward * c + RightOf(forward) * sin;
        }

        private bool CheckWhiskerFootprint(NpcCarAgent other, Vector3 targetPosition, out string classification)
        {
            classification = "missing oriented body footprint";
            if (!TryGetJunctionFootprint(out JunctionFootprint own, out Vector2 heading) ||
                !other.TryGetJunctionFootprint(out JunctionFootprint stopped, out Vector2 otherHeading)) return false;

            Vector2 root = Planar(transform.position), otherRoot = Planar(other.transform.position);
            Vector2 front = Planar((frontLeftCollider.transform.position + frontRightCollider.transform.position) * .5f);
            Vector2 rear = Planar((rearLeftCollider.transform.position + rearRightCollider.transform.position) * .5f);
            float wheelbase = Vector2.Dot(front - rear, heading);
            classification = "invalid wheelbase for oriented sweep";
            if (!(wheelbase > .5f)) return false;

            Vector3 localTarget = transform.InverseTransformPoint(targetPosition);
            // Same steering command as the real controller; earlier gate
            // requires z >= .5, so its anti-donut alternate target is inactive.
            float steer = Mathf.Clamp(previewConnectorTracking ? PreviewConnectorSteer(targetPosition) :
                Mathf.Atan2(localTarget.x, Mathf.Max(.1f, localTarget.z)) * Mathf.Rad2Deg,
                -maxSteerAngle, maxSteerAngle) * Mathf.Deg2Rad;
            float curvature = Mathf.Tan(steer) / wheelbase;
            Vector2 rearOffset = root - rear;
            Vector2 velocity = Planar(rb.linearVelocity);
            Vector2 travelDirection = velocity.sqrMagnitude > .01f ? velocity.normalized : heading;

            // Prefer the existing 10 km/h cap. If only a shorter stopping
            // horizon fits, try 6 then 4 km/h. Never ignore actual speed.
            for (int i = 0; i < 3; i++)
            {
                float cap = i == 0 ? JunctionCreepSpeed : i == 1 ? 6f : 4f;
                float speed = Mathf.Max(rb.linearVelocity.magnitude, cap / 3.6f);
                float horizon = .5f + speed * .25f + speed * speed / 4f;
                // Include limited motion of the stopped car over our design
                // reaction/braking interval, in addition to the .5m margin.
                float otherMotion = (other.rb.linearVelocity.magnitude + other.rb.angularVelocity.magnitude * stopped.Radius) *
                    (.25f + speed / 2f);
                float margin = JunctionFootprintMargin + otherMotion;
                float separation;
                if (WhiskerSweepClear(own, root, heading, rearOffset, curvature, travelDirection, horizon, margin,
                    stopped, otherRoot, otherHeading, out separation))
                {
                    crossApproachSpeedLimit = Mathf.Min(crossApproachSpeedLimit, cap);
                    RecordWhiskerGeometry(horizon, separation);
                    classification = "clear oriented whisker braking sweep";
                    return true;
                }
                RecordWhiskerGeometry(horizon, separation);
            }
            classification = "oriented whisker braking sweep blocked";
            return false;
        }

        private static bool WhiskerSweepClear(JunctionFootprint own, Vector2 root, Vector2 heading, Vector2 rearOffset,
            float curvature, Vector2 velocityDirection, float horizon, float margin,
            JunctionFootprint other, Vector2 otherRoot, Vector2 otherHeading, out float minSeparation)
        {
            minSeparation = float.PositiveInfinity;
            // Midpoint samples enclose the continuous constant-steer arc:
            // pad by half the rear-axle translation plus a bound on corner
            // rotation, and also check straight/velocity braking alternatives.
            int count = Mathf.Max(1, Mathf.CeilToInt(horizon / .25f));
            float step = horizon / count;
            float rotationPadding = (own.Radius + rearOffset.magnitude) * Mathf.Abs(curvature) * step * .5f;
            float arcPadding = margin + step * .5f + rotationPadding;
            float straightPadding = margin + step * .5f;
            Vector2 rear = root - rearOffset;
            Vector2 right = RightOf(heading);
            for (int i = 0; i < count; i++)
            {
                float distance = (i + .5f) * step;
                float yaw = curvature * distance;
                Vector2 turned = RotatePlanar(heading, yaw);
                Vector2 rearAt = Mathf.Abs(curvature) < .0001f
                    ? rear + heading * distance
                    : rear + heading * (Mathf.Sin(yaw) / curvature) + right * ((1f - Mathf.Cos(yaw)) / curvature);
                Vector2 rootAt = rearAt + turned * Vector2.Dot(rearOffset, heading) +
                    RightOf(turned) * Vector2.Dot(rearOffset, right);
                float arc = FootprintSeparation(own, rootAt, turned, arcPadding, other, otherRoot, otherHeading);
                float straight = FootprintSeparation(own, root + heading * distance, heading, straightPadding, other, otherRoot, otherHeading);
                float velocity = FootprintSeparation(own, root + velocityDirection * distance, heading, straightPadding, other, otherRoot, otherHeading);
                minSeparation = Mathf.Min(minSeparation, Mathf.Min(arc, Mathf.Min(straight, velocity)));
                if (!(minSeparation > 0f)) return false;
            }
            return true;
        }

        private void RecordWhiskerGeometry(float horizon, float separation)
        {
#if UNITY_EDITOR
            if (editorPilotRoute)
            {
                editorWhiskerHorizon = horizon;
                editorWhiskerSeparation = separation;
            }
#endif
        }

        private bool IsObstacleAgentActive(NpcCarAgent other)
        {
#if UNITY_EDITOR
            // The isolated pilot manually calls Awake/FixedUpdate without
            // normal Play Mode activation callbacks. Match only its owned
            // physics scene, and still require enabled and active objects.
            if (editorPilotRoute && !Application.isPlaying)
                return other.editorPilotRoute && other.enabled && other.gameObject.activeInHierarchy &&
                    editorPilotPhysics.Equals(other.editorPilotPhysics);
#endif
            return other.isActiveAndEnabled;
        }

        private static bool PlanarSegmentClear(Bounds bounds, Vector3 from, Vector3 to)
        {
            from.y = 0f;
            to.y = 0f;
            if (bounds.Contains(from) || bounds.Contains(to)) return false;
            Vector3 delta = to - from;
            float length = delta.magnitude;
            return length < .001f || !bounds.IntersectRay(new Ray(from, delta / length), out float enter) || enter > length;
        }

        private void ClearIntersectionState()
        {
            ResetPreviewConnector();
            if (queuedIntersection != null && queuedIntersection != currentIntersectionReserved)
                queuedIntersection.ExitIntersection(this);
            if (currentIntersectionReserved != null)
                currentIntersectionReserved.ExitIntersection(this);
            queuedIntersection = null;
            currentIntersectionReserved = null;
            reservationExitRoad = null;
            reservationApproachRoad = null;
            reservationApproachForward = false;
            reservationExitForward = false;
            isWaitingAtIntersection = false;
        }

        // Called only by the existing pool return path, never during driving.
        // Recovery.OnDisable still cancels its own coroutine and ownership.
        public void ResetForPoolReturn()
        {
            SetDistrictPreviewGuard(false);
            unchecked { turnaroundPlanningLifetime++; }
            CancelTerminalTurnaroundReservation();
            ClearIntersectionState();
            currentMotorTorque = 0f;
            currentBrakeTorque = 0f;
            currentSteerAngle = 0f;
            if (allWheelColliders != null)
            {
                foreach (var wheel in allWheelColliders)
                {
                    if (wheel == null) continue;
                    wheel.motorTorque = 0f;
                    wheel.brakeTorque = 0f;
                    wheel.steerAngle = 0f;
                }
            }
            isWaitingForTurnaround = false;
            isWaitingInTraffic = false;
            crossApproachSensorFiltered = false;
            crossApproachSpeedLimit = JunctionCreepSpeed;
            currentRoad = null;
            currentT = 0f;
            isDrivingForwardOnRoad = true;
            plannedRoute.Clear();
            finalDestinationRoad = null;
            nextPlanTime = 0f;
            IsControlledExternally = false;
        }

        private void OnEnable()
        {
            EnsureActiveAgentRegistered();
        }

        private void OnDisable()
        {
            ActiveAgents.Remove(this);
            unchecked { turnaroundPlanningLifetime++; }
            CancelTerminalTurnaroundReservation();
#if UNITY_EDITOR
            editorTurnaround = null;
#endif
            ClearIntersectionState();
            isWaitingForTurnaround = false;
            isWaitingInTraffic = false;
        }

        private void UpdateWheelVisuals()
        {
            if (wheelVisualService != null)
            {
                wheelVisualService.UpdateWheelVisuals(
                    frontLeftCollider,
                    frontLeftWheelVisual,
                    frontRightCollider,
                    frontRightWheelVisual,
                    rearLeftCollider,
                    rearLeftWheelVisual,
                    rearRightCollider,
                    rearRightWheelVisual);
                return;
            }

            UpdateWheelPose(frontLeftCollider, frontLeftWheelVisual);
            UpdateWheelPose(frontRightCollider, frontRightWheelVisual);
            UpdateWheelPose(rearLeftCollider, rearLeftWheelVisual);
            UpdateWheelPose(rearRightCollider, rearRightWheelVisual);
        }

        private void UpdateWheelPose(WheelCollider col, Transform vis)
        {
            if (col == null || vis == null) return;
            col.GetWorldPose(out Vector3 pos, out Quaternion rot);
            vis.position = pos;
            vis.rotation = rot;
        }

        private bool IsBlockingObstacle(Collider collider)
        {
            // NPCs share a spawner hierarchy. A common Transform.root does
            // NOT mean a collider belongs to this vehicle.
            if (collider == null || collider.isTrigger ||
                (rb != null && collider.attachedRigidbody == rb) ||
                collider.transform == transform || collider.transform.IsChildOf(transform))
            {
                return false;
            }

            // Vehicle bodies remain obstacles regardless of an ancestor's
            // name or Road layer. Never filter another vehicle as asphalt.
            Rigidbody otherBody = collider.attachedRigidbody;
            if (otherBody != null &&
                (otherBody.GetComponent<NpcCarAgent>() != null || otherBody.GetComponent<CarController>() != null))
                return true;

            if (collider is TerrainCollider)
            {
                return false;
            }

            int roadLayer = LayerMask.NameToLayer("Road");
            if (roadLayer >= 0 && collider.gameObject.layer == roadLayer)
            {
                return false;
            }

            Transform current = collider.transform;
            while (current != null)
            {
                string objectName = current.name;
                if (!string.IsNullOrEmpty(objectName) &&
                    objectName.IndexOf("road", System.StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return false;
                }

                current = current.parent;
            }

            return true;
        }

        private bool HasRequiredWheelColliders()
        {
            return frontLeftCollider != null &&
                   frontRightCollider != null &&
                   rearLeftCollider != null &&
                   rearRightCollider != null;
        }

        private void ResolveWheelCollidersIfNeeded()
        {
            if (!autoResolveWheelReferences || HasRequiredWheelColliders())
            {
                return;
            }

            WheelCollider[] wheelColliders = GetComponentsInChildren<WheelCollider>();
            if (wheelColliders == null || wheelColliders.Length < 4)
            {
                return;
            }

            List<WheelCollider> sortedColliders = new List<WheelCollider>(wheelColliders);
            sortedColliders.Sort((a, b) =>
            {
                Vector3 localA = transform.InverseTransformPoint(a.transform.position);
                Vector3 localB = transform.InverseTransformPoint(b.transform.position);
                int zCompare = localB.z.CompareTo(localA.z);
                if (zCompare != 0)
                {
                    return zCompare;
                }

                return localA.x.CompareTo(localB.x);
            });

            AssignWheelPair(sortedColliders, 0, ref frontLeftCollider, ref frontRightCollider);
            AssignWheelPair(sortedColliders, sortedColliders.Count - 2, ref rearLeftCollider, ref rearRightCollider);
        }

        private void AssignWheelPair(List<WheelCollider> sortedColliders, int startIndex, ref WheelCollider left, ref WheelCollider right)
        {
            if (startIndex < 0 || startIndex + 1 >= sortedColliders.Count)
            {
                return;
            }

            WheelCollider first = sortedColliders[startIndex];
            WheelCollider second = sortedColliders[startIndex + 1];
            float firstX = transform.InverseTransformPoint(first.transform.position).x;
            float secondX = transform.InverseTransformPoint(second.transform.position).x;

            if (firstX <= secondX)
            {
                if (left == null) left = first;
                if (right == null) right = second;
            }
            else
            {
                if (left == null) left = second;
                if (right == null) right = first;
            }
        }

        private void AddWheelBottomLocalY(WheelCollider wheelCollider, ref float lowestWheelBottomLocalY)
        {
            if (wheelCollider == null)
            {
                return;
            }

            Vector3 wheelCenterWorld = wheelCollider.transform.TransformPoint(wheelCollider.center);
            float wheelCenterLocalY = transform.InverseTransformPoint(wheelCenterWorld).y;
            float wheelBottomLocalY = wheelCenterLocalY - Mathf.Max(0.01f, wheelCollider.radius);
            if (wheelBottomLocalY < lowestWheelBottomLocalY)
            {
                lowestWheelBottomLocalY = wheelBottomLocalY;
            }
        }

        private void ApplyAntiRollBars()
        {
            ApplyAntiRollOnAxle(frontLeftCollider, frontRightCollider, 7500f);
            ApplyAntiRollOnAxle(rearLeftCollider, rearRightCollider, 7500f);
        }

        private void ApplyAntiRollOnAxle(WheelCollider left, WheelCollider right, float stiffness)
        {
            if (left == null || right == null || stiffness <= 0f) return;

            float leftTravel = 1f;
            float rightTravel = 1f;
            bool leftGrounded = false;
            bool rightGrounded = false;
            float leftSuspension = Mathf.Max(0.001f, left.suspensionDistance);
            float rightSuspension = Mathf.Max(0.001f, right.suspensionDistance);

            if (left.GetGroundHit(out WheelHit hit))
            {
                leftGrounded = true;
                leftTravel = (-left.transform.InverseTransformPoint(hit.point).y - left.radius) / leftSuspension;
                leftTravel = Mathf.Clamp01(leftTravel);
            }

            if (right.GetGroundHit(out hit))
            {
                rightGrounded = true;
                rightTravel = (-right.transform.InverseTransformPoint(hit.point).y - right.radius) / rightSuspension;
                rightTravel = Mathf.Clamp01(rightTravel);
            }

            float antiRollForce = (leftTravel - rightTravel) * stiffness;

            if (leftGrounded)
            {
                rb.AddForceAtPosition(left.transform.up * -antiRollForce, left.transform.position, ForceMode.Force);
            }

            if (rightGrounded)
            {
                rb.AddForceAtPosition(right.transform.up * antiRollForce, right.transform.position, ForceMode.Force);
            }
        }

        private void ApplyUprightStability()
        {
            if (rb == null) return;
            Vector3 currentUp = transform.up;
            float tiltAngle = Vector3.Angle(currentUp, Vector3.up);
            if (tiltAngle > 10f)
            {
                Vector3 restoreTorque = Vector3.Cross(currentUp, Vector3.up) * (rb.mass * 32f);
                rb.AddTorque(restoreTorque, ForceMode.Force);
            }
        }

        private void EnsureBodyCollider(float avgWheelY)
        {
            // Check if there is already a non-trigger body collider (BoxCollider or MeshCollider)
            Collider[] colliders = GetComponentsInChildren<Collider>();
            for (int i = 0; i < colliders.Length; i++)
            {
                if (colliders[i] != null && !colliders[i].isTrigger && !(colliders[i] is WheelCollider))
                {
                    return; // Body collider already present
                }
            }

            // If missing (like Ambulance or Lorry), dynamically generate a safe BoxCollider from renderers
            Renderer[] renderers = GetComponentsInChildren<Renderer>();
            if (renderers == null || renderers.Length == 0) return;

            Bounds bounds = new Bounds(transform.position, Vector3.zero);
            bool initialized = false;
            for (int i = 0; i < renderers.Length; i++)
            {
                if (renderers[i] is ParticleSystemRenderer || renderers[i] is TrailRenderer) continue;
                if (!initialized)
                {
                    bounds = renderers[i].bounds;
                    initialized = true;
                }
                else
                {
                    bounds.Encapsulate(renderers[i].bounds);
                }
            }

            if (!initialized) return;

            BoxCollider bodyBox = gameObject.AddComponent<BoxCollider>();
            Vector3 localCenter = transform.InverseTransformPoint(bounds.center);
            Vector3 localSize = transform.InverseTransformVector(bounds.size);
            localSize = new Vector3(Mathf.Abs(localSize.x), Mathf.Abs(localSize.y), Mathf.Abs(localSize.z));

            // Raise the bottom of the body box slightly above wheel contact to prevent dragging on road
            float bottomLimit = avgWheelY - 0.10f;
            float boxBottom = localCenter.y - (localSize.y * 0.5f);
            if (boxBottom < bottomLimit)
            {
                float deficit = bottomLimit - boxBottom;
                localSize.y = Mathf.Max(0.5f, localSize.y - deficit);
                localCenter.y += deficit * 0.5f;
            }

            // Inset X slightly to avoid wheel rubbing
            localSize.x = Mathf.Max(0.5f, localSize.x * 0.90f);

            bodyBox.center = localCenter;
            bodyBox.size = localSize;
            bodyBox.isTrigger = false;
        }

        private void OnDrawGizmos()
        {
            if (currentRoad != null)
            {
                float dist = currentRoad.TToDistance(currentT) + (isDrivingForwardOnRoad ? lookAheadDistance : -lookAheadDistance);
                Vector3 lookPoint = currentRoad.GetLanePosition(currentRoad.DistanceToT(dist), isDrivingForwardOnRoad);
                Gizmos.color = Color.magenta;
                Gizmos.DrawSphere(lookPoint, 0.5f);
                Gizmos.DrawLine(transform.position, lookPoint);
            }
        }
    }
}

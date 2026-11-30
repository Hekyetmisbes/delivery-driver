using UnityEngine;
using UnityEngine.SceneManagement;
using TrafficSystem.Spline;
using System.Collections;

namespace TrafficSystem
{
    /// <summary>
    /// Monitors NPC vehicle state and recovers it if stuck using maneuvers (reverse, steer).
    /// </summary>
    [RequireComponent(typeof(Rigidbody), typeof(NpcCarAgent))]
    public class NpcRecovery : MonoBehaviour
    {
        private enum RecoveryState { Idle, Maneuvering }

        [Header("Stuck Detection")]
        [SerializeField] private float stuckSpeedThreshold = 2f;
        [SerializeField] private float stuckTimeSeconds = 8f;

        [Header("Maneuver Settings")]
        [SerializeField] private float reverseTorque = 600f;
        [SerializeField] private float forwardTorque = 800f;
        [SerializeField] private float maneuverSteerAngle = 30f;
        [SerializeField] private float phaseDuration = 1.5f;
        [SerializeField] private int maxManeuverAttempts = 3;

        [Header("Fallback Recovery")]
        [SerializeField] private float snapHeightOffset = 0.5f;
        [SerializeField] private float recoveryCooldownSeconds = 10f;

        private NpcCarAgent carAgent;
        private Rigidbody rb;
        private RoadNetworkManager networkManager;

        private RecoveryState currentState = RecoveryState.Idle;
        private float stuckTimer;
        private float lastRecoveryTime;
        private int maneuverAttempts;

        // Donut / Circling Detection
        private Vector3 donutAnchorPos;
        private float cumulativeYaw;
        private float lastYawAngle;
        private float donutTimer;

        private void Awake()
        {
            carAgent = GetComponent<NpcCarAgent>();
            rb = GetComponent<Rigidbody>();
        }

        private void Start()
        {
            networkManager = RoadNetworkManager.Instance;
        }

        public void Initialize()
        {
            networkManager = RoadNetworkManager.Instance;
            ResetRecoveryState();
        }

        public void ConfigureForRuntime(bool enableDebug) { }

        private bool RecoveryProtected => carAgent != null &&
            (carAgent.IsWaitingForTurnaround ||
             (carAgent.IsControlledExternally && currentState != RecoveryState.Maneuvering));

        private void ResetDetectionHistory()
        {
            stuckTimer = 0f;
            donutAnchorPos = transform.position;
            lastYawAngle = transform.eulerAngles.y;
            cumulativeYaw = 0f;
            donutTimer = 0f;
        }

        private void ResetRecoveryState()
        {
            // Only release external control when this component owns it.
            if (currentState == RecoveryState.Maneuvering)
            {
                StopAllCoroutines();
                if (carAgent != null)
                {
                    carAgent.SetDriveInputs(0f, 0f, 0f);
                    carAgent.IsControlledExternally = false;
                }
            }
            currentState = RecoveryState.Idle;
            maneuverAttempts = 0;
            lastRecoveryTime = Time.time;
            ResetDetectionHistory();
        }

        private void OnDisable()
        {
            ResetRecoveryState();
        }

        private void Update() => TickRecovery(Time.deltaTime);

        private void TickRecovery(float deltaTime)
        {
            if (carAgent == null || rb == null) return;
            // Terminal hold and the current agent-owned turn both retain
            // IsWaitingForTurnaround until the physical route commit.
            if (RecoveryProtected)
            {
                if (currentState == RecoveryState.Maneuvering) ResetRecoveryState();
                ResetDetectionHistory();
                return;
            }
            if (currentState == RecoveryState.Maneuvering) return;

            if (AccumulateStuckTime(deltaTime))
            {
                stuckTimer = 0f;
                StartCoroutine(PerformRecoveryManeuver());
                return;
            }
            UpdateFlippedDetection();
            UpdateDonutDetection(deltaTime);
            UpdateSubsurfaceDetection();
        }

        private void UpdateDonutDetection(float deltaTime)
        {
            float currentYaw = transform.eulerAngles.y;
            float deltaYaw = Mathf.DeltaAngle(lastYawAngle, currentYaw);
            lastYawAngle = currentYaw;

            // Check if vehicle has moved away from the anchor position
            if (Vector3.Distance(transform.position, donutAnchorPos) > 8f)
            {
                donutAnchorPos = transform.position;
                cumulativeYaw = 0f;
                donutTimer = 0f;
                return;
            }

            // If spinning continuously in one direction
            if (Mathf.Abs(deltaYaw) > 1.2f)
            {
                cumulativeYaw += deltaYaw;
                donutTimer += deltaTime;

                if (Mathf.Abs(cumulativeYaw) >= 330f && donutTimer >= 2.5f)
                {
                    cumulativeYaw = 0f;
                    donutTimer = 0f;
                    TriggerTeleportRecovery("Circling / Donut Detected");
                }
            }
            else
            {
                cumulativeYaw = Mathf.MoveTowards(cumulativeYaw, 0f, 60f * deltaTime);
                donutTimer = Mathf.MoveTowards(donutTimer, 0f, deltaTime);
            }
        }

        private bool AccumulateStuckTime(float deltaTime)
        {
            if (!RecoveryProtected && carAgent.CurrentSpeedKmh < stuckSpeedThreshold &&
                !carAgent.IsWaitingAtIntersection && !carAgent.IsWaitingInTraffic)
            {
                stuckTimer += deltaTime;
                return stuckTimer >= stuckTimeSeconds;
            }
            stuckTimer = 0f;
            return false;
        }

#if UNITY_EDITOR
        // Read-only physical isolation gate; the editor harness manually calls
        // the same recovery policy, not Unity's runtime coroutine scheduler.
        private void RequireLocalRecoveryPilot()
        {
            var physics = gameObject.scene.GetPhysicsScene();
            if (Application.isPlaying || !physics.IsValid() || physics.Equals(Physics.defaultPhysicsScene))
                throw new System.InvalidOperationException("Recovery pilot requires isolated Edit Mode physics.");
        }

        public float EditorPilotStuckTimeout => stuckTimeSeconds;

        public void VerifyEditorPilotRecoveryReset()
        {
            RequireLocalRecoveryPilot();
            Awake();
            if (carAgent == null || rb == null || RecoveryProtected || currentState != RecoveryState.Idle ||
                !(stuckTimeSeconds > 0f && stuckTimeSeconds < 120f) ||
                !(stuckSpeedThreshold > 0f) || carAgent.CurrentSpeedKmh >= stuckSpeedThreshold)
                throw new System.InvalidOperationException("Expected stationary ordinary NPC before recovery policy probe.");
            // Positive control: genuine stationary, unprotected NPC reaches the
            // same production threshold. No coroutine or teleport is started.
            ResetRecoveryState();
            if (AccumulateStuckTime(stuckTimeSeconds * .75f))
                throw new System.InvalidOperationException("Stuck threshold reached early.");
            Initialize();
            if (stuckTimer != 0f || AccumulateStuckTime(stuckTimeSeconds * .75f))
                throw new System.InvalidOperationException("Initialize retained previous stuck history.");
            OnDisable(); // explicit lifecycle method probe, not Play Mode pool proof
            if (stuckTimer != 0f || AccumulateStuckTime(stuckTimeSeconds * .75f) ||
                !AccumulateStuckTime(stuckTimeSeconds * .5f))
                throw new System.InvalidOperationException("Disable reset or ordinary stuck positive control failed.");
            Initialize();
            if (currentState != RecoveryState.Idle || stuckTimer != 0f || maneuverAttempts != 0 ||
                cumulativeYaw != 0f || donutTimer != 0f || carAgent.IsControlledExternally)
                throw new System.InvalidOperationException("Recovery reset left stale state.");
        }

        public void StepEditorProtectedRecovery(float deltaTime)
        {
            RequireLocalRecoveryPilot();
            if (carAgent == null || rb == null || !carAgent.IsWaitingForTurnaround ||
                carAgent.IsControlledExternally || currentState != RecoveryState.Idle ||
                !(deltaTime > 0f && deltaTime <= .025f))
                throw new System.InvalidOperationException("Expected agent-owned terminal hold.");
            TickRecovery(deltaTime);
            if (currentState != RecoveryState.Idle || stuckTimer != 0f || maneuverAttempts != 0 ||
                cumulativeYaw != 0f || donutTimer != 0f || carAgent.IsControlledExternally)
                throw new System.InvalidOperationException("Protected recovery tick altered recovery ownership/history.");
        }
#endif

        private void UpdateFlippedDetection()
        {
            if (Vector3.Dot(transform.up, Vector3.up) < 0.2f)
            {
                TriggerTeleportRecovery("Flipped");
            }
        }

        private void UpdateSubsurfaceDetection()
        {
            if (carAgent == null || carAgent.CurrentRoad == null) return;

            Vector3 roadLanePos = carAgent.CurrentRoad.GetLanePosition(carAgent.CurrentT, carAgent.IsDrivingForwardOnRoad);
            if (transform.position.y < roadLanePos.y - 1.5f || transform.position.y < -15f)
            {
                TriggerTeleportRecovery("Subsurface / Fell Below Road");
            }
        }

        private IEnumerator PerformRecoveryManeuver()
        {
            currentState = RecoveryState.Maneuvering;
            carAgent.IsControlledExternally = true;
            maneuverAttempts++;

            // Phase 1: Reverse and steer right
            yield return DriveStep(-reverseTorque, 0, maneuverSteerAngle, phaseDuration);

            // Phase 2: Forward and steer left
            yield return DriveStep(forwardTorque, 0, -maneuverSteerAngle, phaseDuration);

            // Check if still stuck
            yield return new WaitForSeconds(0.5f);
            
            if (carAgent.CurrentSpeedKmh < stuckSpeedThreshold && maneuverAttempts < maxManeuverAttempts)
            {
                // Try again with opposite steering
                yield return DriveStep(-reverseTorque, 0, -maneuverSteerAngle, phaseDuration);
                yield return DriveStep(forwardTorque, 0, maneuverSteerAngle, phaseDuration);
            }

            if (carAgent.CurrentSpeedKmh < stuckSpeedThreshold && maneuverAttempts >= maxManeuverAttempts)
            {
                TriggerTeleportRecovery("Persistent Stuck");
            }

            carAgent.IsControlledExternally = false;
            currentState = RecoveryState.Idle;
            maneuverAttempts = 0;
        }

        private IEnumerator DriveStep(float motor, float brake, float steer, float duration)
        {
            float elapsed = 0;
            while (elapsed < duration)
            {
                carAgent.SetDriveInputs(motor, brake, steer);
                elapsed += Time.deltaTime;
                yield return null;
            }
            carAgent.SetDriveInputs(0, 2000, 0); // Brief brake
            yield return new WaitForSeconds(0.2f);
        }

        private void TriggerTeleportRecovery(string reason)
        {
            if (RecoveryProtected || Time.time - lastRecoveryTime < recoveryCooldownSeconds) return;
            lastRecoveryTime = Time.time;

            Debug.Log($"[NpcRecovery] Teleporting {name} (Reason: {reason})");

            rb.isKinematic = true;
            if (networkManager != null && networkManager.roads.Count > 0)
            {
                var closestRoadInfo = networkManager.GetClosestRoadPoint(transform.position);
                SplineRoad road = closestRoadInfo.road ?? networkManager.GetRandomRoad();
                float t = closestRoadInfo.road != null ? closestRoadInfo.t : Random.value;
                Vector3 tangent = road != null ? road.GetTangent(t) : transform.forward;
                bool isForward = Vector3.Dot(transform.forward, tangent) >= 0f;
                carAgent.InitializeOnRoad(road, t, isForward, true);
            }
            transform.position += Vector3.up * snapHeightOffset;
            rb.isKinematic = false;
            rb.linearVelocity = transform.forward * 5f;
            rb.angularVelocity = Vector3.zero;
        }

        public void ForceRecovery() => TriggerTeleportRecovery("Manual");
    }
}

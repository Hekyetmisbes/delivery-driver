using System.Collections.Generic;
using UnityEngine;

namespace TrafficSystem.Spline
{
    public class RoadIntersection : MonoBehaviour
    {
        [Tooltip("The roads connected to this intersection.")]
        public List<SplineRoad> connectedRoads = new List<SplineRoad>();

        [Tooltip("City or Highway sector this intersection belongs to (e.g., 'Ankara', 'İstanbul', 'Highways')")]
        public string sectorTag = "Ankara";

        [Tooltip("Is this a 3-way or 4-way intersection?")]
        public bool isStopSignControlled = true;

        // Runtime data for traffic yield logic
        private readonly HashSet<NpcCarAgent> vehiclesInIntersection = new HashSet<NpcCarAgent>();
        private readonly Queue<NpcCarAgent> waitingVehicles = new Queue<NpcCarAgent>();
        // Mode tags for the existing owner set and FIFO, not a
        // second reservation arbiter.
        private NpcCarAgent terminalOwner;
        private NpcCarAgent previewBypassedHead;
        private int previewBypassGrants;
        internal int DistrictPreviewOwnerCount => vehiclesInIntersection.Count;
        internal int DistrictPreviewBypassGrants => previewBypassGrants;
        internal bool HasActiveOrQueuedTraffic =>
            vehiclesInIntersection.Count > 0 ||
            waitingVehicles.Count > 0 ||
            terminalOwner != null ||
            terminalWaiters.Count > 0;
        private readonly HashSet<NpcCarAgent> terminalWaiters = new HashSet<NpcCarAgent>();

        private void Awake()
        {
            if (connectedRoads == null)
            {
                connectedRoads = new List<SplineRoad>();
            }
        }

        private void OnValidate()
        {
            if (connectedRoads == null)
            {
                connectedRoads = new List<SplineRoad>();
            }
        }

        public void RegisterConnectedRoad(SplineRoad road)
        {
            if (road == null) return;

            if (connectedRoads == null)
            {
                connectedRoads = new List<SplineRoad>();
            }

            if (!connectedRoads.Contains(road))
            {
                connectedRoads.Add(road);
            }
        }

        public void UnregisterConnectedRoad(SplineRoad road)
        {
            if (road == null || connectedRoads == null) return;

            if (connectedRoads.Contains(road))
            {
                connectedRoads.Remove(road);
            }
        }

        internal bool HasEntry(NpcCarAgent vehicle) => vehicle != null && vehiclesInIntersection.Contains(vehicle);
        internal bool HasQueuedEntry(NpcCarAgent vehicle) => vehicle != null && waitingVehicles.Contains(vehicle);

#if UNITY_EDITOR
        // Read-only evidence for the isolated NPC pilot; no reservation mutation.
        public bool HasEditorPilotEntry(NpcCarAgent vehicle) => HasEntry(vehicle);
#endif

        public bool RequestEntry(NpcCarAgent vehicle)
        {
            if (vehicle == null) return true;
            return RequestEntry(vehicle, false);
        }

        internal bool RequestDistrictPreviewEntry(NpcCarAgent vehicle, SplineRoad outgoing)
        {
            if (vehicle == null || !vehicle.isActiveAndEnabled || !isActiveAndEnabled ||
                vehicle.gameObject.scene != gameObject.scene) return false;
            return RequestEntry(vehicle, false, true, outgoing);
        }

        internal bool HasTerminalEntry(NpcCarAgent vehicle) =>
            vehicle != null && terminalOwner == vehicle && HasEntry(vehicle);

        internal bool HasQueuedTerminalEntry(NpcCarAgent vehicle) =>
            vehicle != null && terminalWaiters.Contains(vehicle) && HasQueuedEntry(vehicle);

        internal bool RequestTerminalEntry(NpcCarAgent vehicle)
        {
            if (vehicle == null || !vehicle.isActiveAndEnabled || !isActiveAndEnabled ||
                vehicle.gameObject.scene != gameObject.scene ||
                !(Vector3.Distance(transform.position, vehicle.transform.position) < 35f))
                return false;
            return RequestEntry(vehicle, true);
        }

        private bool RequestEntry(NpcCarAgent vehicle, bool terminal, bool districtPreview = false, SplineRoad outgoing = null)
        {

            // 1. Purge stale/destroyed/inactive vehicles
            CleanStaleVehicles();

            // Do not grant a second vehicle entry merely because time
            // elapsed. A live nearby owner may still occupy the junction.
            // Stale/inactive/distant owners are removed above; explicit
            // exit, reinitialization and disable release live ownership.

            // 3. If this vehicle is already inside/approved, allow it to continue
            if (vehiclesInIntersection.Contains(vehicle))
            {
                return (terminalOwner == vehicle) == terminal;
            }

            // Retrying in a different mode must not convert an existing
            // request or change its FIFO position.
            if (waitingVehicles.Contains(vehicle) && terminalWaiters.Contains(vehicle) != terminal)
                return false;

            // Preview-only: up to three compatible directed movement owners
            // (e.g. a safe same-direction leader/follower pair plus a disjoint
            // opposing movement). Legacy and terminal maneuvers stay exclusive;
            // FIFO and anti-starvation are strictly retained.
            bool mayShare = districtPreview && !terminal && terminalOwner == null &&
                vehiclesInIntersection.Count >= 1 && vehiclesInIntersection.Count < 3;
            if (waitingVehicles.Count == 0 || waitingVehicles.Peek() != previewBypassedHead)
                previewBypassedHead = null;
            bool bypass = mayShare && CanBypassPreviewHead(vehicle);
            if (vehiclesInIntersection.Count == 0 || mayShare)
            {
                if (waitingVehicles.Count == 0 || waitingVehicles.Peek() == vehicle || bypass)
                {
                    // Only check when a new grant could actually be issued.
                    // An unavailable exit must not monopolize the empty node's
                    // FIFO; a blocked approach can retry on the next tick.
                    if (districtPreview && !vehicle.CanEnterDistrictPreviewExit(this, outgoing, vehiclesInIntersection))
                    {
                        // A conflict with an active owner keeps FIFO position;
                        // at an empty node preserve the existing blocked-exit policy.
                        if (!mayShare) RemoveFromQueue(vehicle);
                        else if (!waitingVehicles.Contains(vehicle)) waitingVehicles.Enqueue(vehicle);
                        return false;
                    }
                    if (waitingVehicles.Count > 0 && waitingVehicles.Peek() == vehicle)
                    {
                        waitingVehicles.Dequeue();
                    }
                    if (bypass)
                    {
                        previewBypassedHead = waitingVehicles.Peek();
                        previewBypassGrants++;
                        RemoveFromQueue(vehicle);
                    }
                    terminalWaiters.Remove(vehicle);
                    vehiclesInIntersection.Add(vehicle);
                    if (terminal) terminalOwner = vehicle;
                    return true;
                }
            }

            // 5. Must wait
            if (!waitingVehicles.Contains(vehicle))
            {
                waitingVehicles.Enqueue(vehicle);
                if (terminal) terminalWaiters.Add(vehicle);
            }

            return false;
        }

        // At most one bypass per waiting head, only on a distinct directed
        // approach. Never overtake another queued car on the same lane or
        // bypass a legacy/terminal request. The owner conflict proof remains
        // mandatory; once empty, the head has exclusive first opportunity.
        private bool CanBypassPreviewHead(NpcCarAgent vehicle)
        {
            if (waitingVehicles.Count == 0 || previewBypassedHead != null ||
                waitingVehicles.Peek() == vehicle) return false;
            foreach (var prior in waitingVehicles)
            {
                if (prior == vehicle) break;
                if (prior == null || !prior.IsDistrictPreviewGuarded ||
                    terminalWaiters.Contains(prior) || vehicle.SharesDistrictPreviewApproach(prior)) return false;
            }
            return true;
        }

        public void ExitIntersection(NpcCarAgent vehicle)
        {
            if (vehicle == null) return;

            // Ordinary junction cleanup must not cancel terminal ownership.
            if (HasTerminalEntry(vehicle) || HasQueuedTerminalEntry(vehicle)) return;
            vehiclesInIntersection.Remove(vehicle);
            RemoveFromQueue(vehicle);
        }

        internal void CancelTerminalEntry(NpcCarAgent vehicle)
        {
            if (vehicle == null) return;
            if (HasTerminalEntry(vehicle))
            {
                vehiclesInIntersection.Remove(vehicle);
                terminalOwner = null;
            }
            if (terminalWaiters.Remove(vehicle)) RemoveFromQueue(vehicle);
        }

        private void CleanStaleVehicles()
        {
            // Terminal owners require explicit cancellation/lifecycle cleanup.
            // Distance is not evidence of maneuver clearance.
            vehiclesInIntersection.RemoveWhere(v => v == null || !v.gameObject.activeInHierarchy ||
                (v != terminalOwner && !v.ProtectsDistrictPreviewJunction(this) &&
                    Vector3.Distance(transform.position, v.transform.position) > 25f));
            if (terminalOwner == null || !vehiclesInIntersection.Contains(terminalOwner))
                terminalOwner = null;

            if (waitingVehicles.Count > 0)
            {
                // Rotate the original FIFO exactly once. Preserve order
                // without allocating a temporary queue on every request.
                int count = waitingVehicles.Count;
                for (int i = 0; i < count; i++)
                {
                    var v = waitingVehicles.Dequeue();
                    if (v != null && v.gameObject.activeInHierarchy &&
                        (!terminalWaiters.Contains(v) || v.isActiveAndEnabled) &&
                        Vector3.Distance(transform.position, v.transform.position) < 35f)
                        waitingVehicles.Enqueue(v);
                    else terminalWaiters.Remove(v);
                }
            }
        }

        private void RemoveFromQueue(NpcCarAgent vehicle)
        {
            if (!waitingVehicles.Contains(vehicle)) return;

            int count = waitingVehicles.Count;
            for (int i = 0; i < count; i++)
            {
                var v = waitingVehicles.Dequeue();
                if (v != vehicle) waitingVehicles.Enqueue(v);
            }
        }

        private void OnDrawGizmos()
        {
            if (connectedRoads == null) return;
            connectedRoads.RemoveAll(r => r == null);
            if (connectedRoads.Count < 2) return;

            Gizmos.color = new Color(1f, 0.5f, 0f, 0.4f);
            Gizmos.DrawSphere(transform.position, 1.2f);
        }
    }
}

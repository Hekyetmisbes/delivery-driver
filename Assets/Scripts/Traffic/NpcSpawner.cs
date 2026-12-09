using System.Collections.Generic;
using UnityEngine;
using DeliveryDriver.Company;
using DeliveryDriver.Optimization;
using DeliveryDriver.Vehicle;
using TrafficSystem.Spline;

namespace TrafficSystem
{
    /// <summary>
    /// Spawns NPC vehicles on the road network with proper spacing
    /// Supports object pooling for performance
    /// </summary>
    public class NpcSpawner : MonoBehaviour
    {
        [Header("References")]
        private RoadNetworkManager networkManager;

        [Header("Spawn Settings")]
        [Tooltip("NPC vehicle prefabs to spawn (should have NpcCarAgent + NpcRecovery)")]
        [SerializeField] private GameObject[] npcVehiclePrefabs;
        [Tooltip("Number of NPCs to spawn")]
        [SerializeField] private int spawnCount = 30;
        [Tooltip("Minimum distance between spawned vehicles (meters)")]
        [SerializeField] private float minimumSpawnSpacing = 20f;
        [Tooltip("Check radius for existing vehicles/obstacles at spawn point (meters)")]
        [SerializeField] private float spawnCheckRadius = 8f;
        [Tooltip("Small radius used to reject static obstacles directly overlapping the spawn pose")]
        [SerializeField] private float staticSpawnObstacleRadius = 2.4f;
        [Tooltip("Layer mask for checking obstacles at spawn point")]
        [SerializeField] private LayerMask spawnObstacleCheckMask = ~0;
        [Tooltip("Spawn vehicles on Start()")]
        [SerializeField] private bool spawnOnStart = true;
        [Tooltip("Initial delay before starting spawn")]
        [SerializeField] private float initialSpawnDelay = 0.5f;
        [Tooltip("Delay between each NPC spawn (seconds)")]
        [SerializeField] private float spawnDelay = 0.8f;
        [Tooltip("Extra clearance multiplier around each spawned vehicle")]
        [SerializeField] private float spawnClearanceMultiplier = 1.15f;
        [Tooltip("Raycast mask for grounding spawn position")]
        [SerializeField] private LayerMask spawnGroundMask = ~0;
        [Tooltip("Raycast height above waypoint for grounding")]
        [SerializeField] private float spawnRaycastHeight = 5f;
        [Tooltip("Raycast distance downward for grounding")]
        [SerializeField] private float spawnRaycastDistance = 10f;
        [Tooltip("Reject spawn points that are currently visible in the player's camera")]
        [SerializeField] private bool avoidSpawningInCameraView = true;
        [Tooltip("Viewport padding used when rejecting visible spawn points")]
        [SerializeField, Range(0f, 0.35f)] private float cameraSpawnViewportMargin = 0.08f;
        [Tooltip("Only reject visible spawn points within this camera distance")]
        [SerializeField] private float cameraVisibleSpawnRejectDistance = 160f;

        [Header("Pooling")]
        [Tooltip("Enable object pooling (disable/enable instead of destroy/instantiate)")]
        [SerializeField] private bool enablePooling = true;
        [Tooltip("Warm the NPC pool gradually after scene start. Disabled by default to avoid startup freezes.")]
        [SerializeField] private bool warmPoolOnStart = false;
        [Tooltip("Delay before optional gradual pool warmup starts")]
        [SerializeField] private float poolWarmupDelay = 1.5f;
        [Tooltip("How many NPC prefabs may be instantiated per warmup frame")]
        [SerializeField] private int poolWarmupPerFrame = 1;
        [Tooltip("Pre-pool extra vehicles")]
        [SerializeField] private int poolExtraCount = 5;

        public enum TrafficDensityProfile
        {
            MobileBalanced60Fps, // 16-18 vehicles, 45m-120m ring, 150m despawn (Optimized for Mobile 60 FPS)
            MobileDense,         // 22 vehicles, 40m-130m ring, 160m despawn
            PcStandard,          // 32 vehicles, 45m-160m ring, 200m despawn
            PcUltraDense         // 48 vehicles, 40m-200m ring, 240m despawn
        }

        [Header("Dynamic Traffic Ring & Profiles")]
        [Tooltip("Active profile tuning vehicle count, spawn ring, and despawn range")]
        [SerializeField] private TrafficDensityProfile densityProfile = TrafficDensityProfile.MobileBalanced60Fps;
        [Tooltip("Keep traffic centered around the player instead of filling the whole map at once")]
        [SerializeField] private bool keepTrafficAroundPlayer = true;
        [Tooltip("Desired active NPC count around the player")]
        [SerializeField] private int targetActiveNpcCount = 18;
        [Tooltip("Do not spawn traffic too close to the player")]
        [SerializeField] private float playerSpawnMinDistance = 45f;
        [Tooltip("Maximum distance from the player where new traffic can spawn")]
        [SerializeField] private float playerSpawnMaxDistance = 120f;
        [Tooltip("NPCs farther than this are recycled back into the pool")]
        [SerializeField] private float playerDespawnDistance = 160f;
        [Tooltip("How often to try filling missing nearby traffic")]
        [SerializeField] private float dynamicSpawnInterval = 0.35f;
        [Tooltip("How often to recycle distant traffic")]
        [SerializeField] private float dynamicDespawnInterval = 1.0f;
        [Tooltip("Max spawn attempts made in one maintenance tick")]
        [SerializeField] private int maxSpawnAttemptsPerTick = 8;
        [Tooltip("Max successful spawns performed in one maintenance tick")]
        [SerializeField] private int maxSpawnsPerTick = 2;
        [Tooltip("Resolve the player transform automatically when missing")]
        [SerializeField] private bool autoFindPlayer = true;
        [SerializeField] private Transform playerTransform;

        [Header("Debug")]
        [SerializeField] private bool showDebugInfo = false;

        public TrafficDensityProfile CurrentProfile => densityProfile;

        public void ApplyDensityProfile(TrafficDensityProfile profile)
        {
            densityProfile = profile;
            switch (profile)
            {
                case TrafficDensityProfile.MobileBalanced60Fps:
                    targetActiveNpcCount = 18;
                    playerSpawnMinDistance = 45f;
                    playerSpawnMaxDistance = 120f;
                    playerDespawnDistance = 160f;
                    minimumSpawnSpacing = 20f;
                    break;
                case TrafficDensityProfile.MobileDense:
                    targetActiveNpcCount = 22;
                    playerSpawnMinDistance = 40f;
                    playerSpawnMaxDistance = 130f;
                    playerDespawnDistance = 170f;
                    minimumSpawnSpacing = 18f;
                    break;
                case TrafficDensityProfile.PcStandard:
                    targetActiveNpcCount = 32;
                    playerSpawnMinDistance = 45f;
                    playerSpawnMaxDistance = 160f;
                    playerDespawnDistance = 210f;
                    minimumSpawnSpacing = 16f;
                    break;
                case TrafficDensityProfile.PcUltraDense:
                    targetActiveNpcCount = 48;
                    playerSpawnMinDistance = 40f;
                    playerSpawnMaxDistance = 200f;
                    playerDespawnDistance = 250f;
                    minimumSpawnSpacing = 14f;
                    break;
            }
        }

        // Runtime data
        private List<GameObject> activeNpcs = new List<GameObject>();
        private List<GameObject> pooledNpcs = new List<GameObject>();
        private HashSet<GameObject> pooledNpcSet = new HashSet<GameObject>();
        private Transform npcContainer;
        private Coroutine spawnCoroutine;
        private Coroutine poolWarmupCoroutine;

        public bool HasPendingOrActiveSpawn => spawnCoroutine != null || activeNpcs.Count > 0;
        public int ActiveNpcCount => activeNpcs.Count;
        public int PooledNpcCount => pooledNpcs.Count;
        // The existing pool's active list is the bounded preview safety
        // query source. No second traffic registry or update loop.
        internal IReadOnlyList<GameObject> DistrictPreviewActiveNpcs => activeNpcs;

        private float nextDynamicSpawnTime;
        private float nextDynamicDespawnTime;
        private float nextPlayerResolveTime;

        // Cached allocations to avoid GC pressure
        private const float HiddenPoolDepth = -1000f;
        private static readonly Collider[] spawnOverlapBuffer = new Collider[32];
        private static readonly RaycastHit[] spawnGroundHitBuffer = new RaycastHit[16];
        private WaitForSeconds cachedSpawnDelay;

        // Opt-in bounded district preview; production defaults are unchanged.
        private bool districtPreview;
        private readonly HashSet<SplineRoad> districtThroughRoads = new HashSet<SplineRoad>();
        private readonly List<SplineRoad> districtSpawnRoads = new List<SplineRoad>();
        // Static audited roads only. This index caches geometry, not safety.
        private const float DistrictCellSize = 64f;
        private struct DistrictStation
        {
            public SplineRoad Road;
            public float T;
            public bool Forward;
            public Vector3 Position;
        }
        private readonly Dictionary<Vector2Int, List<DistrictStation>> districtCells =
            new Dictionary<Vector2Int, List<DistrictStation>>();
        private readonly List<DistrictStation> localStations = new List<DistrictStation>();
        private int stationCount, lastLocalCount, refillTicks, emptyRingTicks;
        private int previewAttempts, fallbackAttempts, poseRejects, rangeRejects, visibleRejects;
        private int spacingRejects, groundRejects, clearanceRejects, poolRejects, previewSpawned, farRecycled, missingRemoved;

        public int DistrictPreviewThroughRoadCount => districtThroughRoads.Count;
        public int DistrictPreviewSpawnedCount => previewSpawned;
        public int DistrictPreviewDespawnedCount => farRecycled + missingRemoved;
        public int DistrictPreviewSpawnRoadCount => districtSpawnRoads.Count;
        public int DistrictPreviewMaintenanceSamples { get; private set; }
        public double DistrictPreviewMaintenanceMaxMs { get; private set; }
        public double DistrictPreviewMaintenanceTotalMs { get; private set; }

        // Fill a caller-owned list for the existing preview telemetry only.
        public void CopyDistrictPreviewActiveAgents(List<NpcCarAgent> results)
        {
            results.Clear();
            for (int i = 0; i < activeNpcs.Count; i++)
            {
                GameObject go = activeNpcs[i];
                if (go == null || !go.activeInHierarchy) continue;
                NpcCarAgent agent = go.GetComponent<NpcCarAgent>();
                if (agent != null && agent.isActiveAndEnabled) results.Add(agent);
            }
        }

        internal bool IsDistrictPreviewThroughRoad(SplineRoad road) =>
            road != null && road.IsUsable && road.gameObject.activeInHierarchy && districtThroughRoads.Contains(road);

        // Until native runtime turnaround is available, peel the boundary
        // branches from the audited graph. Every retained endpoint has a
        // distinct retained continuation. This does not modify the graph.
        private void BuildDistrictPreviewThroughRoads()
        {
            districtThroughRoads.Clear();
            districtSpawnRoads.Clear();
            foreach (SplineRoad road in networkManager.roads)
            {
                if (road == null || !road.IsUsable || !road.gameObject.activeInHierarchy ||
                    road.startIntersection == null || road.endIntersection == null ||
                    road.startIntersection == road.endIntersection ||
                    !road.startIntersection.isActiveAndEnabled || !road.endIntersection.isActiveAndEnabled ||
                    road.startIntersection.connectedRoads == null || road.endIntersection.connectedRoads == null ||
                    !road.startIntersection.connectedRoads.Contains(road) ||
                    !road.endIntersection.connectedRoads.Contains(road)) continue;
                districtThroughRoads.Add(road);
            }

            var degrees = new Dictionary<RoadIntersection, int>();
            var removed = new List<SplineRoad>();
            do
            {
                degrees.Clear();
                foreach (SplineRoad road in districtThroughRoads)
                {
                    degrees.TryGetValue(road.startIntersection, out int startDegree);
                    degrees[road.startIntersection] = startDegree + 1;
                    degrees.TryGetValue(road.endIntersection, out int endDegree);
                    degrees[road.endIntersection] = endDegree + 1;
                }
                removed.Clear();
                foreach (SplineRoad road in districtThroughRoads)
                    if (degrees[road.startIntersection] < 2 || degrees[road.endIntersection] < 2)
                        removed.Add(road);
                foreach (SplineRoad road in removed) districtThroughRoads.Remove(road);
            } while (removed.Count > 0);

            // Spawn needs the existing 12m margin at both ends, whereas
            // shorter links can still be part of a continuous route.
            foreach (SplineRoad road in networkManager.roads)
                if (IsDistrictPreviewThroughRoad(road) && road.GetTotalLength() > 24f &&
                    !districtSpawnRoads.Contains(road)) districtSpawnRoads.Add(road);
            if (districtSpawnRoads.Count == 0)
                throw new System.InvalidOperationException("No audited through-route with room for preview NPC spawn.");
        }

        private static Vector2Int DistrictCell(Vector3 p) =>
            new Vector2Int(Mathf.FloorToInt(p.x / DistrictCellSize), Mathf.FloorToInt(p.z / DistrictCellSize));

        private void BuildDistrictSpawnIndex()
        {
            districtCells.Clear();
            localStations.Clear();
            stationCount = 0;
            foreach (SplineRoad road in districtSpawnRoads)
            {
                float length = road.GetTotalLength();
                if (!float.IsFinite(length) || length <= 24f) continue;
                int count = Mathf.Max(1, Mathf.CeilToInt((length - 24f) / 8f));
                for (int i = 0; i < count; i++)
                {
                    float t = road.DistanceToT(12f + (length - 24f) * (i + .5f) / count);
                    for (int direction = 0; direction < 2; direction++)
                    {
                        bool forward = direction == 0;
                        if (!TryGetSpawnPoseOnRoad(road, t, forward, out Vector3 p, out _)) continue;
                        Vector2Int cell = DistrictCell(p);
                        if (!districtCells.TryGetValue(cell, out var bucket))
                        {
                            bucket = new List<DistrictStation>();
                            districtCells.Add(cell, bucket);
                        }
                        bucket.Add(new DistrictStation { Road = road, T = t, Forward = forward, Position = p });
                        stationCount++;
                    }
                }
            }
        }

        private void CollectLocalStations(Vector3 playerPosition)
        {
            localStations.Clear();
            float r = playerSpawnMaxDistance;
            Vector3 extent = new Vector3(r, 0f, r);
            Vector2Int min = DistrictCell(playerPosition - extent), max = DistrictCell(playerPosition + extent);
            float minSq = playerSpawnMinDistance * playerSpawnMinDistance, maxSq = r * r;
            for (int x = min.x; x <= max.x; x++)
            for (int z = min.y; z <= max.y; z++)
            {
                if (!districtCells.TryGetValue(new Vector2Int(x, z), out var bucket)) continue;
                foreach (var station in bucket)
                {
                    float sq = (station.Position - playerPosition).sqrMagnitude;
                    if (sq >= minSq && sq <= maxSq) localStations.Add(station);
                }
            }
            lastLocalCount = localStations.Count;
            refillTicks++;
            if (lastLocalCount == 0) emptyRingTicks++;
        }

        private bool TryTakeLocalStation(out DistrictStation station)
        {
            station = default;
            int count = localStations.Count;
            if (count == 0) return false;
            int index = Random.Range(0, count);
            station = localStations[index];
            localStations[index] = localStations[count - 1];
            localStations.RemoveAt(count - 1);
            return true;
        }

        public string DistrictPreviewSpawnSummary()
        {
            double avg = DistrictPreviewMaintenanceSamples > 0 ?
                DistrictPreviewMaintenanceTotalMs / DistrictPreviewMaintenanceSamples : 0d;
            return "spawn stations/cells " + stationCount + "/" + districtCells.Count +
                ", last refill ring stations " + lastLocalCount + ", refill/empty ticks " + refillTicks + "/" + emptyRingTicks +
                ", attempts/global fallback " + previewAttempts + "/" + fallbackAttempts +
                ", rejects pose/range/visible/spacing/ground/clearance/pool " +
                poseRejects + "/" + rangeRejects + "/" + visibleRejects + "/" + spacingRejects + "/" +
                groundRejects + "/" + clearanceRejects + "/" + poolRejects +
                ", spawned/far recycled/missing removed " + previewSpawned + "/" + farRecycled + "/" + missingRemoved +
                ", pool " + PooledNpcCount + ", maintenance samples avg/max " + DistrictPreviewMaintenanceSamples +
                " " + avg.ToString("F3") + "/" + DistrictPreviewMaintenanceMaxMs.ToString("F3") + "ms";
        }

        internal NpcTurnaroundSurfaceSource DistrictPreviewSurfaces { get; private set; }

        internal void CaptureDistrictPreviewSurfaces(Transform visuals)
        {
            DistrictPreviewSurfaces = NpcTurnaroundSurfaceSource.Capture(visuals);
        }

        public void ConfigureDistrictPreview(GameObject prefab, Transform player, int count)
        {
            if (!Application.isPlaying || npcContainer != null || prefab == null || player == null ||
                count < 1 || count > 24 || prefab.GetComponent<NpcCarAgent>() == null)
                throw new System.InvalidOperationException("Configure the bounded district preview before Start.");
            networkManager = RoadNetworkManager.Instance;
            if (networkManager == null || networkManager.roads == null || networkManager.roads.Count == 0)
                throw new System.InvalidOperationException("District preview needs the audited runtime road network.");
            BuildDistrictPreviewThroughRoads();
            BuildDistrictSpawnIndex();
            districtPreview = true;
            npcVehiclePrefabs = new[] { prefab };
            playerTransform = player;
            autoFindPlayer = false;
            keepTrafficAroundPlayer = true;
            spawnOnStart = true;
            targetActiveNpcCount = count;
            minimumSpawnSpacing = 18f;
            playerSpawnMinDistance = 30f;
            playerSpawnMaxDistance = 150f;
            playerDespawnDistance = 190f;
            maxSpawnsPerTick = 1;
            // Spread expensive asphalt/clearance probes across frames;
            // approximately the previous attempt throughput, smaller bursts.
            maxSpawnAttemptsPerTick = 2;
            dynamicSpawnInterval = .1f;
            initialSpawnDelay = 1f;
            enablePooling = true;
            warmPoolOnStart = false;
            // Preserve normal visibility rejection and existing native spawning.
        }

        private bool TryDistrictPreviewGround(SplineRoad road, float t, Vector3 position, Vector3 forward, out Vector3 ground)
        {
            ground = position;
            float station = road.TToDistance(t);
            if (station < 12f || road.GetTotalLength() - station < 12f) return false;
            Vector3 h = Vector3.ProjectOnPlane(forward, Vector3.up).normalized;
            if (h.sqrMagnitude < .99f) return false;
            var right = Vector3.Cross(Vector3.up, h);
            int mask = LayerMask.GetMask("Road");
            if (mask == 0) return false;
            float lo = float.PositiveInfinity, hi = float.NegativeInfinity;
            // Conservative Minivan spawn envelope, not a driving clearance proof.
            for (int x = -1; x <= 1; x++)
            for (int z = -2; z <= 2; z++)
            {
                Vector3 point = position + right * (x * 1.15f) + h * (z * 1.1f);
                int n = Physics.RaycastNonAlloc(point + Vector3.up * 5f, Vector3.down,
                    spawnGroundHitBuffer, 10f, mask, QueryTriggerInteraction.Ignore);
                if (n == spawnGroundHitBuffer.Length) return false;
                float y = float.NegativeInfinity;
                for (int i = 0; i < n; i++)
                {
                    var hit = spawnGroundHitBuffer[i];
                    if (hit.collider is MeshCollider && hit.collider.name == "Asphalt" &&
                        hit.collider.gameObject.scene == gameObject.scene)
                        y = Mathf.Max(y, hit.point.y);
                }
                if (!float.IsFinite(y) || Mathf.Abs(y - point.y) > .15f) return false;
                lo = Mathf.Min(lo, y); hi = Mathf.Max(hi, y);
                if (x == 0 && z == 0) ground.y = y;
            }
            return hi - lo <= .10f;
        }

        private void Start()
        {
            networkManager = RoadNetworkManager.Instance;

            // Create container for organization
            npcContainer = new GameObject("NPC Vehicles").transform;
            npcContainer.SetParent(transform);

            EnsureTrafficCommunicationSystem();

            if (enablePooling && warmPoolOnStart)
            {
                poolWarmupCoroutine = StartCoroutine(WarmPoolGradually(GetDesiredPoolSize()));
            }

            if (spawnOnStart)
            {
                if (keepTrafficAroundPlayer)
                {
                    float startDelay = Mathf.Max(0f, initialSpawnDelay);
                    nextDynamicSpawnTime = Time.time + startDelay;
                    nextDynamicDespawnTime = Time.time + startDelay;
                }
                else
                {
                    SpawnNpcsDeferred(0f);
                }
            }
        }

        private void Update()
        {
            if (!TryResolveReadyNetwork()) return;

            if (!spawnOnStart || !keepTrafficAroundPlayer) return;

            if (!TryResolvePlayerTransform(out Transform player)) return;

            if (Time.time >= nextDynamicDespawnTime)
            {
                nextDynamicDespawnTime = Time.time + Mathf.Max(0.25f, dynamicDespawnInterval);
                RecycleFarTraffic(player.position);
            }

            if (Time.time >= nextDynamicSpawnTime)
            {
                nextDynamicSpawnTime = Time.time + Mathf.Max(0.1f, dynamicSpawnInterval);
                if (districtPreview)
                {
                    long started = System.Diagnostics.Stopwatch.GetTimestamp();
                    try { MaintainTrafficRing(player.position); }
                    finally
                    {
                        double ms = (System.Diagnostics.Stopwatch.GetTimestamp() - started) *
                            (1000d / System.Diagnostics.Stopwatch.Frequency);
                        DistrictPreviewMaintenanceSamples++;
                        DistrictPreviewMaintenanceTotalMs += ms;
                        DistrictPreviewMaintenanceMaxMs = System.Math.Max(DistrictPreviewMaintenanceMaxMs, ms);
                    }
                }
                else MaintainTrafficRing(player.position);
            }
        }

        private void EnsureTrafficCommunicationSystem()
        {
            if (TrafficCommunicationSystem.Instance == null)
            {
                GameObject commsObj = new GameObject("TrafficCommunicationSystem");
                commsObj.AddComponent<TrafficCommunicationSystem>();
            }

            if (WeatherManager.Instance == null)
            {
                GameObject weatherObj = new GameObject("WeatherManager");
                weatherObj.AddComponent<WeatherManager>();
            }
        }

        private int GetDesiredPoolSize()
        {
            return keepTrafficAroundPlayer ? targetActiveNpcCount + poolExtraCount : spawnCount + poolExtraCount;
        }

        private bool TryResolvePlayerTransform(out Transform player)
        {
            if (playerTransform != null)
            {
                player = playerTransform;
                return true;
            }

            if (!autoFindPlayer || Time.time < nextPlayerResolveTime)
            {
                player = null;
                return false;
            }

            nextPlayerResolveTime = Time.time + 1.0f;

            var car = FindFirstObjectByType<CarController>();
            if (car != null)
            {
                playerTransform = car.transform;
                player = playerTransform;
                return true;
            }

            var taggedPlayer = GameObject.FindGameObjectWithTag("Player");
            if (taggedPlayer != null)
            {
                playerTransform = taggedPlayer.transform;
                player = playerTransform;
                return true;
            }

            player = null;
            return false;
        }

        private void RecycleFarTraffic(Vector3 playerPosition)
        {
            if (activeNpcs.Count == 0) return;

            float despawnDistSqr = playerDespawnDistance * playerDespawnDistance;

            for (int i = activeNpcs.Count - 1; i >= 0; i--)
            {
                GameObject npc = activeNpcs[i];
                if (npc == null)
                {
                    activeNpcs.RemoveAt(i);
                    if (districtPreview) missingRemoved++;
                    continue;
                }

                float distSqr = (npc.transform.position - playerPosition).sqrMagnitude;
                if (distSqr > despawnDistSqr)
                {
                    activeNpcs.RemoveAt(i);
                    if (districtPreview) farRecycled++;
                    ReturnNpcToPool(npc);
                }
            }
        }

        private void MaintainTrafficRing(Vector3 playerPosition)
        {
            if (npcVehiclePrefabs == null || npcVehiclePrefabs.Length == 0) return;

            int currentActive = activeNpcs.Count;
            if (currentActive >= targetActiveNpcCount) return;

            int neededSpawns = targetActiveNpcCount - currentActive;
            int spawnsThisTick = 0;
            int attempts = 0;
            long budgetStart = districtPreview ? System.Diagnostics.Stopwatch.GetTimestamp() : 0L;
            if (districtPreview) CollectLocalStations(playerPosition);

            while (spawnsThisTick < neededSpawns && spawnsThisTick < maxSpawnsPerTick && attempts < maxSpawnAttemptsPerTick)
            {
                // Do not start another expensive candidate after a 2ms
                // maintenance slice. A single native call is not preemptible.
                if (districtPreview && attempts > 0 &&
                    (System.Diagnostics.Stopwatch.GetTimestamp() - budgetStart) * 1000d /
                    System.Diagnostics.Stopwatch.Frequency >= 2d) break;
                attempts++;

                SplineRoad road;
                float t;
                bool isForward;
                if (districtPreview) previewAttempts++;
                // Periodic continuous sampling avoids excluding poses between indexed stations.
                if (districtPreview && !(refillTicks % 10 == 0 && attempts == 1) &&
                    TryTakeLocalStation(out var station))
                {
                    road = station.Road;
                    t = station.T;
                    isForward = station.Forward;
                }
                else
                {
                    if (districtPreview) fallbackAttempts++;
                    road = GetRoadForSpawn();
                    if (road == null)
                    {
                        if (districtPreview) poseRejects++;
                        continue;
                    }
                    t = Random.value;
                    isForward = Random.value > 0.5f;
                }

                if ((districtPreview && !IsDistrictPreviewThroughRoad(road)) ||
                    !TryGetSpawnPoseOnRoad(road, t, isForward, out Vector3 spawnPos, out Vector3 forward))
                {
                    if (districtPreview) poseRejects++;
                    continue;
                }

                float distToPlayerSqr = (spawnPos - playerPosition).sqrMagnitude;
                float minSq = playerSpawnMinDistance * playerSpawnMinDistance;
                float maxSq = playerSpawnMaxDistance * playerSpawnMaxDistance;

                if (distToPlayerSqr < minSq || distToPlayerSqr > maxSq) { if (districtPreview) rangeRejects++; continue; }

                // Cheap preliminary rejections before the 15 asphalt rays.
                // Keep the existing exact grounded-position checks below.
                if (districtPreview && IsSpawnVisibleToPlayer(spawnPos)) { visibleRejects++; continue; }
                if (districtPreview && !IsSpacingValid(spawnPos)) { spacingRejects++; continue; }

                Vector3 groundSpawnPos;
                if (districtPreview ? !TryDistrictPreviewGround(road, t, spawnPos, forward, out groundSpawnPos) :
                    !TryGetGroundedSpawnPosition(spawnPos, out groundSpawnPos))
                {
                    if (districtPreview) groundRejects++;
                    continue;
                }

                if (IsSpawnVisibleToPlayer(groundSpawnPos)) { if (districtPreview) visibleRejects++; continue; }

                if (!IsSpacingValid(groundSpawnPos)) { if (districtPreview) spacingRejects++; continue; }

                if (!IsSpawnPositionClear(groundSpawnPos, GetSpawnClearanceRadius())) { if (districtPreview) clearanceRejects++; continue; }

                GameObject npc = GetOrCreateNpc();
                if (npc == null) { if (districtPreview) poolRejects++; continue; }

                NpcCarAgent carAgent = npc.GetComponent<NpcCarAgent>();
                Vector3 finalSpawnPos = GetVehicleRootSpawnPosition(npc, groundSpawnPos, carAgent);
                Quaternion spawnRotation = Quaternion.LookRotation(forward);

                SetNpcPose(npc, finalSpawnPos, spawnRotation);

                if (carAgent != null)
                {
                    // Configure before route initialization so the very first
                    // plan also respects the through-route restriction.
                    carAgent.SetDistrictPreviewGuard(districtPreview, this,
                        districtPreview && playerTransform != null ? playerTransform.GetComponent<Rigidbody>() : null);
                    carAgent.InitializeOnRoad(road, t, isForward, false);
                }

                NpcRecovery recovery = npc.GetComponent<NpcRecovery>();
                if (districtPreview && recovery != null) recovery.enabled = false;
                npc.SetActive(true);
                if (districtPreview) ResetNpcPhysics(npc);
                else ApplySpawnVelocity(npc, forward);

                if (!districtPreview && recovery != null)
                {
                    recovery.ConfigureForRuntime(false);
                    recovery.Initialize();
                }

                activeNpcs.Add(npc);
                if (districtPreview) previewSpawned++;
                spawnsThisTick++;
            }
        }

        private bool IsSpacingValid(Vector3 candidatePosition)
        {
            float minSq = minimumSpawnSpacing * minimumSpawnSpacing;
            for (int i = 0; i < activeNpcs.Count; i++)
            {
                if (activeNpcs[i] != null)
                {
                    float distSqr = (candidatePosition - activeNpcs[i].transform.position).sqrMagnitude;
                    if (distSqr < minSq) return false;
                }
            }
            return true;
        }

        private bool TryGetGroundedSpawnPosition(Vector3 basePosition, out Vector3 groundedPosition)
        {
            groundedPosition = basePosition;

            Vector3 origin = basePosition + Vector3.up * spawnRaycastHeight;
            float maxDistance = spawnRaycastHeight + spawnRaycastDistance;
            int hitCount = Physics.RaycastNonAlloc(origin, Vector3.down, spawnGroundHitBuffer, maxDistance, spawnGroundMask, QueryTriggerInteraction.Ignore);
            if (hitCount <= 0)
            {
                return IsFinite(basePosition);
            }

            int bestRoadHitIndex = -1;
            int bestFallbackHitIndex = -1;
            float bestRoadHitDistance = float.MaxValue;
            float bestFallbackHitDistance = float.MaxValue;

            for (int i = 0; i < hitCount; i++)
            {
                RaycastHit hit = spawnGroundHitBuffer[i];
                Collider hitCollider = hit.collider;
                if (hitCollider == null || hitCollider.isTrigger || IsNpcVehicleCollider(hitCollider))
                {
                    continue;
                }

                if (IsRoadSurfaceCollider(hitCollider) || hitCollider is TerrainCollider)
                {
                    if (hit.distance < bestRoadHitDistance)
                    {
                        bestRoadHitDistance = hit.distance;
                        bestRoadHitIndex = i;
                    }
                    continue;
                }

                if (hit.distance < bestFallbackHitDistance)
                {
                    bestFallbackHitDistance = hit.distance;
                    bestFallbackHitIndex = i;
                }
            }

            int bestHitIndex = bestRoadHitIndex >= 0 ? bestRoadHitIndex : bestFallbackHitIndex;
            if (bestHitIndex < 0)
            {
                return IsFinite(basePosition);
            }

            groundedPosition = spawnGroundHitBuffer[bestHitIndex].point;
            return IsFinite(groundedPosition);
        }

        private float GetSpawnClearanceRadius()
        {
            return spawnCheckRadius * spawnClearanceMultiplier;
        }

        private bool IsSpawnPositionClear(Vector3 position, float radius)
        {
            int overlapCount = Physics.OverlapSphereNonAlloc(position, radius, spawnOverlapBuffer, spawnObstacleCheckMask, QueryTriggerInteraction.Ignore);
            if (districtPreview && overlapCount >= spawnOverlapBuffer.Length) return false;
            for (int i = 0; i < overlapCount; i++)
            {
                Collider col = spawnOverlapBuffer[i];
                if (col == null) continue;
                if (col.isTrigger) continue;
                if (districtPreview && col.attachedRigidbody != null &&
                    (col.attachedRigidbody.GetComponent<NpcCarAgent>() != null ||
                     col.attachedRigidbody.GetComponent<CarController>() != null))
                    return false; // Any physical vehicle inside the spawn clearance sphere.
                if (col is TerrainCollider || IsRoadSurfaceCollider(col)) continue;

                if (GetSafeColliderDistance(position, col) < staticSpawnObstacleRadius)
                {
                    return false;
                }
            }
            return true;
        }

        private static bool IsRoadSurfaceCollider(Collider collider)
        {
            if (collider == null)
            {
                return false;
            }

            if (collider.gameObject.layer == LayerMask.NameToLayer("Road"))
            {
                return true;
            }

            Transform current = collider.transform;
            while (current != null)
            {
                string objectName = current.name;
                if (!string.IsNullOrEmpty(objectName) &&
                    objectName.IndexOf("road", System.StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return true;
                }

                current = current.parent;
            }

            return false;
        }

        private static bool IsNpcVehicleCollider(Collider collider)
        {
            return collider != null && collider.GetComponentInParent<NpcCarAgent>() != null;
        }

        private static float GetSafeColliderDistance(Vector3 position, Collider collider)
        {
            if (collider == null)
            {
                return float.MaxValue;
            }

            if (collider is MeshCollider meshCollider && !meshCollider.convex)
            {
                return collider.bounds.SqrDistance(position) <= 0f
                    ? 0f
                    : Mathf.Sqrt(collider.bounds.SqrDistance(position));
            }

            return Vector3.Distance(position, collider.ClosestPoint(position));
        }

        private bool IsSpawnVisibleToPlayer(Vector3 spawnPosition)
        {
            if (!avoidSpawningInCameraView) return false;

            // 1. Forward View Check: Reject spawn if it's anywhere in front of the player within 90m
            Transform player = playerTransform;
            if (player == null && autoFindPlayer)
            {
                GameObject taggedPlayer = GameObject.FindGameObjectWithTag("Player");
                if (taggedPlayer != null) player = taggedPlayer.transform;
            }

            if (player != null)
            {
                Vector3 toSpawn = spawnPosition - player.position;
                toSpawn.y = 0f;
                float dist = toSpawn.magnitude;

                if (dist < 90f && dist > 0.1f)
                {
                    Vector3 playerFwd = player.forward;
                    playerFwd.y = 0f;
                    if (playerFwd.sqrMagnitude > 0.01f)
                    {
                        float dot = Vector3.Dot(playerFwd.normalized, toSpawn.normalized);
                        // Forward arc ~150 degrees (dot > 0.15)
                        if (dot > 0.15f)
                        {
                            return true; // Directly in front of player - reject!
                        }
                    }
                }
            }

            // 2. Camera Viewport frustum check
            Camera cam = Camera.main;
            if (cam == null) return false;

            if (Vector3.Distance(cam.transform.position, spawnPosition) > cameraVisibleSpawnRejectDistance) return false;

            Vector3 viewportPos = cam.WorldToViewportPoint(spawnPosition);
            return viewportPos.z > 0 &&
                   viewportPos.x > -cameraSpawnViewportMargin && viewportPos.x < 1f + cameraSpawnViewportMargin &&
                   viewportPos.y > -cameraSpawnViewportMargin && viewportPos.y < 1f + cameraSpawnViewportMargin;
        }

        [ContextMenu("Spawn NPCs")]
        public void SpawnNpcs()
        {
            SpawnNpcsDeferred(0f);
        }

        public void SpawnNpcsDeferred(float additionalDelaySeconds)
        {
            if (spawnCoroutine != null)
            {
                StopCoroutine(spawnCoroutine);
            }

            spawnCoroutine = StartCoroutine(SpawnNpcsCoroutine(Mathf.Max(0f, additionalDelaySeconds)));
        }

        private System.Collections.IEnumerator SpawnNpcsCoroutine(float additionalDelaySeconds)
        {
            yield return new WaitForSeconds(initialSpawnDelay + additionalDelaySeconds);

            if (!TryResolveReadyNetwork())
            {
                spawnCoroutine = null;
                yield break;
            }

            if (npcVehiclePrefabs == null || npcVehiclePrefabs.Length == 0)
            {
                spawnCoroutine = null;
                yield break;
            }

            cachedSpawnDelay = new WaitForSeconds(spawnDelay);

            ClearAllNpcs(stopSpawnRoutine: false);

            if (enablePooling)
            {
                EnsurePoolCapacity(GetDesiredPoolSize());
            }

            int spawnedCount = 0;
            int attempts = 0;
            int maxAttempts = spawnCount * 30;

            while (spawnedCount < spawnCount && attempts < maxAttempts)
            {
                attempts++;

                SplineRoad road = GetRoadForSpawn();
                if (road == null) continue;

                float t = Random.value;
                bool isForward = Random.value > 0.5f;

                if (!TryGetSpawnPoseOnRoad(road, t, isForward, out Vector3 spawnPos, out Vector3 forward))
                {
                    continue;
                }

                if (!TryGetGroundedSpawnPosition(spawnPos, out Vector3 groundSpawnPos))
                {
                    continue;
                }

                if (IsSpawnVisibleToPlayer(groundSpawnPos))
                {
                    continue;
                }

                if (!IsSpacingValid(groundSpawnPos))
                {
                    continue;
                }

                if (!IsSpawnPositionClear(groundSpawnPos, GetSpawnClearanceRadius()))
                {
                    continue;
                }

                GameObject npcVehicle = GetOrCreateNpc();
                if (npcVehicle == null) continue;

                NpcCarAgent carAgent = npcVehicle.GetComponent<NpcCarAgent>();
                Vector3 finalSpawnPos = GetVehicleRootSpawnPosition(npcVehicle, groundSpawnPos, carAgent);
                Quaternion spawnRotation = Quaternion.LookRotation(forward);

                SetNpcPose(npcVehicle, finalSpawnPos, spawnRotation);

                if (carAgent != null)
                {
                    carAgent.InitializeOnRoad(road, t, isForward, false);
                }

                if (!npcVehicle.activeSelf) npcVehicle.SetActive(true);
                ApplySpawnVelocity(npcVehicle, forward);

                NpcRecovery recovery = npcVehicle.GetComponent<NpcRecovery>();
                if (recovery != null)
                {
                    recovery.ConfigureForRuntime(false);
                    recovery.Initialize();
                }

                activeNpcs.Add(npcVehicle);
                spawnedCount++;

                yield return cachedSpawnDelay;
            }

            spawnCoroutine = null;
        }

        public void ClearAllNpcs(bool stopSpawnRoutine = true)
        {
            if (stopSpawnRoutine && spawnCoroutine != null)
            {
                StopCoroutine(spawnCoroutine);
                spawnCoroutine = null;
            }

            if (activeNpcs != null)
            {
                for (int i = 0; i < activeNpcs.Count; i++)
                {
                    ReturnNpcToPool(activeNpcs[i]);
                }
                activeNpcs.Clear();
            }
        }

        public void SetNpcPrefabs(GameObject[] prefabs)
        {
            npcVehiclePrefabs = prefabs;
        }

        public GameObject[] GetNpcPrefabs() => npcVehiclePrefabs;

        private GameObject GetOrCreateNpc()
        {
            GameObject npc = null;

            if (enablePooling && pooledNpcs.Count > 0)
            {
                npc = pooledNpcs[pooledNpcs.Count - 1];
                pooledNpcs.RemoveAt(pooledNpcs.Count - 1);
                pooledNpcSet.Remove(npc);

                if (npc == null) return GetOrCreateNpc();
            }
            else
            {
                int prefabIndex = Random.Range(0, npcVehiclePrefabs.Length);
                GameObject prefab = npcVehiclePrefabs[prefabIndex];

                if (prefab != null)
                {
                    npc = Instantiate(prefab, GetHiddenPoolPosition(), Quaternion.identity, npcContainer);
                    npc.name = $"{prefab.name}_{System.Guid.NewGuid().ToString().Substring(0, 5)}";
                    npc.SetActive(false);
                }
            }

            return npc;
        }

        private void ReturnNpcToPool(GameObject npc)
        {
            if (npc == null) return;

            if (enablePooling)
            {
                ResetNpcPhysics(npc);
                var agent = npc.GetComponent<NpcCarAgent>();
                if (agent != null) agent.ResetForPoolReturn();
                npc.SetActive(false);
                npc.transform.position = GetHiddenPoolPosition();
                npc.transform.rotation = Quaternion.identity;
                if (!pooledNpcSet.Contains(npc))
                {
                    pooledNpcs.Add(npc);
                    pooledNpcSet.Add(npc);
                }
            }
            else
            {
                Destroy(npc);
            }
        }

        private void EnsurePoolCapacity(int capacity)
        {
            if (!enablePooling || npcVehiclePrefabs == null || npcVehiclePrefabs.Length == 0) return;

            int currentTotal = activeNpcs.Count + pooledNpcs.Count;
            int needed = capacity - currentTotal;

            for (int i = 0; i < needed; i++)
            {
                int prefabIndex = i % npcVehiclePrefabs.Length;
                GameObject prefab = npcVehiclePrefabs[prefabIndex];

                if (prefab != null)
                {
                    GameObject npc = Instantiate(prefab, GetHiddenPoolPosition(), Quaternion.identity, npcContainer);
                    npc.name = $"{prefab.name}_{System.Guid.NewGuid().ToString().Substring(0, 5)}";
                    npc.SetActive(false);
                    pooledNpcs.Add(npc);
                    pooledNpcSet.Add(npc);
                }
            }
        }

        private System.Collections.IEnumerator WarmPoolGradually(int capacity)
        {
            yield return new WaitForSeconds(poolWarmupDelay);

            if (!enablePooling || npcVehiclePrefabs == null || npcVehiclePrefabs.Length == 0) yield break;

            int currentTotal = activeNpcs.Count + pooledNpcs.Count;
            int needed = capacity - currentTotal;

            for (int i = 0; i < needed; i++)
            {
                int prefabIndex = i % npcVehiclePrefabs.Length;
                GameObject prefab = npcVehiclePrefabs[prefabIndex];

                if (prefab != null)
                {
                    GameObject npc = Instantiate(prefab, GetHiddenPoolPosition(), Quaternion.identity, npcContainer);
                    npc.name = $"{prefab.name}_{System.Guid.NewGuid().ToString().Substring(0, 5)}";
                    npc.SetActive(false);
                    pooledNpcs.Add(npc);
                    pooledNpcSet.Add(npc);
                }

                if ((i + 1) % Mathf.Max(1, poolWarmupPerFrame) == 0)
                {
                    yield return null;
                }
            }

            poolWarmupCoroutine = null;
        }

        private void OnDrawGizmosSelected()
        {
            if (!keepTrafficAroundPlayer || !showDebugInfo) return;

            Transform player = playerTransform;
            if (player == null)
            {
                GameObject taggedPlayer = GameObject.FindGameObjectWithTag("Player");
                if (taggedPlayer != null) player = taggedPlayer.transform;
            }

            if (player != null)
            {
                Vector3 center = player.position;

                Gizmos.color = new Color(0f, 1f, 0f, 0.2f);
                Gizmos.DrawWireSphere(center, playerSpawnMinDistance);

                Gizmos.color = new Color(1f, 1f, 0f, 0.2f);
                Gizmos.DrawWireSphere(center, playerSpawnMaxDistance);

                Gizmos.color = new Color(1f, 0f, 0f, 0.2f);
                Gizmos.DrawWireSphere(center, playerDespawnDistance);
            }
        }

        private bool TryResolveReadyNetwork()
        {
            if (networkManager == null)
            {
                networkManager = RoadNetworkManager.Instance;
            }

            if (networkManager == null)
            {
                networkManager = FindFirstObjectByType<RoadNetworkManager>();
            }

            if (networkManager == null)
            {
                return false;
            }

            if (networkManager.roads == null || networkManager.roads.Count == 0)
            {
                networkManager.RefreshNetwork();
            }

            return networkManager.roads != null && networkManager.roads.Count > 0;
        }

        private static Vector3 GetVehicleRootSpawnPosition(GameObject npc, Vector3 groundPosition, NpcCarAgent carAgent)
        {
            float clearanceOffset = (carAgent != null ? carAgent.GetGroundClearanceOffset() : 0.2f) + 0.35f;
            return groundPosition + Vector3.up * clearanceOffset;
        }

        private static void SetNpcPose(GameObject npc, Vector3 position, Quaternion rotation)
        {
            if (npc == null)
            {
                return;
            }

            Rigidbody rb = npc.GetComponent<Rigidbody>();
            if (rb != null)
            {
                rb.position = position;
                rb.rotation = rotation;
            }

            npc.transform.SetPositionAndRotation(position, rotation);
        }

        private static void ApplySpawnVelocity(GameObject npc, Vector3 forward)
        {
            Rigidbody rb = npc != null ? npc.GetComponent<Rigidbody>() : null;
            if (rb == null || rb.isKinematic)
            {
                return;
            }

            rb.linearVelocity = forward * Random.Range(8f, 12f);
            rb.angularVelocity = Vector3.zero;
        }

        private static void ResetNpcPhysics(GameObject npc)
        {
            Rigidbody rb = npc != null ? npc.GetComponent<Rigidbody>() : null;
            if (rb == null || rb.isKinematic)
            {
                return;
            }

            rb.linearVelocity = Vector3.zero;
            rb.angularVelocity = Vector3.zero;
        }

        private static Vector3 GetHiddenPoolPosition()
        {
            return Vector3.down * Mathf.Abs(HiddenPoolDepth);
        }

        private static bool TryGetSpawnPoseOnRoad(SplineRoad road, float t, bool isForward, out Vector3 position, out Vector3 forward)
        {
            position = Vector3.zero;
            forward = Vector3.forward;

            if (road == null || !road.IsUsable)
            {
                return false;
            }

            position = road.GetLanePosition(t, isForward);
            forward = road.GetTangent(t);
            if (!isForward)
            {
                forward = -forward;
            }

            return IsFinite(position) &&
                   IsFinite(forward) &&
                   position.sqrMagnitude > 1f &&
                   forward.sqrMagnitude > 0.01f;
        }

        private static bool IsFinite(Vector3 value)
        {
            return float.IsFinite(value.x) && float.IsFinite(value.y) && float.IsFinite(value.z);
        }

        private SplineRoad GetRoadForSpawn()
        {
            if (networkManager == null) return null;
            if (districtPreview)
            {
                if (districtSpawnRoads.Count == 0) return null;
                SplineRoad candidate = districtSpawnRoads[Random.Range(0, districtSpawnRoads.Count)];
                return IsDistrictPreviewThroughRoad(candidate) ? candidate : null;
            }

            // Prioritize roads in the active sector and transition corridor
            if (DeliveryDriver.City.CityStreamingManager.Instance != null)
            {
                var sector = DeliveryDriver.City.CityStreamingManager.Instance.CurrentSector;
                string sectorName = sector.ToString();

                if (sector == DeliveryDriver.City.CitySectorType.HighwaysAndBridges)
                {
                    SplineRoad hwRoad = networkManager.GetRandomRoadInSector("Highways");
                    if (hwRoad != null && hwRoad.gameObject.activeInHierarchy) return hwRoad;
                }
                else
                {
                    SplineRoad sectorRoad = networkManager.GetRandomRoadInSector(sectorName);
                    if (sectorRoad != null && sectorRoad.gameObject.activeInHierarchy) return sectorRoad;
                }
            }

            // Fallback: pick any active usable road
            SplineRoad fallback = networkManager.GetRandomRoad();
            if (fallback != null && fallback.gameObject.activeInHierarchy) return fallback;

            return null;
        }
    }
}

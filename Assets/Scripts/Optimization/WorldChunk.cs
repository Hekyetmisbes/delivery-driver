using UnityEngine;
using System.Collections.Generic;

namespace DeliveryDriver.Optimization
{
    /// <summary>
    /// Represents a single chunk of the world grid
    /// Manages chunk state transitions: Unloaded -> Loaded-Proxy -> Loaded-Full
    /// </summary>
    public class WorldChunk : MonoBehaviour
    {
        public enum ChunkState
        {
            Unloaded,       // Chunk is not loaded
            LoadedProxy,    // Chunk is loaded with low-detail proxy
            LoadedFull      // Chunk is fully loaded with all details
        }

        [Header("Chunk Configuration")]
        public Vector2Int gridPosition;
        public float chunkSize = 64f;
        public ChunkState currentState = ChunkState.Unloaded;

        [Header("Chunk Content")]
        public GameObject fullDetailContent;      // Full detail buildings, props, etc.
        public GameObject proxyContent;           // Low-poly proxy meshes
        public List<GameObject> npcVehicles = new List<GameObject>();

        [Header("Performance Settings")]
        public bool disablePhysicsInProxy = true;
        public bool disableRenderersWhenUnloaded = true;
        [Tooltip("Keep physical road and terrain support active when static visuals or LODs cull.")]
        public bool preserveRoadAndTerrainPhysics = true;

        private Collider[] chunkColliders;
        private Collider[] roadAndTerrainColliders;
        private Collider[] propAndBuildingColliders;
        private Renderer[] fullDetailRenderers;
        private Renderer[] allChunkRenderers;
        private TrafficSystem.Spline.SplineRoad[] chunkRoads;
        private TrafficSystem.Spline.RoadIntersection[] chunkIntersections;
        private bool physicalSupportProtected;

        public bool PhysicalSupportProtected => physicalSupportProtected || HasActiveProtectedTraffic();

        private void Awake()
        {
            CacheComponents();
            // Enforce initial state immediately so unloaded chunks do not keep rendering.
            ApplyStateConfiguration();
        }

        public void RefreshComponentCache()
        {
            CacheComponents();
            ApplyPhysicsLifecycleState();
        }

        private void CacheComponents()
        {
            if (fullDetailContent != null)
            {
                fullDetailRenderers = fullDetailContent.GetComponentsInChildren<Renderer>(true);
            }

            allChunkRenderers = GetComponentsInChildren<Renderer>(true);
            chunkColliders = GetComponentsInChildren<Collider>(true);
            chunkRoads = GetComponentsInChildren<TrafficSystem.Spline.SplineRoad>(true);
            chunkIntersections = GetComponentsInChildren<TrafficSystem.Spline.RoadIntersection>(true);

            var roadList = new List<Collider>(chunkColliders != null ? chunkColliders.Length : 0);
            var propList = new List<Collider>(chunkColliders != null ? chunkColliders.Length : 0);
            if (chunkColliders != null)
            {
                for (int i = 0; i < chunkColliders.Length; i++)
                {
                    Collider col = chunkColliders[i];
                    if (col == null) continue;
                    // Never treat vehicle/NPC colliders as chunk environment colliders.
                    if (col.GetComponentInParent<TrafficSystem.NpcCarAgent>() != null ||
                        col.GetComponentInParent<CarController>() != null)
                        continue;
                    if (IsRoadOrTerrainSupportCollider(col))
                        roadList.Add(col);
                    else
                        propList.Add(col);
                }
            }
            roadAndTerrainColliders = roadList.ToArray();
            propAndBuildingColliders = propList.ToArray();
        }

        private static bool IsRoadOrTerrainSupportCollider(Collider col)
        {
            if (col == null) return false;
            if (col is TerrainCollider) return true;
            if (col.GetComponentInParent<TrafficSystem.Spline.SplineRoad>() != null ||
                col.GetComponentInParent<TrafficSystem.Spline.RoadIntersection>() != null)
                return true;
            int roadLayer = LayerMask.NameToLayer("Road");
            if (roadLayer >= 0 && col.gameObject.layer == roadLayer) return true;
            string n = col.gameObject.name;
            return string.Equals(n, "Asphalt", System.StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(n, "Sidewalk", System.StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(n, "SidewalkBase", System.StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(n, "Curb", System.StringComparison.OrdinalIgnoreCase) ||
                   n.IndexOf("Road", System.StringComparison.OrdinalIgnoreCase) >= 0 ||
                   n.IndexOf("Bridge", System.StringComparison.OrdinalIgnoreCase) >= 0;
        }

        public void SetPhysicalSupportProtected(bool isProtected)
        {
            if (chunkColliders == null) CacheComponents();
            if (physicalSupportProtected == isProtected) return;
            physicalSupportProtected = isProtected;
            ApplyPhysicsLifecycleState();
        }

        public bool HasActiveProtectedTraffic()
        {
            if (npcVehicles != null)
            {
                for (int i = 0; i < npcVehicles.Count; i++)
                {
                    GameObject npc = npcVehicles[i];
                    if (npc == null || !npc.activeInHierarchy) continue;
                    var agent = npc.GetComponent<TrafficSystem.NpcCarAgent>();
                    if (agent != null && (agent.IsDistrictPreviewGuarded || agent.HasActiveRouteOrReservation))
                        return true;
                }
            }
            if (chunkIntersections != null)
            {
                for (int i = 0; i < chunkIntersections.Length; i++)
                {
                    var node = chunkIntersections[i];
                    if (node != null && node.HasActiveOrQueuedTraffic)
                        return true;
                }
            }
            var activeAgents = TrafficSystem.NpcCarAgent.ActiveAgents;
            for (int a = 0; a < activeAgents.Count; a++)
            {
                var agent = activeAgents[a];
                if (agent == null || !agent.isActiveAndEnabled) continue;
                if (chunkRoads != null)
                {
                    for (int r = 0; r < chunkRoads.Length; r++)
                    {
                        if (chunkRoads[r] != null && agent.UsesRoadInActiveRoute(chunkRoads[r]))
                            return true;
                    }
                }
                if (chunkIntersections != null)
                {
                    for (int n = 0; n < chunkIntersections.Length; n++)
                    {
                        if (chunkIntersections[n] != null && agent.UsesIntersectionInActiveRoute(chunkIntersections[n]))
                            return true;
                    }
                }
            }
            return false;
        }

        public int EnabledRoadAndTerrainColliderCount()
        {
            if (roadAndTerrainColliders == null) CacheComponents();
            int count = 0;
            for (int i = 0; i < roadAndTerrainColliders.Length; i++)
            {
                if (roadAndTerrainColliders[i] != null && roadAndTerrainColliders[i].enabled) count++;
            }
            return count;
        }

        public int EnabledVisualRendererCount()
        {
            if (allChunkRenderers == null) CacheComponents();
            int count = 0;
            for (int i = 0; i < allChunkRenderers.Length; i++)
            {
                if (allChunkRenderers[i] != null && allChunkRenderers[i].enabled) count++;
            }
            return count;
        }

        /// <summary>
        /// Transition chunk to a new state
        /// </summary>
        public void SetState(ChunkState newState)
        {
            if (currentState == newState) return;

            currentState = newState;
            ApplyStateConfiguration();
        }

        private void ApplyStateConfiguration()
        {
            switch (currentState)
            {
                case ChunkState.Unloaded:
                    SetUnloadedState();
                    break;

                case ChunkState.LoadedProxy:
                    SetProxyState();
                    break;

                case ChunkState.LoadedFull:
                    SetFullState();
                    break;
            }
        }

        private void SetUnloadedState()
        {
            // Lifecycle 1: Visual culling/LOD never strips road physics or active traffic routes.
            if (fullDetailContent != null)
                fullDetailContent.SetActive(false);

            if (proxyContent != null)
                proxyContent.SetActive(false);

            SetNpcVehiclesActive(false);

            if (disableRenderersWhenUnloaded)
            {
                SetRenderersEnabled(allChunkRenderers, false);
            }

            ApplyPhysicsLifecycleState();
        }

        private void SetProxyState()
        {
            if (disableRenderersWhenUnloaded)
            {
                SetRenderersEnabled(allChunkRenderers, true);
            }

            if (fullDetailContent != null)
                fullDetailContent.SetActive(false);

            if (proxyContent != null)
                proxyContent.SetActive(true);
            else
                SetRenderersEnabled(fullDetailRenderers, false);

            SetNpcVehiclesActive(false);
            ApplyPhysicsLifecycleState();
        }

        private void SetFullState()
        {
            if (disableRenderersWhenUnloaded)
            {
                SetRenderersEnabled(allChunkRenderers, true);
            }

            if (fullDetailContent != null)
                fullDetailContent.SetActive(true);
            else
                SetRenderersEnabled(fullDetailRenderers, true);

            if (proxyContent != null)
                proxyContent.SetActive(false);

            SetNpcVehiclesActive(true);
            ApplyPhysicsLifecycleState();
        }

        private void SetNpcVehiclesActive(bool enable)
        {
            if (npcVehicles == null) return;
            for (int i = 0; i < npcVehicles.Count; i++)
            {
                GameObject npc = npcVehicles[i];
                if (npc == null) continue;
                if (!enable)
                {
                    var agent = npc.GetComponent<TrafficSystem.NpcCarAgent>();
                    if (agent != null && (agent.IsDistrictPreviewGuarded || agent.HasActiveRouteOrReservation))
                        continue;
                }
                npc.SetActive(enable);
            }
        }

        private void ApplyPhysicsLifecycleState()
        {
            bool keepRoadSupport = currentState == ChunkState.LoadedFull || preserveRoadAndTerrainPhysics || PhysicalSupportProtected;
            if (roadAndTerrainColliders != null)
            {
                for (int i = 0; i < roadAndTerrainColliders.Length; i++)
                {
                    if (roadAndTerrainColliders[i] != null)
                        roadAndTerrainColliders[i].enabled = keepRoadSupport;
                }
            }

            bool keepProps = currentState == ChunkState.LoadedFull ||
                             (currentState == ChunkState.LoadedProxy && !disablePhysicsInProxy);
            if (propAndBuildingColliders != null)
            {
                for (int i = 0; i < propAndBuildingColliders.Length; i++)
                {
                    Collider col = propAndBuildingColliders[i];
                    if (col == null) continue;
                    col.enabled = currentState == ChunkState.LoadedProxy && disablePhysicsInProxy
                        ? col is MeshCollider
                        : keepProps;
                }
            }
        }

        private static void SetRenderersEnabled(Renderer[] renderers, bool isEnabled)
        {
            if (renderers == null) return;

            foreach (var renderer in renderers)
            {
                if (renderer != null)
                {
                    renderer.enabled = isEnabled;
                }
            }
        }

        /// <summary>
        /// Get world position of chunk center
        /// </summary>
        public Vector3 GetWorldCenter()
        {
            return new Vector3(
                gridPosition.x * chunkSize + chunkSize * 0.5f,
                0,
                gridPosition.y * chunkSize + chunkSize * 0.5f
            );
        }

        /// <summary>
        /// Get bounding box of this chunk for frustum culling
        /// </summary>
        public Bounds GetBounds()
        {
            Vector3 center = GetWorldCenter();
            center.y = 25f;
            return new Bounds(center, new Vector3(chunkSize, 60f, chunkSize));
        }

        /// <summary>
        /// Check if a world position is within this chunk
        /// </summary>
        public bool ContainsPosition(Vector3 worldPosition)
        {
            Vector3 chunkMin = new Vector3(gridPosition.x * chunkSize, 0, gridPosition.y * chunkSize);
            Vector3 chunkMax = chunkMin + new Vector3(chunkSize, 1000, chunkSize);

            return worldPosition.x >= chunkMin.x && worldPosition.x < chunkMax.x &&
                   worldPosition.z >= chunkMin.z && worldPosition.z < chunkMax.z;
        }

        /// <summary>
        /// Register an NPC vehicle to this chunk
        /// </summary>
        public void RegisterNPC(GameObject npc)
        {
            if (!npcVehicles.Contains(npc))
            {
                npcVehicles.Add(npc);
            }
        }

        /// <summary>
        /// Unregister an NPC vehicle from this chunk
        /// </summary>
        public void UnregisterNPC(GameObject npc)
        {
            npcVehicles.Remove(npc);
        }

        private void OnDrawGizmosSelected()
        {
            // Draw chunk boundaries
            Vector3 center = GetWorldCenter();
            Vector3 size = new Vector3(chunkSize, 10f, chunkSize);

            Gizmos.color = currentState switch
            {
                ChunkState.Unloaded => Color.red,
                ChunkState.LoadedProxy => Color.yellow,
                ChunkState.LoadedFull => Color.green,
                _ => Color.white
            };

            Gizmos.DrawWireCube(center, size);
        }
    }
}

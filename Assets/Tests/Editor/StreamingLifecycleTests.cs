using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using DeliveryDriver.City;
using DeliveryDriver.Optimization;
using NUnit.Framework;
using TrafficSystem;
using TrafficSystem.Spline;
using UnityEngine;

namespace DeliveryDriver.Tests
{
    public sealed class StreamingLifecycleTests
    {
        private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
        private readonly List<GameObject> objects = new List<GameObject>();

        private GameObject InactiveObject(string name)
        {
            var go = new GameObject(name);
            go.SetActive(false);
            objects.Add(go);
            return go;
        }

        [TearDown]
        public void TearDown()
        {
            foreach (var go in objects)
                if (go != null) Object.DestroyImmediate(go);
            objects.Clear();
        }

        private static object Call(object target, string name, params object[] args)
        {
            return target.GetType().GetMethod(name, PrivateInstance).Invoke(target, args);
        }

        private static FieldInfo Field(object target, string name)
        {
            return target.GetType().GetField(name, PrivateInstance);
        }

        private WorldChunk Chunk(Vector2Int grid, WorldChunk.ChunkState state)
        {
            var chunk = InactiveObject("Chunk").AddComponent<WorldChunk>();
            chunk.gridPosition = grid;
            chunk.currentState = state;
            return chunk;
        }

        [Test]
        public void NearRingBehindCameraRemainsFull()
        {
            var manager = InactiveObject("Manager").AddComponent<WorldChunkManager>();
            var camera = InactiveObject("Camera").AddComponent<Camera>();
            camera.transform.SetPositionAndRotation(Vector3.zero, Quaternion.identity);
            camera.farClipPlane = 1000f;
            Field(manager, "cachedMainCamera").SetValue(manager, camera);
            var planes = (Plane[])Field(manager, "cameraFrustumPlanes").GetValue(manager);
            GeometryUtility.CalculateFrustumPlanes(camera, planes);
            var chunk = Chunk(new Vector2Int(0, -3), WorldChunk.ChunkState.Unloaded);
            Assert.That(GeometryUtility.TestPlanesAABB(planes, chunk.GetBounds()), Is.False);
            float distance = chunk.GetWorldCenter().magnitude;
            Assert.That(distance, Is.GreaterThan(manager.frustumSafetyDistance));
            Assert.That(distance, Is.LessThan(manager.nearRingDistance));
            Assert.That(Call(manager, "DetermineChunkState", chunk, distance),
                Is.EqualTo(WorldChunk.ChunkState.LoadedFull));
        }

        [TestCase(250f, WorldChunk.ChunkState.LoadedProxy)]
        [TestCase(451f, WorldChunk.ChunkState.Unloaded)]
        public void MissingCameraUsesDistanceOnly(float distance, WorldChunk.ChunkState expected)
        {
            var manager = InactiveObject("Manager").AddComponent<WorldChunkManager>();
            var chunk = Chunk(new Vector2Int(1, 1), WorldChunk.ChunkState.Unloaded);
            Assert.That(Call(manager, "DetermineChunkState", chunk, distance), Is.EqualTo(expected));
        }

        [Test]
        public void NearbyLoadPrecedesDistantUnload()
        {
            var manager = InactiveObject("Manager").AddComponent<WorldChunkManager>();
            var far = Chunk(new Vector2Int(12, 0), WorldChunk.ChunkState.LoadedFull);
            var near = Chunk(new Vector2Int(1, 0), WorldChunk.ChunkState.Unloaded);
            manager.RegisterChunk(far);
            manager.RegisterChunk(near);
            Call(manager, "BuildChunkUpdateQueue", Vector3.zero);
            var queue = (Queue<WorldChunk>)Field(manager, "chunksToUpdate").GetValue(manager);
            Assert.That(queue.Dequeue(), Is.SameAs(near));
            Assert.That(queue.Dequeue(), Is.SameAs(far));
        }

        [Test]
        public void ElevatedPlayerLoadsNearbyChunkBeforeDistantUnload()
        {
            var manager = InactiveObject("Manager").AddComponent<WorldChunkManager>();
            var near = Chunk(new Vector2Int(0, 0), WorldChunk.ChunkState.Unloaded);
            var far = Chunk(new Vector2Int(12, 0), WorldChunk.ChunkState.LoadedFull);
            Call(near, "CacheComponents");
            manager.RegisterChunk(far);
            manager.RegisterChunk(near);
            manager.maxChunkUpdatesPerFrame = 1;
            manager.playerTransform = InactiveObject("Elevated player").transform;
            manager.playerTransform.position = near.GetWorldCenter() + Vector3.up * 500f;
            Call(manager, "BuildChunkUpdateQueue", manager.playerTransform.position);
            Call(manager, "ProcessChunkUpdateQueue");
            Assert.That(near.currentState, Is.EqualTo(WorldChunk.ChunkState.LoadedFull));
            Assert.That(far.currentState, Is.EqualTo(WorldChunk.ChunkState.LoadedFull));
        }

        [Test]
        public void UnregisteredOrDuplicateChunkCannotAffectReplacement()
        {
            var manager = InactiveObject("Manager").AddComponent<WorldChunkManager>();
            var grid = new Vector2Int(1, 1);
            var original = Chunk(grid, WorldChunk.ChunkState.Unloaded);
            var replacement = Chunk(grid, WorldChunk.ChunkState.Unloaded);
            manager.RegisterChunk(original);
            manager.RegisterChunk(replacement);
            manager.UnregisterChunk(replacement);
            Assert.That(manager.GetChunkAtGridPosition(grid), Is.SameAs(original));

            Call(manager, "BuildChunkUpdateQueue", Vector3.zero);
            manager.UnregisterChunk(original);
            manager.RegisterChunk(replacement);
            manager.playerTransform = InactiveObject("Player").transform;
            Call(manager, "ProcessChunkUpdateQueue");
            Assert.That(original.currentState, Is.EqualTo(WorldChunk.ChunkState.Unloaded));
            Assert.That(replacement.currentState, Is.EqualTo(WorldChunk.ChunkState.Unloaded));
            Assert.That(manager.GetChunkAtGridPosition(grid), Is.SameAs(replacement));
        }

        [Test]
        public void DestroyedNpcCacheIsPrunedButInactivePoolIsRetained()
        {
            var optimizer = InactiveObject("Optimizer").AddComponent<TrafficSimulationOptimizer>();
            optimizer.playerTransform = InactiveObject("Player").transform;
            var dead = InactiveObject("Destroyed").AddComponent<NpcCarAgent>();
            var pooled = InactiveObject("Pooled").AddComponent<NpcCarAgent>();
            optimizer.RegisterNPC(dead);
            optimizer.RegisterNPC(pooled);
            optimizer.RegisterNPC(pooled);
            Assert.That(optimizer.RegisteredNpcCount, Is.EqualTo(2));
            Object.DestroyImmediate(dead.gameObject);
            Assert.That(dead == null, Is.True);
            Assert.That(object.ReferenceEquals(dead, null), Is.False);
            Call(optimizer, "UpdateNPCStates");
            Assert.That(optimizer.RegisteredNpcCount, Is.EqualTo(1));
            Assert.That(optimizer.totalNPCs, Is.EqualTo(1));
            foreach (string cacheName in new[] { "npcUpdateIntervals", "npcDistances", "npcTurnSignals",
                "npcRigidbodies", "npcOptimizationStates" })
            {
                var cache = (IDictionary)Field(optimizer, cacheName).GetValue(optimizer);
                Assert.That(cache.Count, Is.EqualTo(1), cacheName);
                Assert.That(cache.Contains(pooled), Is.True, cacheName);
                Assert.That(cache.Contains(dead), Is.False, cacheName);
            }
            optimizer.UnregisterNPC(pooled);
            Assert.That(optimizer.RegisteredNpcCount, Is.Zero);
        }

        [Test]
        public void VisualCullingAndLodSwap_PreserveRoadAndTerrainColliders()
        {
            var chunkGo = InactiveObject("StreamChunk");
            var fullGo = new GameObject("FullDetail");
            fullGo.transform.SetParent(chunkGo.transform, false);
            var proxyGo = new GameObject("ProxyLOD");
            proxyGo.transform.SetParent(chunkGo.transform, false);

            var buildingGo = GameObject.CreatePrimitive(PrimitiveType.Cube);
            buildingGo.name = "Building_01";
            buildingGo.transform.SetParent(fullGo.transform, false);
            var buildingCollider = buildingGo.GetComponent<BoxCollider>();
            var buildingRenderer = buildingGo.GetComponent<MeshRenderer>();

            var proxyMeshGo = GameObject.CreatePrimitive(PrimitiveType.Cube);
            proxyMeshGo.name = "ProxyMesh";
            proxyMeshGo.transform.SetParent(proxyGo.transform, false);
            var proxyRenderer = proxyMeshGo.GetComponent<MeshRenderer>();

            var roadGo = new GameObject("Asphalt");
            roadGo.transform.SetParent(chunkGo.transform, false);
            var roadMesh = roadGo.AddComponent<MeshCollider>();
            var roadRenderer = roadGo.AddComponent<MeshRenderer>();

            var terrainGo = new GameObject("Terrain");
            terrainGo.transform.SetParent(chunkGo.transform, false);
            var terrainCollider = terrainGo.AddComponent<TerrainCollider>();

            var chunk = chunkGo.AddComponent<WorldChunk>();
            chunk.fullDetailContent = fullGo;
            chunk.proxyContent = proxyGo;
            chunk.preserveRoadAndTerrainPhysics = true;
            chunk.RefreshComponentCache();

            chunk.SetState(WorldChunk.ChunkState.LoadedProxy);
            Assert.That(fullGo.activeSelf, Is.False, "Proxy state should disable full detail visuals");
            Assert.That(proxyGo.activeSelf, Is.True, "Proxy state should enable LOD proxy");
            Assert.That(proxyRenderer.enabled, Is.True);
            Assert.That(roadMesh.enabled, Is.True, "Road MeshCollider must remain active during proxy swap");
            Assert.That(terrainCollider.enabled, Is.True, "TerrainCollider must remain active during proxy swap");

            chunk.SetState(WorldChunk.ChunkState.Unloaded);
            Assert.That(buildingRenderer.enabled, Is.False, "Unloaded state should cull visual renderers");
            Assert.That(buildingCollider.enabled, Is.False, "Unloaded state should disable non-road building collider");
            Assert.That(roadRenderer.enabled, Is.False, "Unloaded state can cull road visual renderer");
            Assert.That(roadMesh.enabled, Is.True, "Visual culling must never remove road physical collider");
            Assert.That(terrainCollider.enabled, Is.True, "Visual culling must never remove terrain collider");
        }

        [Test]
        public void ActiveNpcRouteAndReservation_PinPhysicalSupportAndPreventNpcDeactivation()
        {
            var chunkGo = InactiveObject("TrafficPinnedChunk");
            var roadGo = new GameObject("RoadSeg");
            roadGo.transform.SetParent(chunkGo.transform, false);
            var road = roadGo.AddComponent<SplineRoad>();
            var roadCol = roadGo.AddComponent<MeshCollider>();

            var nodeGo = new GameObject("Junction");
            nodeGo.transform.SetParent(chunkGo.transform, false);
            var node = nodeGo.AddComponent<RoadIntersection>();

            var a = nodeGo;
            var bGo = new GameObject("OtherEnd");
            bGo.transform.SetParent(chunkGo.transform, false);
            bGo.transform.position = Vector3.forward * 40f;
            road.SetLinearPath(new[] { Vector3.zero, Vector3.forward * 40f });
            road.startIntersection = node;
            node.RegisterConnectedRoad(road);

            var chunk = chunkGo.AddComponent<WorldChunk>();
            chunk.preserveRoadAndTerrainPhysics = false; // Strict test: only active traffic/protection can pin physics!
            chunk.RefreshComponentCache();
            chunk.SetState(WorldChunk.ChunkState.LoadedFull);

            var npcGo = new GameObject("ActiveRouteNpc");
            objects.Add(npcGo);
            var agent = npcGo.AddComponent<NpcCarAgent>();
            Field(agent, "currentRoad").SetValue(agent, road);
            Field(agent, "currentIntersectionReserved").SetValue(agent, node);
            var activeAgents = (List<NpcCarAgent>)typeof(NpcCarAgent).GetField("ActiveAgents", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
            if (!activeAgents.Contains(agent)) activeAgents.Add(agent);

            var owners = (HashSet<NpcCarAgent>)Field(node, "vehiclesInIntersection").GetValue(node);
            owners.Add(agent);
            chunk.RegisterNPC(npcGo);

            Assert.That(chunk.HasActiveProtectedTraffic(), Is.True);
            chunk.SetState(WorldChunk.ChunkState.Unloaded);
            Assert.That(roadCol.enabled, Is.True, "Active NPC route and reservation must pin road collider even if global preserve flag is false");
            Assert.That(npcGo.activeSelf, Is.True, "Active guarded/routed NPC must not be deactivated by chunk visual unload");

            owners.Clear();
            activeAgents.Remove(agent);
        }

        [Test]
        public void VelocityLookahead_NegativeCoords_ElevatedBridge_CameraFlip_And_Reverse_PreserveSupport()
        {
            var manager = InactiveObject("Mgr").AddComponent<WorldChunkManager>();
            manager.nearRingDistance = 60f;
            manager.midRingDistance = 120f;
            manager.farRingDistance = 160f;
            manager.physicalVelocityLookaheadSeconds = 2.0f;
            manager.chunkSize = 64f;

            var player = InactiveObject("MovingPlayer");
            player.transform.position = new Vector3(-320f, 180f, -320f);
            var rb = player.AddComponent<Rigidbody>();
            rb.linearVelocity = new Vector3(30f, 0f, 0f); // Fast eastbound across bridge
            manager.playerTransform = player.transform;

            // Boundary/negative-coord/elevated chunk 220m ahead in X, at +180m height (beyond static nearRing, inside velocity lookahead)
            var bridgeChunk = Chunk(new Vector2Int(-2, -5), WorldChunk.ChunkState.Unloaded);
            bridgeChunk.transform.position = new Vector3(-128f, 180f, -320f);
            bridgeChunk.preserveRoadAndTerrainPhysics = false;
            var bridgeRoad = new GameObject("Bridge_Asphalt");
            bridgeRoad.transform.SetParent(bridgeChunk.transform, false);
            var bridgeCol = bridgeRoad.AddComponent<BoxCollider>();
            bridgeChunk.RefreshComponentCache();

            var map = (Dictionary<Vector2Int, WorldChunk>)Field(manager, "chunks").GetValue(manager);
            map[bridgeChunk.gridPosition] = bridgeChunk;

            manager.EvaluatePhysicalProtectionImmediate();
            Assert.That(bridgeChunk.PhysicalSupportProtected, Is.True,
                "Velocity lookahead must protect approaching elevated negative-coordinate chunk ahead of player motion");
            Assert.That(bridgeCol.enabled, Is.True);

            // Boundary neighbor behind player after 180 deg camera flip & reverse camera engaged
            var camGo = InactiveObject("MainCam");
            var cam = camGo.AddComponent<Camera>();
            cam.transform.position = player.transform.position;
            cam.transform.rotation = Quaternion.Euler(0f, -90f, 0f);
            var revGo = InactiveObject("RevCam");
            var revCam = revGo.AddComponent<Camera>();
            revCam.transform.position = player.transform.position;
            revCam.transform.rotation = Quaternion.Euler(0f, 90f, 0f);

            var boundaryBehind = Chunk(new Vector2Int(-6, -5), WorldChunk.ChunkState.Unloaded);
            boundaryBehind.transform.position = new Vector3(-352f, 180f, -320f);
            boundaryBehind.preserveRoadAndTerrainPhysics = false;
            var behindRoad = new GameObject("Asphalt");
            behindRoad.transform.SetParent(boundaryBehind.transform, false);
            var behindCol = behindRoad.AddComponent<BoxCollider>();
            boundaryBehind.RefreshComponentCache();
            map[boundaryBehind.gridPosition] = boundaryBehind;

            Field(manager, "cachedMainCamera").SetValue(manager, cam);
            manager.OnReverseEngaged(revCam);
            Assert.That(boundaryBehind.PhysicalSupportProtected, Is.True);
            Assert.That(behindCol.enabled, Is.True);
        }

        [Test]
        public void CityStreamingManager_SectorTransition_PreservesActiveRoadPhysicsAndTopology()
        {
            var netGo = InactiveObject("NetMgr");
            var net = netGo.AddComponent<RoadNetworkManager>();
            typeof(RoadNetworkManager).GetProperty("Instance").SetValue(null, net);

            var ankara = InactiveObject("AnkaraSector");
            var istanbul = InactiveObject("IstanbulSector");
            var highways = InactiveObject("HighwaysSector");

            var ankaraBuilding = GameObject.CreatePrimitive(PrimitiveType.Cube);
            ankaraBuilding.name = "AnkaraBuilding";
            ankaraBuilding.transform.SetParent(ankara.transform, false);
            var buildingRenderer = ankaraBuilding.GetComponent<MeshRenderer>();

            var roadGo = new GameObject("AnkaraMainRoad");
            roadGo.transform.SetParent(ankara.transform, false);
            var road = roadGo.AddComponent<SplineRoad>();
            road.SetLinearPath(new[] { Vector3.zero, Vector3.forward * 60f });
            var roadCol = roadGo.AddComponent<MeshCollider>();

            var nodeGo = new GameObject("AnkaraJunction");
            nodeGo.transform.SetParent(ankara.transform, false);
            var node = nodeGo.AddComponent<RoadIntersection>();
            road.startIntersection = node;
            node.RegisterConnectedRoad(road);

            var istRoadGo = new GameObject("IstanbulRoad");
            istRoadGo.transform.SetParent(istanbul.transform, false);
            var istRoad = istRoadGo.AddComponent<SplineRoad>();
            istRoad.SetLinearPath(new[] { new Vector3(1000f, 0f, 0f), new Vector3(1000f, 0f, 60f) });

            ankara.SetActive(true);
            istanbul.SetActive(true);
            highways.SetActive(true);
            net.RefreshNetwork();

            var npcGo = InactiveObject("SectorActiveNpc");
            var agent = npcGo.AddComponent<NpcCarAgent>();
            Field(agent, "currentRoad").SetValue(agent, road);
            var activeAgents = (List<NpcCarAgent>)typeof(NpcCarAgent).GetField("ActiveAgents", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
            if (!activeAgents.Contains(agent)) activeAgents.Add(agent);
            var owners = (HashSet<NpcCarAgent>)Field(node, "vehiclesInIntersection").GetValue(node);
            owners.Add(agent);

            var player = InactiveObject("SectorPlayer");
            player.transform.position = new Vector3(1000f, 0f, 0f); // Physically inside Istanbul

            var streamerGo = InactiveObject("Streamer");
            var streamer = streamerGo.AddComponent<CityStreamingManager>();
            Field(streamer, "playerTransform").SetValue(streamer, player.transform);
            Field(streamer, "ankaraRoot").SetValue(streamer, ankara);
            Field(streamer, "istanbulRoot").SetValue(streamer, istanbul);
            Field(streamer, "highwaysAndBridgesRoot").SetValue(streamer, highways);
            Field(streamer, "ankaraCenter").SetValue(streamer, Vector3.zero);
            Field(streamer, "istanbulCenter").SetValue(streamer, new Vector3(1000f, 0f, 0f));

            typeof(CityStreamingManager).GetMethod("SetSector", PrivateInstance).Invoke(streamer, new object[] { CitySectorType.Istanbul });

            Assert.That(ankara.activeSelf, Is.True, "Ankara sector must stay active while holding active routes/road physics");
            Assert.That(buildingRenderer.enabled, Is.False, "Off-sector non-road visual renderer should be culled");
            Assert.That(roadCol.enabled, Is.True, "Off-sector road physical collider must remain enabled");
            Assert.That(net.roads.Contains(road), Is.True, "RoadNetworkManager must keep active road graph topology");
            Assert.That(node.connectedRoads.Contains(road), Is.True, "Active intersection metadata must remain intact");

            owners.Clear();
            activeAgents.Remove(agent);
            typeof(RoadNetworkManager).GetProperty("Instance").SetValue(null, null);
        }
    }
}

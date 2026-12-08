using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using DeliveryDriver.Optimization;
using NUnit.Framework;
using TrafficSystem;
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
    }
}

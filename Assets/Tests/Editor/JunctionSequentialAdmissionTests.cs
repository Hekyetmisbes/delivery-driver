using System;
using System.Collections.Generic;
using System.Reflection;
using NUnit.Framework;
using TrafficSystem;
using TrafficSystem.Spline;
using UnityEditor;
using UnityEngine;

namespace DeliveryDriver.Tests
{
    public sealed class JunctionSequentialAdmissionTests
    {
        private const string NpcPrefabPath = "Assets/Prefabs/NPCs/Minivan_NPC.prefab";
        private const BindingFlags NonPublicInstance = BindingFlags.Instance | BindingFlags.NonPublic;

        private readonly List<GameObject> cleanup = new List<GameObject>();

        [TearDown]
        public void TearDown()
        {
            foreach (var go in cleanup)
            {
                if (go != null) UnityEngine.Object.DestroyImmediate(go);
            }
            cleanup.Clear();
            NpcCarAgent.ResetDistrictPreviewTrafficTelemetry();
        }

        private GameObject Track(GameObject go)
        {
            cleanup.Add(go);
            return go;
        }

        private (RoadIntersection startNode, RoadIntersection junction, RoadIntersection endNode,
            RoadIntersection sideNode, SplineRoad incoming, SplineRoad outgoing, SplineRoad sideRoad) BuildTJunction(
            float incomingLength = 60f, float outgoingLength = 60f)
        {
            var root = Track(new GameObject("SeqAdmissionTestRoot"));
            var netGo = new GameObject("RoadNetwork");
            netGo.transform.SetParent(root.transform, false);
            var net = netGo.AddComponent<RoadNetworkManager>();

            RoadIntersection MakeNode(string name, Vector3 pos)
            {
                var go = new GameObject(name);
                go.transform.SetParent(root.transform, false);
                go.transform.position = pos;
                return go.AddComponent<RoadIntersection>();
            }

            var startNode = MakeNode("StartNode", new Vector3(0f, 0f, -incomingLength));
            var junction = MakeNode("JunctionNode", Vector3.zero);
            var endNode = MakeNode("EndNode", new Vector3(0f, 0f, outgoingLength));
            var sideNode = MakeNode("SideNode", new Vector3(50f, 0f, 0f));

            SplineRoad MakeRoad(string name, RoadIntersection a, RoadIntersection b)
            {
                var go = new GameObject(name);
                go.transform.SetParent(root.transform, false);
                var r = go.AddComponent<SplineRoad>();
                r.laneWidth = 2.1f;
                r.SetLinearPath(new[] { a.transform.position, b.transform.position });
                r.startIntersection = a;
                r.endIntersection = b;
                a.RegisterConnectedRoad(r);
                b.RegisterConnectedRoad(r);
                r.CalculateDistances();
                return r;
            }

            var incoming = MakeRoad("Incoming", startNode, junction);
            var outgoing = MakeRoad("Outgoing", junction, endNode);
            var sideRoad = MakeRoad("Side", sideNode, junction);
            // Make startNode, endNode, sideNode degree >= 2 so through-roads exist
            MakeRoad("LoopBack1", endNode, sideNode);
            MakeRoad("LoopBack2", sideNode, startNode);

            typeof(RoadNetworkManager).GetMethod("Awake", NonPublicInstance).Invoke(net, null);
            net.RefreshNetwork();
            return (startNode, junction, endNode, sideNode, incoming, outgoing, sideRoad);
        }

        private NpcCarAgent SpawnNpcAgent(NpcSpawner spawner, SplineRoad road, float station, bool forward, string label)
        {
            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(NpcPrefabPath);
            Assert.That(prefab, Is.Not.Null, "Minivan_NPC.prefab must exist");
            float t = road.DistanceToT(station);
            Vector3 pos = road.GetLanePosition(t, forward);
            Vector3 tangent = road.GetTangent(t) * (forward ? 1f : -1f);
            tangent.y = 0f;
            var go = Track(UnityEngine.Object.Instantiate(prefab, pos, Quaternion.LookRotation(tangent.normalized, Vector3.up)));
            go.name = label;
            var agent = go.GetComponent<NpcCarAgent>();
            Assert.That(agent, Is.Not.Null);
            typeof(NpcCarAgent).GetMethod("Awake", NonPublicInstance).Invoke(agent, null);
            agent.InitializeOnRoad(road, t, forward, false);
            InvokeMethod(agent, "SetDistrictPreviewGuard", true, spawner, null);

            var activeList = (List<GameObject>)typeof(NpcSpawner).GetField("activeNpcs", NonPublicInstance).GetValue(spawner);
            activeList.Add(go);
            return agent;
        }

        private NpcSpawner CreateTestSpawner(RoadNetworkManager net, params SplineRoad[] throughRoads)
        {
            var go = Track(new GameObject("TestSpawner"));
            var spawner = go.AddComponent<NpcSpawner>();
            typeof(NpcSpawner).GetField("networkManager", NonPublicInstance).SetValue(spawner, net);
            var set = (HashSet<SplineRoad>)typeof(NpcSpawner).GetField("districtThroughRoads", NonPublicInstance).GetValue(spawner);
            set.Clear();
            foreach (var r in throughRoads) set.Add(r);
            return spawner;
        }

        private static object GetField(object obj, string name) =>
            obj.GetType().GetField(name, NonPublicInstance).GetValue(obj);

        private static void SetField(object obj, string name, object value) =>
            obj.GetType().GetField(name, NonPublicInstance).SetValue(obj, value);

        private static object InvokeMethod(object obj, string name, params object[] args)
        {
            const BindingFlags AnyInstance = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
            foreach (var m in obj.GetType().GetMethods(AnyInstance))
            {
                if (m.Name != name) continue;
                var ps = m.GetParameters();
                if (ps.Length == args.Length) return m.Invoke(obj, args);
            }
            throw new MissingMethodException(obj.GetType().FullName, name);
        }

        [Test]
        public void ExitSampleCache_IsIsolatedFromReservationSweepBuffer()
        {
            var (_, junction, _, _, incoming, outgoing, _) = BuildTJunction();
            var spawner = CreateTestSpawner(RoadNetworkManager.Instance, incoming, outgoing);
            var agent = SpawnNpcAgent(spawner, incoming, 50f, true, "Follower");
            var blocker = SpawnNpcAgent(spawner, outgoing, 3f, true, "Blocker");

            var sweepPath = (List<NpcCarAgent>)null;
            var resList = GetField(agent, "previewReservationPath");
            var exitList = GetField(agent, "previewExitSamples");
            Assert.That(exitList, Is.Not.SameAs(resList), "Exit sample cache must not alias reservation sweep path");

            var countProp = resList.GetType().GetProperty("Count");
            // Seed sentinel item via reflection into reservation list to verify CanEnterDistrictPreviewExit does not clear or touch it
            var itemType = resList.GetType().GetGenericArguments()[0];
            var sentinel = Activator.CreateInstance(itemType, Vector2.one * 99f, Vector2.up);
            resList.GetType().GetMethod("Add").Invoke(resList, new[] { sentinel });
            Assert.That((int)countProp.GetValue(resList), Is.EqualTo(1));

            bool allowed = (bool)InvokeMethod(agent, "CanEnterDistrictPreviewExit", junction, outgoing, new HashSet<NpcCarAgent>());
            Assert.That(allowed, Is.False, "Exit lane occupied by blocker must block entry");
            Assert.That((int)countProp.GetValue(resList), Is.EqualTo(1), "Exit admission check must not mutate reservation sweep buffer");
            Assert.That((int)exitList.GetType().GetProperty("Count").GetValue(exitList), Is.GreaterThan(0));
            _ = sweepPath;
            _ = blocker;
        }

        [Test]
        public void SameDirectionSequentialSafety_RequiresRearProgressBrakingGapAndExitCapacity()
        {
            var (_, junction, _, _, incoming, outgoing, _) = BuildTJunction(incomingLength: 70f, outgoingLength: 60f);
            var spawner = CreateTestSpawner(RoadNetworkManager.Instance, incoming, outgoing);

            var leader = SpawnNpcAgent(spawner, outgoing, 15f, true, "Leader");
            var follower = SpawnNpcAgent(spawner, incoming, 60f, true, "Follower");
            SetField(leader, "currentIntersectionReserved", junction);
            SetField(leader, "reservationApproachRoad", incoming);
            SetField(leader, "reservationApproachForward", true);
            SetField(leader, "reservationExitRoad", outgoing);
            SetField(leader, "reservationExitForward", true);

            // Compute own footprint
            var fpArgs = new object[] { null, null };
            bool gotFp = (bool)typeof(NpcCarAgent).GetMethod("TryGetJunctionFootprint", NonPublicInstance).Invoke(follower, fpArgs);
            Assert.That(gotFp, Is.True);

            var method = typeof(NpcCarAgent).GetMethod("PreviewSameDirectionFollowSafe", NonPublicInstance);
            // Case 1: Leader 15m into outgoing (~25m bumper gap) -> safe
            var args = new object[] { leader, junction, outgoing, true, outgoing.GetTotalLength(), fpArgs[0], fpArgs[1], 0f, null };
            bool safeFar = (bool)method.Invoke(follower, args);
            Assert.That(safeFar, Is.True, "Expected safe sequential follow when leader is 15m onto outgoing: " + args[8]);

            // Case 2: Leader only 2m into outgoing -> insufficient braking envelope
            var leaderClose = SpawnNpcAgent(spawner, outgoing, 2f, true, "LeaderClose");
            SetField(leaderClose, "currentIntersectionReserved", junction);
            SetField(leaderClose, "reservationApproachRoad", incoming);
            SetField(leaderClose, "reservationApproachForward", true);
            SetField(leaderClose, "reservationExitRoad", outgoing);
            SetField(leaderClose, "reservationExitForward", true);
            // Position follower right at junction entry (66m on 70m road -> 4m before node; gap ~6m < 10.5m)
            follower.transform.position = incoming.GetLanePosition(incoming.DistanceToT(66f), true);
            follower.GetComponent<Rigidbody>().position = follower.transform.position;
            SetField(follower, "currentT", incoming.DistanceToT(66f));
            var argsClose = new object[] { leaderClose, junction, outgoing, true, outgoing.GetTotalLength(), fpArgs[0], fpArgs[1], 0f, null };
            bool safeClose = (bool)method.Invoke(follower, argsClose);
            Assert.That(safeClose, Is.False, "Expected reject when braking envelope gap is insufficient");
            Assert.That((string)argsClose[8], Is.EqualTo("sequential braking envelope"));

            // Case 3: Short outgoing road (< own + leader + 4m) -> reject exit capacity
            var argsShort = new object[] { leader, junction, outgoing, true, 10f, fpArgs[0], fpArgs[1], 0f, null };
            bool safeShort = (bool)method.Invoke(follower, argsShort);
            Assert.That(safeShort, Is.False);
            Assert.That((string)argsShort[8], Is.EqualTo("sequential exit capacity"));

            // Case 4: Leader currently braking in traffic or predictive stop -> reject
            SetField(leader, "isWaitingInTraffic", true);
            var argsBraking = new object[] { leader, junction, outgoing, true, outgoing.GetTotalLength(), fpArgs[0], fpArgs[1], 0f, null };
            bool safeBraking = (bool)method.Invoke(follower, argsBraking);
            Assert.That(safeBraking, Is.False);
            Assert.That((string)argsBraking[8], Is.EqualTo("sequential leader braking"));
            SetField(leader, "isWaitingInTraffic", false);
        }

        [Test]
        public void RoadIntersection_PreservesSameLaneFifoAndPreventsStarvationAndTimerRelease()
        {
            var (_, junction, _, _, incoming, outgoing, sideRoad) = BuildTJunction();
            var spawner = CreateTestSpawner(RoadNetworkManager.Instance, incoming, outgoing, sideRoad);

            var owner = SpawnNpcAgent(spawner, sideRoad, 42f, true, "Owner");
            var head = SpawnNpcAgent(spawner, incoming, 50f, true, "QueueHead");
            var sameLaneBehind = SpawnNpcAgent(spawner, incoming, 35f, true, "SameLaneFollower");
            var sideWaiter = SpawnNpcAgent(spawner, outgoing, 8f, false, "DistinctApproach");

            // Grant owner manually inside junction
            var owners = (HashSet<NpcCarAgent>)typeof(RoadIntersection).GetField("vehiclesInIntersection", NonPublicInstance).GetValue(junction);
            owners.Add(owner);
            SetField(owner, "currentIntersectionReserved", junction);
            SetField(owner, "reservationExitRoad", outgoing);

            // Queue head and same-lane follower on incoming
            Assert.That((bool)InvokeMethod(junction, "RequestDistrictPreviewEntry", head, outgoing), Is.False);
            Assert.That((bool)InvokeMethod(junction, "HasQueuedEntry", head), Is.True);

            // Same-lane follower must NOT bypass head even via CanBypassPreviewHead
            var canBypass = typeof(RoadIntersection).GetMethod("CanBypassPreviewHead", NonPublicInstance);
            Assert.That((bool)canBypass.Invoke(junction, new object[] { sameLaneBehind }), Is.False);

            // Distinct approach waiter may bypass at most once per waiting head
            Assert.That((bool)canBypass.Invoke(junction, new object[] { sideWaiter }), Is.True);
            var queue = (Queue<NpcCarAgent>)typeof(RoadIntersection).GetField("waitingVehicles", NonPublicInstance).GetValue(junction);
            queue.Enqueue(sideWaiter);
            SetField(junction, "previewBypassedHead", head);
            Assert.That((bool)canBypass.Invoke(junction, new object[] { sideWaiter }), Is.False,
                "Second bypass against the same waiting head must be blocked to prevent starvation");

            // CleanStaleVehicles must never release active protected owner merely on time or distance
            typeof(RoadIntersection).GetMethod("CleanStaleVehicles", NonPublicInstance).Invoke(junction, null);
            Assert.That((bool)InvokeMethod(junction, "HasEntry", owner), Is.True, "Active protected owner must not expire by timer");
        }
    }
}

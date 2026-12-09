#if UNITY_EDITOR
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using NUnit.Framework;
using TrafficSystem;
using TrafficSystem.Spline;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;

namespace DeliveryDriver.Tests.PlayMode
{
    public sealed class TrafficScenariosTests
    {
        private const string ScenePath =
            "Assets/ProceduralPilotTests/Istanbul_Generator_Wide_500m_Stage12_17/GeneratedDistrictPilot_Stage12_17.unity";
        private const string NpcPrefabPath = "Assets/Prefabs/NPCs/Minivan_NPC.prefab";
        private const string PlayerPrefabPath = "Assets/Resources/Company/Vehicles/Minivan.prefab";
        private const string ReportPath = "Builds/PlayableDistrict/Stage12_17/TrafficScenariosReport.json";
        private const BindingFlags NonPublicInstance = BindingFlags.Instance | BindingFlags.NonPublic;

        [Serializable]
        private sealed class ScenarioMetric
        {
            public string scenario;
            public bool passed;
            public float simSeconds;
            public string junctionName;
            public int npcCount;
            public int npcContacts;
            public int playerContacts;
            public int connectorCompletions;
            public int sequentialGrants;
            public int sequentialRejects;
            public float avgJunctionWaitSec;
            public float maxJunctionWaitSec;
            public float maxStopSec;
            public float totalMovedMeters;
            public float avgJunctionPlanMs;
            public float maxJunctionPlanMs;
            public string lastRejectReasons;
            public string notes;
        }

        [Serializable]
        private sealed class ScenarioReportRoot
        {
            public string scenePath;
            public string generatedUtc;
            public List<ScenarioMetric> scenarios = new List<ScenarioMetric>();
        }

        private static readonly List<ScenarioMetric> RecordedMetrics = new List<ScenarioMetric>();
        private float savedTimeScale = 1f;
        private readonly List<UnityEngine.Object> spawned = new List<UnityEngine.Object>();

        [OneTimeSetUp]
        public void OneTimeSetUp()
        {
            RecordedMetrics.Clear();
        }

        [OneTimeTearDown]
        public void OneTimeTearDown()
        {
            try
            {
                string dir = Path.GetDirectoryName(ReportPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                var root = new ScenarioReportRoot
                {
                    scenePath = ScenePath,
                    generatedUtc = DateTime.UtcNow.ToString("O"),
                    scenarios = new List<ScenarioMetric>(RecordedMetrics)
                };
                File.WriteAllText(ReportPath, JsonUtility.ToJson(root, true));
            }
            catch (Exception ex)
            {
                Debug.LogWarning("Failed writing TrafficScenariosReport.json: " + ex.Message);
            }
        }

        [UnitySetUp]
        public IEnumerator SetUpScene()
        {
            savedTimeScale = Time.timeScale;
            Time.timeScale = 2f;
            NpcCarAgent.ResetDistrictPreviewTrafficTelemetry();

            var op = EditorSceneManager.LoadSceneAsyncInPlayMode(ScenePath, new LoadSceneParameters(LoadSceneMode.Single));
            while (!op.isDone) yield return null;
            yield return new WaitForFixedUpdate();
        }

        [UnityTearDown]
        public IEnumerator TearDownScene()
        {
            Time.timeScale = savedTimeScale;
            foreach (var obj in spawned)
            {
                if (obj != null) UnityEngine.Object.Destroy(obj);
            }
            spawned.Clear();
            NpcCarAgent.ResetDistrictPreviewTrafficTelemetry();
            yield return null;
        }

        private sealed class JunctionHarness
        {
            public RoadNetworkManager network;
            public NpcSpawner spawner;
            public HashSet<SplineRoad> throughRoads;
            public RoadIntersection junction;
            public SplineRoad incoming;
            public bool incomingForward;
            public SplineRoad outgoing;
            public bool outgoingForward;
            public SplineRoad sideRoad;
            public bool sideForwardIntoJunction;
        }

        private JunctionHarness SetupHarness(float minStraightLen = 55f, float minSideLen = 35f, Rigidbody playerRb = null)
        {
            var network = UnityEngine.Object.FindFirstObjectByType<RoadNetworkManager>();
            if (network == null)
            {
                var netGo = new GameObject("TestRoadNetwork");
                spawned.Add(netGo);
                network = netGo.AddComponent<RoadNetworkManager>();
            }
            network.RefreshNetwork();

            var throughRoads = new HashSet<SplineRoad>();
            foreach (var r in network.roads)
            {
                if (r == null || !r.IsUsable) continue;
                int dStart = r.startIntersection != null && r.startIntersection.connectedRoads != null ? r.startIntersection.connectedRoads.Count : 0;
                int dEnd = r.endIntersection != null && r.endIntersection.connectedRoads != null ? r.endIntersection.connectedRoads.Count : 0;
                if (dStart >= 2 && dEnd >= 2) throughRoads.Add(r);
            }

            RoadIntersection chosen = null;
            SplineRoad bestIn = null, bestOut = null, bestSide = null;
            bool bestInFwd = true, bestOutFwd = true, bestSideFwd = true;
            float bestScore = float.NegativeInfinity;

            foreach (var node in network.intersections)
            {
                if (node == null || node.connectedRoads == null || node.connectedRoads.Count < 3) continue;
                foreach (var rIn in node.connectedRoads)
                {
                    if (!throughRoads.Contains(rIn) || rIn.GetTotalLength() < minStraightLen) continue;
                    bool inFwd = rIn.endIntersection == node;
                    if (!inFwd && rIn.startIntersection != node) continue;
                    Vector3 dirIn = PlanarDirIntoNode(rIn, node);

                    foreach (var rOut in node.connectedRoads)
                    {
                        if (rOut == rIn || !throughRoads.Contains(rOut) || rOut.GetTotalLength() < minStraightLen) continue;
                        bool outFwd = rOut.startIntersection == node;
                        if (!outFwd && rOut.endIntersection != node) continue;
                        Vector3 dirOut = -PlanarDirIntoNode(rOut, node);
                        float straightDot = Vector3.Dot(dirIn, dirOut);
                        if (straightDot < 0.75f) continue;

                        foreach (var rSide in node.connectedRoads)
                        {
                            if (rSide == rIn || rSide == rOut || !throughRoads.Contains(rSide) || rSide.GetTotalLength() < minSideLen) continue;
                            bool sideFwd = rSide.endIntersection == node;
                            if (!sideFwd && rSide.startIntersection != node) continue;
                            Vector3 dirSide = PlanarDirIntoNode(rSide, node);
                            float crossAbs = Mathf.Abs(Vector3.Dot(dirIn, dirSide));
                            if (crossAbs > 0.65f) continue;

                            float score = straightDot * 50f + Mathf.Min(rIn.GetTotalLength(), rOut.GetTotalLength()) - crossAbs * 20f;
                            if (score > bestScore)
                            {
                                bestScore = score;
                                chosen = node;
                                bestIn = rIn; bestInFwd = inFwd;
                                bestOut = rOut; bestOutFwd = outFwd;
                                bestSide = rSide; bestSideFwd = sideFwd;
                            }
                        }
                    }
                }
            }

            Assert.That(chosen, Is.Not.Null, "Expected a >=3-arm through-road junction in generated scene");

            var spawnerGo = new GameObject("TestScenarioSpawner");
            spawned.Add(spawnerGo);
            var spawner = spawnerGo.AddComponent<NpcSpawner>();
            typeof(NpcSpawner).GetField("networkManager", NonPublicInstance).SetValue(spawner, network);
            var setField = (HashSet<SplineRoad>)typeof(NpcSpawner).GetField("districtThroughRoads", NonPublicInstance).GetValue(spawner);
            setField.Clear();
            foreach (var tr in throughRoads) setField.Add(tr);
            if (playerRb != null)
                typeof(NpcSpawner).GetField("playerTransform", NonPublicInstance).SetValue(spawner, playerRb.transform);

            Transform visuals = null;
            foreach (var rootGo in SceneManager.GetActiveScene().GetRootGameObjects())
            {
                if (rootGo.name == "Roads and junction visuals") { visuals = rootGo.transform; break; }
                var child = rootGo.transform.Find("Roads and junction visuals");
                if (child != null) { visuals = child; break; }
            }
            Assert.That(visuals, Is.Not.Null, "Expected 'Roads and junction visuals' transform in GeneratedDistrictPilot_Stage12_17");
            InvokeMethod(spawner, "CaptureDistrictPreviewSurfaces", visuals);

            return new JunctionHarness
            {
                network = network,
                spawner = spawner,
                throughRoads = throughRoads,
                junction = chosen,
                incoming = bestIn,
                incomingForward = bestInFwd,
                outgoing = bestOut,
                outgoingForward = bestOutFwd,
                sideRoad = bestSide,
                sideForwardIntoJunction = bestSideFwd
            };
        }

        private static Vector3 PlanarDirIntoNode(SplineRoad road, RoadIntersection node)
        {
            bool into = road.endIntersection == node;
            float t = into ? 0.92f : 0.08f;
            Vector3 tangent = road.GetTangent(t) * (into ? 1f : -1f);
            tangent.y = 0f;
            return tangent.sqrMagnitude > 0.0001f ? tangent.normalized : Vector3.forward;
        }

        private static List<SplineRoad> BuildLoopContinuation(HashSet<SplineRoad> throughRoads, SplineRoad first, bool firstForward, SplineRoad second, int targetCount = 6)
        {
            var route = new List<SplineRoad> { first, second };
            RoadIntersection cursor = second.startIntersection == (firstForward ? first.endIntersection : first.startIntersection)
                ? second.endIntersection
                : second.startIntersection;
            SplineRoad prev = second;
            for (int step = 2; step < targetCount && cursor != null && cursor.connectedRoads != null; step++)
            {
                SplineRoad bestNext = null;
                float bestLen = -1f;
                foreach (var cand in cursor.connectedRoads)
                {
                    if (cand == null || cand == prev || !throughRoads.Contains(cand)) continue;
                    if (cand.GetTotalLength() > bestLen)
                    {
                        bestLen = cand.GetTotalLength();
                        bestNext = cand;
                    }
                }
                if (bestNext == null) break;
                route.Add(bestNext);
                cursor = bestNext.startIntersection == cursor ? bestNext.endIntersection : bestNext.startIntersection;
                prev = bestNext;
            }
            return route;
        }

        private NpcCarAgent SpawnScenarioNpc(JunctionHarness h, SplineRoad road, float distBeforeJunction, bool forwardTowardJunction,
            SplineRoad secondRoad, string name, Rigidbody playerRb = null, Collider[] playerColliders = null, float customMaxSpeed = -1f)
        {
            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(NpcPrefabPath);
            Assert.That(prefab, Is.Not.Null);

            float len = road.GetTotalLength();
            float clamped = Mathf.Clamp(distBeforeJunction, 4f, Mathf.Max(6f, len - 6f));
            float station = forwardTowardJunction ? (len - clamped) : clamped;
            float t = road.DistanceToT(station);
            Vector3 lanePos = road.GetLanePosition(t, forwardTowardJunction);
            Vector3 tangent = road.GetTangent(t) * (forwardTowardJunction ? 1f : -1f);
            tangent.y = 0f;
            Quaternion rot = tangent.sqrMagnitude > 0.001f ? Quaternion.LookRotation(tangent.normalized, Vector3.up) : Quaternion.identity;

            var go = UnityEngine.Object.Instantiate(prefab, lanePos + Vector3.up * 0.5f, rot);
            go.name = name;
            spawned.Add(go);

            var agent = go.GetComponent<NpcCarAgent>();
            Assert.That(agent, Is.Not.Null);
            if (customMaxSpeed > 0f) SetField(agent, "targetSpeed", customMaxSpeed);

            if (Physics.Raycast(lanePos + Vector3.up * 3f, Vector3.down, out RaycastHit hit, 8f, ~0, QueryTriggerInteraction.Ignore))
            {
                go.transform.position = new Vector3(lanePos.x, hit.point.y + agent.GetGroundClearanceOffset(), lanePos.z);
            }
            Physics.SyncTransforms();

            agent.InitializeOnRoad(road, t, forwardTowardJunction, false);
            InvokeMethod(agent, "SetDistrictPreviewGuard", true, h.spawner, playerRb);
            if (playerRb != null && playerColliders != null)
            {
                SetField(agent, "districtPreviewPlayerColliders", playerColliders);
            }

            if (secondRoad != null)
            {
                var route = BuildLoopContinuation(h.throughRoads, road, forwardTowardJunction, secondRoad, 6);
                var planned = (List<SplineRoad>)GetField(agent, "plannedRoute");
                planned.Clear();
                planned.AddRange(route);
            }

            var activeList = (List<GameObject>)GetField(h.spawner, "activeNpcs");
            activeList.Add(go);
            return agent;
        }

        private GameObject SpawnPlayerVehicle(JunctionHarness h, SplineRoad road, float stationFromStart, bool forward, out Rigidbody rb, out Collider[] cols)
        {
            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(PlayerPrefabPath);
            Assert.That(prefab, Is.Not.Null);
            float t = road.DistanceToT(Mathf.Clamp(stationFromStart, 2f, road.GetTotalLength() - 2f));
            Vector3 lanePos = road.GetLanePosition(t, forward);
            Vector3 tangent = road.GetTangent(t) * (forward ? 1f : -1f);
            tangent.y = 0f;
            Quaternion rot = Quaternion.LookRotation(tangent.normalized, Vector3.up);
            Vector3 pos = lanePos + Vector3.up * 0.4f;
            if (Physics.Raycast(lanePos + Vector3.up * 3f, Vector3.down, out RaycastHit hit, 8f, ~0, QueryTriggerInteraction.Ignore))
                pos.y = hit.point.y + 0.12f;

            var go = UnityEngine.Object.Instantiate(prefab, pos, rot);
            go.name = "ScenarioPlayerMinivan";
            spawned.Add(go);
            rb = go.GetComponent<Rigidbody>();
            cols = go.GetComponentsInChildren<Collider>(true);
            var ctrl = go.GetComponent<CarController>();
            if (ctrl != null) ctrl.EnableDistrictPreviewDriving();
            Physics.SyncTransforms();
            return go;
        }

        private static ScenarioMetric CollectMetrics(string name, JunctionHarness h, float simSeconds, List<NpcCarAgent> agents, bool passed, string notes)
        {
            float sumWait = 0f, maxWait = 0f, maxStop = 0f, totalMoved = 0f;
            var rejectSet = new HashSet<string>();
            foreach (var a in agents)
            {
                if (a == null) continue;
                sumWait += a.DistrictPreviewJunctionWaitSeconds;
                maxWait = Mathf.Max(maxWait, a.DistrictPreviewJunctionWaitSeconds);
                maxStop = Mathf.Max(maxStop, a.DistrictPreviewLongestStopSeconds);
                totalMoved += a.DistrictPreviewMovedMeters;
                var rej = GetField(a, "previewLastAdmissionReject") as string;
                if (!string.IsNullOrEmpty(rej)) rejectSet.Add(rej);
                var status = GetField(a, "previewConnectorStatus") as string;
                if (!string.IsNullOrEmpty(status)) rejectSet.Add("conn:" + status);
            }
            float avgWait = agents.Count > 0 ? sumWait / agents.Count : 0f;
            double avgPlan = NpcCarAgent.DistrictPreviewJunctionPlanSamples > 0
                ? NpcCarAgent.DistrictPreviewJunctionPlanTotalMs / NpcCarAgent.DistrictPreviewJunctionPlanSamples
                : 0d;

            var m = new ScenarioMetric
            {
                scenario = name,
                passed = passed,
                simSeconds = simSeconds,
                junctionName = h.junction != null ? h.junction.name : "",
                npcCount = agents.Count,
                npcContacts = NpcCarAgent.DistrictPreviewNpcContacts,
                playerContacts = NpcCarAgent.DistrictPreviewPlayerContacts,
                connectorCompletions = NpcCarAgent.DistrictPreviewConnectorCompletions,
                sequentialGrants = NpcCarAgent.DistrictPreviewSequentialGrants,
                sequentialRejects = NpcCarAgent.DistrictPreviewSequentialRejects,
                avgJunctionWaitSec = avgWait,
                maxJunctionWaitSec = maxWait,
                maxStopSec = maxStop,
                totalMovedMeters = totalMoved,
                avgJunctionPlanMs = (float)avgPlan,
                maxJunctionPlanMs = (float)NpcCarAgent.DistrictPreviewJunctionPlanMaxMs,
                lastRejectReasons = rejectSet.Count > 0 ? string.Join(" | ", rejectSet) : "none",
                notes = notes
            };
            RecordedMetrics.Add(m);
            return m;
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
                if (m.GetParameters().Length == args.Length) return m.Invoke(obj, args);
            }
            throw new MissingMethodException(obj.GetType().FullName, name);
        }

        [UnityTest]
        public IEnumerator Scenario1_SameDirectionSequentialPlatoon()
        {
            var h = SetupHarness(minStraightLen: 60f);
            var leader = SpawnScenarioNpc(h, h.incoming, 20f, h.incomingForward, h.outgoing, "SeqLeader");
            var follower = SpawnScenarioNpc(h, h.incoming, 33f, h.incomingForward, h.outgoing, "SeqFollower");
            var agents = new List<NpcCarAgent> { leader, follower };

            float elapsed = 0f;
            while (elapsed < 12f)
            {
                yield return new WaitForFixedUpdate();
                elapsed += Time.fixedDeltaTime;
                if (leader.DistrictPreviewRoadChangesCount >= 1 && follower.DistrictPreviewRoadChangesCount >= 1 &&
                    elapsed > 4f)
                    break;
            }

            bool ok = NpcCarAgent.DistrictPreviewNpcContacts == 0 &&
                      leader.DistrictPreviewRoadChangesCount >= 1 &&
                      follower.DistrictPreviewRoadChangesCount >= 1 &&
                      NpcCarAgent.DistrictPreviewSequentialGrants >= 1;
            var m = CollectMetrics(nameof(Scenario1_SameDirectionSequentialPlatoon), h, elapsed, agents, ok,
                $"LeaderChanges={leader.DistrictPreviewRoadChangesCount}, FollowerChanges={follower.DistrictPreviewRoadChangesCount}");
            Assert.That(m.npcContacts, Is.EqualTo(0), "Zero NPC contacts required");
            Assert.That(leader.DistrictPreviewRoadChangesCount, Is.GreaterThanOrEqualTo(1), "Leader must cross junction");
            Assert.That(follower.DistrictPreviewRoadChangesCount, Is.GreaterThanOrEqualTo(1), "Follower must cross junction");
            Assert.That(m.sequentialGrants, Is.GreaterThanOrEqualTo(1), "Expected >= 1 same-direction sequential admission grant");
        }

        [UnityTest]
        public IEnumerator Scenario2_OpposingSimultaneousCrossing()
        {
            var h = SetupHarness(minStraightLen: 55f);
            // Opposite stream enters junction via outgoing road in reverse, aiming onto incoming road
            var carA = SpawnScenarioNpc(h, h.incoming, 22f, h.incomingForward, h.outgoing, "OpposingA");
            var carB = SpawnScenarioNpc(h, h.outgoing, 22f, !h.outgoingForward, h.incoming, "OpposingB");
            var agents = new List<NpcCarAgent> { carA, carB };

            float elapsed = 0f;
            while (elapsed < 11f)
            {
                yield return new WaitForFixedUpdate();
                elapsed += Time.fixedDeltaTime;
                if (carA.DistrictPreviewRoadChangesCount >= 1 && carB.DistrictPreviewRoadChangesCount >= 1)
                    break;
            }

            bool ok = NpcCarAgent.DistrictPreviewNpcContacts == 0 &&
                      carA.DistrictPreviewRoadChangesCount >= 1 &&
                      carB.DistrictPreviewRoadChangesCount >= 1;
            var m = CollectMetrics(nameof(Scenario2_OpposingSimultaneousCrossing), h, elapsed, agents, ok,
                $"CarAChanges={carA.DistrictPreviewRoadChangesCount}, CarBChanges={carB.DistrictPreviewRoadChangesCount}");
            Assert.That(m.npcContacts, Is.EqualTo(0), "Zero NPC contacts required");
            Assert.That(carA.DistrictPreviewRoadChangesCount, Is.GreaterThanOrEqualTo(1));
            Assert.That(carB.DistrictPreviewRoadChangesCount, Is.GreaterThanOrEqualTo(1));
        }

        [UnityTest]
        public IEnumerator Scenario3_ConflictingTurnsMutualExclusion()
        {
            var h = SetupHarness(minStraightLen: 55f, minSideLen: 35f);
            // CarA turns incoming -> sideRoad; CarB turns sideRoad -> incoming (paths cross)
            var carA = SpawnScenarioNpc(h, h.incoming, 20f, h.incomingForward, h.sideRoad, "TurnConflictA");
            var carB = SpawnScenarioNpc(h, h.sideRoad, 20f, h.sideForwardIntoJunction, h.incoming, "TurnConflictB");
            var agents = new List<NpcCarAgent> { carA, carB };

            float elapsed = 0f;
            while (elapsed < 22f)
            {
                yield return new WaitForFixedUpdate();
                elapsed += Time.fixedDeltaTime;
                if (carA.DistrictPreviewRoadChangesCount >= 1 && carB.DistrictPreviewRoadChangesCount >= 1)
                    break;
            }

            bool ok = NpcCarAgent.DistrictPreviewNpcContacts == 0 &&
                      carA.DistrictPreviewRoadChangesCount >= 1 &&
                      carB.DistrictPreviewRoadChangesCount >= 1;
            var m = CollectMetrics(nameof(Scenario3_ConflictingTurnsMutualExclusion), h, elapsed, agents, ok,
                $"CarAChanges={carA.DistrictPreviewRoadChangesCount}, CarBChanges={carB.DistrictPreviewRoadChangesCount}");
            Assert.That(m.npcContacts, Is.EqualTo(0), "Zero NPC contacts required");
            Assert.That(carA.DistrictPreviewRoadChangesCount, Is.GreaterThanOrEqualTo(1), "Conflicting turn A stalled/deadlocked");
            Assert.That(carB.DistrictPreviewRoadChangesCount, Is.GreaterThanOrEqualTo(1), "Conflicting turn B stalled/deadlocked");
        }

        [UnityTest]
        public IEnumerator Scenario4_ExitLaneBlockage()
        {
            var h = SetupHarness(minStraightLen: 55f);
            float outLen = h.outgoing.GetTotalLength();
            // Place Blocker 8m past junction on outgoing road, initially stopped via terminal hold / maxSpeed 0
            float blockerDistBeforeFarEnd = h.outgoingForward ? (outLen - 8f) : 8f;
            var blocker = SpawnScenarioNpc(h, h.outgoing, blockerDistBeforeFarEnd, h.outgoingForward, null, "ExitBlocker", customMaxSpeed: 0.01f);
            SetField(blocker, "isWaitingForTurnaround", true);
            var approacher = SpawnScenarioNpc(h, h.incoming, 22f, h.incomingForward, h.outgoing, "BlockedApproacher");
            var agents = new List<NpcCarAgent> { blocker, approacher };

            // Phase A (4s): Blocker stays stopped near exit -> Approacher must wait safely on incoming road
            float elapsed = 0f;
            while (elapsed < 4.5f)
            {
                yield return new WaitForFixedUpdate();
                elapsed += Time.fixedDeltaTime;
            }
            int changesWhileBlocked = approacher.DistrictPreviewRoadChangesCount;
            bool blockedPassed = NpcCarAgent.DistrictPreviewNpcContacts == 0 && changesWhileBlocked == 0;

            // Phase B (up to 16s): Blocker clears naturally by driving forward on native WheelColliders
            SetField(blocker, "isWaitingForTurnaround", false);
            SetField(blocker, "targetSpeed", 45f);
            while (elapsed < 21f)
            {
                yield return new WaitForFixedUpdate();
                elapsed += Time.fixedDeltaTime;
                if (approacher.DistrictPreviewRoadChangesCount >= 1) break;
            }

            bool ok = blockedPassed && NpcCarAgent.DistrictPreviewNpcContacts == 0 && approacher.DistrictPreviewRoadChangesCount >= 1;
            var m = CollectMetrics(nameof(Scenario4_ExitLaneBlockage), h, elapsed, agents, ok,
                $"ChangesWhileBlocked={changesWhileBlocked}, FinalChanges={approacher.DistrictPreviewRoadChangesCount}, BlockerMoved={blocker.DistrictPreviewMovedMeters:F1}");
            Assert.That(m.npcContacts, Is.EqualTo(0));
            Assert.That(changesWhileBlocked, Is.EqualTo(0), "Approacher must not enter junction while exit lane is blocked");
            Assert.That(approacher.DistrictPreviewRoadChangesCount, Is.GreaterThanOrEqualTo(1), "Approacher should proceed once exit clears");
        }

        [UnityTest]
        public IEnumerator Scenario5_SuddenLeadStop()
        {
            var h = SetupHarness(minStraightLen: 60f);
            var leader = SpawnScenarioNpc(h, h.incoming, 18f, h.incomingForward, h.outgoing, "SuddenStopLeader");
            var follower = SpawnScenarioNpc(h, h.incoming, 34f, h.incomingForward, h.outgoing, "SuddenStopFollower");
            var agents = new List<NpcCarAgent> { leader, follower };

            bool triggeredBrake = false;
            float elapsed = 0f;
            float minGap = float.PositiveInfinity;

            while (elapsed < 10f)
            {
                yield return new WaitForFixedUpdate();
                elapsed += Time.fixedDeltaTime;

                if (!triggeredBrake && leader.DistrictPreviewRoadChangesCount >= 1 && leader.DistrictPreviewMovedMeters > 22f)
                {
                    triggeredBrake = true;
                    SetField(leader, "targetSpeed", 0.01f);
                    SetField(leader, "isWaitingForTurnaround", true);
                }

                float d = Vector3.Distance(leader.transform.position, follower.transform.position);
                minGap = Mathf.Min(minGap, d);
            }

            bool ok = triggeredBrake && NpcCarAgent.DistrictPreviewNpcContacts == 0 && minGap > 3.5f;
            var m = CollectMetrics(nameof(Scenario5_SuddenLeadStop), h, elapsed, agents, ok,
                $"TriggeredBrake={triggeredBrake}, MinCenterGapM={minGap:F2}");
            Assert.That(triggeredBrake, Is.True, "Leader must reach outgoing leg to trigger sudden brake");
            Assert.That(m.npcContacts, Is.EqualTo(0), "Follower must brake without contacting suddenly stopped leader");
        }

        [UnityTest]
        public IEnumerator Scenario6_PlayerCutIn()
        {
            var playerGo = null as GameObject;
            var hTemp = SetupHarness(minStraightLen: 55f);
            float outLen = hTemp.outgoing.GetTotalLength();
            float playerStartStation = hTemp.outgoingForward ? 10f : outLen - 10f;
            playerGo = SpawnPlayerVehicle(hTemp, hTemp.outgoing, playerStartStation, hTemp.outgoingForward, out Rigidbody playerRb, out Collider[] playerCols);
            var playerCtrl = playerGo.GetComponent<CarController>();

            // Wire player reference on spawner + NPC
            typeof(NpcSpawner).GetField("playerTransform", NonPublicInstance).SetValue(hTemp.spawner, playerGo.transform);
            var npc = SpawnScenarioNpc(hTemp, hTemp.incoming, 24f, hTemp.incomingForward, hTemp.outgoing, "CutInYieldNpc", playerRb, playerCols);
            var agents = new List<NpcCarAgent> { npc };

            float elapsed = 0f;
            float minPlayerGap = float.PositiveInfinity;
            while (elapsed < 7.5f)
            {
                yield return new WaitForFixedUpdate();
                elapsed += Time.fixedDeltaTime;
                minPlayerGap = Mathf.Min(minPlayerGap, Vector3.Distance(playerRb.position, npc.transform.position));
            }
            _ = playerCtrl;

            bool ok = NpcCarAgent.DistrictPreviewPlayerContacts == 0 && NpcCarAgent.DistrictPreviewNpcContacts == 0 && minPlayerGap > 3.5f;
            var m = CollectMetrics(nameof(Scenario6_PlayerCutIn), hTemp, elapsed, agents, ok,
                $"MinPlayerGapM={minPlayerGap:F2}, NpcWaitSec={npc.DistrictPreviewJunctionWaitSeconds:F2}");
            Assert.That(m.playerContacts, Is.EqualTo(0), "NPC must not contact cut-in player vehicle");
            Assert.That(m.npcContacts, Is.EqualTo(0));
            _ = playerGo;
        }

        [UnityTest]
        public IEnumerator Scenario7_RearApproach()
        {
            var h = SetupHarness(minStraightLen: 60f);
            var slowLead = SpawnScenarioNpc(h, h.incoming, 18f, h.incomingForward, h.outgoing, "SlowApproachLead", customMaxSpeed: 0.01f);
            SetField(slowLead, "isWaitingForTurnaround", true);
            var fastRear = SpawnScenarioNpc(h, h.incoming, 48f, h.incomingForward, h.outgoing, "FastRearNpc", customMaxSpeed: 30f);
            var agents = new List<NpcCarAgent> { slowLead, fastRear };

            float elapsed = 0f;
            float minGap = float.PositiveInfinity;
            var rearRb = fastRear.GetComponent<Rigidbody>();
            while (elapsed < 12f)
            {
                yield return new WaitForFixedUpdate();
                elapsed += Time.fixedDeltaTime;
                minGap = Mathf.Min(minGap, Vector3.Distance(slowLead.transform.position, fastRear.transform.position));
                if (elapsed > 3f && fastRear.DistrictPreviewMovedMeters > 10f && rearRb.linearVelocity.magnitude < 0.4f)
                    break;
            }

            float finalRearSpeed = rearRb.linearVelocity.magnitude;
            bool ok = NpcCarAgent.DistrictPreviewNpcContacts == 0 && fastRear.DistrictPreviewMovedMeters > 10f && finalRearSpeed < 1.0f && minGap > 4.0f;
            var m = CollectMetrics(nameof(Scenario7_RearApproach), h, elapsed, agents, ok,
                $"RearMovedM={fastRear.DistrictPreviewMovedMeters:F1}, FinalSpeedMps={finalRearSpeed:F2}, MinGapM={minGap:F2}");
            Assert.That(m.npcContacts, Is.EqualTo(0), "Rear-approaching vehicle must brake safely behind stopped vehicle");
            Assert.That(fastRear.DistrictPreviewMovedMeters, Is.GreaterThan(10f));
            Assert.That(finalRearSpeed, Is.LessThan(1.0f));
        }
    }
}
#endif

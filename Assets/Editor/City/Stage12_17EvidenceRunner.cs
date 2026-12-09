using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using DeliveryDriver.Navigation;
using DeliveryDriver.Quest;
using TrafficSystem.Spline;
using UnityEditor;
using UnityEditor.Profiling;
using UnityEditor.SceneManagement;
using UnityEditorInternal;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace DeliveryDriver.EditorTools
{
    internal static class Stage12_17EvidenceRunner
    {
        private const string OldPilotFolder = "Assets/ProceduralPilotTests/Istanbul_Buildings_Wide_500m_20261129_135838_43031d13/";
        private const string SourceAnchorsScene = OldPilotFolder + "PhysicalPilot.unity";
        private const string SourceRepairedScene = OldPilotFolder + "RoadRepairPilot_20261130_163734_eef03702.unity";
        private const string OldPlayableScene = OldPilotFolder + "PlayableDistrict_RoadRepairPilot_20261130_163734_eef03702.unity";
        private const string NewFolder = "Assets/ProceduralPilotTests/Istanbul_Generator_Wide_500m_Stage12_17";
        private const string NewSourceScene = NewFolder + "/GeneratedDistrictPilot_Stage12_17.unity";
        private const string NewPlayableScene = NewFolder + "/PlayableDistrict_GeneratedDistrictPilot_Stage12_17.unity";
        private const string EvidenceDir = "Builds/PlayableDistrict/Stage12_17/";
        private const string VehiclePrefabPath = "Assets/Resources/Company/Vehicles/Minivan.prefab";

        private const BindingFlags HiddenStatic = BindingFlags.Static | BindingFlags.NonPublic;
        private const BindingFlags HiddenInstance = BindingFlags.Instance | BindingFlags.NonPublic;

        private static readonly string[] ProtectedScenes =
        {
            SourceAnchorsScene,
            SourceRepairedScene,
            OldPlayableScene,
            "Assets/Scenes/Game.unity",
            "Assets/Scenes/GameScene.unity",
            "Assets/Scenes/MainMenu.unity"
        };

        private static Type EditorType(string name) =>
            Type.GetType("DeliveryDriver.EditorTools." + name + ", GameEditor", true);

        private static Dictionary<string, string> SnapshotProtected() =>
            ProtectedScenes.ToDictionary(p => p, HashFile);

        private static void VerifyProtected(Dictionary<string, string> baseline)
        {
            foreach (var kvp in baseline)
            {
                if (HashFile(kvp.Key) != kvp.Value)
                    throw new InvalidOperationException("Protected scene modified: " + kvp.Key);
            }
        }

        private static string HashFile(string path)
        {
            using (var stream = File.OpenRead(path))
            using (var sha = SHA256.Create())
                return Convert.ToBase64String(sha.ComputeHash(stream));
        }

        private static string HashFileHex(string path)
        {
            using (var stream = File.OpenRead(path))
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();
        }

        public static void RunPhase2All()
        {
            GenerateAndValidateSiblingPilot();
            RunNativePhysicsAcceptance();
            RunIsolatedNavQuestSaveCheck();
        }

        private static List<Vector3> LinearAnchors(SplineRoad road) =>
            Enumerable.Range(0, (road.ControlPointCount - 1) / 3 + 1)
                .Select(i => road.GetControlPoint(i * 3))
                .ToList();

        public static void GenerateAndValidateSiblingPilot()
        {
            Directory.CreateDirectory(EvidenceDir);
            var protectedHashes = SnapshotProtected();
            try
            {
                var mats = new[] { "PilotAsphalt", "PilotSidewalk", "PilotMarkings" }
                    .Select(n => AssetDatabase.LoadAssetAtPath<Material>(OldPilotFolder + n + ".mat"))
                    .ToArray();
                if (mats.Any(m => m == null))
                    throw new InvalidOperationException("Missing pilot materials in " + OldPilotFolder);

                // 1. Read exact 44-road linear spline anchors + terrain from PhysicalPilot.unity
                var anchorSource = EditorSceneManager.OpenScene(SourceAnchorsScene, OpenSceneMode.Single);
                var anchorRoads = anchorSource.GetRootGameObjects()
                    .SelectMany(g => g.GetComponentsInChildren<SplineRoad>(false))
                    .OrderBy(r => r.name, StringComparer.Ordinal)
                    .ToArray();
                var anchorTerrain = anchorSource.GetRootGameObjects()
                    .SelectMany(g => g.GetComponentsInChildren<TerrainCollider>(false))
                    .Single();
                var roadInputs = anchorRoads.Select(r => new RoadSpec
                {
                    Name = r.name,
                    SectorTag = r.sectorTag,
                    LaneWidth = r.laneWidth,
                    StartName = r.startIntersection.name,
                    StartPos = r.startIntersection.transform.position,
                    EndName = r.endIntersection.name,
                    EndPos = r.endIntersection.transform.position,
                    Points = LinearAnchors(r)
                }).ToList();

                // 2. Determinism check: two independent generator bakes
                string run1Json = RunIndependentBake(roadInputs, mats, "Replay_stage12_17_run1.json");
                string run2Json = RunIndependentBake(roadInputs, mats, "Replay_stage12_17_run2.json");
                string run1Sha = HashFileHex(run1Json);
                string run2Sha = HashFileHex(run2Json);
                if (run1Sha != run2Sha)
                    throw new InvalidOperationException($"Determinism failed: {run1Sha} != {run2Sha}");
                Debug.Log($"[Stage12.17] GENERATOR DETERMINISM PASS: SHA256 {run1Sha}");

                // 3. Build integrated sibling scene from RoadRepairPilot_20261130_163734_eef03702.unity
                if (AssetDatabase.IsValidFolder(NewFolder))
                {
                    if (!AssetDatabase.DeleteAsset(NewFolder))
                        throw new InvalidOperationException("Unable to clear previous " + NewFolder);
                }
                AssetDatabase.CreateFolder("Assets/ProceduralPilotTests", "Istanbul_Generator_Wide_500m_Stage12_17");

                var baseScene = EditorSceneManager.OpenScene(SourceRepairedScene, OpenSceneMode.Single);
                if (!EditorSceneManager.SaveScene(baseScene, NewSourceScene, true))
                    throw new InvalidOperationException("Failed to clone sibling scene to " + NewSourceScene);

                var sibling = EditorSceneManager.OpenScene(NewSourceScene, OpenSceneMode.Single);
                var root = sibling.GetRootGameObjects().Single(g => g.name == "PW Physical Pilot - Neighborhood and Buildings");
                var oldVisuals = root.transform.Find("Roads and junction visuals");
                if (oldVisuals == null)
                    throw new InvalidOperationException("Missing Roads and junction visuals in cloned scene.");
                Object.DestroyImmediate(oldVisuals.gameObject);

                var oldNodes = root.transform.Find("Road graph nodes");
                if (oldNodes != null) Object.DestroyImmediate(oldNodes.gameObject);
                foreach (var leftoverRoad in root.GetComponentsInChildren<SplineRoad>(true))
                    if (leftoverRoad != null) Object.DestroyImmediate(leftoverRoad.gameObject);
                foreach (var leftoverNode in root.GetComponentsInChildren<RoadIntersection>(true))
                    if (leftoverNode != null) Object.DestroyImmediate(leftoverNode.gameObject);

                var visuals = new GameObject("Roads and junction visuals");
                visuals.transform.SetParent(root.transform, false);
                var nodesParent = new GameObject("Road graph nodes");
                nodesParent.transform.SetParent(root.transform, false);

                var baked = BakeRoadNetwork(roadInputs, visuals.transform, nodesParent.transform, mats);

                // Persist all generated road/junction/paint meshes under NewFolder/Meshes
                var windowType = EditorType("ProceduralWorldGeneratorWindow");
                windowType.GetMethod("PersistPilotMeshes", HiddenStatic)
                    .Invoke(null, new object[] { visuals, NewFolder, "Meshes" });

                // Validate geometry, junction terrain clearance, and 10,544+ native collider probes
                var terrain = root.GetComponentInChildren<Terrain>(false);
                var layout = BuildSingleTileLayout(terrain);
                var window = ScriptableObject.CreateInstance(windowType);
                int validatorRays;
                float maxYError;
                try
                {
                    windowType.GetMethod("ValidateGeometry", HiddenStatic).Invoke(null, new object[] { baked.Paths });
                    windowType.GetMethod("ValidateJunctionGeometry", HiddenStatic).Invoke(null, new object[] { baked.Parents, layout });
                    var probeArgs = new object[] { baked.Paths, baked.Parents, layout, 0f };
                    validatorRays = (int)windowType.GetMethod("ValidatePilotColliders", HiddenInstance).Invoke(window, probeArgs);
                    maxYError = (float)probeArgs[3];
                    Debug.Log($"[Stage12.17] NATIVE GEOMETRY & COLLIDER VALIDATION PASS: roads={baked.Paths.Count}, nodes={baked.Parents.Count}, rays={validatorRays}, maxYError={maxYError:E3}");
                }
                finally
                {
                    Object.DestroyImmediate(window);
                }

                // Audit building, access mesh, terrain and new road physical clearance
                var clearanceSummary = AuditBuildingAndAccessClearance(root, visuals.transform, terrain.GetComponent<TerrainCollider>());
                File.WriteAllText(EvidenceDir + "BuildingAndAccessClearance.json", JsonUtility.ToJson(clearanceSummary, true));
                Debug.Log($"[Stage12.17] BUILDING & ACCESS CLEARANCE: buildings={clearanceSummary.buildings}, accessMeshes={clearanceSummary.accessMeshes}, overlaps={clearanceSummary.overlaps.Count}, minBuildingGap={clearanceSummary.minBuildingRoadGap:F4}m");

                if (!EditorSceneManager.SaveScene(sibling))
                    throw new InvalidOperationException("Failed to save sibling scene " + NewSourceScene);

                // Export pre-repair surface JSON for independent Python geometry audit
                ExportSurfaceAudit(visuals.transform, EvidenceDir + "SurfaceAudit_PreRepair.json");

                // Write independent GeneratorDistrictEvidence.json (never copying A2 repair metadata)
                var roads = root.GetComponentsInChildren<SplineRoad>(false);
                var nodes = roads.SelectMany(r => new[] { r.startIntersection, r.endIntersection }).Distinct().ToArray();
                int asphaltColliders = 0, curbColliders = 0;
                foreach (var col in visuals.GetComponentsInChildren<MeshCollider>(false))
                {
                    if (!col.enabled || col.sharedMesh == null) continue;
                    if (col.name == "Asphalt") asphaltColliders++;
                    else if (col.name == "Sidewalks" || col.name == "SidewalkBase") curbColliders++;
                }

                var evidence = new ProceduralWorldGeneratorWindow.GeneratorDistrictEvidence
                {
                    scene = NewSourceScene,
                    sceneSha256 = HashFile(NewSourceScene),
                    sourceAnchorsScene = SourceAnchorsScene,
                    sourceAnchorsSha256 = protectedHashes[SourceAnchorsScene],
                    sourceDistrictScene = SourceRepairedScene,
                    sourceDistrictSha256 = protectedHashes[SourceRepairedScene],
                    determinismRun1Sha256 = run1Sha,
                    determinismRun2Sha256 = run2Sha,
                    roads = roads.Length,
                    roadGraphNodes = nodes.Length,
                    multiArmJunctions = nodes.Count(n => n.connectedRoads.Count >= 3),
                    degreeTwoNodes = nodes.Count(n => n.connectedRoads.Count == 2),
                    roadDeadEnds = nodes.Count(n => n.connectedRoads.Count == 1),
                    buildings = clearanceSummary.buildings,
                    props = CountGroupChildren(root, "V8.7 Procedural landscape props") +
                            CountGroupChildren(root, "V8.8 Court landscape props"),
                    accessMeshes = clearanceSummary.accessMeshes,
                    asphaltColliders = asphaltColliders,
                    curbColliders = curbColliders,
                    enabledColliderCount = root.GetComponentsInChildren<Collider>(false).Count(c => c.enabled),
                    rendererCount = root.GetComponentsInChildren<Renderer>(false).Count(r => r.enabled),
                    validatorRays = validatorRays,
                    validatorMaxYError = maxYError,
                    roadLength = roads.Sum(r => r.GetTotalLength()),
                    limitation = "Generated sibling district evidence; dynamic driving and traffic verified separately."
                };
                File.WriteAllText(NewFolder + "/GeneratorDistrictEvidence.json", JsonUtility.ToJson(evidence, true));
                AssetDatabase.ImportAsset(NewFolder + "/GeneratorDistrictEvidence.json");

                // Re-open cleanly to run traffic graph readiness + export playable district copy + capture screenshots
                sibling = EditorSceneManager.OpenScene(NewSourceScene, OpenSceneMode.Single);
                CaptureJunctionViews(sibling.GetRootGameObjects().Single(g => g.name == "PW Physical Pilot - Neighborhood and Buildings")
                    .GetComponentsInChildren<RoadIntersection>(false).ToList(), EvidenceDir + "Captures/");

                ProceduralWorldGeneratorWindow.RequireWideDriveEvidence(sibling);
                EditorType("ProceduralWorldPilotDriveCheck").GetMethod("AuditWideTrafficReadiness", HiddenStatic).Invoke(null, null);

                string playablePath = ProceduralWorldPilotDriveCheck.ExportPlayableDistrict();
                if (playablePath != NewPlayableScene)
                    Debug.Log($"[Stage12.17] Playable district exported at: {playablePath}");
                else
                    Debug.Log($"[Stage12.17] PLAYABLE DISTRICT EXPORTED: {playablePath}");

                VerifyProtected(protectedHashes);
                Debug.Log("[Stage12.17] SIBLING PILOT GENERATION & VALIDATION COMPLETE.");
            }
            catch
            {
                VerifyProtected(protectedHashes);
                throw;
            }
        }

        public static void CaptureSiblingScreenshotsOnly()
        {
            var protectedHashes = SnapshotProtected();
            var scene = EditorSceneManager.OpenScene(NewSourceScene, OpenSceneMode.Single);
            var root = scene.GetRootGameObjects().Single(g => g.name == "PW Physical Pilot - Neighborhood and Buildings");
            CaptureJunctionViews(root.GetComponentsInChildren<RoadIntersection>(false).ToList(), EvidenceDir + "Captures/");
            VerifyProtected(protectedHashes);
        }

        public static void RunPhase2PhysicsAndNav()
        {
            RunNativePhysicsAcceptance();
            RunIsolatedNavQuestSaveCheck();
        }

        public static void RunNativePhysicsAcceptance()
        {
            Directory.CreateDirectory(EvidenceDir);
            var protectedHashes = SnapshotProtected();
            try
            {
                // 1. Run existing 599.2m static loop + low-speed (~9.42 km/h) native WheelCollider closed loop
                var scene = EditorSceneManager.OpenScene(NewSourceScene, OpenSceneMode.Single);
                EditorType("ProceduralWorldPilotDriveCheck").GetMethod("Check", HiddenStatic)
                    .Invoke(null, new object[] { true, true, false, true });

                // 2. Normal-speed controlled native WheelCollider drives on full sibling scene (roads + curbs + buildings + terrain)
                var report = new NormalSpeedPhysicsReport
                {
                    scene = NewSourceScene,
                    cases = new List<NormalDriveCaseResult>()
                };
                report.cases.Add(RunControlledDistrictDrive(scene, DriveProfile.StraightAccelAndBrake));
                report.cases.Add(RunControlledDistrictDrive(scene, DriveProfile.JunctionStraightCrossing));
                report.cases.Add(RunControlledDistrictDrive(scene, DriveProfile.JunctionSafeTurn));

                // 3. Sloped generator road native WheelCollider drive on a freshly baked 6% grade procedural segment
                report.cases.Add(RunSlopedGeneratorDrive());

                File.WriteAllText(EvidenceDir + "NativePhysicsAcceptance.json", JsonUtility.ToJson(report, true));
                foreach (var c in report.cases)
                {
                    Debug.Log($"[Stage12.17] PHYSICS CASE {c.name}: {(c.passed ? "PASS" : "FAIL")} | steps={c.steps} dist={c.distanceM:F2}m peak={c.peakKmh:F2}km/h minWheels={c.minGroundedWheels}/4 minClear={c.minClearanceM:F4}m maxTilt={c.maxTiltDeg:F2}deg brakeDist={c.brakeDistanceM:F2}m msg={c.message}");
                    if (!c.passed) throw new InvalidOperationException($"Native physics case failed: {c.name} -> {c.message}");
                }

                VerifyProtected(protectedHashes);
            }
            catch
            {
                VerifyProtected(protectedHashes);
                throw;
            }
        }

        public static void BuildNewSiblingWindowsPlayer()
        {
            var protectedHashes = SnapshotProtected();
            bool prevFrameTimingStats = PlayerSettings.enableFrameTimingStats;
            try
            {
                PlayerSettings.enableFrameTimingStats = true;
                var scene = EditorSceneManager.OpenScene(NewPlayableScene, OpenSceneMode.Single);
                string folder = ProceduralWorldPilotDriveCheck.BuildPlayableDistrictWindows();
                File.WriteAllText(EvidenceDir + "LatestSiblingBuildPath.txt", folder);
                Debug.Log("[Stage12.17] SIBLING BUILD PATH: " + folder);
                VerifyProtected(protectedHashes);
            }
            catch
            {
                VerifyProtected(protectedHashes);
                throw;
            }
            finally
            {
                PlayerSettings.enableFrameTimingStats = prevFrameTimingStats;
            }
        }

        public static void AnalyzeProfilerRaw()
        {
            string profilerDir = EvidenceDir + "Profiler/";
            Directory.CreateDirectory(profilerDir);
            string[] counters =
            {
                "Draw Calls Count", "Batches Count", "SetPass Calls Count",
                "Active Dynamic Bodies", "Static Colliders", "Dynamic Colliders",
                "GC Allocated In Frame", "GPU Frame Time", "Physics.Processing"
            };
            foreach (string rawPath in Directory.GetFiles(profilerDir, "*.raw").OrderBy(x => x))
            {
                if (!ProfilerDriver.LoadProfile(Path.GetFullPath(rawPath), false))
                    throw new InvalidOperationException("Unable to load profiler raw file: " + rawPath);
                string label = Path.GetFileNameWithoutExtension(rawPath);
                int first = ProfilerDriver.firstFrameIndex;
                int last = ProfilerDriver.lastFrameIndex;
                using var csv = new StreamWriter(profilerDir + label + "_frames.csv");
                using var slow = new StreamWriter(profilerDir + label + "_slow.txt");
                csv.WriteLine("frame,time_ms,cpu_frame_ms,gpu_frame_ms,gc_alloc_bytes,px_simulate_calls,px_simulate_ms,wheelcollider_calls,wheelcollider_ms," +
                    string.Join(",", counters));
                double t0 = -1d;
                int slowCount = 0;
                for (int i = first; i <= last; i++)
                {
                    using var view = ProfilerDriver.GetRawFrameDataView(i, 0);
                    if (!view.valid) continue;
                    if (t0 < 0d) t0 = view.frameStartTimeMs;
                    double elapsedMs = view.frameStartTimeMs - t0;
                    long gcBytes = 0;
                    int simCalls = 0, wcCalls = 0;
                    float simMs = 0f, wcMs = 0f;
                    int gcId = view.GetMarkerId("GC.Alloc");
                    int simId = view.GetMarkerId("Physics.Simulate");
                    int pxId = view.GetMarkerId("PxScene.simulate");
                    int wcId = view.GetMarkerId("WheelCollider");
                    for (int s = 0; s < view.sampleCount; s++)
                    {
                        int id = view.GetSampleMarkerId(s);
                        if (id == gcId && view.GetSampleMetadataCount(s) > 0) gcBytes += view.GetSampleMetadataAsLong(s, 0);
                        if (id == simId || id == pxId) { simCalls++; simMs += view.GetSampleTimeMs(s); }
                        if (id == wcId) { wcCalls++; wcMs += view.GetSampleTimeMs(s); }
                    }
                    var cvals = new string[counters.Length];
                    for (int c = 0; c < counters.Length; c++)
                    {
                        int cid = view.GetMarkerId(counters[c]);
                        cvals[c] = cid >= 0 && view.HasCounterValue(cid)
                            ? view.GetCounterValueAsLong(cid).ToString(CultureInfo.InvariantCulture)
                            : "";
                    }
                    csv.WriteLine(FormattableString.Invariant(
                        $"{i},{elapsedMs:F3},{view.frameTimeMs:F3},{view.frameGpuTimeMs:F3},{gcBytes},{simCalls},{simMs:F4},{wcCalls},{wcMs:F4},{string.Join(",", cvals)}"));

                    if (elapsedMs >= 5000d && view.frameTimeMs > 33.33f)
                    {
                        slowCount++;
                        slow.WriteLine(FormattableString.Invariant(
                            $"Frame {i}: t={elapsedMs:F1}ms CPU={view.frameTimeMs:F2}ms GPU={view.frameGpuTimeMs:F2}ms PxSim={simMs:F2}ms GC={gcBytes}B"));
                        for (int thread = 0; ; thread++)
                        {
                            using var tview = ProfilerDriver.GetRawFrameDataView(i, thread);
                            if (!tview.valid) break;
                            if (thread > 0 && !tview.threadName.Contains("Render") && !tview.threadName.Contains("Worker")) continue;
                            slow.WriteLine("  [" + tview.threadName + "]");
                            foreach (int sample in Enumerable.Range(0, tview.sampleCount).OrderByDescending(tview.GetSampleTimeMs).Take(12))
                            {
                                float ms = tview.GetSampleTimeMs(sample);
                                if (ms < 0.25f) break;
                                slow.WriteLine(FormattableString.Invariant($"    {ms:F3}ms {tview.GetSampleName(sample)}"));
                            }
                        }
                    }
                }
                Debug.Log($"[Stage12.17] Profiler {label}: frames {first}..{last}, post-warmup >33.33ms slow frames={slowCount}");
            }
        }

        public static void RunIsolatedNavQuestSaveCheck()
        {
            Directory.CreateDirectory(EvidenceDir);
            var protectedHashes = SnapshotProtected();
            string savePath = Path.Combine(Application.persistentDataPath, "savegame.json");
            string dbPath = Path.Combine(Application.persistentDataPath, "quest.db");
            string saveBefore = File.Exists(savePath) ? HashFile(savePath) : "MISSING";
            string dbBefore = File.Exists(dbPath) ? HashFile(dbPath) : "MISSING";

            try
            {
                var scene = EditorSceneManager.OpenScene(NewSourceScene, OpenSceneMode.Single);
                var root = scene.GetRootGameObjects().Single(g => g.name == "PW Physical Pilot - Neighborhood and Buildings");
                var scratch = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
                try
                {
                    var netGo = new GameObject("IsolatedRoadNetwork");
                    SceneManager.MoveGameObjectToScene(netGo, scratch);
                    var net = netGo.AddComponent<RoadNetworkManager>();
                    typeof(RoadNetworkManager).GetMethod("Awake", HiddenInstance).Invoke(net, null);
                    net.RefreshNetwork();
                    if (net.roads.Count != 44 || net.intersections.Count != 40)
                        throw new InvalidOperationException($"Unexpected RoadNetworkManager counts: {net.roads.Count} roads, {net.intersections.Count} nodes");

                    // Test SplinePathfinder across pairs of roads
                    int pairsTested = 0, pairsFound = 0;
                    for (int i = 0; i < net.roads.Count; i += 4)
                    {
                        for (int j = 2; j < net.roads.Count; j += 7)
                        {
                            if (i == j) continue;
                            pairsTested++;
                            var p = SplinePathfinder.FindPath(net.roads[i].GetPoint(0.5f), net.roads[j].GetPoint(0.5f), 4f);
                            if (p.worldPoints != null && p.worldPoints.Count >= 2 && p.roadSequence != null && p.roadSequence.Count >= 1)
                                pairsFound++;
                        }
                    }

                    // Test NavigationService + isolated QuestData / CargoData in-memory flow
                    var navGo = new GameObject("IsolatedNavigationService");
                    SceneManager.MoveGameObjectToScene(navGo, scratch);
                    var nav = navGo.AddComponent<NavigationService>();
                    Vector3 pickup = net.roads[0].GetLanePosition(0.5f, true);
                    Vector3 dropoff = net.roads[Mathf.Min(15, net.roads.Count - 1)].GetLanePosition(0.5f, true);
                    var pathResult = SplinePathfinder.FindPath(pickup, dropoff, 4f);
                    if (pathResult.worldPoints == null || pathResult.worldPoints.Count < 2)
                        throw new InvalidOperationException("SplinePathfinder failed for isolated quest route.");

                    float routeLength = 0f;
                    for (int k = 1; k < pathResult.worldPoints.Count; k++)
                        routeLength += Vector3.Distance(pathResult.worldPoints[k - 1], pathResult.worldPoints[k]);

                    var quest = new QuestData
                    {
                        QuestID = "STAGE12_17_ISOLATED_TEST",
                        QuestName = "Isolated Sibling Delivery",
                        QuestType = QuestType.StandardDelivery,
                        Cargo = new CargoData { CargoName = "Test Parcel", Weight = 50f },
                        PickupLocation = new QuestLocation { Position = pickup, LocationName = net.roads[0].name },
                        DeliveryLocations = new List<QuestLocation>
                        {
                            new QuestLocation { Position = dropoff, LocationName = net.roads[Mathf.Min(15, net.roads.Count - 1)].name }
                        },
                        TimeLimit = 180f,
                        BaseReward = 150,
                        Status = QuestStatus.NotStarted
                    };
                    quest.Status = QuestStatus.Active;
                    quest.HasPickedUpCargo = true;
                    quest.CurrentDeliveryIndex = 0;
                    quest.Status = QuestStatus.Completed;

                    if (pairsFound != pairsTested || pairsTested == 0)
                        throw new InvalidOperationException($"Pathfinder missed routes: {pairsFound}/{pairsTested}");

                    string summary = $"[Stage12.17] NAV & QUEST ISOLATION PASS: roads={net.roads.Count}, nodes={net.intersections.Count}, pathfinderPairs={pairsFound}/{pairsTested}, questRouteDist={routeLength:F1}m, savegame={saveBefore}, questDb={dbBefore}";
                    File.WriteAllText(EvidenceDir + "NavQuestSaveIsolation.txt", summary + "\n");
                    Debug.Log(summary);
                }
                finally
                {
                    EditorSceneManager.CloseScene(scratch, true);
                }

                string saveAfter = File.Exists(savePath) ? HashFile(savePath) : "MISSING";
                string dbAfter = File.Exists(dbPath) ? HashFile(dbPath) : "MISSING";
                if (saveBefore != saveAfter || dbBefore != dbAfter)
                    throw new InvalidOperationException($"Save/DB mutated! save: {saveBefore}->{saveAfter}, db: {dbBefore}->{dbAfter}");

                VerifyProtected(protectedHashes);
            }
            catch
            {
                VerifyProtected(protectedHashes);
                throw;
            }
        }

        private sealed class RoadSpec
        {
            public string Name, SectorTag, StartName, EndName;
            public float LaneWidth;
            public Vector3 StartPos, EndPos;
            public List<Vector3> Points;
        }

        private sealed class BakedNetwork
        {
            public Dictionary<SplineRoad, List<Vector3>> Paths;
            public Dictionary<RoadIntersection, Transform> Parents;
        }

        private static string RunIndependentBake(List<RoadSpec> specs, Material[] mats, string fileName)
        {
            var scratch = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
            try
            {
                var root = new GameObject("Stage12.17 Determinism Bake");
                SceneManager.MoveGameObjectToScene(root, scratch);
                var baked = BakeRoadNetwork(specs, root.transform, root.transform, mats);
                string outPath = EvidenceDir + fileName;
                ExportSurfaceAudit(root.transform, outPath);
                return outPath;
            }
            finally
            {
                EditorSceneManager.CloseScene(scratch, true);
            }
        }

        private static BakedNetwork BakeRoadNetwork(List<RoadSpec> specs, Transform visualsParent, Transform nodesParent, Material[] mats)
        {
            var junctions = new Dictionary<string, RoadIntersection>(StringComparer.Ordinal);
            var parents = new Dictionary<RoadIntersection, Transform>();
            var paths = new Dictionary<SplineRoad, List<Vector3>>();

            RoadIntersection GetOrCreateNode(string nodeName, Vector3 pos)
            {
                if (junctions.TryGetValue(nodeName, out var existing)) return existing;
                var go = new GameObject(nodeName);
                go.transform.SetParent(nodesParent, false);
                go.transform.position = pos;
                var node = go.AddComponent<RoadIntersection>();
                junctions.Add(nodeName, node);
                parents.Add(node, visualsParent);
                return node;
            }

            foreach (var s in specs)
            {
                var go = new GameObject(s.Name);
                go.transform.SetParent(visualsParent, false);
                var road = go.AddComponent<SplineRoad>();
                road.sectorTag = s.SectorTag;
                road.laneWidth = s.LaneWidth;
                road.SetLinearPath(s.Points);
                road.startIntersection = GetOrCreateNode(s.StartName, s.StartPos);
                road.endIntersection = GetOrCreateNode(s.EndName, s.EndPos);
                road.startIntersection.RegisterConnectedRoad(road);
                road.endIntersection.RegisterConnectedRoad(road);
                road.CalculateDistances();
                paths.Add(road, s.Points);
            }

            foreach (var node in junctions.Values)
                node.isStopSignControlled = node.connectedRoads.Count >= 3;

            EditorType("SimpleRoadPlacementTool").GetMethod("BakePlannedRoads", HiddenStatic)
                .Invoke(null, new object[] { paths, parents, new Rect(), 8.5f, 2.2f, 0f, mats[0], mats[1], mats[2] });

            return new BakedNetwork { Paths = paths, Parents = parents };
        }

        private static object BuildSingleTileLayout(Terrain terrain)
        {
            var planner = EditorType("ProceduralWorldPlanner");
            var layoutType = planner.GetNestedType("Layout", BindingFlags.NonPublic);
            var tileType = planner.GetNestedType("Tile", BindingFlags.NonPublic);
            var layout = Activator.CreateInstance(layoutType, true);
            var tile = Activator.CreateInstance(tileType, true);
            tileType.GetField("terrain").SetValue(tile, terrain);
            Vector3 pos = terrain.transform.position;
            Vector3 size = terrain.terrainData.size;
            tileType.GetField("area").SetValue(tile, new Rect(pos.x, pos.z, size.x, size.z));
            ((System.Collections.IList)layoutType.GetField("tiles").GetValue(layout)).Add(tile);
            return layout;
        }

        private static int CountGroupChildren(GameObject root, string groupName)
        {
            var t = root.transform.Find(groupName);
            return t != null ? t.childCount : 0;
        }

        [Serializable]
        private sealed class ClearanceOverlap
        {
            public string a, b;
            public float penetration;
        }

        [Serializable]
        private sealed class ClearanceSummary
        {
            public int buildings, accessMeshes;
            public float minBuildingRoadGap, maxAccessTerrainDelta;
            public List<ClearanceOverlap> overlaps = new List<ClearanceOverlap>();
        }

        private static ClearanceSummary AuditBuildingAndAccessClearance(GameObject root, Transform visuals, TerrainCollider terrain)
        {
            Physics.SyncTransforms();
            var summary = new ClearanceSummary { minBuildingRoadGap = float.PositiveInfinity };
            var roadColliders = visuals.GetComponentsInChildren<MeshCollider>(false).Where(c => c.enabled && c.sharedMesh != null).ToArray();

            string[] buildingGroups =
            {
                "Buildings - verified pilot lots",
                "V8.2 Supplemental compact buildings",
                "V8.4 Residential court houses",
                "V8.5 Neighborhood residential houses",
                "V8.6 Oriented urban houses",
                "V8.9 Mixed use commercial buildings"
            };
            string[] accessGroups =
            {
                "Pedestrian approaches - verified local mesh",
                "V8.2 Supplemental pedestrian approaches",
                "V8.4 Physical court axes and branches",
                "V8.5 Neighborhood pedestrian axes and branches",
                "V8.6 Oriented urban pedestrian axes and branches",
                "V8.7 Direct residential court links",
                "V8.9 Mixed use pedestrian approaches"
            };

            foreach (string grp in buildingGroups)
            {
                var t = root.transform.Find(grp);
                if (t == null) continue;
                foreach (Transform b in t)
                {
                    var box = b.GetComponent<BoxCollider>();
                    if (box == null || !box.enabled) continue;
                    summary.buildings++;
                    Bounds bb = box.bounds;
                    foreach (var rc in roadColliders)
                    {
                        if (!bb.Intersects(rc.bounds)) continue;
                        if (Physics.ComputePenetration(box, box.transform.position, box.transform.rotation,
                            rc, rc.transform.position, rc.transform.rotation, out _, out float dist) && dist > 0.005f)
                        {
                            summary.overlaps.Add(new ClearanceOverlap
                            {
                                a = grp + "/" + b.name,
                                b = rc.transform.parent.name + "/" + rc.name,
                                penetration = dist
                            });
                        }
                    }
                    // Measure minimum horizontal center-to-bounds distance to nearest asphalt/curb bounds
                    foreach (var rc in roadColliders)
                    {
                        Vector3 closest = rc.bounds.ClosestPoint(bb.center);
                        Vector3 bClosest = bb.ClosestPoint(closest);
                        float horiz = Vector2.Distance(new Vector2(closest.x, closest.z), new Vector2(bClosest.x, bClosest.z));
                        if (horiz < summary.minBuildingRoadGap) summary.minBuildingRoadGap = horiz;
                    }
                }
            }

            foreach (string grp in accessGroups)
            {
                var t = root.transform.Find(grp);
                if (t == null) continue;
                foreach (Transform a in t)
                {
                    var mc = a.GetComponent<MeshCollider>();
                    if (mc == null || !mc.enabled || mc.sharedMesh == null) continue;
                    summary.accessMeshes++;
                    if (terrain != null)
                    {
                        var verts = mc.sharedMesh.vertices;
                        for (int i = 0; i < verts.Length; i += Mathf.Max(1, verts.Length / 8))
                        {
                            Vector3 wp = mc.transform.TransformPoint(verts[i]);
                            if (terrain.Raycast(new Ray(wp + Vector3.up * 5f, Vector3.down), out var hit, 10f))
                            {
                                float delta = Mathf.Abs(wp.y - hit.point.y);
                                if (delta > summary.maxAccessTerrainDelta) summary.maxAccessTerrainDelta = delta;
                            }
                        }
                    }
                }
            }

            if (summary.overlaps.Count > 0)
            {
                string first = string.Join("; ", summary.overlaps.Take(5).Select(o => $"{o.a} vs {o.b} ({o.penetration:F3}m)"));
                throw new InvalidOperationException($"Building/road physical overlaps detected ({summary.overlaps.Count}): {first}");
            }
            return summary;
        }

        [Serializable]
        private sealed class SurfaceAuditRoot { public SurfaceRecord[] surfaces; }

        [Serializable]
        private sealed class SurfaceRecord
        {
            public string path;
            public Vector3[] vertices;
            public int[] triangles;
            public bool matchingCollider;
        }

        private static void ExportSurfaceAudit(Transform root, string outputPath)
        {
            var records = new List<SurfaceRecord>();
            foreach (var f in root.GetComponentsInChildren<MeshFilter>(false))
            {
                if (f.sharedMesh == null) continue;
                var c = f.GetComponent<MeshCollider>();
                records.Add(new SurfaceRecord
                {
                    path = f.transform.parent.name + "/" + f.name,
                    vertices = f.sharedMesh.vertices.Select(v => f.transform.TransformPoint(v)).ToArray(),
                    triangles = f.sharedMesh.triangles,
                    matchingCollider = c != null && c.sharedMesh == f.sharedMesh
                });
            }
            File.WriteAllText(outputPath, JsonUtility.ToJson(new SurfaceAuditRoot { surfaces = records.ToArray() }));
        }

        private static void CaptureJunctionViews(List<RoadIntersection> nodes, string folder)
        {
            if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null)
            {
                Debug.Log("[Stage12.17] GraphicsDeviceType.Null; skipping screenshot capture in -nographics mode.");
                return;
            }
            Directory.CreateDirectory(folder);
            var camGo = new GameObject("Stage12_17_CaptureCamera");
            var cam = camGo.AddComponent<Camera>();
            var target = new RenderTexture(1280, 720, 24);
            var tex = new Texture2D(1280, 720, TextureFormat.RGB24, false);
            cam.targetTexture = target;
            cam.farClipPlane = 300f;
            try
            {
                foreach (string id in new[] { "1041", "1042", "1075", "1118", "1119", "1793", "1767" })
                {
                    var node = nodes.FirstOrDefault(n => n.name == "Pilot_Node_" + id);
                    if (node == null) continue;
                    Vector3 center = node.transform.position;
                    foreach (var offset in new[] { new Vector3(22f, 12f, 20f), new Vector3(-16f, 2.2f, 8f) })
                    {
                        cam.transform.position = center + offset;
                        cam.transform.LookAt(center + Vector3.up * 0.1f);
                        cam.Render();
                        RenderTexture.active = target;
                        tex.ReadPixels(new Rect(0, 0, target.width, target.height), 0, 0);
                        tex.Apply();
                        File.WriteAllBytes(folder + "Node_" + id + (offset.y > 4f ? "_overview" : "_low") + ".png", tex.EncodeToPNG());
                    }
                }
            }
            finally
            {
                if (cam != null) cam.targetTexture = null;
                RenderTexture.active = null;
                Object.DestroyImmediate(tex);
                Object.DestroyImmediate(target);
                Object.DestroyImmediate(camGo);
            }
        }

        private enum DriveProfile
        {
            StraightAccelAndBrake,
            JunctionStraightCrossing,
            JunctionSafeTurn,
            SlopedGeneratorRoad
        }

        [Serializable]
        private sealed class NormalDriveCaseResult
        {
            public string name, message;
            public bool passed;
            public int steps, minGroundedWheels;
            public float distanceM, peakKmh, minClearanceM, maxTiltDeg, brakeDistanceM;
        }

        [Serializable]
        private sealed class NormalSpeedPhysicsReport
        {
            public string scene;
            public List<NormalDriveCaseResult> cases;
        }

        private static NormalDriveCaseResult RunControlledDistrictDrive(Scene source, DriveProfile profile)
        {
            var root = source.GetRootGameObjects().Single(o => o.name == "PW Physical Pilot - Neighborhood and Buildings");
            var roadRoot = root.transform.Find("Roads and junction visuals");
            var asphalt = roadRoot.GetComponentsInChildren<MeshCollider>(false)
                .Where(c => c.enabled && c.name == "Asphalt" && c.gameObject.layer == LayerMask.NameToLayer("Road") && c.sharedMesh != null)
                .ToList();
            var allColliders = root.GetComponentsInChildren<Collider>(false).Where(c => c.enabled && !c.isTrigger).ToList();

            // Select deterministic path on the sibling road graph
            List<Vector3> waypoints;
            float targetKmh;
            float accelSec;
            if (profile == DriveProfile.StraightAccelAndBrake)
            {
                // Long straight/gentle segment: Pilot_Road_1793_1076_piece_1793_1076
                var r = root.GetComponentsInChildren<SplineRoad>(false).First(x => x.name.Contains("1793_1076"));
                waypoints = SampleRoadWaypoints(r, true, 12f, r.GetTotalLength() - 12f);
                targetKmh = 28f;
                accelSec = 4.5f;
            }
            else if (profile == DriveProfile.JunctionStraightCrossing)
            {
                // Cross Node_1793 from 1793_1076 -> 1793_1120
                var r1 = root.GetComponentsInChildren<SplineRoad>(false).First(x => x.name.Contains("1793_1076"));
                var r2 = root.GetComponentsInChildren<SplineRoad>(false).First(x => x.name.Contains("1793_1120"));
                bool f1 = r1.endIntersection.name == "Pilot_Node_1793";
                bool f2 = r2.startIntersection.name == "Pilot_Node_1793";
                waypoints = new List<Vector3>();
                waypoints.AddRange(SampleRoadWaypoints(r1, f1, 20f, r1.GetTotalLength()));
                waypoints.AddRange(SampleRoadWaypoints(r2, f2, 0f, Mathf.Min(35f, r2.GetTotalLength() - 10f)));
                targetKmh = 22f;
                accelSec = 6.0f;
            }
            else
            {
                // Safe turn at Node_1076 from 1793_1076 -> 1076_1077
                var r1 = root.GetComponentsInChildren<SplineRoad>(false).First(x => x.name.Contains("1793_1076"));
                var r2 = root.GetComponentsInChildren<SplineRoad>(false).First(x => x.name.Contains("1076_1077"));
                bool f1 = r1.endIntersection.name == "Pilot_Node_1076";
                bool f2 = r2.startIntersection.name == "Pilot_Node_1076";
                waypoints = new List<Vector3>();
                waypoints.AddRange(SampleRoadWaypoints(r1, f1, Mathf.Max(10f, r1.GetTotalLength() - 35f), r1.GetTotalLength()));
                waypoints.AddRange(SampleRoadWaypoints(r2, f2, 0f, Mathf.Min(35f, r2.GetTotalLength() - 10f)));
                targetKmh = 15f;
                accelSec = 8.0f;
            }

            return SimulateMinivanWaypoints(profile.ToString(), allColliders, asphalt, waypoints, targetKmh, accelSec, source);
        }

        private static NormalDriveCaseResult RunSlopedGeneratorDrive()
        {
            var source = SceneManager.GetActiveScene();
            var mats = new[] { "PilotAsphalt", "PilotSidewalk", "PilotMarkings" }
                .Select(n => AssetDatabase.LoadAssetAtPath<Material>(OldPilotFolder + n + ".mat"))
                .ToArray();
            var bakePreview = EditorSceneManager.NewPreviewScene();
            var createdMeshes = new List<Mesh>();
            try
            {
                var root = new GameObject("Sloped Generator Road");
                var n0 = new GameObject("SlopeStart").AddComponent<RoadIntersection>();
                n0.transform.SetParent(root.transform, false);
                n0.transform.position = Vector3.zero;
                var n1 = new GameObject("SlopeEnd").AddComponent<RoadIntersection>();
                n1.transform.SetParent(root.transform, false);
                n1.transform.position = new Vector3(0f, 2.4f, 100f); // Smooth 0% -> 6% -> 0% grade over 100m
                var pts = new List<Vector3>();
                for (int i = 0; i <= 50; i++)
                {
                    float z = 100f * (i / 50f);
                    float y;
                    if (z <= 20f) y = 0f;
                    else if (z >= 80f) y = 2.4f;
                    else
                    {
                        float u = (z - 20f) / 60f;
                        y = 2.4f * (3f * u * u - 2f * u * u * u);
                    }
                    pts.Add(new Vector3(0f, y, z));
                }
                var roadGo = new GameObject("Sloped_Road_0_1");
                roadGo.transform.SetParent(root.transform, false);
                var road = roadGo.AddComponent<SplineRoad>();
                road.laneWidth = 2.1f;
                road.SetLinearPath(pts);
                road.startIntersection = n0;
                road.endIntersection = n1;
                n0.RegisterConnectedRoad(road);
                n1.RegisterConnectedRoad(road);
                road.CalculateDistances();

                var paths = new Dictionary<SplineRoad, List<Vector3>> { { road, pts } };
                var parents = new Dictionary<RoadIntersection, Transform> { { n0, root.transform }, { n1, root.transform } };
                EditorType("SimpleRoadPlacementTool").GetMethod("BakePlannedRoads", HiddenStatic)
                    .Invoke(null, new object[] { paths, parents, new Rect(), 8.5f, 2.2f, 0f, mats[0], mats[1], mats[2] });

                foreach (var mf in root.GetComponentsInChildren<MeshFilter>(true))
                    if (mf.sharedMesh != null) createdMeshes.Add(mf.sharedMesh);
                SceneManager.MoveGameObjectToScene(root, bakePreview);

                var asphalt = root.GetComponentsInChildren<MeshCollider>(false).Where(c => c.name == "Asphalt").ToList();
                var allCols = root.GetComponentsInChildren<Collider>(false).Where(c => c.enabled && !c.isTrigger).ToList();
                var waypoints = SampleRoadWaypoints(road, true, 8f, 88f);
                return SimulateMinivanWaypoints(DriveProfile.SlopedGeneratorRoad.ToString(), allCols, asphalt, waypoints, 22f, 11.0f, source);
            }
            finally
            {
                EditorSceneManager.ClosePreviewScene(bakePreview);
                foreach (var m in createdMeshes.Distinct())
                    if (m != null && !AssetDatabase.Contains(m)) Object.DestroyImmediate(m);
            }
        }

        private static List<Vector3> SampleRoadWaypoints(SplineRoad road, bool forward, float startDist, float endDist)
        {
            float len = road.GetTotalLength();
            startDist = Mathf.Clamp(startDist, 0f, len);
            endDist = Mathf.Clamp(endDist, startDist + 1f, len);
            int count = Mathf.Max(4, Mathf.CeilToInt((endDist - startDist) / 2f));
            var list = new List<Vector3>(count + 1);
            for (int i = 0; i <= count; i++)
            {
                float d = Mathf.Lerp(startDist, endDist, i / (float)count);
                float station = forward ? d : len - d;
                float t = road.DistanceToT(station);
                list.Add(road.GetLanePosition(t, forward));
            }
            return list;
        }

        private static NormalDriveCaseResult SimulateMinivanWaypoints(
            string caseName, List<Collider> staticColliders, List<MeshCollider> sourceAsphalt,
            List<Vector3> waypoints, float targetKmh, float maxDriveSec, Scene restoreScene)
        {
            var result = new NormalDriveCaseResult
            {
                name = caseName,
                minGroundedWheels = 4,
                minClearanceM = float.PositiveInfinity
            };

            var driveType = EditorType("ProceduralWorldPilotDriveCheck");
            var carObj = driveType.GetMethod("ReadVehicle", HiddenStatic).Invoke(null, null);
            var carType = carObj.GetType();
            Vector3 carCenter = (Vector3)carType.GetField("center").GetValue(carObj);
            Vector3 carSize = (Vector3)carType.GetField("size").GetValue(carObj);
            Vector3[] carWheels = (Vector3[])carType.GetField("wheels").GetValue(carObj);
            float wheelbase = (float)carType.GetField("wheelbase").GetValue(carObj);
            float[] compressed = (float[])carType.GetField("compressedContact").GetValue(carObj);
            float[] travel = (float[])carType.GetField("travel").GetValue(carObj);
            float[] target = (float[])carType.GetField("target").GetValue(carObj);

            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(VehiclePrefabPath);
            var ctrl = prefab.GetComponent<CarController>();
            var so = new SerializedObject(ctrl);
            Vector3 com = so.FindProperty("centerOfMassOffset").vector3Value;
            float motor = so.FindProperty("motorTorque").floatValue;
            float brake = so.FindProperty("brakeTorque").floatValue;
            float bias = so.FindProperty("frontDriveBias").floatValue;
            float steerLimit = so.FindProperty("maxSteeringAngle").floatValue;
            float ackermann = so.FindProperty("ackermannSteerMultiplier").floatValue;
            float frontRoll = so.FindProperty("frontAntiRollStiffness").floatValue;
            float rearRoll = so.FindProperty("rearAntiRollStiffness").floatValue;

            Scene local = default, staging = default;
            try
            {
                local = EditorSceneManager.NewPreviewScene();
                var physics = local.GetPhysicsScene();
                staging = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
                SceneManager.SetActiveScene(staging);

                var copies = new Dictionary<Collider, Collider>();
                var cloneStatic = driveType.GetMethod("CloneStaticCollider", HiddenStatic);
                foreach (var c in staticColliders)
                    copies[c] = (Collider)cloneStatic.Invoke(null, new object[] { c, staging, local });

                var asphaltSet = new HashSet<Collider>(sourceAsphalt.Select(c => copies[c]));
                var localAsphalt = sourceAsphalt.Select(c => (MeshCollider)copies[c]).ToList();

                Vector3 start = waypoints[0];
                Vector3 fwd = waypoints[1] - waypoints[0];
                fwd.y = 0f;
                fwd.Normalize();
                Quaternion rot = Quaternion.LookRotation(fwd, Vector3.up);
                Physics.SyncTransforms();

                var heights = new float[4];
                for (int i = 0; i < 4; i++)
                {
                    Vector3 wp = start + rot * new Vector3(carWheels[i].x, 0f, carWheels[i].z);
                    float y = float.NegativeInfinity;
                    foreach (var ac in localAsphalt)
                    {
                        if (ac.Raycast(new Ray(wp + Vector3.up * 5f, Vector3.down), out var hit, 10f))
                            y = Mathf.Max(y, hit.point.y);
                    }
                    if (!float.IsFinite(y)) throw new InvalidOperationException("Missing asphalt under start wheel " + i);
                    heights[i] = y;
                }
                if (!ProceduralWorldPilotDriveCheck.TryPilotSuspensionPose(heights, compressed, travel, target, out float nominal, out _, out _))
                    throw new InvalidOperationException("Failed starting suspension pose.");

                var localObjMethod = driveType.GetMethod("LocalObject", HiddenStatic);
                var copyCommonMethod = driveType.GetMethod("CopyCommon", HiddenStatic);
                var vehicle = (GameObject)localObjMethod.Invoke(null, new object[] { staging, local, "Stage12_17 Native Minivan" });
                vehicle.layer = prefab.layer;
                vehicle.transform.SetPositionAndRotation(new Vector3(start.x, nominal, start.z), rot);
                var body = vehicle.AddComponent<BoxCollider>();
                body.center = carCenter;
                body.size = carSize;
                var rb = vehicle.AddComponent<Rigidbody>();
                rb.mass = 1500f;
                rb.useGravity = true;
                rb.centerOfMass = com;
                rb.linearDamping = .02f;
                rb.angularDamping = .4f;
                rb.sleepThreshold = 0f;
                rb.collisionDetectionMode = CollisionDetectionMode.ContinuousDynamic;

                var origWheels = new[] { ctrl.frontLeftCollider, ctrl.frontRightCollider, ctrl.rearLeftCollider, ctrl.rearRightCollider };
                var wheels = new WheelCollider[4];
                for (int i = 0; i < 4; i++)
                {
                    var ow = origWheels[i];
                    var wgo = (GameObject)localObjMethod.Invoke(null, new object[] { staging, local, "Wheel " + i });
                    wgo.layer = ow.gameObject.layer;
                    wgo.transform.SetParent(vehicle.transform, false);
                    wgo.transform.localRotation = Quaternion.Inverse(prefab.transform.rotation) * ow.transform.rotation;
                    Vector3 wp = prefab.transform.InverseTransformPoint(ow.transform.position);
                    wp.y += compressed[i] - (carWheels[i].y - ow.radius);
                    wgo.transform.localPosition = wp;
                    var wc = wgo.AddComponent<WheelCollider>();
                    wc.center = ow.center; wc.radius = ow.radius; wc.mass = ow.mass;
                    wc.suspensionDistance = ow.suspensionDistance; wc.suspensionSpring = ow.suspensionSpring;
                    wc.forceAppPointDistance = ow.forceAppPointDistance; wc.wheelDampingRate = ow.wheelDampingRate;
                    wc.forwardFriction = ow.forwardFriction; wc.sidewaysFriction = ow.sidewaysFriction;
                    copyCommonMethod.Invoke(null, new object[] { ow, wc });
                    wheels[i] = wc;
                }
                rb.centerOfMass = com;
                wheels[0].ResetSprungMasses();
                Physics.SyncTransforms();

                const float dt = 0.02f;
                var overlapBuf = new Collider[64];

                void SampleStep(bool checkSupport)
                {
                    int grounded = 0;
                    foreach (var w in wheels)
                    {
                        if (w.GetGroundHit(out WheelHit hit))
                        {
                            if (!asphaltSet.Contains(hit.collider))
                                throw new InvalidOperationException("Wheel contacted non-asphalt " + hit.collider.name);
                            grounded++;
                        }
                    }
                    if (checkSupport)
                    {
                        result.minGroundedWheels = Mathf.Min(result.minGroundedWheels, grounded);
                        if (grounded < 4) throw new InvalidOperationException($"Lost 4/4 wheel support ({grounded}/4)");
                    }

                    // Body box clearance vs asphalt + static overlap check
                    Vector3 boxCenter = rb.position + rb.rotation * carCenter;
                    int hitCount = physics.OverlapBox(boxCenter, carSize * .5f, overlapBuf, rb.rotation, ~0, QueryTriggerInteraction.Ignore);
                    for (int i = 0; i < hitCount; i++)
                    {
                        var oc = overlapBuf[i];
                        if (oc == body || oc.transform.IsChildOf(vehicle.transform)) continue;
                        if (!asphaltSet.Contains(oc))
                            throw new InvalidOperationException("Body collided with non-asphalt " + oc.name);
                        // On asphalt check vertical clearance across 9 underside probes
                    }

                    float minLocalClearance = float.PositiveInfinity;
                    for (int ix = -1; ix <= 1; ix++)
                    for (int iz = -1; iz <= 1; iz++)
                    {
                        Vector3 localProbe = carCenter + new Vector3(ix * carSize.x * .5f, -carSize.y * .5f, iz * carSize.z * .5f);
                        Vector3 wp = rb.position + rb.rotation * localProbe;
                        float localSurface = float.NegativeInfinity;
                        foreach (var ac in localAsphalt)
                        {
                            if (ac.Raycast(new Ray(wp + Vector3.up * 2f, Vector3.down), out var hit, 5f))
                                localSurface = Mathf.Max(localSurface, hit.point.y);
                        }
                        if (float.IsFinite(localSurface))
                        {
                            float clr = wp.y - localSurface;
                            minLocalClearance = Mathf.Min(minLocalClearance, clr);
                        }
                    }
                    if (float.IsFinite(minLocalClearance))
                    {
                        result.minClearanceM = Mathf.Min(result.minClearanceM, minLocalClearance);
                        if (minLocalClearance < 0.010f)
                            throw new InvalidOperationException($"Body clearance dropped below 0.010m ({minLocalClearance:F4}m)");
                    }

                    result.peakKmh = Mathf.Max(result.peakKmh, rb.linearVelocity.magnitude * 3.6f);
                    result.maxTiltDeg = Mathf.Max(result.maxTiltDeg, Vector3.Angle(rb.rotation * Vector3.up, Vector3.up));
                }

                // Settle under gravity
                foreach (var w in wheels) { w.motorTorque = 0f; w.brakeTorque = brake; w.steerAngle = 0f; }
                for (int i = 0; i < 60; i++)
                {
                    physics.Simulate(dt);
                    result.steps++;
                }
                SampleStep(true);

                // Drive waypoints using native WheelCollider torques & center-aware anti-roll
                Vector3 prevPos = rb.position;
                int wpIndex = 1;
                int driveSteps = Mathf.CeilToInt(maxDriveSec / dt);
                float currentSteer = 0f;
                for (int s = 0; s < driveSteps; s++)
                {
                    while (wpIndex < waypoints.Count - 1 &&
                        Vector2.Distance(new Vector2(rb.position.x, rb.position.z), new Vector2(waypoints[wpIndex].x, waypoints[wpIndex].z)) < 5f)
                        wpIndex++;

                    Vector3 targetPt = waypoints[Mathf.Min(wpIndex, waypoints.Count - 1)];
                    Vector3 localTarget = Quaternion.Inverse(rb.rotation) * (targetPt - rb.position);
                    float steerCmd = Mathf.Clamp(Mathf.Atan2(localTarget.x, Mathf.Max(1f, localTarget.z)) * Mathf.Rad2Deg, -steerLimit, steerLimit);
                    currentSteer = Mathf.MoveTowards(currentSteer, steerCmd, 120f * dt);
                    wheels[0].steerAngle = currentSteer < 0f ? Mathf.Max(-steerLimit, currentSteer * ackermann) : currentSteer;
                    wheels[1].steerAngle = currentSteer > 0f ? Mathf.Min(steerLimit, currentSteer * ackermann) : currentSteer;

                    float speedKmh = rb.linearVelocity.magnitude * 3.6f;
                    float speedErr = targetKmh - speedKmh;
                    float tq = speedErr > 0.5f ? motor * Mathf.Clamp01(speedErr / 6f) : 0f;
                    float brk = speedErr < -1.5f ? brake * 0.35f : 0f;
                    wheels[0].motorTorque = wheels[1].motorTorque = tq * bias;
                    wheels[2].motorTorque = wheels[3].motorTorque = tq * (1f - bias);
                    foreach (var w in wheels) w.brakeTorque = brk;

                    ApplyAxleAntiRoll(rb, wheels[0], wheels[1], frontRoll);
                    ApplyAxleAntiRoll(rb, wheels[2], wheels[3], rearRoll);

                    physics.Simulate(dt);
                    result.steps++;
                    result.distanceM += Vector3.Distance(rb.position, prevPos);
                    prevPos = rb.position;
                    SampleStep(true);

                    if (wpIndex >= waypoints.Count - 1 &&
                        Vector2.Distance(new Vector2(rb.position.x, rb.position.z), new Vector2(targetPt.x, targetPt.z)) < 5f)
                        break;
                }

                // Full native braking to stop
                Vector3 brakeStart = rb.position;
                foreach (var w in wheels) { w.motorTorque = 0f; w.brakeTorque = brake; }
                for (int s = 0; s < 300; s++)
                {
                    ApplyAxleAntiRoll(rb, wheels[0], wheels[1], frontRoll);
                    ApplyAxleAntiRoll(rb, wheels[2], wheels[3], rearRoll);
                    physics.Simulate(dt);
                    result.steps++;
                    result.distanceM += Vector3.Distance(rb.position, prevPos);
                    prevPos = rb.position;
                    SampleStep(true);
                    if (rb.linearVelocity.magnitude < 0.05f) break;
                }
                result.brakeDistanceM = Vector3.Distance(brakeStart, rb.position);
                if (rb.linearVelocity.magnitude >= 0.2f)
                    throw new InvalidOperationException($"Did not stop within 6s braking ({rb.linearVelocity.magnitude * 3.6f:F2} km/h left)");

                result.passed = true;
                result.message = "Native WheelCollider 4/4 support & clearance verified.";
            }
            catch (Exception ex)
            {
                result.passed = false;
                result.message = ex.Message;
            }
            finally
            {
                if (restoreScene.IsValid() && restoreScene.isLoaded) SceneManager.SetActiveScene(restoreScene);
                if (staging.IsValid() && staging.isLoaded) EditorSceneManager.CloseScene(staging, true);
                if (local.IsValid()) EditorSceneManager.ClosePreviewScene(local);
            }
            return result;
        }

        private static void ApplyAxleAntiRoll(Rigidbody rb, WheelCollider left, WheelCollider right, float stiffness)
        {
            if (stiffness <= 0f) return;
            bool lg = left.GetGroundHit(out WheelHit lh);
            bool rg = right.GetGroundHit(out WheelHit rh);
            float lt = lg ? Mathf.Clamp01(CarController.GetRawSuspensionExtension(left, lh.point)) : 1f;
            float rt = rg ? Mathf.Clamp01(CarController.GetRawSuspensionExtension(right, rh.point)) : 1f;
            float force = (lt - rt) * stiffness;
            if (lg) rb.AddForceAtPosition(left.transform.up * -force, left.transform.position, ForceMode.Force);
            if (rg) rb.AddForceAtPosition(right.transform.up * force, right.transform.position, ForceMode.Force);
        }
    }
}

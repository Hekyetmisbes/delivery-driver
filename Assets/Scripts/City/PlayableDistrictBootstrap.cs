using System;
using System.Collections.Generic;
using TrafficSystem;
using TrafficSystem.Spline;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace DeliveryDriver.City
{
    /// <summary>
    /// Entry point for an explicitly exported, audited district copy.
    /// Never auto-installed into the production GameScene.
    /// </summary>
    public sealed class PlayableDistrictBootstrap : MonoBehaviour
    {
        [SerializeField] private GameObject districtRoot;
        [SerializeField] private GameObject playerPrefab;
        [SerializeField] private GameObject npcPrefab;
        [SerializeField] private Vector3 spawnPosition;
        [SerializeField] private Quaternion spawnRotation = Quaternion.identity;
        [SerializeField] private string spawnRoad;
        [SerializeField] private string sourceScene;
        [SerializeField] private int expectedRoads;
        [SerializeField] private int expectedAsphalt;

        public sealed class Session
        {
            public Rigidbody Player { get; internal set; }
            public CarController Controller { get; internal set; }
            public CameraFollow Follow { get; internal set; }
            public NpcSpawner Spawner { get; internal set; }
        }

        private readonly List<NpcCarAgent> trafficReportAgents = new List<NpcCarAgent>(8);
        private Session session;
        private int priorRate;
        private bool ownsRate;
        private bool summaryWritten;
        private double started, nextReport;

        public void ConfigureExport(GameObject root, GameObject player, GameObject npc,
            Vector3 position, Quaternion rotation, string road, string source, int roads, int asphalt)
        {
            if (Application.isPlaying || root == null || root.scene != gameObject.scene ||
                player == null || npc == null || roads < 3 || asphalt < roads)
                throw new InvalidOperationException("Invalid audited district export configuration.");
            districtRoot = root;
            playerPrefab = player;
            npcPrefab = npc;
            spawnPosition = position;
            spawnRotation = rotation;
            spawnRoad = road;
            sourceScene = source;
            expectedRoads = roads;
            expectedAsphalt = asphalt;
        }

        public static Session Launch(GameObject root, GameObject playerPrefab, GameObject npcPrefab,
            Vector3 position, Quaternion rotation, int expectedRoads, int expectedAsphalt)
        {
            if (!Application.isPlaying || root == null || !root.activeInHierarchy ||
                SceneManager.sceneCount != 1 || root.scene != SceneManager.GetActiveScene() ||
                !root.scene.GetPhysicsScene().Equals(Physics.defaultPhysicsScene))
                throw new InvalidOperationException("Expected one active audited district with default physics.");
            if (FindObjectsByType<CarController>(FindObjectsSortMode.None).Length != 0 ||
                FindObjectsByType<NpcSpawner>(FindObjectsSortMode.None).Length != 0 ||
                FindObjectsByType<NpcCarAgent>(FindObjectsSortMode.None).Length != 0)
                throw new InvalidOperationException("Existing gameplay vehicles/spawner conflict with district preview.");
            if (playerPrefab == null || npcPrefab == null ||
                playerPrefab.GetComponent<CarController>() == null || playerPrefab.GetComponent<Rigidbody>() == null ||
                npcPrefab.GetComponent<NpcCarAgent>() == null)
                throw new InvalidOperationException("Missing native vehicle prefab components.");

            var roads = new HashSet<SplineRoad>();
            foreach (var road in root.GetComponentsInChildren<SplineRoad>(false))
                if (road.IsUsable) roads.Add(road);
            Transform visuals = root.transform.Find("Roads and junction visuals");
            int asphalt = 0;
            if (visuals != null)
                foreach (var collider in visuals.GetComponentsInChildren<MeshCollider>(false))
                    if (collider.enabled && !collider.isTrigger && collider.name == "Asphalt" &&
                        collider.gameObject.layer == LayerMask.NameToLayer("Road") && collider.sharedMesh != null)
                        asphalt++;
            if (roads.Count != expectedRoads || roads.Count < 3 || asphalt != expectedAsphalt ||
                asphalt < roads.Count || root.GetComponentsInChildren<TerrainCollider>(false).Length != 1)
                throw new InvalidOperationException("District copy no longer matches exported structural counts.");

            // Only create objects owned by this entry point. On startup
            // failure disable/destroy them before another gameplay tick.
            var owned = new List<GameObject>(4);
            var result = new Session();
            try
            {
                var network = RoadNetworkManager.Instance;
                if (network == null)
                {
                    var go = new GameObject("PW Playable District Road Network");
                    owned.Add(go);
                    network = go.AddComponent<RoadNetworkManager>();
                }
                network.RefreshNetwork();
                if (!roads.SetEquals(network.roads))
                    throw new InvalidOperationException("Runtime network differs from district.");

                var player = Instantiate(playerPrefab, position, rotation);
                owned.Add(player);
                player.name = "PW Player Minivan";
                result.Player = player.GetComponent<Rigidbody>();
                result.Controller = player.GetComponent<CarController>();
                if (result.Player == null || result.Player.isKinematic ||
                    result.Controller == null || !result.Controller.isActiveAndEnabled)
                    throw new InvalidOperationException("Expected live native player controller and dynamic Rigidbody.");
                result.Controller.EnableDistrictPreviewDriving();

                var spawnerObject = new GameObject("PW District Traffic");
                owned.Add(spawnerObject);
                result.Spawner = spawnerObject.AddComponent<NpcSpawner>();
                NpcCarAgent.ResetDistrictPreviewTrafficTelemetry();
                result.Spawner.CaptureDistrictPreviewSurfaces(visuals);
                result.Spawner.ConfigureDistrictPreview(npcPrefab, player.transform, 6);

                var camera = Camera.main;
                if (camera == null)
                {
                    var cameraObject = new GameObject("PW District Camera");
                    owned.Add(cameraObject);
                    cameraObject.tag = "MainCamera";
                    camera = cameraObject.AddComponent<Camera>();
                    if (FindObjectsByType<AudioListener>(FindObjectsSortMode.None).Length == 0)
                        cameraObject.AddComponent<AudioListener>();
                }
                camera.farClipPlane = 1000f;
                result.Follow = camera.GetComponent<CameraFollow>();
                if (result.Follow == null) result.Follow = camera.gameObject.AddComponent<CameraFollow>();
                result.Follow.SetTarget(player.transform);
                result.Follow.EnableDistrictOrbit();
                Physics.SyncTransforms();
                return result;
            }
            catch
            {
                foreach (var go in owned)
                    if (go != null) { go.SetActive(false); Destroy(go); }
                throw;
            }
        }

        private void Start()
        {
            try
            {
                if (FindObjectsByType<PlayableDistrictBootstrap>(FindObjectsSortMode.None).Length != 1)
                    throw new InvalidOperationException("Expected one exported district bootstrap.");
                session = Launch(districtRoot, playerPrefab, npcPrefab, spawnPosition, spawnRotation,
                    expectedRoads, expectedAsphalt);
                priorRate = Application.targetFrameRate;
                Application.targetFrameRate = 60;
                ownsRate = true;
                started = Time.realtimeSinceStartupAsDouble;
                nextReport = started + 15d;
                Debug.Log("[ProceduralWorld] PLAYABLE COPY READY: " + sourceScene + "; " + expectedRoads +
                    " roads, player " + spawnRoad + ", target 6 NPCs; through-route roads " +
                    session.Spawner.DistrictPreviewThroughRoadCount + "; Full Generate locked.");
            }
            catch (Exception ex)
            {
                Debug.LogError("[ProceduralWorld] PLAYABLE COPY BLOCKED: " + ex.Message);
                enabled = false;
            }
        }

        private void Update()
        {
            if (session == null || Time.realtimeSinceStartupAsDouble < nextReport) return;
            nextReport = Time.realtimeSinceStartupAsDouble + 15d;
            Report("LIVE");
        }

        private void Report(string label)
        {
            if (session == null || session.Spawner == null || session.Controller == null || session.Follow == null) return;
            Debug.Log("[ProceduralWorld] PLAYABLE COPY " + label + ": elapsed " +
                (Time.realtimeSinceStartupAsDouble - started).ToString("F1") + "s; NPC active " +
                session.Spawner.ActiveNpcCount + "; NPC-NPC contacts " + NpcCarAgent.DistrictPreviewNpcContacts +
                ", NPC-player " + NpcCarAgent.DistrictPreviewPlayerContacts +
                ", saturated queries " + NpcCarAgent.DistrictPreviewSaturatedQueries +
                "; player position " + (session.Player != null ? session.Player.position.ToString("F1") : "unavailable") +
                "; " + session.Spawner.DistrictPreviewSpawnSummary() +
                "; " + session.Controller.DistrictPreviewDrivingSummary() +
                "; " + session.Follow.DistrictCameraSummary() +
                "; observational telemetry, not automated acceptance.");
            session.Spawner.CopyDistrictPreviewActiveAgents(trafficReportAgents);
            double fixedAverage = NpcCarAgent.DistrictPreviewFixedSamples > 0 ?
                NpcCarAgent.DistrictPreviewFixedTotalMs / NpcCarAgent.DistrictPreviewFixedSamples : 0d;
            Debug.Log("[ProceduralWorld] TRAFFIC " + label + ": active controllers " +
                trafficReportAgents.Count + ", predictive brakes " + NpcCarAgent.DistrictPreviewPredictiveBrakeSteps +
                ", NPC fixed avg/max " + fixedAverage.ToString("F3") + "/" +
                NpcCarAgent.DistrictPreviewFixedMaxMs.ToString("F3") + "ms");
            foreach (var agent in trafficReportAgents)
                Debug.Log("[ProceduralWorld] TRAFFIC AGENT " + label + ": " + agent.DistrictPreviewTrafficSummary());
        }

        private void OnApplicationQuit() { Finish(); }
        private void OnDisable() { Finish(); }

        private void Finish()
        {
            if (!ownsRate) return;
            try
            {
                if (!summaryWritten) { summaryWritten = true; Report("SESSION SUMMARY"); }
            }
            finally
            {
                Application.targetFrameRate = priorRate;
                ownsRate = false;
            }
        }
    }
}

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
        [SerializeField, HideInInspector] private string bakedCurbVisualSummary;
        // Render-only transient meshes. Never edit the audited asset or MeshCollider.
        private readonly List<(MeshFilter filter, Mesh original, Mesh visual)> curbVisualCopies =
            new List<(MeshFilter, Mesh, Mesh)>();

        private const float CurbPlaneTolerance = .003f;
        private const float CurbAreaTolerance = .00001f;

        private static float CurbCross(Vector3 a, Vector3 b, Vector3 p) =>
            (b.x-a.x)*(p.z-a.z) - (b.z-a.z)*(p.x-a.x);

        private static float CurbArea(List<Vector3> polygon)
        {
            float area = 0f;
            for (int i = 1; i + 1 < polygon.Count; i++)
                area += CurbCross(polygon[0], polygon[i], polygon[i+1]);
            return Mathf.Abs(area) * .5f;
        }

        private static bool IsFlatCurbTop(Vector3 a, Vector3 b, Vector3 c)
        {
            Vector3 n = Vector3.Cross(b-a, c-a);
            return n.y > 2f * CurbAreaTolerance && n.normalized.y > .999f &&
                Mathf.Max(a.y,b.y,c.y) - Mathf.Min(a.y,b.y,c.y) <= CurbPlaneTolerance;
        }

        private static bool SameCurbPlane(Vector3 a, Vector3 b, Vector3 c, Vector3[] mask)
        {
            float low = Mathf.Min(a.y,b.y,c.y,mask[0].y,mask[1].y,mask[2].y);
            float high = Mathf.Max(a.y,b.y,c.y,mask[0].y,mask[1].y,mask[2].y);
            return high - low <= CurbPlaneTolerance;
        }

        private static List<Vector3> CurbHalfPlane(List<Vector3> polygon, Vector3 a, Vector3 b, float sign, bool inside)
        {
            var result = new List<Vector3>(polygon.Count + 1);
            if (polygon.Count == 0) return result;
            Vector3 prev = polygon[polygon.Count-1];
            float dp = sign * CurbCross(a,b,prev);
            bool prevKeep = inside ? dp >= 0f : dp <= 0f;
            foreach (Vector3 next in polygon)
            {
                float dn = sign * CurbCross(a,b,next);
                bool nextKeep = inside ? dn >= 0f : dn <= 0f;
                if (prevKeep != nextKeep)
                    result.Add(Vector3.LerpUnclamped(prev,next,dp/(dp-dn)));
                if (nextKeep) result.Add(next);
                prev = next;
                dp = dn;
                prevKeep = nextKeep;
            }
            return result;
        }

        // Partition by the three mask edges. Outside pieces are disjoint;
        // the final inside polygon is the only removed area.
        private static bool SubtractCurbMask(List<Vector3> polygon, Vector3[] mask,
            List<List<Vector3>> output, out float removed)
        {
            removed = 0f;
            float sign = Mathf.Sign(CurbCross(mask[0],mask[1],mask[2]));
            var pending = polygon;
            var outside = new List<List<Vector3>>(3);
            for (int i = 0; i < 3 && pending.Count >= 3; i++)
            {
                Vector3 a = mask[i], b = mask[(i+1)%3];
                var fragment = CurbHalfPlane(pending,a,b,sign,false);
                if (fragment.Count >= 3 && CurbArea(fragment) > CurbAreaTolerance) outside.Add(fragment);
                pending = CurbHalfPlane(pending,a,b,sign,true);
            }
            removed = CurbArea(pending);
            if (removed <= CurbAreaTolerance)
            {
                output.Add(polygon);
                removed = 0f;
                return true;
            }
            float retained = 0f;
            foreach (var piece in outside) retained += CurbArea(piece);
            if (Mathf.Abs(CurbArea(polygon) - retained - removed) > .0001f) return false;
            output.AddRange(outside);
            return true;
        }

        private string PrepareCurbVisuals()
        {
            Transform visuals = districtRoot != null ? districtRoot.transform.Find("Roads and junction visuals") : null;
            if (visuals == null) return "CURB VISUAL skipped: no road visuals";
            var roads = new List<MeshFilter>();
            var corners = new List<MeshFilter>();
            foreach (MeshFilter filter in visuals.GetComponentsInChildren<MeshFilter>(false))
            {
                if (filter.sharedMesh == null) continue;
                if (filter.name == "Sidewalks") roads.Add(filter);
                else if (filter.name == "SidewalkBase" && filter.transform.parent != null &&
                    filter.transform.parent.name.StartsWith("Intersection_", StringComparison.Ordinal)) corners.Add(filter);
            }

            int changed = 0, skipped = 0;
            float removed = 0f;
            var details = new List<string>(corners.Count);
            foreach (var corner in corners)
            {
                try
                {
                    if (TryCleanCurbVisual(corner, roads, out float area, out string reason))
                    {
                        if (area > 0f) { changed++; removed += area; details.Add(corner.transform.parent.name + " removed " + area.ToString("F5") + "m2"); }
                        else details.Add(corner.transform.parent.name + " no eligible overlap");
                    }
                    else
                    {
                        skipped++;
                        details.Add(corner.transform.parent.name + " retained: " + reason);
                    }
                }
                catch (Exception ex)
                {
                    skipped++;
                    details.Add(corner.transform.parent.name + " exception: " + ex.Message);
                }
            }
            string summary = "CURB VISUAL: inspected " + corners.Count + ", changed " + changed +
                ", skipped " + skipped + ", duplicate top area removed " + removed.ToString("F5") +
                "m2; render-only, physical meshes unchanged.\n[ProceduralWorld] CURB VISUAL DETAILS: " + string.Join("; ", details);
            Debug.Log("[ProceduralWorld] " + summary);
            return summary;
        }

        private bool TryCleanCurbVisual(MeshFilter corner, List<MeshFilter> roads, out float removed, out string reason)
        {
            removed = 0f;
            reason = "none";
            Mesh source = corner.sharedMesh;
            MeshRenderer renderer = corner.GetComponent<MeshRenderer>();
            if (renderer == null || !renderer.enabled) { reason = "renderer unavailable"; return false; }
            if (renderer.isPartOfStaticBatch) { reason = "already static batched"; return false; }
            if (!source.isReadable && Application.isPlaying) { reason = "mesh not readable"; return false; }
            if (source.subMeshCount != 1 || source.GetTopology(0) != MeshTopology.Triangles)
            { reason = "unsupported submesh topology: " + source.subMeshCount; return false; }
            // Preserve every attribute used by the existing generated meshes.
            // Unknown layouts are left alone instead of silently losing data.
            foreach (var attr in source.GetVertexAttributes())
                if (attr.attribute != UnityEngine.Rendering.VertexAttribute.Position &&
                    attr.attribute != UnityEngine.Rendering.VertexAttribute.Normal &&
                    attr.attribute != UnityEngine.Rendering.VertexAttribute.Tangent &&
                    attr.attribute != UnityEngine.Rendering.VertexAttribute.TexCoord0)
                { reason = "unsupported vertex attribute " + attr.attribute; return false; }
            Vector3[] original = source.vertices;
            Vector3[] normals = source.normals;
            Vector4[] tangents = source.tangents;
            Vector2[] uv = source.uv;
            int[] indices = source.GetTriangles(0);
            if (indices.Length > 6000 || source.vertexCount > 20000)
            { reason = "source mesh budget"; return false; }

            Vector3 origin = corner.transform.position;
            var points = new Vector3[original.Length];
            for (int i=0;i<points.Length;i++) points[i] = corner.transform.TransformPoint(original[i]) - origin;
            var masks = new List<Vector3[]>();
            Bounds bounds = renderer.bounds;
            bounds.Expand(.01f);
            foreach (var road in roads)
            {
                MeshRenderer rr = road.GetComponent<MeshRenderer>();
                if (rr == null || !rr.enabled || !bounds.Intersects(rr.bounds)) continue;
                Mesh m = road.sharedMesh;
                if (rr.isPartOfStaticBatch) { reason = "road already static batched: " + road.transform.parent.name; return false; }
                if (m == null || (!m.isReadable && Application.isPlaying) || m.subMeshCount != 1 ||
                    m.GetTopology(0) != MeshTopology.Triangles)
                { reason = "road mask unavailable: " + road.transform.parent.name; return false; }
                Vector3[] v = m.vertices;
                int[] t = m.GetTriangles(0);
                for (int i=0;i<t.Length;i+=3)
                {
                    Vector3 a = road.transform.TransformPoint(v[t[i]]) - origin;
                    Vector3 b = road.transform.TransformPoint(v[t[i+1]]) - origin;
                    Vector3 c = road.transform.TransformPoint(v[t[i+2]]) - origin;
                    if (IsFlatCurbTop(a,b,c)) masks.Add(new[] {a,b,c});
                    if (masks.Count > 6000) { reason = "road mask budget"; return false; }
                }
            }

            var vertices = new List<Vector3>(original);
            var ns = new List<Vector3>(normals);
            var ts = new List<Vector4>(tangents);
            var uvs = new List<Vector2>(uv);
            var tris = new List<int>(indices.Length);
            for (int i=0;i<indices.Length;i+=3)
            {
                int ia=indices[i], ib=indices[i+1], ic=indices[i+2];
                Vector3 a=points[ia], b=points[ib], c=points[ic];
                if (!IsFlatCurbTop(a,b,c))
                {
                    tris.Add(ia); tris.Add(ib); tris.Add(ic);
                    continue;
                }
                var fragments = new List<List<Vector3>> { new List<Vector3> {a,b,c} };
                float cut = 0f;
                foreach (var mask in masks)
                {
                    if (!SameCurbPlane(a,b,c,mask) || fragments.Count == 0) continue;
                    if (Mathf.Max(a.x,b.x,c.x) < Mathf.Min(mask[0].x,mask[1].x,mask[2].x) ||
                        Mathf.Min(a.x,b.x,c.x) > Mathf.Max(mask[0].x,mask[1].x,mask[2].x) ||
                        Mathf.Max(a.z,b.z,c.z) < Mathf.Min(mask[0].z,mask[1].z,mask[2].z) ||
                        Mathf.Min(a.z,b.z,c.z) > Mathf.Max(mask[0].z,mask[1].z,mask[2].z)) continue;
                    var next = new List<List<Vector3>>();
                    foreach (var poly in fragments)
                    {
                        if (!SubtractCurbMask(poly,mask,next,out float area)) { reason = "area conservation guard"; return false; }
                        cut += area;
                    }
                    if (next.Count > 128) { reason = "fragment budget"; return false; }
                    fragments = next;
                }
                // Earlier original top triangles are also masks: their union
                // is already represented by the road or retained fragments.
                masks.Add(new[] {a,b,c});
                if (masks.Count > 8000) { reason = "total mask budget"; return false; }
                if (cut <= CurbAreaTolerance)
                {
                    tris.Add(ia); tris.Add(ib); tris.Add(ic);
                    continue;
                }
                removed += cut;
                float denominator = CurbCross(a,b,c);
                foreach (var poly in fragments)
                {
                    int start = vertices.Count;
                    foreach (Vector3 p in poly)
                    {
                        float wb = CurbCross(a,p,c)/denominator;
                        float wc = CurbCross(a,b,p)/denominator;
                        float wa = 1f-wb-wc;
                        vertices.Add(original[ia]*wa+original[ib]*wb+original[ic]*wc);
                        if (normals.Length == original.Length)
                            ns.Add((normals[ia]*wa+normals[ib]*wb+normals[ic]*wc).normalized);
                        if (tangents.Length == original.Length)
                        {
                            Vector4 t = tangents[ia]*wa+tangents[ib]*wb+tangents[ic]*wc;
                            t.w = t.w < 0f ? -1f : 1f;
                            ts.Add(t);
                        }
                        if (uv.Length == original.Length) uvs.Add(uv[ia]*wa+uv[ib]*wb+uv[ic]*wc);
                    }
                    for (int k=1;k+1<poly.Count;k++)
                    {
                        if (Mathf.Abs(CurbCross(poly[0],poly[k],poly[k+1])) <= 2f*CurbAreaTolerance) continue;
                        tris.Add(start); tris.Add(start+k); tris.Add(start+k+1);
                    }
                    if (vertices.Count > 60000) { reason = "output vertex budget"; return false; }
                }
            }
            if (removed <= CurbAreaTolerance) { removed = 0f; return true; }

            Mesh mesh = new Mesh { name = source.name + " (district visual only)" };
            try
            {
                mesh.SetVertices(vertices);
                if (ns.Count == vertices.Count) mesh.SetNormals(ns);
                if (ts.Count == vertices.Count) mesh.SetTangents(ts);
                if (uvs.Count == vertices.Count) mesh.SetUVs(0,uvs);
                mesh.SetTriangles(tris,0);
                mesh.RecalculateBounds();
                curbVisualCopies.Add((corner,source,mesh));
                corner.sharedMesh = mesh;
                return true;
            }
            catch
            {
                if (corner.sharedMesh == mesh) corner.sharedMesh = source;
                ReleaseCurbVisualMesh(mesh);
                throw;
            }
        }

        private void RestoreCurbVisuals()
        {
            foreach (var copy in curbVisualCopies)
            {
                if (copy.filter != null && copy.filter.sharedMesh == copy.visual)
                    copy.filter.sharedMesh = copy.original;
                if (copy.visual != null) ReleaseCurbVisualMesh(copy.visual);
            }
            curbVisualCopies.Clear();
        }
        private static void ReleaseCurbVisualMesh(Mesh mesh)
        {
#if UNITY_EDITOR
            if (!Application.isPlaying) { DestroyImmediate(mesh); return; }
#endif
            Destroy(mesh);
        }

#if UNITY_EDITOR
        // Called only on the build pipeline's temporary scene, before it
        // serializes and combines render meshes. Source assets stay intact.
        public void BakeCurbVisualsForDistrictBuild()
        {
            if (Application.isPlaying || !UnityEditor.BuildPipeline.isBuildingPlayer ||
                districtRoot == null || districtRoot.scene != gameObject.scene)
                throw new InvalidOperationException("Expected a district build scene copy.");
            try
            {
                bakedCurbVisualSummary = PrepareCurbVisuals();
                // The build scene owns the new meshes. Do not restore them
                // during teardown; Unity serializes the referenced meshes.
                curbVisualCopies.Clear();
            }
            catch
            {
                RestoreCurbVisuals();
                throw;
            }
        }
#endif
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
                // This is optional presentation repair, not a physics gate.
                if (!string.IsNullOrEmpty(bakedCurbVisualSummary))
                    Debug.Log("[ProceduralWorld] BUILD BAKED " + bakedCurbVisualSummary);
                else
                {
                    try { PrepareCurbVisuals(); }
                    catch (Exception ex) { RestoreCurbVisuals(); Debug.LogWarning("[ProceduralWorld] CURB VISUAL skipped: " + ex.Message); }
                }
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
        private void OnDisable() { try { Finish(); } finally { RestoreCurbVisuals(); } }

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

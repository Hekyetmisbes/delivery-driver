using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using NUnit.Framework;
using TrafficSystem.Spline;
using UnityEngine;
using Object = UnityEngine.Object;

namespace DeliveryDriver.Tests
{
    public sealed class BatchRoadGeometryTests
    {
        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        public void GeneratedMouthSharesColliderEdgesAndPaintStaysOnAsphalt(bool sloped, bool twoRoads)
        {
            var root = new GameObject("Generated geometry fixture");
            var material = new Material(Shader.Find("Hidden/InternalErrorShader"));
            try
            {
                var center = Node(root.transform, "Center", new Vector3(-450f, .12f, -2660f));
                var parents = new Dictionary<RoadIntersection, Transform> { { center, root.transform } };
                var paths = new Dictionary<SplineRoad, List<Vector3>>();
                float[] angles = twoRoads ? new[] { 0f, 61f } : new[] { -90f, 32.9f, 90f, 136.5f };
                for (int i = 0; i < angles.Length; i++)
                {
                    float angle = angles[i] * Mathf.Deg2Rad;
                    float length = i == 3 ? 25f : 70f;
                    Vector3 dir = new Vector3(Mathf.Cos(angle), 0f, Mathf.Sin(angle));
                    var path = new List<Vector3>();
                    for (int step = 0; step <= 40; step++)
                    {
                        Vector3 delta = dir * (length * step / 40f);
                        if (sloped) delta.y = delta.x * .025f + delta.z * .045f;
                        path.Add(center.transform.position + delta);
                    }
                    var terminal = Node(root.transform, "Terminal " + i, path[path.Count - 1]);
                    bool reverse = i % 2 == 0;
                    if (reverse) path.Reverse();
                    var road = Child(root.transform, "Road " + i).AddComponent<SplineRoad>();
                    road.SetLinearPath(path);
                    road.startIntersection = reverse ? terminal : center;
                    road.endIntersection = reverse ? center : terminal;
                    terminal.RegisterConnectedRoad(road);
                    center.RegisterConnectedRoad(road);
                    paths.Add(road, path);
                    parents.Add(terminal, root.transform);
                }

                var tool = Type.GetType("DeliveryDriver.EditorTools.SimpleRoadPlacementTool, GameEditor", true);
                var bake = tool.GetMethod("BakePlannedRoads", BindingFlags.Static | BindingFlags.NonPublic);
                bake.Invoke(null, new object[] { paths, parents, new Rect(), 8.5f, 2.2f, 0f, material, material, material });

                var junction = root.transform.Find("Intersection_Center");
                var roads = paths.Keys.ToArray();
                var asphalt = roads.Select(r => Surface(r.transform.Find("Asphalt"))).ToList();
                var curb = roads.Select(r => Surface(r.transform.Find("Sidewalks"))).ToArray();
                if (twoRoads)
                {
                    Assert.That(junction, Is.Null);
                    AssertSameVertices(asphalt[0], asphalt[1], 7);
                    AssertSameVertices(curb[0], curb[1], 10);
                }
                else
                {
                    var junctionAsphalt = Surface(junction.Find("Asphalt"));
                    Surface(junction.Find("SidewalkBase"));
                    foreach (var roadAsphalt in asphalt) AssertSameVertices(roadAsphalt, junctionAsphalt, 7);
                    asphalt.Add(junctionAsphalt);
                }
                Physics.SyncTransforms();
                foreach (var road in roads)
                    AssertPaintOnSurface(road.transform.Find("Lane Markings"), asphalt, .015f);
                if (junction != null)
                {
                    AssertPaintOnSurface(junction.Find("Crosswalks"), asphalt, .027f);
                    var cwMesh = junction.Find("Crosswalks").GetComponent<MeshFilter>().sharedMesh;
                    var cwVerts = cwMesh.vertices;
                    var cwUvs = cwMesh.uv;
                    float maxSpan = 0f;
                    for (int a = 0; a < cwVerts.Length; a++)
                    {
                        if (cwUvs[a].y > .01f) continue;
                        for (int b = 0; b < cwVerts.Length; b++)
                        {
                            if (cwUvs[b].y < .99f || Mathf.Abs(cwUvs[a].x - cwUvs[b].x) > .05f) continue;
                            float d = Vector2.Distance(new Vector2(cwVerts[a].x, cwVerts[a].z), new Vector2(cwVerts[b].x, cwVerts[b].z));
                            if (d < 5f) maxSpan = Mathf.Max(maxSpan, d);
                        }
                    }
                    Assert.That(maxSpan, Is.GreaterThanOrEqualTo(4.19f), "Long arms should receive natural 4.2m crosswalks.");
                }
            }
            finally
            {
                foreach (var mesh in root.GetComponentsInChildren<MeshFilter>(true)
                    .Select(f => f.sharedMesh).Where(m => m != null).Distinct())
                    Object.DestroyImmediate(mesh);
                Object.DestroyImmediate(material);
                Object.DestroyImmediate(root);
            }
        }

        private static GameObject Child(Transform parent, string name)
        {
            var go = new GameObject(name);
            go.transform.SetParent(parent, false);
            return go;
        }

        private static RoadIntersection Node(Transform parent, string name, Vector3 position)
        {
            var node = Child(parent, name).AddComponent<RoadIntersection>();
            node.transform.position = position;
            return node;
        }

        private static MeshCollider Surface(Transform transform)
        {
            Assert.That(transform, Is.Not.Null);
            var collider = transform.GetComponent<MeshCollider>();
            Assert.That(collider, Is.Not.Null);
            Assert.That(collider.sharedMesh, Is.SameAs(transform.GetComponent<MeshFilter>().sharedMesh));
            return collider;
        }

        private static void AssertSameVertices(MeshCollider first, MeshCollider other, int count)
        {
            var otherVertices = other.sharedMesh.vertices;
            int common = first.sharedMesh.vertices.Distinct()
                .Count(p => otherVertices.Any(q => (p - q).sqrMagnitude < 1e-10f));
            Assert.That(common, Is.GreaterThanOrEqualTo(count), first.transform.parent.name);
        }

        private static void AssertPaintOnSurface(Transform paint, List<MeshCollider> asphalt, float lift)
        {
            var mesh = paint.GetComponent<MeshFilter>().sharedMesh;
            var vertices = mesh.vertices;
            var indices = mesh.triangles;
            Assert.That(indices, Is.Not.Empty, paint.name);
            for (int i = 0; i < indices.Length; i += 3)
            {
                Vector3 a = vertices[indices[i]], b = vertices[indices[i + 1]], c = vertices[indices[i + 2]];
                Vector3 cross = Vector3.Cross(b - a, c - a);
                Assert.That(cross.y, Is.GreaterThan(0f), paint.name);
                float maxEdge = Mathf.Max(Vector3.Distance(a, b), Mathf.Max(Vector3.Distance(a, c), Vector3.Distance(b, c)));
                Assert.That(cross.magnitude / maxEdge, Is.GreaterThanOrEqualTo(0.001f),
                    paint.parent.name + "/" + paint.name + " sub-1mm sliver");
                Vector3 p = (a + b + c) / 3f;
                var ray = new Ray(p + Vector3.up, Vector3.down);
                bool supported = asphalt.Any(s => s.Raycast(ray, out var hit, 2f) && Mathf.Abs(p.y - hit.point.y - lift) < .001f);
                Assert.That(supported, Is.True, paint.parent.name + "/" + paint.name + " at " + p.ToString("F4"));
            }
        }
    }
}

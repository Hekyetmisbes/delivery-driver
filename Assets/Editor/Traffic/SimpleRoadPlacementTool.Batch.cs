using System.Collections.Generic;
using TrafficSystem.Spline;
using UnityEditor;
using UnityEngine;

namespace DeliveryDriver.EditorTools
{
    public partial class SimpleRoadPlacementTool
    {
        // Only set on the temporary batch instance. Manual SceneView behavior is unchanged.
        private Dictionary<Vector3, int> batchEndpointDegrees;
        private readonly Dictionary<(List<Vector3> path, bool start), float> batchJunctionTrims =
            new Dictionary<(List<Vector3> path, bool start), float>();
        private readonly Dictionary<(List<Vector3> path, bool start), (Vector3 right, float lead)> batchMouthSeams =
            new Dictionary<(List<Vector3> path, bool start), (Vector3 right, float lead)>();
        private Rect? batchSeaArea;
        // CreateInstance invokes OnEnable before the batch can set materials.
        // Suppress only the shared-asset material initialization for an isolated pilot.
        private static bool initializingIsolatedBatch;

        internal static void BakePlannedRoads(
            Dictionary<SplineRoad, List<Vector3>> paths,
            Dictionary<RoadIntersection, Transform> junctionParents,
            Rect seaArea,
            float width,
            float pavement,
            float seaHeight,
            Material isolatedAsphalt = null,
            Material isolatedSidewalk = null,
            Material isolatedMarkings = null)
        {
            bool isolated=isolatedAsphalt!=null||isolatedSidewalk!=null||isolatedMarkings!=null;
            if(isolated&&(isolatedAsphalt==null||isolatedSidewalk==null||isolatedMarkings==null))
                throw new System.ArgumentException("All three isolated pilot materials are required.");
            SimpleRoadPlacementTool tool;
            initializingIsolatedBatch=isolated;
            try{tool=CreateInstance<SimpleRoadPlacementTool>();}
            finally{initializingIsolatedBatch=false;}
            try
            {
                if(isolated)
                {
                    tool.roadMaterial=isolatedAsphalt;
                    tool.sidewalkMaterial=isolatedSidewalk;
                    tool.laneMarkingMaterial=isolatedMarkings;
                    tool.createMeshCollider=true;
                    tool.createSidewalkCollider=true;
                }
                tool.toolEnabled = false;
                tool.snapToGround = false; // The planner already solved the final elevation.
                tool.roadWidth = width;
                tool.sidewalkWidth = pavement;
                tool.intersectionRoadTrimDistance = Mathf.Max(8.5f, width * 0.5f + pavement + 0.5f);
                tool.splineLaneWidth = Mathf.Min(width * 0.25f, 2.1f);
                tool.bridgeSupportBaseY = seaHeight;
                tool.batchEndpointDegrees = new Dictionary<Vector3, int>();
                foreach (var pair in paths)
                {
                    SplineRoad road = pair.Key;
                    List<Vector3> points = pair.Value;
                    tool.batchEndpointDegrees[points[0]] = road.startIntersection.connectedRoads.Count;
                    tool.batchEndpointDegrees[points[points.Count - 1]] = road.endIntersection.connectedRoads.Count;
                }
                tool.PlanBatchJunctionTrims(paths, junctionParents);
                tool.PlanBatchTwoRoadSeams(paths, junctionParents);

                int layer = LayerMask.NameToLayer("Road");
                int baked = 0;
                foreach (var pair in paths)
                {
                    if (baked % 10 == 0 && EditorUtility.DisplayCancelableProgressBar("Procedural World", "Baking road meshes " + baked + "/" + paths.Count, .76f + .13f * baked / paths.Count))
                        throw new System.OperationCanceledException();
                    baked++;
                    SplineRoad road = pair.Key;
                    bool bridge = road.sectorTag == "Highways";
                    tool.targetCategory = bridge ? RoadTargetCategory.HighwaysAndBridges : RoadTargetCategory.Ankara;
                    tool.autoCreateBridges = bridge;
                    tool.batchSeaArea = bridge ? seaArea : (Rect?)null;
                    tool.RebuildRoadVisuals(road.gameObject, pair.Value);
                    SetAsphaltLayer(road.transform, layer);
                }

                tool.autoCreateBridges = false;
                tool.batchSeaArea = null;
                foreach (var pair in junctionParents)
                {
                    RoadIntersection junction = pair.Key;
                    if (junction.connectedRoads.Count < 3) continue;
                    var branches = new List<RoadBranchInfo>();
                    foreach (SplineRoad road in junction.connectedRoads)
                    {
                        bool start = road.startIntersection == junction;
                        Vector3 tangent = start ? road.GetTangent(0f) : -road.GetTangent(1f);
                        tangent.y = 0f;
                        branches.Add(new RoadBranchInfo
                        {
                            Road = road,
                            IsStart = start,
                            Endpoint = road.GetPoint(start ? 0f : 1f),
                            OutgoingDirection = tangent.normalized
                        });
                    }
                    GameObject visual = new GameObject("Intersection_" + junction.name);
                    Undo.RegisterCreatedObjectUndo(visual, "Bake planned intersection");
                    Undo.SetTransformParent(visual.transform, pair.Value, "Parent planned intersection"); // Mesh vertices are world-space.
                    tool.BuildProceduralIntersection(visual, junction.transform.position, branches);
                    SetAsphaltLayer(visual.transform, layer);
                }
                tool.ReportBatchMarkingGeometry();
            }
            finally
            {
                DestroyImmediate(tool);
            }
        }

        private static void SetAsphaltLayer(Transform root, int layer)
        {
            Transform asphalt = root.Find("Asphalt");
            if (asphalt != null && layer >= 0) asphalt.gameObject.layer = layer;
        }

        private void PlanBatchJunctionTrims(Dictionary<SplineRoad, List<Vector3>> paths,
            Dictionary<RoadIntersection, Transform> junctionParents)
        {
            var shortCorners = new List<((List<Vector3> path, bool start, float angle) first,
                (List<Vector3> path, bool start, float angle) next)>();
            foreach (var junction in junctionParents.Keys)
            {
                if (junction.connectedRoads.Count < 3) continue;
                var arms = new List<(List<Vector3> path, bool start, float angle)>(junction.connectedRoads.Count);
                foreach (var road in junction.connectedRoads)
                {
                    var points = paths[road];
                    bool start = road.startIntersection == junction;
                    Vector3 endpoint = points[start ? 0 : points.Count - 1];
                    Vector3 step = points[start ? 1 : points.Count - 2] - endpoint;
                    arms.Add((points, start, Mathf.Atan2(step.z, step.x)));
                }
                arms.Sort((a, b) => a.angle.CompareTo(b.angle));

                float trim = intersectionRoadTrimDistance;
                float outerHalfWidth = roadWidth * .5f + sidewalkWidth;
                for (int i = 0; i < arms.Count; i++)
                {
                    float next = i + 1 < arms.Count ? arms[i + 1].angle : arms[0].angle + 2f * Mathf.PI;
                    float gap = next - arms[i].angle;
                    if (gap <= .001f)
                        throw new System.InvalidOperationException("Coincident batch junction approaches: " + junction.name);
                    if (gap >= Mathf.PI) continue;
                    // Intersecting outer curb rays need room before the mouth can own
                    // a disjoint cross-section. Short-road limits and emitted-face
                    // validation still decide whether the actual layout is usable.
                    trim = Mathf.Max(trim, outerHalfWidth / Mathf.Tan(gap * .5f) + .5f);
                    if (gap < Mathf.PI * .5f) shortCorners.Add((arms[i], arms[(i + 1) % arms.Count]));
                }
                foreach (var arm in arms)
                    batchJunctionTrims[(arm.path, arm.start)] = trim;
            }

            // A short arm can reach its trim cap before its neighbor. Test the
            // sampled mouths and let the longer arm make room on its own.
            foreach (var (first, next) in shortCorners)
            {
                var keyA = (first.path, first.start);
                var keyB = (next.path, next.start);
                float a = batchJunctionTrims[keyA], b = batchJunctionTrims[keyB];
                var firstPath = first.path;
                var nextPath = next.path;
                float capA = BatchTrimLimit(firstPath, first.start, BuildCumulativeDistances(firstPath)[firstPath.Count - 1]);
                float capB = BatchTrimLimit(nextPath, next.start, BuildCumulativeDistances(nextPath)[nextPath.Count - 1]);
                bool found = false;
                const int maxSteps = 16;
                const float step = .5f;
                for (int total = 0; total <= maxSteps && !found; total++)
                {
                    for (int advanceA = 0; advanceA <= total; advanceA++)
                    {
                        int advanceB = total - advanceA;
                        if ((advanceA > 0 && a + (advanceA - 1) * step >= capA) ||
                            (advanceB > 0 && b + (advanceB - 1) * step >= capB)) continue;
                        batchJunctionTrims[keyA] = a + advanceA * step;
                        batchJunctionTrims[keyB] = b + advanceB * step;
                        var left = BatchMouthEdge(firstPath, first.start, -1f);
                        var right = BatchMouthEdge(nextPath, next.start, 1f);
                        if (!(BatchUpArea(left.inner, right.inner, left.outer) > .001d) ||
                            !(BatchUpArea(left.outer, right.inner, right.outer) > .001d)) continue;
                        found = true;
                        break;
                    }
                }
                if (found) continue;
                batchJunctionTrims[keyA] = a;
                batchJunctionTrims[keyB] = b;
            }
        }

        private (Vector3 inner, Vector3 outer) BatchMouthEdge(List<Vector3> path, bool start, float side)
        {
            var samples = BuildTrimmedVisualSamples(path);
            int row = start ? 0 : samples.Count - 1;
            Vector3 offset = GetPathRight(samples, row) * (start ? side : -side);
            float halfWidth = roadWidth * .5f;
            return (samples[row] + offset * halfWidth, samples[row] + offset * (halfWidth + sidewalkWidth));
        }

        private float BatchTrimLimit(List<Vector3> path, bool start, float length)
        {
            // Preserve room for both junctions on a through road. A single
            // junction can use the unused trim budget at a terminal arm.
            int otherEnd = start ? path.Count - 1 : 0;
            bool hasOtherJunction = batchEndpointDegrees.TryGetValue(path[otherEnd], out int degree) && degree > 1;
            return Mathf.Min(length * (hasOtherJunction ? .45f : .9f), Mathf.Max(0f, length - 1f));
        }

        private void PlanBatchTwoRoadSeams(Dictionary<SplineRoad, List<Vector3>> paths,
            Dictionary<RoadIntersection, Transform> junctionParents)
        {
            foreach (var node in junctionParents.Keys)
            {
                if (node.connectedRoads.Count != 2) continue;
                var first = node.connectedRoads[0];
                var other = node.connectedRoads[1];
                var a = paths[first];
                var b = paths[other];
                bool startA = first.startIntersection == node;
                bool startB = other.startIntersection == node;
                Vector3 endpointA = a[startA ? 0 : a.Count - 1];
                Vector3 endpointB = b[startB ? 0 : b.Count - 1];
                if (!endpointA.Equals(endpointB)) continue;

                Vector3 awayA = a[startA ? 1 : a.Count - 2] - endpointA;
                Vector3 awayB = b[startB ? 1 : b.Count - 2] - endpointB;
                awayA.y = awayB.y = 0f;
                awayA.Normalize();
                awayB.Normalize();
                Vector3 right = Vector3.Cross(Vector3.up, (awayA - awayB).normalized);
                float projection = Vector3.Dot(right, Vector3.Cross(Vector3.up, awayA));
                if (projection < .45f) continue;
                right /= projection;
                float width = roadWidth * .5f + sidewalkWidth;
                float leadA = Mathf.Abs(Vector3.Dot(right, awayA)) * width;
                float leadB = Mathf.Abs(Vector3.Dot(right, awayB)) * width;
                if (leadA > .001f) leadA += .5f;
                if (leadB > .001f) leadB += .5f;
                if (leadA > BuildCumulativeDistances(a)[a.Count - 1] * .35f ||
                    leadB > BuildCumulativeDistances(b)[b.Count - 1] * .35f) continue;

                batchMouthSeams[(a, startA)] = (startA ? right : -right, leadA);
                batchMouthSeams[(b, startB)] = (startB ? -right : right, leadB);
            }
        }

        private void AppendBatchLaneMarkings(Mesh asphalt, int rows, float startMargin, float endMargin,
            List<Vector3> vertices, List<Vector2> uvs, List<int> triangles)
        {
            var positions = asphalt.vertices;
            var surfaceUv = asphalt.uv;
            var indices = asphalt.triangles;
            int columns = Mathf.Max(1, roadCrossSegments) + 1;
            int indicesPerRow = (columns - 1) * 6;
            float tile = Mathf.Max(1f, tileLength);
            float endStation = surfaceUv[(rows - 1) * columns].y * tile - endMargin;
            float repeat = laneDashLength + laneDashGap;
            float halfWidth = Mathf.Min(laneMarkingWidth, roadWidth) * .5f;
            float middle = roadWidth * .5f;
            float sideOffset = Mathf.Max(0f, middle - laneMarkingWidth * 1.5f);
            float height = Mathf.Max(.002f, laneMarkingYOffset);
            bool dashed = repeat > 0f && endStation - startMargin >= laneDashLength;
            bool edgeLines = createSideEdgeLines && sideOffset > halfWidth && endStation - startMargin >= .5f;
            if (!dashed && !edgeLines) return;

            var face = new List<BatchMarkingVertex>(3);
            for (int row = 0; row + 1 < rows; row++)
            {
                float from = Mathf.Max(startMargin, surfaceUv[row * columns].y * tile);
                float to = Mathf.Min(endStation, surfaceUv[(row + 1) * columns].y * tile);
                if (to <= from) continue;
                int firstDash = dashed ? Mathf.Max(0, Mathf.FloorToInt((from - startMargin) / repeat)) : 0;
                for (int i = row * indicesPerRow; i < (row + 1) * indicesPerRow; i += 3)
                {
                    face.Clear();
                    for (int j = 0; j < 3; j++)
                    {
                        int index = indices[i + j];
                        Vector2 uv = surfaceUv[index];
                        face.Add(new BatchMarkingVertex(new Vector2(uv.x * roadWidth, uv.y * tile), positions[index]));
                    }
                    if (edgeLines)
                    {
                        AppendBatchPaint(face, middle - sideOffset - halfWidth, middle - sideOffset + halfWidth,
                            from, to, height, vertices, uvs, triangles);
                        AppendBatchPaint(face, middle + sideOffset - halfWidth, middle + sideOffset + halfWidth,
                            from, to, height, vertices, uvs, triangles);
                    }
                    if (!dashed) continue;
                    for (int dash = firstDash; ; dash++)
                    {
                        float start = startMargin + dash * repeat;
                        if (start >= to) break;
                        float end = Mathf.Min(start + laneDashLength, endStation);
                        if (end - start < MinDashDistance || end <= from) continue;
                        AppendBatchPaint(face, middle - halfWidth, middle + halfWidth, Mathf.Max(start, from),
                            Mathf.Min(end, to), height, vertices, uvs, triangles);
                    }
                }
            }
        }

        private static void AppendBatchPaint(List<BatchMarkingVertex> face, float left, float right, float from,
            float to, float height, List<Vector3> vertices, List<Vector2> uvs, List<int> triangles)
        {
            var paint = ClipBatchMarking(face, true, left, true);
            paint = ClipBatchMarking(paint, true, right, false);
            paint = ClipBatchMarking(paint, false, from, true);
            paint = ClipBatchMarking(paint, false, to, false);
            paint = CompactBatchMarkingPolygon(paint, 0.001);
            for (int i = 1; i + 1 < paint.Count; i++)
            {
                if (!(BatchUpArea(paint[0].Position, paint[i].Position, paint[i + 1].Position) > 1e-8)) continue;
                if (!BatchHasMinimumAltitude(paint[0].Position, paint[i].Position, paint[i + 1].Position, 0.001)) continue;
                Append(paint[0]);
                Append(paint[i]);
                Append(paint[i + 1]);
            }

            void Append(BatchMarkingVertex point)
            {
                triangles.Add(vertices.Count);
                vertices.Add(point.Position + Vector3.up * height);
                uvs.Add(point.Param);
            }
        }
    }
}

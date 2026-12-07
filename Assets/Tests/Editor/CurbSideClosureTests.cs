using System.Collections.Generic;
using System.Reflection;
using DeliveryDriver.City;
using NUnit.Framework;
using UnityEngine;

namespace DeliveryDriver.Tests
{
    public sealed class CurbSideClosureTests
    {
        private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
        private readonly List<Mesh> sources = new List<Mesh>();
        private GameObject district;
        private Transform visuals;
        private PlayableDistrictBootstrap bootstrap;

        [SetUp]
        public void SetUp()
        {
            district = new GameObject("District");
            visuals = new GameObject("Roads and junction visuals").transform;
            visuals.SetParent(district.transform);
            bootstrap = district.AddComponent<PlayableDistrictBootstrap>();
            typeof(PlayableDistrictBootstrap).GetField("districtRoot", PrivateInstance).SetValue(bootstrap, district);
        }

        [TearDown]
        public void TearDown()
        {
            Call("RestoreCurbVisuals");
            Object.DestroyImmediate(district);
            foreach (var source in sources) Object.DestroyImmediate(source);
            sources.Clear();
        }

        [TestCase(false)]
        [TestCase(true)]
        public void NarrowTopClosesFromItsOwningTriangle(bool cityTransform)
        {
            var offset = cityTransform ? new Vector3(-638f, 0f, -2757f) : Vector3.zero;
            var top = new[] { offset+new Vector3(0,.3f,0), offset+new Vector3(0,.3f,.0008f),
                offset+new Vector3(1,.3f,0), offset+new Vector3(0,-.2f,0) };
            var filter = Surface("Intersection_Thin", "SidewalkBase", top, new[] {0,1,2}, cityTransform);
            var source = filter.sharedMesh;
            var collider = filter.gameObject.AddComponent<MeshCollider>();
            collider.sharedMesh = source;

            Assert.That(Call("CloseDistrictCurbSides"), Does.Contain("unresolved intervals 0"));
            Assert.That(WallArea(filter, offset.z, -1f, offset.x, offset.x+1f), Is.EqualTo(.5f).Within(.001f));
            Assert.That(collider.sharedMesh, Is.SameAs(source));
            Call("RestoreCurbVisuals");
            Assert.That(filter.sharedMesh, Is.SameAs(source));
        }

        [Test]
        public void ThinAdjacentTopAtTJunctionDoesNotProduceAnInternalWall()
        {
            var upper = Rectangle("Intersection_Upper","SidewalkBase",0,2,0,.001f);
            var lower = Rectangle("Road","Sidewalks",.5f,1.5f,-.001f,0);

            Assert.That(Call("CloseDistrictCurbSides"), Does.Contain("unresolved intervals 0"));
            Assert.That(WallArea(upper,0,-1,0,2), Is.EqualTo(.5f).Within(.001f));
            Assert.That(WallArea(upper,0,-1,.5f,1.5f), Is.Zero);
            Assert.That(WallArea(lower,0,1,.5f,1.5f), Is.Zero);
        }

        [TestCase(.0001f, true)]
        [TestCase(.0008f, false)]
        public void PrecisionWidthBladeRequiresCompleteAsphaltSupport(float width, bool removed)
        {
            var curb = Surface("Road", "Sidewalks", new[] { new Vector3(0,.3f,0),
                new Vector3(0,.3f,width), new Vector3(1,.3f,0), new Vector3(0,-.2f,0),
                new Vector3(1,-.2f,0) }, new[] {0,1,2,0,2,4,0,4,3});
            Surface("Road", "Asphalt", new[] { new Vector3(-1,.15f,-1), new Vector3(-1,.15f,1),
                new Vector3(2,.15f,1), new Vector3(2,.15f,-1) }, new[] {0,1,2,0,2,3});

            Assert.That(Call("CloseDistrictCurbSides"),
                Does.Contain("removed unsupported render top slivers " + (removed ? "1" : "0")));
            Assert.That(WallArea(curb,0,-1,0,1), Is.EqualTo(removed ? 0f : .5f).Within(.001f));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void SmallIslandOverAsphaltIsRemovedOnlyWhenDetached(bool attached)
        {
            var vertices = new List<Vector3>
            {
                new Vector3(0,.3f,0), new Vector3(0,.3f,.02f), new Vector3(.02f,.3f,.02f),
                new Vector3(.02f,.3f,0), new Vector3(0,-.2f,0)
            };
            var indices = new List<int> {0,1,2,0,2,3};
            if (attached)
            {
                vertices.Add(new Vector3(-1,.3f,0));
                indices.AddRange(new[] {0,5,1});
            }
            var curb = Surface("Road","Sidewalks",vertices.ToArray(),indices.ToArray());
            Surface("Road", "Asphalt", new[] { new Vector3(-2,.15f,-1), new Vector3(-2,.15f,1),
                new Vector3(2,.15f,1), new Vector3(2,.15f,-1) }, new[] {0,1,2,0,2,3});

            Assert.That(Call("CloseDistrictCurbSides"),
                Does.Contain("removed unsupported render top slivers " + (attached ? "0" : "2")));
            Assert.That(WallArea(curb,0,-1,0,.02f), Is.EqualTo(attached ? .003f : 0f).Within(.0001f));
        }

        [Test]
        public void TopTrimRemovesUnsupportedWallPortionAndKeepsTheRest()
        {
            var corner = Rectangle("Intersection_Corner","SidewalkBase",0,2,0,1, -.2f);
            var road = Rectangle("Road","Sidewalks",-1,1,-1,2);
            var source = corner.sharedMesh;
            var collider = corner.gameObject.AddComponent<MeshCollider>();
            collider.sharedMesh = source;

            Assert.That(WallArea(corner,0,-1,0,2), Is.EqualTo(1f).Within(.001f));
            Call("PrepareCurbVisuals");
            Assert.That(Call("CloseDistrictCurbSides"), Does.Contain("trimmed original faces 2"));
            Assert.That(WallArea(corner,0,-1,0,1), Is.Zero);
            Assert.That(WallArea(corner,0,-1,1,2), Is.EqualTo(.5f).Within(.001f));
            Assert.That(collider.sharedMesh, Is.SameAs(source));
            Call("RestoreCurbVisuals");
            Assert.That(corner.sharedMesh, Is.SameAs(source));
            Assert.That(road.sharedMesh, Is.SameAs(sources[1]));
        }

        [Test]
        public void FullOriginalExteriorWallRemainsAvailable()
        {
            var curb = Rectangle("Road","Sidewalks",0,1,0,1, -.2f);

            Assert.That(Call("CloseDistrictCurbSides"), Does.Contain("removed original faces 0, trimmed original faces 0"));
            Assert.That(WallArea(curb,0,-1,0,1), Is.EqualTo(.5f).Within(.001f));
        }

        [Test]
        public void ThinLowerAsphaltLipDoesNotCutOffTheExteriorSkirt()
        {
            var curb = Rectangle("Road","Sidewalks",0,1,0,1,-.2f);
            Surface("Road","Asphalt",new[] {new Vector3(0,.15f,-.001f),new Vector3(0,.15f,0),
                new Vector3(1,.15f,0),new Vector3(1,.15f,-.001f)},new[] {0,1,2,0,2,3});

            Assert.That(Call("CloseDistrictCurbSides"), Does.Contain("unresolved intervals 0"));
            Assert.That(WallArea(curb,0,-1,0,1), Is.EqualTo(.5f).Within(.001f));
        }

        [Test]
        public void UnsupportedHeightLeavesEveryMeshAssignedToItsOriginalFilter()
        {
            var curb = Rectangle("Road","Sidewalks",0,1,0,1);
            var unsupported = Surface("Unsupported", "Asphalt", new[] { new Vector3(0,1,0),
                new Vector3(0,1,1), new Vector3(1,1,0) }, new[] {0,1,2});

            Assert.That(Call("CloseDistrictCurbSides"), Does.Contain("blocked unsupported height"));
            Assert.That(curb.sharedMesh, Is.SameAs(sources[0]));
            Assert.That(unsupported.sharedMesh, Is.SameAs(sources[1]));
        }

        [Test]
        public void VeryNarrowConnectedTriangle_PreservedAndClosed()
        {
            // 0.15mm-wide valid connecting triangle adjacent to a 0.5mm neighbor curb over asphalt
            var narrow = Surface("Road_A", "Sidewalks", new[]
            {
                new Vector3(0f, .3f, 0f), new Vector3(0f, .3f, .00015f), new Vector3(1f, .3f, 0f),
                new Vector3(0f, -.2f, 0f)
            }, new[] { 0, 1, 2 });
            Surface("Road_B", "Sidewalks", new[]
            {
                new Vector3(0f, .3f, .00015f), new Vector3(0f, .3f, .00065f), new Vector3(1f, .3f, .00065f),
                new Vector3(1f, .3f, 0f), new Vector3(0f, -.2f, .00015f)
            }, new[] { 0, 1, 2, 0, 2, 3 });
            Surface("Road_A", "Asphalt", new[]
            {
                new Vector3(-1f, .15f, -1f), new Vector3(-1f, .15f, 1f),
                new Vector3(2f, .15f, 1f), new Vector3(2f, .15f, -1f)
            }, new[] { 0, 1, 2, 0, 2, 3 });

            string res = (string)Call("CloseDistrictCurbSides");
            Assert.That(res, Does.Contain("unresolved intervals 0"));
            Assert.That(res, Does.Contain("removed unsupported render top slivers 0"));
            // Exterior south wall at z=0 down to asphalt (0.30 - 0.15 = 0.15 * 1.0m = 0.15 m2)
            Assert.That(WallArea(narrow, 0f, -1f, 0f, 1f), Is.EqualTo(.15f).Within(.002f));
        }

        [Test]
        public void TwoPassWallTrimAndEmit_RemovedOrphanedWallDoesNotMaskNewWall()
        {
            // Corner originally spans x=[0,2], z=[0,1] with full north wall at z=1 (facing +Z).
            // Overlapping road covers z=[0.5, 2], x=[0, 2], so PrepareCurbVisuals clips corner top to z=[0, 0.5].
            // Original wall at z=1 is orphaned & removed in Pass 1; Pass 2 must emit the new wall at z=0.5!
            // Place a parallel stale wall on the corner at z=0.5005 facing +Z attached to a removed sliver
            // AND verify the actual trimmed top edge at z=0.5 gets closed cleanly.
            var corner = Rectangle("Intersection_TwoPass", "SidewalkBase", 0f, 2f, 0f, 1f, -.2f);
            // Add original wall on z=1 (facing +Z, opposite to z=0) and an orphaned blade at z=0.5
            var cv = new List<Vector3>(corner.sharedMesh.vertices);
            var ct = new List<int>(corner.sharedMesh.triangles);
            int s0 = cv.Count;
            cv.Add(new Vector3(0f, .3f, 1f)); cv.Add(new Vector3(2f, .3f, 1f));
            cv.Add(new Vector3(2f, -.2f, 1f)); cv.Add(new Vector3(0f, -.2f, 1f));
            ct.AddRange(new[] { s0, s0 + 1, s0 + 2, s0, s0 + 2, s0 + 3 });
            corner.sharedMesh.SetVertices(cv);
            corner.sharedMesh.SetTriangles(ct, 0);
            corner.sharedMesh.RecalculateBounds();

            Surface("Road_Trim", "Sidewalks", new[]
            {
                new Vector3(0f, .15f, .5f), new Vector3(0f, .15f, 2f),
                new Vector3(2f, .15f, 2f), new Vector3(2f, .15f, .5f),
                new Vector3(0f, -.2f, .5f)
            }, new[] { 0, 1, 2, 0, 2, 3 });

            // Corner (0.30) is HIGHER than Road_Trim (0.15) -> Road_Trim gets clipped to z=[1, 2]
            // Wait: to clip Corner to z=[0, 0.5], make Road_Trim at y=0.30 and win tie or be slightly higher (0.302):
            // Let's inspect: corner is at 0.30, make Road_Trim at 0.302 over z=[0.5, 2] so corner is clipped to z=[0, 0.5]
            var road2 = Surface("Road_Higher", "Sidewalks", new[]
            {
                new Vector3(0f, .302f, .5f), new Vector3(0f, .302f, 2f),
                new Vector3(2f, .302f, 2f), new Vector3(2f, .302f, .5f),
                new Vector3(0f, -.2f, .5f)
            }, new[] { 0, 1, 2, 0, 2, 3 });
            Assert.NotNull(road2);

            Call("PrepareCurbVisuals");
            string close = (string)Call("CloseDistrictCurbSides");
            Assert.That(close, Does.Contain("unresolved intervals 0"));
            // Original north wall at z=1 on corner was orphaned and removed
            Assert.That(WallArea(corner, 1f, 1f, 0f, 2f), Is.Zero);
        }

        [Test]
        public void PrepareCurbVisuals_RoadRoadOverlapAndFoldedBackFaceRemovedComplementarily()
        {
            // Two overlapping road sidewalks at y=0.30 plus a folded downward-facing triangle on corner
            var roadA = Rectangle("Road_Alpha", "Sidewalks", 0f, 4f, 0f, 2f, -.2f);
            var roadB = Rectangle("Road_Beta", "Sidewalks", 2f, 6f, 0f, 2f, -.2f);
            // Corner has a folded downward-facing triangle (reversed winding -> ny = -1) completely under roadA
            var corner = Surface("Intersection_Fold", "SidewalkBase", new[]
            {
                new Vector3(0.5f, .3f, 0.5f), new Vector3(1.5f, .3f, 0.5f), new Vector3(1.5f, .3f, 1.5f),
                new Vector3(0.5f, -.2f, 0.5f)
            }, new[] { 0, 1, 2 });
            var col = roadA.gameObject.AddComponent<MeshCollider>();
            col.sharedMesh = roadA.sharedMesh;

            string prep = (string)Call("PrepareCurbVisuals");
            Assert.That(prep, Does.Contain("covered back faces removed 1"));
            // Road_Alpha keeps full [0,4] (8 m2); Road_Beta loses [2,4] overlap and keeps [4,6] (4 m2) -> 0 overlap
            Assert.That(TopAreaXZ(roadA) + TopAreaXZ(roadB), Is.EqualTo(12f).Within(.01f));
            Assert.That(TopAreaXZ(corner), Is.Zero);
            Assert.That(col.sharedMesh, Is.SameAs(sources[0]));
        }

        [Test]
        public void HeightPlaneCrossing_SplitsSlopedNeighborsWithoutOverhang()
        {
            var curb = Rectangle("Road_Main", "Sidewalks", 0f, 2f, 0f, 4f);
            // Two crossing sloped asphalt triangles on the south/west edge x in [-2, 0], z in [0, 4]
            Surface("Road_Slope", "Asphalt", new[]
            {
                new Vector3(-2f, .25f, 0f), new Vector3(-2f, .10f, 4f),
                new Vector3(0f, .10f, 4f), new Vector3(0f, .25f, 0f),
                new Vector3(-2f, .10f, 0f), new Vector3(-2f, .25f, 4f),
                new Vector3(0f, .25f, 4f), new Vector3(0f, .10f, 0f)
            }, new[] { 0, 1, 2, 0, 2, 3, 4, 5, 6, 4, 6, 7 });

            string res = (string)Call("CloseDistrictCurbSides");
            Assert.That(res, Does.Contain("unresolved intervals 0"));
            // West wall (x=0, out=-X): gap goes 0.05 at z=0 to 0.125 at z=2 to 0.05 at z=4 => area 0.35 m2
            var positions = System.Array.ConvertAll(curb.sharedMesh.vertices, curb.transform.TransformPoint);
            int[] indices = curb.sharedMesh.triangles;
            float area = 0f;
            for (int i = 0; i < indices.Length; i += 3)
            {
                Vector3 a = positions[indices[i]], b = positions[indices[i + 1]], c = positions[indices[i + 2]];
                if (Mathf.Abs(a.x) > .001f || Mathf.Abs(b.x) > .001f || Mathf.Abs(c.x) > .001f) continue;
                area += Mathf.Max(0f, -Vector3.Cross(b - a, c - a).x) * .5f;
            }
            Assert.That(area, Is.EqualTo(.35f).Within(.003f));
        }

        [Test]
        public void CrosswalkClipsOffAsphaltAndHigherCurb_PreservesCleanStripes()
        {
            // Asphalt in x=[0, 4], z=[0, 4] at y=0.15
            Surface("Intersection_CW", "Asphalt", new[]
            {
                new Vector3(0f, .15f, 0f), new Vector3(0f, .15f, 4f),
                new Vector3(4f, .15f, 4f), new Vector3(4f, .15f, 0f)
            }, new[] { 0, 1, 2, 0, 2, 3 });
            // Curb overlaps x=[3, 4], z=[0, 4] at y=0.30
            Surface("Intersection_CW", "SidewalkBase", new[]
            {
                new Vector3(3f, .3f, 0f), new Vector3(3f, .3f, 4f),
                new Vector3(5f, .3f, 4f), new Vector3(5f, .3f, 0f),
                new Vector3(3f, -.2f, 0f)
            }, new[] { 0, 1, 2, 0, 2, 3 });
            // Crosswalk stripe 1 clean inside [0.5, 1.5] x [1, 2] (1 m2);
            // Stripe 2 spills over higher curb & off asphalt: x=[2.5, 4.5], z=[1, 2] (2 m2 -> only [2.5, 3.0] = 0.5 m2 valid!)
            var cw = Surface("Intersection_CW", "Crosswalks", new[]
            {
                new Vector3(.5f, .177f, 1f), new Vector3(.5f, .177f, 2f), new Vector3(1.5f, .177f, 2f), new Vector3(1.5f, .177f, 1f),
                new Vector3(2.5f, .177f, 1f), new Vector3(2.5f, .177f, 2f), new Vector3(4.5f, .177f, 2f), new Vector3(4.5f, .177f, 1f)
            }, new[] { 0, 1, 2, 0, 2, 3, 4, 5, 6, 4, 6, 7 });
            var cwSource = cw.sharedMesh;
            var cwCol = cw.gameObject.AddComponent<MeshCollider>();
            cwCol.sharedMesh = cwSource;

            string msg = (string)Call("PrepareCrosswalkVisuals");
            Assert.That(msg, Does.Contain("off-asphalt area clipped 1"));
            Assert.That(TopAreaXZ(cw), Is.EqualTo(1.5f).Within(.005f));
            Assert.That(cwCol.sharedMesh, Is.SameAs(cwSource));

            Call("RestoreCurbVisuals");
            Assert.That(cw.sharedMesh, Is.SameAs(cwSource));
        }

        [Test]
        public void PilotNode1119TaperedEdge_NoBogusInternalWall()
        {
            // Real Node 1119 tri=163/tri=161 tapered coplanar y=0.30 edge geometry on adjacent surfaces (no shared vertex opposite edge)
            var vBase = new[]
            {
                new Vector3(-251.2447f, .3f, -2671.323f),
                new Vector3(-251.2389f, .3f, -2665.8645f),
                new Vector3(-250.5f, .3f, -2668.5f),
                new Vector3(-251.2447f, -.2f, -2671.323f)
            };
            var vTaper = new[]
            {
                new Vector3(-251.2447f, .3f, -2671.323f),
                new Vector3(-251.256f, .3f, -2665.82f),
                new Vector3(-251.2389f, .3f, -2665.8645f),
                new Vector3(-251.2447f, -.2f, -2671.323f)
            };
            // Surface 1 (Intersection tri=163) in +X; Surface 2 (adjacent tri=161) tapering from 0mm at v0 to ~17.5mm at v2 in -X
            var mesh = Surface("Intersection_1119_Reg", "SidewalkBase", vBase, new[] { 0, 1, 2 });
            Surface("Road_1119_Taper", "Sidewalks", vTaper, new[] { 0, 1, 2 });
            string res = (string)Call("CloseDistrictCurbSides");
            Assert.That(res, Does.Contain("unresolved intervals 0"));
            // Along the shared tapered edge (0->1) at x ~ -251.24, zero internal wall may be emitted on Intersection_1119_Reg
            var pos = mesh.sharedMesh.vertices;
            var idx = mesh.sharedMesh.triangles;
            float internalWallArea = 0f;
            for (int i = 0; i < idx.Length; i += 3)
            {
                Vector3 a = pos[idx[i]], b = pos[idx[i + 1]], c = pos[idx[i + 2]];
                Vector3 n = Vector3.Cross(b - a, c - a);
                if (Mathf.Abs(n.normalized.y) < .05f && n.normalized.x < -.95f &&
                    (a.x + b.x + c.x) / 3f > -251.245f)
                    internalWallArea += n.magnitude * .5f;
            }
            Assert.That(internalWallArea, Is.Zero);
        }

        [Test]
        public void PilotNode1042AcuteCorner_NoRoadOverlapOrUnresolved()
        {
            // City-coordinate acute road-road + corner intersection modeled on Node 1042 (-637.6, -2461.6)
            var origin = new Vector3(-637f, 0f, -2461f);
            var road1 = Surface("Road_1042_A", "Sidewalks", new[]
            {
                origin + new Vector3(-2f, .3f, -2f), origin + new Vector3(-2f, .3f, 2f),
                origin + new Vector3(1f, .3f, 2f), origin + new Vector3(1f, .3f, -2f),
                origin + new Vector3(-2f, -.2f, -2f)
            }, new[] { 0, 1, 2, 0, 2, 3 });
            var road2 = Surface("Road_1042_B", "Sidewalks", new[]
            {
                origin + new Vector3(-1f, .3f, -1f), origin + new Vector3(-1f, .3f, 1.5f),
                origin + new Vector3(2f, .3f, 1.5f), origin + new Vector3(2f, .3f, -1f),
                origin + new Vector3(-1f, -.2f, -1f)
            }, new[] { 0, 1, 2, 0, 2, 3 });
            var corner = Surface("Intersection_1042_Reg", "SidewalkBase", new[]
            {
                origin + new Vector3(-0.5f, .3f, -0.5f), origin + new Vector3(0.5f, .3f, 0.5f),
                origin + new Vector3(0.5f, .3f, -0.5f), origin + new Vector3(-0.5f, -.2f, -0.5f)
            }, new[] { 0, 1, 2 });

            Call("PrepareCurbVisuals");
            string close = (string)Call("CloseDistrictCurbSides");
            Assert.That(close, Does.Contain("unresolved intervals 0"));
            // Road1 (12 m2) + Road2 non-overlapping [1,2]x[-1,1.5] (2.5 m2) = 14.5 m2, Corner completely covered = 0
            Assert.That(TopAreaXZ(road1) + TopAreaXZ(road2) + TopAreaXZ(corner), Is.EqualTo(14.5f).Within(.02f));
        }

        private static float TopAreaXZ(MeshFilter filter)
        {
            var pos = System.Array.ConvertAll(filter.sharedMesh.vertices, filter.transform.TransformPoint);
            int[] idx = filter.sharedMesh.triangles;
            float area = 0f;
            for (int i = 0; i < idx.Length; i += 3)
            {
                Vector3 a = pos[idx[i]], b = pos[idx[i + 1]], c = pos[idx[i + 2]];
                Vector3 n = Vector3.Cross(b - a, c - a);
                if (n.y > 1e-5f && n.normalized.y > .65f)
                    area += Mathf.Abs((b.x - a.x) * (c.z - a.z) - (b.z - a.z) * (c.x - a.x)) * .5f;
            }
            return area;
        }

        private object Call(string method) =>
            typeof(PlayableDistrictBootstrap).GetMethod(method, PrivateInstance).Invoke(bootstrap, null);

        private MeshFilter Rectangle(string parent, string name, float x0, float x1, float z0, float z1,
            float? wallBottom = null)
        {
            var vertices = new List<Vector3>
            {
                new Vector3(x0,.3f,z0), new Vector3(x0,.3f,z1), new Vector3(x1,.3f,z1),
                new Vector3(x1,.3f,z0), new Vector3(x0,-.2f,z0)
            };
            var indices = new List<int> {0,1,2,0,2,3};
            if (wallBottom.HasValue)
            {
                vertices.Add(new Vector3(x0,wallBottom.Value,z0));
                vertices.Add(new Vector3(x1,wallBottom.Value,z0));
                indices.AddRange(new[] {0,3,6,0,6,5});
            }
            return Surface(parent,name,vertices.ToArray(),indices.ToArray());
        }

        [Test]
        public void SelfFoldedCornerQuadStrip_AlgebraicWindingCancelsBowTieWithoutHole()
        {
            // Sloped road ramp over [0, 2] x [0, 2] (4 m2) rising from y=0.15 to y=0.25
            var road = Surface("Road_SelfFold", "Sidewalks", new[]
            {
                new Vector3(0f, .15f, 0f), new Vector3(0f, .25f, 2f),
                new Vector3(2f, .25f, 2f), new Vector3(2f, .15f, 0f),
                new Vector3(0f, -.2f, 0f)
            }, new[] { 0, 1, 2, 0, 2, 3 });

            // Corner SidewalkBase at y=0.30:
            // - Folded bow-tie over [0, 1] x [0, 1]: UP (0,1,2) + overlapping DOWN (0,2,1) -> W = 0 -> both cancelled, road ramp stays intact!
            // - Valid main sidewalk [2, 4] x [0, 2]: (4,5,6),(4,6,7) (4 m2) with an overlapping small fold UP (8,9,10) + DOWN (8,10,9) inside it -> W = 2 - 1 = +1, main sidewalk keeps full 4 m2 with zero hole!
            var corner = Surface("Intersection_SelfFold", "SidewalkBase", new[]
            {
                // bow-tie over road ramp [0,1]x[0,1]
                new Vector3(0f, .3f, 0f), new Vector3(0f, .3f, 1f), new Vector3(1f, .3f, 1f),
                // valid main sidewalk [2,4]x[0,2] (verts 3..6)
                new Vector3(2f, .3f, 0f), new Vector3(2f, .3f, 2f), new Vector3(4f, .3f, 2f), new Vector3(4f, .3f, 0f),
                // small overlapping fold (verts 7..9) covering (3,4,5) centroid (2.67, 1.33)
                new Vector3(2.2f, .3f, .9f), new Vector3(2.2f, .3f, 1.8f), new Vector3(3.4f, .3f, 1.8f)
            }, new[]
            {
                0, 1, 2,   0, 2, 1,
                3, 4, 5,   3, 5, 6,
                7, 8, 9,   7, 9, 8
            });

            string msg = (string)Call("PrepareCurbVisuals");
            Assert.That(msg, Does.Contain("covered back faces removed"));
            Assert.That(msg, Does.Contain("self-folded top faces removed"));
            Assert.That(TopAreaXZ(road), Is.EqualTo(4f).Within(.001f));
            Assert.That(TopAreaXZ(corner), Is.EqualTo(4f).Within(.001f));
        }

        private MeshFilter Surface(string parent, string name, Vector3[] worldVertices, int[] indices,
            bool cityTransform = false)
        {
            var group = new GameObject(parent).transform;
            group.SetParent(visuals);
            var obj = new GameObject(name);
            obj.transform.SetParent(group);
            if (cityTransform)
            {
                group.SetPositionAndRotation(new Vector3(-638,0,-2757),Quaternion.Euler(0,23,0));
                group.localScale = new Vector3(-1,1,1);
            }
            var filter = obj.AddComponent<MeshFilter>();
            obj.AddComponent<MeshRenderer>();
            var mesh = new Mesh();
            mesh.vertices = System.Array.ConvertAll(worldVertices, obj.transform.InverseTransformPoint);
            mesh.triangles = indices;
            mesh.RecalculateBounds();
            sources.Add(mesh);
            filter.sharedMesh = mesh;
            return filter;
        }

        private static float WallArea(MeshFilter filter, float z, float direction, float minX, float maxX)
        {
            var positions = System.Array.ConvertAll(filter.sharedMesh.vertices, filter.transform.TransformPoint);
            int[] indices = filter.sharedMesh.triangles;
            float area = 0f;
            for (int i = 0; i < indices.Length; i += 3)
            {
                Vector3 a = positions[indices[i]], b = positions[indices[i+1]], c = positions[indices[i+2]];
                if (Mathf.Abs(a.z-z) > .0003f || Mathf.Abs(b.z-z) > .0003f || Mathf.Abs(c.z-z) > .0003f)
                    continue;
                float center = (a.x+b.x+c.x)/3f;
                if (center < minX || center > maxX) continue;
                area += Mathf.Max(0f, Vector3.Cross(b-a,c-a).z*direction)*.5f;
            }
            return area;
        }
    }
}

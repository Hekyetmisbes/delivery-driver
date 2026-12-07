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

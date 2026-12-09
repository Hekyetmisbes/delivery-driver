using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using TrafficSystem;
using TrafficSystem.Spline;
using Unity.Profiling;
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

        private static bool IsCurbTop(Vector3 a, Vector3 b, Vector3 c, bool allowSlope)
        {
            if (!allowSlope) return IsFlatCurbTop(a,b,c);
            Vector3 n = Vector3.Cross(b-a,c-a);
            return n.y > 2f*CurbAreaTolerance && n.normalized.y > .65f;
        }

        private static bool SameCurbPlane(Vector3 a, Vector3 b, Vector3 c, Vector3[] mask, bool allowSlope)
        {
            if (allowSlope)
            {
                Vector3 n = Vector3.Cross(b-a,c-a).normalized;
                Vector3 m = Vector3.Cross(mask[1]-mask[0],mask[2]-mask[0]).normalized;
                if (Vector3.Dot(n,m) < .999f) return false;
                // Bound both planes across both triangles, not just the
                // shared height of flat faces. Do not delete a real step.
                foreach (Vector3 p in mask)
                    if (Mathf.Abs(Vector3.Dot(n,p-a)) > CurbPlaneTolerance) return false;
                return Mathf.Abs(Vector3.Dot(m,a-mask[0])) <= CurbPlaneTolerance &&
                    Mathf.Abs(Vector3.Dot(m,b-mask[0])) <= CurbPlaneTolerance &&
                    Mathf.Abs(Vector3.Dot(m,c-mask[0])) <= CurbPlaneTolerance;
            }
            float low = Mathf.Min(a.y,b.y,c.y,mask[0].y,mask[1].y,mask[2].y);
            float high = Mathf.Max(a.y,b.y,c.y,mask[0].y,mask[1].y,mask[2].y);
            return high - low <= CurbPlaneTolerance;
        }

        // Keep clipping coordinates in double precision until final mesh emission.
        // Do not discard small positive pieces while partitioning.
        private readonly struct CurbPoint
        {
            public readonly double X, Z;
            public CurbPoint(double x, double z) { X = x; Z = z; }
            public CurbPoint(Vector3 p) : this(p.x, p.z) { }
        }

        private static double CurbCross(CurbPoint a, CurbPoint b, CurbPoint p) =>
            (b.X-a.X)*(p.Z-a.Z) - (b.Z-a.Z)*(p.X-a.X);

        private static double CurbArea(List<CurbPoint> polygon)
        {
            double area = 0d;
            for (int i=1; i+1<polygon.Count; i++)
                area += CurbCross(polygon[0], polygon[i], polygon[i+1]);
            return Math.Abs(area)*.5d;
        }

        private static List<CurbPoint> CurbHalfPlane(List<CurbPoint> polygon, CurbPoint a,
            CurbPoint b, double sign, bool inside)
        {
            var result = new List<CurbPoint>(polygon.Count+1);
            if (polygon.Count == 0) return result;
            CurbPoint prev = polygon[polygon.Count-1];
            double dp = sign*CurbCross(a,b,prev);
            bool prevKeep = inside ? dp >= 0d : dp <= 0d;
            foreach (CurbPoint next in polygon)
            {
                double dn = sign*CurbCross(a,b,next);
                bool nextKeep = inside ? dn >= 0d : dn <= 0d;
                if (prevKeep != nextKeep)
                {
                    double t = dp/(dp-dn);
                    result.Add(new CurbPoint(prev.X+(next.X-prev.X)*t, prev.Z+(next.Z-prev.Z)*t));
                }
                if (nextKeep) result.Add(next);
                prev = next; dp = dn; prevKeep = nextKeep;
            }
            return result;
        }

        private static bool SubtractCurbMask(List<CurbPoint> polygon, Vector3[] mask,
            List<List<CurbPoint>> output, out double removed, out double error)
        {
            removed = error = 0d;
            var a = new CurbPoint(mask[0]);
            var b = new CurbPoint(mask[1]);
            var c = new CurbPoint(mask[2]);
            double cross = CurbCross(a,b,c);
            if (Math.Abs(cross) <= 1e-12) { output.Add(polygon); return true; }
            double sign = Math.Sign(cross);
            var edges = new[] {a,b,c};
            var pending = polygon;
            var outside = new List<List<CurbPoint>>(3);
            for (int i=0; i<3 && pending.Count>=3; i++)
            {
                var fragment = CurbHalfPlane(pending,edges[i],edges[(i+1)%3],sign,false);
                if (fragment.Count>=3 && CurbArea(fragment)>1e-12) outside.Add(fragment);
                pending = CurbHalfPlane(pending,edges[i],edges[(i+1)%3],sign,true);
            }
            removed = CurbArea(pending);
            if (removed <= 1e-12) { output.Add(polygon); removed=0d; return true; }
            double retained = 0d;
            foreach (var piece in outside) retained += CurbArea(piece);
            error = Math.Abs(CurbArea(polygon)-retained-removed);
            if (double.IsNaN(error) || double.IsInfinity(error) || error > .0001d) return false;
            output.AddRange(outside);
            return true;
        }

        private static double CurbPlaneY(Vector3[] t,CurbPoint p)
        {
            var a=new CurbPoint(t[0]); var b=new CurbPoint(t[1]); var c=new CurbPoint(t[2]);
            double den=CurbCross(a,b,c);
            if (Math.Abs(den)<1e-12) return double.NaN;
            return t[0].y+(t[1].y-t[0].y)*CurbCross(a,p,c)/den+
                (t[2].y-t[0].y)*CurbCross(a,b,p)/den;
        }

        // Partition a projected mask by height as well as by its three
        // edges. Road wins ties within .5mm; the complementary corner rule
        // prevents both sides from deleting a shared surface.
        private static bool SubtractHigherCurbMask(List<CurbPoint> polygon,Vector3[] subject,Vector3[] mask,
            bool roadWinsTie,List<List<CurbPoint>> output,out double removed,out double error)
        {
            removed=error=0d;
            var edges=new[]{new CurbPoint(mask[0]),new CurbPoint(mask[1]),new CurbPoint(mask[2])};
            double cross=CurbCross(edges[0],edges[1],edges[2]);
            if (Math.Abs(cross)<1e-12) { output.Add(polygon); return true; }
            double sign=Math.Sign(cross);
            var pending=polygon;
            var outside=new List<List<CurbPoint>>(4);
            for (int i=0;i<3 && pending.Count>=3;i++)
            {
                var piece=CurbHalfPlane(pending,edges[i],edges[(i+1)%3],sign,false);
                if (piece.Count>=3 && CurbArea(piece)>1e-12) outside.Add(piece);
                pending=CurbHalfPlane(pending,edges[i],edges[(i+1)%3],sign,true);
            }
            if (pending.Count>=3)
            {
                double threshold=roadWinsTie?-.0005d:.0005d;
                double Height(CurbPoint p)=>CurbPlaneY(mask,p)-CurbPlaneY(subject,p)-threshold;
                var high=new List<CurbPoint>(pending.Count+1);
                var low=new List<CurbPoint>(pending.Count+1);
                CurbPoint prev=pending[pending.Count-1]; double dp=Height(prev);
                if (double.IsNaN(dp)||double.IsInfinity(dp)) return false;
                bool lastHigh=roadWinsTie?dp>=0d:dp>0d;
                foreach (var p in pending)
                {
                    double dn=Height(p);
                    if (double.IsNaN(dn)||double.IsInfinity(dn)) return false;
                    bool isHigh=roadWinsTie?dn>=0d:dn>0d;
                    if (isHigh!=lastHigh)
                    {
                        double t=dp/(dp-dn);
                        var q=new CurbPoint(prev.X+(p.X-prev.X)*t,prev.Z+(p.Z-prev.Z)*t);
                        high.Add(q);low.Add(q);
                    }
                    if (isHigh) high.Add(p); else low.Add(p);
                    prev=p;dp=dn;lastHigh=isHigh;
                }
                if (low.Count>=3 && CurbArea(low)>1e-12) outside.Add(low);
                removed=CurbArea(high);
            }
            if (removed<=1e-12) { output.Add(polygon);removed=0d;return true; }
            double retained=0d;
            foreach (var piece in outside) retained+=CurbArea(piece);
            error=Math.Abs(CurbArea(polygon)-retained-removed);
            if (double.IsNaN(error)||double.IsInfinity(error)||error>.0001d) return false;
            output.AddRange(outside);return true;
        }

        private static bool CurbBoundsOverlap(Vector3 a,Vector3 b,Vector3 c,Vector3[] mask)=>
            Mathf.Max(a.x,b.x,c.x)>=Mathf.Min(mask[0].x,mask[1].x,mask[2].x) &&
            Mathf.Min(a.x,b.x,c.x)<=Mathf.Max(mask[0].x,mask[1].x,mask[2].x) &&
            Mathf.Max(a.z,b.z,c.z)>=Mathf.Min(mask[0].z,mask[1].z,mask[2].z) &&
            Mathf.Min(a.z,b.z,c.z)<=Mathf.Max(mask[0].z,mask[1].z,mask[2].z);

        // A backwards flat face is not a hole to flip blindly. Remove from
        // the render copy only if upward curb or asphalt faces cover its
        // XZ footprint.
        private static bool IsDownwardFlatCurb(Vector3 a, Vector3 b, Vector3 c)
        {
            Vector3 n = Vector3.Cross(b - a, c - a);
            return n.y < -1e-9f && n.normalized.y < -.999f &&
                Mathf.Max(a.y, b.y, c.y) - Mathf.Min(a.y, b.y, c.y) <= CurbPlaneTolerance;
        }

        private static bool PointInTriXZ(double px, double pz, Vector3[] t)
        {
            double x0 = t[0].x, z0 = t[0].z, x1 = t[1].x, z1 = t[1].z, x2 = t[2].x, z2 = t[2].z;
            double c1 = (x1 - x0) * (pz - z0) - (z1 - z0) * (px - x0);
            double c2 = (x2 - x1) * (pz - z1) - (z2 - z1) * (px - x1);
            double c3 = (x0 - x2) * (pz - z2) - (z0 - z2) * (px - x2);
            return (c1 >= -1e-9d && c2 >= -1e-9d && c3 >= -1e-9d) ||
                (c1 <= 1e-9d && c2 <= 1e-9d && c3 <= 1e-9d);
        }

        private static bool IsSelfFoldedTopTri(Vector3[] tri, List<Vector3[]> meshUps, List<Vector3[]> meshDowns)
        {
            if (meshDowns == null || meshDowns.Count == 0) return false;
            double cx = (tri[0].x + tri[1].x + tri[2].x) / 3d;
            double cy = (tri[0].y + tri[1].y + tri[2].y) / 3d;
            double cz = (tri[0].z + tri[1].z + tri[2].z) / 3d;
            int downHits = 0;
            foreach (var d in meshDowns)
            {
                if (Math.Max(d[0].x, Math.Max(d[1].x, d[2].x)) < cx - 1e-6d ||
                    Math.Min(d[0].x, Math.Min(d[1].x, d[2].x)) > cx + 1e-6d ||
                    Math.Max(d[0].z, Math.Max(d[1].z, d[2].z)) < cz - 1e-6d ||
                    Math.Min(d[0].z, Math.Min(d[1].z, d[2].z)) > cz + 1e-6d) continue;
                double dy = (d[0].y + d[1].y + d[2].y) / 3d;
                if (Math.Abs(dy - cy) <= .005d && PointInTriXZ(cx, cz, d)) downHits++;
            }
            if (downHits == 0) return false;
            int upHits = 0;
            foreach (var u in meshUps)
            {
                if (Math.Max(u[0].x, Math.Max(u[1].x, u[2].x)) < cx - 1e-6d ||
                    Math.Min(u[0].x, Math.Min(u[1].x, u[2].x)) > cx + 1e-6d ||
                    Math.Max(u[0].z, Math.Max(u[1].z, u[2].z)) < cz - 1e-6d ||
                    Math.Min(u[0].z, Math.Min(u[1].z, u[2].z)) > cz + 1e-6d) continue;
                double uy = (u[0].y + u[1].y + u[2].y) / 3d;
                if (Math.Abs(uy - cy) <= .005d && PointInTriXZ(cx, cz, u)) upHits++;
            }
            return upHits - downHits <= 0;
        }

        private static bool CoveredFaceInXZ(Vector3 a, Vector3 b, Vector3 c, List<Vector3[]> top)
        {
            var initial = new List<CurbPoint> { new CurbPoint(a), new CurbPoint(b), new CurbPoint(c) };
            double origArea = CurbArea(initial);
            if (origArea <= 1e-12d) return true;
            var fragments = new List<List<CurbPoint>> { initial };
            foreach (var mask in top)
            {
                if (!CurbBoundsOverlap(a, b, c, mask)) continue;
                var next = new List<List<CurbPoint>>();
                foreach (var poly in fragments)
                    if (!SubtractCurbMask(poly, mask, next, out _, out _)) return false;
                fragments = next;
                if (fragments.Count == 0) return true;
                if (fragments.Count > 512) return false;
            }
            double remaining = 0d;
            foreach (var poly in fragments) remaining += CurbArea(poly);
            return remaining <= Math.Max(1e-4d, origArea * .01d);
        }

        private static bool CoveredBackFacingCurb(Vector3 a, Vector3 b, Vector3 c, List<Vector3[]> top)
        {
            if (!IsDownwardFlatCurb(a, b, c)) return false;
            return CoveredFaceInXZ(a, b, c, top);
        }

        // Remove duplicate paint within a junction and clip crosswalk stripes
        // to the real asphalt surface so none spill over onto curbs.
        private string PrepareCrosswalkVisuals()
        {
            Transform visuals = districtRoot != null ? districtRoot.transform.Find("Roads and junction visuals") : null;
            if (visuals == null) return "CROSSWALK VISUAL: no road visuals";
            var noMasks = new List<(MeshFilter, bool)>();
            var asphalts = new List<MeshFilter>();
            var curbs = new List<MeshFilter>();
            foreach (var f in visuals.GetComponentsInChildren<MeshFilter>(false))
            {
                if (f.sharedMesh == null) continue;
                if (f.name == "Asphalt") asphalts.Add(f);
                else if (f.name == "Sidewalks" || f.name == "SidewalkBase") curbs.Add(f);
            }
            int inspected = 0, changed = 0, skipped = 0;
            float removed = 0f, clippedOffAsphalt = 0f;
            var details = new List<string>();
            foreach (var filter in visuals.GetComponentsInChildren<MeshFilter>(false))
            {
                if (filter.name != "Crosswalks" || filter.sharedMesh == null ||
                    filter.transform.parent == null ||
                    !filter.transform.parent.name.StartsWith("Intersection_", StringComparison.Ordinal)) continue;
                inspected++;
                try
                {
                    bool anyChanged = false;
                    if (!TryCleanCurbVisual(filter, noMasks, out float area, out string reason))
                    { skipped++; details.Add(filter.transform.parent.name + ": " + reason); continue; }
                    if (area > 0f) { anyChanged = true; removed += area; }
                    if (reason != "none") details.Add(filter.transform.parent.name + ": " + reason);

                    if (!TryClipCrosswalkToAsphalt(filter, asphalts, curbs, out float offArea, out string clipReason))
                    { skipped++; details.Add(filter.transform.parent.name + " clip: " + clipReason); continue; }
                    if (offArea > 0f)
                    {
                        anyChanged = true;
                        clippedOffAsphalt += offArea;
                        details.Add(filter.transform.parent.name + " off-asphalt clipped " + offArea.ToString("F5") + "m2");
                    }
                    if (clipReason != "none") details.Add(filter.transform.parent.name + " clip: " + clipReason);
                    if (anyChanged) changed++;
                }
                catch (Exception ex) { skipped++; details.Add(filter.transform.parent.name + ": " + ex.Message); }
            }
            return "CROSSWALK VISUAL: inspected " + inspected + ", changed " + changed + ", skipped " + skipped +
                ", duplicate area removed " + removed.ToString("F5") + "m2, off-asphalt area clipped " +
                clippedOffAsphalt.ToString("F5") + "m2; " + string.Join("; ", details);
        }

        private bool TryClipCrosswalkToAsphalt(MeshFilter crosswalk, List<MeshFilter> asphalts, List<MeshFilter> curbs,
            out float clippedArea, out string reason)
        {
            clippedArea = 0f;
            reason = "none";
            Mesh source = crosswalk.sharedMesh;
            MeshRenderer renderer = crosswalk.GetComponent<MeshRenderer>();
            if (renderer == null || !renderer.enabled) { reason = "renderer unavailable"; return false; }
            if (renderer.isPartOfStaticBatch) { reason = "already static batched"; return false; }
            if (!source.isReadable && Application.isPlaying) { reason = "mesh not readable"; return false; }
            if (source.subMeshCount != 1 || source.GetTopology(0) != MeshTopology.Triangles)
            { reason = "unsupported submesh topology: " + source.subMeshCount; return false; }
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

            Vector3 origin = renderer.bounds.center;
            var points = new Vector3[original.Length];
            for (int i = 0; i < points.Length; i++) points[i] = crosswalk.transform.TransformPoint(original[i]) - origin;

            Bounds bounds = renderer.bounds;
            bounds.Expand(new Vector3(0.5f, 2.0f, 0.5f));
            var asphaltTris = new List<Vector3[]>();
            foreach (var asp in asphalts)
            {
                MeshRenderer ar = asp.GetComponent<MeshRenderer>();
                if (ar == null || !ar.enabled || !bounds.Intersects(ar.bounds)) continue;
                Mesh am = asp.sharedMesh;
                if (am == null || (!am.isReadable && Application.isPlaying) || am.subMeshCount != 1 ||
                    am.GetTopology(0) != MeshTopology.Triangles) continue;
                Vector3[] v = am.vertices;
                int[] t = am.GetTriangles(0);
                for (int i = 0; i + 2 < t.Length; i += 3)
                {
                    Vector3 a = asp.transform.TransformPoint(v[t[i]]) - origin;
                    Vector3 b = asp.transform.TransformPoint(v[t[i + 1]]) - origin;
                    Vector3 c = asp.transform.TransformPoint(v[t[i + 2]]) - origin;
                    if (IsCurbTop(a, b, c, true)) asphaltTris.Add(new[] { a, b, c });
                }
            }
            if (asphaltTris.Count == 0) { reason = "no overlapping asphalt"; return false; }

            var higherCurbTris = new List<Vector3[]>();
            foreach (var curb in curbs)
            {
                MeshRenderer cr = curb.GetComponent<MeshRenderer>();
                if (cr == null || !cr.enabled || !bounds.Intersects(cr.bounds)) continue;
                Mesh cm = curb.sharedMesh;
                if (cm == null || (!cm.isReadable && Application.isPlaying) || cm.subMeshCount != 1 ||
                    cm.GetTopology(0) != MeshTopology.Triangles) continue;
                Vector3[] v = cm.vertices;
                int[] t = cm.GetTriangles(0);
                for (int i = 0; i + 2 < t.Length; i += 3)
                {
                    Vector3 a = curb.transform.TransformPoint(v[t[i]]) - origin;
                    Vector3 b = curb.transform.TransformPoint(v[t[i + 1]]) - origin;
                    Vector3 c = curb.transform.TransformPoint(v[t[i + 2]]) - origin;
                    if (IsCurbTop(a, b, c, true)) higherCurbTris.Add(new[] { a, b, c });
                }
            }

            var vertices = new List<Vector3>(original);
            var ns = new List<Vector3>(normals);
            var ts = new List<Vector4>(tangents);
            var uvs = new List<Vector2>(uv);
            var tris = new List<int>(indices.Length);
            int retainedGuardFaces = 0;
            double worstError = 0d;

            for (int i = 0; i + 2 < indices.Length; i += 3)
            {
                int ia = indices[i], ib = indices[i + 1], ic = indices[i + 2];
                Vector3 a = points[ia], b = points[ib], c = points[ic];
                if (!IsCurbTop(a, b, c, false))
                {
                    tris.Add(ia); tris.Add(ib); tris.Add(ic);
                    continue;
                }
                var pa = new CurbPoint(a); var pb = new CurbPoint(b); var pc = new CurbPoint(c);
                double denom = CurbCross(pa, pb, pc);
                double origArea = Math.Abs(denom) * .5d;
                if (origArea <= 1e-12) { tris.Add(ia); tris.Add(ib); tris.Add(ic); continue; }

                // Partition T against union of asphalt triangles disjointly:
                // remainingOutside holds T \ union(seen asphalt), keptInside collects disjoint pieces inside asphalt.
                var remainingOutside = new List<List<CurbPoint>> { new List<CurbPoint> { pa, pb, pc } };
                var keptInside = new List<List<CurbPoint>>();
                bool failed = false;
                foreach (var mask in asphaltTris)
                {
                    if (remainingOutside.Count == 0) break;
                    if (!CurbBoundsOverlap(a, b, c, mask)) continue;
                    var ma = new CurbPoint(mask[0]); var mb = new CurbPoint(mask[1]); var mc = new CurbPoint(mask[2]);
                    double mcross = CurbCross(ma, mb, mc);
                    if (Math.Abs(mcross) <= 1e-12) continue;
                    double msign = Math.Sign(mcross);
                    var medges = new[] { ma, mb, mc };
                    var nextOutside = new List<List<CurbPoint>>();
                    foreach (var poly in remainingOutside)
                    {
                        double pArea = CurbArea(poly);
                        var pending = poly;
                        var outside = new List<List<CurbPoint>>(3);
                        for (int e = 0; e < 3 && pending.Count >= 3; e++)
                        {
                            var frag = CurbHalfPlane(pending, medges[e], medges[(e + 1) % 3], msign, false);
                            if (frag.Count >= 3 && CurbArea(frag) > 1e-12) outside.Add(frag);
                            pending = CurbHalfPlane(pending, medges[e], medges[(e + 1) % 3], msign, true);
                        }
                        double inArea = pending.Count >= 3 ? CurbArea(pending) : 0d;
                        if (inArea <= 1e-12) { nextOutside.Add(poly); continue; }
                        double outArea = 0d;
                        foreach (var op in outside) outArea += CurbArea(op);
                        double err = Math.Abs(pArea - outArea - inArea);
                        if (double.IsNaN(err) || double.IsInfinity(err) || err > .0001d)
                        { failed = true; worstError = Math.Max(worstError, err); break; }
                        keptInside.Add(pending);
                        nextOutside.AddRange(outside);
                    }
                    if (failed || nextOutside.Count > 128 || keptInside.Count > 256) { failed = true; break; }
                    remainingOutside = nextOutside;
                }

                // Subtract any strictly higher curb triangles (>3mm above crosswalk) from keptInside.
                if (!failed && keptInside.Count > 0)
                {
                    var subjectTri = new[] { a, b, c };
                    foreach (var cmask in higherCurbTris)
                    {
                        if (!CurbBoundsOverlap(a, b, c, cmask)) continue;
                        var nextKept = new List<List<CurbPoint>>(keptInside.Count);
                        foreach (var poly in keptInside)
                        {
                            if (!SubtractHigherCurbMask(poly, subjectTri, cmask, true, nextKept, out _, out double err))
                            { failed = true; worstError = Math.Max(worstError, err); break; }
                        }
                        if (failed || nextKept.Count > 256) { failed = true; break; }
                        keptInside = nextKept;
                    }
                }

                if (failed)
                {
                    retainedGuardFaces++;
                    tris.Add(ia); tris.Add(ib); tris.Add(ic);
                    continue;
                }

                double keptArea = 0d;
                foreach (var poly in keptInside) keptArea += CurbArea(poly);
                double removedFaceArea = origArea - keptArea;
                if (removedFaceArea <= CurbAreaTolerance)
                {
                    tris.Add(ia); tris.Add(ib); tris.Add(ic);
                    continue;
                }

                int vertexStart = vertices.Count, normalStart = ns.Count, tangentStart = ts.Count,
                    uvStart = uvs.Count, triangleStart = tris.Count;
                double emittedArea = 0d;
                foreach (var poly in keptInside)
                {
                    if (poly.Count < 3 || CurbArea(poly) <= 1e-12) continue;
                    int start = vertices.Count;
                    foreach (CurbPoint p in poly)
                    {
                        float wb = (float)(CurbCross(pa, p, pc) / denom);
                        float wc = (float)(CurbCross(pa, pb, p) / denom);
                        float wa = 1f - wb - wc;
                        vertices.Add(original[ia] + (original[ib] - original[ia]) * wb + (original[ic] - original[ia]) * wc);
                        if (normals.Length == original.Length)
                            ns.Add((normals[ia] * wa + normals[ib] * wb + normals[ic] * wc).normalized);
                        if (tangents.Length == original.Length)
                        {
                            Vector4 t = tangents[ia] * wa + tangents[ib] * wb + tangents[ic] * wc;
                            t.w = t.w < 0f ? -1f : 1f;
                            ts.Add(t);
                        }
                        if (uv.Length == original.Length) uvs.Add(uv[ia] * wa + uv[ib] * wb + uv[ic] * wc);
                    }
                    for (int k = 1; k + 1 < poly.Count; k++)
                    {
                        double planned = CurbCross(poly[0], poly[k], poly[k + 1]);
                        if (Math.Abs(planned) <= 1e-12) continue;
                        Vector3 va = crosswalk.transform.TransformPoint(vertices[start]) - origin;
                        Vector3 vb = crosswalk.transform.TransformPoint(vertices[start + k]) - origin;
                        Vector3 vc = crosswalk.transform.TransformPoint(vertices[start + k + 1]) - origin;
                        double actual = CurbCross(new CurbPoint(va), new CurbPoint(vb), new CurbPoint(vc));
                        if (actual * denom <= 0d) continue;
                        emittedArea += Math.Abs(actual) * .5d;
                        tris.Add(start); tris.Add(start + k); tris.Add(start + k + 1);
                    }
                    if (vertices.Count > 60000) { reason = "output vertex budget"; return false; }
                }
                double emissionError = Math.Abs(keptArea - emittedArea);
                if (double.IsNaN(emissionError) || double.IsInfinity(emissionError) || emissionError > .001d)
                {
                    retainedGuardFaces++;
                    worstError = Math.Max(worstError, emissionError);
                    vertices.RemoveRange(vertexStart, vertices.Count - vertexStart);
                    ns.RemoveRange(normalStart, ns.Count - normalStart);
                    ts.RemoveRange(tangentStart, ts.Count - tangentStart);
                    uvs.RemoveRange(uvStart, uvs.Count - uvStart);
                    tris.RemoveRange(triangleStart, tris.Count - triangleStart);
                    tris.Add(ia); tris.Add(ib); tris.Add(ic);
                }
                else clippedArea += (float)removedFaceArea;
            }

            if (retainedGuardFaces > 0)
                reason = "partial/unresolved clip faces retained " + retainedGuardFaces +
                    ", max area error " + worstError.ToString("G9") + "m2";
            if (clippedArea <= CurbAreaTolerance) { clippedArea = 0f; return true; }

            Mesh trueOriginal = source;
            int existingIdx = -1;
            for (int i = 0; i < curbVisualCopies.Count; i++)
            {
                if (curbVisualCopies[i].filter == crosswalk)
                {
                    existingIdx = i;
                    trueOriginal = curbVisualCopies[i].original;
                    break;
                }
            }
            Mesh mesh = new Mesh { name = trueOriginal.name + " (clipped crosswalk visual)" };
            try
            {
                mesh.SetVertices(vertices);
                if (ns.Count == vertices.Count) mesh.SetNormals(ns);
                if (ts.Count == vertices.Count) mesh.SetTangents(ts);
                if (uvs.Count == vertices.Count) mesh.SetUVs(0, uvs);
                mesh.SetTriangles(tris, 0);
                mesh.RecalculateBounds();
                crosswalk.sharedMesh = mesh;
                if (existingIdx >= 0)
                {
                    var prev = curbVisualCopies[existingIdx];
                    curbVisualCopies[existingIdx] = (crosswalk, trueOriginal, mesh);
                    ReleaseCurbVisualMesh(prev.visual);
                }
                else curbVisualCopies.Add((crosswalk, trueOriginal, mesh));
                return true;
            }
            catch
            {
                if (crosswalk.sharedMesh == mesh) crosswalk.sharedMesh = source;
                ReleaseCurbVisualMesh(mesh);
                throw;
            }
        }

        // Audit the original collider mesh, not its render replacement.
        // A thin or duplicate triangle is evidence for a targeted repair,
        // not permission to delete collision support.
        private string AuditDistrictCurbColliders()
        {
            Transform visuals = districtRoot != null ? districtRoot.transform.Find("Roads and junction visuals") : null;
            if (visuals == null) return "CURB PHYSICS AUDIT: no road visuals";
            int inspected = 0, unreadable = 0, total = 0, tiny = 0, slivers = 0, duplicate = 0, invalid = 0;
            int candidateCount = 0, evidenceCount = 0;
            var details = new List<string>();
            var faceEvidence = new List<string>();
            foreach (var collider in visuals.GetComponentsInChildren<MeshCollider>(false))
            {
                if (!collider.enabled || collider.isTrigger ||
                    (collider.name != "Sidewalks" && collider.name != "SidewalkBase")) continue;
                inspected++;
                Mesh mesh = collider.sharedMesh;
                if (mesh == null || (!mesh.isReadable && Application.isPlaying)) { unreadable++; continue; }
                int localTiny = 0, localSliver = 0, localDuplicate = 0, localInvalid = 0;
                int localEvidence = 0;
                try
                {
                    Vector3[] v = mesh.vertices;
                    var seen = new HashSet<(int,int,int)>();
                    for (int sub = 0; sub < mesh.subMeshCount; sub++)
                    {
                        if (mesh.GetTopology(sub) != MeshTopology.Triangles) { localInvalid++; continue; }
                        int[] t = mesh.GetTriangles(sub);
                        for (int i=0; i+2<t.Length; i+=3)
                        {
                            total++;
                            int a=t[i], b=t[i+1], c=t[i+2];
                            if (a<0 || b<0 || c<0 || a>=v.Length || b>=v.Length || c>=v.Length)
                            { localInvalid++; continue; }
                            Vector3 ab=collider.transform.TransformVector(v[b]-v[a]);
                            Vector3 ac=collider.transform.TransformVector(v[c]-v[a]);
                            Vector3 bc=collider.transform.TransformVector(v[c]-v[b]);
                            float area=Vector3.Cross(ab,ac).magnitude*.5f;
                            float shortest=Mathf.Min(ab.magnitude,ac.magnitude,bc.magnitude);
                            float longest=Mathf.Max(ab.magnitude,ac.magnitude,bc.magnitude);
                            if (!float.IsFinite(area) || !float.IsFinite(shortest) || !float.IsFinite(longest))
                            { localInvalid++; continue; }
                            bool isTiny = area<=1e-9f;
                            // Match the earlier recorded curb-sliver scale,
                            // but report only: no physical repair inferred.
                            bool isSliver = longest>=.3f && shortest<=.0002f && area<=.00005f &&
                                shortest/longest<=.001f;
                            if (isTiny) localTiny++;
                            if (isSliver) localSliver++;
                            int lo=Mathf.Min(a,b,c), hi=Mathf.Max(a,b,c);
                            bool isDuplicate = !seen.Add((lo,a+b+c-lo-hi,hi));
                            if (isDuplicate) localDuplicate++;
                            if (isTiny || isSliver || isDuplicate)
                            {
                                candidateCount++;
                                // Preserve exact face identity and mesh-local
                                // coordinates for later independent geometry
                                // review. This is bounded evidence, not a fix.
                                if (evidenceCount < 32 && localEvidence < 3)
                                {
                                    evidenceCount++;
                                    localEvidence++;
                                    faceEvidence.Add(collider.transform.parent.name + "/" + collider.name +
                                        " mesh " + mesh.name + " sub " + sub + " face " + (i/3) +
                                        " indices " + a + "," + b + "," + c +
                                        " tiny/sliver/duplicate " + isTiny + "/" + isSliver + "/" + isDuplicate +
                                        " edge min/max " + shortest.ToString("G9") + "/" + longest.ToString("G9") +
                                        " area " + area.ToString("G9") +
                                        " local " + v[a].ToString("G9") + "/" + v[b].ToString("G9") + "/" + v[c].ToString("G9") +
                                        " world " + collider.transform.TransformPoint(v[a]).ToString("F6") + "/" +
                                        collider.transform.TransformPoint(v[b]).ToString("F6") + "/" +
                                        collider.transform.TransformPoint(v[c]).ToString("F6") +
                                        " cooking " + collider.cookingOptions);
                                }
                            }
                        }
                    }
                }
                catch (Exception ex)
                { unreadable++; details.Add(collider.transform.parent.name + "/" + collider.name + ": " + ex.Message); }
                tiny+=localTiny; slivers+=localSliver; duplicate+=localDuplicate; invalid+=localInvalid;
                if (localTiny+localSliver+localDuplicate+localInvalid>0)
                    details.Add(collider.transform.parent.name + "/" + collider.name + " tiny/sliver/duplicate/invalid " +
                        localTiny + "/" + localSliver + "/" + localDuplicate + "/" + localInvalid);
            }
            return "CURB PHYSICS AUDIT: colliders " + inspected + ", unreadable " + unreadable + ", triangles " + total +
                ", tiny/sliver/duplicate/invalid " + tiny + "/" + slivers + "/" + duplicate + "/" + invalid +
                "; candidate faces " + candidateCount + ", detailed " + evidenceCount +
                " (max 3 per collider, 32 total); no collider changes; " + string.Join("; ", details) +
                (faceEvidence.Count == 0 ? "" : "\n[ProceduralWorld] CURB FACE: " +
                    string.Join("\n[ProceduralWorld] CURB FACE: ",faceEvidence));
        }

        private readonly struct CurbMaskTri
        {
            public readonly Vector3[] Tri;
            public readonly bool MaskWinsTie;
            public CurbMaskTri(Vector3[] tri, bool maskWinsTie)
            {
                Tri = tri;
                MaskWinsTie = maskWinsTie;
            }
        }

        private string PrepareCurbVisuals()
        {
            Transform visuals = districtRoot != null ? districtRoot.transform.Find("Roads and junction visuals") : null;
            if (visuals == null) return "CURB VISUAL skipped: no road visuals";
            var roads = new List<MeshFilter>();
            var corners = new List<MeshFilter>();
            var asphalts = new List<MeshFilter>();
            foreach (MeshFilter filter in visuals.GetComponentsInChildren<MeshFilter>(false))
            {
                if (filter.sharedMesh == null) continue;
                if (filter.name == "Sidewalks") roads.Add(filter);
                else if (filter.name == "SidewalkBase" && filter.transform.parent != null &&
                    filter.transform.parent.name.StartsWith("Intersection_", StringComparison.Ordinal)) corners.Add(filter);
                else if (filter.name == "Asphalt") asphalts.Add(filter);
            }
            roads.Sort((a, b) => StringComparer.Ordinal.Compare(a.transform.parent.name, b.transform.parent.name));
            corners.Sort((a, b) => StringComparer.Ordinal.Compare(a.transform.parent.name, b.transform.parent.name));
            var cancelledSelfFolds = PrecomputeCancelledSelfFolds(corners, roads, asphalts);

            int changed = 0, skipped = 0;
            float removed = 0f;
            var details = new List<string>(corners.Count + roads.Count);
            int roadChanged = 0, roadSkipped = 0;
            float roadRemoved = 0f;
            var externalMasks = new List<(MeshFilter filter, bool maskWinsTie)>();
            for (int i = 0; i < roads.Count; i++)
            {
                var road = roads[i];
                externalMasks.Clear();
                for (int c = 0; c < corners.Count; c++) externalMasks.Add((corners[c], false));
                for (int j = 0; j < roads.Count; j++)
                    if (j != i) externalMasks.Add((roads[j], j < i));
                try
                {
                    if (!TryCleanCurbVisual(road, externalMasks, out float area, out string reason, asphalts, cancelledSelfFolds))
                    { roadSkipped++; details.Add(road.transform.parent.name + " retained: " + reason); }
                    else if (area > 0f) { roadChanged++; roadRemoved += area; }
                    if (reason != "none") details.Add(road.transform.parent.name + ": " + reason);
                }
                catch (Exception ex) { roadSkipped++; details.Add(road.transform.parent.name + ": " + ex.Message); }
            }
            for (int i = 0; i < corners.Count; i++)
            {
                var corner = corners[i];
                externalMasks.Clear();
                for (int r = 0; r < roads.Count; r++) externalMasks.Add((roads[r], true));
                for (int j = 0; j < corners.Count; j++)
                    if (j != i) externalMasks.Add((corners[j], j < i));
                try
                {
                    if (TryCleanCurbVisual(corner, externalMasks, out float area, out string reason, asphalts, cancelledSelfFolds))
                    {
                        if (area > 0f) { changed++; removed += area; details.Add(corner.transform.parent.name + " removed " + area.ToString("F5") + "m2"); }
                        else details.Add(corner.transform.parent.name + " no eligible overlap");
                        if (reason != "none") details.Add(corner.transform.parent.name + ": " + reason);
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
                "m2; road sidewalks inspected/changed/skipped " + roads.Count + "/" + roadChanged + "/" + roadSkipped +
                ", road duplicate top area removed " + roadRemoved.ToString("F5") +
                "m2; height-envelope ownership (road-road, road-corner, corner-corner, same-mesh) and top-normal repair; render-only, physical meshes unchanged.\n[ProceduralWorld] CURB VISUAL DETAILS: " + string.Join("; ", details);
            Debug.Log("[ProceduralWorld] " + summary);
            return summary;
        }

        private static Dictionary<MeshFilter, HashSet<int>> PrecomputeCancelledSelfFolds(
            List<MeshFilter> corners, List<MeshFilter> roads, List<MeshFilter> asphalts)
        {
            var result = new Dictionary<MeshFilter, HashSet<int>>();
            foreach (var corner in corners)
            {
                MeshRenderer renderer = corner.GetComponent<MeshRenderer>();
                Mesh source = corner.sharedMesh;
                if (renderer == null || !renderer.enabled || renderer.isPartOfStaticBatch ||
                    source == null || (!source.isReadable && Application.isPlaying) ||
                    source.subMeshCount != 1 || source.GetTopology(0) != MeshTopology.Triangles) continue;
                int[] indices = source.GetTriangles(0);
                if (indices.Length > 6000 || source.vertexCount > 20000) continue;

                Vector3 origin = renderer.bounds.center;
                Vector3[] original = source.vertices;
                var points = new Vector3[original.Length];
                for (int i = 0; i < points.Length; i++) points[i] = corner.transform.TransformPoint(original[i]) - origin;

                var ownAllUps = new List<(int offset, Vector3[] tri)>();
                var ownUpTris = new List<Vector3[]>();
                var ownDowns = new List<Vector3[]>();
                for (int i = 0; i + 2 < indices.Length; i += 3)
                {
                    Vector3 a = points[indices[i]], b = points[indices[i + 1]], c = points[indices[i + 2]];
                    if (IsCurbTop(a, b, c, true))
                    {
                        var tri = new[] { a, b, c };
                        ownAllUps.Add((i, tri));
                        ownUpTris.Add(tri);
                    }
                    else if (IsDownwardFlatCurb(a, b, c)) ownDowns.Add(new[] { a, b, c });
                }
                if (ownDowns.Count == 0) continue;

                var candSet = new HashSet<int>();
                foreach (var item in ownAllUps)
                    if (IsSelfFoldedTopTri(item.tri, ownUpTris, ownDowns)) candSet.Add(item.offset);
                if (candSet.Count == 0) continue;

                var coverageTops = new List<Vector3[]>(ownAllUps.Count + 256);
                foreach (var item in ownAllUps)
                    if (!candSet.Contains(item.offset)) coverageTops.Add(item.tri);

                Bounds bounds = renderer.bounds;
                bounds.Expand(new Vector3(.02f, 2f, .02f));
                void AddTops(List<MeshFilter> filters, MeshFilter self)
                {
                    if (filters == null) return;
                    foreach (var other in filters)
                    {
                        if (other == self) continue;
                        MeshRenderer rr = other.GetComponent<MeshRenderer>();
                        if (rr == null || !rr.enabled || !bounds.Intersects(rr.bounds)) continue;
                        Mesh m = other.sharedMesh;
                        if (m == null || (!m.isReadable && Application.isPlaying) ||
                            m.subMeshCount != 1 || m.GetTopology(0) != MeshTopology.Triangles) continue;
                        Vector3[] v = m.vertices;
                        int[] t = m.GetTriangles(0);
                        for (int i = 0; i + 2 < t.Length; i += 3)
                        {
                            Vector3 a = other.transform.TransformPoint(v[t[i]]) - origin;
                            Vector3 b = other.transform.TransformPoint(v[t[i + 1]]) - origin;
                            Vector3 c = other.transform.TransformPoint(v[t[i + 2]]) - origin;
                            if (IsCurbTop(a, b, c, true)) coverageTops.Add(new[] { a, b, c });
                        }
                    }
                }
                AddTops(roads, corner);
                AddTops(corners, corner);
                AddTops(asphalts, corner);

                var skipSet = new HashSet<int>();
                foreach (var item in ownAllUps)
                {
                    if (!candSet.Contains(item.offset)) continue;
                    if (CoveredFaceInXZ(item.tri[0], item.tri[1], item.tri[2], coverageTops))
                        skipSet.Add(item.offset);
                }
                if (skipSet.Count > 0) result[corner] = skipSet;
            }
            return result;
        }

        private bool TryCleanCurbVisual(MeshFilter corner, List<(MeshFilter filter, bool maskWinsTie)> externalFilters,
            out float removed, out string reason, List<MeshFilter> asphalts = null,
            Dictionary<MeshFilter, HashSet<int>> cancelledSelfFolds = null)
        {
            removed = 0f;
            reason = "none";
            Mesh source = corner.sharedMesh;
            bool allowSlope = corner.name != "Crosswalks";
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

            // Mesh assets can contain absolute city coordinates; use a nearby
            // render bounds origin rather than a possibly distant pivot.
            Vector3 origin = renderer.bounds.center;
            var points = new Vector3[original.Length];
            for (int i = 0; i < points.Length; i++) points[i] = corner.transform.TransformPoint(original[i]) - origin;
            var externalMasks = new List<CurbMaskTri>();
            Bounds bounds = renderer.bounds;
            bounds.Expand(new Vector3(.02f, 2f, .02f));
            foreach (var entry in externalFilters)
            {
                var other = entry.filter;
                MeshRenderer rr = other.GetComponent<MeshRenderer>();
                if (rr == null || !rr.enabled || !bounds.Intersects(rr.bounds)) continue;
                Mesh m = other.sharedMesh;
                foreach (var copy in curbVisualCopies)
                    if (copy.filter == other) { m = copy.original; break; }
                if (rr.isPartOfStaticBatch) { reason = "mask already static batched: " + other.transform.parent.name; return false; }
                if (m == null || (!m.isReadable && Application.isPlaying) || m.subMeshCount != 1 ||
                    m.GetTopology(0) != MeshTopology.Triangles)
                { reason = "mask unavailable: " + other.transform.parent.name; return false; }
                Vector3[] v = m.vertices;
                int[] t = m.GetTriangles(0);
                HashSet<int> otherSkip = (allowSlope && cancelledSelfFolds != null && cancelledSelfFolds.TryGetValue(other, out var s)) ? s : null;
                for (int i = 0; i < t.Length; i += 3)
                {
                    if (otherSkip != null && otherSkip.Contains(i)) continue;
                    Vector3 a = other.transform.TransformPoint(v[t[i]]) - origin;
                    Vector3 b = other.transform.TransformPoint(v[t[i + 1]]) - origin;
                    Vector3 c = other.transform.TransformPoint(v[t[i + 2]]) - origin;
                    if (IsCurbTop(a, b, c, allowSlope)) externalMasks.Add(new CurbMaskTri(new[] { a, b, c }, entry.maskWinsTie));
                    if (externalMasks.Count > 12000) { reason = "external mask budget"; return false; }
                }
            }

            HashSet<int> selfFoldOffsets = (allowSlope && cancelledSelfFolds != null && cancelledSelfFolds.TryGetValue(corner, out var mySkip)) ? mySkip : null;
            var ownTops = new List<(int offset, Vector3[] tri)>();
            var allTop = new List<Vector3[]>(externalMasks.Count + indices.Length / 3);
            foreach (var ext in externalMasks) allTop.Add(ext.Tri);
            for (int i = 0; i < indices.Length; i += 3)
            {
                Vector3 a = points[indices[i]], b = points[indices[i + 1]], c = points[indices[i + 2]];
                if (IsCurbTop(a, b, c, allowSlope))
                {
                    var tri = new[] { a, b, c };
                    if (allowSlope) allTop.Add(tri);
                    if (selfFoldOffsets == null || !selfFoldOffsets.Contains(i)) ownTops.Add((i, tri));
                }
            }
            if (externalMasks.Count + ownTops.Count > 16000) { reason = "total mask budget"; return false; }

            if (allowSlope && asphalts != null)
            {
                foreach (var asp in asphalts)
                {
                    MeshRenderer ar = asp.GetComponent<MeshRenderer>();
                    if (ar == null || !ar.enabled || !bounds.Intersects(ar.bounds)) continue;
                    Mesh am = asp.sharedMesh;
                    if (am == null || (!am.isReadable && Application.isPlaying) || am.subMeshCount != 1 ||
                        am.GetTopology(0) != MeshTopology.Triangles) continue;
                    Vector3[] av = am.vertices;
                    int[] at = am.GetTriangles(0);
                    for (int i = 0; i + 2 < at.Length; i += 3)
                    {
                        Vector3 a = asp.transform.TransformPoint(av[at[i]]) - origin;
                        Vector3 b = asp.transform.TransformPoint(av[at[i + 1]]) - origin;
                        Vector3 c = asp.transform.TransformPoint(av[at[i + 2]]) - origin;
                        if (IsCurbTop(a, b, c, true)) allTop.Add(new[] { a, b, c });
                    }
                }
            }

            int backFacesRemoved = 0;
            int selfFoldsRemoved = 0;
            var vertices = new List<Vector3>(original);
            var ns = new List<Vector3>(normals);
            var ts = new List<Vector4>(tangents);
            var uvs = new List<Vector2>(uv);
            var tris = new List<int>(indices.Length);
            int retainedGuardFaces = 0;
            double worstAreaError = 0d;
            for (int i = 0; i < indices.Length; i += 3)
            {
                int ia = indices[i], ib = indices[i + 1], ic = indices[i + 2];
                Vector3 a = points[ia], b = points[ib], c = points[ic];
                if (!IsCurbTop(a, b, c, allowSlope))
                {
                    if (allowSlope && CoveredBackFacingCurb(a, b, c, allTop)) { backFacesRemoved++; continue; }
                    tris.Add(ia); tris.Add(ib); tris.Add(ic);
                    continue;
                }
                if (selfFoldOffsets != null && selfFoldOffsets.Contains(i))
                {
                    selfFoldsRemoved++;
                    removed += (float)(Math.Abs(CurbCross(new CurbPoint(a), new CurbPoint(b), new CurbPoint(c))) * .5d);
                    continue;
                }
                var pa = new CurbPoint(a); var pb = new CurbPoint(b); var pc = new CurbPoint(c);
                var fragments = new List<List<CurbPoint>> { new List<CurbPoint> { pa, pb, pc } };
                double cut = 0d;
                bool partitionFailed = false;
                var subject = new[] { a, b, c };

                void ApplyMask(Vector3[] mask, bool heightEnvelope, bool maskWinsTie)
                {
                    if (partitionFailed || fragments.Count == 0 || !CurbBoundsOverlap(a, b, c, mask)) return;
                    if (!heightEnvelope && !SameCurbPlane(a, b, c, mask, allowSlope)) return;
                    var next = new List<List<CurbPoint>>();
                    foreach (var poly in fragments)
                    {
                        double area, error;
                        bool ok = heightEnvelope ?
                            SubtractHigherCurbMask(poly, subject, mask, maskWinsTie, next, out area, out error) :
                            SubtractCurbMask(poly, mask, next, out area, out error);
                        if (!ok)
                        { partitionFailed = true; worstAreaError = Math.Max(worstAreaError, error); return; }
                        cut += area;
                    }
                    if (next.Count > 128) { partitionFailed = true; return; }
                    fragments = next;
                }

                for (int maskIndex = 0; maskIndex < externalMasks.Count && !partitionFailed && fragments.Count > 0; maskIndex++)
                {
                    var ext = externalMasks[maskIndex];
                    ApplyMask(ext.Tri, allowSlope, ext.MaskWinsTie);
                }
                for (int ownIndex = 0; ownIndex < ownTops.Count && !partitionFailed && fragments.Count > 0; ownIndex++)
                {
                    var own = ownTops[ownIndex];
                    if (own.offset == i) continue;
                    if (!allowSlope && own.offset > i) continue;
                    ApplyMask(own.tri, allowSlope, own.offset < i);
                }

                if (partitionFailed) retainedGuardFaces++;
                if (partitionFailed || cut <= CurbAreaTolerance)
                {
                    tris.Add(ia); tris.Add(ib); tris.Add(ic);
                    continue;
                }
                int vertexStart = vertices.Count, normalStart = ns.Count, tangentStart = ts.Count,
                    uvStart = uvs.Count, triangleStart = tris.Count;
                double denominator = CurbCross(pa, pb, pc);
                double emittedArea = 0d;
                foreach (var poly in fragments)
                {
                    int start = vertices.Count;
                    foreach (CurbPoint p in poly)
                    {
                        float wb = (float)(CurbCross(pa, p, pc) / denominator);
                        float wc = (float)(CurbCross(pa, pb, p) / denominator);
                        float wa = 1f - wb - wc;
                        vertices.Add(original[ia] + (original[ib] - original[ia]) * wb + (original[ic] - original[ia]) * wc);
                        if (normals.Length == original.Length)
                            ns.Add((normals[ia] * wa + normals[ib] * wb + normals[ic] * wc).normalized);
                        if (tangents.Length == original.Length)
                        {
                            Vector4 t = tangents[ia] * wa + tangents[ib] * wb + tangents[ic] * wc;
                            t.w = t.w < 0f ? -1f : 1f;
                            ts.Add(t);
                        }
                        if (uv.Length == original.Length) uvs.Add(uv[ia] * wa + uv[ib] * wb + uv[ic] * wc);
                    }
                    for (int k = 1; k + 1 < poly.Count; k++)
                    {
                        double planned = CurbCross(poly[0], poly[k], poly[k + 1]);
                        if (Math.Abs(planned) <= 1e-12) continue;
                        Vector3 va = corner.transform.TransformPoint(vertices[start]) - origin;
                        Vector3 vb = corner.transform.TransformPoint(vertices[start + k]) - origin;
                        Vector3 vc = corner.transform.TransformPoint(vertices[start + k + 1]) - origin;
                        double actual = CurbCross(new CurbPoint(va), new CurbPoint(vb), new CurbPoint(vc));
                        if (actual * denominator <= 0d) continue; // collapsed or flipped numerical sliver
                        emittedArea += Math.Abs(actual) * .5d;
                        tris.Add(start); tris.Add(start + k); tris.Add(start + k + 1);
                    }
                    if (vertices.Count > 60000) { reason = "output vertex budget"; return false; }
                }
                double emissionError = Math.Abs(Math.Abs(denominator) * .5d - cut - emittedArea);
                // Float vertex storage has a finite resolution at this world position.
                // Keep the original mesh rather than commit a visibly lost patch.
                if (double.IsNaN(emissionError) || double.IsInfinity(emissionError) || emissionError > .001d)
                {
                    // Keep this exact original face, but do not discard
                    // independently verified repairs on other faces.
                    retainedGuardFaces++;
                    worstAreaError = Math.Max(worstAreaError, emissionError);
                    vertices.RemoveRange(vertexStart, vertices.Count - vertexStart);
                    ns.RemoveRange(normalStart, ns.Count - normalStart);
                    ts.RemoveRange(tangentStart, ts.Count - tangentStart);
                    uvs.RemoveRange(uvStart, uvs.Count - uvStart);
                    tris.RemoveRange(triangleStart, tris.Count - triangleStart);
                    tris.Add(ia); tris.Add(ib); tris.Add(ic);
                }
                else removed += (float)cut;
            }
            if (retainedGuardFaces > 0)
                reason = "partial/unresolved faces retained " + retainedGuardFaces +
                    ", max area error " + worstAreaError.ToString("G9") + "m2";
            if (backFacesRemoved > 0) reason = (reason == "none" ? "" : reason + "; ") + "covered back faces removed " + backFacesRemoved;
            if (selfFoldsRemoved > 0) reason = (reason == "none" ? "" : reason + "; ") + "self-folded top faces removed " + selfFoldsRemoved;
            int normalRepairs = 0;
            // Split only upward faces whose normals disagree with their
            // geometry. Keep wall shading and all original physical faces.
            if (allowSlope && ns.Count == vertices.Count)
            {
                for (int i = 0; i < tris.Count; i += 3)
                {
                    int a = tris[i], b = tris[i + 1], c = tris[i + 2];
                    Vector3 normal = Vector3.Cross(vertices[b] - vertices[a], vertices[c] - vertices[a]).normalized;
                    Vector3 worldNormal = corner.transform.worldToLocalMatrix.transpose.MultiplyVector(normal).normalized;
                    if (worldNormal.y < .65f ||
                        (Vector3.Dot(ns[a], normal) > .999f && Vector3.Dot(ns[b], normal) > .999f && Vector3.Dot(ns[c], normal) > .999f)) continue;
                    if (vertices.Count + 3 > 60000) { reason = "normal split budget"; return false; }
                    for (int j = 0; j < 3; j++)
                    {
                        int oldIndex = tris[i + j], newIndex = vertices.Count;
                        vertices.Add(vertices[oldIndex]); ns.Add(normal);
                        if (ts.Count == newIndex)
                        {
                            Vector4 oldT = ts[oldIndex];
                            Vector3 tangent = Vector3.ProjectOnPlane(new Vector3(oldT.x, oldT.y, oldT.z), normal).normalized;
                            if (tangent.sqrMagnitude < .5f)
                                tangent = Vector3.Cross(normal, Mathf.Abs(normal.y) > .9f ? Vector3.forward : Vector3.up).normalized;
                            ts.Add(new Vector4(tangent.x, tangent.y, tangent.z, oldT.w));
                        }
                        if (uvs.Count == newIndex) uvs.Add(uvs[oldIndex]);
                        tris[i + j] = newIndex;
                    }
                    normalRepairs++;
                }
            }
            if (normalRepairs > 0) reason = (reason == "none" ? "" : reason + "; ") + "top normal repairs " + normalRepairs;
            if (removed <= CurbAreaTolerance && backFacesRemoved == 0 && selfFoldsRemoved == 0 && normalRepairs == 0) { removed = 0f; return true; }

            Mesh mesh = new Mesh { name = source.name + " (district visual only)" };
            try
            {
                mesh.SetVertices(vertices);
                if (ns.Count == vertices.Count) mesh.SetNormals(ns);
                if (ts.Count == vertices.Count) mesh.SetTangents(ts);
                if (uvs.Count == vertices.Count) mesh.SetUVs(0, uvs);
                mesh.SetTriangles(tris, 0);
                mesh.RecalculateBounds();
                curbVisualCopies.Add((corner, source, mesh));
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
        // Build-only side closure for the measured flat pilot. Work in world
        // XZ and edge/height coordinates on the render mesh copies.
        private sealed class ClosureFace
        {
            public Vector3[] P;
            public Vector3 N;
            public int Id;
            public int TriangleOffset;
            public MeshFilter Filter;
            public bool Removed;
            public List<List<CurbPoint>> Retained;
            public List<List<CurbPoint>> Unsupported;
        }
        private sealed class ClosureGrid
        {
            private readonly Dictionary<Vector2Int,List<ClosureFace>> cells=new Dictionary<Vector2Int,List<ClosureFace>>();
            private int nextId;
            private static int Cell(float x)=>Mathf.FloorToInt(x/4f);
            public void Add(ClosureFace face)
            {
                face.Id=nextId++;
                var p=face.P;
                for(int x=Cell(Mathf.Min(p[0].x,p[1].x,p[2].x));x<=Cell(Mathf.Max(p[0].x,p[1].x,p[2].x));x++)
                    for(int z=Cell(Mathf.Min(p[0].z,p[1].z,p[2].z));z<=Cell(Mathf.Max(p[0].z,p[1].z,p[2].z));z++)
                    {
                        var key=new Vector2Int(x,z);
                        if(!cells.TryGetValue(key,out var list))cells[key]=list=new List<ClosureFace>();
                        list.Add(face);
                    }
            }
            public void Query(Vector3 a,Vector3 b,HashSet<ClosureFace> result)
            {
                result.Clear();
                for(int x=Cell(Mathf.Min(a.x,b.x)-.004f);x<=Cell(Mathf.Max(a.x,b.x)+.004f);x++)
                    for(int z=Cell(Mathf.Min(a.z,b.z)-.004f);z<=Cell(Mathf.Max(a.z,b.z)+.004f);z++)
                        if(cells.TryGetValue(new Vector2Int(x,z),out var list))
                            foreach(var face in list)result.Add(face);
            }
        }
        private sealed class ClosureEdge
        {
            public Vector3 A,B;
            public MeshFilter Filter;
            public ClosureFace Owner;
            public int Count=1;
            public bool Opposite;
        }
        private static bool ClosureLex(Vector3 a,Vector3 b)=>
            a.x<b.x||a.x==b.x&&(a.y<b.y||a.y==b.y&&a.z<b.z);
        private struct ClosureSpan
        {
            public double Lo,Hi;
            public ClosureFace Face;
            public bool Outside;
        }
        private static bool ClosureClip(Vector3[] p,CurbPoint a,CurbPoint b,out double lo,out double hi,
            double sideX = 0d, double sideZ = 0d)
        {
            lo=0d;hi=1d;
            double cross=CurbCross(new CurbPoint(p[0]),new CurbPoint(p[1]),new CurbPoint(p[2]));
            if(Math.Abs(cross)<1e-12)return false;
            double sign=Math.Sign(cross);
            for(int i=0;i<3;i++)
            {
                var u=new CurbPoint(p[i]);var v=new CurbPoint(p[(i+1)%3]);
                double d0=sign*CurbCross(u,v,a),d1=sign*CurbCross(u,v,b);
                // At a shared edge, an infinitesimal probe belongs to the
                // triangle only on the side its interior occupies.
                if (Math.Abs(d0) <= 1e-12 && Math.Abs(d1) <= 1e-12 && (sideX != 0d || sideZ != 0d))
                {
                    if (sign*((v.X-u.X)*sideZ-(v.Z-u.Z)*sideX) < 0d) return false;
                    continue;
                }
                if(d0<0d&&d1<0d)return false;
                if(d0<0d)lo=Math.Max(lo,d0/(d0-d1));
                else if(d1<0d)hi=Math.Min(hi,d0/(d0-d1));
                if(hi<=lo)return false;
            }
            return true;
        }
        private sealed class ClosureOutput
        {
            public MeshFilter Filter;
            public Mesh Source;
            public List<Vector3> V,N;
            public List<Vector4> T;
            public List<Vector2> UV;
            public List<int> I;
            public readonly List<ClosureFace> OriginalWalls = new List<ClosureFace>();
            public readonly List<int> RemovedTopOffsets = new List<int>();
            public bool Normals,Tangents,Tex;
            public int Added, RemovedWalls, TrimmedWalls;
            public ClosureOutput(MeshFilter filter)
            {
                Filter=filter;Source=filter.sharedMesh;
                V=new List<Vector3>(Source.vertices);N=new List<Vector3>(Source.normals);
                T=new List<Vector4>(Source.tangents);UV=new List<Vector2>(Source.uv);
                I=new List<int>(Source.GetTriangles(0));
                Normals=N.Count==V.Count;Tangents=T.Count==V.Count;Tex=UV.Count==V.Count;
            }
        }
        private static CurbPoint ClosurePoint(Vector3 a,Vector3 b,double t)=>
            new CurbPoint(a.x+((double)b.x-a.x)*t,a.z+((double)b.z-a.z)*t);
        private static double ClosureEdgeHeight(Vector3 a,Vector3 b,double t) =>
            a.y+((double)b.y-a.y)*t;

        private static bool ClosureHeight(ClosureFace f,CurbPoint p,out double y)
        {
            y=CurbPlaneY(f.P,p);
            return !double.IsNaN(y)&&!double.IsInfinity(y)&&y>=.10d&&y<=.35d;
        }

        private static bool IsUnsupportedClosureSliver(ClosureFace face, ClosureGrid tops,
            HashSet<ClosureFace> nearby)
        {
            // A precision-width triangle can produce a long raised blade.
            // Require both loss of lateral support and a complete lower
            // surface before removing it from the build's render mesh.
            int longest = 0;
            double length = 0d;
            for (int i = 0; i < 3; i++)
            {
                var a = new CurbPoint(face.P[i]);
                var b = new CurbPoint(face.P[(i+1)%3]);
                double dx = b.X-a.X, dz = b.Z-a.Z;
                double side = Math.Sqrt(dx*dx+dz*dz);
                if (side > length) { length = side; longest = i; }
            }
            if (length < .05d) return false;
            var triangle = new List<CurbPoint>(3);
            foreach (var p in face.P) triangle.Add(new CurbPoint(p));
            if (CurbArea(triangle)*2d/length > .0002d) return false;

            Vector3 start = face.P[longest], end = face.P[(longest+1)%3];
            double x = ((double)start.z-end.z)/length, z = ((double)end.x-start.x)/length;
            CurbPoint innerA = ClosurePoint(start,end,.05d), innerB = ClosurePoint(start,end,.95d);
            tops.Query(start,end,nearby);
            foreach (var other in nearby)
            {
                if (other == face) continue;
                if (ClosureFaceIsBelow(other, face)) continue;
                for (int side = -1; side <= 1; side += 2)
                {
                    if (other.Filter != null &&
                        ClosureClip(other.P,innerA,innerB,out double cLo,out double cHi,side*x,side*z) &&
                        (cHi-cLo)*length > .001d)
                        return false;
                    double offset = side*.002d;
                    var a = new CurbPoint(innerA.X+x*offset, innerA.Z+z*offset);
                    var b = new CurbPoint(innerB.X+x*offset, innerB.Z+z*offset);
                    if (ClosureClip(other.P,a,b,out double lo,out double hi) && (hi-lo)*length > .001d)
                        return false;
                }
            }
            return IsOverLowerAsphalt(face,nearby);
        }

        private static bool ClosureFaceIsBelow(ClosureFace lower, ClosureFace upper)
        {
            foreach (var p in upper.P)
                if (!ClosureHeight(lower,new CurbPoint(p),out double y) || y >= p.y-CurbPlaneTolerance)
                    return false;
            return true;
        }

        private static bool IsOverLowerAsphalt(ClosureFace face, HashSet<ClosureFace> nearby)
        {
            // Asphalt is the guaranteed underlying surface. A lower curb
            // can overlap the strip but may itself be under consideration.
            var lower = new List<ClosureFace>();
            foreach (var support in nearby)
                if (support.Filter == null && CurbBoundsOverlap(face.P[0],face.P[1],face.P[2],support.P) &&
                    ClosureFaceIsBelow(support,face)) lower.Add(support);
            lower.Sort((a,b) => a.Id.CompareTo(b.Id));
            var remainder = new List<List<CurbPoint>>
            {
                new List<CurbPoint> { new CurbPoint(face.P[0]), new CurbPoint(face.P[1]), new CurbPoint(face.P[2]) }
            };
            foreach (var support in lower)
            {
                var next = new List<List<CurbPoint>>();
                foreach (var polygon in remainder)
                    if (!SubtractCurbMask(polygon,support.P,next,out _,out _)) return false;
                if (next.Count == 0) return true;
                if (next.Count > 128) return false;
                remainder = next;
            }
            return false;
        }

        private static void MarkIsolatedClosureIslands(List<ClosureFace> curbTops, ClosureGrid tops,
            HashSet<ClosureFace> nearby)
        {
            const float maxSize = .04f;
            // A detached tip can contain several triangles. Check the whole
            // island against the asphalt and preserve any connection to the
            // larger curb, including seams within the existing tolerance.
            var touchingVertices = new Dictionary<Vector3,List<ClosureFace>>();
            var potentialIslands = new List<ClosureFace>();
            foreach (var face in curbTops)
            {
                if (face.Removed) continue;
                foreach (var p in face.P)
                {
                    if (!touchingVertices.TryGetValue(p,out var faces))
                        touchingVertices.Add(p,faces = new List<ClosureFace>());
                    faces.Add(face);
                }
                if ((face.P[1]-face.P[0]).sqrMagnitude <= maxSize*maxSize &&
                    (face.P[2]-face.P[0]).sqrMagnitude <= maxSize*maxSize &&
                    (face.P[2]-face.P[1]).sqrMagnitude <= maxSize*maxSize) potentialIslands.Add(face);
            }
            var small = new HashSet<ClosureFace>(potentialIslands);
            var visited = new HashSet<ClosureFace>();
            var component = new List<ClosureFace>();
            foreach (var first in potentialIslands)
            {
                if (!visited.Add(first)) continue;
                component.Clear();
                component.Add(first);
                var members = new HashSet<ClosureFace> { first };
                var bounds = new Bounds(first.P[0], Vector3.zero);
                bool connected = false;
                for (int i = 0; i < component.Count; i++)
                    foreach (var p in component[i].P)
                    {
                        bounds.Encapsulate(p);
                        foreach (var neighbor in touchingVertices[p])
                        {
                            if (!small.Contains(neighbor)) connected = true;
                            else if (visited.Add(neighbor)) { component.Add(neighbor); members.Add(neighbor); }
                        }
                    }
                if (connected || bounds.size.magnitude > maxSize) continue;
                tops.Query(bounds.min,bounds.max,nearby);
                var padded = bounds;
                padded.Expand(.004f);
                foreach (var neighbor in nearby)
                {
                    if (neighbor.Filter == null || neighbor.Removed || members.Contains(neighbor) ||
                        ClosureFaceIsBelow(neighbor,first)) continue;
                    var p = neighbor.P;
                    var otherBounds = new Bounds(p[0],Vector3.zero);
                    otherBounds.Encapsulate(p[1]); otherBounds.Encapsulate(p[2]);
                    if (!padded.Intersects(otherBounds)) continue;
                    // Constrain by the projected triangle, since a wide
                    // diagonal face can have an overlapping AABB.
                    var box = new[]
                    {
                        new CurbPoint(padded.min.x,padded.min.z), new CurbPoint(padded.min.x,padded.max.z),
                        new CurbPoint(padded.max.x,padded.max.z), new CurbPoint(padded.max.x,padded.min.z)
                    };
                    var triangle = new List<CurbPoint> { new CurbPoint(p[0]), new CurbPoint(p[1]), new CurbPoint(p[2]) };
                    for (int i = 0; i < 4 && triangle.Count > 0; i++)
                        triangle = CurbHalfPlane(triangle,box[i],box[(i+1)%4],-1d,true);
                    if (triangle.Count > 0) { connected = true; break; }
                }
                if (connected || !component.TrueForAll(face => IsOverLowerAsphalt(face,nearby))) continue;
                foreach (var face in component) face.Removed = true;
            }
        }

        private static CurbPoint ProjectOntoOriginalWall(ClosureFace wall, CurbPoint point, double height)
        {
            // The horizontal axis lies along the original triangle's plane.
            return new CurbPoint((point.X-wall.P[0].x)*wall.N.z - (point.Z-wall.P[0].z)*wall.N.x, height);
        }

        private static List<CurbPoint> ProjectOriginalWall(ClosureFace wall)
        {
            var triangle = new List<CurbPoint>(3);
            foreach (Vector3 p in wall.P)
                triangle.Add(ProjectOntoOriginalWall(wall, new CurbPoint(p), p.y));
            return triangle;
        }

        private static bool RetainWallCoverage(ClosureFace wall, CurbPoint a, CurbPoint b,
            double highA, double lowA, double highB, double lowB)
        {
            if (wall.Retained == null)
            {
                wall.Retained = new List<List<CurbPoint>>();
                wall.Unsupported = new List<List<CurbPoint>> { ProjectOriginalWall(wall) };
            }
            if (wall.Unsupported.Count == 0) return true;
            var band = new List<CurbPoint>
            {
                ProjectOntoOriginalWall(wall, a, highA), ProjectOntoOriginalWall(wall, a, lowA),
                ProjectOntoOriginalWall(wall, b, lowB), ProjectOntoOriginalWall(wall, b, highB)
            };
            double sign = Math.Sign(band[2].X-band[0].X);
            if (sign == 0d) return false;
            var remaining = new List<List<CurbPoint>>();
            foreach (var polygon in wall.Unsupported)
            {
                var overlap = polygon;
                var outside = new List<List<CurbPoint>>(4);
                for (int i = 0; i < band.Count && overlap.Count >= 3; i++)
                {
                    var p = band[i];
                    var q = band[(i+1)%band.Count];
                    if (p.X == q.X && p.Z == q.Z) continue;
                    var fragment = CurbHalfPlane(overlap, p, q, sign, false);
                    if (CurbArea(fragment) > 1e-12) outside.Add(fragment);
                    overlap = CurbHalfPlane(overlap, p, q, sign, true);
                }
                double overlapArea = CurbArea(overlap);
                if (overlapArea <= 1e-12) { remaining.Add(polygon); continue; }
                double partitionArea = overlapArea;
                foreach (var fragment in outside) partitionArea += CurbArea(fragment);
                if (Math.Abs(CurbArea(polygon)-partitionArea) > 1e-8) return false;
                wall.Retained.Add(overlap);
                remaining.AddRange(outside);
                if (wall.Retained.Count > 128 || remaining.Count > 128) return false;
            }
            wall.Unsupported = remaining;
            return true;
        }

        private static bool RetainOriginalWallsAtEdge(ClosureGrid walls, HashSet<ClosureFace> nearby,
            Vector3 a, Vector3 b, Vector3 outward)
        {
            walls.Query(a,b,nearby);
            foreach (var wall in nearby)
            {
                if (wall.TriangleOffset < 0 || Vector3.Dot(wall.N,outward) <= .95f) continue;
                if (!ClosureWallIsCoplanar(wall,a,outward)) continue;
                // The owning top validates the entire edge. Retain the
                // supported skirt even where road or curb hides part of it.
                if (!RetainWallCoverage(wall,new CurbPoint(a),new CurbPoint(b),a.y,-.205d,b.y,-.205d))
                    return false;
            }
            return true;
        }

        private static bool ClosureWallIsCoplanar(ClosureFace wall, Vector3 origin, Vector3 outward)
        {
            foreach (var vertex in wall.P)
                if (Mathf.Abs(Vector3.Dot(vertex-origin,outward)) > .0015f) return false;
            return true;
        }

        private static bool TrimOriginalClosureWalls(ClosureOutput output, ref double removedArea)
        {
            var discardedOffsets = new List<int>(output.RemovedTopOffsets);
            foreach (var wall in output.OriginalWalls)
            {
                var triangle = ProjectOriginalWall(wall);
                double oldArea = CurbArea(triangle);
                double keptArea = 0d;
                if (wall.Retained != null)
                    foreach (var polygon in wall.Retained) keptArea += CurbArea(polygon);
                if (oldArea <= 1e-12 || oldArea-keptArea <= 1e-8) continue;
                removedArea += oldArea-keptArea;
                if (keptArea <= 1e-12) output.RemovedWalls++;
                else
                {
                    output.TrimmedWalls++;
                    int a = output.I[wall.TriangleOffset];
                    int b = output.I[wall.TriangleOffset+1];
                    int c = output.I[wall.TriangleOffset+2];
                    double denominator = CurbCross(triangle[0], triangle[1], triangle[2]);
                    double emitted = 0d;
                    foreach (var polygon in wall.Retained)
                    {
                        int first = output.V.Count;
                        if (first+polygon.Count > 60000) return false;
                        foreach (var point in polygon)
                        {
                            float wb = (float)(CurbCross(triangle[0], point, triangle[2])/denominator);
                            float wc = (float)(CurbCross(triangle[0], triangle[1], point)/denominator);
                            float wa = 1f-wb-wc;
                            output.V.Add(output.V[a]+(output.V[b]-output.V[a])*wb+(output.V[c]-output.V[a])*wc);
                            if (output.Normals) output.N.Add((output.N[a]*wa+output.N[b]*wb+output.N[c]*wc).normalized);
                            if (output.Tangents)
                            {
                                Vector4 t = output.T[a]*wa+output.T[b]*wb+output.T[c]*wc;
                                t.w = t.w < 0f ? -1f : 1f;
                                output.T.Add(t);
                            }
                            if (output.Tex) output.UV.Add(output.UV[a]*wa+output.UV[b]*wb+output.UV[c]*wc);
                        }
                        var transform = output.Filter.transform;
                        Vector3 p = transform.TransformPoint(output.V[first]);
                        for (int j = 1; j+1 < polygon.Count; j++)
                        {
                            Vector3 q = transform.TransformPoint(output.V[first+j]);
                            Vector3 r = transform.TransformPoint(output.V[first+j+1]);
                            double area = Vector3.Dot(Vector3.Cross(q-p,r-p),wall.N)*.5d;
                            if (area <= 1e-12) continue;
                            emitted += area;
                            output.I.Add(first); output.I.Add(first+j); output.I.Add(first+j+1);
                        }
                    }
                    if (Math.Abs(keptArea-emitted) > .0001d+keptArea*.001d) return false;
                }
                discardedOffsets.Add(wall.TriangleOffset);
            }
            // Retained fragments are appended. Remove original faces after
            // all offsets into the source index buffer have been consumed.
            discardedOffsets.Sort();
            for (int i = discardedOffsets.Count-1; i >= 0; i--)
                output.I.RemoveRange(discardedOffsets[i],3);
            return true;
        }

        private static bool EmitClosure(ClosureOutput output,ClosureGrid walls,HashSet<ClosureFace> nearby,
            Vector3 a,Vector3 b,Vector3 outward,double lo,double hi,double lowA,double lowB,
            ref int added,ref double area,ref int unresolved)
        {
            double length=Math.Sqrt(((double)b.x-a.x)*(b.x-a.x)+((double)b.z-a.z)*(b.z-a.z));
            double highA=a.y+((double)b.y-a.y)*lo,highB=a.y+((double)b.y-a.y)*hi;
            var poly=new List<CurbPoint>{new CurbPoint(lo*length,highA),new CurbPoint(lo*length,lowA),
                new CurbPoint(hi*length,lowB),new CurbPoint(hi*length,highB)};
            var pieces=new List<List<CurbPoint>>{poly};
            walls.Query(a,b,nearby);
            Vector3 dir=new Vector3((b.x-a.x)/(float)length,0f,(b.z-a.z)/(float)length);
            var orderedWalls=new List<ClosureFace>(nearby);
            orderedWalls.Sort((x,y)=>x.Id.CompareTo(y.Id));
            foreach(var wall in orderedWalls)
            {
                if(Vector3.Dot(wall.N,outward)<=.95f)continue;
                if(!ClosureWallIsCoplanar(wall,a,outward))continue;
                var mask=new Vector3[3];
                for(int i=0;i<3;i++)
                    mask[i]=new Vector3(Vector3.Dot(wall.P[i]-a,dir),0f,wall.P[i].y);
                var next=new List<List<CurbPoint>>();
                foreach(var piece in pieces)
                    if(!SubtractCurbMask(piece,mask,next,out _,out _))return false;
                pieces=next;
                if(pieces.Count==0)return true;
                if(pieces.Count>128)return false;
            }
            var tr=output.Filter.transform;
            Vector3 normal=tr.localToWorldMatrix.transpose.MultiplyVector(outward).normalized;
            Vector3 tangent=tr.InverseTransformVector(dir).normalized;
            int startV=output.V.Count,startI=output.I.Count,startN=output.N.Count,startT=output.T.Count,startUV=output.UV.Count;
            double planned=0d,emitted=0d;
            var pendingWalls=new List<ClosureFace>();
            foreach(var piece in pieces)
            {
                planned+=CurbArea(piece);
                if(CurbArea(piece)<.000001d)continue;
                for(int i=1;i+1<piece.Count;i++)
                {
                    var p0=piece[0];var p1=piece[i];var p2=piece[i+1];
                    if(Math.Abs(CurbCross(p0,p1,p2))<.000002d)continue;
                    Vector3 World(CurbPoint p)=>new Vector3((float)(a.x+dir.x*p.X),(float)p.Z,(float)(a.z+dir.z*p.X));
                    Vector3 w0=World(p0),w1=World(p1),w2=World(p2);
                    Vector3 cross=Vector3.Cross(w1-w0,w2-w0);
                    if(Vector3.Dot(cross,outward)<0f){var w=w1;w1=w2;w2=w;var q=p1;p1=p2;p2=q;cross=-cross;}
                    if(Vector3.Dot(cross,outward)<=.000002f)continue;
                    if(output.V.Count+3>60000||added+pendingWalls.Count>=30000)return false;
                    int index=output.V.Count;
                    output.V.Add(tr.InverseTransformPoint(w0));output.V.Add(tr.InverseTransformPoint(w1));output.V.Add(tr.InverseTransformPoint(w2));
                    if(output.Normals)for(int j=0;j<3;j++)output.N.Add(normal);
                    if(output.Tangents)for(int j=0;j<3;j++)output.T.Add(new Vector4(tangent.x,tangent.y,tangent.z,1f));
                    if(output.Tex){output.UV.Add(new Vector2((float)p0.X,(float)p0.Z));output.UV.Add(new Vector2((float)p1.X,(float)p1.Z));output.UV.Add(new Vector2((float)p2.X,(float)p2.Z));}
                    output.I.Add(index);output.I.Add(index+1);output.I.Add(index+2);
                    pendingWalls.Add(new ClosureFace{P=new[]{w0,w1,w2},N=outward,TriangleOffset=-1});
                    emitted+=Vector3.Dot(cross,outward)*.5d;
                }
            }
            // Reject only this interval if float emission lost material.
            // Pending masks are not published until its area is verified.
            if(Math.Abs(planned-emitted)>.0001d+planned*.001d)
            {
                output.V.RemoveRange(startV,output.V.Count-startV);output.I.RemoveRange(startI,output.I.Count-startI);
                output.N.RemoveRange(startN,output.N.Count-startN);output.T.RemoveRange(startT,output.T.Count-startT);
                output.UV.RemoveRange(startUV,output.UV.Count-startUV);unresolved++;return true;
            }
            foreach(var wall in pendingWalls)walls.Add(wall);
            output.Added+=pendingWalls.Count;added+=pendingWalls.Count;area+=emitted;
            return true;
        }

        private string CloseDistrictCurbSides()
        {
            Transform root=districtRoot.transform.Find("Roads and junction visuals");
            if(root==null)return "CURB SIDE CLOSURE: blocked missing visuals";
            var tops=new ClosureGrid();var walls=new ClosureGrid();
            var asphaltWalls=new List<ClosureFace>();
            var edges=new Dictionary<(Vector3,Vector3),ClosureEdge>();
            var outputs=new Dictionary<MeshFilter,ClosureOutput>();
            var curbTops = new List<ClosureFace>();
            foreach(var filter in root.GetComponentsInChildren<MeshFilter>(false))
            {
                bool curb=filter.name=="Sidewalks"||filter.name=="SidewalkBase";
                if(!curb&&filter.name!="Asphalt")continue;
                var mesh=filter.sharedMesh;var renderer=filter.GetComponent<MeshRenderer>();
                if(mesh==null||!mesh.isReadable||mesh.subMeshCount!=1||mesh.GetTopology(0)!=MeshTopology.Triangles||
                    renderer==null||!renderer.enabled||renderer.isPartOfStaticBatch)return "CURB SIDE CLOSURE: blocked unreadable "+filter.name;
                var v=mesh.vertices;var indices=mesh.GetTriangles(0);
                float floor=float.PositiveInfinity;
                for(int i=0;i<v.Length;i++)
                {
                    v[i]=filter.transform.TransformPoint(v[i]);
                    if(!float.IsFinite(v[i].x)||!float.IsFinite(v[i].y)||!float.IsFinite(v[i].z)||
                        v[i].y<-.205f||v[i].y>.305f)return "CURB SIDE CLOSURE: blocked unsupported height "+filter.transform.parent.name;
                    floor=Mathf.Min(floor,v[i].y);
                }
                if(curb)
                {
                    if(Mathf.Abs(floor+.2f)>.005f)return "CURB SIDE CLOSURE: blocked unknown skirt base "+filter.transform.parent.name;
                    foreach(var attr in mesh.GetVertexAttributes())
                        if(attr.attribute!=UnityEngine.Rendering.VertexAttribute.Position&&attr.attribute!=UnityEngine.Rendering.VertexAttribute.Normal&&
                            attr.attribute!=UnityEngine.Rendering.VertexAttribute.Tangent&&attr.attribute!=UnityEngine.Rendering.VertexAttribute.TexCoord0)
                            return "CURB SIDE CLOSURE: blocked unsupported attributes";
                    outputs.Add(filter,new ClosureOutput(filter));
                }
                for(int i=0;i<indices.Length;i+=3)
                {
                    Vector3 a=v[indices[i]],b=v[indices[i+1]],c=v[indices[i+2]];
                    Vector3 n=Vector3.Cross(b-a,c-a);
                    if(n.sqrMagnitude<1e-16f)continue;
                    var face=new ClosureFace{P=new[]{a,b,c},N=n.normalized,TriangleOffset=-1};
                    if(n.y>2f*CurbAreaTolerance&&face.N.y>.65f)
                    {
                        tops.Add(face);
                        if(!curb)continue;
                        if(Mathf.Min(a.y,b.y,c.y)<.10f)return "CURB SIDE CLOSURE: blocked unsupported top";
                        face.Filter = filter;
                        face.TriangleOffset = i;
                        curbTops.Add(face);
                    }
                    else if(Mathf.Abs(face.N.y)<.01f)
                    {
                        if (curb)
                        {
                            face.TriangleOffset = i;
                            outputs[filter].OriginalWalls.Add(face);
                        }
                        else asphaltWalls.Add(face);
                        walls.Add(face);
                    }
                }
            }
            var nearby=new HashSet<ClosureFace>();var wallNearby=new HashSet<ClosureFace>();
            int removedTopSlivers = 0;
            foreach (var face in curbTops)
                face.Removed = IsUnsupportedClosureSliver(face,tops,nearby);
            MarkIsolatedClosureIslands(curbTops,tops,nearby);
            foreach (var face in curbTops)
            {
                if (face.Removed)
                {
                    outputs[face.Filter].RemovedTopOffsets.Add(face.TriangleOffset);
                    removedTopSlivers++;
                    continue;
                }
                for (int j = 0; j < 3; j++)
                {
                    Vector3 p = face.P[j], q = face.P[(j+1)%3];
                    var key = ClosureLex(p,q) ? (p,q) : (q,p);
                    if (edges.TryGetValue(key,out var edge))
                    {
                        edge.Count++;
                        edge.Opposite |= edge.A.Equals(q) && edge.B.Equals(p);
                    }
                    else edges.Add(key,new ClosureEdge {A=p,B=q,Filter=face.Filter,Owner=face});
                }
            }
            var spans=new List<ClosureSpan>();var cuts=new List<double>();
            int candidates=0,intervals=0,unresolved=0,added=0,skippedShortEdges=0;double area=0d;
            var orderedEdges=new List<ClosureEdge>(edges.Values);
            orderedEdges.Sort((x,y)=>ClosureLex(x.A,y.A)?-1:ClosureLex(y.A,x.A)?1:ClosureLex(x.B,y.B)?-1:ClosureLex(y.B,x.B)?1:0);
            var activeEdges = new List<ClosureEdge>(orderedEdges.Count);
            // Pass 1: retain supported portions of original walls and discard
            // orphaned walls before new wall occlusion checks run.
            foreach(var edge in orderedEdges)
            {
                if(edge.Count==2&&edge.Opposite)continue;
                Vector3 a=edge.A,b=edge.B;
                Vector3 outward=new Vector3(a.z-b.z,0f,b.x-a.x);
                float len=outward.magnitude;if(len<.0002f){skippedShortEdges++;continue;}outward/=len;
                if (!RetainOriginalWallsAtEdge(walls,wallNearby,a,b,outward))
                    return "CURB SIDE CLOSURE: blocked original wall partition budget; no walls applied";
                activeEdges.Add(edge);
            }
            double removedWallArea = 0d;
            int removedWalls = 0, trimmedWalls = 0;
            foreach (var output in outputs.Values)
            {
                if (!TrimOriginalClosureWalls(output, ref removedWallArea))
                    return "CURB SIDE CLOSURE: blocked original wall partition/output budget; no walls applied";
                removedWalls += output.RemovedWalls;
                trimmedWalls += output.TrimmedWalls;
            }
            var survivingWalls = new ClosureGrid();
            foreach (var asphaltWall in asphaltWalls) survivingWalls.Add(asphaltWall);
            foreach (var output in outputs.Values)
            {
                var tr = output.Filter.transform;
                for (int i = 0; i + 2 < output.I.Count; i += 3)
                {
                    Vector3 wa = tr.TransformPoint(output.V[output.I[i]]);
                    Vector3 wb = tr.TransformPoint(output.V[output.I[i + 1]]);
                    Vector3 wc = tr.TransformPoint(output.V[output.I[i + 2]]);
                    Vector3 wn = Vector3.Cross(wb - wa, wc - wa);
                    if (wn.sqrMagnitude < 1e-16f) continue;
                    Vector3 wnu = wn.normalized;
                    if (Mathf.Abs(wnu.y) < .01f)
                        survivingWalls.Add(new ClosureFace { P = new[] { wa, wb, wc }, N = wnu, TriangleOffset = -1 });
                }
            }
            // Pass 2: emit new outward walls against surviving walls only.
            foreach(var edge in activeEdges)
            {
                Vector3 a=edge.A,b=edge.B;
                Vector3 outward=new Vector3(a.z-b.z,0f,b.x-a.x);
                float len=outward.magnitude;outward/=len;
                candidates++;tops.Query(a,b,nearby);spans.Clear();cuts.Clear();cuts.Add(0d);cuts.Add(1d);
                foreach(var face in nearby)
                {
                    // The edge's own upward triangle provides inward
                    // support over its entire length, even for a thin sliver.
                    if (face == edge.Owner || face.Removed) continue;
                    for(int side=-1;side<=1;side+=2)
                    {
                        double offset=side*.002d;
                        var p=new CurbPoint(a.x+outward.x*offset,a.z+outward.z*offset);
                        var q=new CurbPoint(b.x+outward.x*offset,b.z+outward.z*offset);
                        bool found = ClosureClip(face.P,p,q,out double lo,out double hi);
                        // Infinitesimal curb contact can close a same-height
                        // seam. A lower surface must have finite width
                        // outside the edge to cover the skirt below it.
                        if (side > 0 && face.Filter != null &&
                            ClosureClip(face.P,new CurbPoint(a),new CurbPoint(b),out double exactLo,
                                out double exactHi,outward.x,outward.z) &&
                            CurbPlaneY(face.P,ClosurePoint(a,b,exactLo)) >= ClosureEdgeHeight(a,b,exactLo)-CurbPlaneTolerance &&
                            CurbPlaneY(face.P,ClosurePoint(a,b,exactHi)) >= ClosureEdgeHeight(a,b,exactHi)-CurbPlaneTolerance)
                        {
                            if (found && exactHi >= lo && exactLo <= hi)
                            {
                                lo = Math.Min(lo,exactLo);
                                hi = Math.Max(hi,exactHi);
                            }
                            else
                            {
                                spans.Add(new ClosureSpan{Lo=exactLo,Hi=exactHi,Face=face,Outside=side>0});
                                cuts.Add(exactLo); cuts.Add(exactHi);
                            }
                        }
                        if (found)
                        {
                            spans.Add(new ClosureSpan{Lo=lo,Hi=hi,Face=face,Outside=side>0});
                            cuts.Add(lo); cuts.Add(hi);
                        }
                    }
                }
                // Neighbor planes can cross inside an interval even when
                // neither triangle ends there. Split at those height changes
                // to avoid interpolating a lower boundary above both planes.
                for(int i=0;i<spans.Count;i++)
                {
                    var left=spans[i];
                    if(!left.Outside)
                    {
                        double d0=CurbPlaneY(left.Face.P,ClosurePoint(a,b,left.Lo))-(a.y+((double)b.y-a.y)*left.Lo)-.003d;
                        double d1=CurbPlaneY(left.Face.P,ClosurePoint(a,b,left.Hi))-(a.y+((double)b.y-a.y)*left.Hi)-.003d;
                        if(d0*d1<0d)cuts.Add(left.Lo+(left.Hi-left.Lo)*d0/(d0-d1));
                        continue;
                    }
                    for(int j=i+1;j<spans.Count;j++)
                    {
                        var right=spans[j];if(!right.Outside)continue;
                        double lo=Math.Max(left.Lo,right.Lo),hi=Math.Min(left.Hi,right.Hi);
                        if(hi<=lo)continue;
                        var p=ClosurePoint(a,b,lo);var q=ClosurePoint(a,b,hi);
                        double d0=CurbPlaneY(left.Face.P,p)-CurbPlaneY(right.Face.P,p);
                        double d1=CurbPlaneY(left.Face.P,q)-CurbPlaneY(right.Face.P,q);
                        if(d0*d1<0d)cuts.Add(lo+(hi-lo)*d0/(d0-d1));
                    }
                }
                cuts.Sort();
                for(int k=1;k<cuts.Count;k++)
                {
                    double lo=cuts[k-1],hi=cuts[k];if((hi-lo)*len<.0002d)continue;
                    double mid=(lo+hi)*.5d;
                    var p=ClosurePoint(a,b,lo);var q=ClosurePoint(a,b,hi);
                    double highA=a.y+((double)b.y-a.y)*lo,highB=a.y+((double)b.y-a.y)*hi;
                    double lowA=-.2d,lowB=-.2d;bool hidden=false,unknown=false;
                    foreach(var span in spans)
                    {
                        if(mid<span.Lo||mid>span.Hi)continue;
                        if(!ClosureHeight(span.Face,p,out double y0)||!ClosureHeight(span.Face,q,out double y1)){unknown=true;break;}
                        if(span.Outside){lowA=Math.Max(lowA,y0);lowB=Math.Max(lowB,y1);}
                        else
                        {
                            if(y0>highA+.003d||y1>highB+.003d){hidden=true;break;}
                        }
                    }
                    if(unknown){unresolved++;continue;}
                    if(hidden||highA-lowA<=.003d&&highB-lowB<=.003d)continue;
                    double ga=highA-lowA,gb=highB-lowB;
                    if(ga<0d||gb<0d)
                    {
                        double t=ga/(ga-gb);
                        if(ga<0d){lo=lo+(hi-lo)*t;lowA=a.y+((double)b.y-a.y)*lo;}
                        else{hi=lo+(hi-lo)*t;lowB=a.y+((double)b.y-a.y)*hi;}
                    }
                    if((hi-lo)*len<.0002d)continue;
                    intervals++;
                    if(!EmitClosure(outputs[edge.Filter],survivingWalls,wallNearby,a,b,outward,lo,hi,lowA,lowB,ref added,ref area,ref unresolved))
                        return "CURB SIDE CLOSURE: blocked partition/output budget; no walls applied";
                }
            }
            var replacements=new List<(ClosureOutput output,Mesh mesh)>();
            try
            {
                foreach(var output in outputs.Values)
                {
                    if(output.Added==0 && output.RemovedWalls==0 && output.TrimmedWalls==0 && output.RemovedTopOffsets.Count==0)continue;
                    var mesh=new Mesh{name=output.Source.name+" (closed curb sides)"};
                    replacements.Add((output,mesh));
                    mesh.SetVertices(output.V);
                    if(output.Normals)mesh.SetNormals(output.N);
                    if(output.Tangents)mesh.SetTangents(output.T);
                    if(output.Tex)mesh.SetUVs(0,output.UV);
                    mesh.SetTriangles(output.I,0);mesh.RecalculateBounds();
                }
            }
            catch
            {
                foreach(var replacement in replacements)ReleaseCurbVisualMesh(replacement.mesh);
                throw;
            }
            foreach(var replacement in replacements)
            {
                var output=replacement.output;int old=-1;
                for(int i=0;i<curbVisualCopies.Count;i++)if(curbVisualCopies[i].filter==output.Filter){old=i;break;}
                output.Filter.sharedMesh=replacement.mesh;
                if(old>=0)
                {
                    var previous=curbVisualCopies[old];
                    curbVisualCopies[old]=(output.Filter,previous.original,replacement.mesh);
                    ReleaseCurbVisualMesh(previous.visual);
                }
                else curbVisualCopies.Add((output.Filter,output.Source,replacement.mesh));
            }
            var details=new List<string>();
            foreach(var output in outputs.Values)
                if(output.Added>0 || output.RemovedWalls>0 || output.TrimmedWalls>0 || output.RemovedTopOffsets.Count>0)
                    details.Add(output.Filter.transform.parent.name+"="+output.Added+"/"+output.RemovedWalls+"/"+
                        output.TrimmedWalls+"/"+output.RemovedTopOffsets.Count);
            return "CURB SIDE CLOSURE: inspected "+outputs.Count+", changed "+replacements.Count+
                ", edge candidates "+candidates+", skipped degenerate edges (<0.2mm) "+skippedShortEdges+
                ", exposed intervals "+intervals+", unresolved intervals "+unresolved+
                ", added faces "+added+", wall area "+area.ToString("F5")+"m2, removed original faces "+
                removedWalls+", trimmed original faces "+trimmedWalls+", removed wall area "+removedWallArea.ToString("F5")+
                "m2, removed unsupported render top slivers "+removedTopSlivers+"; render only, colliders unchanged"+
                "\n[ProceduralWorld] CURB SIDE DETAILS: added walls/removed walls/trimmed walls/removed top slivers "+
                string.Join("; ",details);
        }

        [Serializable]
        private sealed class DistrictSurfaceEvidence
        {
            public string path, role, mesh, cooking, error;
            public bool enabled;
            public float[] localToWorldRowMajor;
            public Vector3[] vertices;
            public int[] triangles;
        }

        [Serializable]
        private sealed class DistrictSurfaceEvidenceFile
        {
            public string sourceScene, unityVersion;
            public List<DistrictSurfaceEvidence> surfaces = new List<DistrictSurfaceEvidence>();
        }

        private static string EvidencePath(Transform item, Transform root)
        {
            string result = item.name;
            while (item.parent != null && item.parent != root)
            { item = item.parent; result = item.name + "/" + result; }
            return result;
        }

        private void ExportDistrictSurfaceEvidence()
        {
            // Editor build copy only, before static batching. Includes the
            // authoritative collision meshes and the actual repaired visuals.
            // No scene asset, collider or production runtime is changed.
            Transform visuals = districtRoot.transform.Find("Roads and junction visuals");
            if (visuals == null) throw new InvalidOperationException("Missing road visuals");
            var evidence = new DistrictSurfaceEvidenceFile { sourceScene = sourceScene, unityVersion = Application.unityVersion };
            foreach (var filter in visuals.GetComponentsInChildren<MeshFilter>(false))
            {
                if (filter.name != "Sidewalks" && filter.name != "SidewalkBase" &&
                    filter.name != "Asphalt" && filter.name != "Crosswalks") continue;
                var collider = filter.GetComponent<MeshCollider>();
                var renderer = filter.GetComponent<MeshRenderer>();
                if (collider != null)
                    AddDistrictSurfaceEvidence(evidence,filter.transform,visuals,collider.sharedMesh,"collider",
                        collider.enabled,collider.cookingOptions.ToString());
                AddDistrictSurfaceEvidence(evidence,filter.transform,visuals,filter.sharedMesh,"render",
                    renderer != null && renderer.enabled,"");
                foreach (var copy in curbVisualCopies)
                    if (copy.filter == filter)
                    {
                        AddDistrictSurfaceEvidence(evidence,filter.transform,visuals,copy.original,"original-render",
                            renderer != null && renderer.enabled,"");
                        break;
                    }
            }
            string directory = System.IO.Path.GetFullPath(System.IO.Path.Combine(Application.dataPath,"..","Builds","PlayableDistrict"));
            System.IO.Directory.CreateDirectory(directory);
            string path = System.IO.Path.Combine(directory,"CurbGeometryAudit_" +
                DateTime.Now.ToString("yyyyMMdd_HHmmss_fff") + ".json");
            System.IO.File.WriteAllText(path,JsonUtility.ToJson(evidence));
            Debug.Log("[ProceduralWorld] CURB GEOMETRY EVIDENCE: " + path + "; " + evidence.surfaces.Count + " surface records");
        }

        private static void AddDistrictSurfaceEvidence(DistrictSurfaceEvidenceFile evidence, Transform item,
            Transform root, Mesh mesh, string role, bool enabled, string cooking)
        {
            var record = new DistrictSurfaceEvidence { path = EvidencePath(item,root), role = role,
                mesh = mesh != null ? mesh.name : "missing", enabled = enabled, cooking = cooking,
                localToWorldRowMajor = new float[16] };
            Matrix4x4 matrix = item.localToWorldMatrix;
            for (int row=0;row<4;row++)
                for (int col=0;col<4;col++) record.localToWorldRowMajor[row*4+col] = matrix[row,col];
            evidence.surfaces.Add(record);
            try
            {
                if (mesh == null || !mesh.isReadable) { record.error = "missing or unreadable"; return; }
                for (int i=0;i<mesh.subMeshCount;i++)
                    if (mesh.GetTopology(i) != MeshTopology.Triangles) { record.error = "non-triangle topology"; return; }
                record.vertices = mesh.vertices;
                record.triangles = mesh.triangles;
            }
            catch (Exception ex) { record.error = ex.Message; }
        }

        // Called only on the build pipeline's temporary scene, before it
        // serializes and combines render meshes. Source assets stay intact.
        public void BakeCurbVisualsForDistrictBuild()
        {
            if (Application.isPlaying || !UnityEditor.BuildPipeline.isBuildingPlayer ||
                districtRoot == null || districtRoot.scene != gameObject.scene)
                throw new InvalidOperationException("Expected a district build scene copy.");
            try
            {
                bakedCurbVisualSummary = PrepareCurbVisuals() + "\n[ProceduralWorld] " + CloseDistrictCurbSides() + "\n[ProceduralWorld] " + PrepareCrosswalkVisuals() +
                    "\n[ProceduralWorld] " + AuditDistrictCurbColliders();
                try { ExportDistrictSurfaceEvidence(); }
                catch (Exception ex) { Debug.LogWarning("[ProceduralWorld] CURB GEOMETRY EVIDENCE unavailable: " + ex.Message); }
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
        private bool ownsRate, priorRunInBackground;
        private bool summaryWritten;
        private double started, nextReport, autoQuitSeconds;
        private bool autoQuitTriggered;
        private const int FrameBinCount = 20001;
        private int[] frameBins;
        private readonly List<float> frameOverflow = new List<float>(32);
        private int postWarmupFrames, postWarmupSlow33, postWarmupSlow50, postWarmupSlow100;
        private double postWarmupSumMs;
        private float postWarmupMaxMs;

        // Zero/low-GC hardware & profiler frame telemetry (Stage 12.17)
        private struct FrameMetricSample
        {
            public float elapsedSec;
            public float dtMs;
            public float ftCpuMs;
            public float ftGpuMs;
            public float mainMs;
            public float renderMs;
            public float physProcMs;
            public float physSimMs;
            public long gcAllocBytes;
            public long drawCalls;
            public long batches;
            public long setPass;
            public float totalUsedMb;
            public int activeNpcs;
            public int npcContacts;
            public int playerContacts;
            public int activeRenderers;
            public int activeColliders;
        }

        private FrameTiming[] frameTimingsBuf;
        private int[] gpuBins;
        private readonly List<float> gpuOverflow = new List<float>(32);
        private int gpuPostWarmupSamples;
        private double gpuPostWarmupSumMs;
        private float gpuPostWarmupMaxMs;
        private int gpuSlow33, gpuSlow50, gpuSlow100;
        private double physProcSumMs, physSimSumMs, mainThreadSumMs, renderThreadSumMs;
        private float physProcMaxMs, physSimMaxMs;
        private long totalGcAllocBytes, drawCallsSum, batchesSum, memUsedPeakBytes;
        private int profilerSamplesCount, cachedActiveRenderers, cachedActiveColliders, sceneCountSampleCountdown;
        private string metricsCsvPath;
        private List<FrameMetricSample> metricSamples;
        private bool autoDriveEnabled;
        private SplineRoad autoDriveRoad;
        private bool autoDriveForward = true;
        private float autoDriveT;
        private readonly List<GameObject> autoDriveNpcScratch = new List<GameObject>(32);

        private ProfilerRecorder recMainThread;
        private ProfilerRecorder recRenderThread;
        private ProfilerRecorder recPhysProc;
        private ProfilerRecorder recPhysSim;
        private ProfilerRecorder recGcAlloc;
        private ProfilerRecorder recDrawCalls;
        private ProfilerRecorder recBatches;
        private ProfilerRecorder recSetPass;
        private ProfilerRecorder recTotalMem;

        private static double ParseAutoQuitSeconds()
        {
            string[] args = Environment.GetCommandLineArgs();
            for (int i = 0; i + 1 < args.Length; i++)
            {
                if ((string.Equals(args[i], "-districtQuitAfterSeconds", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(args[i], "-districtDuration", StringComparison.OrdinalIgnoreCase)) &&
                    double.TryParse(args[i + 1], NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds) &&
                    double.IsFinite(seconds) && seconds > 0d)
                    return seconds;
            }
            return 0d;
        }

        private static int ParseCliInt(string flag, int fallback, int min, int max)
        {
            string[] args = Environment.GetCommandLineArgs();
            for (int i = 0; i + 1 < args.Length; i++)
            {
                if (string.Equals(args[i], flag, StringComparison.OrdinalIgnoreCase) &&
                    int.TryParse(args[i + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int val))
                    return Mathf.Clamp(val, min, max);
            }
            return fallback;
        }

        private static string ParseCliString(string flag)
        {
            string[] args = Environment.GetCommandLineArgs();
            for (int i = 0; i + 1 < args.Length; i++)
            {
                if (string.Equals(args[i], flag, StringComparison.OrdinalIgnoreCase))
                    return args[i + 1];
            }
            return null;
        }

        private static bool HasCliFlag(string flag)
        {
            string[] args = Environment.GetCommandLineArgs();
            for (int i = 0; i < args.Length; i++)
            {
                if (string.Equals(args[i], flag, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        private static float BinPercentile(int[] bins, List<float> overflow, int sampleCount, double quantile)
        {
            if (sampleCount <= 0 || bins == null) return 0f;
            int target = Mathf.Clamp((int)Math.Ceiling(quantile * sampleCount), 1, sampleCount);
            int seen = 0;
            for (int i = 0; i < bins.Length; i++)
            {
                seen += bins[i];
                if (seen >= target) return i * .1f;
            }
            overflow.Sort();
            int index = Mathf.Clamp(target - seen - 1, 0, overflow.Count - 1);
            return overflow.Count > 0 ? overflow[index] : 0f;
        }

        private float FramePercentile(double quantile)
        {
            if (postWarmupFrames <= 0) return 0f;
            int target = Mathf.Clamp((int)Math.Ceiling(quantile * postWarmupFrames), 1, postWarmupFrames);
            int seen = 0;
            for (int i = 0; i < FrameBinCount; i++)
            {
                seen += frameBins[i];
                if (seen >= target) return i * .1f;
            }
            if (frameOverflow.Count == 0) return postWarmupMaxMs;
            frameOverflow.Sort();
            int idx = Mathf.Clamp(target - seen - 1, 0, frameOverflow.Count - 1);
            return frameOverflow[idx];
        }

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
                int targetNpcCount = ParseCliInt("-districtNpcCount", 6, 1, 24);
                string seedRaw = ParseCliString("-districtSeed");
                if (!string.IsNullOrEmpty(seedRaw) && int.TryParse(seedRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int seed))
                {
                    UnityEngine.Random.InitState(seed);
                }
                result.Spawner.CaptureDistrictPreviewSurfaces(visuals);
                result.Spawner.ConfigureDistrictPreview(npcPrefab, player.transform, targetNpcCount);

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
                    try { PrepareCurbVisuals(); Debug.Log("[ProceduralWorld] " + PrepareCrosswalkVisuals()); }
                    catch (Exception ex) { RestoreCurbVisuals(); Debug.LogWarning("[ProceduralWorld] CURB VISUAL skipped: " + ex.Message); }
                }
                priorRate = Application.targetFrameRate;
                Application.targetFrameRate = 60;
                ownsRate = true;
                frameBins = new int[FrameBinCount];
                gpuBins = new int[FrameBinCount];
                frameTimingsBuf = new FrameTiming[4];
                frameOverflow.Clear();
                gpuOverflow.Clear();
                postWarmupFrames = postWarmupSlow33 = postWarmupSlow50 = postWarmupSlow100 = 0;
                postWarmupSumMs = 0d;
                postWarmupMaxMs = 0f;
                gpuPostWarmupSamples = gpuSlow33 = gpuSlow50 = gpuSlow100 = 0;
                gpuPostWarmupSumMs = 0d;
                gpuPostWarmupMaxMs = 0f;
                physProcSumMs = physSimSumMs = mainThreadSumMs = renderThreadSumMs = 0d;
                physProcMaxMs = physSimMaxMs = 0f;
                totalGcAllocBytes = drawCallsSum = batchesSum = memUsedPeakBytes = 0;
                profilerSamplesCount = 0;
                sceneCountSampleCountdown = 0;
                autoQuitSeconds = ParseAutoQuitSeconds();
                autoQuitTriggered = false;
                if (autoQuitSeconds > 0d)
                {
                    priorRunInBackground = Application.runInBackground;
                    Application.runInBackground = true;
                }
                autoDriveEnabled = HasCliFlag("-districtAutoDrive");
                metricsCsvPath = ParseCliString("-districtMetricsCsv");
                if (!string.IsNullOrEmpty(metricsCsvPath))
                    metricSamples = new List<FrameMetricSample>(4800);
                StartProfilerRecorders();
                if (autoDriveEnabled) InitAutoDriveRoute();
                started = Time.realtimeSinceStartupAsDouble;
                nextReport = started + 15d;
                int configuredNpc = ParseCliInt("-districtNpcCount", 6, 1, 24);
                Debug.Log("[ProceduralWorld] PLAYABLE COPY READY: " + sourceScene + "; " + expectedRoads +
                    " roads, player " + spawnRoad + ", target " + configuredNpc + " NPCs, autoDrive=" + autoDriveEnabled +
                    "; through-route roads " + session.Spawner.DistrictPreviewThroughRoadCount + "; graphics " +
                    SystemInfo.graphicsDeviceType + " (" + SystemInfo.graphicsDeviceName + "); Full Generate locked.");
            }
            catch (Exception ex)
            {
                Debug.LogError("[ProceduralWorld] PLAYABLE COPY BLOCKED: " + ex.Message);
                enabled = false;
            }
        }

        private void FixedUpdate()
        {
            if (session == null || !autoDriveEnabled || session.Controller == null || session.Player == null) return;
            StepAutoDrive();
        }

        private void Update()
        {
            if (session == null) return;
            double now = Time.realtimeSinceStartupAsDouble;
            double elapsed = now - started;

            FrameTimingManager.CaptureFrameTimings();
            uint ftCount = frameTimingsBuf != null ? FrameTimingManager.GetLatestTimings((uint)frameTimingsBuf.Length, frameTimingsBuf) : 0u;
            float ftCpuMs = ftCount > 0u ? (float)frameTimingsBuf[0].cpuFrameTime : 0f;
            float ftGpuMs = ftCount > 0u ? (float)frameTimingsBuf[0].gpuFrameTime : 0f;
            float mainMs = ReadRecorderMs(recMainThread);
            if (ftCount > 0u && mainMs <= 0f) mainMs = (float)frameTimingsBuf[0].cpuMainThreadFrameTime;
            float renderMs = ReadRecorderMs(recRenderThread);
            if (ftCount > 0u && renderMs <= 0f) renderMs = (float)frameTimingsBuf[0].cpuRenderThreadFrameTime;
            float physProcMs = ReadRecorderMs(recPhysProc);
            float physSimMs = ReadRecorderMs(recPhysSim);
            long gcBytes = recGcAlloc.Valid && recGcAlloc.Count > 0 ? recGcAlloc.LastValue : 0;
            long drawCalls = recDrawCalls.Valid && recDrawCalls.Count > 0 ? recDrawCalls.LastValue : 0;
            long batches = recBatches.Valid && recBatches.Count > 0 ? recBatches.LastValue : 0;
            long setPass = recSetPass.Valid && recSetPass.Count > 0 ? recSetPass.LastValue : 0;
            long totalMem = recTotalMem.Valid && recTotalMem.Count > 0 ? recTotalMem.LastValue : 0;

            if (sceneCountSampleCountdown <= 0)
            {
                sceneCountSampleCountdown = 60;
                SampleActiveSceneCounts();
            }
            else sceneCountSampleCountdown--;

            if (elapsed >= 5d && frameBins != null)
            {
                float ms = Time.unscaledDeltaTime * 1000f;
                if (float.IsFinite(ms) && ms > 0f)
                {
                    postWarmupFrames++;
                    postWarmupSumMs += ms;
                    if (ms > postWarmupMaxMs) postWarmupMaxMs = ms;
                    if (ms > 33.33f) postWarmupSlow33++;
                    if (ms > 50f) postWarmupSlow50++;
                    if (ms > 100f) postWarmupSlow100++;
                    int bin = (int)(ms * 10f + .5f);
                    if (bin < 0) bin = 0;
                    if (bin < FrameBinCount) frameBins[bin]++;
                    else frameOverflow.Add(ms);
                }

                if (ftCount > 0u && float.IsFinite(ftGpuMs) && ftGpuMs > 0f)
                {
                    gpuPostWarmupSamples++;
                    gpuPostWarmupSumMs += ftGpuMs;
                    if (ftGpuMs > gpuPostWarmupMaxMs) gpuPostWarmupMaxMs = ftGpuMs;
                    if (ftGpuMs > 33.33f) gpuSlow33++;
                    if (ftGpuMs > 50f) gpuSlow50++;
                    if (ftGpuMs > 100f) gpuSlow100++;
                    int gbin = (int)(ftGpuMs * 10f + .5f);
                    if (gbin < 0) gbin = 0;
                    if (gbin < FrameBinCount) gpuBins[gbin]++;
                    else gpuOverflow.Add(ftGpuMs);
                }

                profilerSamplesCount++;
                mainThreadSumMs += mainMs;
                renderThreadSumMs += renderMs;
                physProcSumMs += physProcMs;
                physSimSumMs += physSimMs;
                if (physProcMs > physProcMaxMs) physProcMaxMs = physProcMs;
                if (physSimMs > physSimMaxMs) physSimMaxMs = physSimMs;
                totalGcAllocBytes += gcBytes;
                drawCallsSum += drawCalls;
                batchesSum += batches;
                if (totalMem > memUsedPeakBytes) memUsedPeakBytes = totalMem;

                if (metricSamples != null)
                {
                    metricSamples.Add(new FrameMetricSample
                    {
                        elapsedSec = (float)elapsed,
                        dtMs = ms,
                        ftCpuMs = ftCpuMs,
                        ftGpuMs = ftGpuMs,
                        mainMs = mainMs,
                        renderMs = renderMs,
                        physProcMs = physProcMs,
                        physSimMs = physSimMs,
                        gcAllocBytes = gcBytes,
                        drawCalls = drawCalls,
                        batches = batches,
                        setPass = setPass,
                        totalUsedMb = totalMem / (1024f * 1024f),
                        activeNpcs = session.Spawner != null ? session.Spawner.ActiveNpcCount : 0,
                        npcContacts = NpcCarAgent.DistrictPreviewNpcContacts,
                        playerContacts = NpcCarAgent.DistrictPreviewPlayerContacts,
                        activeRenderers = cachedActiveRenderers,
                        activeColliders = cachedActiveColliders
                    });
                }
            }
            if (autoQuitSeconds > 0d && !autoQuitTriggered && elapsed >= autoQuitSeconds)
            {
                autoQuitTriggered = true;
                Finish();
                Application.Quit();
                return;
            }
            if (now < nextReport) return;
            nextReport = now + 15d;
            Report("LIVE");
        }

        private void StartProfilerRecorders()
        {
            recMainThread = ProfilerRecorder.StartNew(ProfilerCategory.Internal, "Main Thread", 15);
            recRenderThread = ProfilerRecorder.StartNew(ProfilerCategory.Render, "Render Thread", 15);
            recPhysProc = ProfilerRecorder.StartNew(ProfilerCategory.Physics, "Physics.Processing", 15);
            recPhysSim = ProfilerRecorder.StartNew(ProfilerCategory.Physics, "Physics.Simulate", 15);
            recGcAlloc = ProfilerRecorder.StartNew(ProfilerCategory.Memory, "GC Allocated In Frame", 15);
            recDrawCalls = ProfilerRecorder.StartNew(ProfilerCategory.Render, "Draw Calls Count", 15);
            recBatches = ProfilerRecorder.StartNew(ProfilerCategory.Render, "Batches Count", 15);
            recSetPass = ProfilerRecorder.StartNew(ProfilerCategory.Render, "SetPass Calls Count", 15);
            recTotalMem = ProfilerRecorder.StartNew(ProfilerCategory.Memory, "Total Used Memory", 15);
        }

        private void DisposeProfilerRecorders()
        {
            if (recMainThread.Valid) recMainThread.Dispose();
            if (recRenderThread.Valid) recRenderThread.Dispose();
            if (recPhysProc.Valid) recPhysProc.Dispose();
            if (recPhysSim.Valid) recPhysSim.Dispose();
            if (recGcAlloc.Valid) recGcAlloc.Dispose();
            if (recDrawCalls.Valid) recDrawCalls.Dispose();
            if (recBatches.Valid) recBatches.Dispose();
            if (recSetPass.Valid) recSetPass.Dispose();
            if (recTotalMem.Valid) recTotalMem.Dispose();
        }

        private static float ReadRecorderMs(ProfilerRecorder r) =>
            r.Valid && r.Count > 0 ? r.LastValue * 1e-6f : 0f;

        private void SampleActiveSceneCounts()
        {
            var renderers = FindObjectsByType<Renderer>(FindObjectsInactive.Exclude, FindObjectsSortMode.None);
            int rCount = 0;
            for (int i = 0; i < renderers.Length; i++)
                if (renderers[i] != null && renderers[i].enabled) rCount++;
            cachedActiveRenderers = rCount;

            var colliders = FindObjectsByType<Collider>(FindObjectsInactive.Exclude, FindObjectsSortMode.None);
            int cCount = 0;
            for (int i = 0; i < colliders.Length; i++)
                if (colliders[i] != null && colliders[i].enabled) cCount++;
            cachedActiveColliders = cCount;
        }

        private void InitAutoDriveRoute()
        {
            if (RoadNetworkManager.Instance == null || session == null || session.Player == null) return;
            var best = RoadNetworkManager.Instance.GetClosestRoadPoint(session.Player.position);
            autoDriveRoad = best.road;
            autoDriveT = best.t;
            if (autoDriveRoad != null)
            {
                Vector3 tangent = autoDriveRoad.GetTangent(autoDriveT);
                autoDriveForward = Vector3.Dot(tangent, session.Player.transform.forward) >= 0f;
            }
        }

        private void StepAutoDrive()
        {
            if (autoDriveRoad == null) InitAutoDriveRoute();
            if (autoDriveRoad == null) return;

            Rigidbody rb = session.Player;
            Vector3 pos = rb.position;
            float totalLen = Mathf.Max(1f, autoDriveRoad.GetTotalLength());
            autoDriveT = autoDriveRoad.GetClosestT(pos);
            float station = autoDriveRoad.TToDistance(autoDriveT);
            float remaining = autoDriveForward ? totalLen - station : station;

            // Advance seamlessly across connected through-road at junction
            if (remaining < 9f)
            {
                RoadIntersection exitNode = autoDriveForward ? autoDriveRoad.endIntersection : autoDriveRoad.startIntersection;
                if (exitNode != null && exitNode.connectedRoads != null)
                {
                    Vector3 curDir = autoDriveRoad.GetTangent(autoDriveForward ? 0.95f : 0.05f) * (autoDriveForward ? 1f : -1f);
                    curDir.y = 0f;
                    curDir.Normalize();
                    SplineRoad bestNext = null;
                    bool bestNextFwd = true;
                    float bestScore = float.NegativeInfinity;
                    for (int i = 0; i < exitNode.connectedRoads.Count; i++)
                    {
                        SplineRoad cand = exitNode.connectedRoads[i];
                        if (cand == null || cand == autoDriveRoad || !cand.IsUsable) continue;
                        if (session.Spawner != null && !session.Spawner.IsDistrictPreviewThroughRoad(cand)) continue;
                        bool candFwd = cand.startIntersection == exitNode;
                        if (!candFwd && cand.endIntersection != exitNode) continue;
                        Vector3 candDir = cand.GetTangent(candFwd ? 0.05f : 0.95f) * (candFwd ? 1f : -1f);
                        candDir.y = 0f;
                        candDir.Normalize();
                        float align = Vector3.Dot(curDir, candDir);
                        if (align > bestScore)
                        {
                            bestScore = align;
                            bestNext = cand;
                            bestNextFwd = candFwd;
                        }
                    }
                    if (bestNext != null && remaining < 6f)
                    {
                        autoDriveRoad = bestNext;
                        autoDriveForward = bestNextFwd;
                        totalLen = Mathf.Max(1f, autoDriveRoad.GetTotalLength());
                        autoDriveT = autoDriveForward ? 0.02f : 0.98f;
                        station = autoDriveRoad.TToDistance(autoDriveT);
                        remaining = autoDriveForward ? totalLen - station : station;
                    }
                }
            }

            float lookStation = autoDriveForward
                ? Mathf.Min(totalLen - 0.5f, station + 10f)
                : Mathf.Max(0.5f, station - 10f);
            Vector3 lookPos = autoDriveRoad.GetLanePosition(autoDriveRoad.DistanceToT(lookStation), autoDriveForward);
            Vector3 toTarget = lookPos - pos;
            toTarget.y = 0f;
            Vector3 fwd = rb.transform.forward;
            fwd.y = 0f;
            float angleDeg = Vector3.SignedAngle(fwd.normalized, toTarget.normalized, Vector3.up);
            float steer = Mathf.Clamp(angleDeg / 28f, -1f, 1f);

            float targetKmh = (Mathf.Abs(angleDeg) > 12f || remaining < 18f) ? 16f : 27f;

            // Yield cleanly for any NPC vehicle directly ahead in path or inside junction
            if (session.Spawner != null)
            {
                autoDriveNpcScratch.Clear();
                var active = session.Spawner.DistrictPreviewActiveNpcs;
                float minLeadDist = float.PositiveInfinity;
                for (int i = 0; i < active.Count; i++)
                {
                    GameObject npcGo = active[i];
                    if (npcGo == null || !npcGo.activeInHierarchy) continue;
                    Vector3 delta = npcGo.transform.position - pos;
                    if (Mathf.Abs(delta.y) > 3f) continue;
                    delta.y = 0f;
                    float d = delta.magnitude;
                    if (d > 22f || d < 0.1f) continue;
                    float aheadDot = Vector3.Dot(fwd.normalized, delta / d);
                    if (aheadDot > 0.65f) minLeadDist = Mathf.Min(minLeadDist, d);
                }
                if (minLeadDist < 10.5f) targetKmh = 0f;
                else if (minLeadDist < 17f) targetKmh = Mathf.Min(targetKmh, 12f);
            }

            float speedKmh = rb.linearVelocity.magnitude * 3.6f;
            float throttleOrBrake;
            if (targetKmh <= 0.1f)
                throttleOrBrake = speedKmh > 0.4f ? -1f : 0f;
            else if (speedKmh > targetKmh + 2.5f)
                throttleOrBrake = -0.55f;
            else
                throttleOrBrake = Mathf.Clamp01((targetKmh - speedKmh) / 6f);

            session.Controller.SetDistrictPreviewDriveInput(steer, throttleOrBrake, targetKmh <= 0.1f && speedKmh < 0.8f);
        }

        private static void LogDistrictSample(string message) =>
            Debug.LogFormat(LogType.Log, LogOption.NoStacktrace, null, "{0}", message);

        private void Report(string label)
        {
            if (session == null || session.Spawner == null || session.Controller == null || session.Follow == null) return;
            double avgMs = postWarmupFrames > 0 ? postWarmupSumMs / postWarmupFrames : 0d;
            float p95Ms = FramePercentile(.95d);
            float p99Ms = FramePercentile(.99d);
            LogDistrictSample("[ProceduralWorld] PLAYABLE COPY " + label + ": elapsed " +
                (Time.realtimeSinceStartupAsDouble - started).ToString("F1") + "s; NPC active " +
                session.Spawner.ActiveNpcCount + "; NPC-NPC contacts " + NpcCarAgent.DistrictPreviewNpcContacts +
                ", NPC-player " + NpcCarAgent.DistrictPreviewPlayerContacts +
                ", saturated queries " + NpcCarAgent.DistrictPreviewSaturatedQueries +
                "; player position " + (session.Player != null ? session.Player.position.ToString("F1") : "unavailable") +
                "; " + session.Spawner.DistrictPreviewSpawnSummary() +
                "; " + session.Controller.DistrictPreviewDrivingSummary() +
                "; bootstrap post-warmup frames " + postWarmupFrames + ", avg/p95/p99/max " +
                avgMs.ToString("F2") + "/" + p95Ms.ToString("F2") + "/" + p99Ms.ToString("F2") + "/" +
                postWarmupMaxMs.ToString("F2") + "ms, >33/50/100ms " + postWarmupSlow33 + "/" +
                postWarmupSlow50 + "/" + postWarmupSlow100 +
                "; " + session.Follow.DistrictCameraSummary() +
                "; observational telemetry, not automated acceptance.");
            session.Spawner.CopyDistrictPreviewActiveAgents(trafficReportAgents);
            double fixedAverage = NpcCarAgent.DistrictPreviewFixedSamples > 0 ?
                NpcCarAgent.DistrictPreviewFixedTotalMs / NpcCarAgent.DistrictPreviewFixedSamples : 0d;
            double planAvgMs = NpcCarAgent.DistrictPreviewJunctionPlanSamples > 0
                ? NpcCarAgent.DistrictPreviewJunctionPlanTotalMs / NpcCarAgent.DistrictPreviewJunctionPlanSamples
                : 0d;
            float gpuAvgMs = gpuPostWarmupSamples > 0 ? (float)(gpuPostWarmupSumMs / gpuPostWarmupSamples) : 0f;
            float gpuP95 = BinPercentile(gpuBins, gpuOverflow, gpuPostWarmupSamples, .95d);
            float gpuP99 = BinPercentile(gpuBins, gpuOverflow, gpuPostWarmupSamples, .99d);
            double mainAvg = profilerSamplesCount > 0 ? mainThreadSumMs / profilerSamplesCount : 0d;
            double renderAvg = profilerSamplesCount > 0 ? renderThreadSumMs / profilerSamplesCount : 0d;
            double physProcAvg = profilerSamplesCount > 0 ? physProcSumMs / profilerSamplesCount : 0d;
            double physSimAvg = profilerSamplesCount > 0 ? physSimSumMs / profilerSamplesCount : 0d;
            double drawAvg = profilerSamplesCount > 0 ? (double)drawCallsSum / profilerSamplesCount : 0d;
            double batchAvg = profilerSamplesCount > 0 ? (double)batchesSum / profilerSamplesCount : 0d;
            float peakMemMb = memUsedPeakBytes / (1024f * 1024f);
            float npcWaitSum = 0f, npcWaitMax = 0f, npcStopMax = 0f;
            for (int i = 0; i < trafficReportAgents.Count; i++)
            {
                var a = trafficReportAgents[i];
                if (a == null) continue;
                npcWaitSum += a.DistrictPreviewJunctionWaitSeconds;
                npcWaitMax = Mathf.Max(npcWaitMax, a.DistrictPreviewJunctionWaitSeconds);
                npcStopMax = Mathf.Max(npcStopMax, a.DistrictPreviewLongestStopSeconds);
            }
            float npcWaitAvg = trafficReportAgents.Count > 0 ? npcWaitSum / trafficReportAgents.Count : 0f;

            LogDistrictSample("[ProceduralWorld] TRAFFIC " + label + ": active controllers " +
                trafficReportAgents.Count + ", predictive brakes " + NpcCarAgent.DistrictPreviewPredictiveBrakeSteps +
                ", connectorCompletions " + NpcCarAgent.DistrictPreviewConnectorCompletions +
                ", seqGrants/Rejects " + NpcCarAgent.DistrictPreviewSequentialGrants + "/" + NpcCarAgent.DistrictPreviewSequentialRejects +
                ", junctionPlanSamples " + NpcCarAgent.DistrictPreviewJunctionPlanSamples + " avg/max " +
                planAvgMs.ToString("F3") + "/" + NpcCarAgent.DistrictPreviewJunctionPlanMaxMs.ToString("F3") + "ms" +
                ", npcWait avg/max " + npcWaitAvg.ToString("F2") + "/" + npcWaitMax.ToString("F2") + "s" +
                ", maxStop " + npcStopMax.ToString("F2") + "s" +
                ", NPC fixed avg/max " + fixedAverage.ToString("F3") + "/" +
                NpcCarAgent.DistrictPreviewFixedMaxMs.ToString("F3") + "ms");
            LogDistrictSample("[ProceduralWorld] TELEMETRY " + label +
                ": gpuSamples " + gpuPostWarmupSamples + " gpuAvg/p95/p99/max " +
                gpuAvgMs.ToString("F2") + "/" + gpuP95.ToString("F2") + "/" + gpuP99.ToString("F2") + "/" + gpuPostWarmupMaxMs.ToString("F2") + "ms" +
                ", gpuSlow>33/50/100 " + gpuSlow33 + "/" + gpuSlow50 + "/" + gpuSlow100 +
                ", mainAvg " + mainAvg.ToString("F2") + "ms, renderAvg " + renderAvg.ToString("F2") + "ms" +
                ", physProc avg/max " + physProcAvg.ToString("F2") + "/" + physProcMaxMs.ToString("F2") + "ms" +
                ", physSim avg/max " + physSimAvg.ToString("F2") + "/" + physSimMaxMs.ToString("F2") + "ms" +
                ", gcAllocTotalBytes " + totalGcAllocBytes +
                ", drawAvg " + drawAvg.ToString("F1") + ", batchAvg " + batchAvg.ToString("F1") +
                ", activeRenderers/Colliders " + cachedActiveRenderers + "/" + cachedActiveColliders +
                ", peakUsedMemMB " + peakMemMb.ToString("F1") +
                ", spawnerSpawned/Despawned " + session.Spawner.DistrictPreviewSpawnedCount + "/" + session.Spawner.DistrictPreviewDespawnedCount);
            foreach (var agent in trafficReportAgents)
                LogDistrictSample("[ProceduralWorld] TRAFFIC AGENT " + label + ": " + agent.DistrictPreviewTrafficSummary());
        }

        private void OnApplicationQuit() { Finish(); }
        private void OnDisable() { try { Finish(); } finally { RestoreCurbVisuals(); } }

        private void Finish()
        {
            if (!ownsRate) return;
            try
            {
                if (!summaryWritten) { summaryWritten = true; Report("SESSION SUMMARY"); }
                WriteMetricsCsv();
            }
            finally
            {
                if (session != null && session.Controller != null)
                    session.Controller.ClearDistrictPreviewDriveInput();
                DisposeProfilerRecorders();
                if (autoQuitSeconds > 0d) Application.runInBackground = priorRunInBackground;
                Application.targetFrameRate = priorRate;
                ownsRate = false;
            }
        }

        private void WriteMetricsCsv()
        {
            if (string.IsNullOrEmpty(metricsCsvPath) || metricSamples == null) return;
            try
            {
                string dir = Path.GetDirectoryName(metricsCsvPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                using var sw = new StreamWriter(metricsCsvPath, false);
                sw.WriteLine("elapsed_s,dt_ms,ft_cpu_ms,ft_gpu_ms,main_ms,render_ms,phys_proc_ms,phys_sim_ms,gc_alloc_bytes,draw_calls,batches,setpass,used_mem_mb,active_npcs,npc_contacts,player_contacts,active_renderers,active_colliders");
                for (int i = 0; i < metricSamples.Count; i++)
                {
                    var s = metricSamples[i];
                    sw.WriteLine(string.Format(CultureInfo.InvariantCulture,
                        "{0:F3},{1:F3},{2:F3},{3:F3},{4:F3},{5:F3},{6:F3},{7:F3},{8},{9},{10},{11},{12:F2},{13},{14},{15},{16},{17}",
                        s.elapsedSec, s.dtMs, s.ftCpuMs, s.ftGpuMs, s.mainMs, s.renderMs,
                        s.physProcMs, s.physSimMs, s.gcAllocBytes, s.drawCalls, s.batches, s.setPass,
                        s.totalUsedMb, s.activeNpcs, s.npcContacts, s.playerContacts,
                        s.activeRenderers, s.activeColliders));
                }
                LogDistrictSample("[ProceduralWorld] CSV WRITTEN: " + metricsCsvPath + " (" + metricSamples.Count + " post-warmup frames)");
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[ProceduralWorld] Failed writing metrics CSV: " + ex.Message);
            }
        }
    }
}

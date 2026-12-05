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
        // the render copy only if upward coplanar faces already cover it.
        private static bool CoveredBackFacingCurb(Vector3 a,Vector3 b,Vector3 c,List<Vector3[]> top)
        {
            Vector3 n=Vector3.Cross(b-a,c-a);
            if (!(n.y < -2f*CurbAreaTolerance && n.normalized.y<-.999f) ||
                Mathf.Max(a.y,b.y,c.y)-Mathf.Min(a.y,b.y,c.y)>CurbPlaneTolerance) return false;
            var fragments=new List<List<CurbPoint>> {new List<CurbPoint>{new CurbPoint(a),new CurbPoint(b),new CurbPoint(c)}};
            foreach (var mask in top)
            {
                if (!CurbBoundsOverlap(a,b,c,mask)||!SameCurbPlane(c,b,a,mask,true)) continue;
                var next=new List<List<CurbPoint>>();
                foreach (var poly in fragments)
                    if (!SubtractCurbMask(poly,mask,next,out _,out _)) return false;
                fragments=next;
                if (fragments.Count==0) return true;
                if (fragments.Count>128) return false;
            }
            double remaining=0d;
            foreach (var poly in fragments) remaining+=CurbArea(poly);
            return remaining<=1e-7;
        }

        // The same bounded subtraction can remove duplicate paint triangles
        // within a junction without moving the crossing or touching physics.
        private string PrepareCrosswalkVisuals()
        {
            Transform visuals = districtRoot != null ? districtRoot.transform.Find("Roads and junction visuals") : null;
            if (visuals == null) return "CROSSWALK VISUAL: no road visuals";
            var noMasks = new List<MeshFilter>();
            int inspected = 0, changed = 0, skipped = 0;
            float removed = 0f;
            var details = new List<string>();
            foreach (var filter in visuals.GetComponentsInChildren<MeshFilter>(false))
            {
                if (filter.name != "Crosswalks" || filter.sharedMesh == null ||
                    filter.transform.parent == null ||
                    !filter.transform.parent.name.StartsWith("Intersection_", StringComparison.Ordinal)) continue;
                inspected++;
                try
                {
                    if (!TryCleanCurbVisual(filter, noMasks, out float area, out string reason))
                    { skipped++; details.Add(filter.transform.parent.name + ": " + reason); }
                    else if (area > 0f) { changed++; removed += area; }
                    if (reason != "none") details.Add(filter.transform.parent.name + ": " + reason);
                }
                catch (Exception ex) { skipped++; details.Add(filter.transform.parent.name + ": " + ex.Message); }
            }
            return "CROSSWALK VISUAL: inspected " + inspected + ", changed " + changed + ", skipped " + skipped +
                ", duplicate area removed " + removed.ToString("F5") + "m2; " + string.Join("; ", details);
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
            int roadChanged = 0, roadSkipped = 0;
            float roadRemoved = 0f;
            foreach (var road in roads)
            {
                try
                {
                    if (!TryCleanCurbVisual(road,corners,out float area,out string reason))
                    { roadSkipped++; details.Add(road.transform.parent.name + " retained: " + reason); }
                    else if (area > 0f) { roadChanged++; roadRemoved += area; }
                    if (reason != "none") details.Add(road.transform.parent.name + ": " + reason);
                }
                catch (Exception ex) { roadSkipped++; details.Add(road.transform.parent.name + ": " + ex.Message); }
            }
            foreach (var corner in corners)
            {
                try
                {
                    if (TryCleanCurbVisual(corner, roads, out float area, out string reason))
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
                "m2; height-envelope ownership and top-normal repair; render-only, physical meshes unchanged.\n[ProceduralWorld] CURB VISUAL DETAILS: " + string.Join("; ", details);
            Debug.Log("[ProceduralWorld] " + summary);
            return summary;
        }

        private bool TryCleanCurbVisual(MeshFilter corner, List<MeshFilter> roads, out float removed, out string reason)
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
            for (int i=0;i<points.Length;i++) points[i] = corner.transform.TransformPoint(original[i]) - origin;
            var masks = new List<Vector3[]>();
            Bounds bounds = renderer.bounds;
            bounds.Expand(.01f);
            foreach (var road in roads)
            {
                MeshRenderer rr = road.GetComponent<MeshRenderer>();
                if (rr == null || !rr.enabled || !bounds.Intersects(rr.bounds)) continue;
                Mesh m = road.sharedMesh;
                foreach (var copy in curbVisualCopies)
                    if (copy.filter == road) { m = copy.original; break; }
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
                    if (IsCurbTop(a,b,c,allowSlope)) masks.Add(new[] {a,b,c});
                    if (masks.Count > 6000) { reason = "road mask budget"; return false; }
                }
            }

            int externalMaskCount=masks.Count;
            var allTop=new List<Vector3[]>(masks);
            if (allowSlope)
                for (int i=0;i<indices.Length;i+=3)
                {
                    Vector3 a=points[indices[i]],b=points[indices[i+1]],c=points[indices[i+2]];
                    if (IsCurbTop(a,b,c,true)) allTop.Add(new[]{a,b,c});
                }
            int backFacesRemoved=0;
            var vertices = new List<Vector3>(original);
            var ns = new List<Vector3>(normals);
            var ts = new List<Vector4>(tangents);
            var uvs = new List<Vector2>(uv);
            var tris = new List<int>(indices.Length);
            int retainedGuardFaces = 0;
            double worstAreaError = 0d;
            for (int i=0;i<indices.Length;i+=3)
            {
                int ia=indices[i], ib=indices[i+1], ic=indices[i+2];
                Vector3 a=points[ia], b=points[ib], c=points[ic];
                if (!IsCurbTop(a,b,c,allowSlope))
                {
                    if (allowSlope && CoveredBackFacingCurb(a,b,c,allTop)) { backFacesRemoved++; continue; }
                    tris.Add(ia); tris.Add(ib); tris.Add(ic);
                    continue;
                }
                var pa = new CurbPoint(a); var pb = new CurbPoint(b); var pc = new CurbPoint(c);
                var fragments = new List<List<CurbPoint>> { new List<CurbPoint> {pa,pb,pc} };
                double cut = 0d;
                bool partitionFailed = false;
                var subject=new[]{a,b,c};
                for (int maskIndex=0;maskIndex<masks.Count;maskIndex++)
                {
                    if (fragments.Count == 0) break;
                    var mask=masks[maskIndex];
                    if (!CurbBoundsOverlap(a,b,c,mask)) continue;
                    bool heightEnvelope=allowSlope && maskIndex<externalMaskCount;
                    if (!heightEnvelope && !SameCurbPlane(a,b,c,mask,allowSlope)) continue;
                    var next = new List<List<CurbPoint>>();
                    foreach (var poly in fragments)
                    {
                        double area,error;
                        bool ok=heightEnvelope ?
                            SubtractHigherCurbMask(poly,subject,mask,corner.name=="SidewalkBase",next,out area,out error) :
                            SubtractCurbMask(poly,mask,next,out area,out error);
                        if (!ok)
                        { partitionFailed = true; worstAreaError = Math.Max(worstAreaError, error); break; }
                        cut += area;
                    }
                    if (partitionFailed) break;
                    if (next.Count > 128) { partitionFailed = true; break; }
                    fragments = next;
                }
                // Earlier original top triangles are also masks: their union
                // is already represented by the road or retained fragments.
                masks.Add(new[] {a,b,c});
                if (masks.Count > 8000) { reason = "total mask budget"; return false; }
                if (partitionFailed) retainedGuardFaces++;
                if (partitionFailed || cut <= CurbAreaTolerance)
                {
                    tris.Add(ia); tris.Add(ib); tris.Add(ic);
                    continue;
                }
                int vertexStart = vertices.Count, normalStart = ns.Count, tangentStart = ts.Count,
                    uvStart = uvs.Count, triangleStart = tris.Count;
                double denominator = CurbCross(pa,pb,pc);
                double emittedArea = 0d;
                foreach (var poly in fragments)
                {
                    int start = vertices.Count;
                    foreach (CurbPoint p in poly)
                    {
                        float wb = (float)(CurbCross(pa,p,pc)/denominator);
                        float wc = (float)(CurbCross(pa,pb,p)/denominator);
                        float wa = 1f-wb-wc;
                        vertices.Add(original[ia] + (original[ib]-original[ia])*wb + (original[ic]-original[ia])*wc);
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
                        double planned = CurbCross(poly[0],poly[k],poly[k+1]);
                        if (Math.Abs(planned) <= 1e-12) continue;
                        Vector3 va = corner.transform.TransformPoint(vertices[start])-origin;
                        Vector3 vb = corner.transform.TransformPoint(vertices[start+k])-origin;
                        Vector3 vc = corner.transform.TransformPoint(vertices[start+k+1])-origin;
                        double actual = CurbCross(new CurbPoint(va),new CurbPoint(vb),new CurbPoint(vc));
                        if (actual*denominator <= 0d) continue; // collapsed or flipped numerical sliver
                        emittedArea += Math.Abs(actual)*.5d;
                        tris.Add(start); tris.Add(start+k); tris.Add(start+k+1);
                    }
                    if (vertices.Count > 60000) { reason = "output vertex budget"; return false; }
                }
                double emissionError = Math.Abs(Math.Abs(denominator)*.5d-cut-emittedArea);
                // Float vertex storage has a finite resolution at this world position.
                // Keep the original mesh rather than commit a visibly lost patch.
                if (double.IsNaN(emissionError) || double.IsInfinity(emissionError) || emissionError > .001d)
                {
                    // Keep this exact original face, but do not discard
                    // independently verified repairs on other faces.
                    retainedGuardFaces++;
                    worstAreaError = Math.Max(worstAreaError, emissionError);
                    vertices.RemoveRange(vertexStart, vertices.Count-vertexStart);
                    ns.RemoveRange(normalStart, ns.Count-normalStart);
                    ts.RemoveRange(tangentStart, ts.Count-tangentStart);
                    uvs.RemoveRange(uvStart, uvs.Count-uvStart);
                    tris.RemoveRange(triangleStart, tris.Count-triangleStart);
                    tris.Add(ia); tris.Add(ib); tris.Add(ic);
                }
                else removed += (float)cut;
            }
            if (retainedGuardFaces > 0)
                reason = "partial/unresolved faces retained " + retainedGuardFaces +
                    ", max area error " + worstAreaError.ToString("G9") + "m2";
            if (backFacesRemoved>0) reason=(reason=="none"?"":reason+"; ")+"covered back faces removed "+backFacesRemoved;
            int normalRepairs=0;
            // Split only upward faces whose normals disagree with their
            // geometry. Keep wall shading and all original physical faces.
            if (allowSlope && ns.Count==vertices.Count)
            {
                for (int i=0;i<tris.Count;i+=3)
                {
                    int a=tris[i],b=tris[i+1],c=tris[i+2];
                    Vector3 normal=Vector3.Cross(vertices[b]-vertices[a],vertices[c]-vertices[a]).normalized;
                    Vector3 worldNormal=corner.transform.worldToLocalMatrix.transpose.MultiplyVector(normal).normalized;
                    if (worldNormal.y<.65f ||
                        (Vector3.Dot(ns[a],normal)>.999f && Vector3.Dot(ns[b],normal)>.999f && Vector3.Dot(ns[c],normal)>.999f)) continue;
                    if (vertices.Count+3>60000) { reason="normal split budget";return false; }
                    for (int j=0;j<3;j++)
                    {
                        int oldIndex=tris[i+j],newIndex=vertices.Count;
                        vertices.Add(vertices[oldIndex]);ns.Add(normal);
                        if (ts.Count==newIndex)
                        {
                            Vector4 oldT=ts[oldIndex];
                            Vector3 tangent=Vector3.ProjectOnPlane(new Vector3(oldT.x,oldT.y,oldT.z),normal).normalized;
                            if (tangent.sqrMagnitude<.5f)
                                tangent=Vector3.Cross(normal,Mathf.Abs(normal.y)>.9f?Vector3.forward:Vector3.up).normalized;
                            ts.Add(new Vector4(tangent.x,tangent.y,tangent.z,oldT.w));
                        }
                        if (uvs.Count==newIndex) uvs.Add(uvs[oldIndex]);
                        tris[i+j]=newIndex;
                    }
                    normalRepairs++;
                }
            }
            if (normalRepairs>0) reason=(reason=="none"?"":reason+"; ")+"top normal repairs "+normalRepairs;
            if (removed <= CurbAreaTolerance && backFacesRemoved==0 && normalRepairs==0) { removed=0f;return true; }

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
        // Build-only side closure for the measured flat pilot. All top and
        // physics triangles stay unchanged. Work in world XZ and edge/height
        // coordinates; subtract already present outward wall coverage.
        private sealed class ClosureFace
        {
            public Vector3[] P;
            public Vector3 N;
            public int Id;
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
        private static bool ClosureClip(Vector3[] p,CurbPoint a,CurbPoint b,out double lo,out double hi)
        {
            lo=0d;hi=1d;
            double cross=CurbCross(new CurbPoint(p[0]),new CurbPoint(p[1]),new CurbPoint(p[2]));
            if(Math.Abs(cross)<1e-12)return false;
            double sign=Math.Sign(cross);
            for(int i=0;i<3;i++)
            {
                var u=new CurbPoint(p[i]);var v=new CurbPoint(p[(i+1)%3]);
                double d0=sign*CurbCross(u,v,a),d1=sign*CurbCross(u,v,b);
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
            public bool Normals,Tangents,Tex;
            public int Added;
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
        private static bool ClosureHeight(ClosureFace f,CurbPoint p,out double y)
        {
            y=CurbPlaneY(f.P,p);
            return !double.IsNaN(y)&&!double.IsInfinity(y)&&y>=.10d&&y<=.35d;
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
                var mask=new Vector3[3];bool coplanar=true;
                for(int i=0;i<3;i++)
                {
                    Vector3 d=wall.P[i]-a;
                    if(Mathf.Abs(Vector3.Dot(d,outward))>.0015f){coplanar=false;break;}
                    mask[i]=new Vector3(Vector3.Dot(d,dir),0f,wall.P[i].y);
                }
                if(!coplanar)continue;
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
                    if(Vector3.Dot(cross,outward)<=.000002f){unresolved++;continue;}
                    if(output.V.Count+3>60000||added+pendingWalls.Count>=30000)return false;
                    int index=output.V.Count;
                    output.V.Add(tr.InverseTransformPoint(w0));output.V.Add(tr.InverseTransformPoint(w1));output.V.Add(tr.InverseTransformPoint(w2));
                    if(output.Normals)for(int j=0;j<3;j++)output.N.Add(normal);
                    if(output.Tangents)for(int j=0;j<3;j++)output.T.Add(new Vector4(tangent.x,tangent.y,tangent.z,1f));
                    if(output.Tex){output.UV.Add(new Vector2((float)p0.X,(float)p0.Z));output.UV.Add(new Vector2((float)p1.X,(float)p1.Z));output.UV.Add(new Vector2((float)p2.X,(float)p2.Z));}
                    output.I.Add(index);output.I.Add(index+1);output.I.Add(index+2);
                    pendingWalls.Add(new ClosureFace{P=new[]{w0,w1,w2},N=outward});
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
            var edges=new Dictionary<(Vector3,Vector3),ClosureEdge>();
            var outputs=new Dictionary<MeshFilter,ClosureOutput>();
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
                    var face=new ClosureFace{P=new[]{a,b,c},N=n.normalized};
                    if(n.y>2f*CurbAreaTolerance&&face.N.y>.65f)
                    {
                        tops.Add(face);
                        if(!curb)continue;
                        if(Mathf.Min(a.y,b.y,c.y)<.10f)return "CURB SIDE CLOSURE: blocked unsupported top";
                        for(int j=0;j<3;j++)
                        {
                            Vector3 p=face.P[j],q=face.P[(j+1)%3];
                            var key=ClosureLex(p,q)?(p,q):(q,p);
                            if(edges.TryGetValue(key,out var edge)){edge.Count++;edge.Opposite|=edge.A.Equals(q)&&edge.B.Equals(p);}
                            else edges.Add(key,new ClosureEdge{A=p,B=q,Filter=filter});
                        }
                    }
                    else if(Mathf.Abs(face.N.y)<.01f)walls.Add(face);
                }
            }
            var nearby=new HashSet<ClosureFace>();var wallNearby=new HashSet<ClosureFace>();
            var spans=new List<ClosureSpan>();var cuts=new List<double>();
            int candidates=0,intervals=0,unresolved=0,added=0;double area=0d;
            var orderedEdges=new List<ClosureEdge>(edges.Values);
            orderedEdges.Sort((x,y)=>ClosureLex(x.A,y.A)?-1:ClosureLex(y.A,x.A)?1:ClosureLex(x.B,y.B)?-1:ClosureLex(y.B,x.B)?1:0);
            foreach(var edge in orderedEdges)
            {
                if(edge.Count==2&&edge.Opposite)continue;
                Vector3 a=edge.A,b=edge.B;
                Vector3 outward=new Vector3(a.z-b.z,0f,b.x-a.x);
                float len=outward.magnitude;if(len<.002f)continue;outward/=len;
                candidates++;tops.Query(a,b,nearby);spans.Clear();cuts.Clear();cuts.Add(0d);cuts.Add(1d);
                foreach(var face in nearby)
                    for(int side=-1;side<=1;side+=2)
                    {
                        double offset=side*.002d;
                        var p=new CurbPoint(a.x+outward.x*offset,a.z+outward.z*offset);
                        var q=new CurbPoint(b.x+outward.x*offset,b.z+outward.z*offset);
                        if(!ClosureClip(face.P,p,q,out double lo,out double hi))continue;
                        spans.Add(new ClosureSpan{Lo=lo,Hi=hi,Face=face,Outside=side>0});cuts.Add(lo);cuts.Add(hi);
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
                    double lo=cuts[k-1],hi=cuts[k];if((hi-lo)*len<.001d)continue;
                    double mid=(lo+hi)*.5d;
                    var p=ClosurePoint(a,b,lo);var q=ClosurePoint(a,b,hi);
                    double highA=a.y+((double)b.y-a.y)*lo,highB=a.y+((double)b.y-a.y)*hi;
                    double lowA=-.2d,lowB=-.2d;bool hidden=false,unknown=false,inside=false;
                    foreach(var span in spans)
                    {
                        if(mid<span.Lo||mid>span.Hi)continue;
                        if(!ClosureHeight(span.Face,p,out double y0)||!ClosureHeight(span.Face,q,out double y1)){unknown=true;break;}
                        if(span.Outside){lowA=Math.Max(lowA,y0);lowB=Math.Max(lowB,y1);}
                        else
                        {
                            inside=true;
                            if(y0>highA+.003d||y1>highB+.003d){hidden=true;break;}
                        }
                    }
                    if(unknown||!inside){unresolved++;continue;}
                    if(hidden||highA-lowA<=.003d&&highB-lowB<=.003d)continue;
                    double ga=highA-lowA,gb=highB-lowB;
                    if(ga<0d||gb<0d)
                    {
                        double t=ga/(ga-gb);
                        if(ga<0d){lo=lo+(hi-lo)*t;lowA=a.y+((double)b.y-a.y)*lo;}
                        else{hi=lo+(hi-lo)*t;lowB=a.y+((double)b.y-a.y)*hi;}
                    }
                    if((hi-lo)*len<.001d)continue;
                    intervals++;
                    if(!EmitClosure(outputs[edge.Filter],walls,wallNearby,a,b,outward,lo,hi,lowA,lowB,ref added,ref area,ref unresolved))
                        return "CURB SIDE CLOSURE: blocked partition/output budget; no walls applied";
                }
            }
            var replacements=new List<(ClosureOutput output,Mesh mesh)>();
            try
            {
                foreach(var output in outputs.Values)
                {
                    if(output.Added==0)continue;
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
                if(output.Added>0)details.Add(output.Filter.transform.parent.name+"="+output.Added);
            return "CURB SIDE CLOSURE: inspected "+outputs.Count+", changed "+replacements.Count+
                ", edge candidates "+candidates+", exposed intervals "+intervals+", unresolved intervals "+unresolved+
                ", added faces "+added+", wall area "+area.ToString("F5")+"m2; render only, original top and colliders unchanged"+
                "\n[ProceduralWorld] CURB SIDE DETAILS: "+string.Join("; ",details);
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
                    try { PrepareCurbVisuals(); Debug.Log("[ProceduralWorld] " + PrepareCrosswalkVisuals()); }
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

        private static void LogDistrictSample(string message) =>
            Debug.LogFormat(LogType.Log, LogOption.NoStacktrace, null, "{0}", message);

        private void Report(string label)
        {
            if (session == null || session.Spawner == null || session.Controller == null || session.Follow == null) return;
            LogDistrictSample("[ProceduralWorld] PLAYABLE COPY " + label + ": elapsed " +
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
            LogDistrictSample("[ProceduralWorld] TRAFFIC " + label + ": active controllers " +
                trafficReportAgents.Count + ", predictive brakes " + NpcCarAgent.DistrictPreviewPredictiveBrakeSteps +
                ", NPC fixed avg/max " + fixedAverage.ToString("F3") + "/" +
                NpcCarAgent.DistrictPreviewFixedMaxMs.ToString("F3") + "ms");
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
            }
            finally
            {
                Application.targetFrameRate = priorRate;
                ownsRate = false;
            }
        }
    }
}

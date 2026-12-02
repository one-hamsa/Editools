// Offline replay of GreyboxCsg subtractions dumped from the editor (Library/boolean-topology-debug/csg-cases).
// Usage: CsgTests [case.json ...]   (no args: every case in csg-cases)
// Each case: {"subject":[poly...],"operator":[poly...]}, poly = {"tag","n":[x,y,z],"w","v":[[x,y,z]...]}.
// Reports the result's open edges (cracks) and operator faces kept outside the subject (leaks).
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using UnityEngine;

static class Program
{
    static int Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "--near") return Near(args[1], args[2]);
        if (args.Length > 0 && args[0] == "--chain") return Chain(args[1]);
        if (args.Length > 0 && args[0] == "--fuzz") return Fuzz(int.Parse(args[1]), int.Parse(args[2]));
        string dir = Path.Combine(AppContext.BaseDirectory, "../../../../csg-cases");
        var files = args.Length > 0 ? args : Directory.GetFiles(dir, "*.json").OrderBy(f => f).ToArray();
        int failures = 0;
        foreach (var f in files)
        {
            var doc = JsonDocument.Parse(File.ReadAllText(f)).RootElement;
            var subj = Load(doc.GetProperty("subject"));
            var op = Load(doc.GetProperty("operator"));
            if (Environment.GetEnvironmentVariable("CSG_NEWELL") == "1") { subj = subj.Select(NewellPlane).Where(q => q != null).ToList(); }
            var offs = subj.Select(q => (q, off: q.verts.Max(v => Mathf.Abs(Vector3.Dot(q.plane.normal, v) - q.plane.w)))).OrderByDescending(x => x.off).ToList();
            Console.WriteLine($"  subject polys off-plane >1e-4: {offs.Count(x => x.off > 1e-4f)}  >1e-3: {offs.Count(x => x.off > 1e-3f)}  max={offs[0].off:G3} (tag {offs[0].q.tag}, nv {offs[0].q.verts.Count}, area {Centroid(offs[0].q.verts).area:F2})");
            var res = CsgSolid.Subtract(new CsgSolid(Clone(subj)), new CsgSolid(Clone(op)));
            var inCracks = OpenEdges(subj);
            var cracks = OpenEdges(res.polygons);
            var leak = Leaks(res.polygons, subj);
            bool ok = cracks.Count == 0 && leak.area < 1e-2f;
            if (!ok) failures++;
            Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {Path.GetFileName(f)}: subj={subj.Count} (open {inCracks.Count}) " +
                              $"result={res.polygons.Count} open={cracks.Count} openLen={cracks.Sum(c => c.len):F2} " +
                              $"leakPolys={leak.count} leakArea={leak.area:F1}");
            foreach (var c in cracks.OrderByDescending(c => c.len).Take(8))
                Console.WriteLine($"    open len={c.len:F3} tag={c.tag} a={c.a:F2} b={c.b:F2}");
        }
        return failures;
    }

    // Replays a chained boolean: base solid minus each operator in turn. Between levels the solid is handed
    // over the way GreyBooleanResult.AddResultPolygons does: "refit" fits each plane from the first
    // non-degenerate vertex triple (TryPlaneFromVerts), "keep" carries the stored plane over unchanged.
    static int Chain(string file)
    {
        var doc = JsonDocument.Parse(File.ReadAllText(file)).RootElement;
        var ops = doc.GetProperty("operators").EnumerateArray().Select(Load).ToList();
        int failures = 0;
        foreach (var mode in new[] { "refit", "keep" })
        {
            var solid = Load(doc.GetProperty("base"));
            for (int level = 0; level < ops.Count; level++)
            {
                var input = Handover(solid, mode == "refit", level);
                var res = CsgSolid.Subtract(new CsgSolid(Clone(input)), new CsgSolid(Clone(ops[level]))).polygons;
                var cracks = OpenEdges(res);
                var leak = Leaks(res, input);
                bool ok = cracks.Count == 0 && leak.area < 1e-2f;
                if (!ok) failures++;
                Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {mode} level {level}: in={input.Count} out={res.Count} open={cracks.Count} " +
                                  $"openLen={cracks.Sum(c => c.len):F2} leakPolys={leak.count} leakArea={leak.area:F1}");
                foreach (var c in cracks.OrderByDescending(c => c.len).Take(4))
                    Console.WriteLine($"    open len={c.len:F3} tag={c.tag} a={c.a:F3} b={c.b:F3}");
                if (Environment.GetEnvironmentVariable("CSG_NEAR") == mode + level && cracks.Count > 0)
                {
                    var worst = cracks.OrderByDescending(c => c.len).First();
                    var mid = (worst.a + worst.b) * 0.5f;
                    foreach (var (name, list) in new[] { ("INPUT", input), ("RESULT", res) })
                    {
                        Console.WriteLine("  " + name + " near " + mid.ToString("F3"));
                        foreach (var p in list.Where(p => p.verts.Any(v => (v - worst.a).magnitude < 0.05f || (v - worst.b).magnitude < 0.05f)))
                        {
                            var (cen, area) = Centroid(p.verts);
                            float off = p.verts.Max(v => Mathf.Abs(Vector3.Dot(p.plane.normal, v) - p.plane.w));
                            Console.WriteLine($"    tag={p.tag} area={area:G3} n={p.plane.normal:F4} off={off:G3} v=" + string.Join(" ", p.verts.Select(v => v.ToString("F3"))));
                        }
                    }
                }
                if (Environment.GetEnvironmentVariable("CSG_TRACE") == mode + level)
                    TraceLeaks(res, input);
                var inCr = OpenEdges(input);
                if (inCr.Count > 0) Console.WriteLine($"    (input already open: {inCr.Count}, len {inCr.Sum(c => c.len):F2})");
                solid = res;
            }
        }
        return failures;
    }

    // For each leaked operator polygon: walk the subject's BSP (as Subtract builds it) to the leaf that
    // classifies its centroid, and print the node planes passed on the way.
    static void TraceLeaks(List<CsgPolygon> result, List<CsgPolygon> subject)
    {
        var bf = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var fPlane = typeof(CsgNode).GetField("_plane", bf); var fFront = typeof(CsgNode).GetField("_front", bf);
        var fBack = typeof(CsgNode).GetField("_back", bf); var fPolys = typeof(CsgNode).GetField("_polygons", bf);
        var root = new CsgNode(Clone(subject));
        var tris = new List<Vector3>();
        foreach (var p in subject) for (int i = 1; i + 1 < p.verts.Count; i++) { tris.Add(p.verts[0]); tris.Add(p.verts[i]); tris.Add(p.verts[i + 1]); }
        foreach (var lp in result.Where(p => p.tag >= 20 && p.tag < 26))
        {
            var (c, a) = Centroid(lp.verts);
            if (a < 1e-3f || Inside(tris, c)) continue;
            Console.WriteLine($"  LEAK tag={lp.tag} area={a:F2} c={c:F3}");
            var node = root; int depth = 0;
            while (node != null)
            {
                var pl = (CsgPlane)fPlane.GetValue(node);
                if (pl == null) break;
                float d = Vector3.Dot(pl.normal, c) - pl.w;
                var polys = (List<CsgPolygon>)fPolys.GetValue(node);
                var next = d >= 0 ? fFront.GetValue(node) : fBack.GetValue(node);
                if (next == null || Mathf.Abs(d) < 2f)
                {
                    var (pc, pa) = Centroid(polys[0].verts);
                    Console.WriteLine($"    depth={depth} d={d:F4} {(d >= 0 ? "F" : "B")}{(next == null ? " LEAF" : "")} n={pl.normal:F4} polys={polys.Count} first tag={polys[0].tag} area={pa:G3} c={pc:F2} off={polys[0].verts.Max(v => Mathf.Abs(Vector3.Dot(pl.normal, v) - pl.w)):G3}");
                    if (next == null) foreach (var q in polys) Console.WriteLine("      v=" + string.Join(" ", q.verts.Select(v => v.ToString("F4"))));
                }
                node = (CsgNode)next; depth++;
            }
        }
    }

    // Random chains: a distorted subject box (or a 2-box union) minus 3 random distorted boxes, often
    // snapped so faces are coplanar with existing ones. Positions are offset ~100 m from the origin like
    // the level geometry. Prints per-case failures and a summary line.
    static int Fuzz(int seed, int cases)
    {
        var rng = new System.Random(seed);
        int bad = 0, crackCases = 0, leakCases = 0, emptyCases = 0; float leakTotal = 0, crackTotal = 0;
        for (int k = 0; k < cases; k++)
        {
            var origin = new Vector3(R(rng, -120, 120), R(rng, -10, 30), R(rng, -120, 120)) * s_originScale;
            var subject = Box(rng, origin, 10, 0.2f, null);
            if (rng.NextDouble() < 0.5)
                subject = CsgSolid.Union(new CsgSolid(subject), new CsgSolid(Box(rng, origin + new Vector3(R(rng, -8, 8), R(rng, -3, 3), R(rng, -8, 8)), 8, 0.2f, null))).polygons;
            var solid = Handover(subject, false, 0);
            bool caseBad = false;
            for (int level = 0; level < 3; level++)
            {
                var input = Handover(solid, false, level);
                var op = Box(rng, origin + new Vector3(R(rng, -8, 8), R(rng, -8, 8), R(rng, -8, 8)), 7, 0.15f, rng.NextDouble() < 0.5 && Environment.GetEnvironmentVariable("CSG_NOSNAP") != "1" ? input : null);
                var res = CsgSolid.Subtract(new CsgSolid(Clone(input)), new CsgSolid(op)).polygons;
                var cracks = OpenEdges(res);
                var leak = Leaks(res, input);
                float cl = cracks.Sum(c => c.len);
                if (cl > 0.05f) { crackCases++; crackTotal += cl; caseBad = true; }
                if (leak.area > 0.01f) { leakCases++; leakTotal += leak.area; caseBad = true; }
                if (caseBad)
                {
                    var inOpen = OpenEdges(input);
                    var opOpen = OpenEdges(op);
                    Console.WriteLine($"  case {k} level {level}: open={cracks.Count} openLen={cl:F2} leakArea={leak.area:F2} | input open={inOpen.Count} op open={opOpen.Count}");
                    if (Environment.GetEnvironmentVariable("CSG_FUZZ_CASE") == k.ToString())
                        foreach (var c in cracks.OrderByDescending(c => c.len).Take(10)) Console.WriteLine($"    open len={c.len:F3} tag={c.tag} a={c.a:F3} b={c.b:F3}");
                    break;
                }
                if (res.Count == 0) { emptyCases++; break; }
                solid = res;
            }
            if (caseBad) bad++;
        }
        Console.WriteLine($"FUZZ seed={seed} cases={cases} bad={bad} crackCases={crackCases} crackLen={crackTotal:F1} leakCases={leakCases} leakArea={leakTotal:F1} emptied={emptyCases}");
        return bad;
    }

    static readonly float s_jitterScale = float.Parse(Environment.GetEnvironmentVariable("CSG_JITTER") ?? "1", System.Globalization.CultureInfo.InvariantCulture);
    static readonly float s_originScale = float.Parse(Environment.GetEnvironmentVariable("CSG_ORIGIN") ?? "1", System.Globalization.CultureInfo.InvariantCulture);
    static float R(System.Random r, float a, float b) => a + (float)r.NextDouble() * (b - a);

    // A box of roughly `size` with corners jittered by `jitter`*size (non-planar faces), randomly rotated.
    // With `snapTo`, one face is moved onto the plane of a random polygon of that solid (coplanar contact).
    static List<CsgPolygon> Box(System.Random rng, Vector3 centre, float size, float jitter, List<CsgPolygon> snapTo)
    {
        // random orthonormal frame (managed math only; Quaternion.Euler is a native call)
        Vector3 ax, ay, az;
        if (rng.NextDouble() < 0.5)
        {
            float yaw = R(rng, 0, 6.2832f);
            ax = new Vector3(MathF.Cos(yaw), 0, MathF.Sin(yaw)); ay = Vector3.up; az = Vector3.Cross(ax, ay);
        }
        else
        {
            ax = new Vector3(R(rng, -1, 1), R(rng, -1, 1), R(rng, -1, 1)).normalized;
            var t = new Vector3(R(rng, -1, 1), R(rng, -1, 1), R(rng, -1, 1));
            ay = (t - ax * Vector3.Dot(t, ax)).normalized; az = Vector3.Cross(ax, ay);
        }
        var half = new Vector3(R(rng, 0.3f, 1) * size, R(rng, 0.3f, 1) * size, R(rng, 0.3f, 1) * size) * 0.5f;
        var c = new Vector3[8];
        for (int i = 0; i < 8; i++)
        {
            var local = new Vector3((i & 1) != 0 ? half.x : -half.x, (i & 2) != 0 ? half.y : -half.y, (i & 4) != 0 ? half.z : -half.z);
            local += new Vector3(R(rng, -1, 1), R(rng, -1, 1), R(rng, -1, 1)) * jitter * size * 0.3f * s_jitterScale;
            c[i] = centre + ax * local.x + ay * local.y + az * local.z;
        }
        if (snapTo != null && snapTo.Count > 0)
        {
            var target = snapTo[rng.Next(snapTo.Count)];
            float maxMove = 0;
            foreach (int i in new[] { 2, 3, 6, 7 }) maxMove = Mathf.Max(maxMove, Mathf.Abs(Vector3.Dot(target.plane.normal, c[i]) - target.plane.w));
            // only small moves: a long move can fold the box through itself (an invalid solid)
            if (Width(target.verts) > 0.5f && maxMove < half.y * 0.8f && Mathf.Abs(Vector3.Dot(target.plane.normal, ay)) > 0.7f)
            {
                // move face +Y (corners 2,3,6,7) onto the target plane
                foreach (int i in new[] { 2, 3, 6, 7 }) c[i] -= target.plane.normal * (Vector3.Dot(target.plane.normal, c[i]) - target.plane.w);
            }
        }
        int[,] faces = { { 1, 3, 7, 5 }, { 0, 4, 6, 2 }, { 2, 6, 7, 3 }, { 0, 1, 5, 4 }, { 4, 5, 7, 6 }, { 0, 2, 3, 1 } };
        float vol = 0;
        for (int f = 0; f < 6; f++)
        {
            Vector3 a = c[faces[f, 0]] - c[0], b = c[faces[f, 1]] - c[0], cc = c[faces[f, 2]] - c[0], d = c[faces[f, 3]] - c[0];
            vol += Vector3.Dot(a, Vector3.Cross(b, cc)) + Vector3.Dot(a, Vector3.Cross(cc, d));
        }
        bool rev = vol < 0;
        var polys = new List<CsgPolygon>();
        for (int f = 0; f < 6; f++)
        {
            Vector3 q0 = c[faces[f, 0]], q1 = c[faces[f, 1]], q2 = c[faces[f, 2]], q3 = c[faces[f, 3]];
            AddTri(polys, q0, rev ? q2 : q1, rev ? q1 : q2, 20 + f);
            AddTri(polys, q0, rev ? q3 : q2, rev ? q2 : q3, 20 + f);
        }
        return polys;
    }

    static void AddTri(List<CsgPolygon> dst, Vector3 a, Vector3 b, Vector3 c, int tag)
    {
        if (CsgPlane.TryFromPoints(a, b, c, out var plane)) dst.Add(new CsgPolygon(new List<Vector3> { a, b, c }, tag, plane));
    }

    static List<CsgPolygon> Handover(List<CsgPolygon> src, bool refit, int level)
    {
        var dst = new List<CsgPolygon>();
        foreach (var p in src)
        {
            int tag = p.tag >= 20 && p.tag < 26 ? 200 + level : p.tag; // freeze the previous cut, like AddResultPolygons
            var verts = new List<Vector3>(p.verts);
            if (!refit) { dst.Add(new CsgPolygon(verts, tag, p.plane.Clone())); continue; }
            for (int i = 1; i < verts.Count - 1; i++)
                if (CsgPlane.TryFromPoints(verts[0], verts[i], verts[i + 1], out var plane))
                {
                    dst.Add(new CsgPolygon(verts, tag, plane));
                    break;
                }
        }
        return dst;
    }

    // Lists subject / operator / result polygons with a vertex within r of point (x,y,z).
    static int Near(string file, string spec)
    {
        var a = spec.Split(',').Select(float.Parse).ToArray();
        var c = new Vector3(a[0], a[1], a[2]); float r = a[3];
        var doc = JsonDocument.Parse(File.ReadAllText(file)).RootElement;
        var subj = Load(doc.GetProperty("subject"));
        var op = Load(doc.GetProperty("operator"));
        var res = CsgSolid.Subtract(new CsgSolid(Clone(subj)), new CsgSolid(Clone(op))).polygons;
        void Dump(string name, List<CsgPolygon> list)
        {
            Console.WriteLine(name);
            foreach (var p in list.Where(p => p.verts.Any(v => (v - c).magnitude < r)))
            {
                var (cen, area) = Centroid(p.verts);
                float off = p.verts.Max(v => Mathf.Abs(Vector3.Dot(p.plane.normal, v) - p.plane.w));
                Console.WriteLine($"  tag={p.tag} area={area:F3} n={p.plane.normal:F4} w={p.plane.w:F4} off={off:G3} v=" +
                                  string.Join(" ", p.verts.Select(v => v.ToString("F3"))));
            }
        }
        Dump("SUBJECT", subj); Dump("OPERATOR", op); Dump("RESULT", res);
        return 0;
    }

    static List<CsgPolygon> Load(JsonElement arr)
    {
        var list = new List<CsgPolygon>();
        foreach (var p in arr.EnumerateArray())
        {
            var n = p.GetProperty("n");
            var verts = p.GetProperty("v").EnumerateArray().Select(V).ToList();
            list.Add(new CsgPolygon(verts, p.GetProperty("tag").GetInt32(),
                new CsgPlane(V(n), p.GetProperty("w").GetSingle())));
        }
        return list;
    }

    // Plane from the polygon's Newell normal through its vertex centroid; null when degenerate.
    static CsgPolygon NewellPlane(CsgPolygon p)
    {
        Vector3 n = Vector3.zero, c = Vector3.zero;
        var v = p.verts;
        for (int i = 0; i < v.Count; i++)
        {
            Vector3 a = v[i], b = v[(i + 1) % v.Count];
            n.x += (a.y - b.y) * (a.z + b.z); n.y += (a.z - b.z) * (a.x + b.x); n.z += (a.x - b.x) * (a.y + b.y);
            c += a;
        }
        float len = n.magnitude;
        if (len < 1e-9f) return null;
        n /= len; c /= v.Count;
        return new CsgPolygon(v, p.tag, new CsgPlane(n, Vector3.Dot(n, c)));
    }

    static Vector3 V(JsonElement e) => new Vector3(e[0].GetSingle(), e[1].GetSingle(), e[2].GetSingle());

    static List<CsgPolygon> Clone(List<CsgPolygon> src) =>
        src.Select(p => new CsgPolygon(new List<Vector3>(p.verts), p.tag, p.plane.Clone())).ToList();

    // An edge is closed when sample points along it lie on some other polygon's edge (T-junction tolerant).
    internal static List<(float len, int tag, Vector3 a, Vector3 b)> OpenEdges(List<CsgPolygon> polys, float tol = 2e-3f)
    {
        var edges = new List<(Vector3 a, Vector3 b, int poly, int tag)>();
        for (int pi = 0; pi < polys.Count; pi++)
        {
            var v = polys[pi].verts;
            if (Width(v) < 1e-4f) continue; // zero-width polygons carry no surface
            for (int i = 0; i < v.Count; i++)
            {
                var a = v[i]; var b = v[(i + 1) % v.Count];
                if ((b - a).magnitude > 1e-4f) edges.Add((a, b, pi, polys[pi].tag));
            }
        }
        var open = new List<(float, int, Vector3, Vector3)>();
        foreach (var e in edges)
        {
            var dir = e.b - e.a;
            bool closed = true;
            for (int k = 1; k <= 3 && closed; k++)
            {
                var p = e.a + dir * (k / 4f);
                bool found = false;
                foreach (var f in edges)
                {
                    if (f.poly == e.poly) continue;
                    var fd = f.b - f.a;
                    float t = Vector3.Dot(p - f.a, fd) / fd.sqrMagnitude;
                    if (t < -1e-4f || t > 1.0001f) continue;
                    if ((f.a + fd * t - p).magnitude < tol) { found = true; break; }
                }
                if (!found) closed = false;
            }
            if (!closed) open.Add((dir.magnitude, e.tag, e.a, e.b));
        }
        return open;
    }

    // Operator faces (tags 20..25) of the result whose centroid lies outside the subject.
    static (int count, float area) Leaks(List<CsgPolygon> result, List<CsgPolygon> subject)
    {
        var tris = new List<Vector3>();
        foreach (var p in subject)
            for (int i = 1; i + 1 < p.verts.Count; i++) { tris.Add(p.verts[0]); tris.Add(p.verts[i]); tris.Add(p.verts[i + 1]); }
        int count = 0; float area = 0;
        foreach (var p in result)
        {
            if (p.tag < 20 || p.tag > 25) continue;
            var (c, a) = Centroid(p.verts);
            if (a < 1e-3f) continue;
            if (!Inside(tris, c)) { count++; area += a; }
        }
        return (count, area);
    }

    static float Width(List<Vector3> v)
    {
        float longest = 0; for (int i = 0; i < v.Count; i++) longest = Mathf.Max(longest, (v[(i + 1) % v.Count] - v[i]).magnitude);
        return longest > 0 ? 2f * Centroid(v).area / longest : 0f;
    }

    static (Vector3 c, float area) Centroid(List<Vector3> v)
    {
        Vector3 c = Vector3.zero; float area = 0;
        for (int i = 1; i + 1 < v.Count; i++)
        {
            float a = Vector3.Cross(v[i] - v[0], v[i + 1] - v[0]).magnitude * 0.5f;
            area += a; c += (v[0] + v[i] + v[i + 1]) / 3f * a;
        }
        return (area > 0 ? c / area : v[0], area);
    }

    static readonly Vector3[] s_dirs =
    {
        new Vector3(0.5377f, 0.1832f, 0.8227f).normalized,
        new Vector3(-0.7312f, 0.6124f, 0.3005f).normalized,
        new Vector3(0.2214f, -0.9124f, 0.3441f).normalized,
    };

    // Ray-parity point-in-solid, majority of three directions.
    static bool Inside(List<Vector3> T, Vector3 p)
    {
        int votes = 0;
        foreach (var d in s_dirs)
        {
            int cnt = 0;
            for (int t = 0; t < T.Count; t += 3)
            {
                var e1 = T[t + 1] - T[t]; var e2 = T[t + 2] - T[t];
                var h = Vector3.Cross(d, e2); float a = Vector3.Dot(e1, h);
                if (Mathf.Abs(a) < 1e-9f) continue;
                float f = 1f / a; var s = p - T[t]; float u = f * Vector3.Dot(s, h);
                if (u < 0 || u > 1) continue;
                var q = Vector3.Cross(s, e1); float w = f * Vector3.Dot(d, q);
                if (w < 0 || u + w > 1) continue;
                if (f * Vector3.Dot(e2, q) > 0) cnt++;
            }
            if ((cnt & 1) == 1) votes++;
        }
        return votes >= 2;
    }
}

// Offline replay of GreyBooleanResult face dumps (Library/GreyBooleanFailures/*.json): runs the same
// GreyFaceOutline.TryBuild + TryTriangulate the editor ran, reports the outcome, and on a union failure
// bisects the fragments with Clipper directly to find the offending ones.
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using Editools.Geometry;
using UnityEngine;

static class Program
{
    sealed class FaceDump
    {
        public string file, result, error;
        public int tag;
        public double unit, targetA, targetB;
        public List<Vector2[]> fragments = new();
    }

    static int Main(string[] args)
    {
        var dumps = new List<FaceDump>();
        var inputs = new List<string>(args);
        if (inputs.Count == 0)
            inputs.Add(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../..", "GreyBooleanFailures")));
        foreach (var input in inputs)
        {
            if (Directory.Exists(input))
                foreach (var file in Directory.GetFiles(input, "*.json")) dumps.Add(Load(file));
            else if (File.Exists(input)) dumps.Add(Load(input));
            else Console.WriteLine($"not found: {input}");
        }

        int failures = 0;
        failures += Replay(SyntheticCase()) ? 0 : 1;
        if (dumps.Count == 0) Console.WriteLine("no dumps found");
        foreach (var dump in dumps) failures += Replay(dump) ? 0 : 1;
        Console.WriteLine(failures == 0 ? "all cases passed" : $"{failures} case(s) failed");
        return failures == 0 ? 0 : 1;
    }

    static FaceDump Load(string file)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(file));
        var root = doc.RootElement;
        var dump = new FaceDump
        {
            file = file,
            result = root.GetProperty("result").GetString(),
            error = root.GetProperty("error").GetString(),
            tag = root.GetProperty("tag").GetInt32(),
            unit = root.GetProperty("unit").GetDouble(),
            targetA = root.GetProperty("targetA").GetDouble(),
            targetB = root.GetProperty("targetB").GetDouble(),
        };
        foreach (var fragment in root.GetProperty("fragments").EnumerateArray())
        {
            var points = new List<Vector2>();
            foreach (var p in fragment.EnumerateArray())
                points.Add(new Vector2((float)p[0].GetDouble(), (float)p[1].GetDouble()));
            dump.fragments.Add(points.ToArray());
        }
        return dump;
    }

    // Two rectangles sharing an edge, one with a notch: must union into one outline and triangulate.
    static FaceDump SyntheticCase()
    {
        var dump = new FaceDump { file = "(synthetic)", result = "synthetic", tag = 0, unit = 1e-4, targetA = 2000, targetB = 2000, error = "" };
        dump.fragments.Add(new[] { new Vector2(0, 0), new Vector2(1, 0), new Vector2(1, 1), new Vector2(0, 1) });
        dump.fragments.Add(new[] { new Vector2(1, 0), new Vector2(2, 0), new Vector2(2, 0.4f), new Vector2(1.6f, 0.4f), new Vector2(1.6f, 1), new Vector2(1, 1) });
        return dump;
    }

    static bool Replay(FaceDump dump)
    {
        Console.WriteLine($"=== {Path.GetFileName(dump.file)}  result '{dump.result}' tag {dump.tag}  {dump.fragments.Count} fragments  unit {dump.unit:R}  target {dump.targetA:0.##}x{dump.targetB:0.##}");
        if (!string.IsNullOrEmpty(dump.error)) Console.WriteLine($"    editor said: {dump.error}");

        if (!GreyFaceOutline.TryBuild(dump.fragments, dump.unit, out var outline, out var error))
        {
            Console.WriteLine($"    FAIL TryBuild: {error}");
            DiagnoseUnion(dump);
            return false;
        }
        if (!outline.TryTriangulate(dump.targetA, dump.targetB, out var vertices, out var triangles, out error))
        {
            Console.WriteLine($"    FAIL TryTriangulate: {error}");
            return false;
        }
        int thin = 0;
        for (int i = 0; i + 2 < triangles.Count; i += 3)
            if (MinAngleDeg(vertices[triangles[i]], vertices[triangles[i + 1]], vertices[triangles[i + 2]]) < 5.0) thin++;
        Console.WriteLine($"    PASS  {vertices.Count} verts, {triangles.Count / 3} tris, thin(<5deg) {thin}");
        return true;
    }

    // Reproduces the outline's snapping and union step with Clipper alone to locate the failure:
    // per-fragment stats, then bisection over the fragment list.
    static void DiagnoseUnion(FaceDump dump)
    {
        var paths = new List<List<IntPoint>>();
        for (int i = 0; i < dump.fragments.Count; i++)
        {
            var path = new List<IntPoint>();
            foreach (var p in dump.fragments[i])
                path.Add(new IntPoint((long)Math.Round(p.x / dump.unit), (long)Math.Round(p.y / dump.unit)));
            double area = Clipper.Area(path);
            if (area < 0) { path.Reverse(); area = -area; }
            int duplicates = 0;
            for (int k = 0; k < path.Count; k++) if (path[k] == path[(k + 1) % path.Count]) duplicates++;
            Console.WriteLine($"    fragment {i,3}: {path.Count} pts, area {area:0}, duplicate consecutive pts {duplicates}{(area == 0 ? "  (zero area, skipped by outline)" : "")}");
            if (area > 0) paths.Add(path);
        }
        Console.WriteLine($"    union of all {paths.Count} non-degenerate fragments: {(Union(paths, false) ? "ok" : "FAILS")}; StrictlySimple: {(Union(paths, true) ? "ok" : "FAILS")}");
        {
            double inputArea = 0; foreach (var p in paths) inputArea += Math.Abs(Clipper.Area(p));
            var tree = new PolyTree();
            var clipper = new Clipper(); clipper.AddPaths(paths, PolyTypes.ptSubject, true);
            clipper.Execute(ClipTypes.ctUnion, tree, PolyFillTypes.pftNonZero);
            double unionArea = 0; foreach (var c in Clipper.PolyTreeToPaths(tree)) unionArea += Clipper.Area(c);
            Console.WriteLine($"    raw (unwelded) input area {inputArea:0}, union area {unionArea:0}, {tree.ChildCount} outer contour(s) -> overlap {inputArea - unionArea:0}");
            if (inputArea - unionArea > 1000)
            {
                var overlapping = new HashSet<int>();
                for (int i = 0; i < paths.Count; i++)
                    for (int j = i + 1; j < paths.Count; j++)
                    {
                        var c = new Clipper();
                        c.AddPath(paths[i], PolyTypes.ptSubject, true);
                        c.AddPath(paths[j], PolyTypes.ptClip, true);
                        var hit = new List<List<IntPoint>>();
                        c.Execute(ClipTypes.ctIntersection, hit, PolyFillTypes.pftNonZero);
                        double a = 0; foreach (var h in hit) a += Math.Abs(Clipper.Area(h));
                        if (a > 1000) { Console.WriteLine($"    fragments {i} x {j} overlap by {a:0} ({100 * a / Math.Min(Math.Abs(Clipper.Area(paths[i])), Math.Abs(Clipper.Area(paths[j]))):0.#}% of the smaller)"); overlapping.Add(i); overlapping.Add(j); }
                    }
                foreach (int i in overlapping)
                    Console.WriteLine($"      {i}: {string.Join(" ", paths[i].ConvertAll(p => $"({p.X},{p.Y})"))}");
            }
        }
        WeldSeams(paths, 8);
        Console.WriteLine($"    after WeldSeams (copy of the outline's, tolerance 8): union {(Union(paths, false) ? "ok" : "FAILS")}");
        foreach (var path in paths)
            Console.WriteLine($"      welded path ({path.Count} pts, area {Clipper.Area(path):0}): {string.Join(" ", path.ConvertAll(p => $"({p.X},{p.Y})"))}");

        // Smallest prefix that fails, then the smallest suffix of that prefix that still fails.
        int end = paths.Count;
        for (int n = 1; n <= paths.Count; n++)
            if (!Union(paths.GetRange(0, n), false)) { end = n; break; }
        if (end == paths.Count && Union(paths, false)) return;
        int start = 0;
        for (int s = end - 1; s >= 0; s--)
            if (Union(paths.GetRange(s, end - s), false)) { start = s + 1; break; }
        Console.WriteLine($"    minimal failing range: fragments [{start}..{end - 1}]");
        for (int i = start; i < end; i++)
            Console.WriteLine($"      {i}: {string.Join(" ", paths[i].ConvertAll(p => $"({p.X},{p.Y})"))}");
    }

    static bool Union(List<List<IntPoint>> paths, bool strictlySimple)
    {
        try
        {
            var clipper = new Clipper { StrictlySimple = strictlySimple };
            clipper.AddPaths(paths, PolyTypes.ptSubject, true);
            return clipper.Execute(ClipTypes.ctUnion, new PolyTree(), PolyFillTypes.pftNonZero);
        }
        catch (Exception exception)
        {
            Console.WriteLine($"    Clipper threw: {exception.Message}");
            return false;
        }
    }

    // Verbatim copy of GreyFaceOutline.WeldSeams (private there) so the welded input to Clipper can be shown.
    static void WeldSeams(List<List<IntPoint>> paths, long tolerance)
    {
        long toleranceSquared = tolerance * tolerance;
        var points = new List<IntPoint>();
        foreach (var path in paths) points.AddRange(path);
        for (int i = 1; i < points.Count; i++)
            for (int j = 0; j < i; j++)
                if (DistanceSquared(points[i], points[j]) <= toleranceSquared) { points[i] = points[j]; break; }
        int next = 0;
        foreach (var path in paths)
            for (int k = 0; k < path.Count; k++) path[k] = points[next++];

        var inserts = new List<(double t, IntPoint p)>();
        for (int pathIndex = 0; pathIndex < paths.Count; pathIndex++)
        {
            var path = paths[pathIndex];
            var welded = new List<IntPoint>(path.Count + 4);
            for (int k = 0; k < path.Count; k++)
            {
                IntPoint a = path[k], b = path[(k + 1) % path.Count];
                welded.Add(a);
                inserts.Clear();
                foreach (var p in points)
                {
                    if (p.Equals(a) || p.Equals(b)) continue;
                    double t = ProjectOnSegment(p, a, b, out double distanceSquared);
                    if (t > 0d && t < 1d && distanceSquared <= toleranceSquared) inserts.Add((t, p));
                }
                inserts.Sort((x, y) => x.t.CompareTo(y.t));
                foreach (var insert in inserts)
                    if (!welded[welded.Count - 1].Equals(insert.p)) welded.Add(insert.p);
            }
            paths[pathIndex] = welded;
        }
    }

    static double ProjectOnSegment(IntPoint p, IntPoint a, IntPoint b, out double distanceSquared)
    {
        double abx = b.X - a.X, aby = b.Y - a.Y, apx = p.X - a.X, apy = p.Y - a.Y;
        double lengthSquared = abx * abx + aby * aby;
        if (lengthSquared == 0d) { distanceSquared = apx * apx + apy * apy; return 0d; }
        double t = (apx * abx + apy * aby) / lengthSquared;
        double cross = apx * aby - apy * abx;
        distanceSquared = cross * cross / lengthSquared;
        return t;
    }

    static double DistanceSquared(IntPoint a, IntPoint b)
    {
        double x = (double)b.X - a.X, y = (double)b.Y - a.Y;
        return x * x + y * y;
    }

    static double MinAngleDeg(IntPoint a, IntPoint b, IntPoint c)
    {
        double A = Angle(b, a, c), B = Angle(a, b, c);
        return Math.Min(Math.Min(A, B), 180.0 - A - B);
    }

    static double Angle(IntPoint p, IntPoint q, IntPoint r)
    {
        double ux = q.X - p.X, uy = q.Y - p.Y, vx = r.X - p.X, vy = r.Y - p.Y;
        double dot = ux * vx + uy * vy, cross = ux * vy - uy * vx;
        return Math.Atan2(Math.Abs(cross), dot) * 180.0 / Math.PI;
    }
}

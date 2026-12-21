// Offline check of CsgCellSubtraction against chained CsgSolid.Subtract: a box minus bent pipes given in cells.
// Usage: CellTest <pipes> <ringSteps> <sides> [seed] [--noold] [--open]
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using UnityEngine;

static class Program
{
    const int WallTag = 101, CellFaceTag = 9000;

    sealed class Pipe
    {
        public List<CsgPolygon> surface = new();          // walls and end faces: the pipe as one solid
        public List<List<CsgPolygon>> closed = new();      // per cell, every polygon
        public List<List<CsgPolygon>> cellSurface = new(); // per cell, its surface polygons
    }

    // Random chains of distorted boxes, often with coplanar faces: chained Subtract against one cell subtraction.
    static int Fuzz(int seed, int cases)
    {
        var rng = new System.Random(seed);
        int differ = 0, openNew = 0, openOld = 0;
        for (int k = 0; k < cases; k++)
        {
            var origin = new Vector3(R(rng, -120, 120), R(rng, -10, 30), R(rng, -120, 120));
            var subject = FuzzBox(rng, origin, 10, 0.2f, null, 0);
            var ops = new List<List<CsgPolygon>>();
            var baked = new CsgSolid(Clone(subject));
            for (int level = 0; level < 3; level++)
            {
                var op = FuzzBox(rng, origin + new Vector3(R(rng, -8, 8), R(rng, -8, 8), R(rng, -8, 8)), 7, 0.15f,
                    rng.NextDouble() < 0.5 ? baked.polygons : null, 20);
                ops.Add(op);
                baked = CsgSolid.Subtract(baked, new CsgSolid(Clone(op)));
                // freeze, as the bake does between levels
                baked = new CsgSolid(baked.polygons.Select(p => new CsgPolygon(p.verts,
                    p.tag >= 20 && p.tag < 26 ? 200 + level : p.tag, p.plane, p.subdivisionMultiplier)).ToList());
            }
            var operators = ops.Select(op => new List<CsgCell> { new CsgCell(op, op) }).ToList();
            var subjectFaces = new List<CsgPolygon>(); var operatorFaces = new List<List<CsgPolygon>>();
            CsgCellSubtraction.Subtract(Clone(subject), operators, subjectFaces, operatorFaces);
            var result = new List<CsgPolygon>(subjectFaces);
            foreach (var faces in operatorFaces) result.AddRange(faces);
            foreach (var piece in result)
                if (piece.subdivisionMultiplier != FaceMultiplier(piece.tag))
                    throw new InvalidOperationException($"Case {k} lost the subdivision multiplier on face {piece.tag}.");
            double vo = Volume(baked.polygons), vn = Volume(result), ao = Area(baked.polygons), an = Area(result);
            int on = OpenEdges(result).Count, oo = OpenEdges(baked.polygons).Count;
            if (on > 0) openNew++;
            if (oo > 0) openOld++;
            bool same = Math.Abs(vo - vn) < 0.02 + 1e-3 * Math.Abs(vo) && Math.Abs(ao - an) < 0.05 + 1e-3 * ao;
            if (!same)
            {
                differ++;
                Console.WriteLine($"  case {k}: volume old {vo:F3} new {vn:F3}  area old {ao:F3} new {an:F3}  open old {oo} new {on}");
            }
        }
        Console.WriteLine($"FUZZ seed={seed} cases={cases}: differ={differ} casesWithOpenEdges old={openOld} new={openNew}");
        return differ;
    }

    static float FaceMultiplier(int tag) => tag * 0.25f;

    static List<CsgPolygon> FuzzBox(System.Random rng, Vector3 centre, float size, float jitter, List<CsgPolygon> snapTo, int tagBase)
    {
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
            local += new Vector3(R(rng, -1, 1), R(rng, -1, 1), R(rng, -1, 1)) * jitter * size * 0.3f;
            c[i] = centre + ax * local.x + ay * local.y + az * local.z;
        }
        if (snapTo != null && snapTo.Count > 0)
        {
            var target = snapTo[rng.Next(snapTo.Count)];
            float maxMove = 0;
            foreach (int i in new[] { 2, 3, 6, 7 }) maxMove = Mathf.Max(maxMove, Mathf.Abs(Vector3.Dot(target.plane.normal, c[i]) - target.plane.w));
            if (Width(target.verts) > 0.5f && maxMove < half.y * 0.8f && Mathf.Abs(Vector3.Dot(target.plane.normal, ay)) > 0.7f)
                foreach (int i in new[] { 2, 3, 6, 7 }) c[i] -= target.plane.normal * (Vector3.Dot(target.plane.normal, c[i]) - target.plane.w);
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
            float multiplier = FaceMultiplier(tagBase + f);
            Tri(polys, q0, rev ? q2 : q1, rev ? q1 : q2, tagBase + f, multiplier);
            Tri(polys, q0, rev ? q3 : q2, rev ? q2 : q3, tagBase + f, multiplier);
        }
        return polys;
    }

    static int Main(string[] args)
    {
        if (args[0] == "--fuzz") return Fuzz(int.Parse(args[1]), int.Parse(args[2]));
        int pipes = int.Parse(args[0]), steps = int.Parse(args[1]), sides = int.Parse(args[2]);
        int seed = args.Length > 3 && !args[3].StartsWith("--") ? int.Parse(args[3]) : 1;
        bool runOld = !args.Contains("--noold"), checkOpen = args.Contains("--open");
        var rng = new System.Random(seed);

        var centre = new Vector3(100f, 5f, -80f);
        var half = new Vector3(20f, 10f, 20f);
        var box = Box(centre, half);

        var all = new List<Pipe>();
        for (int i = 0; i < pipes; i++) all.Add(MakePipe(rng, centre, half, steps, sides, i));
        int wallPolys = all.Sum(p => p.surface.Count);
        Console.WriteLine($"pipes={pipes} steps={steps} sides={sides} seed={seed}: operator polygons={wallPolys}, cells={all.Sum(p => p.closed.Count)}");

        List<CsgPolygon> oldResult = null;
        if (runOld)
        {
            var sw = Stopwatch.StartNew();
            var baked = new CsgSolid(Clone(box));
            foreach (var pipe in all) baked = CsgSolid.Subtract(baked, new CsgSolid(Clone(pipe.surface)));
            sw.Stop();
            oldResult = baked.polygons;
            Console.WriteLine($"OLD  {sw.ElapsedMilliseconds,8} ms  polygons={oldResult.Count,8}  volume={Volume(oldResult):F3}  area={Area(oldResult):F3}");
        }

        {
            var sw = Stopwatch.StartNew();
            var operators = new List<List<CsgCell>>();
            foreach (var pipe in all)
            {
                var cells = new List<CsgCell>(pipe.closed.Count);
                for (int c = 0; c < pipe.closed.Count; c++) cells.Add(new CsgCell(pipe.closed[c], pipe.cellSurface[c]));
                operators.Add(cells);
            }
            var subjectFaces = new List<CsgPolygon>();
            var operatorFaces = new List<List<CsgPolygon>>();
            CsgCellSubtraction.Subtract(Clone(box), operators, subjectFaces, operatorFaces);
            sw.Stop();
            var result = new List<CsgPolygon>(subjectFaces);
            foreach (var faces in operatorFaces) result.AddRange(faces);
            double volume = Volume(result), area = Area(result);
            Console.WriteLine($"NEW  {sw.ElapsedMilliseconds,8} ms  polygons={result.Count,8}  volume={volume:F3}  area={area:F3}  (subject pieces {subjectFaces.Count})");
            if (oldResult != null)
            {
                double dv = Math.Abs(volume - Volume(oldResult)), da = Math.Abs(area - Area(oldResult));
                bool same = dv < 1e-2 * Math.Max(1.0, Math.Abs(volume)) * 1e-2 && da < 1e-4 * area;
                Console.WriteLine($"{(same ? "MATCH" : "DIFF ")} dVolume={dv:G4} dArea={da:G4}");
            }
            if (checkOpen)
            {
                var open = OpenEdges(result);
                Console.WriteLine($"open edges (new): {open.Count} len={open.Sum(o => o.len):F3}");
                foreach (var o in open.OrderByDescending(o => o.len).Take(6)) Console.WriteLine($"    len={o.len:F4} tag={o.tag} a={o.a:F3} b={o.b:F3}");
                if (oldResult != null)
                {
                    var openOld = OpenEdges(oldResult);
                    Console.WriteLine($"open edges (old): {openOld.Count} len={openOld.Sum(o => o.len):F3}");
                }
            }
        }
        return 0;
    }

    static List<CsgPolygon> Clone(List<CsgPolygon> src) =>
        src.Select(p => p.Clone()).ToList();

    static float R(System.Random r, float a, float b) => a + (float)r.NextDouble() * (b - a);

    static List<CsgPolygon> Box(Vector3 c, Vector3 h)
    {
        var corners = new Vector3[8];
        for (int i = 0; i < 8; i++)
            corners[i] = c + new Vector3((i & 1) != 0 ? h.x : -h.x, (i & 2) != 0 ? h.y : -h.y, (i & 4) != 0 ? h.z : -h.z);
        int[,] faces = { { 1, 3, 7, 5 }, { 0, 4, 6, 2 }, { 2, 6, 7, 3 }, { 0, 1, 5, 4 }, { 4, 5, 7, 6 }, { 0, 2, 3, 1 } };
        var polys = new List<CsgPolygon>();
        for (int f = 0; f < 6; f++)
        {
            Vector3 q0 = corners[faces[f, 0]], q1 = corners[faces[f, 1]], q2 = corners[faces[f, 2]], q3 = corners[faces[f, 3]];
            Tri(polys, q0, q1, q2, f);
            Tri(polys, q0, q2, q3, f);
        }
        return polys;
    }

    static bool Tri(List<CsgPolygon> dst, Vector3 a, Vector3 b, Vector3 c, int tag, float subdivisionMultiplier = 1f)
    {
        if (!CsgPlane.TryFromPoints(a, b, c, out var plane)) return false;
        dst.Add(new CsgPolygon(new List<Vector3>(3) { a, b, c }, tag, plane, subdivisionMultiplier));
        return true;
    }

    // A triangle wound to face `facing`.
    static CsgPolygon Facing(Vector3 a, Vector3 b, Vector3 c, Vector3 facing, int tag)
    {
        if (Vector3.Dot(Vector3.Cross(b - a, c - a), facing) < 0f) (b, c) = (c, b);
        return CsgPlane.TryFromPoints(a, b, c, out var plane) ? new CsgPolygon(new List<Vector3>(3) { a, b, c }, tag, plane) : null;
    }

    // A wavy path that starts outside the box, winds through it and (mostly) leaves it again.
    static Pipe MakePipe(System.Random rng, Vector3 centre, Vector3 half, int steps, int sides, int index)
    {
        float radius = R(rng, 0.5f, 0.9f);
        int axis = rng.Next(3);
        bool endsInside = rng.NextDouble() < 0.3;
        // Gentle bends unless CELLTEST_TIGHT=1: the bend radius stays above the pipe's radius, so no cell folds.
        bool tight = Environment.GetEnvironmentVariable("CELLTEST_TIGHT") == "1";
        float fMin = tight ? 1.5f : 0.5f, fMax = tight ? 4f : 1.4f, amplitude = tight ? 0.45f : 0.3f;
        float f1 = R(rng, fMin, fMax), f2 = R(rng, fMin, fMax), p1 = R(rng, 0, 6.28f), p2 = R(rng, 0, 6.28f);
        Vector3 offset = new Vector3(R(rng, -0.4f, 0.4f), R(rng, -0.4f, 0.4f), R(rng, -0.4f, 0.4f));
        var points = new Vector3[steps + 1];
        for (int i = 0; i <= steps; i++)
        {
            float t = i / (float)steps;
            float along = Mathf.Lerp(-1.25f, endsInside ? 0.55f : 1.25f, t);
            float u = amplitude * MathF.Sin(f1 * t * 6.2832f + p1) + offset.x, v = amplitude * MathF.Cos(f2 * t * 6.2832f + p2) + offset.y;
            Vector3 local = axis == 0 ? new Vector3(along, u, v) : axis == 1 ? new Vector3(u, along, v) : new Vector3(u, v, along);
            points[i] = centre + Vector3.Scale(local, half);
        }

        // Ring frames by parallel transport (managed math only).
        var right = new Vector3[steps + 1]; var up = new Vector3[steps + 1]; var forward = new Vector3[steps + 1];
        for (int i = 0; i <= steps; i++)
            forward[i] = (points[Math.Min(i + 1, steps)] - points[Math.Max(i - 1, 0)]).normalized;
        Vector3 seed = Mathf.Abs(forward[0].y) < 0.9f ? Vector3.up : Vector3.right;
        right[0] = Vector3.Cross(seed, forward[0]).normalized;
        up[0] = Vector3.Cross(forward[0], right[0]).normalized;
        for (int i = 1; i <= steps; i++)
        {
            Vector3 r = right[i - 1] - forward[i] * Vector3.Dot(right[i - 1], forward[i]);
            right[i] = r.normalized;
            up[i] = Vector3.Cross(forward[i], right[i]).normalized;
        }
        Vector3 Rim(int ring, int side)
        {
            float a = (side % sides) * 6.2831853f / sides;
            return points[ring] + (right[ring] * MathF.Cos(a) + up[ring] * MathF.Sin(a)) * radius;
        }
        Vector3 Radial(int ring, int side)
        {
            float a = (side + 0.5f) * 6.2831853f / sides;
            return right[ring] * MathF.Cos(a) + up[ring] * MathF.Sin(a);
        }

        var pipe = new Pipe();
        for (int step = 0; step < steps; step++)
            for (int side = 0; side < sides; side++)
            {
                var closed = new List<CsgPolygon>(8); var surface = new List<CsgPolygon>(3);
                void Add(CsgPolygon polygon, bool isSurface)
                {
                    if (polygon == null) return;
                    closed.Add(polygon);
                    if (isSurface) { surface.Add(polygon); pipe.surface.Add(polygon); }
                }
                Vector3 a0 = Rim(step, side), a1 = Rim(step, side + 1), b0 = Rim(step + 1, side), b1 = Rim(step + 1, side + 1);
                Vector3 outward = Radial(step, side) + Radial(step + 1, side);
                Add(Facing(a0, b0, b1, outward, WallTag), true);
                Add(Facing(a0, b1, a1, outward, WallTag), true);
                // ring faces: the pipe's own end face at its two ends, a face between cells elsewhere
                Add(Facing(points[step], a0, a1, -forward[step], step == 0 ? WallTag : CellFaceTag), step == 0);
                Add(Facing(points[step + 1], b0, b1, forward[step + 1], step + 1 == steps ? WallTag : CellFaceTag), step + 1 == steps);
                // side faces toward the neighbouring sides
                for (int end = 0; end < 2; end++)
                {
                    Vector3 ra = end == 0 ? a0 : a1, rb = end == 0 ? b0 : b1;
                    float angle = ((side + end) % sides) * 6.2831853f / sides;
                    Vector3 sweep = up[step] * MathF.Cos(angle) - right[step] * MathF.Sin(angle);
                    Vector3 facing = end == 0 ? -sweep : sweep;
                    Add(Facing(points[step], points[step + 1], rb, facing, CellFaceTag), false);
                    Add(Facing(points[step], rb, ra, facing, CellFaceTag), false);
                }
                pipe.closed.Add(closed);
                pipe.cellSurface.Add(surface);
            }
        return pipe;
    }

    static double Volume(List<CsgPolygon> polys)
    {
        double volume = 0;
        foreach (var p in polys)
            for (int i = 1; i + 1 < p.verts.Count; i++)
            {
                Vector3 a = p.verts[0], b = p.verts[i], c = p.verts[i + 1];
                volume += ((double)a.x * ((double)b.y * c.z - (double)b.z * c.y)
                         - (double)a.y * ((double)b.x * c.z - (double)b.z * c.x)
                         + (double)a.z * ((double)b.x * c.y - (double)b.y * c.x)) / 6.0;
            }
        return volume;
    }

    static double Area(List<CsgPolygon> polys)
    {
        double area = 0;
        foreach (var p in polys)
            for (int i = 1; i + 1 < p.verts.Count; i++)
                area += Vector3.Cross(p.verts[i] - p.verts[0], p.verts[i + 1] - p.verts[0]).magnitude * 0.5;
        return area;
    }

    static float Width(List<Vector3> v)
    {
        float longest = 0, area = 0;
        for (int i = 0; i < v.Count; i++) longest = Mathf.Max(longest, (v[(i + 1) % v.Count] - v[i]).magnitude);
        for (int i = 1; i + 1 < v.Count; i++) area += Vector3.Cross(v[i] - v[0], v[i + 1] - v[0]).magnitude * 0.5f;
        return longest > 0 ? 2f * area / longest : 0f;
    }

    // An edge is closed when sample points along it lie on some other polygon's edge (T-junction tolerant).
    static List<(float len, int tag, Vector3 a, Vector3 b)> OpenEdges(List<CsgPolygon> polys, float tol = 2e-3f)
    {
        var edges = new List<(Vector3 a, Vector3 b, int poly, int tag)>();
        for (int pi = 0; pi < polys.Count; pi++)
        {
            var v = polys[pi].verts;
            if (Width(v) < 1e-4f) continue;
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
}

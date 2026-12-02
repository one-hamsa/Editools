#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using Editools.Geometry;
using UnityEngine;
using UnityEngine.Pool;

/// <summary>
/// The closed outline of one flat surface of a boolean result, rebuilt from its CSG fragments in a
/// 2D face frame, and its grid-clipped triangulation. Coordinates are integer multiples of
/// <see cref="Unit"/> (a local-space length chosen above the float noise of the fragments), so
/// fragment seams, T-junctions and duplicate split vertices snap together before the union.
/// </summary>
internal sealed class GreyFaceOutline
{
    // Contours narrower than this (in outline units) are CSG seam noise, not surface: hairline slits between
    // fragments whose split vertices disagree by float error, and slivers of the same origin.
    const double k_MinWidth = 16d;

    readonly PolyTree _faces;
    readonly double _tolerance;
    readonly double _area;

    public double Unit { get; }
    public IntRect Bounds { get; }

    GreyFaceOutline(double unit, PolyTree faces, IntRect bounds, double tolerance, double area)
    {
        Unit = unit;
        _faces = faces;
        Bounds = bounds;
        _tolerance = tolerance;
        _area = area;
    }

    public Vector2 ToVector(IntPoint p) => new Vector2((float)(p.X * Unit), (float)(p.Y * Unit));

    /// <summary>Unions the 2D fragments of one surface into its outline. False (with the reason) when the fragments do not form one.</summary>
    public static bool TryBuild(List<Vector2[]> fragments, double unit, out GreyFaceOutline outline, out string error)
    {
        outline = null;
        error = null;
        var paths = new List<List<IntPoint>>(fragments.Count);
        double inputArea = 0d, perimeter = 0d;
        foreach (var fragment in fragments)
        {
            var path = new List<IntPoint>(fragment.Length);
            foreach (var p in fragment)
                path.Add(new IntPoint((long)Math.Round(p.x / unit), (long)Math.Round(p.y / unit)));
            double pathArea = Clipper.Area(path);
            if (pathArea < 0d) { path.Reverse(); pathArea = -pathArea; }
            if (pathArea == 0d) continue; // thinner than the snap unit: CSG split noise, not surface
            inputArea += pathArea;
            for (int i = 0; i < path.Count; i++)
            {
                var a = path[i]; var b = path[(i + 1) % path.Count];
                perimeter += Math.Abs(b.X - a.X) + Math.Abs(b.Y - a.Y);
            }
            paths.Add(path);
        }
        if (paths.Count == 0)
        {
            // Every fragment collapsed: the surface has no area to mesh.
            outline = new GreyFaceOutline(unit, new PolyTree(), new IntRect(0, 0, 0, 0), 0d, 0d);
            return true;
        }
        WeldSeams(paths, (long)(k_MinWidth / 2d));
        // Welding folds a hairline fragment onto itself (zero area, edges doubled back), which Clipper
        // cannot union; those are CSG noise like the slivers removed after the union, so drop them here.
        for (int i = paths.Count - 1; i >= 0; i--)
        {
            var cleaned = Clipper.CleanPolygon(paths[i]);
            if (cleaned.Count < 3 || Clipper.Area(cleaned) == 0d) paths.RemoveAt(i);
            else paths[i] = cleaned;
        }
        if (paths.Count == 0)
        {
            outline = new GreyFaceOutline(unit, new PolyTree(), new IntRect(0, 0, 0, 0), 0d, 0d);
            return true;
        }
        try
        {
            // Not StrictlySimple: this Clipper's strict post-pass splits a merged face along spurious seams.
            var union = new Clipper();
            union.AddPaths(paths, PolyTypes.ptSubject, true);
            var faces = new PolyTree();
            if (!union.Execute(ClipTypes.ctUnion, faces, PolyFillTypes.pftNonZero))
            { error = "Face outline union failed."; return false; }
            CleanContours(faces);
            RemoveSlivers(faces);
            double faceArea = TreeArea(faces);
            double tolerance = Math.Max(perimeter * k_MinWidth, Math.Abs(inputArea) * 1e-6d);
            if (Math.Abs(faceArea - inputArea) > tolerance)
            { error = "Face outline area does not match its source polygons."; return false; }
            var bounds = Clipper.GetBounds(AllContours(faces));
            outline = new GreyFaceOutline(unit, faces, bounds, tolerance, faceArea);
            return true;
        }
        catch (Exception exception)
        {
            // Clipper exceptions are contained at this authoring-time boundary.
            Debug.LogException(exception);
            error = "Face outline clipping failed.";
            return false;
        }
    }

    /// <summary>
    /// Clips the outline by a grid fitted to it and triangulates every piece. Grid lines pass through the
    /// outline's corners, the gaps between them are filled at the target cell size (outline units per axis;
    /// 0 = no interior lines) and grid points near a cut edge are pulled onto it, so no cell leaves a sliver
    /// along the outline. Output vertices are deduplicated. <paramref name="fixedColumns"/> are X
    /// coordinates (outline units) that always get a grid line, whatever the targets, and whose grid points
    /// never leave it: where the surface bends, so no triangle spans a bend.
    /// </summary>
    public bool TryTriangulate(double targetA, double targetB,
        out List<IntPoint> vertices, out List<int> triangles, out string error, List<long> fixedColumns = null)
    {
        vertices = new List<IntPoint>(64);
        triangles = new List<int>(128);
        error = null;
        try
        {
            var contours = AllContours(_faces);
            var columns = FittedLines(contours, true, Bounds.left, Bounds.right, targetA, fixedColumns);
            var rows = FittedLines(contours, false, Bounds.top, Bounds.bottom, targetB);
            double snap = k_SnapFraction * Math.Min(targetA, targetB);
            var grid = FitGrid(columns, rows, contours, snap, fixedColumns);
            using var vertexLease = DictionaryPool<IntPoint, int>.Get(out var vertexIds);
            var crossed = new bool[Math.Max(0, (columns.Count - 1) * (rows.Count - 1))];
            if (!MeshFaces(_faces, grid, columns, rows, (long)Math.Ceiling(Math.Max(snap, 0d)) + 1, crossed, vertexIds, vertices, triangles))
            { error = "Face outline could not be completely triangulated."; return false; }
            double area = 0d;
            for (int i = 0; i < triangles.Count; i += 3)
            {
                double twice = Cross(vertices[triangles[i]], vertices[triangles[i + 1]], vertices[triangles[i + 2]]);
                if (twice <= 0d) { error = "Face triangulation contains a reversed or degenerate triangle."; return false; }
                area += twice * 0.5d;
            }
            if (Math.Abs(area - _area) > _tolerance)
            { error = "Face triangulation does not cover its complete outline."; return false; }
            return true;
        }
        catch (Exception exception)
        {
            Debug.LogException(exception);
            error = "Face outline clipping failed.";
            return false;
        }
    }

    // Grid lines closer than this fraction of the target cell size merge into one (the earlier one wins, the
    // bounds always win), and grid points move at most this far onto a nearby outline corner or edge.
    // Half the merge distance, so two neighbouring grid points cannot cross while snapping.
    const double k_MergeFraction = 0.5d;
    const double k_SnapFraction = 0.25d;

    /// <summary>
    /// Sorted grid lines along one axis: the bounds, the <paramref name="fixedLines"/> inside them, every
    /// outline corner coordinate (merged when closer than half a cell to a line before it, a bound or a
    /// fixed line) and evenly spaced fill lines in the gaps at <paramref name="target"/> cell size.
    /// </summary>
    static List<long> FittedLines(List<List<IntPoint>> contours, bool alongX, long min, long max, double target,
        List<long> fixedLines = null)
    {
        // The bounds and the fixed lines always stay; corners and fill lines are fitted between each two of them.
        var stops = new List<long>(4) { min };
        if (fixedLines != null && max > min)
        {
            using var sortedLease = ListPool<long>.Get(out var sorted);
            sorted.AddRange(fixedLines);
            sorted.Sort();
            foreach (long line in sorted)
                if (line > stops[stops.Count - 1] && line < max) stops.Add(line);
        }
        stops.Add(max);
        if (!(target > 0d && max > min)) return stops;

        using var cornerLease = ListPool<long>.Get(out var corners);
        foreach (var contour in contours)
            foreach (var p in contour) corners.Add(alongX ? p.X : p.Y);
        corners.Sort();
        double merge = target * k_MergeFraction;
        var filled = new List<long>(stops.Count * 4) { min };
        using var lineLease = ListPool<long>.Get(out var lines);
        int next = 0;
        for (int stop = 0; stop + 1 < stops.Count; stop++)
        {
            long start = stops[stop], end = stops[stop + 1];
            lines.Clear();
            lines.Add(start);
            for (; next < corners.Count && corners[next] < end; next++)
            {
                long corner = corners[next];
                if (corner - lines[lines.Count - 1] < merge || end - corner < merge) continue;
                lines.Add(corner);
            }
            lines.Add(end);
            // Fill every gap evenly at the target size (one cell when the gap is below 1.5 cells).
            for (int i = 0; i + 1 < lines.Count; i++)
            {
                long from = lines[i], to = lines[i + 1];
                int segments = Math.Max(1, (int)Math.Round((to - from) / target));
                for (int s = 1; s < segments; s++)
                    filled.Add(from + (long)Math.Round((to - from) * (s / (double)segments)));
                filled.Add(to);
            }
        }
        return filled;
    }

    /// <summary>
    /// Grid points (row-major, <c>rows x columns</c>) at the line crossings, each pulled onto the nearest
    /// outline corner, else the nearest outline edge, within <paramref name="snap"/>. Points on the bounds
    /// only slide along their bound, so the cells still tile the whole outline; points on a fixed column
    /// only slide along it. Any cell the snapping would fold or flatten gets its corners back on the lines.
    /// </summary>
    static IntPoint[] FitGrid(List<long> columns, List<long> rows, List<List<IntPoint>> contours, double snap,
        List<long> fixedColumns = null)
    {
        int width = columns.Count, height = rows.Count;
        var grid = new IntPoint[width * height];
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
                grid[y * width + x] = new IntPoint(columns[x], rows[y]);
        if (snap <= 0d || width < 2 || height < 2) return grid;

        double snapSquared = snap * snap;
        var snapped = new bool[grid.Length];
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                bool onColumnBound = x == 0 || x == width - 1, onRowBound = y == 0 || y == height - 1;
                // A fixed column holds its points like a bound does.
                onColumnBound |= fixedColumns != null && fixedColumns.Contains(columns[x]);
                if (onColumnBound && onRowBound) continue;
                var p = grid[y * width + x];
                IntPoint best = p;
                double bestSquared = snapSquared;
                bool found = false;
                foreach (var contour in contours)
                    foreach (var corner in contour)
                    {
                        if (onColumnBound && corner.X != p.X || onRowBound && corner.Y != p.Y) continue;
                        double d = DistanceSquared(p, corner);
                        if (d > bestSquared) continue;
                        bestSquared = d; best = corner; found = true;
                    }
                if (!found && !onColumnBound && !onRowBound)
                    foreach (var contour in contours)
                        for (int i = 0; i < contour.Count; i++)
                        {
                            IntPoint a = contour[i], b = contour[(i + 1) % contour.Count];
                            double t = ProjectOnSegment(p, a, b, out double d);
                            if (t <= 0d || t >= 1d || d > bestSquared) continue;
                            bestSquared = d;
                            best = new IntPoint((long)Math.Round(a.X + (b.X - a.X) * t), (long)Math.Round(a.Y + (b.Y - a.Y) * t));
                            found = true;
                        }
                if (!found) continue;
                grid[y * width + x] = best;
                snapped[y * width + x] = true;
            }

        // Snapping a point onto the outline must not fold or flatten any of the cells around it.
        bool reverted = true;
        while (reverted)
        {
            reverted = false;
            for (int y = 0; y + 1 < height; y++)
                for (int x = 0; x + 1 < width; x++)
                {
                    int i00 = y * width + x, i10 = i00 + 1, i11 = i00 + width + 1, i01 = i00 + width;
                    if (ConvexCell(grid[i00], grid[i10], grid[i11], grid[i01])) continue;
                    foreach (int i in new[] { i00, i10, i11, i01 })
                    {
                        if (!snapped[i]) continue;
                        grid[i] = new IntPoint(columns[i % width], rows[i / width]);
                        snapped[i] = false;
                        reverted = true;
                    }
                }
        }
        return grid;
    }

    static bool ConvexCell(IntPoint a, IntPoint b, IntPoint c, IntPoint d) =>
        Cross(a, b, c) > 0d && Cross(b, c, d) > 0d && Cross(c, d, a) > 0d && Cross(d, a, b) > 0d;

    static void CleanContours(PolyNode node)
    {
        if (node.Contour.Count > 0)
        {
            var clean = Clipper.CleanPolygon(node.Contour, 4d);
            node.Contour.Clear();
            node.Contour.AddRange(clean);
        }
        // A sliver hole collapses to nothing after cleaning; its node would otherwise break the hole split.
        node.Childs.RemoveAll(child => child.Contour.Count < 3 && child.ChildCount == 0);
        foreach (var child in node.Childs) CleanContours(child);
    }

    // Fragments meeting along a CSG seam carry split vertices that disagree by float error, and a plane that
    // cut only one side leaves a T-junction. Welds vertices within the tolerance onto each other and inserts
    // every vertex into the other fragments' edges it lies on, so seam edges coincide exactly and the union
    // merges across them instead of leaving touching polygons.
    static void WeldSeams(List<List<IntPoint>> paths, long tolerance)
    {
        long toleranceSquared = tolerance * tolerance;
        using var pointLease = ListPool<IntPoint>.Get(out var points);
        foreach (var path in paths) points.AddRange(path);
        if (points.Count == 0) return;

        // The points that stay after welding are kept in square buckets, about one point per bucket and
        // never smaller than the tolerance, so a point or an edge only looks at the points near it.
        long minX = points[0].X, maxX = minX, minY = points[0].Y, maxY = minY;
        foreach (var p in points)
        {
            minX = Math.Min(minX, p.X); maxX = Math.Max(maxX, p.X);
            minY = Math.Min(minY, p.Y); maxY = Math.Max(maxY, p.Y);
        }
        long bucketSize = Math.Max(Math.Max(tolerance, 1L),
            (long)Math.Ceiling(Math.Max(maxX - minX, maxY - minY) / Math.Sqrt(points.Count)));
        // Per bucket, the last point kept in it; per point, the one kept in its bucket before it (-1: none).
        using var bucketLease = DictionaryPool<(long, long), int>.Get(out var lastInBucket);
        using var chainLease = ListPool<int>.Get(out var previousInBucket);

        // Each point moves onto the earliest point within the tolerance of it.
        for (int i = 0; i < points.Count; i++)
        {
            IntPoint p = points[i];
            long bucketX = FloorDivide(p.X, bucketSize), bucketY = FloorDivide(p.Y, bucketSize);
            int target = -1;
            for (long y = bucketY - 1; y <= bucketY + 1; y++)
                for (long x = bucketX - 1; x <= bucketX + 1; x++)
                {
                    if (!lastInBucket.TryGetValue((x, y), out int j)) continue;
                    for (; j >= 0; j = previousInBucket[j])
                        if ((target < 0 || j < target) && DistanceSquared(p, points[j]) <= toleranceSquared) target = j;
                }
            if (target >= 0)
            {
                points[i] = points[target];
                previousInBucket.Add(-1);
                continue;
            }
            previousInBucket.Add(lastInBucket.TryGetValue((bucketX, bucketY), out int last) ? last : -1);
            lastInBucket[(bucketX, bucketY)] = i;
        }
        int next = 0;
        foreach (var path in paths)
            for (int k = 0; k < path.Count; k++) path[k] = points[next++];

        using var insertLease = ListPool<(double t, IntPoint p)>.Get(out var inserts);
        for (int pathIndex = 0; pathIndex < paths.Count; pathIndex++)
        {
            var path = paths[pathIndex];
            var welded = new List<IntPoint>(path.Count + 4);
            for (int k = 0; k < path.Count; k++)
            {
                IntPoint a = path[k], b = path[(k + 1) % path.Count];
                welded.Add(a);
                inserts.Clear();
                long lowX = Math.Min(a.X, b.X), highX = Math.Max(a.X, b.X);
                long firstColumn = FloorDivide(lowX - tolerance, bucketSize), lastColumn = FloorDivide(highX + tolerance, bucketSize);
                for (long x = firstColumn; x <= lastColumn; x++)
                {
                    // The Y range of the stretch of the edge that a point of this column of buckets can lie on.
                    long lowY = Math.Min(a.Y, b.Y), highY = Math.Max(a.Y, b.Y);
                    if (a.X != b.X)
                    {
                        double fromX = Math.Max(lowX, x * bucketSize - tolerance), toX = Math.Min(highX, (x + 1) * bucketSize + tolerance);
                        double slope = ((double)b.Y - a.Y) / ((double)b.X - a.X);
                        double fromY = a.Y + (fromX - a.X) * slope, toY = a.Y + (toX - a.X) * slope;
                        lowY = (long)Math.Floor(Math.Min(fromY, toY)) - 1;
                        highY = (long)Math.Ceiling(Math.Max(fromY, toY)) + 1;
                    }
                    long firstRow = FloorDivide(lowY - tolerance, bucketSize), lastRow = FloorDivide(highY + tolerance, bucketSize);
                    for (long y = firstRow; y <= lastRow; y++)
                    {
                        if (!lastInBucket.TryGetValue((x, y), out int j)) continue;
                        for (; j >= 0; j = previousInBucket[j])
                        {
                            IntPoint p = points[j];
                            if (p.Equals(a) || p.Equals(b)) continue;
                            double t = ProjectOnSegment(p, a, b, out double distanceSquared);
                            if (t > 0d && t < 1d && distanceSquared <= toleranceSquared) inserts.Add((t, p));
                        }
                    }
                }
                inserts.Sort((x, y) => x.t.CompareTo(y.t));
                foreach (var insert in inserts)
                    if (!welded[welded.Count - 1].Equals(insert.p)) welded.Add(insert.p);
            }
            paths[pathIndex] = welded;
        }
    }

    /// <summary>Quotient rounded toward negative infinity; <paramref name="divisor"/> is positive.</summary>
    static long FloorDivide(long value, long divisor)
    {
        long quotient = value / divisor;
        return value % divisor < 0 ? quotient - 1 : quotient;
    }

    /// <summary>Parameter of <paramref name="p"/>'s projection on segment ab (0 at a, 1 at b) and its squared distance from the segment.</summary>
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

    // Drops hairline holes (filling them) and sliver faces whose mean width is below k_MinWidth.
    // A hairline hole that has faces nested in it (pieces the union left touching the main face
    // along a seam) only loses its contour: removing the node would remove those faces with it.
    static void RemoveSlivers(PolyNode node)
    {
        for (int i = node.Childs.Count - 1; i >= 0; i--)
        {
            var child = node.Childs[i];
            if (MeanWidth(child.Contour) >= k_MinWidth) continue;
            if (child.IsHole && child.ChildCount > 0) child.Contour.Clear();
            else node.Childs.RemoveAt(i);
        }
        foreach (var child in node.Childs) RemoveSlivers(child);
    }

    static double MeanWidth(List<IntPoint> contour)
    {
        double perimeter = 0d;
        for (int i = 0; i < contour.Count; i++)
        {
            var a = contour[i]; var b = contour[(i + 1) % contour.Count];
            double dx = b.X - a.X, dy = b.Y - a.Y;
            perimeter += Math.Sqrt(dx * dx + dy * dy);
        }
        return perimeter > 0d ? 2d * Math.Abs(Clipper.Area(contour)) / perimeter : 0d;
    }

    static double TreeArea(PolyNode node)
    {
        double area = node.Contour.Count == 0 ? 0d : Math.Abs(Clipper.Area(node.Contour)) * (node.IsHole ? -1d : 1d);
        foreach (var child in node.Childs) area += TreeArea(child);
        return area;
    }

    static List<List<IntPoint>> AllContours(PolyNode node)
    {
        var contours = new List<List<IntPoint>>(8);
        var pending = new Stack<PolyNode>();
        pending.Push(node);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            if (current.Contour.Count > 0) contours.Add(current.Contour);
            foreach (var child in current.Childs) pending.Push(child);
        }
        return contours;
    }

    /// <summary>
    /// Clips every face under <paramref name="parent"/> by the grid cells and triangulates the pieces.
    /// <paramref name="columns"/> and <paramref name="rows"/> are the grid's lines and <paramref name="reach"/>
    /// is the most a grid point lies off its lines' crossing. <paramref name="crossed"/> is working space,
    /// one entry per cell.
    /// </summary>
    static bool MeshFaces(PolyNode parent, IntPoint[] grid, List<long> columns, List<long> rows, long reach, bool[] crossed,
        Dictionary<IntPoint, int> ids, List<IntPoint> vertices, List<int> triangles)
    {
        int width = columns.Count, height = rows.Count;
        var cell = new List<IntPoint>(4) { default, default, default, default };
        foreach (var face in parent.Childs)
        {
            if (!face.IsHole)
            {
                var paths = RegionPaths(face);
                var bounds = Clipper.GetBounds(paths);
                MarkCrossedCells(paths, grid, columns, rows, reach, crossed);
                for (int y = 0; y + 1 < height; y++)
                    for (int x = 0; x + 1 < width; x++)
                    {
                        int i00 = y * width + x;
                        cell[0] = grid[i00]; cell[1] = grid[i00 + 1]; cell[2] = grid[i00 + width + 1]; cell[3] = grid[i00 + width];
                        if (Math.Max(Math.Max(cell[0].X, cell[1].X), Math.Max(cell[2].X, cell[3].X)) < bounds.left
                            || Math.Min(Math.Min(cell[0].X, cell[1].X), Math.Min(cell[2].X, cell[3].X)) > bounds.right
                            || Math.Max(Math.Max(cell[0].Y, cell[1].Y), Math.Max(cell[2].Y, cell[3].Y)) < bounds.top
                            || Math.Min(Math.Min(cell[0].Y, cell[1].Y), Math.Min(cell[2].Y, cell[3].Y)) > bounds.bottom) continue;
                        // A cell no edge of the face runs through lies whole inside the face or whole outside
                        // it, which its centre tells: no clipping is needed. A centre on the outline does not tell.
                        if (!crossed[y * (width - 1) + x] && ConvexCell(cell[0], cell[1], cell[2], cell[3]))
                        {
                            int side = SideOfRegion(paths, new IntPoint(
                                (cell[0].X + cell[1].X + cell[2].X + cell[3].X) / 4, (cell[0].Y + cell[1].Y + cell[2].Y + cell[3].Y) / 4));
                            if (side == 0) continue;
                            if (side > 0)
                            {
                                if (!TriangulateContour(cell, ids, vertices, triangles)) return false;
                                continue;
                            }
                        }
                        if (!Intersect(paths, cell, out var piece)
                            || !TriangulateRegions(piece, ids, vertices, triangles, 0)) return false;
                    }
            }
            if (!MeshFaces(face, grid, columns, rows, reach, crossed, ids, vertices, triangles)) return false;
        }
        return true;
    }

    /// <summary>
    /// Sets <paramref name="crossed"/> (row-major, one entry per cell) for every grid cell an edge of
    /// <paramref name="paths"/> runs through. An edge that only follows a side of a cell or touches a corner
    /// does not run through it.
    /// </summary>
    static void MarkCrossedCells(List<List<IntPoint>> paths, IntPoint[] grid, List<long> columns, List<long> rows, long reach,
        bool[] crossed)
    {
        int width = columns.Count, height = rows.Count;
        Array.Clear(crossed, 0, crossed.Length);
        foreach (var path in paths)
            for (int i = 0; i < path.Count; i++)
            {
                IntPoint a = path[i], b = path[(i + 1) % path.Count];
                // The cells whose corners, each within reach of its lines' crossing, can lie around the edge.
                int firstX = Math.Max(0, FirstLineAtLeast(columns, Math.Min(a.X, b.X) - reach) - 1);
                int lastX = Math.Min(width - 2, FirstLineAtLeast(columns, Math.Max(a.X, b.X) + reach + 1) - 1);
                int firstY = Math.Max(0, FirstLineAtLeast(rows, Math.Min(a.Y, b.Y) - reach) - 1);
                int lastY = Math.Min(height - 2, FirstLineAtLeast(rows, Math.Max(a.Y, b.Y) + reach + 1) - 1);
                for (int y = firstY; y <= lastY; y++)
                    for (int x = firstX; x <= lastX; x++)
                    {
                        int cell = y * (width - 1) + x;
                        if (crossed[cell]) continue;
                        int i00 = y * width + x;
                        crossed[cell] = EdgeEntersCell(a, b, grid[i00], grid[i00 + 1], grid[i00 + width + 1], grid[i00 + width]);
                    }
            }
    }

    /// <summary>Index of the first of the sorted <paramref name="lines"/> at or above <paramref name="value"/>; their count when none is.</summary>
    static int FirstLineAtLeast(List<long> lines, long value)
    {
        int low = 0, high = lines.Count;
        while (low < high)
        {
            int middle = (low + high) / 2;
            if (lines[middle] < value) low = middle + 1;
            else high = middle;
        }
        return low;
    }

    /// <summary>
    /// False when segment ab stays out of the inside of the convex cell q0..q3 (wound as
    /// <see cref="ConvexCell"/> takes it): both its ends lie on or beyond one side of the cell, or the
    /// whole cell lies on or to one side of its line.
    /// </summary>
    static bool EdgeEntersCell(IntPoint a, IntPoint b, IntPoint q0, IntPoint q1, IntPoint q2, IntPoint q3)
    {
        if (Cross(q0, q1, a) <= 0d && Cross(q0, q1, b) <= 0d) return false;
        if (Cross(q1, q2, a) <= 0d && Cross(q1, q2, b) <= 0d) return false;
        if (Cross(q2, q3, a) <= 0d && Cross(q2, q3, b) <= 0d) return false;
        if (Cross(q3, q0, a) <= 0d && Cross(q3, q0, b) <= 0d) return false;
        double s0 = Cross(a, b, q0), s1 = Cross(a, b, q1), s2 = Cross(a, b, q2), s3 = Cross(a, b, q3);
        if (s0 >= 0d && s1 >= 0d && s2 >= 0d && s3 >= 0d) return false;
        if (s0 <= 0d && s1 <= 0d && s2 <= 0d && s3 <= 0d) return false;
        return true;
    }

    /// <summary>
    /// Where a point lies in a face given as its contour followed by its holes (see <see cref="RegionPaths"/>):
    /// 1 inside the face, 0 outside it or in a hole, -1 on the contour or on a hole's.
    /// </summary>
    static int SideOfRegion(List<List<IntPoint>> paths, IntPoint point)
    {
        int inContour = Clipper.PointInPolygon(point, paths[0]);
        if (inContour <= 0) return inContour;
        for (int i = 1; i < paths.Count; i++)
        {
            int inHole = Clipper.PointInPolygon(point, paths[i]);
            if (inHole != 0) return inHole > 0 ? 0 : -1;
        }
        return 1;
    }

    static List<List<IntPoint>> RegionPaths(PolyNode face)
    {
        var paths = new List<List<IntPoint>>(face.ChildCount + 1) { face.Contour };
        foreach (var hole in face.Childs) paths.Add(hole.Contour);
        return paths;
    }

    static bool Intersect(List<List<IntPoint>> paths, long x0, long y0, long x1, long y1, out PolyTree result) =>
        Intersect(paths, new List<IntPoint>(4) { new IntPoint(x0, y0), new IntPoint(x1, y0),
            new IntPoint(x1, y1), new IntPoint(x0, y1) }, out result);

    static bool Intersect(List<List<IntPoint>> paths, List<IntPoint> clip, out PolyTree result)
    {
        var clipper = new Clipper { StrictlySimple = true };
        clipper.AddPaths(paths, PolyTypes.ptSubject, true);
        clipper.AddPath(clip, PolyTypes.ptClip, true);
        result = new PolyTree();
        return clipper.Execute(ClipTypes.ctIntersection, result, PolyFillTypes.pftNonZero);
    }

    static bool TriangulateRegions(PolyNode parent, Dictionary<IntPoint, int> ids,
        List<IntPoint> vertices, List<int> triangles, int depth)
    {
        // Splitting through a hole makes simple contours without introducing a fictitious filled bridge.
        if (depth > 128) return false;
        foreach (var face in parent.Childs)
        {
            if (face.IsHole) continue;
            if (face.ChildCount == 0)
            {
                if (!TriangulateContour(face.Contour, ids, vertices, triangles)) return false;
                continue;
            }
            var paths = RegionPaths(face);
            var bounds = Clipper.GetBounds(paths);
            var holeBounds = Clipper.GetBounds(new List<List<IntPoint>>(1) { face.Childs[0].Contour });
            long split = holeBounds.left + (holeBounds.right - holeBounds.left) / 2;
            if (split <= bounds.left || split >= bounds.right) return false;
            if (!Intersect(paths, bounds.left, bounds.top, split, bounds.bottom, out var left)
                || !Intersect(paths, split, bounds.top, bounds.right, bounds.bottom, out var right)
                || !TriangulateRegions(left, ids, vertices, triangles, depth + 1)
                || !TriangulateRegions(right, ids, vertices, triangles, depth + 1)) return false;
            foreach (var hole in face.Childs)
                if (!TriangulateRegions(hole, ids, vertices, triangles, depth + 1)) return false;
        }
        return true;
    }

    static bool TriangulateContour(List<IntPoint> contour, Dictionary<IntPoint, int> ids,
        List<IntPoint> vertices, List<int> triangles)
    {
        using var lease = ListPool<IntPoint>.Get(out var polygon);
        polygon.AddRange(Clipper.CleanPolygon(contour, 4d));
        if (Clipper.Area(polygon) < 0d) polygon.Reverse();
        for (int i = polygon.Count - 1; i >= 0 && polygon.Count >= 3; i--)
        {
            if (Cross(polygon[(i + polygon.Count - 1) % polygon.Count], polygon[i], polygon[(i + 1) % polygon.Count]) != 0d) continue;
            polygon.RemoveAt(i);
        }
        while (polygon.Count > 3)
        {
            int ear = -1;
            double best = -1d;
            for (int i = 0; i < polygon.Count; i++)
            {
                var a = polygon[(i + polygon.Count - 1) % polygon.Count];
                var b = polygon[i];
                var c = polygon[(i + 1) % polygon.Count];
                double cross = Cross(a, b, c);
                if (cross <= 0d) continue;
                bool blocked = false;
                for (int j = 0; j < polygon.Count; j++)
                {
                    var p = polygon[j];
                    if (p == a || p == b || p == c) continue;
                    if (Cross(a, b, p) >= 0d && Cross(b, c, p) >= 0d && Cross(c, a, p) >= 0d)
                    { blocked = true; break; }
                }
                if (blocked) continue;
                double quality = cross / (DistanceSquared(a, b) + DistanceSquared(b, c) + DistanceSquared(c, a));
                if (quality <= best) continue;
                ear = i;
                best = quality;
            }
            if (ear < 0) return false;
            AddTriangle(polygon[(ear + polygon.Count - 1) % polygon.Count], polygon[ear], polygon[(ear + 1) % polygon.Count], ids, vertices, triangles);
            polygon.RemoveAt(ear);
        }
        var final = Clipper.CleanPolygon(polygon, 4d);
        if (final.Count == 3 && Cross(final[0], final[1], final[2]) > 0d)
            AddTriangle(final[0], final[1], final[2], ids, vertices, triangles);
        return true;
    }

    static void AddTriangle(IntPoint a, IntPoint b, IntPoint c, Dictionary<IntPoint, int> ids,
        List<IntPoint> vertices, List<int> triangles)
    {
        triangles.Add(Vertex(a, ids, vertices));
        triangles.Add(Vertex(b, ids, vertices));
        triangles.Add(Vertex(c, ids, vertices));
    }

    static int Vertex(IntPoint p, Dictionary<IntPoint, int> ids, List<IntPoint> vertices)
    {
        if (ids.TryGetValue(p, out int index)) return index;
        index = vertices.Count;
        ids.Add(p, index);
        vertices.Add(p);
        return index;
    }

    static double Cross(IntPoint a, IntPoint b, IntPoint c) =>
        ((double)b.X - a.X) * (c.Y - a.Y) - ((double)b.Y - a.Y) * (c.X - a.X);

    static double DistanceSquared(IntPoint a, IntPoint b)
    {
        double x = (double)b.X - a.X, y = (double)b.Y - a.Y;
        return x * x + y * y;
    }
}
#endif

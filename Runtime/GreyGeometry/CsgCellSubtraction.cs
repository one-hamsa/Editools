using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// One closed solid of an Operator that is subtracted cell by cell (see <see cref="CsgCellSubtraction"/>):
/// one cell of an Operator given in cells, or the whole of an Operator that is one solid.
/// </summary>
sealed class CsgCell
{
    // A cell with more corners than this skips the plane test of CrossesPlane, which would cost more than the clip it saves.
    const int k_MaxPlaneTestCorners = 64;

    /// <summary>The polygons of the cell that are a surface of the Operator; the others only close the cell.</summary>
    public readonly List<CsgPolygon> surface;
    /// <summary>Corners of the cell's bounds, widened by the distance within which a polygon still reaches the cell.</summary>
    public readonly Vector3 min, max;
    /// <summary>True when the cell's geometry hit the max BSP depth; such a cell cannot be subtracted.</summary>
    public readonly bool depthExceeded;

    // Holds the polygons of the cell themselves. Neither is modified after the constructor.
    readonly CsgNode _tree;
    readonly Vector3[] _corners;

    /// <param name="closed">Every polygon of the cell, at least one; together they close it.</param>
    /// <param name="surface">The polygons of <paramref name="closed"/> that are a surface of the Operator.</param>
    public CsgCell(List<CsgPolygon> closed, List<CsgPolygon> surface)
    {
        this.surface = surface;

        int cornerCount = 0;
        foreach (var polygon in closed) cornerCount += polygon.verts.Count;
        _corners = cornerCount <= k_MaxPlaneTestCorners ? new Vector3[cornerCount] : null;

        Vector3 low = closed[0].verts[0], high = low;
        int next = 0;
        foreach (var polygon in closed)
            foreach (var vertex in polygon.verts)
            {
                low = Vector3.Min(low, vertex);
                high = Vector3.Max(high, vertex);
                if (_corners != null) _corners[next++] = vertex;
            }
        float magnitude = Mathf.Max(
            Mathf.Max(Mathf.Abs(low.x), Mathf.Abs(low.y), Mathf.Abs(low.z)),
            Mathf.Max(Mathf.Abs(high.x), Mathf.Abs(high.y), Mathf.Abs(high.z)));
        float reach = CsgCutter.ReachTolerance + CsgCutter.ReachRelativeTolerance * magnitude;
        min = low - new Vector3(reach, reach, reach);
        max = high + new Vector3(reach, reach, reach);

        CsgNode.s_depthExceeded = false;
        _tree = CsgNode.WithinBox(new CsgNode(closed), min, max);
        depthExceeded = CsgNode.s_depthExceeded;
    }

    CsgCell(CsgCell cell, List<CsgPolygon> surface)
    {
        this.surface = surface;
        min = cell.min;
        max = cell.max;
        depthExceeded = cell.depthExceeded;
        _tree = cell._tree;
        _corners = cell._corners;
    }

    /// <summary>The same closed cell with another surface, such as the part of its surface a <see cref="CsgCellSubtraction.Union"/> keeps.</summary>
    public CsgCell WithSurface(List<CsgPolygon> newSurface) => new CsgCell(this, newSurface);

    /// <summary>True when the box from <paramref name="low"/> to <paramref name="high"/> reaches the cell's bounds.</summary>
    public bool Reaches(Vector3 low, Vector3 high) =>
        low.x <= max.x && high.x >= min.x && low.y <= max.y && high.y >= min.y && low.z <= max.z && high.z >= min.z;

    /// <summary>False when the whole cell lies off one side of the plane, so nothing in that plane reaches into the cell.</summary>
    public bool CrossesPlane(CsgPlane plane)
    {
        if (_corners == null) return true;
        bool front = false, back = false;
        foreach (var corner in _corners)
        {
            float distance = plane.Distance(corner, out float tolerance);
            if (distance > tolerance) front = true;
            else if (distance < -tolerance) back = true;
            else return true;
            if (front && back) return true;
        }
        return false;
    }

    /// <summary>The part of a polygon outside the cell; see <see cref="CsgNode.ClipPolygon"/>.</summary>
    public bool Clip(CsgPolygon polygon, bool reverseCoplanar, List<CsgPolygon> kept, CsgNode.ClipScratch scratch) =>
        _tree.ClipPolygon(polygon, reverseCoplanar, kept, scratch);
}

/// <summary>
/// A Subject minus several Operators in order, each Operator given as closed cells whose union is its
/// solid. Gives the solid that one <see cref="CsgSolid.Subtract"/> per Operator gives. No tree is built
/// over the fragments an earlier Operator left: a polygon is clipped only by the cells whose bounds it
/// reaches, and a polygon that loses nothing stays in one piece.
/// </summary>
static class CsgCellSubtraction
{
    /// <summary>
    /// Fills <paramref name="subjectFaces"/> with what is left of the Subject's polygons and adds one list
    /// per Operator to <paramref name="operatorFaces"/>: the faces that Operator leaves on the result,
    /// turned to face out of it. The Subject must be a closed solid. Its polygons that lose nothing are
    /// handed back as they are, not copied.
    /// </summary>
    public static void Subtract(List<CsgPolygon> subject, List<List<CsgCell>> operators,
        List<CsgPolygon> subjectFaces, List<List<CsgPolygon>> operatorFaces)
    {
        for (int i = 0; i < operators.Count; i++) operatorFaces.Add(new List<CsgPolygon>());
        // Nothing minus anything is nothing (see CsgSolid.Subtract).
        if (subject.Count == 0) return;

        // The Subject turned inside out: clipping by it keeps what lies inside the Subject. Built on copies, Invert flips them.
        CsgNode.s_depthExceeded = false;
        var subjectComplement = new CsgNode(CsgSolid.ClonePolygons(subject));
        if (CsgNode.s_depthExceeded)
        {
            Debug.LogError($"[GreyBoolean] The Subject's geometry hit the max BSP depth ({CsgNode.MaxDepth}): it is too " +
                           "complex or degenerate (usually from chaining many booleans). Keeping the un-cut subject; " +
                           "flatten or simplify the chain.");
            subjectFaces.AddRange(subject);
            return;
        }
        subjectComplement.Invert();

        var cells = new List<CsgCell>();
        var cellOperator = new List<int>();
        for (int op = 0; op < operators.Count; op++)
        {
            bool depthExceeded = false;
            foreach (var cell in operators[op]) depthExceeded |= cell.depthExceeded;
            if (depthExceeded)
            {
                Debug.LogError($"[GreyBoolean] An Operator's geometry hit the max BSP depth ({CsgNode.MaxDepth}): it is " +
                               "too complex or degenerate. Leaving that Operator out of the cut; simplify it.");
                continue;
            }
            foreach (var cell in operators[op])
            {
                cells.Add(cell);
                cellOperator.Add(op);
            }
        }

        var grid = new CellGrid(cells);
        var scratch = new CsgNode.ClipScratch();
        var near = new List<int>(64);
        var pieces = new List<CsgPolygon>(64);
        var clipped = new List<CsgPolygon>(64);

        // A Subject polygon keeps what lies outside every cell. A part of it in a cell's face is cut away
        // when it faces the way that face does (the Operator lies under the Subject's surface there).
        foreach (var polygon in subject)
        {
            grid.FindCells(polygon, near);
            pieces.Clear();
            pieces.Add(polygon);
            for (int i = 0; i < near.Count && pieces.Count > 0; i++)
            {
                ClipPieces(cells[near[i]], true, pieces, clipped, scratch);
                (pieces, clipped) = (clipped, pieces);
            }
            subjectFaces.AddRange(pieces);
        }

        // An Operator's face stays where it lies inside the Subject and outside every other Operator. Where
        // it lies in a face of the Subject it goes. Where it lies in a face of another Operator it goes too,
        // except that the earlier of two Operators keeps a face both have facing the same way.
        for (int index = 0; index < cells.Count; index++)
        {
            int op = cellOperator[index];
            foreach (var face in cells[index].surface)
            {
                pieces.Clear();
                clipped.Clear();
                subjectComplement.ClipPolygon(face, false, clipped, scratch);
                foreach (var piece in clipped) subjectComplement.ClipPolygon(piece, true, pieces, scratch);
                if (pieces.Count == 0) continue;

                grid.FindCells(face, near);
                for (int i = 0; i < near.Count && pieces.Count > 0; i++)
                {
                    int otherOp = cellOperator[near[i]];
                    if (otherOp == op) continue;
                    CsgCell other = cells[near[i]];
                    ClipPieces(other, false, pieces, clipped, scratch);
                    (pieces, clipped) = (clipped, pieces);
                    if (otherOp > op) continue;
                    ClipPieces(other, true, pieces, clipped, scratch);
                    (pieces, clipped) = (clipped, pieces);
                }
                foreach (var piece in pieces) operatorFaces[op].Add(Flipped(piece));
            }
        }
    }

    /// <summary>
    /// The surface of the union of several closed solids, each given as cells: fills <paramref name="kept"/>
    /// with one list per solid and, in it, one list per cell: the parts of that cell's surface outside every
    /// other solid. The cells of one solid do not clip each other. Where faces of two solids lie in one plane
    /// facing the same way, the earlier solid keeps its face; faces that meet back to back both go. A solid
    /// whose geometry hit the max BSP depth keeps its whole surface and clips nothing.
    /// </summary>
    public static void Union(List<List<CsgCell>> solids, List<List<List<CsgPolygon>>> kept)
    {
        var cells = new List<CsgCell>();
        var cellSolid = new List<int>();
        var cellKept = new List<List<CsgPolygon>>();
        var solidClips = new bool[solids.Count];
        for (int solid = 0; solid < solids.Count; solid++)
        {
            var keptOfSolid = new List<List<CsgPolygon>>(solids[solid].Count);
            kept.Add(keptOfSolid);
            bool depthExceeded = false;
            foreach (var cell in solids[solid]) depthExceeded |= cell.depthExceeded;
            if (depthExceeded)
                Debug.LogError($"[GreyBoolean] A part's geometry hit the max BSP depth ({CsgNode.MaxDepth}): it is " +
                               "too complex or degenerate. It is joined to the other parts without cutting them; simplify it.");
            solidClips[solid] = !depthExceeded;
            foreach (var cell in solids[solid])
            {
                var keptOfCell = new List<CsgPolygon>(cell.surface.Count);
                keptOfSolid.Add(keptOfCell);
                cells.Add(cell);
                cellSolid.Add(solid);
                cellKept.Add(keptOfCell);
            }
        }

        var grid = new CellGrid(cells);
        var scratch = new CsgNode.ClipScratch();
        var near = new List<int>(64);
        var pieces = new List<CsgPolygon>(64);
        var clipped = new List<CsgPolygon>(64);
        for (int index = 0; index < cells.Count; index++)
        {
            int solid = cellSolid[index];
            foreach (var face in cells[index].surface)
            {
                pieces.Clear();
                pieces.Add(face);
                grid.FindCells(face, near);
                for (int i = 0; i < near.Count && pieces.Count > 0; i++)
                {
                    int other = cellSolid[near[i]];
                    if (other == solid || !solidClips[other]) continue;
                    ClipPieces(cells[near[i]], false, pieces, clipped, scratch);
                    (pieces, clipped) = (clipped, pieces);
                    if (other > solid) continue;
                    ClipPieces(cells[near[i]], true, pieces, clipped, scratch);
                    (pieces, clipped) = (clipped, pieces);
                }
                cellKept[index].AddRange(pieces);
            }
        }
    }

    /// <summary>Clips every piece by one cell into <paramref name="clipped"/>; a piece the cell's bounds do not reach passes as it is.</summary>
    static void ClipPieces(CsgCell cell, bool reverseCoplanar, List<CsgPolygon> pieces, List<CsgPolygon> clipped,
        CsgNode.ClipScratch scratch)
    {
        clipped.Clear();
        foreach (var piece in pieces)
        {
            Extent(piece, out Vector3 low, out Vector3 high);
            if (cell.Reaches(low, high)) cell.Clip(piece, reverseCoplanar, clipped, scratch);
            else clipped.Add(piece);
        }
    }

    static void Extent(CsgPolygon polygon, out Vector3 low, out Vector3 high)
    {
        var verts = polygon.verts;
        low = high = verts[0];
        for (int i = 1; i < verts.Count; i++)
        {
            low = Vector3.Min(low, verts[i]);
            high = Vector3.Max(high, verts[i]);
        }
    }

    static CsgPolygon Flipped(CsgPolygon polygon)
    {
        var verts = new List<Vector3>(polygon.verts);
        verts.Reverse();
        return new CsgPolygon(verts, polygon.tag, new CsgPlane(-polygon.plane.normal, -polygon.plane.w));
    }

    /// <summary>Uniform grid over the bounds of all cells: finds the cells a polygon can reach without testing every cell.</summary>
    sealed class CellGrid
    {
        const int k_MaxBucketsPerAxis = 64;

        readonly List<CsgCell> _cells;
        // Per bucket (x + nx * (y + ny * z)), the cells whose bounds overlap it; null for none.
        readonly List<int>[] _buckets;
        readonly Vector3 _origin;
        readonly Vector3 _bucketsPerUnit;
        readonly int _nx = 1, _ny = 1, _nz = 1;
        // Per cell, the number of the search that last looked at it: a cell in several buckets is looked at once.
        readonly int[] _lastSearch;
        int _search;

        public CellGrid(List<CsgCell> cells)
        {
            _cells = cells;
            _lastSearch = new int[cells.Count];
            if (cells.Count == 0)
            {
                _buckets = new List<int>[1];
                return;
            }

            Vector3 low = cells[0].min, high = cells[0].max;
            foreach (var cell in cells)
            {
                low = Vector3.Min(low, cell.min);
                high = Vector3.Max(high, cell.max);
            }
            _origin = low;
            Vector3 size = high - low;
            // Cubic buckets, about one per cell. A flat axis counts as a thousandth of the longest one.
            float longest = Mathf.Max(size.x, Mathf.Max(size.y, size.z));
            if (longest > 0f)
            {
                float thin = longest * 1e-3f;
                double volume = (double)Mathf.Max(size.x, thin) * Mathf.Max(size.y, thin) * Mathf.Max(size.z, thin);
                float bucketSize = (float)System.Math.Pow(volume / cells.Count, 1d / 3d);
                _nx = BucketCount(size.x, bucketSize);
                _ny = BucketCount(size.y, bucketSize);
                _nz = BucketCount(size.z, bucketSize);
                _bucketsPerUnit = new Vector3(
                    size.x > 0f ? _nx / size.x : 0f, size.y > 0f ? _ny / size.y : 0f, size.z > 0f ? _nz / size.z : 0f);
            }

            _buckets = new List<int>[_nx * _ny * _nz];
            for (int i = 0; i < cells.Count; i++)
            {
                Range(cells[i].min, cells[i].max, out int x0, out int y0, out int z0, out int x1, out int y1, out int z1);
                for (int z = z0; z <= z1; z++)
                    for (int y = y0; y <= y1; y++)
                        for (int x = x0; x <= x1; x++)
                        {
                            int bucket = x + _nx * (y + _ny * z);
                            (_buckets[bucket] ??= new List<int>(4)).Add(i);
                        }
            }
        }

        static int BucketCount(float size, float bucketSize) =>
            Mathf.Clamp(Mathf.CeilToInt(size / bucketSize), 1, k_MaxBucketsPerAxis);

        void Range(Vector3 low, Vector3 high, out int x0, out int y0, out int z0, out int x1, out int y1, out int z1)
        {
            x0 = Index((low.x - _origin.x) * _bucketsPerUnit.x, _nx);
            y0 = Index((low.y - _origin.y) * _bucketsPerUnit.y, _ny);
            z0 = Index((low.z - _origin.z) * _bucketsPerUnit.z, _nz);
            x1 = Index((high.x - _origin.x) * _bucketsPerUnit.x, _nx);
            y1 = Index((high.y - _origin.y) * _bucketsPerUnit.y, _ny);
            z1 = Index((high.z - _origin.z) * _bucketsPerUnit.z, _nz);
        }

        static int Index(float position, int count) => Mathf.Clamp(Mathf.FloorToInt(position), 0, count - 1);

        /// <summary>
        /// Fills <paramref name="found"/> with the indices, in ascending order, of the cells a polygon can
        /// reach into: those whose bounds it reaches and that do not lie off one side of its plane.
        /// </summary>
        public void FindCells(CsgPolygon polygon, List<int> found)
        {
            found.Clear();
            if (_cells.Count == 0) return;
            Extent(polygon, out Vector3 low, out Vector3 high);
            Range(low, high, out int x0, out int y0, out int z0, out int x1, out int y1, out int z1);
            _search++;
            for (int z = z0; z <= z1; z++)
                for (int y = y0; y <= y1; y++)
                    for (int x = x0; x <= x1; x++)
                    {
                        var bucket = _buckets[x + _nx * (y + _ny * z)];
                        if (bucket == null) continue;
                        foreach (int index in bucket)
                        {
                            if (_lastSearch[index] == _search) continue;
                            _lastSearch[index] = _search;
                            CsgCell cell = _cells[index];
                            if (cell.Reaches(low, high) && cell.CrossesPlane(polygon.plane)) found.Add(index);
                        }
                    }
            found.Sort();
        }
    }
}

using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// Minimal BSP-based mesh boolean used by the Greybox Boolean feature.
/// Port of the classic csg.js BSP algorithm (Evan Wallace, MIT). Edit-time bake only —
/// the result is serialized, so this never runs in a player build.
///
/// Polygons are convex (triangles or convex clip fragments). Vertices carry only
/// position; per-vertex normals and UVs are derived at mesh-build time from each
/// polygon's plane, matching Greybox's flat-shaded look.
///
/// A polygon's <see cref="CsgPolygon.tag"/> survives splits, so result faces can be
/// traced back to the Subject face (0..5) or the Operator (see GreyBooleanResult) they
/// came from — that's how Subject face-visibility is inherited.
/// </summary>
sealed class CsgPlane
{
    public const float Epsilon = 1e-5f;

    // Classification tolerance per unit of vertex coordinate magnitude (~8 float steps). Float spacing
    // grows with distance from the origin, so a fixed Epsilon alone misclassifies verts of geometry far
    // out (level geometry sits ~100 m away): shared edges split inconsistently and the solid opens up.
    const float RelativeEpsilon = 5e-7f;

    public Vector3 normal;
    public float w;

    public CsgPlane(Vector3 normal, float w)
    {
        this.normal = normal;
        this.w = w;
    }

    public static bool TryFromPoints(Vector3 a, Vector3 b, Vector3 c, out CsgPlane plane)
    {
        Vector3 n = Vector3.Cross(b - a, c - a);
        float len = n.magnitude;
        if (len < Epsilon) { plane = null; return false; } // degenerate triangle -> skip
        n /= len;
        plane = new CsgPlane(n, Vector3.Dot(n, a));
        return true;
    }

    public CsgPlane Clone() => new CsgPlane(normal, w);

    /// <summary>
    /// Signed distance of a point from the plane, and the distance within which <see cref="SplitPolygon"/>
    /// takes the point as lying in it.
    /// </summary>
    public float Distance(Vector3 point, out float tolerance)
    {
        tolerance = Epsilon + RelativeEpsilon * Mathf.Max(Mathf.Abs(point.x), Mathf.Max(Mathf.Abs(point.y), Mathf.Abs(point.z)));
        return Vector3.Dot(normal, point) - w;
    }

    public void Flip()
    {
        normal = -normal;
        w = -w;
    }

    const int Coplanar = 0, Front = 1, Back = 2, Spanning = 3;

    /// <summary>
    /// Splits <paramref name="polygon"/> by this plane, appending the pieces to the
    /// matching output list. Mirrors csg.js Plane.splitPolygon.
    /// </summary>
    public void SplitPolygon(CsgPolygon polygon,
        List<CsgPolygon> coplanarFront, List<CsgPolygon> coplanarBack,
        List<CsgPolygon> front, List<CsgPolygon> back)
    {
        var verts = polygon.verts;
        int count = verts.Count;

        int polygonType = 0;
        System.Span<int> types = count <= 32 ? stackalloc int[count] : new int[count];
        for (int i = 0; i < count; i++)
        {
            float t = Vector3.Dot(normal, verts[i]) - w;
            float eps = Epsilon + RelativeEpsilon * Mathf.Max(Mathf.Abs(verts[i].x), Mathf.Max(Mathf.Abs(verts[i].y), Mathf.Abs(verts[i].z)));
            int type = (t < -eps) ? Back : (t > eps) ? Front : Coplanar;
            polygonType |= type;
            types[i] = type;
        }

        switch (polygonType)
        {
            case Coplanar:
                (Vector3.Dot(normal, polygon.plane.normal) > 0 ? coplanarFront : coplanarBack).Add(polygon);
                break;
            case Front:
                front.Add(polygon);
                break;
            case Back:
                back.Add(polygon);
                break;
            default: // Spanning — clip into a front piece and a back piece
                // Each piece takes the vertices on its side and the two points where the plane crosses.
                var f = new List<Vector3>(count + 1);
                var b = new List<Vector3>(count + 1);
                for (int i = 0; i < count; i++)
                {
                    int j = (i + 1) % count;
                    int ti = types[i], tj = types[j];
                    Vector3 vi = verts[i], vj = verts[j];

                    if (ti != Back) f.Add(vi);
                    if (ti != Front) b.Add(vi);

                    if ((ti | tj) == Spanning)
                    {
                        float t = (w - Vector3.Dot(normal, vi)) / Vector3.Dot(normal, vj - vi);
                        Vector3 v = Vector3.Lerp(vi, vj, t);
                        f.Add(v);
                        b.Add(v);
                    }
                }
                if (f.Count >= 3) front.Add(new CsgPolygon(f, polygon.tag, polygon.plane.Clone()));
                if (b.Count >= 3) back.Add(new CsgPolygon(b, polygon.tag, polygon.plane.Clone()));
                break;
        }
    }
}

/// <summary>How a triangle of a curved Boolean input takes part in the bake.</summary>
enum CsgSourceKind
{
    Visible,
    Hidden,      // part of the solid, never rendered (a face the input hides)
    InternalCap, // closes the part of the input that takes part in the CSG; not a surface of the input
    CellFace,    // closes one cell of an input given in cells (see CsgSourcePatch.cell); not a surface of the input
}

/// <summary>
/// One piece of a curved Boolean input (a Greyroad or a Greypipe) with the vertex data its surface is
/// rendered with. A curved surface has no single frame to rebuild it in, as a box face has. A quad is the
/// bilinear patch p0 (0, 0), p1 (1, 0), p2 (1, 1), p3 (0, 1), which the CSG sees as the triangles (p0, p1, p2)
/// and (p0, p2, p3). Quads with the same <see cref="strip"/> are joined edge to edge along their first
/// axis (p1-p2 of one is p0-p3 of the next) and are rebuilt together after the cut: their fragments are
/// merged and meshed as one grid. A triangle (p0, p1, p2) is rendered as it is, unless it is
/// <see cref="flat"/> and the cut reached its face.
/// </summary>
struct CsgSourcePatch
{
    public Vector3 p0, p1, p2, p3;
    public Vector3 n0, n1, n2, n3;
    public Vector2 uv0, uv1, uv2, uv3;
    public bool quad;
    // Triangle: one of the triangles of a flat face (all those with its surface id), which is rebuilt as
    // one planar surface when the cut reaches it.
    public bool flat;
    public int strip;      // quad: id of the strip it belongs to
    public int stripIndex; // quad: its place in the strip, from 0
    public int cellsA, cellsB; // quad: grid cells an uncut quad is rendered with, along p0-p1 and along p0-p3
    public int surface;    // pieces with the same value form one smooth surface of the input
    public CsgSourceKind kind;
    // Pieces with the same value form one closed solid that is cut on its own; 0 for an input that is one
    // solid. An input in cells closes each of them with CellFace pieces, which a bake that cuts the input
    // as one solid leaves out.
    public int cell;
    public int otherCell;  // CellFace: the cell on the other side of the face
}

/// <summary>Convex polygon with a source <see cref="tag"/> (Subject face index 0..5, or Operator).</summary>
sealed class CsgPolygon
{
    public readonly List<Vector3> verts;
    public readonly CsgPlane plane;
    public readonly int tag;

    public CsgPolygon(List<Vector3> verts, int tag, CsgPlane plane)
    {
        this.verts = verts;
        this.tag = tag;
        this.plane = plane;
    }

    public void Flip()
    {
        verts.Reverse();
        plane.Flip();
    }

    public CsgPolygon Clone() => new CsgPolygon(new List<Vector3>(verts), tag, plane.Clone());
}

/// <summary>BSP tree node. Mirrors csg.js Node.</summary>
sealed class CsgNode
{
    CsgPlane _plane;
    CsgNode _front;
    CsgNode _back;
    readonly List<CsgPolygon> _polygons = new List<CsgPolygon>();

    // Runaway backstop for pathological/degenerate input that keeps spanning-splitting. The tree is
    // built on an explicit stack (no call-stack recursion), so this bounds work/memory, not stack
    // frames. Far above any legitimate mesh's BSP depth, which Build keeps at O(polygon count).
    internal const int MaxDepth = 4096;

    // Set by Build when MaxDepth is reached; CsgSolid.Subtract reads it to fail the bake loudly instead
    // of returning silently-wrong geometry. XXX: static is safe — the boolean bake is edit-time and
    // single-threaded, and Subtract clears it before each operation.
    internal static bool s_depthExceeded;

    public CsgNode() { }
    public CsgNode(List<CsgPolygon> polygons) => Build(polygons);

    /// <summary>
    /// A tree of the part of <paramref name="solid"/> inside the box from <paramref name="min"/> to
    /// <paramref name="max"/>: the same solid when the box holds it. The tree of a solid that is open or
    /// folds through itself takes space far from its polygons; the box keeps it to the solid's own bounds.
    /// The result shares the nodes of <paramref name="solid"/>, so it is for reading only (<see cref="ClipPolygon"/>).
    /// </summary>
    public static CsgNode WithinBox(CsgNode solid, Vector3 min, Vector3 max)
    {
        CsgNode tree = solid;
        tree = BoxSide(Vector3.forward, max.z, tree);
        tree = BoxSide(Vector3.back, -min.z, tree);
        tree = BoxSide(Vector3.up, max.y, tree);
        tree = BoxSide(Vector3.down, -min.y, tree);
        tree = BoxSide(Vector3.right, max.x, tree);
        tree = BoxSide(Vector3.left, -min.x, tree);
        return tree;
    }

    // One side of a box: everything in front of the plane is outside, the rest is decided by the tree behind it.
    static CsgNode BoxSide(Vector3 normal, float w, CsgNode inside) =>
        new CsgNode { _plane = new CsgPlane(normal, w), _back = inside };

    // The traversals below are iterative (explicit stack) rather than the recursive csg.js originals:
    // a deep/degenerate BSP — which chaining booleans produces — would otherwise overflow the call
    // stack and hard-crash the editor.

    public void Invert()
    {
        var stack = new Stack<CsgNode>();
        stack.Push(this);
        while (stack.Count > 0)
        {
            var node = stack.Pop();
            for (int i = 0; i < node._polygons.Count; i++) node._polygons[i].Flip();
            node._plane?.Flip();
            (node._front, node._back) = (node._back, node._front);
            if (node._front != null) stack.Push(node._front);
            if (node._back != null) stack.Push(node._back);
        }
    }

    public List<CsgPolygon> ClipPolygons(List<CsgPolygon> polygons)
    {
        var result = new List<CsgPolygon>();
        var stack = new Stack<(CsgNode node, List<CsgPolygon> polys)>();
        stack.Push((this, polygons));
        while (stack.Count > 0)
        {
            var (node, polys) = stack.Pop();
            if (polys.Count == 0) continue;
            if (node._plane == null)
            {
                result.AddRange(polys);
                continue;
            }

            var front = new List<CsgPolygon>();
            var back = new List<CsgPolygon>();
            for (int i = 0; i < polys.Count; i++)
                node._plane.SplitPolygon(polys[i], front, back, front, back);

            if (node._front != null && front.Count > 0) stack.Push((node._front, front));
            else if (node._front == null) result.AddRange(front);

            if (node._back != null && back.Count > 0) stack.Push((node._back, back));
            // no back child -> back polygons are inside the solid and dropped
        }
        return result;
    }

    /// <summary>Working lists of <see cref="ClipPolygon"/>, kept by its caller across calls.</summary>
    internal sealed class ClipScratch
    {
        public readonly Stack<(CsgNode node, CsgPolygon piece)> pending = new Stack<(CsgNode, CsgPolygon)>(32);
        public readonly List<CsgPolygon> front = new List<CsgPolygon>(2);
        public readonly List<CsgPolygon> back = new List<CsgPolygon>(2);
    }

    /// <summary>
    /// Appends to <paramref name="kept"/> the part of one polygon outside this tree's solid: the polygon
    /// itself when the solid takes nothing from it, else its fragments. Returns true when the solid took
    /// any of it. Only reads the tree and the polygon. A part that lies in a face of the solid is outside
    /// when it faces the way that face does (as in <see cref="ClipPolygons"/>); with
    /// <paramref name="reverseCoplanar"/>, when it faces the other way.
    /// </summary>
    public bool ClipPolygon(CsgPolygon polygon, bool reverseCoplanar, List<CsgPolygon> kept, ClipScratch scratch)
    {
        int firstKept = kept.Count;
        bool taken = false;
        var pending = scratch.pending;
        List<CsgPolygon> front = scratch.front, back = scratch.back;
        pending.Push((this, polygon));
        while (pending.Count > 0)
        {
            var (node, piece) = pending.Pop();
            if (node._plane == null)
            {
                kept.Add(piece);
                continue;
            }

            front.Clear();
            back.Clear();
            if (reverseCoplanar) node._plane.SplitPolygon(piece, back, front, front, back);
            else node._plane.SplitPolygon(piece, front, back, front, back);

            if (front.Count > 0)
            {
                if (node._front != null) pending.Push((node._front, front[0]));
                else kept.Add(front[0]);
            }
            if (back.Count > 0)
            {
                if (node._back != null) pending.Push((node._back, back[0]));
                else taken = true; // no back child: inside the solid
            }
        }
        if (taken) return true;

        // Nothing was taken, so the fragments add up to the polygon: keep it in one piece.
        kept.RemoveRange(firstKept, kept.Count - firstKept);
        kept.Add(polygon);
        return false;
    }

    public void ClipTo(CsgNode bsp)
    {
        var stack = new Stack<CsgNode>();
        stack.Push(this);
        while (stack.Count > 0)
        {
            var node = stack.Pop();
            var clipped = bsp.ClipPolygons(node._polygons);
            node._polygons.Clear();
            node._polygons.AddRange(clipped);
            if (node._front != null) stack.Push(node._front);
            if (node._back != null) stack.Push(node._back);
        }
    }

    public void AllPolygons(List<CsgPolygon> result)
    {
        var stack = new Stack<CsgNode>();
        stack.Push(this);
        while (stack.Count > 0)
        {
            var node = stack.Pop();
            result.AddRange(node._polygons);
            // push back then front so front pops first — preserves the original self→front→back order
            if (node._back != null) stack.Push(node._back);
            if (node._front != null) stack.Push(node._front);
        }
    }

    public void Build(List<CsgPolygon> polygons)
    {
        if (polygons == null || polygons.Count == 0) return;

        var stack = new Stack<(CsgNode node, List<CsgPolygon> polys, int depth)>();
        stack.Push((this, polygons, 0));
        while (stack.Count > 0)
        {
            var (node, polys, depth) = stack.Pop();
            if (polys.Count == 0) continue;

            bool planeFromFirst = node._plane == null;
            if (planeFromFirst) node._plane = polys[0].plane.Clone();

            // Pathological geometry: stop subdividing and keep the remaining polygons as a leaf rather
            // than splitting forever; flag it so Subtract fails loudly instead of the editor hanging.
            if (depth >= MaxDepth)
            {
                s_depthExceeded = true;
                node._polygons.AddRange(polys);
                continue;
            }

            // The plane came from polys[0], so that polygon belongs to this node - take it directly
            // instead of classifying it against its own plane. A clip fragment is never exactly planar
            // (its plane is fitted to 3 of its verts, split pieces inherit the parent's plane, and a
            // space change moves every vert), so a vert past Epsilon would classify the whole polygon
            // Front/Back and hand the list to a child unchanged: the descent consumes nothing and only
            // MaxDepth stops it.
            int first = 0;
            if (planeFromFirst)
            {
                node._polygons.Add(polys[0]);
                first = 1;
            }

            var front = new List<CsgPolygon>();
            var back = new List<CsgPolygon>();
            for (int i = first; i < polys.Count; i++)
                node._plane.SplitPolygon(polys[i], node._polygons, node._polygons, front, back);

            if (front.Count > 0)
            {
                node._front ??= new CsgNode();
                stack.Push((node._front, front, depth + 1));
            }
            if (back.Count > 0)
            {
                node._back ??= new CsgNode();
                stack.Push((node._back, back, depth + 1));
            }
        }
    }
}

/// <summary>A solid as a flat list of convex polygons, plus the boolean ops over them.</summary>
sealed class CsgSolid
{
    public readonly List<CsgPolygon> polygons;

    public CsgSolid(List<CsgPolygon> polygons) => this.polygons = polygons;

    public static CsgSolid Union(CsgSolid a, CsgSolid b)
    {
        if (a.polygons.Count == 0) return b;
        if (b.polygons.Count == 0) return a;
        CsgNode.s_depthExceeded = false;
        var na = new CsgNode(ClonePolygons(a.polygons));
        var nb = new CsgNode(ClonePolygons(b.polygons));
        na.ClipTo(nb);
        nb.ClipTo(na);
        nb.Invert();
        nb.ClipTo(na);
        nb.Invert();
        var remaining = new List<CsgPolygon>();
        nb.AllPolygons(remaining);
        na.Build(remaining);
        if (CsgNode.s_depthExceeded)
        {
            Debug.LogError("[GreyBoolean] Subdivided operand exceeded the maximum BSP depth. Keeping the previous solid; simplify the operand.");
            return a;
        }
        var result = new List<CsgPolygon>();
        na.AllPolygons(result);
        return new CsgSolid(result);
    }

    /// <summary>Returns a − b (the part of <paramref name="a"/> outside <paramref name="b"/>).</summary>
    public static CsgSolid Subtract(CsgSolid a, CsgSolid b)
    {
        // An empty subject builds an empty BSP that clips nothing, so the operator would come back
        // whole and inverted (an inside-out copy of the cutter). Nothing minus anything is nothing.
        if (a.polygons.Count == 0) return new CsgSolid(new List<CsgPolygon>());

        CsgNode.s_depthExceeded = false;

        var na = new CsgNode(ClonePolygons(a.polygons));
        var nb = new CsgNode(ClonePolygons(b.polygons));

        na.Invert();
        na.ClipTo(nb);
        nb.ClipTo(na);
        nb.Invert();
        nb.ClipTo(na);
        nb.Invert();

        var bPolys = new List<CsgPolygon>();
        nb.AllPolygons(bPolys);
        na.Build(bPolys);
        na.Invert();

        if (CsgNode.s_depthExceeded)
        {
            Debug.LogError($"[GreyBoolean] CSG subtraction hit the max BSP depth ({CsgNode.MaxDepth}) — " +
                           "input geometry is too complex or degenerate (usually from chaining many " +
                           "booleans). Keeping the un-cut subject; flatten or simplify the chain.");
            return a;
        }

        var result = new List<CsgPolygon>();
        na.AllPolygons(result);
        return new CsgSolid(result);
    }

    internal static List<CsgPolygon> ClonePolygons(List<CsgPolygon> src)
    {
        var dst = new List<CsgPolygon>(src.Count);
        for (int i = 0; i < src.Count; i++) dst.Add(src[i].Clone());
        return dst;
    }
}

/// <summary>
/// A solid that is subtracted from several others, one after the other (the Operator of a Boolean whose
/// Subject is cut piece by piece). Its BSP tree is built once and every subtraction only reads it, so a
/// subtraction costs what the subject and the faces of the cutter near it cost, not the whole cutter.
/// </summary>
sealed class CsgCutter
{
    // How far past its bounds a subject still counts as reached by a face of the cutter: above the
    // tolerance a plane classifies vertices with (see CsgPlane.SplitPolygon).
    internal const float ReachTolerance = CsgPlane.Epsilon * 10f;
    internal const float ReachRelativeTolerance = 5e-6f;

    // The tree holds these same polygons. Neither is modified after the constructor.
    readonly List<CsgPolygon> _polygons;
    readonly Bounds[] _polygonBounds;
    readonly CsgNode _tree;
    readonly bool _depthExceeded;

    public CsgCutter(List<CsgPolygon> polygons)
    {
        _polygons = polygons;
        _polygonBounds = new Bounds[polygons.Count];
        for (int i = 0; i < polygons.Count; i++)
        {
            var verts = polygons[i].verts;
            var bounds = new Bounds(verts[0], Vector3.zero);
            for (int k = 1; k < verts.Count; k++) bounds.Encapsulate(verts[k]);
            _polygonBounds[i] = bounds;
        }

        CsgNode.s_depthExceeded = false;
        _tree = new CsgNode(polygons);
        _depthExceeded = CsgNode.s_depthExceeded;
        if (_depthExceeded)
            Debug.LogError($"[GreyBoolean] The Operator's geometry hit the max BSP depth ({CsgNode.MaxDepth}): it is " +
                           "too complex or degenerate. Keeping the un-cut subject; simplify the Operator.");
    }

    /// <summary>
    /// Returns <paramref name="subject"/> minus this cutter: the solid <see cref="CsgSolid.Subtract"/> gives.
    /// The subject must be a closed solid; <paramref name="subjectBounds"/> are the bounds of its polygons.
    /// The list that comes back is the subject's own when the cutter leaves it whole.
    /// </summary>
    public List<CsgPolygon> SubtractFrom(List<CsgPolygon> subject, Bounds subjectBounds)
    {
        if (_depthExceeded || subject.Count == 0) return subject;

        Vector3 min = subjectBounds.min, max = subjectBounds.max;
        float magnitude = Mathf.Max(
            Mathf.Max(Mathf.Abs(min.x), Mathf.Abs(min.y), Mathf.Abs(min.z)),
            Mathf.Max(Mathf.Abs(max.x), Mathf.Abs(max.y), Mathf.Abs(max.z)));
        subjectBounds.Expand(2f * (ReachTolerance + ReachRelativeTolerance * magnitude));

        // A face of the cutter can only lie inside the subject where their bounds meet. Copies: the
        // subtraction flips them.
        var faces = new List<CsgPolygon>();
        for (int i = 0; i < _polygons.Count; i++)
            if (_polygonBounds[i].Intersects(subjectBounds)) faces.Add(_polygons[i].Clone());

        if (faces.Count == 0)
        {
            // The cutter's surface does not reach the subject, so the subject lies whole on one side of
            // it. One of its polygons, turned over as the subtraction clips it, tells which side.
            var probe = subject[0].Clone();
            probe.Flip();
            bool outside = _tree.ClipPolygons(new List<CsgPolygon>(1) { probe }).Count > 0;
            return outside ? subject : new List<CsgPolygon>();
        }

        CsgNode.s_depthExceeded = false;
        var tree = new CsgNode(CsgSolid.ClonePolygons(subject));
        tree.Invert();
        tree.ClipTo(_tree);

        faces = tree.ClipPolygons(faces);
        for (int i = 0; i < faces.Count; i++) faces[i].Flip();
        faces = tree.ClipPolygons(faces);
        for (int i = 0; i < faces.Count; i++) faces[i].Flip();
        // XXX: the BSP clip keeps cutter faces outside the subject when the cutter is not closed or the subject
        // holds near-zero-area slivers from an earlier cut. The winding number does not depend on those planes.
        faces.RemoveAll(face => WindingNumber(subject, Centroid(face)) < InsideWinding);
        tree.Build(faces);
        tree.Invert();

        if (CsgNode.s_depthExceeded)
        {
            Debug.LogError($"[GreyBoolean] CSG subtraction hit the max BSP depth ({CsgNode.MaxDepth}) — " +
                           "input geometry is too complex or degenerate (usually from chaining many " +
                           "booleans). Keeping the un-cut subject; flatten or simplify the chain.");
            return subject;
        }

        var result = new List<CsgPolygon>();
        tree.AllPolygons(result);
        return result;
    }

    // Winding number a cutter face's centre must reach to lie in the subject: 1 inside, 0.5 on its surface, 0 outside.
    const double InsideWinding = 0.25;

    static Vector3 Centroid(CsgPolygon polygon)
    {
        Vector3 sum = Vector3.zero;
        foreach (var vertex in polygon.verts) sum += vertex;
        return sum / polygon.verts.Count;
    }

    /// <summary>Generalized winding number of a closed outward-facing polygon set around a point.</summary>
    static double WindingNumber(List<CsgPolygon> polygons, Vector3 point)
    {
        double solidAngle = 0;
        foreach (var polygon in polygons)
        {
            var verts = polygon.verts;
            Vector3 a = verts[0] - point;
            double la = a.magnitude;
            for (int i = 1; i + 1 < verts.Count; i++)
            {
                Vector3 b = verts[i] - point, c = verts[i + 1] - point;
                double lb = b.magnitude, lc = c.magnitude;
                double det = Vector3.Dot(a, Vector3.Cross(b, c));
                double div = la * lb * lc + Vector3.Dot(a, b) * lc + Vector3.Dot(b, c) * la + Vector3.Dot(c, a) * lb;
                solidAngle += 2.0 * System.Math.Atan2(det, div);
            }
        }
        return solidAngle / (4.0 * System.Math.PI);
    }
}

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

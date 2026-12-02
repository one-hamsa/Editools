using System.Collections.Generic;
using UnityEngine;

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

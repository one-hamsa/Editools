using System.Collections.Generic;
using UnityEngine;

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

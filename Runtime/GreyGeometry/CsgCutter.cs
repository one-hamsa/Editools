using System.Collections.Generic;
using UnityEngine;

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

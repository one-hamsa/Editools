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
                if (f.Count >= 3) front.Add(polygon.Fragment(f));
                if (b.Count >= 3) back.Add(polygon.Fragment(b));
                break;
        }
    }
}

/// <summary>Convex polygon with a source <see cref="tag"/> (Subject face index 0..5, or Operator).</summary>
sealed class CsgPolygon
{
    public readonly List<Vector3> verts;
    public readonly CsgPlane plane;
    public readonly int tag;
    // A later cut can replace the face tag with a cut level. Keep the source density scale.
    public readonly float subdivisionMultiplier;

    public CsgPolygon(List<Vector3> verts, int tag, CsgPlane plane, float subdivisionMultiplier = 1f)
    {
        this.verts = verts;
        this.tag = tag;
        this.plane = plane;
        this.subdivisionMultiplier = subdivisionMultiplier;
    }

    public void Flip()
    {
        verts.Reverse();
        plane.Flip();
    }

    public CsgPolygon Fragment(List<Vector3> points) => new CsgPolygon(points, tag, plane.Clone(), subdivisionMultiplier);

    public CsgPolygon Clone() => Fragment(new List<Vector3>(verts));
}

using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Pool;
using UnityEngine.Rendering;

public partial class Greypipe
{
    // ─── Shape ──────────────────────────────────────────────────

    /// <summary>One cross-section of the pipe: its frame and the radii of the outer and the inner wall.</summary>
    struct Ring
    {
        public Vector3 position, forward, right, up;
        public float radius, innerRadius;
    }

    /// <summary>
    /// The rings and the cross-section the mesh and the Boolean solid are built from. The rings
    /// <see cref="hollowFirst"/> to <see cref="hollowLast"/> have an inner wall; a pipe without a cavity has none.
    /// </summary>
    struct Shape
    {
        public Ring[] rings;
        public int sides;
        // Unit direction of each side vertex in a ring's (right, up) plane; sides + 1 entries.
        public Vector2[] directions;
        public int hollowFirst, hollowLast;
        public bool closedArc;
        // The path is a loop: the last ring is the first ring, and the pipe has no end faces.
        public bool loop;

        public bool HasCavity => hollowLast > hollowFirst;

        /// <summary>
        /// True when a disc over the whole cross-section is built in two parts, split at the inner wall's
        /// radius. The arc edges of a hollow pipe have a vertex there on every ring, and the disc meets
        /// them vertex to vertex.
        /// </summary>
        public bool SplitsDiscs => HasCavity && !closedArc;

        /// <summary>True when the ring step from ring <paramref name="step"/> to the next has an inner wall.</summary>
        public bool StepIsHollow(int step) => step >= hollowFirst && step < hollowLast;
    }

    Shape BuildShape(float density)
    {
        var samples = SampleSpline(density);
        FindCavity(samples, out int hollowFirst, out int hollowLast);
        int sides = ComputeCircleSegments(density);
        float arcStart = EffectiveArcStartDegrees;
        float arcSweep = EffectiveArcSweepDegrees;
        var shape = new Shape
        {
            rings = new Ring[samples.Count],
            sides = sides,
            directions = new Vector2[sides + 1],
            hollowFirst = hollowFirst,
            hollowLast = hollowLast,
            closedArc = arcSweep >= 360f,
            loop = IsClosed,
        };

        float startAngle = arcStart * Mathf.Deg2Rad;
        float angleStep = arcSweep * Mathf.Deg2Rad / sides;
        for (int side = 0; side <= sides; side++)
        {
            float angle = startAngle + side * angleStep;
            shape.directions[side] = new Vector2(Mathf.Cos(angle), Mathf.Sin(angle));
        }
        // A closed tube ends exactly where it starts, so its seam has no gap.
        if (shape.closedArc) shape.directions[sides] = shape.directions[0];

        Vector3 mainAxis = MainAxisLocal;
        Vector3 refUp = DeriveUp(mainAxis);

        // Parallel-transport (Bishop) frame state — carried ring-to-ring to avoid twists
        // when the path's tangent passes near the global up vector.
        Vector3 prevForward = Vector3.zero;
        Vector3 prevRight = Vector3.zero;

        for (int i = 0; i < samples.Count; i++)
        {
            var s = samples[i];
            Vector3 forward = PathForward(s.tangent, mainAxis);
            Vector3 right = i == 0 ? SeedRight(refUp, forward) : TransportRight(prevForward, forward, prevRight);

            prevForward = forward;
            prevRight = right;

            float radius = _baseGirth * s.girth;
            shape.rings[i] = new Ring
            {
                position = s.position,
                forward = forward,
                right = right,
                up = Vector3.Cross(forward, right).normalized,
                radius = radius,
                innerRadius = Mathf.Max(radius - _shellWidth, radius * k_MinInnerRadiusFraction),
            };
        }
        if (shape.loop) CloseLoopRings(shape.rings);
        return shape;
    }

    /// <summary>
    /// Makes the rings of a closed path meet: a cross-section carried round a loop comes back turned about
    /// the path, so every ring is turned back by its share of that angle (by path length), and the last ring
    /// takes the first ring's values exactly. The mesh and the Boolean solid then have no gap there.
    /// </summary>
    static void CloseLoopRings(Ring[] rings)
    {
        int last = rings.Length - 1;
        // Legitimate filter: a degenerate path has no loop to close.
        if (last < 1) return;
        float length = 0f;
        for (int i = 1; i <= last; i++) length += Vector3.Distance(rings[i - 1].position, rings[i].position);
        float twist = LoopTwistDegrees(rings[0].right, rings[last].right, rings[0].forward);
        float travelled = 0f;
        for (int i = 1; i < last && length > 1e-6f; i++)
        {
            travelled += Vector3.Distance(rings[i - 1].position, rings[i].position);
            ref Ring ring = ref rings[i];
            ring.right = Quaternion.AngleAxis(twist * (travelled / length), ring.forward) * ring.right;
            ring.up = Vector3.Cross(ring.forward, ring.right).normalized;
        }
        rings[last] = rings[0];
    }

    /// <summary>Unit path direction for a spline tangent; the main axis where the tangent has no length.</summary>
    static Vector3 PathForward(Vector3 tangent, Vector3 mainAxis)
    {
        Vector3 forward = tangent.normalized;
        return forward.sqrMagnitude < 0.0001f ? mainAxis : forward;
    }

    /// <summary>Cross-section right at the start of the path, from a reference up.</summary>
    static Vector3 SeedRight(Vector3 refUp, Vector3 forward)
    {
        // A forward parallel to the reference up leaves no right; use an orthogonal axis instead.
        if (Mathf.Abs(Vector3.Dot(refUp, forward)) > 0.999f)
            refUp = Mathf.Abs(forward.y) > 0.9f ? Vector3.right : Vector3.up;
        return Vector3.Cross(refUp, forward).normalized;
    }

    /// <summary>
    /// Cross-section right at the next path direction: the previous right turned by the smallest
    /// rotation between the two directions, so the cross-section does not twist along the path.
    /// </summary>
    static Vector3 TransportRight(Vector3 previousForward, Vector3 forward, Vector3 previousRight)
    {
        Vector3 right = Quaternion.FromToRotation(previousForward, forward) * previousRight;
        // Re-orthonormalize against numerical drift.
        return (right - Vector3.Dot(right, forward) * forward).normalized;
    }

    // A cavity shorter than this fraction of the path is left out: the caps fill the pipe.
    const float k_MinCavityFraction = 0.01f;
    // A ring this close to where a cavity ends (as a fraction of its ring step) is that end itself.
    const float k_RingMergeFraction = 0.02f;

    /// <summary>
    /// The rings the cavity of a shelled pipe spans. A capped end is a wall as thick as the shell, so the
    /// cavity ends that far along the path from it; a ring is added to <paramref name="samples"/> there.
    /// The range is empty (<paramref name="last"/> below <paramref name="first"/>) without a shell, and
    /// when the caps leave no room for a cavity.
    /// </summary>
    void FindCavity(List<SplineSample> samples, out int first, out int last)
    {
        first = 0;
        last = -1;
        if (_shellWidth <= 0f) return;

        float length = 0f;
        for (int i = 1; i < samples.Count; i++) length += Vector3.Distance(samples[i - 1].position, samples[i].position);
        // A closed pipe has no caps: its cavity runs round the whole loop.
        bool startCap = _startCap && !IsClosed, endCap = _endCap && !IsClosed;
        float startDepth = startCap ? _shellWidth : 0f, endDepth = endCap ? _shellWidth : 0f;
        if (startDepth + endDepth > length * (1f - k_MinCavityFraction)) return;

        int cavityLast = samples.Count - 1;
        if (endCap) cavityLast = AddSampleAt(samples, length - endDepth);
        int cavityFirst = 0;
        if (startCap)
        {
            int count = samples.Count;
            cavityFirst = AddSampleAt(samples, startDepth);
            cavityLast += samples.Count - count;
        }
        if (cavityFirst >= cavityLast) return;
        first = cavityFirst;
        last = cavityLast;
    }

    /// <summary>
    /// Index of the sample at <paramref name="distance"/> along the sampled path (local units). A sample is
    /// added between its neighbours there, unless an interior one is already that close. An end sample never
    /// takes the place: the wall of a cap has a thickness.
    /// </summary>
    static int AddSampleAt(List<SplineSample> samples, float distance)
    {
        float travelled = 0f;
        for (int i = 0; i + 1 < samples.Count; i++)
        {
            float step = Vector3.Distance(samples[i].position, samples[i + 1].position);
            bool lastStep = i + 2 == samples.Count;
            if (distance > travelled + step && !lastStep)
            {
                travelled += step;
                continue;
            }
            float t = step > 1e-6f ? Mathf.Clamp01((distance - travelled) / step) : 0.5f;
            if (t < k_RingMergeFraction && i > 0) return i;
            if (t > 1f - k_RingMergeFraction && !lastStep) return i + 1;
            t = Mathf.Clamp(t, k_RingMergeFraction, 1f - k_RingMergeFraction);
            var a = samples[i];
            var b = samples[i + 1];
            samples.Insert(i + 1, new SplineSample
            {
                position = Vector3.Lerp(a.position, b.position, t),
                tangent  = Vector3.Lerp(a.tangent.normalized, b.tangent.normalized, t),
                girth    = Mathf.Lerp(a.girth, b.girth, t),
            });
            return i + 1;
        }
        return samples.Count - 1;
    }

    // ─── Surfaces ───────────────────────────────────────────────

    // Ids of the pipe's surfaces. Vertices are shared only within one surface.
    const int k_OuterWall = 0;
    const int k_InnerWall = 1;
    const int k_StartFace = 2;
    const int k_EndFace = 3;
    const int k_ArcStartEdge = 4;
    const int k_ArcEndEdge = 5;
    const int k_StartCavityFace = 6;
    const int k_EndCavityFace = 7;

    /// <summary>
    /// A surface of the pipe as a grid of quads: <see cref="rows"/> x <see cref="columns"/> vertices, row by
    /// row from <see cref="first"/>. It faces the cross product of its column direction and its row direction,
    /// or the opposite way when <see cref="flip"/> is set.
    /// </summary>
    struct Grid
    {
        public int first, rows, columns;
        public bool flip;
        // True when each row is a ring, so the grid runs along the path; false for a flat face at one ring.
        public bool alongPath;
        // Along the path: the ring step between the first two rows. A flat face: the ring step it closes.
        public int step;
        // Set for an arc edge: every quad of the grid lies on this one side of the pipe. Without it each
        // column of quads is one side.
        public bool singleSide;
        public int side;
        public int surface;
        public CsgSourceKind kind;
    }

    /// <summary>
    /// A flat face of the pipe as a triangle fan: <see cref="rimCount"/> rim vertices from
    /// <see cref="first"/>, then the fan's center. It faces along the path, or against it when
    /// <see cref="reverse"/> is set.
    /// </summary>
    struct Fan
    {
        public int first, rimCount;
        public bool reverse;
        // The ring steps on the two sides of the face's ring; the same step twice at an end of the pipe.
        public int stepA, stepB;
        // The ring step whose solid the face bounds.
        public int solidStep;
        public int surface;
        public CsgSourceKind kind;
    }

    /// <summary>
    /// Writes the vertices of every surface of the pipe and lists the surfaces. With
    /// <paramref name="includeHidden"/> the faces that are not rendered and only close the pipe's Boolean
    /// solid are added too (the open ends and the arc edges of a pipe without a shell).
    /// </summary>
    void BuildSurfaces(in Shape shape, bool includeHidden, List<Vector3> verts, List<Vector3> normals,
        List<Grid> grids, List<Fan> fans)
    {
        Ring[] rings = shape.rings;
        int last = rings.Length - 1;
        int columns = shape.sides + 1;

        grids.Add(new Grid { first = verts.Count, rows = rings.Length, columns = columns, alongPath = true, surface = k_OuterWall });
        for (int i = 0; i <= last; i++)
            AddRingVertices(rings[i], shape.directions, rings[i].radius, 1f, default, verts, normals);

        if (shape.HasCavity)
        {
            grids.Add(new Grid
            {
                first = verts.Count, rows = shape.hollowLast - shape.hollowFirst + 1, columns = columns,
                flip = true, alongPath = true, step = shape.hollowFirst, surface = k_InnerWall,
            });
            for (int i = shape.hollowFirst; i <= shape.hollowLast; i++)
                AddRingVertices(rings[i], shape.directions, rings[i].innerRadius, -1f, default, verts, normals);
        }

        if (!shape.loop)
        {
            AddEndFace(shape, true, includeHidden, verts, normals, grids, fans);
            AddEndFace(shape, false, includeHidden, verts, normals, grids, fans);
        }

        // The inner side of a cap's wall, where the cavity ends.
        if (shape.HasCavity && shape.hollowFirst > 0)
            fans.Add(AddFan(rings[shape.hollowFirst], shape.directions, rings[shape.hollowFirst].innerRadius,
                rings[shape.hollowFirst].forward, false, shape.hollowFirst - 1, shape.hollowFirst, shape.hollowFirst - 1,
                k_StartCavityFace, CsgSourceKind.Visible, verts, normals));
        if (shape.HasCavity && shape.hollowLast < last)
            fans.Add(AddFan(rings[shape.hollowLast], shape.directions, rings[shape.hollowLast].innerRadius,
                -rings[shape.hollowLast].forward, true, shape.hollowLast - 1, shape.hollowLast, shape.hollowLast,
                k_EndCavityFace, CsgSourceKind.Visible, verts, normals));

        if (shape.closedArc) return;
        AddArcEdge(shape, false, includeHidden, verts, normals, grids);
        AddArcEdge(shape, true, includeHidden, verts, normals, grids);
    }

    /// <summary>
    /// The face at one end of the pipe. Where the cavity reaches the end it is the end of the wall, a ring
    /// of quads between the inner and the outer wall; else it is a disc over the whole cross-section.
    /// </summary>
    void AddEndFace(in Shape shape, bool isStart, bool includeHidden, List<Vector3> verts, List<Vector3> normals,
        List<Grid> grids, List<Fan> fans)
    {
        int last = shape.rings.Length - 1;
        int step = isStart ? 0 : last - 1;
        Ring ring = shape.rings[isStart ? 0 : last];
        Vector3 outward = isStart ? -ring.forward : ring.forward;
        int surface = isStart ? k_StartFace : k_EndFace;

        bool cavityReachesEnd = shape.HasCavity && (isStart ? shape.hollowFirst == 0 : shape.hollowLast == last);
        bool ringOfQuads = cavityReachesEnd || shape.SplitsDiscs;
        if (ringOfQuads)
        {
            grids.Add(new Grid { first = verts.Count, rows = 2, columns = shape.sides + 1, flip = !isStart, step = step, surface = surface });
            AddRingVertices(ring, shape.directions, ring.innerRadius, 0f, outward, verts, normals);
            AddRingVertices(ring, shape.directions, ring.radius, 0f, outward, verts, normals);
            if (cavityReachesEnd) return;
        }

        // The disc shows as a cap, and on any pipe with a shell (its end is then solid). On an open pipe
        // without a shell it only closes the Boolean solid.
        bool capped = isStart ? _startCap : _endCap;
        var kind = capped || _shellWidth > 0f ? CsgSourceKind.Visible : CsgSourceKind.Hidden;
        if (kind == CsgSourceKind.Hidden && !includeHidden) return;
        fans.Add(AddFan(ring, shape.directions, ringOfQuads ? ring.innerRadius : ring.radius, outward, isStart, step, step, step,
            surface, kind, verts, normals));
    }

    /// <summary>
    /// The flat faces along one long edge of an open arc. They reach from the outer wall to the inner wall
    /// where the pipe is hollow, and to the path itself where it is not.
    /// </summary>
    void AddArcEdge(in Shape shape, bool atArcEnd, bool includeHidden, List<Vector3> verts, List<Vector3> normals, List<Grid> grids)
    {
        int last = shape.rings.Length - 1;
        if (!shape.HasCavity)
        {
            // Without a shell the pipe is one surface, and this face only closes its Boolean solid.
            var kind = _shellWidth > 0f ? CsgSourceKind.Visible : CsgSourceKind.Hidden;
            if (kind == CsgSourceKind.Visible || includeHidden)
                grids.Add(AddArcEdgeRows(shape, atArcEnd, 0, last, true, false, kind, verts, normals));
            return;
        }
        // The wall of a cap is solid to the path; its rows carry the inner wall's radius too, so they
        // meet the rows of the hollow part vertex to vertex.
        if (shape.hollowFirst > 0)
            grids.Add(AddArcEdgeRows(shape, atArcEnd, 0, shape.hollowFirst, true, true, CsgSourceKind.Visible, verts, normals));
        grids.Add(AddArcEdgeRows(shape, atArcEnd, shape.hollowFirst, shape.hollowLast, false, true, CsgSourceKind.Visible, verts, normals));
        if (shape.hollowLast < last)
            grids.Add(AddArcEdgeRows(shape, atArcEnd, shape.hollowLast, last, true, true, CsgSourceKind.Visible, verts, normals));
    }

    static Grid AddArcEdgeRows(in Shape shape, bool atArcEnd, int firstRing, int lastRing, bool toPath, bool innerColumn,
        CsgSourceKind kind, List<Vector3> verts, List<Vector3> normals)
    {
        Vector2 direction = shape.directions[atArcEnd ? shape.sides : 0];
        var grid = new Grid
        {
            first = verts.Count, rows = lastRing - firstRing + 1, columns = 1 + (toPath ? 1 : 0) + (innerColumn ? 1 : 0),
            flip = atArcEnd, alongPath = true, step = firstRing,
            singleSide = true, side = atArcEnd ? shape.sides - 1 : 0,
            surface = atArcEnd ? k_ArcEndEdge : k_ArcStartEdge, kind = kind,
        };
        for (int i = firstRing; i <= lastRing; i++)
        {
            Ring ring = shape.rings[i];
            Vector3 radial = ring.right * direction.x + ring.up * direction.y;
            // The way the arc sweeps at this edge; the face at the arc's start looks against it.
            Vector3 sweep = ring.up * direction.x - ring.right * direction.y;
            Vector3 normal = atArcEnd ? sweep : -sweep;
            if (toPath) { verts.Add(ring.position); normals.Add(normal); }
            if (innerColumn) { verts.Add(ring.position + radial * ring.innerRadius); normals.Add(normal); }
            verts.Add(ring.position + radial * ring.radius);
            normals.Add(normal);
        }
        return grid;
    }

    /// <summary>
    /// Writes one vertex per side direction on a ring's circle of the given radius. The normals point along
    /// the radius times <paramref name="radialNormal"/> (1 = outward, -1 = inward), or all along
    /// <paramref name="flatNormal"/> when that is 0.
    /// </summary>
    static void AddRingVertices(in Ring ring, Vector2[] directions, float radius, float radialNormal, Vector3 flatNormal,
        List<Vector3> verts, List<Vector3> normals)
    {
        for (int side = 0; side < directions.Length; side++)
        {
            Vector3 offset = ring.right * directions[side].x + ring.up * directions[side].y;
            verts.Add(ring.position + offset * radius);
            normals.Add(radialNormal != 0f ? offset * radialNormal : flatNormal);
        }
    }

    /// <summary>
    /// Writes one flat disc (or sector, on an open arc) on a ring: a rim of its own, so the flat normal
    /// does not flatten a wall's radial ones, plus the fan center.
    /// </summary>
    static Fan AddFan(in Ring ring, Vector2[] directions, float radius, Vector3 normal, bool reverse, int stepA, int stepB,
        int solidStep, int surface, CsgSourceKind kind, List<Vector3> verts, List<Vector3> normals)
    {
        var fan = new Fan
        {
            first = verts.Count, rimCount = directions.Length, reverse = reverse,
            stepA = stepA, stepB = stepB, solidStep = solidStep, surface = surface, kind = kind,
        };
        AddRingVertices(ring, directions, radius, 0f, normal, verts, normals);
        verts.Add(ring.position);
        normals.Add(normal);
        return fan;
    }

    static void AddGridTriangles(in Grid grid, List<int> tris)
    {
        for (int row = 0; row + 1 < grid.rows; row++)
            for (int column = 0; column + 1 < grid.columns; column++)
            {
                GridCell(grid, row, column, out int a, out int b, out int c, out int d);
                tris.Add(a); tris.Add(grid.flip ? c : d); tris.Add(grid.flip ? d : c);
                tris.Add(a); tris.Add(grid.flip ? d : b); tris.Add(grid.flip ? b : d);
            }
    }

    /// <summary>Corners of a grid cell: a and b on its first row, c and d below them on the next.</summary>
    static void GridCell(in Grid grid, int row, int column, out int a, out int b, out int c, out int d)
    {
        a = grid.first + row * grid.columns + column;
        b = a + 1;
        c = a + grid.columns;
        d = c + 1;
    }

    static void AddFanTriangles(in Fan fan, List<int> tris)
    {
        int center = fan.first + fan.rimCount;
        for (int side = 0; side + 1 < fan.rimCount; side++)
        {
            int a = fan.first + side, b = a + 1;
            tris.Add(center);
            tris.Add(fan.reverse ? b : a);
            tris.Add(fan.reverse ? a : b);
        }
    }

    /// <summary>
    /// Appends a copy of the geometry written so far: same positions, negated normals, reversed winding,
    /// so the pipe also renders from the inside. The copy needs its own vertices to carry the normals.
    /// </summary>
    static void AddInwardCopy(List<Vector3> verts, List<Vector3> normals, List<int> tris)
    {
        int vertCount = verts.Count, indexCount = tris.Count;
        for (int i = 0; i < vertCount; i++)
        {
            verts.Add(verts[i]);
            normals.Add(-normals[i]);
        }
        for (int i = 0; i < indexCount; i += 3)
        {
            tris.Add(tris[i] + vertCount);
            tris.Add(tris[i + 2] + vertCount);
            tris.Add(tris[i + 1] + vertCount);
        }
    }
}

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
        public float param; // segment index + fraction of that segment's length
        public float arcLen; // local path length from the path's start; the V texture coordinate runs on it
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
        // The end has a cap. False at an end that faces a gap, which is an open end whatever the caps are.
        public bool startCapped, endCapped;
        // Added to the ids of this shape's cells in the Boolean solid: each piece of a pipe with gaps has ids of its own.
        public int firstCell;
        // Multipliers and offsets of the U and the V texture coordinate.
        public Vector2 uvScale, uvOffset;
        // Scale on the path length that makes V repeat a whole number of times round a closed path; 1 on an open one.
        public float uvLoopFit;

        public bool HasCavity => hollowLast > hollowFirst;

        /// <summary>
        /// Texture coordinate on a wall: U spans 0-1 round the covered arc, V repeats by path length. U runs
        /// against the side order on the outer wall and with it on the inner wall, so the texture is not
        /// mirrored on the side either wall is seen from.
        /// </summary>
        public readonly Vector2 WallUv(in Ring ring, int side, bool outerWall)
        {
            float around = side / (float)sides;
            return Uv(outerWall ? 1f - around : around, ring.arcLen * uvLoopFit);
        }

        /// <summary>
        /// Texture coordinate on a flat face at a ring, for a point <paramref name="across"/> the
        /// cross-section from the path (x along the ring's right, y along its up): U spans 0-1 across the
        /// outer wall's diameter, left to right seen from the side <paramref name="normal"/> points to, and
        /// V is the height above the outer wall's lowest point.
        /// </summary>
        public readonly Vector2 FlatFaceUv(in Ring ring, Vector2 across, Vector3 normal)
        {
            float u = ring.radius > 1e-6f ? 0.5f + across.x / (2f * ring.radius) : 0.5f;
            // A face that looks along the path is seen with the ring's right on the left.
            bool mirrored = Vector3.Dot(normal, ring.forward) > 0f;
            return Uv(mirrored ? 1f - u : u, across.y + ring.radius);
        }

        /// <summary>
        /// Texture coordinate on a long edge of an open arc, <paramref name="distance"/> from the path: U
        /// spans 0-1 from the path to the outer wall, V repeats by path length. U runs the other way on the
        /// edge at the arc's start, so the texture is not mirrored on either edge.
        /// </summary>
        public readonly Vector2 ArcEdgeUv(in Ring ring, float distance, bool atArcEnd)
        {
            float u = ring.radius > 1e-6f ? distance / ring.radius : 0f;
            return Uv(atArcEnd ? u : 1f - u, ring.arcLen * uvLoopFit);
        }

        readonly Vector2 Uv(float u, float v) => new Vector2(u * uvScale.x + uvOffset.x, v * uvScale.y + uvOffset.y);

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
            startCapped = _startCap,
            endCapped = _endCap,
            uvScale = new Vector2(_uvUMultiplier, _uvVMultiplier),
            uvOffset = new Vector2(_uvUOffset, _uvVOffset),
            uvLoopFit = 1f,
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
                param = s.param,
                arcLen = s.arcLen,
            };
        }
        if (shape.loop)
        {
            CloseLoopRings(shape.rings);
            Ring[] rings = shape.rings;
            shape.uvLoopFit = GreySplineMath.UvLoopFit((rings[rings.Length - 1].arcLen - rings[0].arcLen) * _uvVMultiplier);
        }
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
        // The last ring keeps its own path parameter and path length, the path's end.
        float lastParam = rings[last].param, lastArcLen = rings[last].arcLen;
        rings[last] = rings[0];
        rings[last].param = lastParam;
        rings[last].arcLen = lastArcLen;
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
                param    = Mathf.Lerp(a.param, b.param, t),
                arcLen   = Mathf.Lerp(a.arcLen, b.arcLen, t),
            });
            return i + 1;
        }
        return samples.Count - 1;
    }

    // ─── Gaps ───────────────────────────────────────────────────

    /// <summary>
    /// The shapes the mesh and the Boolean solid are built from: the whole pipe, or with gaps one shape per
    /// stretch between them. A stretch keeps the rings the whole pipe has there, with a ring added where a
    /// gap begins or ends, so nothing outside a gap moves. Its end at a gap is an open end.
    /// </summary>
    void BuildPieces(float density, List<Shape> pieces)
    {
        Shape whole = BuildShape(density);
        if (!HasGaps)
        {
            pieces.Add(whole);
            return;
        }
        using var stretchesScope = ListPool<GreyPathGaps.Stretch>.Get(out var stretches);
        bool joinsAtFirstVertex = GreyPathGaps.CollectStretches(_gaps, SegmentCount, IsClosed, stretches);
        float max = SegmentCount;
        bool hasFirst = false, hasLast = false;
        foreach (var stretch in stretches)
        {
            // Legitimate filter: a stretch too short for a ring step has no mesh.
            if (!TryCutPiece(whole, stretch, out Shape piece)) continue;
            pieces.Add(piece);
            hasFirst |= stretch.start <= 0f;
            hasLast |= stretch.end >= max;
        }
        if (joinsAtFirstVertex && hasFirst && hasLast && pieces.Count >= 2)
            JoinPiecesAtLoopSeam(pieces, whole.rings[whole.rings.Length - 1].arcLen - whole.rings[0].arcLen);

        int firstCell = 0;
        for (int i = 0; i < pieces.Count; i++)
        {
            Shape piece = pieces[i];
            piece.firstCell = firstCell;
            firstCell += (piece.rings.Length - 1) * piece.sides;
            pieces[i] = piece;
        }
    }

    /// <summary>The part of the whole pipe's shape over one stretch of its path. False when the stretch holds no ring step.</summary>
    static bool TryCutPiece(in Shape whole, GreyPathGaps.Stretch stretch, out Shape piece)
    {
        piece = default;
        Ring[] rings = whole.rings;
        float from = RingPlaceAt(rings, stretch.start), to = RingPlaceAt(rings, stretch.end);
        if (to <= from) return false;

        using var cutScope = ListPool<Ring>.Get(out var cut);
        // Where each ring of the piece lies on the whole pipe, in ring steps: the cavity's range is given in those.
        using var placesScope = ListPool<float>.Get(out var places);
        int firstWhole = Mathf.CeilToInt(from), lastWhole = Mathf.FloorToInt(to);
        if (from < firstWhole)
        {
            cut.Add(RingBetween(rings[firstWhole - 1], rings[firstWhole], from - (firstWhole - 1), stretch.start));
            places.Add(from);
        }
        for (int i = firstWhole; i <= lastWhole; i++)
        {
            cut.Add(rings[i]);
            places.Add(i);
        }
        if (to > lastWhole)
        {
            cut.Add(RingBetween(rings[lastWhole], rings[lastWhole + 1], to - lastWhole, stretch.end));
            places.Add(to);
        }
        if (cut.Count < 2) return false;

        int hollowFirst = 0, hollowLast = -1;
        if (whole.HasCavity)
        {
            hollowFirst = cut.Count;
            for (int i = 0; i < cut.Count; i++)
            {
                if (places[i] < whole.hollowFirst || places[i] > whole.hollowLast) continue;
                hollowFirst = Mathf.Min(hollowFirst, i);
                hollowLast = i;
            }
            // The stretch lies in the wall of a cap.
            if (hollowLast <= hollowFirst)
            {
                hollowFirst = 0;
                hollowLast = -1;
            }
        }

        piece = whole;
        piece.rings = cut.ToArray();
        piece.hollowFirst = hollowFirst;
        piece.hollowLast = hollowLast;
        piece.loop = false;
        // A closed pipe has no caps: every end of a piece of it faces a gap.
        piece.startCapped = whole.startCapped && !whole.loop && !stretch.startsAtGap;
        piece.endCapped = whole.endCapped && !whole.loop && !stretch.endsAtGap;
        return true;
    }

    /// <summary>
    /// Where a path parameter lies on the rings, in ring steps: a ring's index plus the fraction of the step
    /// after it. A spot within <see cref="k_RingMergeFraction"/> of a ring is that ring, so no piece gets a
    /// ring step of almost no length.
    /// </summary>
    static float RingPlaceAt(Ring[] rings, float param)
    {
        int last = rings.Length - 1;
        if (param <= rings[0].param) return 0f;
        for (int i = 0; i < last; i++)
        {
            float a = rings[i].param, b = rings[i + 1].param;
            if (param > b) continue;
            float t = b - a > 1e-6f ? (param - a) / (b - a) : 1f;
            if (t < k_RingMergeFraction) return i;
            return t > 1f - k_RingMergeFraction ? i + 1 : i + t;
        }
        return last;
    }

    /// <summary>A ring on the wall between two rings next to each other, at a fraction of the step between them.</summary>
    static Ring RingBetween(in Ring a, in Ring b, float t, float param)
    {
        Vector3 forward = Vector3.Slerp(a.forward, b.forward, t).normalized;
        Vector3 right = Vector3.Slerp(a.right, b.right, t);
        right = (right - Vector3.Dot(right, forward) * forward).normalized;
        return new Ring
        {
            position = Vector3.Lerp(a.position, b.position, t),
            forward = forward,
            right = right,
            up = Vector3.Cross(forward, right).normalized,
            radius = Mathf.Lerp(a.radius, b.radius, t),
            innerRadius = Mathf.Lerp(a.innerRadius, b.innerRadius, t),
            param = param,
            arcLen = Mathf.Lerp(a.arcLen, b.arcLen, t),
        };
    }

    /// <summary>
    /// Joins a closed pipe's last piece (which ends on the first vertex) and its first piece (which starts
    /// there) into one, in path order. The last piece's path lengths go one loop length down, so the texture
    /// runs on across the first vertex.
    /// </summary>
    static void JoinPiecesAtLoopSeam(List<Shape> pieces, float loopLength)
    {
        Shape first = pieces[0], last = pieces[pieces.Count - 1];
        var rings = new Ring[last.rings.Length + first.rings.Length - 1];
        Array.Copy(last.rings, rings, last.rings.Length);
        for (int i = 0; i < last.rings.Length; i++) rings[i].arcLen -= loopLength;
        // The first piece's first ring is the last piece's last ring.
        Array.Copy(first.rings, 1, rings, last.rings.Length, first.rings.Length - 1);
        Shape joined = last;
        joined.rings = rings;
        joined.endCapped = first.endCapped;
        // A closed pipe has no caps, so its cavity runs through both pieces.
        if (last.HasCavity && first.HasCavity) joined.hollowLast = last.rings.Length - 1 + first.hollowLast;
        else
        {
            joined.hollowFirst = 0;
            joined.hollowLast = -1;
        }
        pieces[0] = joined;
        pieces.RemoveAt(pieces.Count - 1);
    }

    public void GetGapPathWorld(List<GreyPathGaps.PathPoint> result)
    {
        result.Clear();
        // Legitimate filter: a pipe without a path has nothing to pick or draw.
        if (_vertices == null || _vertices.Count < 2) return;
        Shape shape = BuildShape(ComputeEffectiveDensity());
        foreach (Ring ring in shape.rings)
        {
            Vector3 position = transform.TransformPoint(ring.position);
            result.Add(new GreyPathGaps.PathPoint
            {
                param      = ring.param,
                position   = position,
                halfAcross = transform.TransformVector(ring.right * ring.radius),
                center     = position,
                tangent    = transform.TransformDirection(ring.forward),
            });
        }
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
    void BuildSurfaces(in Shape shape, bool includeHidden, List<Vector3> verts, List<Vector3> normals, List<Vector2> uvs,
        List<Grid> grids, List<Fan> fans)
    {
        Ring[] rings = shape.rings;
        int last = rings.Length - 1;
        int columns = shape.sides + 1;

        grids.Add(new Grid { first = verts.Count, rows = rings.Length, columns = columns, alongPath = true, surface = k_OuterWall });
        for (int i = 0; i <= last; i++)
            AddRingVertices(shape, rings[i], rings[i].radius, 1f, default, verts, normals, uvs);

        if (shape.HasCavity)
        {
            grids.Add(new Grid
            {
                first = verts.Count, rows = shape.hollowLast - shape.hollowFirst + 1, columns = columns,
                flip = true, alongPath = true, step = shape.hollowFirst, surface = k_InnerWall,
            });
            for (int i = shape.hollowFirst; i <= shape.hollowLast; i++)
                AddRingVertices(shape, rings[i], rings[i].innerRadius, -1f, default, verts, normals, uvs);
        }

        if (!shape.loop)
        {
            AddEndFace(shape, true, includeHidden, verts, normals, uvs, grids, fans);
            AddEndFace(shape, false, includeHidden, verts, normals, uvs, grids, fans);
        }

        // The inner side of a cap's wall, where the cavity ends.
        if (shape.HasCavity && shape.hollowFirst > 0)
            fans.Add(AddFan(shape, rings[shape.hollowFirst], rings[shape.hollowFirst].innerRadius,
                rings[shape.hollowFirst].forward, false, shape.hollowFirst - 1, shape.hollowFirst, shape.hollowFirst - 1,
                k_StartCavityFace, CsgSourceKind.Visible, verts, normals, uvs));
        if (shape.HasCavity && shape.hollowLast < last)
            fans.Add(AddFan(shape, rings[shape.hollowLast], rings[shape.hollowLast].innerRadius,
                -rings[shape.hollowLast].forward, true, shape.hollowLast - 1, shape.hollowLast, shape.hollowLast,
                k_EndCavityFace, CsgSourceKind.Visible, verts, normals, uvs));

        if (shape.closedArc) return;
        AddArcEdge(shape, false, includeHidden, verts, normals, uvs, grids);
        AddArcEdge(shape, true, includeHidden, verts, normals, uvs, grids);
    }

    /// <summary>
    /// The face at one end of the pipe. Where the cavity reaches the end it is the end of the wall, a ring
    /// of quads between the inner and the outer wall; else it is a disc over the whole cross-section.
    /// </summary>
    void AddEndFace(in Shape shape, bool isStart, bool includeHidden, List<Vector3> verts, List<Vector3> normals,
        List<Vector2> uvs, List<Grid> grids, List<Fan> fans)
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
            AddRingVertices(shape, ring, ring.innerRadius, 0f, outward, verts, normals, uvs);
            AddRingVertices(shape, ring, ring.radius, 0f, outward, verts, normals, uvs);
            if (cavityReachesEnd) return;
        }

        // The disc shows as a cap, and on any pipe with a shell (its end is then solid). On an open pipe
        // without a shell it only closes the Boolean solid.
        bool capped = isStart ? shape.startCapped : shape.endCapped;
        var kind = capped || _shellWidth > 0f ? CsgSourceKind.Visible : CsgSourceKind.Hidden;
        if (kind == CsgSourceKind.Hidden && !includeHidden) return;
        fans.Add(AddFan(shape, ring, ringOfQuads ? ring.innerRadius : ring.radius, outward, isStart, step, step, step,
            surface, kind, verts, normals, uvs));
    }

    /// <summary>
    /// The flat faces along one long edge of an open arc. They reach from the outer wall to the inner wall
    /// where the pipe is hollow, and to the path itself where it is not.
    /// </summary>
    void AddArcEdge(in Shape shape, bool atArcEnd, bool includeHidden, List<Vector3> verts, List<Vector3> normals,
        List<Vector2> uvs, List<Grid> grids)
    {
        int last = shape.rings.Length - 1;
        if (!shape.HasCavity)
        {
            // Without a shell the pipe is one surface, and this face only closes its Boolean solid.
            var kind = _shellWidth > 0f ? CsgSourceKind.Visible : CsgSourceKind.Hidden;
            if (kind == CsgSourceKind.Visible || includeHidden)
                grids.Add(AddArcEdgeRows(shape, atArcEnd, 0, last, true, false, kind, verts, normals, uvs));
            return;
        }
        // The wall of a cap is solid to the path; its rows carry the inner wall's radius too, so they
        // meet the rows of the hollow part vertex to vertex.
        if (shape.hollowFirst > 0)
            grids.Add(AddArcEdgeRows(shape, atArcEnd, 0, shape.hollowFirst, true, true, CsgSourceKind.Visible, verts, normals, uvs));
        grids.Add(AddArcEdgeRows(shape, atArcEnd, shape.hollowFirst, shape.hollowLast, false, true, CsgSourceKind.Visible, verts, normals, uvs));
        if (shape.hollowLast < last)
            grids.Add(AddArcEdgeRows(shape, atArcEnd, shape.hollowLast, last, true, true, CsgSourceKind.Visible, verts, normals, uvs));
    }

    static Grid AddArcEdgeRows(in Shape shape, bool atArcEnd, int firstRing, int lastRing, bool toPath, bool innerColumn,
        CsgSourceKind kind, List<Vector3> verts, List<Vector3> normals, List<Vector2> uvs)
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
            if (toPath)
            {
                verts.Add(ring.position);
                normals.Add(normal);
                uvs.Add(shape.ArcEdgeUv(ring, 0f, atArcEnd));
            }
            if (innerColumn)
            {
                verts.Add(ring.position + radial * ring.innerRadius);
                normals.Add(normal);
                uvs.Add(shape.ArcEdgeUv(ring, ring.innerRadius, atArcEnd));
            }
            verts.Add(ring.position + radial * ring.radius);
            normals.Add(normal);
            uvs.Add(shape.ArcEdgeUv(ring, ring.radius, atArcEnd));
        }
        return grid;
    }

    /// <summary>
    /// Writes one vertex per side direction on a ring's circle of the given radius. The normals point along
    /// the radius times <paramref name="radialNormal"/> (1 = outward, -1 = inward), or all along
    /// <paramref name="flatNormal"/> when that is 0. The texture coordinates are a wall's with radial
    /// normals and a flat face's with a flat normal.
    /// </summary>
    static void AddRingVertices(in Shape shape, in Ring ring, float radius, float radialNormal, Vector3 flatNormal,
        List<Vector3> verts, List<Vector3> normals, List<Vector2> uvs)
    {
        Vector2[] directions = shape.directions;
        for (int side = 0; side < directions.Length; side++)
        {
            Vector3 offset = ring.right * directions[side].x + ring.up * directions[side].y;
            verts.Add(ring.position + offset * radius);
            normals.Add(radialNormal != 0f ? offset * radialNormal : flatNormal);
            uvs.Add(radialNormal != 0f ? shape.WallUv(ring, side, radialNormal > 0f)
                : shape.FlatFaceUv(ring, directions[side] * radius, flatNormal));
        }
    }

    /// <summary>
    /// Writes one flat disc (or sector, on an open arc) on a ring: a rim of its own, so the flat normal
    /// does not flatten a wall's radial ones, plus the fan center.
    /// </summary>
    static Fan AddFan(in Shape shape, in Ring ring, float radius, Vector3 normal, bool reverse, int stepA, int stepB,
        int solidStep, int surface, CsgSourceKind kind, List<Vector3> verts, List<Vector3> normals, List<Vector2> uvs)
    {
        var fan = new Fan
        {
            first = verts.Count, rimCount = shape.directions.Length, reverse = reverse,
            stepA = stepA, stepB = stepB, solidStep = solidStep, surface = surface, kind = kind,
        };
        AddRingVertices(shape, ring, radius, 0f, normal, verts, normals, uvs);
        verts.Add(ring.position);
        normals.Add(normal);
        uvs.Add(shape.FlatFaceUv(ring, Vector2.zero, normal));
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
    /// Appends a copy of the geometry written so far: same positions and texture coordinates, negated
    /// normals, reversed winding, so the pipe also renders from the inside. The copy needs its own vertices
    /// to carry the normals.
    /// </summary>
    static void AddInwardCopy(List<Vector3> verts, List<Vector3> normals, List<Vector2> uvs, List<int> tris)
    {
        int vertCount = verts.Count, indexCount = tris.Count;
        for (int i = 0; i < vertCount; i++)
        {
            verts.Add(verts[i]);
            normals.Add(-normals[i]);
            uvs.Add(uvs[i]);
        }
        for (int i = 0; i < indexCount; i += 3)
        {
            tris.Add(tris[i] + vertCount);
            tris.Add(tris[i + 2] + vertCount);
            tris.Add(tris[i + 1] + vertCount);
        }
    }
}

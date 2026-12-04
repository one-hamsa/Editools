using System;
using System.Collections.Generic;
using UnityEngine;

public partial class Greyroad
{
    // ─── Path parameter queries ─────────────────────────────────

    const int k_PathLutSteps = 32;

    /// <summary>Path parameter (segment index + fraction of that segment's length) of a Bezier parameter on a segment.</summary>
    public float PathParamFromBezier(int segment, float t)
    {
        Span<float> lengths = stackalloc float[k_PathLutSteps + 1];
        float total = SegmentLengthTable(segment, lengths);
        if (total < 1e-6f) return segment;
        float k = Mathf.Clamp01(t) * k_PathLutSteps;
        int i = Mathf.Min(Mathf.FloorToInt(k), k_PathLutSteps - 1);
        return segment + Mathf.Lerp(lengths[i], lengths[i + 1], k - i) / total;
    }

    /// <summary>Local position on the spline at a path parameter (segment index + fraction of that segment's length).</summary>
    public Vector3 GetPathPointLocal(float param)
    {
        int segment = Mathf.Clamp(Mathf.FloorToInt(param), 0, SegmentCount - 1);
        Span<float> lengths = stackalloc float[k_PathLutSteps + 1];
        float target = Mathf.Clamp01(param - segment) * SegmentLengthTable(segment, lengths);
        float t = 1f;
        for (int i = 1; i <= k_PathLutSteps; i++)
        {
            if (lengths[i] < target) continue;
            float span = lengths[i] - lengths[i - 1];
            t = (i - 1 + (span > 1e-6f ? (target - lengths[i - 1]) / span : 0f)) / k_PathLutSteps;
            break;
        }
        GetSegmentControlPoints(segment, out Vector3 p0, out Vector3 p1, out Vector3 p2, out Vector3 p3);
        return GreySplineMath.Bezier(p0, p1, p2, p3, t);
    }

    /// <summary>
    /// Local top-centre position, unit tangent, surface up and cross-section right of the road's mesh at
    /// a path parameter (see <see cref="GetSurfaceFrameLocal"/>). False when the road has no path to sample.
    /// </summary>
    public bool GetPathFrameLocal(float param, out Vector3 position, out Vector3 tangent, out Vector3 up, out Vector3 right)
        => GetSurfaceFrameLocal(param, 0f, out position, out tangent, out up, out right);

    /// <summary>
    /// Local point on the top face of the road's mesh at a path parameter, <paramref name="offset"/> local
    /// units along the cross-section right from the centre, with the mesh's unit tangent, the face's up and
    /// the cross-section right there. The box shape is used; corner offsets are not. False when the road
    /// has no path to sample.
    /// </summary>
    public bool GetSurfaceFrameLocal(float param, float offset, out Vector3 point, out Vector3 tangent, out Vector3 up, out Vector3 right)
    {
        RingFrame[] frames = BuildMeshFrames(ComputeEffectiveDensity());
        if (frames.Length == 0)
        {
            point = tangent = up = right = default;
            return false;
        }
        if (frames.Length == 1)
        {
            point = frames[0].position + frames[0].right * offset;
            tangent = frames[0].tangent;
            up = frames[0].up;
            right = frames[0].right;
            return true;
        }

        // A ledge across a closed source's first vertex has the path parameters after that vertex one loop higher.
        if (IsLedge && _ledgeSource.IsClosed)
        {
            float loop = _ledgeSource.SegmentCount, first = frames[0].param, last = frames[frames.Length - 1].param;
            if (param < first && param + loop <= last + k_LoopRangeTolerance) param += loop;
            else if (param > last && param - loop >= first - k_LoopRangeTolerance) param -= loop;
        }

        // The mesh is straight between two rings, so the point is blended from the rings around the
        // parameter rather than taken from the spline, which bulges away from that strip.
        int next = 1;
        while (next < frames.Length - 1 && frames[next].param < param) next++;
        RingFrame a = frames[next - 1], b = frames[next];
        float span = b.param - a.param;
        float t = span > 1e-6f ? Mathf.Clamp01((param - a.param) / span) : 0f;
        Vector3 pointA = a.position + a.right * offset, pointB = b.position + b.right * offset;
        point = Vector3.Lerp(pointA, pointB, t);
        right = Vector3.Lerp(a.right, b.right, t).normalized;
        tangent = pointB - pointA;
        if (tangent.sqrMagnitude < 1e-12f) tangent = Vector3.Lerp(a.tangent, b.tangent, t);
        tangent.Normalize();
        up = Vector3.Cross(tangent, right);
        if (up.sqrMagnitude < 1e-12f) up = Vector3.Lerp(a.up, b.up, t);
        up.Normalize();
        return true;
    }

    /// <summary>Cumulative local length at evenly spaced Bezier parameters of a segment; returns the segment length.</summary>
    float SegmentLengthTable(int segment, Span<float> lengths)
    {
        GetSegmentControlPoints(segment, out Vector3 p0, out Vector3 p1, out Vector3 p2, out Vector3 p3);
        int last = lengths.Length - 1;
        Vector3 previous = p0;
        lengths[0] = 0f;
        for (int i = 1; i <= last; i++)
        {
            Vector3 point = GreySplineMath.Bezier(p0, p1, p2, p3, i / (float)last);
            lengths[i] = lengths[i - 1] + Vector3.Distance(previous, point);
            previous = point;
        }
        return lengths[last];
    }

    // ─── Main Axis & Frame ──────────────────────────────────────

    public Vector3 MainAxisLocal
    {
        get
        {
            if (_vertices == null || _vertices.Count < 2)
                return Vector3.forward;
            Vector3 dir = _vertices[_vertices.Count - 1].position - _vertices[0].position;
            return dir.sqrMagnitude > 0.0001f ? dir.normalized : Vector3.forward;
        }
    }

    public Vector3 MainAxisWorld => transform.TransformDirection(MainAxisLocal);

    public Vector3 GetVertexHandleDirLocal(int index)
        => _vertices[index].handleRotation * Vector3.forward;

    public Vector3 GetVertexHandleDirWorld(int index)
        => transform.TransformDirection(GetVertexHandleDirLocal(index));

    // ─── World-space accessors ──────────────────────────────────

    public Vector3 GetWorldVertexPosition(int index)
        => transform.TransformPoint(_vertices[index].position);

    public void GetWorldVertexPositions(Vector3[] dst)
    {
        for (int i = 0; i < _vertices.Count && i < dst.Length; i++)
            dst[i] = transform.TransformPoint(_vertices[i].position);
    }

    // ─── Handle helpers ─────────────────────────────────────────

    public void ResetVertexHandle(int index)
    {
        Vector3 point = _vertices[index].position;
        int count = _vertices.Count;
        bool closed = IsClosed;
        Vector3 before = index > 0 || closed ? _vertices[(index + count - 1) % count].position : point;
        Vector3 after = index + 1 < count || closed ? _vertices[(index + 1) % count].position : point;
        GreySplineMath.AdaptiveHandle(before, point, after, out Vector3 direction,
            out float length);
        SetVertexHandleDirLocal(index, direction);
        var v = _vertices[index];
        v.handleLength = length;
        _vertices[index] = v;
    }

    public void SetVertexHandleLength(int index, float length)
    {
        var v = _vertices[index];
        v.handleLength = length;
        _vertices[index] = v;
    }

    public void SetVertexHandleDirLocal(int index, Vector3 localDir)
    {
        if (localDir.sqrMagnitude < 0.0001f) return;
        var v = _vertices[index];
        v.handleRotation = Quaternion.LookRotation(localDir.normalized, Vector3.up);
        _vertices[index] = v;
    }

    // ─── Banking helpers ────────────────────────────────────────

    public float GetVertexBankingAngle(int index) => _vertices[index].bankingAngle;

    public void SetVertexBankingAngle(int index, float radians)
    {
        var v = _vertices[index];
        v.bankingAngle = radians;
        _vertices[index] = v;
    }

    public void ResetVertexBanking(int index) => SetVertexBankingAngle(index, 0f);

    // ─── Width helpers ──────────────────────────────────────────

    /// <summary>Smallest width multiplier a vertex can be set to.</summary>
    public const float MinVertexWidthMultiplier = 0.01f;

    public float GetVertexWidthMultiplier(int index) => _vertices[index].widthMultiplier;

    public void SetVertexWidthMultiplier(int index, float multiplier)
    {
        var v = _vertices[index];
        v.widthMultiplier = Mathf.Max(MinVertexWidthMultiplier, multiplier);
        _vertices[index] = v;
    }

    public float GetVertexSideOffset(int index) => _vertices[index].sideOffset;

    public void SetVertexSideOffset(int index, float offset)
    {
        var v = _vertices[index];
        v.sideOffset = offset;
        _vertices[index] = v;
    }

    /// <summary>Sets a vertex back to the base width, centred on the spline.</summary>
    public void ResetVertexWidth(int index)
    {
        SetVertexWidthMultiplier(index, 1f);
        SetVertexSideOffset(index, 0f);
    }

    /// <summary>
    /// World-space position of a Banking handle endpoint at a vertex. The two banking handles
    /// at each vertex sit perpendicular to the spline tangent, are tilted by the vertex's
    /// bankingAngle, and sit on the cross-section's two width edges.
    /// </summary>
    public Vector3 GetBankingHandleWorld(int index, int side)
    {
        if (_vertices == null || index < 0 || index >= _vertices.Count) return Vector3.zero;
        Vector3 vertexWorld = GetWorldVertexPosition(index);
        ComputeBankingHandleAxisWorld(index, out _, out Vector3 rightWorld);
        float halfW = _baseWidth * Mathf.Max(0.001f, _vertices[index].widthMultiplier) * 0.5f;
        float centre = _baseWidth * _vertices[index].sideOffset;
        Vector3 localRight = transform.InverseTransformVector(rightWorld);
        float scale = localRight.magnitude > 1e-6f ? 1f / localRight.magnitude : 1f;
        return vertexWorld + rightWorld * ((centre + halfW * (side >= 0 ? 1f : -1f)) * scale);
    }

    /// <summary>
    /// Computes world-space banking up & right axes at a vertex — the cross-section's local
    /// frame after Banking is applied. up is along the box's "height" direction (normally
    /// world-up at banking 0), right is along the box's "width" direction.
    /// </summary>
    public void ComputeBankingHandleAxisWorld(int index, out Vector3 upWorld, out Vector3 rightWorld)
    {
        Vector3 tangentLocal;
        // On a closed road every vertex has a segment on both sides.
        bool closed = IsClosed;
        if (_vertices.Count < 2) tangentLocal = Vector3.forward;
        else if (index == 0 && !closed)
        {
            GetSegmentControlPoints(0, out Vector3 p0, out Vector3 p1, out Vector3 p2, out Vector3 p3);
            tangentLocal = GreySplineMath.BezierTangent(p0, p1, p2, p3, 0f);
        }
        else if (index == _vertices.Count - 1 && !closed)
        {
            GetSegmentControlPoints(index - 1, out Vector3 p0, out Vector3 p1, out Vector3 p2, out Vector3 p3);
            tangentLocal = GreySplineMath.BezierTangent(p0, p1, p2, p3, 1f);
        }
        else
        {
            int before = (index + _vertices.Count - 1) % _vertices.Count;
            GetSegmentControlPoints(before, out Vector3 a0, out Vector3 a1, out Vector3 a2, out Vector3 a3);
            GetSegmentControlPoints(index,     out Vector3 b0, out Vector3 b1, out Vector3 b2, out Vector3 b3);
            tangentLocal = (GreySplineMath.BezierTangent(a0, a1, a2, a3, 1f)
                          + GreySplineMath.BezierTangent(b0, b1, b2, b3, 0f)).normalized;
        }

        if (tangentLocal.sqrMagnitude < 1e-8f)
            tangentLocal = _vertices[Mathf.Min(index + 1, _vertices.Count - 1)].position
                         - _vertices[Mathf.Max(0, index - 1)].position;
        Vector3 refUp = transform.InverseTransformDirection(Vector3.up).normalized;
        ReferenceFrame(tangentLocal, refUp, out Vector3 right, out Vector3 up);
        Vector3 forward = Vector3.Cross(right, up).normalized;
        Quaternion bank = Quaternion.AngleAxis(_vertices[index].bankingAngle * Mathf.Rad2Deg, forward);
        rightWorld = transform.TransformVector(bank * right).normalized;
        upWorld = transform.TransformVector(bank * up).normalized;
    }

    static void ReferenceFrame(Vector3 tangent, Vector3 refUp, out Vector3 right, out Vector3 up)
    {
        Vector3 forward = tangent.sqrMagnitude > 1e-8f ? tangent.normalized : Vector3.forward;
        right = Vector3.Cross(refUp, forward);
        if (right.sqrMagnitude < 1e-8f)
            right = Vector3.Cross(Mathf.Abs(forward.x) < 0.9f ? Vector3.right : Vector3.forward, forward);
        right.Normalize();
        up = Vector3.Cross(forward, right).normalized;
    }

    // ─── Pivot recenter ─────────────────────────────────────────

    public void RecenterPivot()
    {
        if (_vertices == null || _vertices.Count < 2) return;

        var worldPositions  = new Vector3[_vertices.Count];
        var worldHandleDirs = new Vector3[_vertices.Count];
        for (int i = 0; i < _vertices.Count; i++)
        {
            worldPositions[i]  = transform.TransformPoint(_vertices[i].position);
            worldHandleDirs[i] = transform.TransformVector(GetVertexHandleDirLocal(i));
        }

        Vector3 newWorldPivot = Vector3.zero;
        for (int i = 0; i < _vertices.Count; i++)
            newWorldPivot += worldPositions[i];
        newWorldPivot /= _vertices.Count;

        Vector3 worldMainAxis = (worldPositions[worldPositions.Length - 1] - worldPositions[0]);
        if (worldMainAxis.sqrMagnitude < 0.0001f) return;
        worldMainAxis.Normalize();

        Vector3 worldUp = Vector3.up;
        if (Mathf.Abs(Vector3.Dot(worldMainAxis, worldUp)) > 0.99f)
            worldUp = Vector3.right;
        Quaternion newWorldRot = Quaternion.LookRotation(worldMainAxis, worldUp);

        Vector3 localPivot = transform.InverseTransformPoint(newWorldPivot);
        Quaternion localRotation = Quaternion.Inverse(transform.rotation) * newWorldRot;
        transform.position = newWorldPivot;
        transform.rotation = newWorldRot;

        // The roads sharing this spline get the remapped vertices on the next rebuild. Their pivots take
        // the same change in their own local space, so their geometry stays put as well.
        foreach (var road in _sharedSplineRoads)
        {
            // Legitimate filter: a deleted road stays in the list until the next rebuild drops it.
            if (road == null || road == this) continue;
            Transform shared = road.transform;
            shared.SetPositionAndRotation(shared.TransformPoint(localPivot), shared.rotation * localRotation);
        }

        for (int i = 0; i < _vertices.Count; i++)
        {
            var v = _vertices[i];
            v.position = transform.InverseTransformPoint(worldPositions[i]);
            _vertices[i] = v;
        }

        for (int i = 0; i < _vertices.Count; i++)
        {
            Vector3 localHandle = transform.InverseTransformVector(worldHandleDirs[i]);
            Vector3 localDir = localHandle.normalized;
            if (localDir.sqrMagnitude < 0.0001f) continue;
            var v = _vertices[i];
            v.handleLength *= localHandle.magnitude;
            v.handleRotation = Quaternion.LookRotation(localDir, Vector3.up);
            _vertices[i] = v;
        }
    }

    // ─── Vertex manipulation ────────────────────────────────────

    public void InsertVertex(int segmentIndex, float t)
    {
        if (segmentIndex < 0 || segmentIndex >= SegmentCount) return;
        if (t <= 0.0001f || t >= 0.9999f) return; // An endpoint already has a vertex.

        var a = _vertices[segmentIndex];
        var b = PathVertex(segmentIndex + 1);
        GetSegmentControlPoints(segmentIndex, out Vector3 p0, out Vector3 p1, out Vector3 p2, out Vector3 p3);
        GreySplineMath.FitInsertedHandle(p0, p1, p2, p3, t,
            out Vector3 position, out Vector3 direction, out float length);
        Vector3 localDirection = direction;

        _vertices.Insert(segmentIndex + 1, new RoadVertex
        {
            position = position,
            handleRotation = Quaternion.LookRotation(localDirection.normalized, Vector3.up),
            handleLength = length,
            widthMultiplier = Mathf.Lerp(a.widthMultiplier, b.widthMultiplier, t),
            sideOffset = Mathf.Lerp(a.sideOffset, b.sideOffset, t),
            heightMultiplier = Mathf.Lerp(a.heightMultiplier, b.heightMultiplier, t),
            bankingAngle = Mathf.LerpAngle(a.bankingAngle * Mathf.Rad2Deg,
                b.bankingAngle * Mathf.Rad2Deg, t) * Mathf.Deg2Rad,
        });
        ShiftDependentParams(p => ParamAfterInsert(p, segmentIndex, t), SegmentCount - 1);
    }

    public void ExtendFromEdge(int edgeIndex, Vector3 localPosition)
    {
        var edge = _vertices[edgeIndex];
        float dist = Vector3.Distance(localPosition, edge.position);
        float handleLen = Mathf.Max(0.01f, dist / 3f);

        Vector3 toNew = (localPosition - edge.position);
        if (toNew.sqrMagnitude < 0.0001f) toNew = MainAxisLocal * (edgeIndex == 0 ? -1f : 1f);
        toNew.Normalize();

        // Handle points in the spline's forward direction (toward higher indices).
        // Prepend (index 0): forward = toward old first vertex = -toNew.
        // Append  (last):    forward = continuation away from road = toNew.
        Vector3 handleDir = edgeIndex == 0 ? -toNew : toNew;
        Quaternion handleRot = handleDir.sqrMagnitude > 0.0001f
            ? Quaternion.LookRotation(handleDir, Vector3.up)
            : Quaternion.identity;

        var newVert = new RoadVertex
        {
            position         = localPosition,
            handleRotation   = handleRot,
            handleLength     = handleLen,
            widthMultiplier  = edge.widthMultiplier,
            sideOffset       = edge.sideOffset,
            heightMultiplier = edge.heightMultiplier,
            bankingAngle     = edge.bankingAngle,
        };

        if (edgeIndex == 0)
        {
            _vertices.Insert(0, newVert);
            ShiftDependentParams(p => p + 1f, SegmentCount - 1);
        }
        else
            _vertices.Add(newVert);
    }

    public bool RemoveVertex(int index)
    {
        bool closed = IsClosed;
        if (_vertices.Count <= (closed ? MinClosedVertices : 2)) return false;
        int segments = SegmentCount;
        _vertices.RemoveAt(index);
        if (closed && index == 0) ShiftDependentParams(p => ParamAfterRemoveFirstOfLoop(p, segments), segments);
        else ShiftDependentParams(p => ParamAfterRemove(p, index), segments);
        return true;
    }

    /// <summary>
    /// Keeps every ledge, branch and gap on the same stretch of road after a vertex was added or removed.
    /// <paramref name="previousSegmentCount"/> is the spline's segment count before the change.
    /// </summary>
    void ShiftDependentParams(Func<float, float> shift, int previousSegmentCount)
    {
        ShiftLinkedParams(shift, SegmentCount, previousSegmentCount);
        // The roads sharing this spline get the same vertex change on the next rebuild.
        foreach (var road in _sharedSplineRoads)
        {
            // Legitimate filter: a deleted road stays in the list until the next rebuild drops it.
            if (road == null || road == this) continue;
            road.ShiftLinkedParams(shift, SegmentCount, previousSegmentCount);
        }
    }

    static readonly List<Vector2> s_shiftedGaps = new List<Vector2>(8);

    /// <summary>
    /// Shifts this road's gaps, ledge ranges and branch anchors; <paramref name="segmentCount"/> and
    /// <paramref name="previousSegmentCount"/> are the spline's segment counts after and before the vertex change.
    /// </summary>
    void ShiftLinkedParams(Func<float, float> shift, int segmentCount, int previousSegmentCount)
    {
        bool closed = _closed;
        if (closed)
        {
            // A gap's index can change: one that ran across the first vertex may not do so any more, and the other way round.
            s_shiftedGaps.Clear();
            s_shiftedGaps.AddRange(_gaps);
            _gaps.Clear();
            foreach (Vector2 gap in s_shiftedGaps)
            {
                ShiftLoopRange(shift, gap.x, gap.y, segmentCount, previousSegmentCount, out float start, out float end);
                if (end - start >= MinGapSpan) InsertGap(start, end, segmentCount);
            }
        }
        else
            for (int i = _gaps.Count - 1; i >= 0; i--)
            {
                var gap = new Vector2(Mathf.Clamp(shift(_gaps[i].x), 0f, segmentCount), Mathf.Clamp(shift(_gaps[i].y), 0f, segmentCount));
                if (gap.y - gap.x < MinGapSpan) _gaps.RemoveAt(i);
                else _gaps[i] = gap;
            }
        foreach (var ledge in _ledges)
        {
            if (ledge == null || ledge._ledgeSource != this) continue;
            if (closed)
            {
                ShiftLoopRange(shift, ledge._ledgeStart, ledge._ledgeEnd, segmentCount, previousSegmentCount, out float start, out float end);
                ledge.SetLedgeRange(start, end, segmentCount, true);
            }
            else ledge.SetLedgeRange(shift(ledge._ledgeStart), shift(ledge._ledgeEnd), segmentCount, false);
        }
        foreach (var branch in _branches)
        {
            if (branch == null) continue;
            if (branch._branchSource == this) branch._branchParam = Mathf.Clamp(shift(branch._branchParam), 0f, segmentCount);
            if (branch._endBranchSource == this) branch._endBranchParam = Mathf.Clamp(shift(branch._endBranchParam), 0f, segmentCount);
        }
    }

    /// <summary>
    /// A range on a closed road after a vertex change. The range's end can lie past the path's end (it then
    /// runs across the first vertex). <paramref name="count"/> and <paramref name="previousCount"/> are the
    /// segment counts after and before the change. A range one loop long stays one loop long.
    /// </summary>
    static void ShiftLoopRange(Func<float, float> shift, float start, float end, int count, int previousCount,
        out float newStart, out float newEnd)
    {
        bool whole = end - start >= previousCount - k_LoopRangeTolerance;
        newStart = shift(Mathf.Min(start, previousCount));
        newEnd = shift(end > previousCount ? end - previousCount : end);
        if (whole) newEnd = newStart + count;
        else if (newEnd < newStart) newEnd += count;
    }

    static float ParamAfterInsert(float param, int segment, float t)
    {
        if (param >= segment + 1) return param + 1f;
        if (param <= segment) return param;
        float local = param - segment;
        return local <= t ? segment + local / t : segment + 1f + (local - t) / (1f - t);
    }

    // The two segments around the removed vertex merge into one.
    static float ParamAfterRemove(float param, int index)
    {
        if (param >= index + 1) return param - 1f;
        if (param <= index - 1) return param;
        return index - 1 + (param - (index - 1)) * 0.5f;
    }

    // A loop's first vertex is removed: its first and last segment (of segmentCount before the removal)
    // merge into the new last segment, and every other segment moves down by one.
    static float ParamAfterRemoveFirstOfLoop(float param, int segmentCount)
    {
        if (param >= segmentCount - 1) return segmentCount - 2 + (param - (segmentCount - 1)) * 0.5f;
        if (param <= 1f) return segmentCount - 2 + 0.5f + param * 0.5f;
        return param - 1f;
    }

    // ─── Spline sampling ────────────────────────────────────────

    /// <summary>
    /// Samples the spline between two path parameters (segment index + fraction of that segment's
    /// length). The interior rings are the ones the whole road gets, so a partial range lines up
    /// with the full road; exact samples are added at <paramref name="from"/> and <paramref name="to"/>.
    /// A segment gets one ring step per world unit of its length at density 1 (times the length
    /// multiplier), plus one per 5 degrees it turns, placed where it turns; a density of 0 leaves only
    /// the turning ones. <paramref name="lengthSubdivScale"/> scales the length multiplier (a ledge's own one).
    /// </summary>
    List<SplineSample> SampleSpline(float density, float from, float to, bool draft = false, float ringSpacing = 0f,
        float lengthSubdivScale = 1f)
    {
        var samples = new List<SplineSample>(64);
        // Path vertices: a closed road's first vertex comes again after its last.
        int segCount = SegmentCount;
        int vertCount = segCount + 1;
        if (segCount < 1) return samples;
        bool closed = IsClosed;

        // Per-vertex property values. Banking is unwrapped into a continuous degree sequence so
        // the smoothing math sees no ±180° jumps. The two width edges (in base-width units from the
        // spline) are eased separately, so an edge left in place by a side offset stays in place.
        var leftVals   = new float[vertCount];
        var rightVals  = new float[vertCount];
        var heightVals = new float[vertCount];
        var bankVals   = new float[vertCount];
        for (int i = 0; i < vertCount; i++)
        {
            RoadVertex vertex = PathVertex(i);
            float halfWidth = 0.5f * vertex.widthMultiplier;
            leftVals[i]   = vertex.sideOffset - halfWidth;
            rightVals[i]  = vertex.sideOffset + halfWidth;
            heightVals[i] = vertex.heightMultiplier;
            float deg = vertex.bankingAngle * Mathf.Rad2Deg;
            bankVals[i] = i == 0 ? deg : bankVals[i - 1] + Mathf.DeltaAngle(bankVals[i - 1], deg);
        }

        // Cache each segment's bezier control points (reused for the length table and emission).
        var ctrl0 = new Vector3[segCount];
        var ctrl1 = new Vector3[segCount];
        var ctrl2 = new Vector3[segCount];
        var ctrl3 = new Vector3[segCount];
        for (int seg = 0; seg < segCount; seg++)
            GetSegmentControlPoints(seg, out ctrl0[seg], out ctrl1[seg], out ctrl2[seg], out ctrl3[seg]);

        // ── Arc-length table over the whole spline ──
        // Rings are placed by even DISTANCE, not by even parameter t. Uniform t bunches rings up
        // in curves and stretches them on straights (uneven, clumped tessellation); even
        // arc-length keeps the loft uniform. A global parameter g = segment + t maps a distance
        // back to a (segment, t) pair; vertexLen[i] is the cumulative distance to each control
        // point, used to ease banking / width / height by distance too (not by parameter).
        const int lutPerSeg = 64;
        var lutLen = new float[segCount * lutPerSeg + 1];
        var lutG   = new float[segCount * lutPerSeg + 1];
        var lutPos = new Vector3[segCount * lutPerSeg + 1];
        var lutWorldLen = new float[segCount * lutPerSeg + 1];
        var vertexLen = new float[vertCount];
        // Cumulative distance to each control point in world units: what the ring count is measured on.
        var vertexWorldLen = new float[vertCount];
        Matrix4x4 toWorld = transform.localToWorldMatrix;

        int w = 0;
        float accum = 0f, accumWorld = 0f;
        Vector3 prev = ctrl0[0];
        for (int seg = 0; seg < segCount; seg++)
        {
            int kStart = seg == 0 ? 0 : 1; // shared endpoint already recorded by the previous segment
            for (int k = kStart; k <= lutPerSeg; k++)
            {
                float t = k / (float)lutPerSeg;
                Vector3 pos = GreySplineMath.Bezier(ctrl0[seg], ctrl1[seg], ctrl2[seg], ctrl3[seg], t);
                if (w > 0)
                {
                    accum += Vector3.Distance(prev, pos);
                    accumWorld += toWorld.MultiplyVector(pos - prev).magnitude;
                }
                lutLen[w] = accum;
                lutG[w]   = seg + t;
                lutPos[w] = pos;
                lutWorldLen[w] = accumWorld;
                prev = pos;
                w++;
            }
            vertexLen[seg + 1] = accum;
            vertexWorldLen[seg + 1] = accumWorld;
        }
        int lutN = w;
        float totalLen = lutLen[lutN - 1];
        if (totalLen < 1e-5f) return samples;

        // Banking relaxation (banking only): pull interior banking angles toward an even twist
        // running straight from the first handle to the last (by distance). This lets the twist
        // stray from the authored handle angles so the outer rims flow smoothly; the two end
        // points keep their angle. 0 = exact (no straying), 1 = fully relaxed even twist.
        float bankRelax = Mathf.Clamp01(_bankingRelaxation);
        if (bankRelax > 0f && vertCount >= 3)
        {
            float startBank = bankVals[0];
            float endBank   = bankVals[vertCount - 1];
            for (int i = 1; i < vertCount - 1; i++)
            {
                float evenTwist = Mathf.Lerp(startBank, endBank, vertexLen[i] / totalLen);
                bankVals[i] = Mathf.Lerp(bankVals[i], evenTwist, bankRelax);
            }
        }

        // Monotone (overshoot-free) tangents measured over arc length, scaled by Edge Smoothing,
        // so the twist eases evenly by distance regardless of bezier handle lengths.
        float smoothing = GetEffectiveEdgeSmoothing();
        var leftTan   = new float[vertCount];
        var rightTan  = new float[vertCount];
        var heightTan = new float[vertCount];
        var bankTan   = new float[vertCount];
        // The first and last vertex keep their full width slope, so a wider end runs straight out to a
        // sharp corner at the end cap instead of rounding off flat.
        ComputeMonotoneTangents(leftVals,   vertexLen, leftTan,   smoothing, fullEndSlopes: true, closed: closed);
        ComputeMonotoneTangents(rightVals,  vertexLen, rightTan,  smoothing, fullEndSlopes: true, closed: closed);
        ComputeMonotoneTangents(heightVals, vertexLen, heightTan, smoothing, closed: closed);
        ComputeMonotoneTangents(bankVals,   vertexLen, bankTan,   smoothing, closed: closed);

        float lengthMultiplier = Mathf.Max(0.1f, _lengthSubdivMultiplier) * GetManagerLengthMultiplier() * lengthSubdivScale;
        // Ring steps per world unit and per degree of turning. A draft keeps only the rings the bends need.
        float stepsPerUnit = draft ? 0f : ringSpacing > 0f ? 1f / ringSpacing : density * lengthMultiplier;
        float stepsPerDegree = draft || ringSpacing > 0f ? 1f / 10f : lengthMultiplier / 5f;
        int minSteps = draft ? 2 : 1;
        // Cumulative ring steps from the segment's start to each of its length-table points.
        var stepsAt = new float[lutPerSeg + 1];
        int cursor = 0;
        int firstSeg = Mathf.Clamp(Mathf.FloorToInt(from), 0, segCount - 1);
        int lastSeg = Mathf.Clamp(Mathf.CeilToInt(to) - 1, firstSeg, segCount - 1);
        for (int seg = firstSeg; seg <= lastSeg; seg++)
        {
            float segLen = vertexLen[seg + 1] - vertexLen[seg];
            if (segLen < 1e-6f) continue;
            // Rings go where they are needed: length steps spaced evenly by world distance, plus turning
            // steps where the path bends or banks. A straight stretch is divided by its length alone.
            int k0 = seg * lutPerSeg;
            float bankPerLength = Mathf.Abs(bankVals[seg + 1] - bankVals[seg]) / segLen;
            stepsAt[0] = 0f;
            for (int k = 1; k <= lutPerSeg; k++)
            {
                float turn = k > 1 ? Vector3.Angle(lutPos[k0 + k - 1] - lutPos[k0 + k - 2], lutPos[k0 + k] - lutPos[k0 + k - 1]) : 0f;
                turn += bankPerLength * (lutLen[k0 + k] - lutLen[k0 + k - 1]);
                stepsAt[k] = stepsAt[k - 1] + (lutWorldLen[k0 + k] - lutWorldLen[k0 + k - 1]) * stepsPerUnit + turn * stepsPerDegree;
            }
            float totalSteps = stepsAt[lutPerSeg];
            int steps = Mathf.Clamp(Mathf.RoundToInt(totalSteps), minSteps, 4096);
            int stepCursor = 0;

            // Fraction of the segment's length where ring step number `ring` falls.
            float RingFraction(int ring)
            {
                if (totalSteps < 1e-6f) return ring / (float)steps;
                float target = ring * totalSteps / steps;
                while (stepCursor < lutPerSeg - 1 && stepsAt[stepCursor + 1] < target) stepCursor++;
                float span = stepsAt[stepCursor + 1] - stepsAt[stepCursor];
                float frac = span > 1e-9f ? Mathf.Clamp01((target - stepsAt[stepCursor]) / span) : 0f;
                float length = Mathf.Lerp(lutLen[k0 + stepCursor], lutLen[k0 + stepCursor + 1], frac);
                return Mathf.Clamp01((length - vertexLen[seg]) / segLen);
            }

            float uFrom = seg == firstSeg ? Mathf.Clamp01(from - seg) : 0f;
            float uTo = seg == lastSeg ? Mathf.Clamp01(to - seg) : 1f;
            // Range ends first and last; between them only the whole road's own ring positions.
            for (int r = samples.Count == 0 ? 0 : 1; r <= steps; r++)
            {
                float u = r == 0 ? uFrom : r == steps ? uTo : RingFraction(r);
                if (r > 0 && r < steps && (u <= uFrom + 1e-5f || u >= uTo - 1e-5f)) continue;
                float target = Mathf.Lerp(vertexLen[seg], vertexLen[seg + 1], u);
                while (cursor < lutN - 2 && lutLen[cursor + 1] < target) cursor++;
                float spanLen = lutLen[cursor + 1] - lutLen[cursor];
                float frac = spanLen > 1e-6f ? Mathf.Clamp01((target - lutLen[cursor]) / spanLen) : 0f;
                float t = Mathf.Clamp01(Mathf.Lerp(lutG[cursor], lutG[cursor + 1], frac) - seg);
                Vector3 tangent = GreySplineMath.BezierTangent(ctrl0[seg], ctrl1[seg], ctrl2[seg], ctrl3[seg], t);
                if (tangent.sqrMagnitude < 1e-8f) tangent = ctrl3[seg] - ctrl0[seg];
                float leftEdge  = EvaluateHermite(leftVals[seg],  leftTan[seg],  leftVals[seg + 1],  leftTan[seg + 1],  u, segLen);
                float rightEdge = EvaluateHermite(rightVals[seg], rightTan[seg], rightVals[seg + 1], rightTan[seg + 1], u, segLen);
                samples.Add(new SplineSample
                {
                    position = GreySplineMath.Bezier(ctrl0[seg], ctrl1[seg], ctrl2[seg], ctrl3[seg], t),
                    tangent = tangent,
                    widthMul = rightEdge - leftEdge,
                    sideOffset = _baseWidth * 0.5f * (leftEdge + rightEdge),
                    heightMul = EvaluateHermite(heightVals[seg], heightTan[seg], heightVals[seg + 1], heightTan[seg + 1], u, segLen),
                    bankingAngle = EvaluateHermite(bankVals[seg], bankTan[seg], bankVals[seg + 1], bankTan[seg + 1], u, segLen) * Mathf.Deg2Rad,
                    arcLen = target,
                    param = seg + u,
                });
            }
        }

        return samples;
    }

    /// <summary>
    /// Cell counts across the top / bottom faces and across the side faces. A face gets one cell per world
    /// unit at density 1 (times its multiplier), measured on the mean world length of its cross-section
    /// edges over <paramref name="frames"/>: per-vertex width and height, corner offsets and the object's
    /// scale all count. A density of 0 leaves the faces undivided.
    /// </summary>
    void ComputeCrossCells(float density, RingFrame[] frames, out int widthCells, out int sideCells)
    {
        Matrix4x4 toWorld = transform.localToWorldMatrix;
        float width = 0f, height = 0f;
        for (int i = 0; i < frames.Length; i++)
        {
            RingCorners(frames[i], out Vector3 leftBottom, out Vector3 rightBottom, out Vector3 leftTop, out Vector3 rightTop);
            width += toWorld.MultiplyVector(rightTop - leftTop).magnitude + toWorld.MultiplyVector(rightBottom - leftBottom).magnitude;
            height += toWorld.MultiplyVector(leftTop - leftBottom).magnitude + toWorld.MultiplyVector(rightTop - rightBottom).magnitude;
        }
        // Two edges of each kind per ring.
        float perEdge = 0.5f / frames.Length;
        float widthMultiplier = Mathf.Max(0f, _widthSubdivMultiplier) * GetManagerWidthMultiplier();
        float sideMultiplier = Mathf.Max(0f, _sideSubdivMultiplier) * GetManagerSideMultiplier();
        widthCells = Segments(width * perEdge, density * widthMultiplier);
        sideCells = Segments(height * perEdge, density * sideMultiplier);
    }

    float GetManagerLengthMultiplier()
    {
        var manager = GetComponentInParent<GreyPrimitiveManager>();
        return manager != null ? manager.GreyroadLengthSubdivMultiplier : 1f;
    }

    float GetManagerWidthMultiplier()
    {
        var manager = GetComponentInParent<GreyPrimitiveManager>();
        return manager != null ? manager.GreyroadWidthSubdivMultiplier : 1f;
    }

    float GetManagerSideMultiplier()
    {
        var manager = GetComponentInParent<GreyPrimitiveManager>();
        return manager != null ? manager.GreyroadSideSubdivMultiplier : 1f;
    }

    float GetEffectiveEdgeSmoothing()
    {
        return Mathf.Clamp01(_edgeSmoothing) * GetManagerEdgeSmoothing();
    }

    float GetManagerEdgeSmoothing()
    {
        var manager = GetComponentInParent<GreyPrimitiveManager>();
        return manager != null ? manager.GreyroadEdgeSmoothing : 1f;
    }

    // ─── Scalar property smoothing ──────────────────────────────

    /// <summary>
    /// Cubic Hermite interpolation between two scalar values across an interval of length
    /// <paramref name="dx"/>, with endpoint tangents given as slopes per unit distance.
    /// <paramref name="u"/> is the fraction (0..1) along the interval. Passes exactly through v0
    /// at u=0 and v1 at u=1, so control-point values are always preserved.
    /// </summary>
    static float EvaluateHermite(float v0, float m0, float v1, float m1, float u, float dx)
    {
        float u2 = u * u;
        float u3 = u2 * u;
        float h00 =  2f * u3 - 3f * u2 + 1f;
        float h10 =       u3 - 2f * u2 + u;
        float h01 = -2f * u3 + 3f * u2;
        float h11 =       u3 -      u2;
        // m0/m1 are slopes per unit distance, so the tangent terms scale by the interval length.
        return h00 * v0 + h10 * dx * m0 + h01 * v1 + h11 * dx * m1;
    }

    /// <summary>
    /// Monotone (overshoot-free) cubic tangents for a value track sampled at positions
    /// <paramref name="x"/> (cumulative arc length of each control point), scaled by
    /// <paramref name="smoothing"/>. Tangents are slopes per unit distance, so transitions ease
    /// evenly by distance. At smoothing 0 every tangent is zero and Hermite interpolation collapses
    /// to smoothstep (the stiff look that eases to a flat stop at each handle). At 1 the
    /// Fritsch–Carlson tangents give the most relaxed flow through the handles that still never
    /// overshoots between them. Scaling toward 0 stays inside the monotone region, so every value
    /// in between is also overshoot-free.
    /// </summary>
    /// <param name="fullEndSlopes">Leaves the first and last tangent unscaled by smoothing.</param>
    /// <param name="closed">The first and last control point are the same point of a loop and share one tangent.</param>
    static void ComputeMonotoneTangents(float[] v, float[] x, float[] m, float smoothing, bool fullEndSlopes = false, bool closed = false)
    {
        int n = v.Length;
        if (n == 0) return;
        if (n == 1) { m[0] = 0f; return; }

        // Secant slopes per unit distance between consecutive control points.
        var d = new float[n - 1];
        for (int i = 0; i < n - 1; i++)
        {
            float dx = x[i + 1] - x[i];
            d[i] = dx > 1e-6f ? (v[i + 1] - v[i]) / dx : 0f;
        }

        if (closed) m[0] = m[n - 1] = MonotoneTangent(d[n - 2], d[0], x[n - 1] - x[n - 2], x[1] - x[0]);
        else
        {
            m[0]     = d[0];
            m[n - 1] = d[n - 2];
        }
        for (int i = 1; i < n - 1; i++)
            m[i] = MonotoneTangent(d[i - 1], d[i], x[i] - x[i - 1], x[i + 1] - x[i]);

        // Fritsch–Carlson clamp: keep each interval monotone so the value never bulges past a handle.
        for (int i = 0; i < n - 1; i++)
        {
            if (Mathf.Abs(d[i]) < 1e-6f) { m[i] = 0f; m[i + 1] = 0f; continue; }
            float alpha = m[i]     / d[i];
            float beta  = m[i + 1] / d[i];
            float s = alpha * alpha + beta * beta;
            if (s > 9f)
            {
                float tau = 3f / Mathf.Sqrt(s);
                m[i]     = tau * alpha * d[i];
                m[i + 1] = tau * beta  * d[i];
            }
        }

        // The clamp works on each interval alone; the smaller of the two keeps both intervals at the loop's seam monotone.
        if (closed) m[0] = m[n - 1] = Mathf.Abs(m[0]) < Mathf.Abs(m[n - 1]) ? m[0] : m[n - 1];

        float k = Mathf.Clamp01(smoothing);
        bool keepEnds = fullEndSlopes && !closed;
        int first = keepEnds ? 1 : 0, last = keepEnds ? n - 1 : n;
        for (int i = first; i < last; i++) m[i] *= k;
    }

    /// <summary>Tangent at a control point from the secant slopes and lengths of the intervals before and after it.</summary>
    static float MonotoneTangent(float slopeBefore, float slopeAfter, float left, float right)
    {
        if (slopeBefore * slopeAfter <= 0f || left <= 1e-6f || right <= 1e-6f) return 0f;
        float w1 = 2f * right + left, w2 = right + 2f * left;
        return (w1 + w2) / (w1 / slopeBefore + w2 / slopeAfter);
    }

    // ─── Spline queries ─────────────────────────────────────────

    public Vector3 EvaluateSplineWorld(int segmentIndex, float t)
    {
        GetSegmentControlPoints(segmentIndex, out Vector3 p0, out Vector3 p1, out Vector3 p2, out Vector3 p3);
        return transform.TransformPoint(GreySplineMath.Bezier(p0, p1, p2, p3, t));
    }

    public Vector3 EvaluateSplineTangentWorld(int segmentIndex, float t)
    {
        GetSegmentControlPoints(segmentIndex, out Vector3 p0, out Vector3 p1, out Vector3 p2, out Vector3 p3);
        return transform.TransformVector(GreySplineMath.BezierTangent(p0, p1, p2, p3, t));
    }

    public void GetSegmentControlPoints(int segmentIndex, out Vector3 p0, out Vector3 p1, out Vector3 p2, out Vector3 p3)
    {
        // A closed road's last segment ends on its first vertex.
        int next = (segmentIndex + 1) % _vertices.Count;
        var a = _vertices[segmentIndex];
        var b = _vertices[next];
        Vector3 aDir = a.handleRotation * Vector3.forward;
        Vector3 bDir = b.handleRotation * Vector3.forward;
        p0 = a.position;
        p1 = a.position + aDir * a.handleLength;
        p2 = b.position - bDir * b.handleLength;
        p3 = b.position;
        if (_splineSmoothing <= 0f) return;
        EnsureSmoothedSpline();
        float length = _smoothingLengths[segmentIndex];
        p1 = p0 + SmoothedHandleOffset(segmentIndex, length);
        p2 = p3 - SmoothedHandleOffset(next, length);
    }

    [NonSerialized] Vector3[] _smoothingPositions;
    [NonSerialized] Vector3[] _smoothingDerivatives;
    [NonSerialized] float[] _smoothingLengths;
    [NonSerialized] bool _smoothingClosed;

    // Times a closed path's knots are repeated before and after the ones the derivatives are read from.
    const int k_SmoothingLoopTurns = 2;

    Vector3 SmoothedHandleOffset(int index, float segmentLength)
    {
        var vertex = _vertices[index];
        Vector3 authored = transform.TransformVector(GetVertexHandleDirLocal(index) * vertex.handleLength);
        Vector3 smooth = _smoothingDerivatives[index];
        // A linked first or last vertex keeps its handle so the path meets the source road as anchored.
        bool anchored = !IsClosed
            && ((index == 0 && IsAnchoredInSharedSpline(false)) || (index == _vertices.Count - 1 && IsAnchoredInSharedSpline(true)));
        float amount = anchored ? 0f : Mathf.Clamp01(_splineSmoothing);
        Vector3 direction = authored.sqrMagnitude < 1e-12f ? smooth.normalized
            : smooth.sqrMagnitude < 1e-12f ? authored.normalized
            : Vector3.Slerp(authored.normalized, smooth.normalized, amount).normalized;
        float length = Mathf.Lerp(authored.magnitude, smooth.magnitude * segmentLength / 3f, amount);
        return transform.InverseTransformVector(direction * length);
    }

    void EnsureSmoothedSpline()
    {
        int count = _vertices.Count;
        bool closed = IsClosed;
        bool changed = _smoothingPositions == null || _smoothingPositions.Length != count || _smoothingClosed != closed;
        for (int i = 0; !changed && i < count; i++)
            changed = !_smoothingPositions[i].Equals(transform.TransformPoint(_vertices[i].position));
        if (!changed) return;

        _smoothingClosed = closed;
        _smoothingPositions = new Vector3[count];
        _smoothingDerivatives = new Vector3[count];
        _smoothingLengths = new float[closed ? count : count - 1];
        for (int i = 0; i < count; i++) _smoothingPositions[i] = transform.TransformPoint(_vertices[i].position);
        for (int i = 0; i < _smoothingLengths.Length; i++)
            _smoothingLengths[i] = Vector3.Distance(_smoothingPositions[i], _smoothingPositions[(i + 1) % count]);

        // A closed path runs its knots several times round, and the derivatives are read from the middle
        // turn: there the curve has its neighbours on both sides of the first vertex, as a loop does.
        int lead = closed ? count * k_SmoothingLoopTurns : 0;
        int knotCount = closed ? count * (2 * k_SmoothingLoopTurns + 1) + 1 : count;
        var points = new Vector3[knotCount];
        var indices = new int[knotCount];
        int unique = 0;
        for (int i = 0; i < knotCount; i++)
        {
            Vector3 point = _smoothingPositions[i % count];
            if (unique == 0 || !point.Equals(points[unique - 1])) points[unique++] = point;
            indices[i] = unique - 1;
        }
        if (unique < 2) return; // Coincident knots describe no path to smooth.

        var spans = new float[unique - 1];
        for (int i = 0; i < spans.Length; i++) spans[i] = Mathf.Max(1e-6f, Vector3.Distance(points[i], points[i + 1]));
        var second = new Vector3[unique];
        var upper = new float[unique];
        // Natural cubic interpolation: shared second derivatives, with zero curvature at the ends.
        for (int i = 1; i < unique - 1; i++)
        {
            float left = spans[i - 1], right = spans[i];
            float diagonal = 2f * (left + right) - left * upper[i - 1];
            upper[i] = right / diagonal;
            Vector3 slopes = (points[i + 1] - points[i]) / right - (points[i] - points[i - 1]) / left;
            second[i] = (6f * slopes - left * second[i - 1]) / diagonal;
        }
        for (int i = unique - 2; i > 0; i--) second[i] -= upper[i] * second[i + 1];
        for (int i = 0; i < count; i++)
        {
            int knot = indices[lead + i];
            if (knot < unique - 1)
            {
                float span = spans[knot];
                _smoothingDerivatives[i] = (points[knot + 1] - points[knot]) / span
                    - span * (2f * second[knot] + second[knot + 1]) / 6f;
            }
            else
            {
                float span = spans[knot - 1];
                _smoothingDerivatives[i] = (points[knot] - points[knot - 1]) / span
                    + span * (second[knot - 1] + 2f * second[knot]) / 6f;
            }
        }
    }
}

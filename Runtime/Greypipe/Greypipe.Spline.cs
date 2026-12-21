using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Pool;
using UnityEngine.Rendering;

public partial class Greypipe
{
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

    /// <summary>
    /// Local-space rotation that maps Vector3.forward to the Main Axis,
    /// with up matched to world up. Handle rotations are stored relative
    /// to this frame, so the spline shape follows the Main Axis when vertices move.
    /// </summary>
    public Quaternion MainAxisFrameLocal
    {
        get
        {
            Vector3 axis = MainAxisLocal;
            Vector3 upRef = Vector3.up;
            if (Mathf.Abs(Vector3.Dot(axis, upRef)) > 0.99f)
                upRef = Vector3.right;
            return Quaternion.LookRotation(axis, upRef);
        }
    }

    /// <summary>Local-space handle forward direction for a vertex (Main Axis frame applied).</summary>
    public Vector3 GetVertexHandleDirLocal(int index)
        => MainAxisFrameLocal * _vertices[index].handleRotation * Vector3.forward;

    /// <summary>World-space handle forward direction for a vertex.</summary>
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

    /// <summary>Fit the symmetric handle to the neighbouring vertices.</summary>
    public void ResetVertexHandle(int index)
    {
        Vector3 point = _vertices[index].position;
        int count = _vertices.Count;
        // On a closed pipe every vertex has a neighbour on both sides.
        bool closed = IsClosed;
        Vector3 before = closed ? _vertices[(index + count - 1) % count].position : index > 0 ? _vertices[index - 1].position : point;
        Vector3 after = closed ? _vertices[(index + 1) % count].position : index + 1 < count ? _vertices[index + 1].position : point;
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
        Vector3 relDir = Quaternion.Inverse(MainAxisFrameLocal) * localDir.normalized;
        if (relDir.sqrMagnitude < 0.0001f) return;
        var v = _vertices[index];
        v.handleRotation = Quaternion.LookRotation(relDir, Vector3.up);
        _vertices[index] = v;
    }

    public void SetVertexPosition(int index, Vector3 position)
    {
        Quaternion previousFrame = MainAxisFrameLocal;
        var v = _vertices[index];
        v.position = position;
        _vertices[index] = v;
        PreserveHandleDirections(previousFrame);
    }

    void PreserveHandleDirections(Quaternion previousFrame)
    {
        Quaternion correction = Quaternion.Inverse(MainAxisFrameLocal) * previousFrame;
        for (int i = 0; i < _vertices.Count; i++)
        {
            var v = _vertices[i];
            v.handleRotation = correction * v.handleRotation;
            _vertices[i] = v;
        }
    }

    // ─── Edge-driven reshape ────────────────────────────────────

    /// <summary>
    /// Captures each vertex's position relative to the edge-axis frame at the moment of capture.
    /// Used in tandem with ApplyEdgeAxisFrame to keep interior vertices following the edges
    /// when an edge vertex is moved. Returns a flat array: for vertex i, snapshot[i] = (perpX, perpY, fractionAlongAxis).
    /// </summary>
    public Vector3[] CaptureEdgeAxisRelativePositions()
    {
        var result = new Vector3[_vertices.Count];
        Vector3 origin   = _vertices[0].position;
        Vector3 axis     = _vertices[_vertices.Count - 1].position - origin;
        float   axisLen  = axis.magnitude;
        if (axisLen < 0.0001f) return result;
        Vector3 forward = axis / axisLen;
        Quaternion frameInv = Quaternion.Inverse(BuildEdgeFrame(forward));

        for (int i = 0; i < _vertices.Count; i++)
        {
            Vector3 delta = _vertices[i].position - origin;
            Vector3 framed = frameInv * delta;  // x,y = perpendicular; z = along axis
            float fraction = framed.z / axisLen;
            result[i] = new Vector3(framed.x, framed.y, fraction);
        }
        return result;
    }

    /// <summary>
    /// Re-applies a previously captured edge-axis-relative snapshot to interior vertices,
    /// using the current edge positions as the new frame. Skips edges (i=0 and i=Count-1).
    /// </summary>
    public void ApplyEdgeAxisRelativePositions(Vector3[] snapshot)
    {
        if (snapshot == null || snapshot.Length != _vertices.Count) return;

        Vector3 origin   = _vertices[0].position;
        Vector3 axis     = _vertices[_vertices.Count - 1].position - origin;
        float   axisLen  = axis.magnitude;
        if (axisLen < 0.0001f) return;
        Vector3 forward = axis / axisLen;
        Quaternion frame = BuildEdgeFrame(forward);

        for (int i = 1; i < _vertices.Count - 1; i++)
        {
            Vector3 rel = snapshot[i];
            Vector3 framed = new Vector3(rel.x, rel.y, rel.z * axisLen);
            Vector3 worldDelta = frame * framed;
            var v = _vertices[i];
            v.position = origin + worldDelta;
            _vertices[i] = v;
        }
    }

    static Quaternion BuildEdgeFrame(Vector3 forward)
    {
        Vector3 up = Vector3.up;
        if (Mathf.Abs(Vector3.Dot(forward, up)) > 0.99f) up = Vector3.right;
        return Quaternion.LookRotation(forward, up);
    }

    // ─── Pivot recenter ─────────────────────────────────────────

    /// <summary>
    /// Recenters the object's transform pivot to the centroid of the vertices,
    /// orients the local Z axis to the Main Axis, and remaps all vertex positions
    /// so the world-space geometry stays put. Should be called after edits that
    /// change the spline's extent (move/extend/insert/delete).
    /// </summary>
    public void RecenterPivot()
    {
        if (_vertices == null || _vertices.Count < 2) return;

        var worldPositions = new Vector3[_vertices.Count];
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

        // The pipes sharing this spline get the remapped vertices on the next rebuild. Their pivots take
        // the same change in their own local space, so their geometry stays put as well.
        foreach (var pipe in _sharedSplinePipes)
        {
            // Legitimate filter: a deleted pipe stays in the list until the next rebuild drops it.
            if (pipe == null || pipe == this) continue;
            Transform shared = pipe.transform;
            shared.SetPositionAndRotation(shared.TransformPoint(localPivot), shared.rotation * localRotation);
        }

        // Remap vertex local positions; handle rotations are stored relative
        // to MainAxisFrameLocal which is derived from positions, so we need to
        // re-express each handle so its world direction is preserved.
        for (int i = 0; i < _vertices.Count; i++)
        {
            var v = _vertices[i];
            v.position = transform.InverseTransformPoint(worldPositions[i]);
            _vertices[i] = v;
        }

        // Now positions are set; MainAxisFrameLocal is updated. Restore handle directions.
        Quaternion frameInv = Quaternion.Inverse(MainAxisFrameLocal);
        for (int i = 0; i < _vertices.Count; i++)
        {
            Vector3 localHandle = transform.InverseTransformVector(worldHandleDirs[i]);
            Vector3 localDir = localHandle.normalized;
            if (localDir.sqrMagnitude < 0.0001f) continue;
            Vector3 relDir = frameInv * localDir;
            if (relDir.sqrMagnitude < 0.0001f) continue;
            var v = _vertices[i];
            v.handleLength *= localHandle.magnitude;
            v.handleRotation = Quaternion.LookRotation(relDir, Vector3.up);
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
        // A vertex on a loop's last segment becomes the last vertex, which the Main Axis runs to.
        bool becomesLast = segmentIndex + 1 == _vertices.Count;
        Quaternion previousFrame = MainAxisFrameLocal;
        GetSegmentControlPoints(segmentIndex, out Vector3 p0, out Vector3 p1, out Vector3 p2, out Vector3 p3);
        GreySplineMath.FitInsertedHandle(p0, p1, p2, p3, t,
            out Vector3 position, out Vector3 direction, out float length);
        Vector3 localDirection = Quaternion.Inverse(previousFrame) * direction;
        float lengthFraction = SegmentLengthFraction(segmentIndex, t);

        _vertices.Insert(segmentIndex + 1, new SplineVertex
        {
            position = position,
            handleRotation = Quaternion.LookRotation(localDirection.normalized, Vector3.up),
            handleLength = length,
            girthMultiplier = Mathf.Lerp(a.girthMultiplier, b.girthMultiplier, t),
        });
        if (becomesLast) PreserveHandleDirections(previousFrame);
        ShiftDependentParams(p => ParamAfterInsert(p, segmentIndex, lengthFraction), SegmentCount - 1);
    }

    public void ExtendFromEdge(int edgeIndex, Vector3 localPosition)
    {
        if (IsClosed)
        {
            Debug.LogError($"[Greypipe] ExtendFromEdge on '{name}': a closed pipe has no end to extend.", this);
            return;
        }
        Quaternion previousFrame = MainAxisFrameLocal;
        var edge = _vertices[edgeIndex];
        float dist = Vector3.Distance(localPosition, edge.position);
        float handleLen = Mathf.Max(0.01f, dist / 3f);

        Vector3 toNew = (localPosition - edge.position);
        if (toNew.sqrMagnitude < 0.0001f) toNew = MainAxisLocal * (edgeIndex == 0 ? -1f : 1f);
        toNew.Normalize();

        // Handle points in the spline's forward direction (toward higher indices).
        // Prepend (index 0): forward = toward old first vertex = -toNew.
        // Append  (last):    forward = continuation away from pipe = toNew.
        Vector3 handleDir = edgeIndex == 0 ? -toNew : toNew;

        var newVert = new SplineVertex
        {
            position        = localPosition,
            handleRotation  = Quaternion.identity,
            handleLength    = handleLen,
            girthMultiplier = edge.girthMultiplier,
        };

        int insertedIdx;
        if (edgeIndex == 0)
        {
            _vertices.Insert(0, newVert);
            insertedIdx = 0;
            ShiftDependentParams(p => p + 1f, SegmentCount - 1);
        }
        else
        {
            _vertices.Add(newVert);
            insertedIdx = _vertices.Count - 1;
        }

        PreserveHandleDirections(previousFrame);
        SetVertexHandleDirLocal(insertedIdx, handleDir);
    }

    public bool RemoveVertex(int index)
    {
        bool closed = IsClosed;
        if (_vertices.Count <= (closed ? MinClosedVertices : 2)) return false;
        Quaternion previousFrame = MainAxisFrameLocal;
        int segments = SegmentCount;
        // Share of the two segments around the vertex that lies before it, by length. An end vertex of an open pipe has one segment only.
        float lengthFractionBefore = 0.5f;
        if (closed || (index > 0 && index < _vertices.Count - 1))
        {
            float before = SegmentLength((index + segments - 1) % segments), after = SegmentLength(index);
            if (before + after > 1e-6f) lengthFractionBefore = before / (before + after);
        }
        _vertices.RemoveAt(index);
        PreserveHandleDirections(previousFrame);
        if (closed && index == 0) ShiftDependentParams(p => ParamAfterRemoveFirstOfLoop(p, segments, lengthFractionBefore), segments);
        else ShiftDependentParams(p => ParamAfterRemove(p, index, lengthFractionBefore), segments);
        return true;
    }

    /// <summary>
    /// Keeps every gap and every linked pipe on the same stretch of this pipe after a vertex was added or removed.
    /// <paramref name="previousSegmentCount"/> is the spline's segment count before the change.
    /// </summary>
    void ShiftDependentParams(Func<float, float> shift, int previousSegmentCount)
    {
        ShiftLinkedParams(shift, SegmentCount, previousSegmentCount);
        // The pipes sharing this spline get the same vertex change on the next rebuild.
        foreach (var pipe in _sharedSplinePipes)
        {
            // Legitimate filter: a deleted pipe stays in the list until the next rebuild drops it.
            if (pipe == null || pipe == this) continue;
            pipe.ShiftLinkedParams(shift, SegmentCount, previousSegmentCount);
        }
    }

    /// <summary>
    /// Shifts this pipe's gaps and the anchors of the pipes linked to it; <paramref name="segmentCount"/> and
    /// <paramref name="previousSegmentCount"/> are the spline's segment counts after and before the vertex change.
    /// </summary>
    void ShiftLinkedParams(Func<float, float> shift, int segmentCount, int previousSegmentCount)
    {
        GreyPathGaps.Shift(_gaps, shift, segmentCount, previousSegmentCount, _closed);
        foreach (var branch in _branches)
        {
            // Legitimate filter: a deleted pipe stays in the list until the next rebuild drops it.
            if (branch == null) continue;
            if (branch._branchSource == this) branch._branchParam = Mathf.Clamp(shift(branch._branchParam), 0f, segmentCount);
            if (branch._endBranchSource == this) branch._endBranchParam = Mathf.Clamp(shift(branch._endBranchParam), 0f, segmentCount);
        }
    }

    // The inserted vertex sits at a fraction of the segment's length.
    static float ParamAfterInsert(float param, int segment, float fraction)
    {
        if (param >= segment + 1) return param + 1f;
        if (param <= segment) return param;
        float local = param - segment;
        return local <= fraction ? segment + local / fraction : segment + 1f + (local - fraction) / (1f - fraction);
    }

    // The two segments around the removed vertex merge into one; the first of them had this fraction of their length.
    static float ParamAfterRemove(float param, int index, float fractionBefore)
    {
        if (param >= index + 1) return param - 1f;
        if (param <= index - 1) return param;
        return param <= index
            ? index - 1 + (param - (index - 1)) * fractionBefore
            : index - 1 + fractionBefore + (param - index) * (1f - fractionBefore);
    }

    // The first vertex of a loop with segmentCount segments was removed: its last segment and its first merge into
    // the new last segment, and the first of the two had this fraction of their length.
    static float ParamAfterRemoveFirstOfLoop(float param, int segmentCount, float fractionBefore)
    {
        if (param >= segmentCount - 1) return segmentCount - 2 + (param - (segmentCount - 1)) * fractionBefore;
        if (param <= 1f) return segmentCount - 2 + fractionBefore + param * (1f - fractionBefore);
        return param - 1f;
    }

    // ─── Path parameter queries ─────────────────────────────────
    // A path parameter is a segment index plus a fraction of that segment's length.

    const int k_PathLutSteps = 32;

    /// <summary>One point of the spline in world space, with its path parameter.</summary>
    public struct PathPoint
    {
        public Vector3 position;
        public float param;
    }

    /// <summary>World-space points along the spline in path order, close enough together to stand in for the curve.</summary>
    public void GetPathPointsWorld(List<PathPoint> result)
    {
        result.Clear();
        Span<float> lengths = stackalloc float[k_PathLutSteps + 1];
        for (int segment = 0; segment < SegmentCount; segment++)
        {
            float total = SegmentLengthTable(segment, lengths);
            GetSegmentControlPoints(segment, out Vector3 p0, out Vector3 p1, out Vector3 p2, out Vector3 p3);
            // A segment's first point is the last point of the segment before it.
            for (int i = segment == 0 ? 0 : 1; i <= k_PathLutSteps; i++)
            {
                float t = i / (float)k_PathLutSteps;
                result.Add(new PathPoint
                {
                    position = transform.TransformPoint(GreySplineMath.Bezier(p0, p1, p2, p3, t)),
                    param = segment + (total > 1e-6f ? lengths[i] / total : t),
                });
            }
        }
    }

    /// <summary>
    /// Local position, unit tangent and cross-section right and up of the path at a path parameter.
    /// The cross-section is carried along the path from the first vertex without twisting, as the
    /// mesh rings are; on a closed pipe it turns evenly along the path by the angle that brings it
    /// back onto itself after one loop. False when the pipe has no path.
    /// </summary>
    public bool GetPathFrameLocal(float param, out Vector3 position, out Vector3 tangent, out Vector3 right, out Vector3 up)
    {
        position = tangent = right = up = default;
        int segmentCount = SegmentCount;
        if (segmentCount == 0) return false;
        BezierFromPathParam(param, out int targetSegment, out float targetT);
        bool closed = IsClosed;
        Vector3 mainAxis = MainAxisLocal;
        Vector3 forward = default, carried = default, firstRight = default, targetForward = default, previous = default;
        float length = 0f, targetLength = 0f;
        // A closed pipe is walked to its end: the turn of its cross-section over the whole loop sets the one at the target.
        int lastSegment = closed ? segmentCount - 1 : targetSegment;
        for (int segment = 0; segment <= lastSegment; segment++)
        {
            GetSegmentControlPoints(segment, out Vector3 p0, out Vector3 p1, out Vector3 p2, out Vector3 p3);
            // The target's segment is walked in two parts, so one sample falls on the target.
            int parts = closed && segment == targetSegment && targetT < 1f ? 2 : 1;
            for (int part = 0; part < parts; part++)
            {
                float fromT = part == 0 ? 0f : targetT;
                float toT = segment == targetSegment && part == 0 ? targetT : 1f;
                int steps = Mathf.Max(1, Mathf.CeilToInt((toT - fromT) * k_PathLutSteps));
                for (int i = segment == 0 && part == 0 ? 0 : 1; i <= steps; i++)
                {
                    float t = fromT + (toT - fromT) * i / steps;
                    Vector3 point = GreySplineMath.Bezier(p0, p1, p2, p3, t);
                    Vector3 next = PathForward(GreySplineMath.BezierTangent(p0, p1, p2, p3, t), mainAxis);
                    if (segment == 0 && part == 0 && i == 0) carried = firstRight = SeedRight(DeriveUp(mainAxis), next);
                    else
                    {
                        carried = TransportRight(forward, next, carried);
                        length += Vector3.Distance(previous, point);
                    }
                    forward = next;
                    previous = point;
                }
                if (segment == targetSegment && part == 0)
                {
                    position = previous;
                    right = carried;
                    targetForward = forward;
                    targetLength = length;
                }
            }
        }
        if (closed && length > 1e-6f)
            right = Quaternion.AngleAxis(LoopTwistDegrees(firstRight, carried, forward) * (targetLength / length), targetForward) * right;
        tangent = targetForward;
        up = Vector3.Cross(targetForward, right).normalized;
        return true;
    }

    /// <summary>
    /// Angle in degrees about the path that turns a cross-section right carried once round a closed path
    /// (<paramref name="carriedRight"/>) back onto the right it started as. <paramref name="forward"/> is the
    /// path direction at the loop's first vertex.
    /// </summary>
    static float LoopTwistDegrees(Vector3 firstRight, Vector3 carriedRight, Vector3 forward)
        => Vector3.SignedAngle(carriedRight, firstRight, forward);

    /// <summary>Segment and Bezier parameter of a path parameter.</summary>
    void BezierFromPathParam(float param, out int segment, out float t)
    {
        segment = Mathf.Clamp(Mathf.FloorToInt(param), 0, SegmentCount - 1);
        Span<float> lengths = stackalloc float[k_PathLutSteps + 1];
        float target = Mathf.Clamp01(param - segment) * SegmentLengthTable(segment, lengths);
        t = 1f;
        for (int i = 1; i <= k_PathLutSteps; i++)
        {
            if (lengths[i] < target) continue;
            float span = lengths[i] - lengths[i - 1];
            t = (i - 1 + (span > 1e-6f ? (target - lengths[i - 1]) / span : 0f)) / k_PathLutSteps;
            break;
        }
    }

    /// <summary>Fraction of a segment's length at a Bezier parameter on it.</summary>
    float SegmentLengthFraction(int segment, float t)
    {
        Span<float> lengths = stackalloc float[k_PathLutSteps + 1];
        return LengthFraction(lengths, SegmentLengthTable(segment, lengths), t);
    }

    /// <summary>Fraction of a segment's length at a Bezier parameter on it, from the segment's length table and its length.</summary>
    static float LengthFraction(ReadOnlySpan<float> lengths, float total, float t)
    {
        if (total < 1e-6f) return t;
        int last = lengths.Length - 1;
        float k = Mathf.Clamp01(t) * last;
        int i = Mathf.Min(Mathf.FloorToInt(k), last - 1);
        return Mathf.Lerp(lengths[i], lengths[i + 1], k - i) / total;
    }

    /// <summary>Local length of a segment.</summary>
    float SegmentLength(int segment)
    {
        Span<float> lengths = stackalloc float[k_PathLutSteps + 1];
        return SegmentLengthTable(segment, lengths);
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

    // ─── Spline sampling ────────────────────────────────────────

    struct SplineSample
    {
        public Vector3 position;
        public Vector3 tangent;
        public float girth;
        public float param; // segment index + fraction of that segment's length
        public float arcLen; // local path length from the path's start
    }

    // Samples of a segment's world length table.
    const int k_LengthSamples = 32;
    // One ring step per this many degrees a segment turns at length multiplier 1, whatever the density.
    const float k_DegreesPerRingStep = 15f;

    /// <summary>
    /// Rings along the spline. A segment gets one ring step per world unit of its length at density 1,
    /// plus one per <see cref="k_DegreesPerRingStep"/> degrees it turns, placed where it turns, both times
    /// the length multiplier; a density of 0 leaves only the bend rings.
    /// </summary>
    List<SplineSample> SampleSpline(float density)
    {
        int segCount = SegmentCount;
        var samples = new List<SplineSample>(segCount * 8 + 1);
        Matrix4x4 toWorld = transform.localToWorldMatrix;
        float lengthMultiplier = Mathf.Max(0.1f, _lengthSubdivMultiplier) * GetManagerLengthMultiplier();
#if UNITY_EDITOR
        if (BakingLod is { } level) lengthMultiplier *= level.PipeLength;
#endif
        float stepsPerUnit = density * lengthMultiplier;
        float stepsPerDegree = lengthMultiplier / k_DegreesPerRingStep;
        // Cumulative ring steps from the segment's start to each sample of its Bezier parameter: length
        // steps by world distance, plus turning steps where the segment bends. A straight stretch is
        // divided by its length alone.
        var stepsAt = new float[k_LengthSamples + 1];
        Span<float> lengths = stackalloc float[k_PathLutSteps + 1];
        // Local length of the segments before the current one.
        float lengthBefore = 0f;

        for (int seg = 0; seg < segCount; seg++)
        {
            var a = _vertices[seg];
            var b = PathVertex(seg + 1);

            GetSegmentControlPoints(seg, out Vector3 p0, out Vector3 p1, out Vector3 p2, out Vector3 p3);
            float segmentLength = SegmentLengthTable(seg, lengths);

            Vector3 prev = p0, prevDelta = Vector3.zero;
            for (int k = 1; k <= k_LengthSamples; k++)
            {
                Vector3 pos = GreySplineMath.Bezier(p0, p1, p2, p3, k / (float)k_LengthSamples);
                Vector3 delta = pos - prev;
                float turn = k > 1 ? Vector3.Angle(prevDelta, delta) : 0f;
                stepsAt[k] = stepsAt[k - 1] + toWorld.MultiplyVector(delta).magnitude * stepsPerUnit + turn * stepsPerDegree;
                prev = pos;
                prevDelta = delta;
            }
            float totalSteps = stepsAt[k_LengthSamples];
            int steps = Mathf.Clamp(Mathf.RoundToInt(totalSteps), 1, 4096);

            int cursor = 0;
            int startStep = (seg == 0) ? 0 : 1;
            for (int i = startStep; i <= steps; i++)
            {
                // The Bezier parameter where the ring steps reach the ring's share of the segment's total.
                float target = totalSteps * i / steps;
                while (cursor < k_LengthSamples - 1 && stepsAt[cursor + 1] < target) cursor++;
                float span = stepsAt[cursor + 1] - stepsAt[cursor];
                float t = i == 0 ? 0f : i == steps ? 1f
                    : totalSteps < 1e-6f ? i / (float)steps
                    : (cursor + (span > 1e-9f ? Mathf.Clamp01((target - stepsAt[cursor]) / span) : 0f)) / k_LengthSamples;
                float lengthFraction = LengthFraction(lengths, segmentLength, t);
                samples.Add(new SplineSample
                {
                    position = GreySplineMath.Bezier(p0, p1, p2, p3, t),
                    tangent  = GreySplineMath.BezierTangent(p0, p1, p2, p3, t),
                    girth    = Mathf.Lerp(a.girthMultiplier, b.girthMultiplier, t),
                    param    = seg + lengthFraction,
                    arcLen   = lengthBefore + lengthFraction * segmentLength,
                });
            }
            lengthBefore += segmentLength;
        }

        return samples;
    }

    /// <summary>
    /// Sides around the cross-section: one per world unit of its circumference at density 1 (times the
    /// girth multiplier), and never fewer than <see cref="RoundnessSides"/> asks for. The circumference
    /// uses the mean girth over the vertices and the object's mean scale, over the arc the pipe covers.
    /// </summary>
    int ComputeCircleSegments(float density)
    {
        float girthSum = 0f;
        for (int i = 0; i < _vertices.Count; i++) girthSum += Mathf.Max(0.001f, _vertices[i].girthMultiplier);
        Vector3 scale = transform.lossyScale;
        float meanScale = (Mathf.Abs(scale.x) + Mathf.Abs(scale.y) + Mathf.Abs(scale.z)) / 3f;
        float worldGirth = Mathf.Max(0.001f, _baseGirth) * (girthSum / _vertices.Count) * meanScale;

        float arcFraction = EffectiveArcSweepDegrees / 360f;
        float girthMultiplier = Mathf.Max(0.1f, _girthSubdivMultiplier) * GetManagerGirthMultiplier();
        int minSides = arcFraction >= 1f ? 3 : 1;
#if UNITY_EDITOR
        if (BakingLod is { } level)
        {
            girthMultiplier *= level.PipeGirth;
            // A side spanning 180 degrees or more collapses or reverses the cap triangles.
            if (arcFraction >= 0.5f) minSides = Mathf.Max(2, minSides);
        }
#endif
        int bySurface = Segments(2f * Mathf.PI * worldGirth * arcFraction, density * girthMultiplier);
        int byRoundness = Mathf.RoundToInt(RoundnessSides(worldGirth) * arcFraction * girthMultiplier);
        return Mathf.Max(minSides, bySurface, byRoundness);
    }

    /// <summary>
    /// Sides a closed tube of this girth (world units) needs to look round, whatever the density:
    /// 4 at 0.3, 8 at 1, 12 at 5, then 2 more per doubling.
    /// </summary>
    static float RoundnessSides(float girth)
    {
        if (girth <= 0.3f) return 4f;
        if (girth <= 1f) return Mathf.Lerp(4f, 8f, (girth - 0.3f) / 0.7f);
        if (girth <= 5f) return Mathf.Lerp(8f, 12f, (girth - 1f) / 4f);
        return 12f + 2f * Mathf.Log(girth / 5f, 2f);
    }

    float GetManagerLengthMultiplier()
    {
        var manager = GetComponentInParent<GreyPrimitiveManager>(includeInactive: true);
        return manager != null ? manager.GreypipeLengthSubdivMultiplier : 1f;
    }

    float GetManagerGirthMultiplier()
    {
        var manager = GetComponentInParent<GreyPrimitiveManager>(includeInactive: true);
        return manager != null ? manager.GreypipeGirthSubdivMultiplier : 1f;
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
        return transform.TransformDirection(GreySplineMath.BezierTangent(p0, p1, p2, p3, t));
    }

    public void GetSegmentControlPoints(int segmentIndex, out Vector3 p0, out Vector3 p1, out Vector3 p2, out Vector3 p3)
    {
        var a = _vertices[segmentIndex];
        var b = PathVertex(segmentIndex + 1);
        Quaternion frame = MainAxisFrameLocal;
        Vector3 aDir = frame * a.handleRotation * Vector3.forward;
        Vector3 bDir = frame * b.handleRotation * Vector3.forward;
        p0 = a.position;
        p1 = a.position + aDir * a.handleLength;
        p2 = b.position - bDir * b.handleLength;
        p3 = b.position;
    }

    // ─── Helpers ────────────────────────────────────────────────

    Vector3 DeriveUp(Vector3 forward)
    {
        Vector3 worldUp = Vector3.up;
        if (Mathf.Abs(Vector3.Dot(forward.normalized, worldUp)) > 0.99f)
            worldUp = Vector3.right;
        return Vector3.Cross(forward, Vector3.Cross(worldUp, forward)).normalized;
    }
}

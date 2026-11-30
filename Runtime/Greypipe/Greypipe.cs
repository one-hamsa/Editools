using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Pool;
using UnityEngine.Rendering;

public class Greypipe : GreyPrimitive
{
    // ─── Vertex data ────────────────────────────────────────────

    [Serializable]
    public struct SplineVertex
    {
        [Tooltip("Local-space position of this spline control point.")]
        public Vector3 position;

        [Tooltip("Bezier handle rotation expressed relative to the spline's Main Axis frame. " +
                 "Identity = handle aligned with the Main Axis. Both handles share this direction.")]
        public Quaternion handleRotation;

        [Tooltip("Length of both symmetric Bezier handles in local units.")]
        public float handleLength;

        [Tooltip("Local girth multiplier relative to the pipe's base girth. 1 = default.")]
        public float girthMultiplier;
    }

    [SerializeField]
    [Tooltip("Ordered list of spline control points defining the pipe's path. Minimum 2.")]
    List<SplineVertex> _vertices = DefaultVertices();

    // ─── Pipe parameters ────────────────────────────────────────

    [SerializeField]
    [Tooltip("Base radius of the pipe's circular cross-section in local units.")]
    float _baseGirth = 0.5f;

    [SerializeField]
    [Tooltip("Multiplier for ring density along the pipe's length. At 1 a ring step is about as long as a " +
             "box cell at the same density, in world units. Bends add rings whatever the density, also scaled by this.")]
    float _lengthSubdivMultiplier = 1f;

    [SerializeField]
    [Tooltip("Multiplier for the number of sides around the pipe. At 1 a side is about as wide as a box " +
             "cell at the same density, in world units, and never fewer than a pipe of that girth needs to look round.")]
    float _girthSubdivMultiplier = 1f;

    // Below one degree the cross-section collapses to nothing to sweep.
    const float k_MinArcDegrees = 1f;

    [SerializeField]
    [Range(k_MinArcDegrees, 360f)]
    [Tooltip("How much of the circular cross-section the pipe covers. 360 = a closed tube, " +
             "180 = an open half-pipe. The arc starts on the cross-section's local right and " +
             "sweeps toward its local up; rotate the object to aim the opening.")]
    float _arcDegrees = 360f;

    [SerializeField]
    [Tooltip("Close the first end (vertex 0) with a flat disc. With a Shell Width the cap is a wall of that thickness.")]
    bool _startCap;

    [SerializeField]
    [Tooltip("Close the last end with a flat disc. With a Shell Width the cap is a wall of that thickness.")]
    bool _endCap;

    [SerializeField]
    [Tooltip("Also render the pipe from the inside — adds a copy of every triangle with reversed " +
             "winding and negated normals. Doubles the vertex and triangle count. " +
             "Not used with a Shell Width above 0, which builds a real inner wall.")]
    bool _doubleSided;

    // The inner wall never closes: its radius stays at least this fraction of the outer wall's.
    const float k_MinInnerRadiusFraction = 0.05f;

    [SerializeField]
    [Min(0f)]
    [Tooltip("Thickness of the pipe's wall in local units. 0 = one surface with no thickness. Above 0 the " +
             "pipe is a hollow tube: an inner wall this far inside the outer one, flat faces closing the wall " +
             "at open ends and along the edges of an open arc, and caps as thick as the wall. Where the " +
             "width reaches the pipe's radius the inner wall keeps a small hole.")]
    float _shellWidth;

    // ─── Branch anchor ──────────────────────────────────────────

    [SerializeField]
    [HideInInspector]
    [Tooltip("Pipe the first vertex is linked to. While set, the first vertex is kept on that pipe's spline " +
             "at the link position. Empty = a free end.")]
    Greypipe _branchSource;

    [SerializeField]
    [HideInInspector]
    [Tooltip("Where the first vertex sits along the link source's spline, as segment index + " +
             "fraction of that segment's length.")]
    float _branchParam;

    [SerializeField]
    [HideInInspector]
    [Tooltip("Offset of the first vertex from the link source's spline, across the source's cross-section " +
             "there, in source local units: x along the cross-section's right, y along its up.")]
    Vector2 _branchOffset;

    [SerializeField]
    [HideInInspector]
    [Tooltip("Pipe the last vertex is linked to. While set, the last vertex is kept on that pipe's spline " +
             "at the link position. Empty = a free end.")]
    Greypipe _endBranchSource;

    [SerializeField]
    [HideInInspector]
    [Tooltip("Where the last vertex sits along the end link source's spline, as segment index + " +
             "fraction of that segment's length.")]
    float _endBranchParam;

    [SerializeField]
    [HideInInspector]
    [Tooltip("Offset of the last vertex from the end link source's spline, across the source's cross-section " +
             "there, in source local units: x along the cross-section's right, y along its up.")]
    Vector2 _endBranchOffset;

    [SerializeField]
    [HideInInspector]
    [Tooltip("Reverse index: pipes with a vertex linked to this pipe (first or last). Those vertices " +
             "follow it whenever this pipe is rebuilt.")]
    List<Greypipe> _branches = new List<Greypipe>();

    // ─── Shared spline ──────────────────────────────────────────

    [SerializeField]
    [HideInInspector]
    [Tooltip("Pipes that share this pipe's spline: all of them have the same vertices, each in its own local " +
             "space, and a spline edit to one is copied to the others. Every pipe of the set lists all the others.")]
    List<Greypipe> _sharedSplinePipes = new List<Greypipe>();

    // ─── Public accessors ───────────────────────────────────────

    public List<SplineVertex> Vertices => _vertices;

    public float BaseGirth
    {
        get => _baseGirth;
        set { _baseGirth = Mathf.Max(0.001f, value); }
    }

    public float LengthSubdivMultiplier
    {
        get => _lengthSubdivMultiplier;
        set { _lengthSubdivMultiplier = value; }
    }

    public float GirthSubdivMultiplier
    {
        get => _girthSubdivMultiplier;
        set { _girthSubdivMultiplier = value; }
    }

    public float ArcDegrees
    {
        get => _arcDegrees;
        set { _arcDegrees = Mathf.Clamp(value, k_MinArcDegrees, 360f); }
    }

    /// <summary>Cross-section sweep actually used by the mesh, clamped to the usable range.</summary>
    float EffectiveArcDegrees => Mathf.Clamp(_arcDegrees, k_MinArcDegrees, 360f);

    public bool StartCap
    {
        get => _startCap;
        set { _startCap = value; }
    }

    public bool EndCap
    {
        get => _endCap;
        set { _endCap = value; }
    }

    public bool DoubleSided
    {
        get => _doubleSided;
        set { _doubleSided = value; }
    }

    public float ShellWidth
    {
        get => _shellWidth;
        set { _shellWidth = Mathf.Max(0f, value); }
    }

    public int SegmentCount => _vertices != null ? Mathf.Max(0, _vertices.Count - 1) : 0;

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
        Vector3 before = index > 0 ? _vertices[index - 1].position : point;
        Vector3 after = index + 1 < _vertices.Count ? _vertices[index + 1].position : point;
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
        if (segmentIndex < 0 || segmentIndex >= _vertices.Count - 1) return;
        if (t <= 0.0001f || t >= 0.9999f) return; // An endpoint already has a vertex.

        var a = _vertices[segmentIndex];
        var b = _vertices[segmentIndex + 1];
        GetSegmentControlPoints(segmentIndex, out Vector3 p0, out Vector3 p1, out Vector3 p2, out Vector3 p3);
        GreySplineMath.FitInsertedHandle(p0, p1, p2, p3, t,
            out Vector3 position, out Vector3 direction, out float length);
        Vector3 localDirection = Quaternion.Inverse(MainAxisFrameLocal) * direction;
        float lengthFraction = SegmentLengthFraction(segmentIndex, t);

        _vertices.Insert(segmentIndex + 1, new SplineVertex
        {
            position = position,
            handleRotation = Quaternion.LookRotation(localDirection.normalized, Vector3.up),
            handleLength = length,
            girthMultiplier = Mathf.Lerp(a.girthMultiplier, b.girthMultiplier, t),
        });
        ShiftDependentParams(p => ParamAfterInsert(p, segmentIndex, lengthFraction));
    }

    public void ExtendFromEdge(int edgeIndex, Vector3 localPosition)
    {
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
            ShiftDependentParams(p => p + 1f);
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
        if (_vertices.Count <= 2) return false;
        Quaternion previousFrame = MainAxisFrameLocal;
        // Share of the two segments around the vertex that lies before it, by length. An end vertex has one segment only.
        float lengthFractionBefore = 0.5f;
        if (index > 0 && index < _vertices.Count - 1)
        {
            float before = SegmentLength(index - 1), after = SegmentLength(index);
            if (before + after > 1e-6f) lengthFractionBefore = before / (before + after);
        }
        _vertices.RemoveAt(index);
        PreserveHandleDirections(previousFrame);
        ShiftDependentParams(p => ParamAfterRemove(p, index, lengthFractionBefore));
        return true;
    }

    /// <summary>Keeps every linked pipe on the same stretch of this pipe after a vertex was added or removed.</summary>
    void ShiftDependentParams(Func<float, float> shift)
    {
        ShiftBranchParams(shift, SegmentCount);
        // The pipes sharing this spline get the same vertex change on the next rebuild.
        foreach (var pipe in _sharedSplinePipes)
        {
            // Legitimate filter: a deleted pipe stays in the list until the next rebuild drops it.
            if (pipe == null || pipe == this) continue;
            pipe.ShiftBranchParams(shift, SegmentCount);
        }
    }

    /// <summary>Shifts the anchors of the pipes linked to this pipe; <paramref name="segmentCount"/> is the spline's segment count after the vertex change.</summary>
    void ShiftBranchParams(Func<float, float> shift, int segmentCount)
    {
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

    // ─── Branch anchor API ──────────────────────────────────────
    // atEnd: false = the first vertex, true = the last vertex.

    /// <summary>True while the first (<paramref name="atEnd"/> false) or last vertex is kept on another pipe's spline.</summary>
    public bool IsAnchored(bool atEnd)
    {
        var source = AnchorSource(atEnd);
        return source != null && source != this;
    }

    public Greypipe AnchorSource(bool atEnd) => atEnd ? _endBranchSource : _branchSource;

    /// <summary>Moves an anchored vertex along its source pipe. Rebuild afterwards.</summary>
    public void SetAnchorParam(bool atEnd, float param)
    {
        if (atEnd) _endBranchParam = Mathf.Clamp(param, 0f, _endBranchSource.SegmentCount);
        else _branchParam = Mathf.Clamp(param, 0f, _branchSource.SegmentCount);
    }

    /// <summary>
    /// Offset of an anchored vertex from its source spline, across the source's cross-section there,
    /// in source local units: x along the cross-section's right, y along its up.
    /// </summary>
    public Vector2 GetAnchorOffset(bool atEnd) => atEnd ? _endBranchOffset : _branchOffset;

    /// <summary>Sets an anchored vertex's offset (see <see cref="GetAnchorOffset"/>). Rebuild afterwards.</summary>
    public void SetAnchorOffset(bool atEnd, Vector2 offset)
    {
        if (atEnd) _endBranchOffset = offset;
        else _branchOffset = offset;
    }

    /// <summary>
    /// World position of an anchored vertex and the right and up of its source's cross-section there,
    /// each as the world vector of one source local unit. False when that vertex is not anchored or
    /// the source has no path.
    /// </summary>
    public bool GetAnchorWorld(bool atEnd, out Vector3 point, out Vector3 right, out Vector3 up)
    {
        point = right = up = default;
        if (!IsAnchored(atEnd)) return false;
        var source = AnchorSource(atEnd);
        float param = atEnd ? _endBranchParam : _branchParam;
        if (!source.GetPathFrameLocal(param, out Vector3 position, out _, out Vector3 localRight, out Vector3 localUp))
            return false;
        Vector2 offset = GetAnchorOffset(atEnd);
        Transform from = source.transform;
        point = from.TransformPoint(position + localRight * offset.x + localUp * offset.y);
        right = from.TransformVector(localRight);
        up = from.TransformVector(localUp);
        return true;
    }

    /// <summary>Keeps the first or last vertex on <paramref name="source"/>'s spline at a path parameter and cross-section offset. Rebuild afterwards.</summary>
    public void LinkAnchor(bool atEnd, Greypipe source, float param, Vector2 offset)
    {
        UnlinkAnchor(atEnd);
        if (atEnd)
        {
            _endBranchSource = source;
            _endBranchParam = Mathf.Clamp(param, 0f, source.SegmentCount);
            _endBranchOffset = offset;
        }
        else
        {
            _branchSource = source;
            _branchParam = Mathf.Clamp(param, 0f, source.SegmentCount);
            _branchOffset = offset;
        }
        source.AddBranch(this);
    }

    /// <summary>Frees the first or last vertex. The pipe keeps its current shape.</summary>
    public void UnlinkAnchor(bool atEnd)
    {
        var source = AnchorSource(atEnd);
        if (atEnd) _endBranchSource = null;
        else _branchSource = null;
        // Legitimate filter: the source may have been deleted already, or still holds the other end.
        if (source != null && source != AnchorSource(!atEnd)) source._branches.Remove(this);
    }

    /// <summary>The live pipes with a vertex linked to this pipe (first or last).</summary>
    public void GetBranches(List<Greypipe> branches)
    {
        branches.Clear();
        foreach (var branch in _branches)
            if (branch != null && (branch._branchSource == this || branch._endBranchSource == this)) branches.Add(branch);
    }

    void AddBranch(Greypipe branch)
    {
        if (!_branches.Contains(branch)) _branches.Add(branch);
    }

    /// <summary>Puts the first or last vertex at its link position on the source pipe. Every handle keeps its direction.</summary>
    void AnchorVertex(bool atEnd)
    {
        // Legitimate filter: a source without a path gives no position to follow; the vertex stays where it is.
        if (!GetAnchorWorld(atEnd, out Vector3 point, out _, out _)) return;
        int index = atEnd ? _vertices.Count - 1 : 0;
        Vector3 local = transform.InverseTransformPoint(point);
        // A vertex already in place leaves the stored handle rotations untouched.
        if (_vertices[index].position != local) SetVertexPosition(index, local);
    }

    // ─── Shared spline API ──────────────────────────────────────

    /// <summary>True while at least one other pipe shares this pipe's spline.</summary>
    public bool SharesSpline
    {
        get
        {
            foreach (var pipe in _sharedSplinePipes)
                if (pipe != null && pipe != this) return true;
            return false;
        }
    }

    /// <summary>The live pipes that share this pipe's spline.</summary>
    public void GetSharedSplinePipes(List<Greypipe> pipes)
    {
        pipes.Clear();
        foreach (var pipe in _sharedSplinePipes)
            if (pipe != null && pipe != this) pipes.Add(pipe);
    }

    /// <summary>
    /// Makes this pipe share <paramref name="source"/>'s spline, together with every pipe that already
    /// shares it. This pipe takes the source's vertices; from then on a spline edit to any of them is
    /// copied to the others when the edited pipe is rebuilt. Rebuild afterwards.
    /// </summary>
    public void ShareSplineWith(Greypipe source)
    {
        UnshareSpline();
        source.GetSharedSplinePipes(_sharedSplinePipes);
        _sharedSplinePipes.Remove(this);
        _sharedSplinePipes.Add(source);
        foreach (var pipe in _sharedSplinePipes)
            if (!pipe._sharedSplinePipes.Contains(this)) pipe._sharedSplinePipes.Add(this);
        CopyVerticesFrom(source);
    }

    /// <summary>Stops sharing the spline. Every pipe keeps its current shape.</summary>
    public void UnshareSpline()
    {
        foreach (var pipe in _sharedSplinePipes)
        {
            // Legitimate filter: a deleted pipe has no list to leave.
            if (pipe != null && pipe != this) pipe._sharedSplinePipes.Remove(this);
        }
        _sharedSplinePipes.Clear();
    }

    /// <summary>
    /// A duplicated or restored pipe lists the pipes it shares a spline with while they do not list it.
    /// It joins them again and takes their vertices. True when that changed its vertices; it then needs a rebuild.
    /// </summary>
    public bool RejoinSharedSpline()
    {
        Greypipe unjoined = null;
        foreach (var pipe in _sharedSplinePipes)
        {
            // Legitimate filter: deleted pipes are dropped when the vertices are next copied.
            if (pipe == null || pipe == this || pipe._sharedSplinePipes.Contains(this)) continue;
            unjoined = pipe;
            break;
        }
        if (unjoined == null) return false;
        bool sameVertices = HasSameVertices(unjoined);
        ShareSplineWith(unjoined);
        return !sameVertices;
    }

    void CopyVerticesFrom(Greypipe source)
    {
        _vertices.Clear();
        _vertices.AddRange(source._vertices);
    }

    bool HasSameVertices(Greypipe other)
    {
        if (_vertices.Count != other._vertices.Count) return false;
        for (int i = 0; i < _vertices.Count; i++)
        {
            SplineVertex a = _vertices[i], b = other._vertices[i];
            // Exact comparison: == on vectors and quaternions is approximate and would leave small differences uncopied.
            if (!a.position.Equals(b.position) || !a.handleRotation.Equals(b.handleRotation)
                || a.handleLength != b.handleLength || a.girthMultiplier != b.girthMultiplier) return false;
        }
        return true;
    }

    // Set while a pipe copies its vertices to the pipes sharing its spline; a pipe rebuilt by that copy does not copy back.
    static bool s_copyingSharedSpline;

    /// <summary>Gives this pipe's vertices to every pipe sharing its spline and rebuilds the ones that changed.</summary>
    void CopySplineToSharedPipes()
    {
        if (s_copyingSharedSpline) return;
        s_copyingSharedSpline = true;
        try
        {
            for (int i = _sharedSplinePipes.Count - 1; i >= 0; i--)
            {
                var pipe = _sharedSplinePipes[i];
                // Deleted pipes are dropped.
                if (pipe == null || pipe == this)
                {
                    _sharedSplinePipes.RemoveAt(i);
                    continue;
                }
                if (pipe.HasSameVertices(this)) continue;
                pipe.CopyVerticesFrom(this);
                pipe.RebuildMesh();
#if UNITY_EDITOR
                UnityEditor.EditorUtility.SetDirty(pipe);
#endif
            }
        }
        finally
        {
            s_copyingSharedSpline = false;
        }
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
                    position = transform.TransformPoint(EvaluateBezier(p0, p1, p2, p3, t)),
                    param = segment + (total > 1e-6f ? lengths[i] / total : t),
                });
            }
        }
    }

    /// <summary>
    /// Local position, unit tangent and cross-section right and up of the path at a path parameter.
    /// The cross-section is carried along the path from the first vertex without twisting, as the
    /// mesh rings are. False when the pipe has no path.
    /// </summary>
    public bool GetPathFrameLocal(float param, out Vector3 position, out Vector3 tangent, out Vector3 right, out Vector3 up)
    {
        position = tangent = right = up = default;
        if (SegmentCount == 0) return false;
        BezierFromPathParam(param, out int targetSegment, out float targetT);
        Vector3 mainAxis = MainAxisLocal;
        Vector3 forward = default;
        for (int segment = 0; segment <= targetSegment; segment++)
        {
            GetSegmentControlPoints(segment, out Vector3 p0, out Vector3 p1, out Vector3 p2, out Vector3 p3);
            float endT = segment == targetSegment ? targetT : 1f;
            int steps = Mathf.Max(1, Mathf.CeilToInt(endT * k_PathLutSteps));
            for (int i = segment == 0 ? 0 : 1; i <= steps; i++)
            {
                float t = endT * i / steps;
                Vector3 next = PathForward(EvaluateBezierTangent(p0, p1, p2, p3, t), mainAxis);
                right = segment == 0 && i == 0 ? SeedRight(DeriveUp(mainAxis), next) : TransportRight(forward, next, right);
                forward = next;
            }
            if (segment == targetSegment) position = EvaluateBezier(p0, p1, p2, p3, endT);
        }
        tangent = forward;
        up = Vector3.Cross(forward, right).normalized;
        return true;
    }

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
        float total = SegmentLengthTable(segment, lengths);
        if (total < 1e-6f) return t;
        float k = Mathf.Clamp01(t) * k_PathLutSteps;
        int i = Mathf.Min(Mathf.FloorToInt(k), k_PathLutSteps - 1);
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
            Vector3 point = EvaluateBezier(p0, p1, p2, p3, i / (float)last);
            lengths[i] = lengths[i - 1] + Vector3.Distance(previous, point);
            previous = point;
        }
        return lengths[last];
    }

    // ─── GreyPrimitive overrides ─────────────────────────────────

    protected override void OnBeforeRebuild()
    {
        if (_vertices == null || _vertices.Count < 2)
            _vertices = DefaultVertices();
        RejoinSharedSpline();
        // A duplicated linked pipe is not in its source's reverse index yet.
        if (IsAnchored(false))
        {
            _branchSource.AddBranch(this);
            AnchorVertex(false);
        }
        if (IsAnchored(true))
        {
            _endBranchSource.AddBranch(this);
            AnchorVertex(true);
        }
    }

    // Set while this pipe rebuilds the pipes linked to it; ends reference cycles.
    [NonSerialized] bool _rebuildingDependents;

    protected override void OnAfterRebuild()
    {
        if (_rebuildingDependents) return;
        _rebuildingDependents = true;
        try
        {
            for (int i = _branches.Count - 1; i >= 0; i--)
            {
                var pipe = _branches[i];
                // Deleted pipes, pipes linked elsewhere and the entries a duplicated source copied are dropped.
                if (pipe == null || pipe == this || (pipe._branchSource != this && pipe._endBranchSource != this))
                    _branches.RemoveAt(i);
                else pipe.RebuildMesh();
            }
            CopySplineToSharedPipes();
        }
        finally
        {
            _rebuildingDependents = false;
        }
    }

    protected override void ResetToDefaults()
    {
        _vertices = DefaultVertices();
        _baseGirth = 0.5f;
        _arcDegrees = 360f;
        _startCap = false;
        _endCap = false;
        _doubleSided = false;
        _shellWidth = 0f;
    }

    protected override void GenerateMesh(Mesh mesh)
    {
        if (_vertices.Count < 2) return;

        Shape shape = BuildShape(ComputeEffectiveDensity());
        using var vertsScope = ListPool<Vector3>.Get(out var verts);
        using var normalsScope = ListPool<Vector3>.Get(out var normals);
        using var trisScope = ListPool<int>.Get(out var tris);
        using var gridsScope = ListPool<Grid>.Get(out var grids);
        using var fansScope = ListPool<Fan>.Get(out var fans);
        BuildSurfaces(shape, false, verts, normals, grids, fans);
        foreach (var grid in grids) AddGridTriangles(grid, tris);
        foreach (var fan in fans) AddFanTriangles(fan, tris);
        // A shell has a real inner wall, so only a pipe without one gets the inward copy.
        if (_doubleSided && _shellWidth <= 0f) AddInwardCopy(verts, normals, tris);

        mesh.Clear();
        mesh.indexFormat = verts.Count > 65535 ? IndexFormat.UInt32 : IndexFormat.UInt16;
        mesh.SetVertices(verts);
        mesh.SetNormals(normals);
        mesh.SetTriangles(tris, 0);
    }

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
        float arc = EffectiveArcDegrees;
        var shape = new Shape
        {
            rings = new Ring[samples.Count],
            sides = sides,
            directions = new Vector2[sides + 1],
            hollowFirst = hollowFirst,
            hollowLast = hollowLast,
            closedArc = arc >= 360f,
        };

        float angleStep = arc * Mathf.Deg2Rad / sides;
        for (int side = 0; side <= sides; side++)
            shape.directions[side] = new Vector2(Mathf.Cos(side * angleStep), Mathf.Sin(side * angleStep));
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
        return shape;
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
        float startDepth = _startCap ? _shellWidth : 0f, endDepth = _endCap ? _shellWidth : 0f;
        if (startDepth + endDepth > length * (1f - k_MinCavityFraction)) return;

        int cavityLast = samples.Count - 1;
        if (_endCap) cavityLast = AddSampleAt(samples, length - endDepth);
        int cavityFirst = 0;
        if (_startCap)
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

        AddEndFace(shape, true, includeHidden, verts, normals, grids, fans);
        AddEndFace(shape, false, includeHidden, verts, normals, grids, fans);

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

#if UNITY_EDITOR
    // ─── Boolean solid (editor bake) ────────────────────────────

    // Longest strip of quads handed to the Boolean as one piece to rebuild; a longer stretch is split.
    const int k_MaxStripQuads = 32;

    internal override bool HasSolidPatches => true;

    /// <summary>
    /// The pipe's closed solid: the outer wall and, with a shell, the inner wall and the faces between
    /// them. A pipe without a shell is solid to its path, closed by faces it does not render (its open ends,
    /// the edges of an open arc). The rings stay the pipe's own; <paramref name="ringSpacing"/> is not used.
    /// The solid comes in cells, one per ring step and side (<see cref="CsgSourcePatch.cell"/>): on a bent
    /// pipe every triangle of a wall has a plane of its own, and a CSG over all of them at once splits each
    /// wall by the planes of the others.
    /// </summary>
    internal override void AddSolidPatches(Matrix4x4 toRegion, List<Bounds> regions, bool draft, float ringSpacing,
        List<CsgSourcePatch> inside, List<CsgSourcePatch> outside)
    {
        // Legitimate filter: a pipe without a path has no solid.
        if (_vertices == null || _vertices.Count < 2) return;

        Shape shape = BuildShape(draft ? 0f : ComputeEffectiveDensity());
        using var vertsScope = ListPool<Vector3>.Get(out var verts);
        using var normalsScope = ListPool<Vector3>.Get(out var normals);
        using var gridsScope = ListPool<Grid>.Get(out var grids);
        using var fansScope = ListPool<Fan>.Get(out var fans);
        BuildSurfaces(shape, true, verts, normals, grids, fans);

        bool[] near = regions != null ? StepsNearRegions(shape, toRegion, regions) : null;
        int strips = 0;
        foreach (var grid in grids)
        {
            if (grid.alongPath) AddPathStrips(shape, grid, near, verts, normals, ref strips, inside, outside);
            else if (near == null || near[grid.step]) AddRingStrip(shape, grid, verts, normals, ref strips, inside);
            else if (outside != null) AddGridTrianglePatches(grid, true, verts, normals, outside);
        }
        foreach (var fan in fans)
        {
            // A cut reaches a face only through a ring step next to it, and both are then near. A face
            // between a near step and one that is not stays out of the cut: an internal cap closes the
            // near part there.
            bool cut = near == null || (near[fan.stepA] && near[fan.stepB]);
            if (cut) AddFanPatches(shape, fan, verts, normals, inside);
            else if (outside != null) AddFanPatches(shape, fan, verts, normals, outside);
        }

        // The faces that close each cell where no surface of the pipe does.
        for (int step = 0; step + 1 < shape.rings.Length; step++)
        {
            if (near != null && !near[step]) continue;
            AddCellRingFaces(shape, step, step, near, inside);
            AddCellRingFaces(shape, step, step + 1, near, inside);
            AddCellSideFaces(shape, step, inside);
        }
    }

    /// <summary>Id of the cell of the solid at a ring step and a side; never 0.</summary>
    static int CellId(in Shape shape, int step, int side) => 1 + step * shape.sides + side;

    internal override bool TryGetSolidBounds(Matrix4x4 toSpace, out Bounds bounds)
    {
        bounds = default;
        // Legitimate filter: a pipe without a path has no solid.
        if (_vertices == null || _vertices.Count < 2) return false;
        Shape shape = BuildShape(ComputeEffectiveDensity());
        bounds = RingBounds(shape.rings[0], toSpace);
        for (int i = 1; i < shape.rings.Length; i++) bounds.Encapsulate(RingBounds(shape.rings[i], toSpace));
        return true;
    }

    bool[] StepsNearRegions(in Shape shape, Matrix4x4 toRegion, List<Bounds> regions)
    {
        var ringBounds = new Bounds[shape.rings.Length];
        for (int i = 0; i < ringBounds.Length; i++) ringBounds[i] = RingBounds(shape.rings[i], toRegion);
        return StepsNearRegions(ringBounds, regions);
    }

    /// <summary>
    /// Bounds of a ring's outer wall in the space <paramref name="toSpace"/> maps local points into: those
    /// of the square around its circle.
    /// </summary>
    static Bounds RingBounds(in Ring ring, Matrix4x4 toSpace)
    {
        Vector3 right = ring.right * ring.radius, up = ring.up * ring.radius;
        var bounds = new Bounds(toSpace.MultiplyPoint3x4(ring.position + right + up), Vector3.zero);
        bounds.Encapsulate(toSpace.MultiplyPoint3x4(ring.position + right - up));
        bounds.Encapsulate(toSpace.MultiplyPoint3x4(ring.position - right + up));
        bounds.Encapsulate(toSpace.MultiplyPoint3x4(ring.position - right - up));
        return bounds;
    }

    /// <summary>
    /// A grid along the path, as one strip of quads per column of cells for the ring steps near the regions
    /// and as the render mesh's own triangles for the others.
    /// </summary>
    static void AddPathStrips(in Shape shape, in Grid grid, bool[] near, List<Vector3> verts, List<Vector3> normals,
        ref int strips, List<CsgSourcePatch> inside, List<CsgSourcePatch> outside)
    {
        for (int column = 0; column + 1 < grid.columns; column++)
        {
            int stripIndex = 0;
            for (int row = 0; row + 1 < grid.rows; row++)
            {
                if (near != null && !near[grid.step + row])
                {
                    stripIndex = 0;
                    if (outside != null) AddCellTrianglePatches(grid, row, column, false, verts, normals, outside);
                    continue;
                }
                if (stripIndex == 0 || stripIndex == k_MaxStripQuads) { strips++; stripIndex = 0; }
                GridCell(grid, row, column, out int a, out int b, out int c, out int d);
                int cell = CellId(shape, grid.step + row, grid.singleSide ? grid.side : column);
                // The quad's first axis runs along the path, and its two triangles face the way the grid does.
                inside.Add(grid.flip
                    ? QuadPatch(verts, normals, a, c, d, b, strips, stripIndex++, grid.surface, grid.kind, cell)
                    : QuadPatch(verts, normals, b, d, c, a, strips, stripIndex++, grid.surface, grid.kind, cell));
            }
        }
    }

    /// <summary>A flat face at one ring (the end of the wall), as a strip of quads around the pipe.</summary>
    static void AddRingStrip(in Shape shape, in Grid grid, List<Vector3> verts, List<Vector3> normals, ref int strips,
        List<CsgSourcePatch> inside)
    {
        int stripIndex = 0;
        for (int column = 0; column + 1 < grid.columns; column++)
        {
            if (stripIndex == 0 || stripIndex == k_MaxStripQuads) { strips++; stripIndex = 0; }
            GridCell(grid, 0, column, out int a, out int b, out int c, out int d);
            int cell = CellId(shape, grid.step, column);
            inside.Add(grid.flip
                ? QuadPatch(verts, normals, c, d, b, a, strips, stripIndex++, grid.surface, grid.kind, cell)
                : QuadPatch(verts, normals, a, b, d, c, strips, stripIndex++, grid.surface, grid.kind, cell));
        }
    }

    /// <summary>The render mesh's own triangles of a grid. <paramref name="flat"/> marks them as one flat face.</summary>
    static void AddGridTrianglePatches(in Grid grid, bool flat, List<Vector3> verts, List<Vector3> normals, List<CsgSourcePatch> target)
    {
        for (int row = 0; row + 1 < grid.rows; row++)
            for (int column = 0; column + 1 < grid.columns; column++)
                AddCellTrianglePatches(grid, row, column, flat, verts, normals, target);
    }

    static void AddCellTrianglePatches(in Grid grid, int row, int column, bool flat, List<Vector3> verts, List<Vector3> normals,
        List<CsgSourcePatch> target)
    {
        GridCell(grid, row, column, out int a, out int b, out int c, out int d);
        target.Add(TrianglePatch(verts, normals, a, grid.flip ? c : d, grid.flip ? d : c, grid.surface, grid.kind, flat, 0));
        target.Add(TrianglePatch(verts, normals, a, grid.flip ? d : b, grid.flip ? b : d, grid.surface, grid.kind, flat, 0));
    }

    static void AddFanPatches(in Shape shape, in Fan fan, List<Vector3> verts, List<Vector3> normals, List<CsgSourcePatch> target)
    {
        int center = fan.first + fan.rimCount;
        for (int side = 0; side + 1 < fan.rimCount; side++)
        {
            int a = fan.first + side, b = a + 1;
            target.Add(TrianglePatch(verts, normals, center, fan.reverse ? b : a, fan.reverse ? a : b, fan.surface, fan.kind, true,
                CellId(shape, fan.solidStep, side)));
        }
    }

    /// <summary>
    /// Closes the cells of one ring step at one of its two rings, where the pipe has no face of its own:
    /// between two steps that are both cut (a face between cells), and where the part of the pipe that
    /// takes part in the CSG begins or ends (an internal cap).
    /// </summary>
    static void AddCellRingFaces(in Shape shape, int step, int ringIndex, bool[] near, List<CsgSourcePatch> inside)
    {
        // The pipe's own end face closes the cells there.
        if (ringIndex == 0 || ringIndex == shape.rings.Length - 1) return;

        bool atStepStart = ringIndex == step;
        int neighbour = atStepStart ? step - 1 : step + 1;
        bool neighbourCut = near == null || near[neighbour];
        var kind = neighbourCut ? CsgSourceKind.CellFace : CsgSourceKind.InternalCap;
        bool hollow = shape.StepIsHollow(step);
        // Where the cavity ends at this ring and the face that ends it takes part in the cut, that face
        // closes the cells up to the inner wall.
        bool cavityEndsHere = !hollow && neighbourCut && shape.StepIsHollow(neighbour);

        Ring ring = shape.rings[ringIndex];
        Vector3 facing = atStepStart ? -ring.forward : ring.forward;
        for (int side = 0; side < shape.sides; side++)
        {
            Vector3 radial0 = ring.right * shape.directions[side].x + ring.up * shape.directions[side].y;
            Vector3 radial1 = ring.right * shape.directions[side + 1].x + ring.up * shape.directions[side + 1].y;
            Vector3 outer0 = ring.position + radial0 * ring.radius, outer1 = ring.position + radial1 * ring.radius;
            Vector3 inner0 = ring.position + radial0 * ring.innerRadius, inner1 = ring.position + radial1 * ring.innerRadius;
            int cell = CellId(shape, step, side), other = neighbourCut ? CellId(shape, neighbour, side) : 0;
            // A pipe with a cavity has a vertex at the inner wall's radius on every ring.
            if (shape.HasCavity) AddClosingQuad(inside, inner0, inner1, outer1, outer0, facing, kind, cell, other);
            if (hollow || cavityEndsHere) continue;
            if (shape.HasCavity) AddClosingTriangle(inside, ring.position, inner0, inner1, facing, kind, cell, other);
            else AddClosingTriangle(inside, ring.position, outer0, outer1, facing, kind, cell, other);
        }
    }

    /// <summary>
    /// Closes the cells of one ring step toward the sides next to them: a face from the outer wall to the
    /// inner wall where the step is hollow, and to the path where it is not.
    /// </summary>
    static void AddCellSideFaces(in Shape shape, int step, List<CsgSourcePatch> inside)
    {
        Ring a = shape.rings[step], b = shape.rings[step + 1];
        bool hollow = shape.StepIsHollow(step);
        for (int side = 0; side < shape.sides; side++)
            for (int end = 0; end < 2; end++)
            {
                int edge = side + end;
                // The arc's own edge face closes the first and the last side of an open arc.
                if (!shape.closedArc && (edge == 0 || edge == shape.sides)) continue;

                Vector2 direction = shape.directions[edge];
                Vector3 radialA = a.right * direction.x + a.up * direction.y, radialB = b.right * direction.x + b.up * direction.y;
                // The way the arc sweeps at this edge; the face on the side's first edge looks against it.
                Vector3 sweep = a.up * direction.x - a.right * direction.y;
                Vector3 facing = end == 0 ? -sweep : sweep;
                Vector3 outerA = a.position + radialA * a.radius, outerB = b.position + radialB * b.radius;
                Vector3 innerA = a.position + radialA * a.innerRadius, innerB = b.position + radialB * b.innerRadius;
                int cell = CellId(shape, step, side);
                // The side across the edge; a closed arc's last side meets its first.
                int other = CellId(shape, step, (side + (end == 0 ? shape.sides - 1 : 1)) % shape.sides);
                if (shape.HasCavity) AddClosingQuad(inside, innerA, innerB, outerB, outerA, facing, CsgSourceKind.CellFace, cell, other);
                if (hollow) continue;
                if (shape.HasCavity) AddClosingQuad(inside, a.position, b.position, innerB, innerA, facing, CsgSourceKind.CellFace, cell, other);
                else AddClosingQuad(inside, a.position, b.position, outerB, outerA, facing, CsgSourceKind.CellFace, cell, other);
            }
    }

    static void AddClosingQuad(List<CsgSourcePatch> target, Vector3 a, Vector3 b, Vector3 c, Vector3 d, Vector3 facing,
        CsgSourceKind kind, int cell, int otherCell)
    {
        AddClosingTriangle(target, a, b, c, facing, kind, cell, otherCell);
        AddClosingTriangle(target, a, c, d, facing, kind, cell, otherCell);
    }

    /// <summary>
    /// A triangle of a face that only closes a cell, wound to face <paramref name="facing"/>.
    /// <paramref name="otherCell"/> is the cell across a face between two cells.
    /// </summary>
    static void AddClosingTriangle(List<CsgSourcePatch> target, Vector3 a, Vector3 b, Vector3 c, Vector3 facing,
        CsgSourceKind kind, int cell, int otherCell)
    {
        if (Vector3.Dot(Vector3.Cross(b - a, c - a), facing) < 0f) (b, c) = (c, b);
        target.Add(new CsgSourcePatch
        {
            p0 = a, p1 = b, p2 = c, p3 = c,
            n0 = facing, n1 = facing, n2 = facing, n3 = facing,
            kind = kind,
            cell = cell,
            otherCell = otherCell,
        });
    }

    static CsgSourcePatch QuadPatch(List<Vector3> verts, List<Vector3> normals, int i0, int i1, int i2, int i3,
        int strip, int stripIndex, int surface, CsgSourceKind kind, int cell)
    {
        return new CsgSourcePatch
        {
            p0 = verts[i0], p1 = verts[i1], p2 = verts[i2], p3 = verts[i3],
            n0 = normals[i0], n1 = normals[i1], n2 = normals[i2], n3 = normals[i3],
            quad = true,
            strip = strip,
            stripIndex = stripIndex,
            cellsA = 1,
            cellsB = 1,
            surface = surface,
            kind = kind,
            cell = cell,
        };
    }

    static CsgSourcePatch TrianglePatch(List<Vector3> verts, List<Vector3> normals, int a, int b, int c,
        int surface, CsgSourceKind kind, bool flat, int cell)
    {
        return new CsgSourcePatch
        {
            p0 = verts[a], p1 = verts[b], p2 = verts[c], p3 = verts[c],
            n0 = normals[a], n1 = normals[b], n2 = normals[c], n3 = normals[c],
            flat = flat,
            surface = surface,
            kind = kind,
            cell = cell,
        };
    }
#endif

    // ─── Spline sampling ────────────────────────────────────────

    struct SplineSample
    {
        public Vector3 position;
        public Vector3 tangent;
        public float girth;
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
        int segCount = _vertices.Count - 1;
        var samples = new List<SplineSample>(segCount * 8 + 1);
        Matrix4x4 toWorld = transform.localToWorldMatrix;
        float lengthMultiplier = Mathf.Max(0.1f, _lengthSubdivMultiplier) * GetManagerLengthMultiplier();
        float stepsPerUnit = density * lengthMultiplier;
        float stepsPerDegree = lengthMultiplier / k_DegreesPerRingStep;
        // Cumulative ring steps from the segment's start to each sample of its Bezier parameter: length
        // steps by world distance, plus turning steps where the segment bends. A straight stretch is
        // divided by its length alone.
        var stepsAt = new float[k_LengthSamples + 1];

        for (int seg = 0; seg < segCount; seg++)
        {
            var a = _vertices[seg];
            var b = _vertices[seg + 1];

            GetSegmentControlPoints(seg, out Vector3 p0, out Vector3 p1, out Vector3 p2, out Vector3 p3);

            Vector3 prev = p0, prevDelta = Vector3.zero;
            for (int k = 1; k <= k_LengthSamples; k++)
            {
                Vector3 pos = EvaluateBezier(p0, p1, p2, p3, k / (float)k_LengthSamples);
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
                samples.Add(new SplineSample
                {
                    position = EvaluateBezier(p0, p1, p2, p3, t),
                    tangent  = EvaluateBezierTangent(p0, p1, p2, p3, t),
                    girth    = Mathf.Lerp(a.girthMultiplier, b.girthMultiplier, t),
                });
            }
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

        float arcFraction = EffectiveArcDegrees / 360f;
        float girthMultiplier = Mathf.Max(0.1f, _girthSubdivMultiplier) * GetManagerGirthMultiplier();
        int bySurface = Segments(2f * Mathf.PI * worldGirth * arcFraction, density * girthMultiplier);
        int byRoundness = Mathf.RoundToInt(RoundnessSides(worldGirth) * arcFraction * girthMultiplier);
        // A closed tube needs three sides to enclose anything; an open arc is fine as one strip.
        int minSides = arcFraction >= 1f ? 3 : 1;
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
        var manager = GetComponentInParent<GreyPrimitiveManager>();
        return manager != null ? manager.GreypipeLengthSubdivMultiplier : 1f;
    }

    float GetManagerGirthMultiplier()
    {
        var manager = GetComponentInParent<GreyPrimitiveManager>();
        return manager != null ? manager.GreypipeGirthSubdivMultiplier : 1f;
    }

    // ─── Bezier math ────────────────────────────────────────────

    static Vector3 EvaluateBezier(Vector3 p0, Vector3 p1, Vector3 p2, Vector3 p3, float t)
    {
        float u = 1f - t;
        return u * u * u * p0 + 3f * u * u * t * p1 + 3f * u * t * t * p2 + t * t * t * p3;
    }

    static Vector3 EvaluateBezierTangent(Vector3 p0, Vector3 p1, Vector3 p2, Vector3 p3, float t)
    {
        float u = 1f - t;
        return 3f * u * u * (p1 - p0) + 6f * u * t * (p2 - p1) + 3f * t * t * (p3 - p2);
    }

    // ─── Spline queries ─────────────────────────────────────────

    public Vector3 EvaluateSplineWorld(int segmentIndex, float t)
    {
        GetSegmentControlPoints(segmentIndex, out Vector3 p0, out Vector3 p1, out Vector3 p2, out Vector3 p3);
        return transform.TransformPoint(EvaluateBezier(p0, p1, p2, p3, t));
    }

    public Vector3 EvaluateSplineTangentWorld(int segmentIndex, float t)
    {
        GetSegmentControlPoints(segmentIndex, out Vector3 p0, out Vector3 p1, out Vector3 p2, out Vector3 p3);
        return transform.TransformDirection(EvaluateBezierTangent(p0, p1, p2, p3, t));
    }

    public void GetSegmentControlPoints(int segmentIndex, out Vector3 p0, out Vector3 p1, out Vector3 p2, out Vector3 p3)
    {
        var a = _vertices[segmentIndex];
        var b = _vertices[segmentIndex + 1];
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

    // ─── Defaults ────────────────────────────────────────────────

    /// <summary>
    /// Creates a straight pipe along local Z with the given total length, centered at the origin.
    /// Handle lengths are one third of the span for a uniform straight segment.
    /// </summary>
    public static List<SplineVertex> CreateDefaultVertices(float length)
    {
        float half = Mathf.Max(0.001f, length) * 0.5f;
        float hLen = half * (2f / 3f);
        return new List<SplineVertex>
        {
            new SplineVertex
            {
                position        = new Vector3(0f, 0f, -half),
                handleRotation  = Quaternion.identity,
                handleLength    = hLen,
                girthMultiplier = 1f,
            },
            new SplineVertex
            {
                position        = new Vector3(0f, 0f,  half),
                handleRotation  = Quaternion.identity,
                handleLength    = hLen,
                girthMultiplier = 1f,
            },
        };
    }

    const float k_DefaultLength = 5f;
    static List<SplineVertex> DefaultVertices() => CreateDefaultVertices(k_DefaultLength);
}

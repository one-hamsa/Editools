using System;
using System.Collections.Generic;
using UnityEngine;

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
    [Tooltip("Close the first end (vertex 0) with a flat disc.")]
    bool _startCap;

    [SerializeField]
    [Tooltip("Close the last end with a flat disc.")]
    bool _endCap;

    [SerializeField]
    [Tooltip("Also render the pipe from the inside — adds a copy of every triangle with reversed " +
             "winding and negated normals. Doubles the vertex and triangle count.")]
    bool _doubleSided;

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

        transform.position = newWorldPivot;
        transform.rotation = newWorldRot;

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

        _vertices.Insert(segmentIndex + 1, new SplineVertex
        {
            position = position,
            handleRotation = Quaternion.LookRotation(localDirection.normalized, Vector3.up),
            handleLength = length,
            girthMultiplier = Mathf.Lerp(a.girthMultiplier, b.girthMultiplier, t),
        });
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
        _vertices.RemoveAt(index);
        PreserveHandleDirections(previousFrame);
        return true;
    }

    // ─── GreyPrimitive overrides ─────────────────────────────────

    protected override void OnBeforeRebuild()
    {
        if (_vertices == null || _vertices.Count < 2)
            _vertices = DefaultVertices();
    }

    protected override void ResetToDefaults()
    {
        _vertices = DefaultVertices();
        _baseGirth = 0.5f;
        _arcDegrees = 360f;
        _startCap = false;
        _endCap = false;
        _doubleSided = false;
    }

    protected override void GenerateMesh(Mesh mesh)
    {
        int vertCount = _vertices.Count;
        if (vertCount < 2) return;

        float density = ComputeEffectiveDensity();

        var samples = SampleSpline(density);
        int ringCount = samples.Count;
        int circleSegs = ComputeCircleSegments(density);

        int vertsPerRing = circleSegs + 1;
        int capCount     = (_startCap ? 1 : 0) + (_endCap ? 1 : 0);
        // A cap gets its own copy of the end ring's rim so the disc's axial normal does not
        // flatten the tube's radial ones, plus one vertex for the fan center.
        int sideVerts    = ringCount * vertsPerRing + capCount * (vertsPerRing + 1);
        int sideTris     = (ringCount - 1) * circleSegs * 2 + capCount * circleSegs;
        // The inward copy needs its own vertices to carry the negated normals.
        int sides        = _doubleSided ? 2 : 1;

        var verts   = new Vector3[sideVerts * sides];
        var normals = new Vector3[sideVerts * sides];
        var tris    = new int[sideTris * 3 * sides];

        float angleStep = EffectiveArcDegrees * Mathf.Deg2Rad / circleSegs;

        Vector3 mainAxis = MainAxisLocal;
        Vector3 refUp = DeriveUp(mainAxis);

        // Parallel-transport (Bishop) frame state — carried ring-to-ring to avoid twists
        // when the path's tangent passes near the global up vector.
        Vector3 prevForward = Vector3.zero;
        Vector3 prevRight = Vector3.zero;

        // End-ring tangents, kept for the cap normals.
        Vector3 startForward = Vector3.zero;
        Vector3 endForward = Vector3.zero;

        for (int ring = 0; ring < ringCount; ring++)
        {
            var s = samples[ring];
            Vector3 forward = s.tangent.normalized;
            if (forward.sqrMagnitude < 0.0001f) forward = mainAxis;
            if (ring == 0) startForward = forward;
            if (ring == ringCount - 1) endForward = forward;

            Vector3 right;
            if (ring == 0)
            {
                // Seed the frame. If forward is parallel to refUp, fall back to an orthogonal axis.
                Vector3 seedUp = refUp;
                if (Mathf.Abs(Vector3.Dot(seedUp, forward)) > 0.999f)
                    seedUp = Mathf.Abs(forward.y) > 0.9f ? Vector3.right : Vector3.up;
                right = Vector3.Cross(seedUp, forward).normalized;
            }
            else
            {
                // Rotate the previous right by the minimal rotation that maps prevForward -> forward.
                right = Quaternion.FromToRotation(prevForward, forward) * prevRight;
                // Re-orthonormalize to prevent numerical drift.
                right = (right - Vector3.Dot(right, forward) * forward).normalized;
            }
            Vector3 up = Vector3.Cross(forward, right).normalized;

            prevForward = forward;
            prevRight = right;

            float radius = _baseGirth * s.girth;

            for (int seg = 0; seg <= circleSegs; seg++)
            {
                float angle = seg * angleStep;
                float cos = Mathf.Cos(angle);
                float sin = Mathf.Sin(angle);

                Vector3 offset = right * cos + up * sin;
                int vi = ring * vertsPerRing + seg;
                verts[vi]   = s.position + offset * radius;
                normals[vi] = offset;
            }
        }

        int tBase = 0;
        for (int ring = 0; ring < ringCount - 1; ring++)
        {
            for (int seg = 0; seg < circleSegs; seg++)
            {
                int curr = ring * vertsPerRing + seg;
                int next = curr + vertsPerRing;

                tris[tBase]     = curr;
                tris[tBase + 1] = next + 1;
                tris[tBase + 2] = next;
                tris[tBase + 3] = curr;
                tris[tBase + 4] = curr + 1;
                tris[tBase + 5] = next + 1;
                tBase += 6;
            }
        }

        int capVert = ringCount * vertsPerRing;
        if (_startCap)
            WriteCap(verts, normals, tris, ref capVert, ref tBase, 0, circleSegs,
                samples[0].position, -startForward, reverse: true);
        if (_endCap)
            WriteCap(verts, normals, tris, ref capVert, ref tBase, (ringCount - 1) * vertsPerRing, circleSegs,
                samples[ringCount - 1].position, endForward, reverse: false);

        if (_doubleSided) WriteInwardCopy(verts, normals, tris, sideVerts, tBase);

        mesh.Clear();
        mesh.vertices  = verts;
        mesh.normals   = normals;
        mesh.triangles = tris;
    }

    /// <summary>
    /// Writes one flat end disc: a copy of the end ring's rim plus a fan center, every vertex
    /// carrying the axial normal. <paramref name="reverse"/> flips the winding for the start cap,
    /// whose outward normal points against the path.
    /// </summary>
    static void WriteCap(Vector3[] verts, Vector3[] normals, int[] tris, ref int vBase, ref int tBase,
        int ringBase, int circleSegs, Vector3 center, Vector3 outward, bool reverse)
    {
        int rimCount  = circleSegs + 1;
        int centerIdx = vBase + rimCount;
        for (int seg = 0; seg < rimCount; seg++)
        {
            verts[vBase + seg]   = verts[ringBase + seg];
            normals[vBase + seg] = outward;
        }
        verts[centerIdx]   = center;
        normals[centerIdx] = outward;

        for (int seg = 0; seg < circleSegs; seg++)
        {
            int a = vBase + seg;
            int b = vBase + seg + 1;
            tris[tBase]     = centerIdx;
            tris[tBase + 1] = reverse ? b : a;
            tris[tBase + 2] = reverse ? a : b;
            tBase += 3;
        }

        vBase = centerIdx + 1;
    }

    /// <summary>
    /// Mirrors the geometry already written into the second half of the buffers: same positions,
    /// negated normals, reversed winding, so the pipe also renders from the inside.
    /// </summary>
    static void WriteInwardCopy(Vector3[] verts, Vector3[] normals, int[] tris, int vertCount, int indexCount)
    {
        for (int i = 0; i < vertCount; i++)
        {
            verts[vertCount + i]   = verts[i];
            normals[vertCount + i] = -normals[i];
        }

        for (int i = 0; i < indexCount; i += 3)
        {
            tris[indexCount + i]     = tris[i]     + vertCount;
            tris[indexCount + i + 1] = tris[i + 2] + vertCount;
            tris[indexCount + i + 2] = tris[i + 1] + vertCount;
        }
    }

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
    /// and one per <see cref="k_DegreesPerRingStep"/> degrees it turns at least, both times the length
    /// multiplier; a density of 0 leaves only the bend rings. The rings of a segment are evenly spaced by world distance.
    /// </summary>
    List<SplineSample> SampleSpline(float density)
    {
        int segCount = _vertices.Count - 1;
        var samples = new List<SplineSample>(segCount * 8 + 1);
        Matrix4x4 toWorld = transform.localToWorldMatrix;
        float lengthMultiplier = Mathf.Max(0.1f, _lengthSubdivMultiplier) * GetManagerLengthMultiplier();
        // World distance from the segment's start to each sample of its Bezier parameter.
        var worldLen = new float[k_LengthSamples + 1];

        for (int seg = 0; seg < segCount; seg++)
        {
            var a = _vertices[seg];
            var b = _vertices[seg + 1];

            GetSegmentControlPoints(seg, out Vector3 p0, out Vector3 p1, out Vector3 p2, out Vector3 p3);

            Vector3 prev = p0;
            for (int k = 1; k <= k_LengthSamples; k++)
            {
                Vector3 pos = EvaluateBezier(p0, p1, p2, p3, k / (float)k_LengthSamples);
                worldLen[k] = worldLen[k - 1] + toWorld.MultiplyVector(pos - prev).magnitude;
                prev = pos;
            }
            float segWorldLen = worldLen[k_LengthSamples];
            float turning = Vector3.Angle(p1 - p0, p2 - p1) + Vector3.Angle(p2 - p1, p3 - p2);
            int steps = Mathf.Clamp(
                Mathf.Max(Segments(segWorldLen, density * lengthMultiplier), Mathf.CeilToInt(turning * lengthMultiplier / k_DegreesPerRingStep)), 1, 4096);

            int cursor = 0;
            int startStep = (seg == 0) ? 0 : 1;
            for (int i = startStep; i <= steps; i++)
            {
                // The Bezier parameter at the ring's share of the segment's world length.
                float target = segWorldLen * i / steps;
                while (cursor < k_LengthSamples - 1 && worldLen[cursor + 1] < target) cursor++;
                float span = worldLen[cursor + 1] - worldLen[cursor];
                float t = i == 0 ? 0f : i == steps ? 1f
                    : (cursor + (span > 1e-6f ? Mathf.Clamp01((target - worldLen[cursor]) / span) : 0f)) / k_LengthSamples;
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

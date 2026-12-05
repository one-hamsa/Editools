using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Pool;
using UnityEngine.Rendering;
using UnityEngine.Serialization;

public partial class Greypipe : GreyPrimitive, IGreyGapPath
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

    [SerializeField]
    [Tooltip("The path is a loop: a last segment runs from the last vertex back to the first, and the pipe has no ends, so no end caps and no linked ends. Needs at least 3 vertices. Set in Edit Mode by dragging one end vertex onto the other.")]
    bool _closed;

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

    [SerializeField]
    [Tooltip("Tiling multiplier for the U texture coordinate. U spans 0-1 round the covered arc of the " +
             "pipe, whatever the girth. 1 = one texture repeat round the pipe. On an end face U spans " +
             "0-1 across the pipe's diameter instead.")]
    float _uvUMultiplier = 1f;

    [SerializeField]
    [Tooltip("Tiling multiplier for the V texture coordinate. V follows the spline and repeats once per " +
             "local unit of pipe length, so longer pipes tile more. This multiplier scales that repeat " +
             "density. On a closed pipe the repeats are rounded to a whole number, so the texture has no seam.")]
    float _uvVMultiplier = 1f;

    [SerializeField]
    [Tooltip("Added to the U texture coordinate after the U multiplier: slides the texture round the " +
             "pipe. 1 = one texture repeat.")]
    float _uvUOffset;

    [SerializeField]
    [Tooltip("Added to the V texture coordinate after the V multiplier: slides the texture along the " +
             "pipe. 1 = one texture repeat.")]
    float _uvVOffset;

    // Below one degree the cross-section collapses to nothing to sweep.
    const float k_MinArcDegrees = 1f;

    [SerializeField]
    [Range(0f, 360f)]
    [Tooltip("Angle in degrees where the covered slice of the cross-section begins. 0 = the cross-section's " +
             "local right; angles increase toward its local up. The slice runs from this angle up to Arc End " +
             "Degrees, wrapping through 360 when the end is lower than the start. Rotate the object to aim the opening.")]
    float _arcStartDegrees;

    [SerializeField]
    [FormerlySerializedAs("_arcDegrees")]
    [Range(0f, 360f)]
    [Tooltip("Angle in degrees where the covered slice of the cross-section ends. Start 0 and End 360 = a " +
             "closed tube; Start 0 and End 180 = an open half-pipe; Start 270 and End 90 = the half-pipe " +
             "across the 0/360 boundary. The slice is never narrower than 1 degree.")]
    float _arcEndDegrees = 360f;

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

    // ─── Gaps ───────────────────────────────────────────────────

    [SerializeField]
    [HideInInspector]
    [Tooltip("Stretches of the pipe with no mesh, as path parameter ranges (x = start, y = end; segment " +
             "index + fraction of that segment's length), sorted and not overlapping. Each side of a gap is " +
             "an open end of the pipe: with a Shell Width the wall is closed there, and Start Cap / End Cap do " +
             "not apply. The spline is unchanged. Set by MMB-dragging along the spline in Edit Mode.")]
    List<Vector2> _gaps = new List<Vector2>();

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

    public float UvUMultiplier
    {
        get => _uvUMultiplier;
        set { _uvUMultiplier = value; }
    }

    public float UvVMultiplier
    {
        get => _uvVMultiplier;
        set { _uvVMultiplier = value; }
    }

    public float UvUOffset
    {
        get => _uvUOffset;
        set { _uvUOffset = value; }
    }

    public float UvVOffset
    {
        get => _uvVOffset;
        set { _uvVOffset = value; }
    }

    public float ArcStartDegrees
    {
        get => _arcStartDegrees;
        set { _arcStartDegrees = Mathf.Clamp(value, 0f, 360f); }
    }

    public float ArcEndDegrees
    {
        get => _arcEndDegrees;
        set { _arcEndDegrees = Mathf.Clamp(value, 0f, 360f); }
    }

    /// <summary>Start angle actually used by the mesh, clamped to the usable range.</summary>
    float EffectiveArcStartDegrees => Mathf.Clamp(_arcStartDegrees, 0f, 360f);

    /// <summary>
    /// Angle the covered slice spans going up from the start to the end, through 360 when the end is
    /// lower than the start. At least <see cref="k_MinArcDegrees"/>, so equal angles give the thinnest slice.
    /// </summary>
    float EffectiveArcSweepDegrees
    {
        get
        {
            float sweep = Mathf.Clamp(_arcEndDegrees, 0f, 360f) - EffectiveArcStartDegrees;
            if (sweep < 0f) sweep += 360f;
            return Mathf.Clamp(sweep, k_MinArcDegrees, 360f);
        }
    }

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

    public int SegmentCount => _vertices == null ? 0 : IsClosed ? _vertices.Count : Mathf.Max(0, _vertices.Count - 1);

    // ─── Closed loop ────────────────────────────────────────────

    /// <summary>Fewest vertices a closed pipe has.</summary>
    public const int MinClosedVertices = 3;

    /// <summary>True while the pipe's spline is a loop: its last segment runs from the last vertex to the first.</summary>
    public bool IsClosed => _closed && _vertices != null && _vertices.Count >= MinClosedVertices;

    /// <summary>True when the pipe's two ends can be merged into a loop.</summary>
    public bool CanCloseLoop => !_closed && _vertices.Count > MinClosedVertices;

    /// <summary>
    /// Merges the last vertex into the first and makes the pipe a loop. The merged vertex keeps the first
    /// vertex's values, or with <paramref name="keepLast"/> the last vertex's. Both ends are unlinked.
    /// Path parameters keep their meaning: the last segment now ends on the first vertex. Rebuild afterwards.
    /// </summary>
    public void CloseLoop(bool keepLast)
    {
        if (!CanCloseLoop)
        {
            Debug.LogError($"[Greypipe] CloseLoop on '{name}': needs an open pipe with more than {MinClosedVertices} vertices, has {_vertices.Count}.", this);
            return;
        }
        Quaternion previousFrame = MainAxisFrameLocal;
        int last = _vertices.Count - 1;
        if (keepLast) _vertices[0] = _vertices[last];
        _vertices.RemoveAt(last);
        _closed = true;
        PreserveHandleDirections(previousFrame);
        UnlinkAnchor(false);
        UnlinkAnchor(true);
    }

    /// <summary>True when a new last segment can join the pipe's last vertex to its first.</summary>
    public bool CanCloseWithSegment => !_closed && _vertices.Count >= MinClosedVertices;

    /// <summary>
    /// Makes the pipe a loop and keeps every vertex: a new last segment runs from the last vertex to the
    /// first. Both ends are unlinked. Rebuild afterwards.
    /// </summary>
    public void CloseLoopWithSegment()
    {
        if (!CanCloseWithSegment)
        {
            Debug.LogError($"[Greypipe] CloseLoopWithSegment on '{name}': needs an open pipe with at least {MinClosedVertices} vertices, has {_vertices.Count}.", this);
            return;
        }
        _closed = true;
        UnlinkAnchor(false);
        UnlinkAnchor(true);
    }

    /// <summary>
    /// Opens a closed pipe at its first vertex: the loop's last segment ends on a new last vertex, a copy of
    /// the first. Path parameters keep their meaning. Rebuild afterwards.
    /// </summary>
    public void OpenLoop()
    {
        if (!IsClosed)
        {
            _closed = false;
            return;
        }
        Quaternion previousFrame = MainAxisFrameLocal;
        int loop = SegmentCount;
        _vertices.Add(_vertices[0]);
        _closed = false;
        PreserveHandleDirections(previousFrame);
        GreyPathGaps.SplitAtOpenedLoop(_gaps, loop);
    }

    /// <summary>Vertex at an index along the path; on a closed pipe the index after the last vertex is the first vertex.</summary>
    SplineVertex PathVertex(int index) => _vertices[index % _vertices.Count];

    // ─── GreyPrimitive overrides ─────────────────────────────────

    protected override void OnBeforeRebuild()
    {
        if (_vertices == null || _vertices.Count < 2)
            _vertices = DefaultVertices();
        RejoinSharedSpline();
        // A closed pipe has no end to keep on another pipe.
        if (IsClosed) return;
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
        _closed = false;
        _baseGirth = 0.5f;
        _arcStartDegrees = 0f;
        _arcEndDegrees = 360f;
        _startCap = false;
        _endCap = false;
        _doubleSided = false;
        _shellWidth = 0f;
    }

    protected override void GenerateMesh(Mesh mesh)
    {
        if (_vertices.Count < 2) return;

        using var piecesScope = ListPool<Shape>.Get(out var pieces);
        BuildPieces(ComputeEffectiveDensity(), pieces);
        using var vertsScope = ListPool<Vector3>.Get(out var verts);
        using var normalsScope = ListPool<Vector3>.Get(out var normals);
        using var uvsScope = ListPool<Vector2>.Get(out var uvs);
        using var trisScope = ListPool<int>.Get(out var tris);
        using var gridsScope = ListPool<Grid>.Get(out var grids);
        using var fansScope = ListPool<Fan>.Get(out var fans);
        foreach (var piece in pieces) BuildSurfaces(piece, false, verts, normals, uvs, grids, fans);
        foreach (var grid in grids) AddGridTriangles(grid, tris);
        foreach (var fan in fans) AddFanTriangles(fan, tris);
        // A shell has a real inner wall, so only a pipe without one gets the inward copy.
        if (_doubleSided && _shellWidth <= 0f) AddInwardCopy(verts, normals, uvs, tris);

        mesh.Clear();
        mesh.indexFormat = verts.Count > 65535 ? IndexFormat.UInt32 : IndexFormat.UInt16;
        mesh.SetVertices(verts);
        mesh.SetNormals(normals);
        mesh.SetUVs(0, uvs);
        mesh.SetTriangles(tris, 0);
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

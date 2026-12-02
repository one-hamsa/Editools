using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Pool;
using UnityEngine.Rendering;
using UnityEngine.Serialization;

public partial class Greypipe : GreyPrimitive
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

    public int SegmentCount => _vertices != null ? Mathf.Max(0, _vertices.Count - 1) : 0;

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

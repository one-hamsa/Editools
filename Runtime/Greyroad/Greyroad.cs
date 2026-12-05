using System;
using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// Procedural box-lofted road primitive. Shares Greypipe's spline and handle behavior,
/// but lofts a box cross-section (width x height) rather than a
/// circle, adds per-vertex Banking (twist around the tangent), and exposes 6 face-visibility
/// flags so the user can hide individual sides (top / bottom / left / right / start cap / end cap)
/// in the Grey Primitive panel (a ledge: MMB on its face handles in Edit Mode).
///
/// Default visible faces at spawn: Top + the two lateral sides. Bottom and end caps are hidden.
///
/// A road can be a ledge: it follows one edge of a source road over a range of the source's
/// length and is rebuilt whenever the source is (see the Ledge link section). A road can also
/// be a branch: its first vertex, its last vertex, or both, stay on other roads' splines (see the
/// Branch anchor section). Clones share one spline (see the Shared spline section).
/// Gaps hide the mesh over stretches of the path, with a cap on each side (see Gaps).
/// A closed road is a loop: its last vertex connects back to its first and it has no ends (see Closed loop).
/// The cross-section's corners can be offset from the box shape at both ends (see Corner offsets);
/// Edit Mode sets them by dragging a ledge's edges.
/// </summary>
public partial class Greyroad : GreyPrimitive, IGreyGapPath
{
    // ─── Face index constants ───────────────────────────────────

    public const int FaceTop       = 0;
    public const int FaceBottom    = 1;
    public const int FaceLeftSide  = 2;
    public const int FaceRightSide = 3;
    public const int FaceStartCap  = 4;
    public const int FaceEndCap    = 5;

    // ─── Vertex data ────────────────────────────────────────────

    [Serializable]
    public struct RoadVertex
    {
        [Tooltip("Local-space position of this spline control point.")]
        public Vector3 position;

        [Tooltip("Bezier handle direction in absolute local space. " +
                 "Identity = handle points along local +Z. Both handles share this direction.")]
        public Quaternion handleRotation;

        [Tooltip("Length of both symmetric Bezier handles in local units.")]
        public float handleLength;

        [Tooltip("Local width multiplier relative to the road's base width. 1 = default.")]
        public float widthMultiplier;

        [Tooltip("Sideways shift of the cross-section's centre from the spline along its width axis, in units of " +
                 "the road's base width. Lets one edge move without the other. 0 = centred on the spline.")]
        public float sideOffset;

        [Tooltip("Local height multiplier relative to the road's base height. 1 = default.")]
        public float heightMultiplier;

        [Tooltip("Banking (roll) of the road's cross-section at this vertex, in radians, " +
                 "around the spline tangent. 0 = horizontal (cross-section up matches world up).")]
        public float bankingAngle;
    }

    [SerializeField]
    [Tooltip("Ordered list of spline control points defining the road's path. Minimum 2.")]
    List<RoadVertex> _vertices = DefaultVertices();

    [SerializeField]
    [Tooltip("The path is a loop: a last segment runs from the last vertex back to the first, and the road has " +
             "no ends, so no end caps and no linked ends. Needs at least 3 vertices. Set in Edit Mode by dragging " +
             "one end vertex onto the other.")]
    bool _closed;

    // ─── Road parameters ────────────────────────────────────────

    [SerializeField]
    [Tooltip("Base width of the road's box cross-section in local units.")]
    float _baseWidth = 10f;

    [SerializeField]
    [Tooltip("Base height (thickness) of the road's box cross-section in local units.")]
    float _baseHeight = 2f;

    [SerializeField]
    [Tooltip("Multiplier for ring density along the road's length. At 1 a ring step is about as long as a " +
             "box cell at the same density, in world units. Bends add rings whatever the density, also scaled by this. " +
             "On a ledge it multiplies the source road's ring density (1 = same rings as the road).")]
    float _lengthSubdivMultiplier = 1f;

    [SerializeField]
    [Tooltip("Multiplier for subdivisions across the top/bottom faces. At 1 a cell is about as wide as a " +
             "box cell at the same density, measured on the road's mean width in world units.")]
    float _widthSubdivMultiplier = 1f;

    [SerializeField]
    [Tooltip("Multiplier for subdivisions across the left/right side faces. At 1 a cell is about as tall " +
             "as a box cell at the same density, measured on the road's mean height in world units.")]
    float _sideSubdivMultiplier = 1f;

    [SerializeField]
    [Range(0f, 1f)]
    [Tooltip("Smooths the road's path while passing through every vertex and keeping its width. " +
             "0 follows the authored Beziers; 1 uses a natural cubic through the vertices. " +
             "Intermediate values blend their tangents. Stored symmetric handles are unchanged. " +
             "Very tight vertex layouts can still make the inside edge overlap.")]
    float _splineSmoothing = 0f;

    [SerializeField]
    [Range(0f, 1f)]
    [Tooltip("Smooths banking and deliberately authored width/height changes between vertices, without overshoot. " +
             "Constant width values stay constant. Multiplies with the Grey Primitive Manager's Greyroad Edge Smoothing. " +
             "Use Spline Smoothing to smooth the road's path.")]
    float _edgeSmoothing = 1f;

    [SerializeField]
    [Range(0f, 1f)]
    [Tooltip("Relaxes (smooths) the banking/twist across the whole road. Unlike Edge Smoothing, " +
             "this lets the twist STRAY from the banking handles: 0 = banking passes exactly " +
             "through each handle's angle; higher values pull the in-between angles toward a smooth, " +
             "gentle twist so the outer rims flow instead of snapping to each handle; 1 = fully " +
             "relaxed (an even twist straight from the first handle to the last). Affects banking " +
             "only — width and height are untouched. The two end points keep their angle.")]
    float _bankingRelaxation = 0f;

    [SerializeField]
    [Tooltip("Tiling multiplier for the U texture coordinate. U spans 0-1 across the road's " +
             "full width (top-down projection), regardless of the actual width. 1 = one texture " +
             "repeat across the width. On a ledge every face spans 0-1 across itself instead.")]
    float _uvUMultiplier = 1f;

    [SerializeField]
    [Tooltip("Tiling multiplier for the V texture coordinate. V follows the spline and repeats " +
             "once per local unit of road length, so longer roads tile more. This multiplier " +
             "scales that repeat density.")]
    float _uvVMultiplier = 1f;

    [SerializeField]
    [Tooltip("Added to the U texture coordinate after the U multiplier: slides the texture across " +
             "the road's width. 1 = one texture repeat.")]
    float _uvUOffset;

    [SerializeField]
    [Tooltip("Added to the V texture coordinate after the V multiplier: slides the texture along " +
             "the road. 1 = one texture repeat.")]
    float _uvVOffset;

    [SerializeField]
    [Tooltip("6 flags controlling which faces are included in the mesh. " +
             "Toggled in the Grey Primitive panel; a ledge's by MMB on its face handles. " +
             "Indices: 0=Top, 1=Bottom, 2=LeftSide, 3=RightSide, 4=StartCap, 5=EndCap.")]
    bool[] _activeFaces = DefaultActiveFaces();

    [SerializeField]
    [HideInInspector]
    [Tooltip("Offsets of the cross-section's corners from the box shape, at the start and end of the road, in " +
             "local units along the cross-section's right, up and path direction; rings between the ends blend " +
             "them by length. Index bits: 1 = right side, 2 = top, 4 = end. Set by dragging a ledge's edges. " +
             "Empty = a plain box cross-section.")]
    Vector3[] _cornerOffsets = Array.Empty<Vector3>();

    // ─── Ledge link ─────────────────────────────────────────────

    [SerializeField]
    [HideInInspector]
    [Tooltip("Source road this road follows as a ledge. While set, the path is derived from one edge " +
             "of the source and the stored vertices are overwritten on every rebuild. Empty = a normal road.")]
    Greyroad _ledgeSource;

    [SerializeField]
    [HideInInspector]
    [Tooltip("Edge of the source road the ledge follows: +1 = right edge, -1 = left edge.")]
    int _ledgeSide = 1;

    [SerializeField]
    [HideInInspector]
    [Tooltip("Where the ledge starts along the source, as segment index + fraction of that segment's length.")]
    float _ledgeStart;

    [SerializeField]
    [HideInInspector]
    [Tooltip("Where the ledge ends along the source, as segment index + fraction of that segment's length.")]
    float _ledgeEnd = 1f;

    [SerializeField]
    [HideInInspector]
    [Tooltip("Ledge only: how far the ledge's inner side sits inside the source road's edge, in source " +
             "local units. 0 = flush with the edge; higher values overlap the road. Set by dragging the inner face.")]
    float _ledgeInset;

    [SerializeField]
    [HideInInspector]
    [Tooltip("Ledge only: height of the ledge's top above the source road's edge, in source local " +
             "units. 0 = level with the road. Set by dragging the top face.")]
    float _ledgeRise;

    [SerializeField]
    [HideInInspector]
    [Tooltip("Ledge only: lean of the ledge around its inner top edge, in degrees. 0 = vertical; " +
             "positive leans the top away from the road. Set by Ctrl-dragging the top face.")]
    float _ledgeTilt;

    [SerializeField]
    [HideInInspector]
    [Tooltip("Reverse index: ledges that follow this road. They are rebuilt whenever this road is.")]
    List<Greyroad> _ledges = new List<Greyroad>();

    [SerializeField]
    [HideInInspector]
    [Tooltip("Every face spans U 0-1 across itself, as on a ledge, instead of the top-down projection. " +
             "Set when a ledge is unlinked, so its texture mapping stays as it was.")]
    bool _perFaceUv;

    [SerializeField]
    [HideInInspector]
    [Tooltip("Multiplier on a ring's path length before the V texture coordinate is computed. 1 = the road's " +
             "own path length. Set when a ledge is unlinked: its V followed the source road's path length.")]
    float _uvPathLengthScale = 1f;

    [SerializeField]
    [HideInInspector]
    [Tooltip("Path length, in local units, added to a ring's scaled path length before the V texture coordinate " +
             "is computed. Set when a ledge is unlinked: its V started at its range start on the source road.")]
    float _uvPathLengthOffset;

    // ─── Branch anchor ──────────────────────────────────────────

    [SerializeField]
    [HideInInspector]
    [Tooltip("Road this road branches off. While set, the first vertex is kept on that road's spline " +
             "at the branch position. Empty = a free road.")]
    Greyroad _branchSource;

    [SerializeField]
    [HideInInspector]
    [Tooltip("Where the first vertex sits along the branch source's spline, as segment index + " +
             "fraction of that segment's length.")]
    float _branchParam;

    [SerializeField]
    [HideInInspector]
    [Tooltip("Sideways offset of the first vertex from the branch source's spline, along the source's " +
             "cross-section, in source local units. Positive = toward the source's right edge.")]
    float _branchOffset;

    [SerializeField]
    [HideInInspector]
    [Tooltip("Road the last vertex is linked to. While set, the last vertex is kept on that road's spline " +
             "at the end link position. Empty = a free end.")]
    Greyroad _endBranchSource;

    [SerializeField]
    [HideInInspector]
    [Tooltip("Where the last vertex sits along the end link source's spline, as segment index + " +
             "fraction of that segment's length.")]
    float _endBranchParam;

    [SerializeField]
    [HideInInspector]
    [Tooltip("Sideways offset of the last vertex from the end link source's spline, along the source's " +
             "cross-section, in source local units. Positive = toward the source's right edge.")]
    float _endBranchOffset;

    [SerializeField]
    [HideInInspector]
    [Tooltip("The linked first vertex's Bezier handle was set by hand: it keeps that direction instead of " +
             "following the branch source's surface. MMB on the handle in Edit Mode makes it follow again.")]
    bool _branchHandleOverridden;

    [SerializeField]
    [HideInInspector]
    [Tooltip("The linked first vertex's banking was set by hand: it keeps that angle instead of following " +
             "the branch source's up. MMB on the banking handle in Edit Mode makes it follow again.")]
    bool _branchBankingOverridden;

    [SerializeField]
    [HideInInspector]
    [Tooltip("The linked last vertex's Bezier handle was set by hand: it keeps that direction instead of " +
             "following the end link source's surface. MMB on the handle in Edit Mode makes it follow again.")]
    bool _endBranchHandleOverridden;

    [SerializeField]
    [HideInInspector]
    [Tooltip("The linked last vertex's banking was set by hand: it keeps that angle instead of following " +
             "the end link source's up. MMB on the banking handle in Edit Mode makes it follow again.")]
    bool _endBranchBankingOverridden;

    [SerializeField]
    [HideInInspector]
    [Tooltip("Reverse index: roads with a vertex linked to this road (first or last). Those vertices " +
             "follow it whenever this road is rebuilt.")]
    List<Greyroad> _branches = new List<Greyroad>();

    // ─── Shared spline ──────────────────────────────────────────

    [SerializeField]
    [HideInInspector]
    [Tooltip("Roads that share this road's spline: all of them have the same vertices, each in its own local " +
             "space, and a spline edit to one is copied to the others. Every road of the set lists all the others.")]
    List<Greyroad> _sharedSplineRoads = new List<Greyroad>();

    // ─── Gaps ───────────────────────────────────────────────────

    [SerializeField]
    [HideInInspector]
    [Tooltip("Stretches of the road with no mesh, as path parameter ranges (x = start, y = end; segment " +
             "index + fraction of that segment's length), sorted and not overlapping. Both sides of a gap " +
             "get a cap; the spline is unchanged. Set by MMB-dragging along the spline in Edit Mode. " +
             "A ledge has no gaps.")]
    List<Vector2> _gaps = new List<Vector2>();

    // ─── Public accessors ───────────────────────────────────────

    public List<RoadVertex> Vertices => _vertices;

    public float BaseWidth
    {
        get => _baseWidth;
        set { _baseWidth = Mathf.Max(0.001f, value); }
    }

    public float BaseHeight
    {
        get => _baseHeight;
        set { _baseHeight = Mathf.Max(0.001f, value); }
    }

    public float LengthSubdivMultiplier
    {
        get => _lengthSubdivMultiplier;
        set { _lengthSubdivMultiplier = value; }
    }

    public float WidthSubdivMultiplier
    {
        get => _widthSubdivMultiplier;
        set { _widthSubdivMultiplier = value; }
    }

    public float SideSubdivMultiplier
    {
        get => _sideSubdivMultiplier;
        set { _sideSubdivMultiplier = value; }
    }

    public float SplineSmoothing
    {
        get => _splineSmoothing;
        set => _splineSmoothing = Mathf.Clamp01(value);
    }

    public float EdgeSmoothing
    {
        get => _edgeSmoothing;
        set { _edgeSmoothing = Mathf.Clamp01(value); }
    }

    public float BankingRelaxation
    {
        get => _bankingRelaxation;
        set { _bankingRelaxation = Mathf.Clamp01(value); }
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
        set => _uvUOffset = value;
    }

    public float UvVOffset
    {
        get => _uvVOffset;
        set => _uvVOffset = value;
    }

    public bool[] ActiveFaces => _activeFaces;

    /// <summary>Bezier segments of the path. A closed road has one more: from the last vertex back to the first.</summary>
    public int SegmentCount => _vertices == null ? 0 : IsClosed ? _vertices.Count : Mathf.Max(0, _vertices.Count - 1);

    // ─── Closed loop ────────────────────────────────────────────

    /// <summary>Fewest vertices a closed road has.</summary>
    public const int MinClosedVertices = 3;

    /// <summary>True while the road's own spline is a loop. A ledge follows its source instead (see <see cref="IsClosedPath"/>).</summary>
    public bool IsClosed => _closed && !IsLedge && _vertices != null && _vertices.Count >= MinClosedVertices;

    /// <summary>True while the path the mesh is built from is a loop: a closed road, or a ledge that covers the whole of a closed source.</summary>
    public bool IsClosedPath => IsLedge
        ? _ledgeSource.IsClosed && _ledgeEnd - _ledgeStart >= _ledgeSource.SegmentCount - k_LoopRangeTolerance
        : IsClosed;

    // A range this close to both ends of a closed source's path covers the whole loop.
    const float k_LoopRangeTolerance = GreyPathGaps.LoopRangeTolerance;

    /// <summary>True when the road's two ends can be merged into a loop.</summary>
    public bool CanCloseLoop => !_closed && !IsLedge && _vertices.Count > MinClosedVertices;

    /// <summary>
    /// Merges the last vertex into the first and makes the road a loop. The merged vertex keeps the first
    /// vertex's values, or with <paramref name="keepLast"/> the last vertex's. Both ends are unlinked.
    /// Path parameters keep their meaning: the last segment now ends on the first vertex. Rebuild afterwards.
    /// </summary>
    public void CloseLoop(bool keepLast)
    {
        if (!CanCloseLoop)
        {
            Debug.LogError($"[Greyroad] CloseLoop on '{name}': needs an open road with more than {MinClosedVertices} vertices, has {_vertices.Count}.", this);
            return;
        }
        int last = _vertices.Count - 1;
        if (keepLast) _vertices[0] = _vertices[last];
        _vertices.RemoveAt(last);
        _closed = true;
        UnlinkAnchor(false);
        UnlinkAnchor(true);
    }

    /// <summary>True when a new last segment can join the road's last vertex to its first.</summary>
    public bool CanCloseWithSegment => !_closed && !IsLedge && _vertices.Count >= MinClosedVertices;

    /// <summary>
    /// Makes the road a loop and keeps every vertex: a new last segment runs from the last vertex to the
    /// first. Both ends are unlinked. Rebuild afterwards.
    /// </summary>
    public void CloseLoopWithSegment()
    {
        if (!CanCloseWithSegment)
        {
            Debug.LogError($"[Greyroad] CloseLoopWithSegment on '{name}': needs an open road with at least {MinClosedVertices} vertices, has {_vertices.Count}.", this);
            return;
        }
        _closed = true;
        UnlinkAnchor(false);
        UnlinkAnchor(true);
    }

    /// <summary>
    /// Opens a closed road at its first vertex: the loop's last segment ends on a new last vertex, a copy of
    /// the first. Path parameters keep their meaning. Rebuild afterwards.
    /// </summary>
    public void OpenLoop()
    {
        // Legitimate filter: an open road is already what the caller asks for.
        if (!IsClosed) { _closed = false; return; }
        int loop = SegmentCount;
        _vertices.Add(_vertices[0]);
        _closed = false;
        ClampRangesToOpenPath(loop);
    }

    /// <summary>Vertex at a path vertex index: on a closed road the index one past the last vertex is the first vertex again.</summary>
    RoadVertex PathVertex(int index) => _vertices[index % _vertices.Count];

    // ─── Corner offsets ─────────────────────────────────────────

    /// <summary>Cross-section corners that take an offset: four at the start, four at the end.</summary>
    public const int CornerCount = 8;

    bool HasCornerOffsets => _cornerOffsets != null && _cornerOffsets.Length == CornerCount;

    /// <summary>
    /// Offset of a cross-section corner from the box shape, in local units along the cross-section's
    /// right, up and path direction. Corner bits: 1 = right side, 2 = top, 4 = end.
    /// </summary>
    public Vector3 GetCornerOffset(int corner) => HasCornerOffsets ? _cornerOffsets[corner] : Vector3.zero;

    /// <summary>Sets a corner offset (see <see cref="GetCornerOffset"/>). Rebuild afterwards.</summary>
    public void SetCornerOffset(int corner, Vector3 offset)
    {
        if (!HasCornerOffsets) _cornerOffsets = new Vector3[CornerCount];
        _cornerOffsets[corner] = offset;
    }

    // ─── GreyPrimitive overrides ─────────────────────────────────

    protected override void OnBeforeRebuild()
    {
        if (_vertices == null || _vertices.Count < 2)
            _vertices = DefaultVertices();
        if (_activeFaces == null || _activeFaces.Length != 6)
            _activeFaces = DefaultActiveFaces();
        RejoinSharedSpline();
        // A duplicated ledge or branch is not in its source's reverse index yet.
        if (IsLedge) _ledgeSource.AddLedge(this);
        // A closed road has no end to keep on another road.
        bool closed = IsClosed;
        if (IsBranch && !closed)
        {
            _branchSource.AddBranch(this);
            AnchorVertex(_vertices, false);
        }
        if (IsEndBranch && !closed)
        {
            _endBranchSource.AddBranch(this);
            AnchorVertex(_vertices, true);
        }
        if (!closed) AnchorSharedSplineVertices();
    }

    /// <summary>
    /// Puts the first (<paramref name="atEnd"/> false) or last vertex of <paramref name="vertices"/> on the
    /// source road's mesh and matches the source's surface there, so the two meshes meet flush: the handle
    /// keeps only its direction within the source's surface plane and the cross-section up follows the
    /// source's up (banking). A handle or banking set by hand (see <see cref="IsAnchorHandleOverridden"/>)
    /// is kept. <paramref name="vertices"/> is this road's list or that of a road sharing its spline.
    /// </summary>
    void AnchorVertex(List<RoadVertex> vertices, bool atEnd)
    {
        var source = AnchorSource(atEnd);
        float param = atEnd ? _endBranchParam : _branchParam;
        int index = atEnd ? vertices.Count - 1 : 0;
        Transform from = source.transform, to = transform;
        var vertex = vertices[index];
        if (!source.GetSurfaceFrameLocal(param, GetAnchorOffset(atEnd), out Vector3 position, out _, out Vector3 sourceUp, out _))
        {
            // A degenerate source path has no surface to match; keep the vertex on its spline.
            vertex.position = to.InverseTransformPoint(from.TransformPoint(source.GetPathPointLocal(param)));
            vertices[index] = vertex;
            return;
        }
        vertex.position = to.InverseTransformPoint(from.TransformPoint(position));
        Vector3 up = to.InverseTransformVector(from.TransformVector(sourceUp)).normalized;

        Vector3 handle = vertex.handleRotation * Vector3.forward;
        if (!IsAnchorHandleOverridden(atEnd))
        {
            handle = Vector3.ProjectOnPlane(handle, up);
            if (handle.sqrMagnitude < 1e-8f && vertices.Count > 1)
            {
                // The handle points along the road: away from the start, toward the end.
                Vector3 along = index == 0 ? vertices[1].position - vertex.position : vertex.position - vertices[index - 1].position;
                handle = Vector3.ProjectOnPlane(along, up);
            }
            if (handle.sqrMagnitude > 1e-8f) vertex.handleRotation = Quaternion.LookRotation(handle.normalized, Vector3.up);
        }
        // The source's up, rolled around a hand-set handle that leaves the source's surface plane.
        Vector3 bankUp = Vector3.ProjectOnPlane(up, handle);
        if (!IsAnchorBankingOverridden(atEnd) && handle.sqrMagnitude > 1e-8f && bankUp.sqrMagnitude > 1e-8f)
        {
            handle.Normalize();
            Vector3 refUp = to.InverseTransformDirection(Vector3.up).normalized;
            ReferenceFrame(handle, refUp, out _, out Vector3 flatUp);
            vertex.bankingAngle = Vector3.SignedAngle(flatUp, bankUp, handle) * Mathf.Deg2Rad;
        }
        vertices[index] = vertex;
    }

    /// <summary>
    /// An end that another road of the shared spline anchors is anchored here the same way, so the
    /// vertices this road copies to that road are the ones it keeps.
    /// </summary>
    void AnchorSharedSplineVertices()
    {
        for (int end = 0; end < 2; end++)
        {
            bool atEnd = end == 1;
            if (IsAnchored(atEnd)) continue;
            foreach (var road in _sharedSplineRoads)
            {
                // Legitimate filter: deleted roads are dropped when the vertices are next copied.
                if (road == null || road == this || !road.IsAnchored(atEnd)) continue;
                road.AnchorVertex(_vertices, atEnd);
                break;
            }
        }
    }

    // Set while this road rebuilds its ledges and branches; ends reference cycles.
    [NonSerialized] bool _rebuildingDependents;

    protected override void OnAfterRebuild()
    {
        if (_rebuildingDependents) return;
        _rebuildingDependents = true;
        try
        {
            RebuildDependents(_ledges, ledges: true);
            RebuildDependents(_branches, ledges: false);
            CopySplineToSharedRoads();
        }
        finally
        {
            _rebuildingDependents = false;
        }
    }

    void RebuildDependents(List<Greyroad> dependents, bool ledges)
    {
        for (int i = dependents.Count - 1; i >= 0; i--)
        {
            var road = dependents[i];
            // Deleted roads, roads linked elsewhere and the entries a duplicated source copied are dropped.
            if (road == null || road == this
                || (ledges ? road._ledgeSource != this : road._branchSource != this && road._endBranchSource != this))
                dependents.RemoveAt(i);
            else road.RebuildMesh();
        }
    }

    protected override void ResetToDefaults()
    {
        _vertices    = DefaultVertices();
        _closed      = false;
        _baseWidth   = 10f;
        _baseHeight  = 2f;
        _splineSmoothing = 0f;
        _activeFaces = DefaultActiveFaces();
        _cornerOffsets = Array.Empty<Vector3>();
        ResetUnlinkedLedgeUv();
    }

    // ─── Defaults ────────────────────────────────────────────────

    public static List<RoadVertex> CreateDefaultVertices(float length)
    {
        float half = Mathf.Max(0.001f, length) * 0.5f;
        float hLen = half * (2f / 3f);
        return new List<RoadVertex>
        {
            new RoadVertex
            {
                position         = new Vector3(0f, 0f, -half),
                handleRotation   = Quaternion.identity,
                handleLength     = hLen,
                widthMultiplier  = 1f,
                heightMultiplier = 1f,
                bankingAngle     = 0f,
            },
            new RoadVertex
            {
                position         = new Vector3(0f, 0f,  half),
                handleRotation   = Quaternion.identity,
                handleLength     = hLen,
                widthMultiplier  = 1f,
                heightMultiplier = 1f,
                bankingAngle     = 0f,
            },
        };
    }

    const float k_DefaultLength = 5f;
    static List<RoadVertex> DefaultVertices() => CreateDefaultVertices(k_DefaultLength);

    /// <summary>
    /// Default visible faces at spawn: Top + the two lateral sides (perpendicular to the
    /// spline's main axis). Bottom and end caps are hidden.
    /// </summary>
    public static bool[] DefaultActiveFaces() => new bool[]
    {
        true,   // 0 Top
        false,  // 1 Bottom
        true,   // 2 LeftSide
        true,   // 3 RightSide
        false,  // 4 StartCap
        false,  // 5 EndCap
    };
}

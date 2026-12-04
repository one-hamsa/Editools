#if UNITY_EDITOR
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;
using UnityEngine.Pool;

/// <summary>
/// The sub-object selection as a set of points that another Scene View tool (Quick Transform) moves,
/// rotates and scales together. Box faces, edges and corners give their box corners, spline vertices
/// their positions and ledge faces, edges and corners their ledge corners; a point shared by several
/// selected elements counts once. Selected Bezier and banking handles are not points and take no part.
///
/// A transform always runs from the positions at <see cref="BeginSubSelectionTransform"/>:
/// <see cref="ApplySubSelectionTransform"/> on each drag event, <see cref="FinishSubSelectionTransform"/>
/// at the release, and <see cref="EndSubSelectionTransform"/> whenever the operation ends, finished or
/// dropped. The caller owns the undo group and holds GUIUtility.hotControl for the whole drag.
/// </summary>
static partial class GPEdit
{
    struct SubTransformPoint
    {
        public int owner;           // index into the owner list
        public SubKind kind;        // BoxVertex, SplineVertex or LedgeVertex: what index addresses
        public int index;           // box corner, spline vertex or ledge corner
        public Vector3 world;       // world position
        public Vector3 handleWorld; // spline vertex: Bezier handle vector toward higher vertex indices
        public Vector3 offset;      // ledge corner: its corner offset
        // Ledge corner: cross-section axes at the corner's end of the ledge, in ledge local units.
        public Vector3 rightLocal, upLocal, alongLocal;
    }

    static readonly Vector3[] s_subTransformCorners = new Vector3[8];
    static readonly List<Greyroad.PathFrame> s_subTransformFrames = new List<Greyroad.PathFrame>(128);

    // The transform in progress: points and owners as they were at its begin.
    static readonly List<SubTransformPoint> s_subTransformPoints = new List<SubTransformPoint>(32);
    static readonly List<GreyPrimitive> s_subTransformOwners = new List<GreyPrimitive>(8);
    static readonly List<GPSpline> s_subTransformSplines = new List<GPSpline>(8); // per owner; unset for a box or a ledge
    static bool s_subTransformApplied;         // undo is registered: at least one event was applied
    static bool s_subTransformPersistDeferred; // this transform opened the persistence deferral scope
    static bool s_subTransformHandlesMoved;    // an event rotated or scaled, so Bezier handles are written

    // ─── Reading the selection ──────────────────────────────────

    /// <summary>
    /// True while Edit Mode is on and the sub-object selection has at least one point to transform.
    /// Drops the entries of primitives that are no longer selected first.
    /// </summary>
    internal static bool HasSubSelectionPoints()
    {
        if (!Enabled || s_subSelection.Count == 0) return false;
        PruneSubSelectionToSelection();

        using var pointsScope = ListPool<SubTransformPoint>.Get(out var points);
        using var ownersScope = ListPool<GreyPrimitive>.Get(out var owners);
        GatherSubTransformPoints(points, owners);
        return points.Count > 0;
    }

    /// <summary>
    /// Adds the current world position of every point of the sub-object selection to
    /// <paramref name="points"/>, and the rotation of every primitive they belong to to
    /// <paramref name="ownerRotations"/>. False, adding nothing, while Edit Mode is off or the selection
    /// has no points.
    /// </summary>
    internal static bool CollectSubSelectionPoints(List<Vector3> points, List<Quaternion> ownerRotations)
    {
        if (!Enabled || s_subSelection.Count == 0) return false;

        using var gatheredScope = ListPool<SubTransformPoint>.Get(out var gathered);
        using var ownersScope = ListPool<GreyPrimitive>.Get(out var owners);
        GatherSubTransformPoints(gathered, owners);
        foreach (var point in gathered) points.Add(point.world);
        foreach (var owner in owners) ownerRotations.Add(owner.transform.rotation);
        return gathered.Count > 0;
    }

    /// <summary>Reads the points of the sub-object selection, each once, and the primitives they belong to.</summary>
    static void GatherSubTransformPoints(List<SubTransformPoint> points, List<GreyPrimitive> owners)
    {
        points.Clear();
        owners.Clear();
        foreach (var element in s_subSelection)
        {
            // Legitimate filter: a primitive deleted since it was selected.
            if (element.target == null) continue;
            switch (element.kind)
            {
                case SubKind.BoxFace:
                case SubKind.BoxEdge:
                case SubKind.BoxVertex:
                {
                    var box = (Greybox)element.target;
                    box.GetWorldCorners(s_subTransformCorners);
                    int owner = SubTransformOwnerIndex(owners, box);
                    if (element.kind == SubKind.BoxVertex)
                    {
                        AddBoxTransformPoint(points, owner, element.index);
                        break;
                    }
                    var corners = element.kind == SubKind.BoxFace
                        ? GPEditShared.FaceCornerIndices[element.index]
                        : GPEditShared.EdgeCornerIndices[element.index];
                    foreach (int corner in corners) AddBoxTransformPoint(points, owner, corner);
                    break;
                }
                case SubKind.SplineVertex:
                {
                    var sp = ProbeSpline(element.target);
                    int vertex = element.index;
                    // Legitimate filter: a vertex removed since it was selected, and a linked vertex, which
                    // stays on its source.
                    if (sp == null || vertex >= sp.Count || sp.IsAnchoredVertex(vertex)) break;
                    Transform t = sp.Transform;
                    Vector3 handleLocal = t.InverseTransformDirection(sp.GetHandleDirWorld(vertex)) * sp.GetHandleLength(vertex);
                    points.Add(new SubTransformPoint
                    {
                        owner = SubTransformOwnerIndex(owners, element.target),
                        kind = SubKind.SplineVertex,
                        index = vertex,
                        world = sp.GetWorldVertexPos(vertex),
                        handleWorld = t.TransformVector(handleLocal),
                    });
                    break;
                }
                case SubKind.LedgeFace:
                case SubKind.LedgeEdge:
                case SubKind.LedgeVertex:
                {
                    var ledge = (Greyroad)element.target;
                    // Legitimate filter: a ledge unlinked since it was selected, or whose source has no path to follow.
                    if (!ledge.IsLedge) break;
                    ledge.GetPathFramesWorld(s_subTransformFrames);
                    if (s_subTransformFrames.Count < 2) break;
                    int owner = SubTransformOwnerIndex(owners, ledge);
                    if (element.kind == SubKind.LedgeVertex)
                    {
                        AddLedgeTransformPoint(points, owner, ledge, element.index);
                        break;
                    }
                    var corners = element.kind == SubKind.LedgeFace
                        ? GPEditShared.FaceCornerIndices[element.index]
                        : GPEditShared.EdgeCornerIndices[element.index];
                    foreach (int corner in corners) AddLedgeTransformPoint(points, owner, ledge, corner);
                    break;
                }
            }
        }
    }

    static int SubTransformOwnerIndex(List<GreyPrimitive> owners, GreyPrimitive primitive)
    {
        for (int i = 0; i < owners.Count; i++)
            if (ReferenceEquals(owners[i], primitive)) return i;
        owners.Add(primitive);
        return owners.Count - 1;
    }

    static bool HasSubTransformPoint(List<SubTransformPoint> points, int owner, int index)
    {
        foreach (var point in points)
            if (point.owner == owner && point.index == index) return true;
        return false;
    }

    /// <summary>Adds a box corner once. Expects s_subTransformCorners to hold the box's world corners.</summary>
    static void AddBoxTransformPoint(List<SubTransformPoint> points, int owner, int corner)
    {
        if (HasSubTransformPoint(points, owner, corner)) return;
        points.Add(new SubTransformPoint
        {
            owner = owner,
            kind = SubKind.BoxVertex,
            index = corner,
            world = s_subTransformCorners[corner],
        });
    }

    /// <summary>Adds a ledge corner once. Expects s_subTransformFrames to hold the ledge's path frames.</summary>
    static void AddLedgeTransformPoint(List<SubTransformPoint> points, int owner, Greyroad ledge, int corner)
    {
        if (HasSubTransformPoint(points, owner, corner)) return;
        var frame = s_subTransformFrames[(corner & 4) != 0 ? s_subTransformFrames.Count - 1 : 0];
        Transform t = ledge.transform;
        points.Add(new SubTransformPoint
        {
            owner = owner,
            kind = SubKind.LedgeVertex,
            index = corner,
            world = SectionCorner(frame, corner),
            offset = ledge.GetCornerOffset(corner),
            // The inverse of how the frame was built from the corner offsets.
            rightLocal = t.InverseTransformVector(frame.halfRight).normalized,
            upLocal = -t.InverseTransformVector(frame.drop).normalized,
            alongLocal = t.InverseTransformDirection(frame.tangent).normalized,
        });
    }

    // ─── Transform ──────────────────────────────────────────────

    /// <summary>
    /// Records the points of the sub-object selection as the start of a transform. Changes nothing yet.
    /// <paramref name="center"/> is the average of the points. False when there is no point to transform.
    /// </summary>
    internal static bool BeginSubSelectionTransform(out Vector3 center)
    {
        EndSubSelectionTransform();
        center = default;
        if (!Enabled || s_subSelection.Count == 0) return false;

        GatherSubTransformPoints(s_subTransformPoints, s_subTransformOwners);
        if (s_subTransformPoints.Count == 0)
        {
            s_subTransformOwners.Clear();
            return false;
        }

        // The selection holds one kind at a time, so every owner is a spline or none is.
        bool splines = s_subTransformPoints[0].kind == SubKind.SplineVertex;
        foreach (var owner in s_subTransformOwners)
            s_subTransformSplines.Add(splines ? CreateSplineBinding(owner) : null);

        Vector3 sum = Vector3.zero;
        foreach (var point in s_subTransformPoints) sum += point.world;
        center = sum / s_subTransformPoints.Count;
        return true;
    }

    /// <summary>
    /// Puts every point at its start position transformed in world space: <paramref name="linear"/>
    /// (rotation and scale) around <paramref name="pivot"/>, then <paramref name="translation"/>. A
    /// rotation or scale also turns and resizes the Bezier handles of the spline vertices. The first
    /// call registers undo under <paramref name="undoName"/>.
    /// </summary>
    internal static void ApplySubSelectionTransform(Matrix4x4 linear, Vector3 pivot, Vector3 translation, string undoName)
    {
        if (!s_subTransformApplied) RegisterSubTransformUndo(undoName);
        // Once written, handles are written on every event, so a transform that returns to identity restores them.
        if (!linear.isIdentity) s_subTransformHandlesMoved = true;

        foreach (var point in s_subTransformPoints)
        {
            var owner = s_subTransformOwners[point.owner];
            // Legitimate filter: a primitive deleted under the drag.
            if (owner == null) continue;
            Transform t = owner.transform;
            Vector3 world = pivot + linear.MultiplyVector(point.world - pivot) + translation;
            switch (point.kind)
            {
                case SubKind.BoxVertex:
                    ((Greybox)owner).Corners[point.index] = t.InverseTransformPoint(world);
                    break;
                case SubKind.SplineVertex:
                    s_subTransformSplines[point.owner].SetLocalVertexPos(point.index, t.InverseTransformPoint(world));
                    break;
                case SubKind.LedgeVertex:
                {
                    Vector3 local = t.InverseTransformVector(world - point.world);
                    var section = new Vector3(Vector3.Dot(local, point.rightLocal), Vector3.Dot(local, point.upLocal),
                        Vector3.Dot(local, point.alongLocal));
                    ((Greyroad)owner).SetCornerOffset(point.index, point.offset + section);
                    break;
                }
            }
        }

        // A pipe stores handle directions relative to its main axis, which follows the vertex positions,
        // so handles are set after every position.
        if (s_subTransformHandlesMoved)
            foreach (var point in s_subTransformPoints)
            {
                var sp = s_subTransformSplines[point.owner];
                // Legitimate filter: box and ledge corners have no handle; a spline deleted under the drag.
                if (sp == null || sp.Obj == null) continue;
                Vector3 handleLocal = sp.Transform.InverseTransformVector(linear.MultiplyVector(point.handleWorld));
                float length = handleLocal.magnitude;
                // Legitimate filter: a scale to zero along the handle leaves no direction; the handle keeps its last one.
                if (length < 1e-5f) continue;
                sp.SetHandleDirLocal(point.index, handleLocal / length);
                sp.SetHandleLength(point.index, length);
            }

        for (int i = 0; i < s_subTransformOwners.Count; i++)
        {
            var owner = s_subTransformOwners[i];
            if (owner == null) continue; // deleted under the drag
            owner.RebuildMesh();
            EditorUtility.SetDirty(owner);
            if (!(owner is Greybox box)) continue;
            // Corners welded to the moved ones follow, and Booleans the box feeds are re-cut.
            foreach (var point in s_subTransformPoints)
                if (point.owner == i) GreyboxSeamSolver.SyncCorner(box, point.index);
            GreyBooleanOrchestrator.ReBakeFrom(box);
        }
    }

    static void RegisterSubTransformUndo(string undoName)
    {
        s_subTransformApplied = true;
        GreyboxSeamSolver.BeginUndoScope(undoName);
        // Meshes are persisted once, when the transform ends.
        if (!GreyPrimitive.IsPersistenceDeferred)
        {
            GreyPrimitive.BeginDeferredPersist();
            s_subTransformPersistDeferred = true;
        }
        for (int i = 0; i < s_subTransformOwners.Count; i++)
        {
            var owner = s_subTransformOwners[i];
            if (owner == null) continue; // deleted since the begin
            // A spline's pivot is recentered at the finish.
            if (s_subTransformSplines[i] != null) Undo.RecordObject(owner.transform, undoName);
            Undo.RegisterCompleteObjectUndo(owner, undoName);
        }
    }

    /// <summary>
    /// Completes the transform at the release: recenters the pivots of the changed primitives, as their
    /// own Edit Mode drags do, and ends the transform. Call before the undo group is collapsed.
    /// </summary>
    internal static void FinishSubSelectionTransform()
    {
        if (s_subTransformApplied)
            for (int i = 0; i < s_subTransformOwners.Count; i++)
            {
                var owner = s_subTransformOwners[i];
                if (owner == null) continue; // deleted under the drag
                var sp = s_subTransformSplines[i];
                if (sp != null)
                {
                    Undo.RecordObject(sp.Transform, "Recenter");
                    Undo.RecordObject(sp.Obj, "Recenter");
                    sp.RecenterPivot();
                    sp.Rebuild();
                    EditorUtility.SetDirty(sp.Obj);
                    EditorUtility.SetDirty(sp.Transform);
                }
                else if (owner is Greybox box && GreyPrimitiveSettings.AutoUpdatePivot)
                    GreyPrimitiveEditor.RecenterGreyboxPivot(box);
            }
        EndSubSelectionTransform();
    }

    /// <summary>Ends the transform in progress, if any, leaving the points where they are. Safe to call at any time.</summary>
    internal static void EndSubSelectionTransform()
    {
        if (s_subTransformPersistDeferred)
        {
            s_subTransformPersistDeferred = false;
            GreyPrimitive.EndDeferredPersist();
        }
        s_subTransformApplied = false;
        s_subTransformHandlesMoved = false;
        s_subTransformPoints.Clear();
        s_subTransformOwners.Clear();
        s_subTransformSplines.Clear();
    }
}
#endif

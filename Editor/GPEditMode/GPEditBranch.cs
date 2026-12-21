#if UNITY_EDITOR
using UnityEditor;
using UnityEngine;

/// <summary>
/// Branch roads: RMB on a road's spline inserts a vertex on a click, and on a drag pulls a new
/// road out of that point. The new road's first vertex stays on the source road's spline at the
/// same place along it (the branch anchor on <see cref="Greyroad"/>); nothing else is shared.
/// Link (Grey Primitive panel) does the same for an existing road: a selected first or last vertex
/// moves to the nearest point on the top of the road clicked next and stays there.
/// </summary>
static partial class GPEdit
{
    static Greyroad s_spBranch;        // created road; unset until the press passes the drag threshold
    static Greyroad s_spBranchSource;
    static int      s_spBranchSegment;
    static float    s_spBranchT;       // Bezier parameter on the segment, used by the click's vertex insert
    static Vector2  s_spBranchPress;

    static void StartSplineBranch(Greyroad source, int segment, float t, Vector2 mousePos)
    {
        s_spDrag = SpDrag.Branch;
        s_spBranch = null;
        s_spBranchSource = source;
        s_spBranchSegment = segment;
        s_spBranchT = t;
        s_spBranchPress = mousePos;
        s_spVertex = -1;
    }

    static void ApplySplineBranch(Vector2 mousePos)
    {
        if (s_spBranch == null)
        {
            // A press that never becomes a drag is a click.
            if (Vector2.Distance(mousePos, s_spBranchPress) < GPEditShared.DragStartPx) return;
            CreateBranchRoad();
        }
        var xform = s_sp.Transform;
        Vector3 end = xform.InverseTransformPoint(xform.TransformPoint(s_spStartLocalPos) + s_spCoordinates.Update(mousePos));
        s_sp.SetLocalVertexPos(1, end);
        s_sp.ResetHandle(0);
        s_sp.ResetHandle(1);
    }

    /// <summary>Creates the branch road with both vertices on the anchor and rebinds the drag to its end vertex.</summary>
    static void CreateBranchRoad()
    {
        const string label = "Branch Road";
        var source = s_spBranchSource;
        Undo.IncrementCurrentGroup();
        s_spUndoGroup = Undo.GetCurrentGroup();
        Undo.SetCurrentGroupName(label);

        float param = source.PathParamFromBezier(s_spBranchSegment, s_spBranchT);
        // The anchor sits on the centre of the source's cross-section, which a side offset moves off the spline.
        Vector3 anchorLocalOnSource = source.GetPathFrameLocal(param, out Vector3 centre, out _, out _, out _)
            ? centre : source.GetPathPointLocal(param);
        Vector3 anchorWorld = source.transform.TransformPoint(anchorLocalOnSource);

        // Beside the source, outside its ledge folder and outside any Boolean or compound it feeds.
        Transform parent = source.transform.parent;
        if (IsLedgeGroupFolder(parent, source)) parent = parent.parent;
        while (parent != null && parent.TryGetComponent<GreyPrimitive>(out _)) parent = parent.parent;

        var go = GreyPrimitiveSettings.PlacePrimitive<Greyroad>(source.name + " Branch", anchorWorld,
            source.transform.rotation, parent, meshCollider: source.GetComponent<MeshCollider>() != null, select: false);
        var branch = CopyPrimitiveSettings<Greyroad>(source, go);
        branch.BaseWidth = source.BaseWidth;
        branch.BaseHeight = source.BaseHeight;
        branch.SplineSmoothing = source.SplineSmoothing;
        for (int face = 0; face < 6; face++) branch.ActiveFaces[face] = source.ActiveFaces[face];
        Vector3 anchorLocal = go.transform.InverseTransformPoint(anchorWorld);
        var vertices = branch.Vertices;
        for (int i = 0; i < vertices.Count; i++)
        {
            var vertex = vertices[i];
            vertex.position = anchorLocal;
            vertices[i] = vertex;
        }

        Undo.RegisterCompleteObjectUndo(source, label);
        branch.LinkAsBranch(source, param);
        branch.RebuildMesh();
        EditorUtility.SetDirty(source);
        EditorUtility.SetDirty(branch);

        var sourceSpline = CreateSplineBinding(source);
        s_spBranch = branch;
        s_sp = CreateSplineBinding(branch);
        s_spVertex = 1;
        s_spStartLocalPos = anchorLocal;
        s_spCoordinates.Begin(anchorWorld, s_spBranchPress,
            SplineCoordinates(sourceSpline, s_spBranchSegment, false), SplineCoordinates(sourceSpline, s_spBranchSegment, true));
    }

    // Ctrl offset drag of a branch start: a line across the source road through the anchor.
    static bool    s_spAnchorOffsetMode;
    static Vector3 s_spAnchorLinePoint;
    static Vector3 s_spAnchorLineDir;
    static float   s_spAnchorUnit;        // world length of one source local unit along the line
    static float   s_spAnchorStartOffset;
    static float   s_spAnchorStartDist;

    /// <summary>Starts sliding a linked first or last vertex along its source road.</summary>
    static void StartBranchAnchorSlide(GPSpline sp, int vertex, Vector2 mousePos)
    {
        BeginSplineUndo(sp, "Slide Linked Vertex");
        s_spDrag = SpDrag.AnchorSlide;
        s_spVertex = vertex;
        s_spAnchorOffsetMode = Event.current.control;
        if (s_spAnchorOffsetMode) CaptureBranchOffsetLine((Greyroad)sp.Obj, vertex != 0, mousePos);
    }

    /// <summary>
    /// Moves a linked first or last vertex to the point of its source road's spline nearest the
    /// cursor; with Ctrl, moves it sideways across the source road instead. Switching Ctrl
    /// mid-drag continues from where the vertex is.
    /// </summary>
    static void ApplyBranchAnchorSlide(Vector2 mousePos)
    {
        var road = (Greyroad)s_sp.Obj;
        bool atEnd = s_spVertex != 0;
        // Legitimate filter: the source can be deleted during the drag; the vertex is then free.
        if (!road.IsAnchored(atEnd)) return;

        bool control = Event.current.control;
        if (control != s_spAnchorOffsetMode)
        {
            s_spAnchorOffsetMode = control;
            if (control) CaptureBranchOffsetLine(road, atEnd, mousePos);
        }
        if (s_spAnchorOffsetMode)
        {
            float distance = GPEditShared.ProjectRayOntoLine(HandleUtility.GUIPointToWorldRay(mousePos), s_spAnchorLinePoint, s_spAnchorLineDir);
            road.SetAnchorOffset(atEnd, s_spAnchorStartOffset + (distance - s_spAnchorStartDist) / s_spAnchorUnit);
            return;
        }

        road.AnchorSource(atEnd).GetPathFramesWorld(s_ldSourceFrames);
        // Legitimate filter: no part of the source path is in front of the camera.
        if (NearestOnPath(s_ldSourceFrames, 0, mousePos, out float param, out _) == float.MaxValue) return;
        road.SetAnchorParam(atEnd, param);
    }

    /// <summary>Starts a Ctrl offset drag from the linked vertex's current position. Stays in slide mode when the source has no cross-section there.</summary>
    static void CaptureBranchOffsetLine(Greyroad road, bool atEnd, Vector2 mousePos)
    {
        if (!road.GetAnchorWorld(atEnd, out s_spAnchorLinePoint, out Vector3 sideways) || sideways.sqrMagnitude < 1e-12f)
        {
            s_spAnchorOffsetMode = false;
            return;
        }
        s_spAnchorUnit = sideways.magnitude;
        s_spAnchorLineDir = sideways / s_spAnchorUnit;
        s_spAnchorStartOffset = road.GetAnchorOffset(atEnd);
        s_spAnchorStartDist = GPEditShared.ProjectRayOntoLine(HandleUtility.GUIPointToWorldRay(mousePos), s_spAnchorLinePoint, s_spAnchorLineDir);
    }

    /// <summary>Arrow across the source road at a linked first or last vertex, shown while Ctrl is held.</summary>
    static void DrawBranchOffsetArrow(Greyroad road, bool atEnd)
    {
        if (!road.GetAnchorWorld(atEnd, out Vector3 point, out Vector3 sideways)) return;
        DrawCoordinates(point, sideways, Vector3.zero, -1);
    }

    /// <summary>Frees a road's linked first or last vertex; the road keeps its shape. One undo step.</summary>
    internal static void UnlinkBranch(Greyroad road, bool atEnd)
    {
        const string label = "Unlink Road";
        var source = road.AnchorSource(atEnd);
        Undo.IncrementCurrentGroup();
        int group = Undo.GetCurrentGroup();
        Undo.SetCurrentGroupName(label);
        Undo.RegisterCompleteObjectUndo(road, label);
        Undo.RegisterCompleteObjectUndo(source, label);
        road.UnlinkAnchor(atEnd);
        GreyPrimitiveEditor.RebuildPrimitiveAndDependents(road);
        EditorUtility.SetDirty(road);
        EditorUtility.SetDirty(source);
        Undo.CollapseUndoOperations(group);
    }

    // ─── Link a road end to another road ────────────────────────

    static Greyroad s_linkRoad;    // road whose end vertex is being linked; unset while no link pick is active
    static bool     s_linkAtEnd;   // the last vertex is being linked (else the first)
    static Greyroad s_linkTarget;  // road under the cursor the vertex would link to; unset when there is none
    static float    s_linkParam;
    static float    s_linkOffset;
    static Vector3  s_linkPoint;
    static readonly GameObject[] s_linkIgnore = new GameObject[1];

    /// <summary>True while Link waits for a click on the road to link to.</summary>
    internal static bool LinkPickActive => s_linkRoad != null;

    /// <summary>
    /// The end vertex Link acts on: the first or last vertex of <paramref name="road"/> when it is the
    /// only sub-selected element and is not linked already. A closed road has no end.
    /// </summary>
    internal static bool GetLinkableRoadEnd(Greyroad road, out bool atEnd)
    {
        atEnd = false;
        if (road.IsLedge || road.IsClosed || s_subSelection.Count != 1) return false;
        var element = s_subSelection[0];
        if (element.kind != SubKind.SplineVertex || !ReferenceEquals(element.target, road)) return false;
        int last = road.Vertices.Count - 1;
        if (element.index != 0 && element.index != last) return false;
        atEnd = element.index != 0;
        return !road.IsAnchored(atEnd);
    }

    /// <summary>Starts a link pick: the next LMB click on another road links the end vertex to it.</summary>
    internal static void BeginRoadLink(Greyroad road, bool atEnd)
    {
        s_linkRoad = road;
        s_linkAtEnd = atEnd;
        s_linkTarget = null;
        SceneView.RepaintAll();
    }

    internal static void CancelRoadLink()
    {
        s_linkRoad = null;
        s_linkTarget = null;
        SceneView.RepaintAll();
    }

    /// <summary>Scene View events during a link pick: the cursor finds the road and point, an LMB click links, Esc cancels.</summary>
    static void HandleRoadLinkPick(Event e, SceneView sv)
    {
        // Legitimate filter: the road can be deleted or deselected during the pick.
        if (s_linkRoad == null || !Selection.Contains(s_linkRoad.gameObject))
        {
            CancelRoadLink();
            return;
        }
        if (e.type == EventType.KeyDown && e.keyCode == KeyCode.Escape)
        {
            CancelRoadLink();
            e.Use();
            return;
        }
        // Claim plain clicks so they do not pick or deselect objects.
        HandleUtility.AddDefaultControl(GUIUtility.GetControlID(FocusType.Passive));

        bool click = e.type == EventType.MouseDown && e.button == 0 && !e.alt;
        if (e.type == EventType.MouseMove || click) FindRoadLinkTarget(e.mousePosition);
        if (click)
        {
            if (s_linkTarget != null) LinkRoadEnd(s_linkRoad, s_linkAtEnd, s_linkTarget, s_linkParam, s_linkOffset);
            CancelRoadLink();
            e.Use();
            return;
        }
        if (e.type == EventType.MouseMove) sv.Repaint();
        if (e.type == EventType.Repaint) DrawRoadLinkPick();
    }

    /// <summary>Finds the road under the cursor that the vertex can link to, and the point on it nearest the vertex.</summary>
    static void FindRoadLinkTarget(Vector2 mouse)
    {
        s_linkTarget = null;
        s_linkIgnore[0] = s_linkRoad.gameObject;
        var picked = HandleUtility.PickGameObject(mouse, false, s_linkIgnore);
        // Legitimate filter: nothing under the cursor.
        if (picked == null) return;
        if (GreyPrimitive.IsGeneratedLodChild(picked.transform)) picked = picked.transform.parent.gameObject;
        // A road that is cut by a Boolean is drawn by its Boolean Result; the click on the result means that road.
        GreyPrimitive primitive = picked.GetComponent<GreyPrimitive>();
        while (primitive is GreyBooleanResult result) primitive = result.Subject;
        // Legitimate filter: something other than a road under the cursor.
        if (!(primitive is Greyroad target)) return;
        // A ledge follows its source, and a road linked to this one would form a loop.
        if (target.IsLedge || target.AnchorSource(false) == s_linkRoad || target.AnchorSource(true) == s_linkRoad) return;
        if (!NearestOnRoadTop(target, LinkVertexWorld(), out s_linkParam, out s_linkOffset, out s_linkPoint)) return;
        s_linkTarget = target;
    }

    static Vector3 LinkVertexWorld()
    {
        var vertices = s_linkRoad.Vertices;
        return s_linkRoad.transform.TransformPoint(vertices[s_linkAtEnd ? vertices.Count - 1 : 0].position);
    }

    /// <summary>
    /// Point of a road's top surface nearest a world point, kept between the road's edges: its path
    /// parameter and sideways offset in the road's local units (+ = right). False when the road has no path.
    /// </summary>
    static bool NearestOnRoadTop(Greyroad road, Vector3 world, out float param, out float offset, out Vector3 point)
    {
        param = offset = 0f;
        point = default;
        road.GetPathFramesWorld(s_ldSourceFrames);
        var frames = s_ldSourceFrames;
        float best = float.MaxValue;
        for (int i = 0; i < frames.Count - 1; i++)
        {
            Vector3 a = frames[i].position, ab = frames[i + 1].position - a;
            float t = ab.sqrMagnitude < 1e-12f ? 0f : Mathf.Clamp01(Vector3.Dot(world - a, ab) / ab.sqrMagnitude);
            Vector3 centre = a + ab * t;
            Vector3 halfRight = Vector3.Lerp(frames[i].halfRight, frames[i + 1].halfRight, t);
            float across = halfRight.sqrMagnitude < 1e-12f ? 0f
                : Mathf.Clamp(Vector3.Dot(world - centre, halfRight) / halfRight.sqrMagnitude, -1f, 1f);
            Vector3 candidate = centre + halfRight * across;
            float distance = (world - candidate).sqrMagnitude;
            if (distance >= best) continue;
            best = distance;
            point = candidate;
            param = Mathf.Lerp(frames[i].param, frames[i + 1].param, t);
            // The fraction across the half width, in local units.
            offset = across * road.transform.InverseTransformVector(halfRight).magnitude;
        }
        return best < float.MaxValue;
    }

    /// <summary>Links the end vertex to the target road at the picked point, as one undo step.</summary>
    static void LinkRoadEnd(Greyroad road, bool atEnd, Greyroad target, float param, float offset)
    {
        const string label = "Link Road End";
        Undo.IncrementCurrentGroup();
        int group = Undo.GetCurrentGroup();
        Undo.SetCurrentGroupName(label);
        Undo.RegisterCompleteObjectUndo(road, label);
        Undo.RegisterCompleteObjectUndo(target, label);
        road.LinkAnchor(atEnd, target, param, offset);
        GreyPrimitiveEditor.RebuildPrimitiveAndDependents(road);
        EditorUtility.SetDirty(road);
        EditorUtility.SetDirty(target);
        Undo.CollapseUndoOperations(group);
        ClearSubSelection();
    }

    /// <summary>The vertex being linked and, over a road it can link to, a dotted line to the point it would move to.</summary>
    static void DrawRoadLinkPick()
    {
        Vector3 vertex = LinkVertexWorld();
        var previousZ = Handles.zTest;
        Handles.zTest = UnityEngine.Rendering.CompareFunction.Always;
        GPEditShared.DrawDot(vertex, GPEditShared.Create, 0.07f);
        if (s_linkTarget != null)
        {
            Handles.color = GPEditShared.Create;
            Handles.DrawDottedLine(vertex, s_linkPoint, 4f);
            GPEditShared.DrawDot(s_linkPoint, GPEditShared.Create, 0.07f);
        }
        Handles.zTest = previousZ;
    }

    /// <summary>Release of a branch press that never became a drag: insert a vertex there, as a click on a pipe does.</summary>
    static void FinishSplineBranchClick()
    {
        var source = s_spBranchSource;
        int segment = s_spBranchSegment;
        float t = s_spBranchT;
        GUIUtility.hotControl = 0;
        ResetSplineDrag();
        // Leaving Edit Mode also ends the press; only a real release inserts.
        if (Enabled) InsertSplineVertex(CreateSplineBinding(source), segment, t);
    }
}
#endif

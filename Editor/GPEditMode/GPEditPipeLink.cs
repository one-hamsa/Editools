#if UNITY_EDITOR
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

/// <summary>
/// Linked pipe ends. Link (Grey Primitive panel) moves a selected first or last vertex of a pipe onto
/// the spline of the pipe clicked next, and the vertex stays there (the branch anchor on
/// <see cref="Greypipe"/>). LMB-drag on a linked vertex slides it along the source pipe's spline;
/// with Ctrl it moves across the source's cross-section instead, on two axes. The pipe twin of the
/// road Link in GPEditBranch.cs.
/// </summary>
static partial class GPEdit
{
    static readonly List<Greypipe.PathPoint> s_plSourcePath = new List<Greypipe.PathPoint>(128);

    // Ctrl offset drag of a linked vertex: the plane of the source's cross-section through the anchor.
    static bool    s_plOffsetMode;
    static GPEditShared.PlaneDragFrame s_plOffsetFrame; // axes: the cross-section's right and up
    static Vector2 s_plOffsetUnit;   // world length of one source local unit along each axis
    static Vector2 s_plOffsetPress;  // cursor position the offset drag measures from
    static Vector2 s_plOffsetStart;  // anchor offset at that cursor position

    /// <summary>Starts sliding a linked first or last vertex along its source pipe.</summary>
    static void StartPipeAnchorSlide(GPSpline sp, int vertex, Vector2 mousePos)
    {
        BeginSplineUndo(sp, "Slide Linked Vertex");
        s_spDrag = SpDrag.AnchorSlide;
        s_spVertex = vertex;
        s_plOffsetMode = Event.current.control;
        if (s_plOffsetMode) CapturePipeOffsetPlane((Greypipe)sp.Obj, vertex != 0, mousePos);
    }

    /// <summary>
    /// Moves a linked first or last vertex to the point of its source pipe's spline nearest the
    /// cursor; with Ctrl, moves it across the source's cross-section instead (Shift keeps it on one
    /// of the two axes). Switching Ctrl mid-drag continues from where the vertex is.
    /// </summary>
    static void ApplyPipeAnchorSlide(Vector2 mousePos)
    {
        var pipe = (Greypipe)s_sp.Obj;
        bool atEnd = s_spVertex != 0;
        // Legitimate filter: the source can be deleted during the drag; the vertex is then free.
        if (!pipe.IsAnchored(atEnd)) return;

        bool control = Event.current.control;
        if (control != s_plOffsetMode)
        {
            s_plOffsetMode = control;
            if (control) CapturePipeOffsetPlane(pipe, atEnd, mousePos);
        }
        if (s_plOffsetMode)
        {
            Vector2 mouseDelta = mousePos - s_plOffsetPress;
            s_plOffsetFrame.Solve(mouseDelta, -1, out float right, out float up, out float rightPx, out float upPx);
            if (Event.current.shift)
                s_plOffsetFrame.Solve(mouseDelta, Mathf.Abs(rightPx) >= Mathf.Abs(upPx) ? 0 : 1, out right, out up, out _, out _);
            float step = s_plOffsetFrame.step;
            pipe.SetAnchorOffset(atEnd, s_plOffsetStart + new Vector2(right * step / s_plOffsetUnit.x, up * step / s_plOffsetUnit.y));
            return;
        }

        pipe.AnchorSource(atEnd).GetPathPointsWorld(s_plSourcePath);
        // Legitimate filter: no part of the source path is in front of the camera.
        if (NearestOnPipePath(s_plSourcePath, mousePos, out float param) == float.MaxValue) return;
        pipe.SetAnchorParam(atEnd, param);
    }

    /// <summary>Starts a Ctrl offset drag from the linked vertex's current position. Stays in slide mode when the source has no cross-section there.</summary>
    static void CapturePipeOffsetPlane(Greypipe pipe, bool atEnd, Vector2 mousePos)
    {
        if (!pipe.GetAnchorWorld(atEnd, out Vector3 point, out Vector3 right, out Vector3 up)
            || right.sqrMagnitude < 1e-12f || up.sqrMagnitude < 1e-12f)
        {
            s_plOffsetMode = false;
            return;
        }
        s_plOffsetUnit = new Vector2(right.magnitude, up.magnitude);
        s_plOffsetFrame = GPEditShared.PlaneDragFrame.Capture(point, right / s_plOffsetUnit.x, up / s_plOffsetUnit.y);
        s_plOffsetPress = mousePos;
        s_plOffsetStart = pipe.GetAnchorOffset(atEnd);
    }

    /// <summary>The two axes of the source's cross-section at a linked first or last vertex, shown while Ctrl is held.</summary>
    static void DrawPipeOffsetArrows(Greypipe pipe, bool atEnd)
    {
        if (!pipe.GetAnchorWorld(atEnd, out Vector3 point, out Vector3 right, out Vector3 up)) return;
        DrawCoordinates(point, right, up, -1);
    }

    /// <summary>
    /// Screen distance from the cursor to a pipe's path, with the path parameter of the nearest spot.
    /// float.MaxValue when no part of the path is in front of the camera.
    /// </summary>
    static float NearestOnPipePath(List<Greypipe.PathPoint> path, Vector2 mouse, out float param)
    {
        float best = float.MaxValue;
        param = 0f;
        for (int i = 0; i < path.Count - 1; i++)
        {
            Vector3 a = path[i].position, b = path[i + 1].position;
            if (!GPEditShared.ClipSegmentToCameraFront(ref a, ref b)) continue;
            Vector2 sa = HandleUtility.WorldToGUIPoint(a), sb = HandleUtility.WorldToGUIPoint(b);
            Vector2 ab = sb - sa;
            float lenSq = ab.sqrMagnitude;
            float t = lenSq < 0.0001f ? 0f : Mathf.Clamp01(Vector2.Dot(mouse - sa, ab) / lenSq);
            float distance = Vector2.Distance(mouse, sa + ab * t);
            if (distance >= best) continue;
            best = distance;
            param = Mathf.Lerp(path[i].param, path[i + 1].param, t);
        }
        return best;
    }

    /// <summary>Frees a pipe's linked first or last vertex; the pipe keeps its shape. One undo step.</summary>
    internal static void UnlinkPipeEnd(Greypipe pipe, bool atEnd)
    {
        const string label = "Unlink Pipe";
        var source = pipe.AnchorSource(atEnd);
        Undo.IncrementCurrentGroup();
        int group = Undo.GetCurrentGroup();
        Undo.SetCurrentGroupName(label);
        Undo.RegisterCompleteObjectUndo(pipe, label);
        Undo.RegisterCompleteObjectUndo(source, label);
        pipe.UnlinkAnchor(atEnd);
        GreyPrimitiveEditor.RebuildPrimitiveAndDependents(pipe);
        EditorUtility.SetDirty(pipe);
        EditorUtility.SetDirty(source);
        Undo.CollapseUndoOperations(group);
    }

    // ─── Link a pipe end to another pipe ────────────────────────

    static Greypipe s_plLinkPipe;    // pipe whose end vertex is being linked; unset while no link pick is active
    static bool     s_plLinkAtEnd;   // the last vertex is being linked (else the first)
    static Greypipe s_plLinkTarget;  // pipe under the cursor the vertex would link to; unset when there is none
    static float    s_plLinkParam;
    static Vector3  s_plLinkPoint;
    static readonly GameObject[] s_plLinkIgnore = new GameObject[1];

    /// <summary>True while Link waits for a click on the pipe to link to.</summary>
    internal static bool PipeLinkPickActive => s_plLinkPipe != null;

    /// <summary>
    /// The end vertex Link acts on: the first or last vertex of <paramref name="pipe"/> when it is the
    /// only sub-selected element and is not linked already. A closed pipe has no end.
    /// </summary>
    internal static bool GetLinkablePipeEnd(Greypipe pipe, out bool atEnd)
    {
        atEnd = false;
        if (pipe.IsClosed || s_subSelection.Count != 1) return false;
        var element = s_subSelection[0];
        if (element.kind != SubKind.SplineVertex || !ReferenceEquals(element.target, pipe)) return false;
        int last = pipe.Vertices.Count - 1;
        if (element.index != 0 && element.index != last) return false;
        atEnd = element.index != 0;
        return !pipe.IsAnchored(atEnd);
    }

    /// <summary>Starts a link pick: the next LMB click on another pipe links the end vertex to it.</summary>
    internal static void BeginPipeLink(Greypipe pipe, bool atEnd)
    {
        s_plLinkPipe = pipe;
        s_plLinkAtEnd = atEnd;
        s_plLinkTarget = null;
        SceneView.RepaintAll();
    }

    internal static void CancelPipeLink()
    {
        s_plLinkPipe = null;
        s_plLinkTarget = null;
        SceneView.RepaintAll();
    }

    /// <summary>Scene View events during a link pick: the cursor finds the pipe and point, an LMB click links, Esc cancels.</summary>
    static void HandlePipeLinkPick(Event e, SceneView sv)
    {
        // Legitimate filter: the pipe can be deleted or deselected during the pick.
        if (s_plLinkPipe == null || !Selection.Contains(s_plLinkPipe.gameObject))
        {
            CancelPipeLink();
            return;
        }
        if (e.type == EventType.KeyDown && e.keyCode == KeyCode.Escape)
        {
            CancelPipeLink();
            e.Use();
            return;
        }
        // Claim plain clicks so they do not pick or deselect objects.
        HandleUtility.AddDefaultControl(GUIUtility.GetControlID(FocusType.Passive));

        bool click = e.type == EventType.MouseDown && e.button == 0 && !e.alt;
        if (e.type == EventType.MouseMove || click) FindPipeLinkTarget(e.mousePosition);
        if (click)
        {
            if (s_plLinkTarget != null) LinkPipeEnd(s_plLinkPipe, s_plLinkAtEnd, s_plLinkTarget, s_plLinkParam);
            CancelPipeLink();
            e.Use();
            return;
        }
        if (e.type == EventType.MouseMove) sv.Repaint();
        if (e.type == EventType.Repaint) DrawPipeLinkPick();
    }

    /// <summary>Finds the pipe under the cursor that the vertex can link to, and the point of its spline nearest the vertex.</summary>
    static void FindPipeLinkTarget(Vector2 mouse)
    {
        s_plLinkTarget = null;
        s_plLinkIgnore[0] = s_plLinkPipe.gameObject;
        var picked = HandleUtility.PickGameObject(mouse, false, s_plLinkIgnore);
        // Legitimate filter: nothing under the cursor.
        if (picked == null) return;
        if (GreyPrimitive.IsGeneratedLodChild(picked.transform)) picked = picked.transform.parent.gameObject;
        // A pipe that is cut by a Boolean is drawn by its Boolean Result; the click on the result means that pipe.
        GreyPrimitive primitive = picked.GetComponent<GreyPrimitive>();
        while (primitive is GreyBooleanResult result) primitive = result.Subject;
        // Legitimate filter: something other than a pipe under the cursor.
        if (!(primitive is Greypipe target)) return;
        // The pipe itself is no target, and a pipe linked to this one would form a loop.
        if (target == s_plLinkPipe || target.AnchorSource(false) == s_plLinkPipe || target.AnchorSource(true) == s_plLinkPipe) return;
        if (!NearestOnPipeSpline(target, PipeLinkVertexWorld(), out s_plLinkParam, out s_plLinkPoint)) return;
        s_plLinkTarget = target;
    }

    static Vector3 PipeLinkVertexWorld()
        => s_plLinkPipe.GetWorldVertexPosition(s_plLinkAtEnd ? s_plLinkPipe.Vertices.Count - 1 : 0);

    /// <summary>Point of a pipe's spline nearest a world point, with its path parameter. False when the pipe has no path.</summary>
    static bool NearestOnPipeSpline(Greypipe pipe, Vector3 world, out float param, out Vector3 point)
    {
        param = 0f;
        point = default;
        pipe.GetPathPointsWorld(s_plSourcePath);
        var path = s_plSourcePath;
        float best = float.MaxValue;
        for (int i = 0; i < path.Count - 1; i++)
        {
            Vector3 a = path[i].position, ab = path[i + 1].position - a;
            float t = ab.sqrMagnitude < 1e-12f ? 0f : Mathf.Clamp01(Vector3.Dot(world - a, ab) / ab.sqrMagnitude);
            Vector3 candidate = a + ab * t;
            float distance = (world - candidate).sqrMagnitude;
            if (distance >= best) continue;
            best = distance;
            point = candidate;
            param = Mathf.Lerp(path[i].param, path[i + 1].param, t);
        }
        return best < float.MaxValue;
    }

    /// <summary>Links the end vertex to the target pipe's spline at the picked point, as one undo step.</summary>
    static void LinkPipeEnd(Greypipe pipe, bool atEnd, Greypipe target, float param)
    {
        const string label = "Link Pipe End";
        Undo.IncrementCurrentGroup();
        int group = Undo.GetCurrentGroup();
        Undo.SetCurrentGroupName(label);
        Undo.RegisterCompleteObjectUndo(pipe, label);
        Undo.RegisterCompleteObjectUndo(target, label);
        pipe.LinkAnchor(atEnd, target, param, Vector2.zero);
        GreyPrimitiveEditor.RebuildPrimitiveAndDependents(pipe);
        EditorUtility.SetDirty(pipe);
        EditorUtility.SetDirty(target);
        Undo.CollapseUndoOperations(group);
        ClearSubSelection();
    }

    /// <summary>The vertex being linked and, over a pipe it can link to, a dotted line to the point it would move to.</summary>
    static void DrawPipeLinkPick()
    {
        Vector3 vertex = PipeLinkVertexWorld();
        var previousZ = Handles.zTest;
        Handles.zTest = UnityEngine.Rendering.CompareFunction.Always;
        GPEditShared.DrawDot(vertex, GPEditShared.Create, 0.07f);
        if (s_plLinkTarget != null)
        {
            Handles.color = GPEditShared.Create;
            Handles.DrawDottedLine(vertex, s_plLinkPoint, 4f);
            GPEditShared.DrawDot(s_plLinkPoint, GPEditShared.Create, 0.07f);
        }
        Handles.zTest = previousZ;
    }
}
#endif

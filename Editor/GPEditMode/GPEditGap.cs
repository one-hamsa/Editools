#if UNITY_EDITOR
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

/// <summary>
/// Gaps: MMB-drag along a road's or a pipe's spline in Edit Mode hides its mesh over the dragged
/// stretch (a gap on an <see cref="IGreyGapPath"/>). The spline is unchanged, so nothing outside the gap
/// moves. Each gap shows a handle on each of its two ends: LMB drag slides that end along the path, MMB
/// click removes the gap. An MMB click on the spline inside a gap removes it too.
/// </summary>
static partial class GPEdit
{
    enum GapPress { Create, Remove, MoveStart, MoveEnd }

    static bool     s_gapActive;
    static GapPress s_gapKind;
    static GreyPrimitive s_gapTarget; // the pressed road or pipe; an IGreyGapPath
    static int      s_gapIndex;       // Remove and Move: the pressed gap
    static int      s_gapButton;
    static int      s_gapControl;
    static int      s_gapUndoGroup;
    static bool     s_gapPersisting;  // Move: deferred persist is open
    static float    s_gapAnchorParam; // Create: path parameter under the press
    static float    s_gapParam;       // Create: path parameter under the cursor
    static Vector2  s_gapPress;
    static bool     s_gapDragged;     // the cursor passed the drag threshold
    static readonly List<GreyPathGaps.PathPoint> s_gapPath = new List<GreyPathGaps.PathPoint>(128);

    /// <summary>The Grey Primitive a gap path is; every <see cref="IGreyGapPath"/> is one.</summary>
    static GreyPrimitive GapPrimitive(IGreyGapPath path) => (GreyPrimitive)path;

    static string GapUndoLabel(IGreyGapPath path, string action) => path is Greypipe ? action + " Pipe Gap" : action + " Road Gap";

    // ─── Handles ────────────────────────────────────────────────

    /// <summary>
    /// Gap handles of the road or pipe under the cursor: hover, LMB press (move an end) and MMB press (remove
    /// the gap). Leaves its world path in s_gapPath. True when the event started a press.
    /// </summary>
    static bool OnGapHandles(SceneView sv, Event e, IGreyGapPath path, out int hoverGap, out bool hoverAtEnd)
    {
        hoverGap = -1;
        hoverAtEnd = false;
        if (path.GapCount == 0) return false;
        path.GetGapPathWorld(s_gapPath);
        hoverGap = HitGapHandle(path, s_gapPath, e.mousePosition, out hoverAtEnd, out _);
        if (hoverGap < 0) return false;
        if (e.type == EventType.MouseDown && !e.alt && (e.button == 0 || e.button == 2))
        {
            BeginGapHandle(path, hoverGap, hoverAtEnd, e);
            return true;
        }
        if (e.type == EventType.MouseMove) sv.Repaint();
        return false;
    }

    /// <summary>Nearest gap handle under the cursor, as the gap index (or -1) and which end, from the world path.</summary>
    static int HitGapHandle(IGreyGapPath path, List<GreyPathGaps.PathPoint> points, Vector2 mouse, out bool atEnd, out float distance)
    {
        int best = -1;
        atEnd = false;
        distance = GPEditShared.HandlePx;
        if (points.Count < 2) return best; // no path
        for (int i = 0; i < path.GapCount; i++)
        {
            Vector2 gap = path.GetGap(i);
            for (int end = 0; end < 2; end++)
            {
                Vector3 point = GapHandlePoint(points, PathParam(path, end == 0 ? gap.x : gap.y), out _);
                float d = Vector2.Distance(mouse, HandleUtility.WorldToGUIPoint(point));
                if (d >= distance) continue;
                distance = d;
                best = i;
                atEnd = end == 1;
            }
        }
        return best;
    }

    /// <summary>
    /// A range end on a closed path can lie past the path's end, when the range runs across the first
    /// vertex. Gives the path parameter of that spot on the path itself.
    /// </summary>
    static float PathParam(IGreyGapPath path, float param)
        => path.IsClosed && param > path.SegmentCount ? param - path.SegmentCount : param;

    /// <summary>
    /// Follows the cursor's path parameter round a closed road without the jump at its first vertex: of the
    /// parameters one loop apart that all mean the cursor's spot, takes the one nearest
    /// <paramref name="tracked"/>, at most one loop from <paramref name="anchor"/>. On an open road it is
    /// <paramref name="param"/>.
    /// </summary>
    static float TrackRoadParam(Greyroad road, float tracked, float param, float anchor)
        => TrackPathParam(road, tracked, param, anchor);

    /// <summary><see cref="TrackRoadParam"/> for a road or a pipe.</summary>
    static float TrackPathParam(IGreyGapPath path, float tracked, float param, float anchor)
    {
        if (!path.IsClosed) return param;
        float loop = path.SegmentCount;
        float next = tracked + Mathf.Repeat(param - tracked + loop * 0.5f, loop) - loop * 0.5f;
        return Mathf.Clamp(next, anchor - loop, anchor + loop);
    }

    /// <summary>
    /// Screen distance from the cursor to the path, with the path parameter of the nearest spot.
    /// float.MaxValue when no part of the path is in front of the camera.
    /// </summary>
    static float NearestOnGapPath(List<GreyPathGaps.PathPoint> points, Vector2 mouse, out float param)
    {
        EnsureLineCapacity(points.Count);
        for (int i = 0; i < points.Count; i++) s_ldLine[i] = points[i].position;
        float distance = NearestOnPolyline(points.Count, mouse, out int segment, out float fraction, out _);
        param = distance < float.MaxValue ? Mathf.Lerp(points[segment].param, points[segment + 1].param, fraction) : 0f;
        return distance;
    }

    /// <summary>Centre of the cross-section at a path parameter (where a gap's handle sits) and the path direction there.</summary>
    static Vector3 GapHandlePoint(List<GreyPathGaps.PathPoint> points, float param, out Vector3 tangent)
    {
        for (int i = 0; i < points.Count - 1; i++)
        {
            float a = points[i].param, b = points[i + 1].param;
            if (param > b && i < points.Count - 2) continue;
            float t = b - a > 1e-6f ? Mathf.Clamp01((param - a) / (b - a)) : 0f;
            tangent = Vector3.Lerp(points[i].tangent, points[i + 1].tangent, t).normalized;
            return Vector3.Lerp(points[i].center, points[i + 1].center, t);
        }
        tangent = points[0].tangent;
        return points[0].center;
    }

    /// <summary>Starts a gap handle press: LMB moves that end of the gap, MMB removes the gap on release.</summary>
    static void BeginGapHandle(IGreyGapPath path, int gap, bool atEnd, Event e)
    {
        s_gapActive = true;
        s_gapTarget = GapPrimitive(path);
        s_gapIndex = gap;
        s_gapPress = e.mousePosition;
        s_gapDragged = false;
        s_gapButton = e.button;
        s_gapKind = e.button == 2 ? GapPress.Remove : atEnd ? GapPress.MoveEnd : GapPress.MoveStart;
        if (s_gapKind != GapPress.Remove)
        {
            string label = GapUndoLabel(path, "Resize");
            Undo.IncrementCurrentGroup();
            s_gapUndoGroup = Undo.GetCurrentGroup();
            Undo.SetCurrentGroupName(label);
            Undo.RegisterCompleteObjectUndo(s_gapTarget, label);
            GreyPrimitive.BeginDeferredPersist();
            s_gapPersisting = true;
        }
        GrabGapControl(e);
    }

    // ─── Create ─────────────────────────────────────────────────

    /// <summary>Starts an MMB press on a road's or a pipe's spline: a drag marks a gap, a click removes the gap under it.</summary>
    static void StartGap(IGreyGapPath path, Event e)
    {
        path.GetGapPathWorld(s_gapPath);
        // Legitimate filter: no part of the path is in front of the camera.
        if (NearestOnGapPath(s_gapPath, e.mousePosition, out float param) == float.MaxValue) return;
        s_gapActive = true;
        s_gapKind = GapPress.Create;
        s_gapTarget = GapPrimitive(path);
        s_gapAnchorParam = s_gapParam = param;
        s_gapPress = e.mousePosition;
        s_gapDragged = false;
        s_gapButton = 2;
        GrabGapControl(e);
    }

    static void GrabGapControl(Event e)
    {
        s_gapControl = GUIUtility.GetControlID(FocusType.Passive);
        HandleUtility.AddDefaultControl(s_gapControl);
        GUIUtility.hotControl = s_gapControl;
        e.Use();
    }

    // ─── Drag ───────────────────────────────────────────────────

    static void HandleGapDrag(Event e, SceneView sv)
    {
        // The road or pipe can be deleted, and Edit Mode switched off, under the press.
        if (s_gapTarget == null || !Enabled)
        {
            EndGap();
            return;
        }

        // Events outside the window arrive as Ignore with the real type in rawType.
        EventType type = e.type == EventType.Ignore ? e.rawType : e.type;
        if (type == EventType.MouseDrag && e.button == s_gapButton)
        {
            if ((e.mousePosition - s_gapPress).magnitude >= GPEditShared.DragStartPx) s_gapDragged = true;
            ApplyGapDrag(e.mousePosition);
            sv.Repaint();
            e.Use();
            return;
        }
        if (type == EventType.MouseUp && e.button == s_gapButton)
        {
            FinishGap();
            e.Use();
            return;
        }
        if (type == EventType.MouseDown) e.Use(); // another button during the press starts nothing

        if (e.type == EventType.Repaint)
        {
            var path = (IGreyGapPath)s_gapTarget;
            path.GetGapPathWorld(s_gapPath);
            bool moving = s_gapKind == GapPress.MoveStart || s_gapKind == GapPress.MoveEnd;
            DrawGaps(path, s_gapPath, moving || s_gapKind == GapPress.Remove ? s_gapIndex : -1,
                s_gapKind == GapPress.MoveEnd);
            if (s_gapKind == GapPress.Create && s_gapDragged)
                DrawGapRange(path, s_gapPath, Mathf.Min(s_gapAnchorParam, s_gapParam), Mathf.Max(s_gapAnchorParam, s_gapParam), GPEditShared.Create);
        }
    }

    static void ApplyGapDrag(Vector2 mouse)
    {
        if (s_gapKind == GapPress.Remove) return;
        var path = (IGreyGapPath)s_gapTarget;
        path.GetGapPathWorld(s_gapPath);
        // Legitimate filter: no part of the path is in front of the camera.
        if (NearestOnGapPath(s_gapPath, mouse, out float param) == float.MaxValue) return;
        if (s_gapKind == GapPress.Create)
        {
            s_gapParam = TrackPathParam(path, s_gapParam, param, s_gapAnchorParam);
            return;
        }
        // Legitimate filter: an undo during the drag can remove the gap.
        if (s_gapIndex >= path.GapCount) return;
        s_gapIndex = path.SetGapEnd(s_gapIndex, s_gapKind == GapPress.MoveEnd, param);
        s_gapTarget.RebuildMesh();
    }

    static void FinishGap()
    {
        var path = (IGreyGapPath)s_gapTarget;
        var kind = s_gapKind;
        bool dragged = s_gapDragged;
        int index = s_gapIndex;
        float anchor = s_gapAnchorParam, param = s_gapParam;
        EndGap();
        if (kind == GapPress.Create)
        {
            if (dragged) AddGap(path, anchor, param);
            else RemoveGap(path, path.GapIndexAt(anchor));
        }
        // An MMB press that turns into a drag removes nothing.
        else if (kind == GapPress.Remove && !dragged) RemoveGap(path, index);
    }

    /// <summary>Ends the press: closes the resize's persist and undo group, and releases the control.</summary>
    static void EndGap()
    {
        if (s_gapPersisting)
        {
            GreyPrimitive.EndDeferredPersist();
            // Legitimate filter: the road or pipe can be deleted under the drag.
            if (s_gapTarget != null) EditorUtility.SetDirty(s_gapTarget);
            Undo.CollapseUndoOperations(s_gapUndoGroup);
            s_gapPersisting = false;
        }
        if (s_gapActive) GUIUtility.hotControl = 0;
        s_gapActive = false;
        s_gapTarget = null;
    }

    static void AddGap(IGreyGapPath path, float from, float to)
    {
        GreyPrimitive target = GapPrimitive(path);
        Undo.RegisterCompleteObjectUndo(target, GapUndoLabel(path, "Add"));
        path.AddGap(from, to);
        target.RebuildMesh();
        EditorUtility.SetDirty(target);
    }

    static void RemoveGap(IGreyGapPath path, int index)
    {
        // Legitimate filter: a click outside every gap, or on a gap an undo removed, changes nothing.
        if (index < 0 || index >= path.GapCount) return;
        GreyPrimitive target = GapPrimitive(path);
        Undo.RegisterCompleteObjectUndo(target, GapUndoLabel(path, "Remove"));
        path.RemoveGap(index);
        target.RebuildMesh();
        EditorUtility.SetDirty(target);
    }

    // ─── Draw ───────────────────────────────────────────────────

    /// <summary>Marks a road's or a pipe's gaps along its path and draws their handles, from its world path.</summary>
    static void DrawGaps(IGreyGapPath path, List<GreyPathGaps.PathPoint> points, int hotGap = -1, bool hotAtEnd = false)
    {
        if (points.Count < 2) return; // no path
        for (int i = 0; i < path.GapCount; i++)
        {
            Vector2 gap = path.GetGap(i);
            DrawGapRange(path, points, gap.x, gap.y, GPEditShared.HandleInactive);
            for (int end = 0; end < 2; end++)
            {
                bool hot = i == hotGap && hotAtEnd == (end == 1);
                Vector3 point = GapHandlePoint(points, PathParam(path, end == 0 ? gap.x : gap.y), out Vector3 tangent);
                GPEditShared.DrawDot(point, hot ? GPEditShared.HandleHover : GPEditShared.HandleActive, hot ? 0.084f : 0.07f);
                // The handle moves along the path; the arrow points into the gap.
                if (hot) DrawCoordinates(point, end == 0 ? tangent : -tangent, Vector3.zero, -1);
            }
        }
    }

    /// <summary>
    /// Draws a stretch of a path between two path parameters, as <see cref="DrawPathRange"/>. On a closed path
    /// the stretch can run across the first vertex: <paramref name="to"/> then lies past the path's end, or
    /// <paramref name="from"/> before its start.
    /// </summary>
    static void DrawGapRange(IGreyGapPath path, List<GreyPathGaps.PathPoint> points, float from, float to, Color color)
    {
        float loop = path.IsClosed ? path.SegmentCount : 0f;
        if (loop > 0f && from < 0f)
        {
            from += loop;
            to += loop;
        }
        if (loop <= 0f || to <= loop)
        {
            DrawPathRange(points, from, to, color);
            return;
        }
        DrawPathRange(points, from, loop, color, lineAtTo: false);
        DrawPathRange(points, 0f, to - loop, color, lineAtFrom: false);
    }

    /// <summary>Draws a stretch of a path between two path parameters: its line and both edges of the shape, and a line across each end.</summary>
    static void DrawPathRange(List<GreyPathGaps.PathPoint> points, float from, float to, Color color, bool lineAtFrom = true, bool lineAtTo = true)
    {
        if (points.Count < 2) return; // no path
        var previousZ = Handles.zTest;
        Handles.zTest = UnityEngine.Rendering.CompareFunction.Always;
        Handles.color = color;
        for (int side = -1; side <= 1; side++)
        {
            int count = FillPathRange(points, from, to, side);
            if (count >= 2) Handles.DrawAAPolyLine(side == 0 ? 5f : 2f, count, s_ldLine);
        }
        if (lineAtFrom) Handles.DrawLine(PathRangePoint(points, from, -1), PathRangePoint(points, from, 1), 2f);
        if (lineAtTo) Handles.DrawLine(PathRangePoint(points, to, -1), PathRangePoint(points, to, 1), 2f);
        Handles.zTest = previousZ;
    }

    /// <summary>World point of one line of a gap path: 0 = the path's own line, +1 / -1 = the right / left edge of the shape.</summary>
    static Vector3 GapPathPoint(in GreyPathGaps.PathPoint point, int side) => point.position + point.halfAcross * side;

    /// <summary>Fills s_ldLine with the points of one line (-1 / 0 / +1 = left / centre / right) between two path parameters and returns their count.</summary>
    static int FillPathRange(List<GreyPathGaps.PathPoint> points, float from, float to, int side)
    {
        EnsureLineCapacity(points.Count + 1);
        int count = 0;
        for (int i = 0; i < points.Count - 1; i++)
        {
            float a = points[i].param, b = points[i + 1].param;
            if (b < from || a > to) continue;
            float span = b - a;
            float ta = span > 1e-6f ? Mathf.Clamp01((from - a) / span) : 0f;
            float tb = span > 1e-6f ? Mathf.Clamp01((to - a) / span) : 1f;
            Vector3 pa = GapPathPoint(points[i], side), pb = GapPathPoint(points[i + 1], side);
            if (count == 0) s_ldLine[count++] = Vector3.Lerp(pa, pb, ta);
            s_ldLine[count++] = Vector3.Lerp(pa, pb, tb);
        }
        return count;
    }

    /// <summary>World point of one line (-1 / 0 / +1 = left / centre / right) at a path parameter.</summary>
    static Vector3 PathRangePoint(List<GreyPathGaps.PathPoint> points, float param, int side)
    {
        for (int i = 0; i < points.Count - 1; i++)
        {
            float a = points[i].param, b = points[i + 1].param;
            if (param > b && i < points.Count - 2) continue;
            float t = b - a > 1e-6f ? Mathf.Clamp01((param - a) / (b - a)) : 0f;
            return Vector3.Lerp(GapPathPoint(points[i], side), GapPathPoint(points[i + 1], side), t);
        }
        return GapPathPoint(points[0], side);
    }
}
#endif

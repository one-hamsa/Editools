#if UNITY_EDITOR
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

/// <summary>
/// Road gaps: MMB-drag along a road's spline in Edit Mode hides the road's mesh over the dragged
/// stretch (a gap on <see cref="Greyroad"/>). Both sides of the gap get a cap and the spline is
/// unchanged, so nothing outside the gap moves. Each gap shows a handle on each of its two caps:
/// LMB drag slides that end along the road, MMB click removes the gap. An MMB click on the spline
/// inside a gap removes it too.
/// </summary>
static partial class GPEdit
{
    enum GapPress { Create, Remove, MoveStart, MoveEnd }

    static bool     s_gapActive;
    static GapPress s_gapKind;
    static Greyroad s_gapRoad;
    static int      s_gapIndex;       // Remove and Move: the pressed gap
    static int      s_gapButton;
    static int      s_gapControl;
    static int      s_gapUndoGroup;
    static bool     s_gapPersisting;  // Move: deferred persist is open
    static float    s_gapAnchorParam; // Create: path parameter under the press
    static float    s_gapParam;       // Create: path parameter under the cursor
    static Vector2  s_gapPress;
    static bool     s_gapDragged;     // the cursor passed the drag threshold
    static readonly List<Greyroad.PathFrame> s_gapFrames = new List<Greyroad.PathFrame>(128);

    // ─── Handles ────────────────────────────────────────────────

    /// <summary>
    /// Gap handles of the road under the cursor: hover, LMB press (move an end) and MMB press (remove
    /// the gap). Leaves the road's world frames in s_gapFrames. True when the event started a press.
    /// </summary>
    static bool OnRoadGapHandles(SceneView sv, Event e, Greyroad road, out int hoverGap, out bool hoverAtEnd)
    {
        hoverGap = -1;
        hoverAtEnd = false;
        if (road.GapCount == 0) return false;
        road.GetPathFramesWorld(s_gapFrames);
        hoverGap = HitGapHandle(road, s_gapFrames, e.mousePosition, out hoverAtEnd, out _);
        if (hoverGap < 0) return false;
        if (e.type == EventType.MouseDown && !e.alt && (e.button == 0 || e.button == 2))
        {
            BeginGapHandle(road, hoverGap, hoverAtEnd, e);
            return true;
        }
        if (e.type == EventType.MouseMove) sv.Repaint();
        return false;
    }

    /// <summary>Nearest gap handle under the cursor, as the gap index (or -1) and which end, from the road's world frames.</summary>
    static int HitGapHandle(Greyroad road, List<Greyroad.PathFrame> frames, Vector2 mouse, out bool atEnd, out float distance)
    {
        int best = -1;
        atEnd = false;
        distance = GPEditShared.HandlePx;
        if (frames.Count < 2) return best; // road has no path
        for (int i = 0; i < road.GapCount; i++)
        {
            Vector2 gap = road.GetGap(i);
            for (int end = 0; end < 2; end++)
            {
                Vector3 point = GapHandlePoint(frames, PathParam(road, end == 0 ? gap.x : gap.y), out _);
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
    /// A range end on a closed road can lie past the path's end, when the range runs across the first
    /// vertex. Gives the path parameter of that spot on the path itself.
    /// </summary>
    static float PathParam(Greyroad road, float param)
        => road.IsClosed && param > road.SegmentCount ? param - road.SegmentCount : param;

    /// <summary>
    /// Follows the cursor's path parameter round a closed road without the jump at its first vertex: of the
    /// parameters one loop apart that all mean the cursor's spot, takes the one nearest
    /// <paramref name="tracked"/>, at most one loop from <paramref name="anchor"/>. On an open road it is
    /// <paramref name="param"/>.
    /// </summary>
    static float TrackRoadParam(Greyroad road, float tracked, float param, float anchor)
    {
        if (!road.IsClosed) return param;
        float loop = road.SegmentCount;
        float next = tracked + Mathf.Repeat(param - tracked + loop * 0.5f, loop) - loop * 0.5f;
        return Mathf.Clamp(next, anchor - loop, anchor + loop);
    }

    /// <summary>Centre of the road's cross-section at a path parameter (where a gap's cap is) and the path direction there.</summary>
    static Vector3 GapHandlePoint(List<Greyroad.PathFrame> frames, float param, out Vector3 tangent)
    {
        for (int i = 0; i < frames.Count - 1; i++)
        {
            float a = frames[i].param, b = frames[i + 1].param;
            if (param > b && i < frames.Count - 2) continue;
            float t = b - a > 1e-6f ? Mathf.Clamp01((param - a) / (b - a)) : 0f;
            tangent = Vector3.Lerp(frames[i].tangent, frames[i + 1].tangent, t).normalized;
            return Vector3.Lerp(SectionCenter(frames[i]), SectionCenter(frames[i + 1]), t);
        }
        tangent = frames[0].tangent;
        return SectionCenter(frames[0]);
    }

    /// <summary>Starts a gap handle press: LMB moves that end of the gap, MMB removes the gap on release.</summary>
    static void BeginGapHandle(Greyroad road, int gap, bool atEnd, Event e)
    {
        s_gapActive = true;
        s_gapRoad = road;
        s_gapIndex = gap;
        s_gapPress = e.mousePosition;
        s_gapDragged = false;
        s_gapButton = e.button;
        s_gapKind = e.button == 2 ? GapPress.Remove : atEnd ? GapPress.MoveEnd : GapPress.MoveStart;
        if (s_gapKind != GapPress.Remove)
        {
            const string label = "Resize Road Gap";
            Undo.IncrementCurrentGroup();
            s_gapUndoGroup = Undo.GetCurrentGroup();
            Undo.SetCurrentGroupName(label);
            Undo.RegisterCompleteObjectUndo(road, label);
            GreyPrimitive.BeginDeferredPersist();
            s_gapPersisting = true;
        }
        GrabGapControl(e);
    }

    // ─── Create ─────────────────────────────────────────────────

    /// <summary>Starts an MMB press on a road's spline: a drag marks a gap, a click removes the gap under it.</summary>
    static void StartRoadGap(Greyroad road, Event e)
    {
        road.GetPathFramesWorld(s_gapFrames);
        // Legitimate filter: no part of the path is in front of the camera.
        if (NearestOnPath(s_gapFrames, 0, e.mousePosition, out float param, out _) == float.MaxValue) return;
        s_gapActive = true;
        s_gapKind = GapPress.Create;
        s_gapRoad = road;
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

    static void HandleRoadGapDrag(Event e, SceneView sv)
    {
        // The road can be deleted, and Edit Mode switched off, under the press.
        if (s_gapRoad == null || !Enabled)
        {
            EndRoadGap();
            return;
        }

        // Events outside the window arrive as Ignore with the real type in rawType.
        EventType type = e.type == EventType.Ignore ? e.rawType : e.type;
        if (type == EventType.MouseDrag && e.button == s_gapButton)
        {
            if ((e.mousePosition - s_gapPress).magnitude >= GPEditShared.DragStartPx) s_gapDragged = true;
            ApplyRoadGapDrag(e.mousePosition);
            sv.Repaint();
            e.Use();
            return;
        }
        if (type == EventType.MouseUp && e.button == s_gapButton)
        {
            FinishRoadGap();
            e.Use();
            return;
        }
        if (type == EventType.MouseDown) e.Use(); // another button during the press starts nothing

        if (e.type == EventType.Repaint)
        {
            s_gapRoad.GetPathFramesWorld(s_gapFrames);
            bool moving = s_gapKind == GapPress.MoveStart || s_gapKind == GapPress.MoveEnd;
            DrawRoadGaps(s_gapRoad, s_gapFrames, moving || s_gapKind == GapPress.Remove ? s_gapIndex : -1,
                s_gapKind == GapPress.MoveEnd);
            if (s_gapKind == GapPress.Create && s_gapDragged)
                DrawRoadRange(s_gapRoad, s_gapFrames, Mathf.Min(s_gapAnchorParam, s_gapParam), Mathf.Max(s_gapAnchorParam, s_gapParam), GPEditShared.Create);
        }
    }

    static void ApplyRoadGapDrag(Vector2 mouse)
    {
        if (s_gapKind == GapPress.Remove) return;
        s_gapRoad.GetPathFramesWorld(s_gapFrames);
        // Legitimate filter: no part of the path is in front of the camera.
        if (NearestOnPath(s_gapFrames, 0, mouse, out float param, out _) == float.MaxValue) return;
        if (s_gapKind == GapPress.Create)
        {
            s_gapParam = TrackRoadParam(s_gapRoad, s_gapParam, param, s_gapAnchorParam);
            return;
        }
        // Legitimate filter: an undo during the drag can remove the gap.
        if (s_gapIndex >= s_gapRoad.GapCount) return;
        s_gapIndex = s_gapRoad.SetGapEnd(s_gapIndex, s_gapKind == GapPress.MoveEnd, param);
        s_gapRoad.RebuildMesh();
    }

    static void FinishRoadGap()
    {
        var road = s_gapRoad;
        var kind = s_gapKind;
        bool dragged = s_gapDragged;
        int index = s_gapIndex;
        float anchor = s_gapAnchorParam, param = s_gapParam;
        EndRoadGap();
        if (kind == GapPress.Create)
        {
            if (dragged) AddRoadGap(road, anchor, param);
            else RemoveRoadGap(road, road.GapIndexAt(anchor));
        }
        // An MMB press that turns into a drag removes nothing.
        else if (kind == GapPress.Remove && !dragged) RemoveRoadGap(road, index);
    }

    /// <summary>Ends the press: closes the resize's persist and undo group, and releases the control.</summary>
    static void EndRoadGap()
    {
        if (s_gapPersisting)
        {
            GreyPrimitive.EndDeferredPersist();
            // Legitimate filter: the road can be deleted under the drag.
            if (s_gapRoad != null) EditorUtility.SetDirty(s_gapRoad);
            Undo.CollapseUndoOperations(s_gapUndoGroup);
            s_gapPersisting = false;
        }
        if (s_gapActive) GUIUtility.hotControl = 0;
        s_gapActive = false;
        s_gapRoad = null;
    }

    static void AddRoadGap(Greyroad road, float from, float to)
    {
        Undo.RegisterCompleteObjectUndo(road, "Add Road Gap");
        road.AddGap(from, to);
        road.RebuildMesh();
        EditorUtility.SetDirty(road);
    }

    static void RemoveRoadGap(Greyroad road, int index)
    {
        // Legitimate filter: a click outside every gap, or on a gap an undo removed, changes nothing.
        if (index < 0 || index >= road.GapCount) return;
        Undo.RegisterCompleteObjectUndo(road, "Remove Road Gap");
        road.RemoveGap(index);
        road.RebuildMesh();
        EditorUtility.SetDirty(road);
    }

    // ─── Draw ───────────────────────────────────────────────────

    /// <summary>Marks a road's gaps along its path and draws their handles, from its world frames.</summary>
    static void DrawRoadGaps(Greyroad road, List<Greyroad.PathFrame> frames, int hotGap = -1, bool hotAtEnd = false)
    {
        if (frames.Count < 2) return; // road has no path
        for (int i = 0; i < road.GapCount; i++)
        {
            Vector2 gap = road.GetGap(i);
            DrawRoadRange(road, frames, gap.x, gap.y, GPEditShared.HandleInactive);
            for (int end = 0; end < 2; end++)
            {
                bool hot = i == hotGap && hotAtEnd == (end == 1);
                Vector3 point = GapHandlePoint(frames, PathParam(road, end == 0 ? gap.x : gap.y), out Vector3 tangent);
                GPEditShared.DrawDot(point, hot ? GPEditShared.HandleHover : GPEditShared.HandleActive, hot ? 0.084f : 0.07f);
                // The handle moves along the road; the arrow points into the gap.
                if (hot) DrawCoordinates(point, end == 0 ? tangent : -tangent, Vector3.zero, -1);
            }
        }
    }

    /// <summary>
    /// Draws a stretch of a road between two path parameters, as <see cref="DrawPathRange"/>. On a closed road
    /// the stretch can run across the first vertex: <paramref name="to"/> then lies past the path's end, or
    /// <paramref name="from"/> before its start.
    /// </summary>
    static void DrawRoadRange(Greyroad road, List<Greyroad.PathFrame> frames, float from, float to, Color color)
    {
        float loop = road.IsClosed ? road.SegmentCount : 0f;
        if (loop > 0f && from < 0f)
        {
            from += loop;
            to += loop;
        }
        if (loop <= 0f || to <= loop)
        {
            DrawPathRange(frames, from, to, color);
            return;
        }
        DrawPathRange(frames, from, loop, color, lineAtTo: false);
        DrawPathRange(frames, 0f, to - loop, color, lineAtFrom: false);
    }

    /// <summary>Draws a stretch of a road between two path parameters: its centre line and both top edges, and a line across each end.</summary>
    static void DrawPathRange(List<Greyroad.PathFrame> frames, float from, float to, Color color, bool lineAtFrom = true, bool lineAtTo = true)
    {
        if (frames.Count < 2) return; // road has no path
        var previousZ = Handles.zTest;
        Handles.zTest = UnityEngine.Rendering.CompareFunction.Always;
        Handles.color = color;
        for (int side = -1; side <= 1; side++)
        {
            int count = FillPathRange(frames, from, to, side);
            if (count >= 2) Handles.DrawAAPolyLine(side == 0 ? 5f : 2f, count, s_ldLine);
        }
        if (lineAtFrom) Handles.DrawLine(PathRangePoint(frames, from, -1), PathRangePoint(frames, from, 1), 2f);
        if (lineAtTo) Handles.DrawLine(PathRangePoint(frames, to, -1), PathRangePoint(frames, to, 1), 2f);
        Handles.zTest = previousZ;
    }

    /// <summary>Fills s_ldLine with the points of one top line (-1 / 0 / +1 = left / centre / right) between two path parameters and returns their count.</summary>
    static int FillPathRange(List<Greyroad.PathFrame> frames, float from, float to, int side)
    {
        EnsureLineCapacity(frames.Count + 1);
        int count = 0;
        for (int i = 0; i < frames.Count - 1; i++)
        {
            float a = frames[i].param, b = frames[i + 1].param;
            if (b < from || a > to) continue;
            float span = b - a;
            float ta = span > 1e-6f ? Mathf.Clamp01((from - a) / span) : 0f;
            float tb = span > 1e-6f ? Mathf.Clamp01((to - a) / span) : 1f;
            Vector3 pa = PathPoint(frames[i], side), pb = PathPoint(frames[i + 1], side);
            if (count == 0) s_ldLine[count++] = Vector3.Lerp(pa, pb, ta);
            s_ldLine[count++] = Vector3.Lerp(pa, pb, tb);
        }
        return count;
    }

    /// <summary>World point of a top line (-1 / 0 / +1 = left / centre / right) at a path parameter.</summary>
    static Vector3 PathRangePoint(List<Greyroad.PathFrame> frames, float param, int side)
    {
        for (int i = 0; i < frames.Count - 1; i++)
        {
            float a = frames[i].param, b = frames[i + 1].param;
            if (param > b && i < frames.Count - 2) continue;
            float t = b - a > 1e-6f ? Mathf.Clamp01((param - a) / (b - a)) : 0f;
            return Vector3.Lerp(PathPoint(frames[i], side), PathPoint(frames[i + 1], side), t);
        }
        return PathPoint(frames[0], side);
    }
}
#endif

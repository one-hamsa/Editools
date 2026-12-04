#if UNITY_EDITOR
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

/// <summary>
/// Closed loops of roads and pipes: the offer to merge the two end vertices after one was dragged onto the
/// other, and closing or opening a loop from the Inspector.
/// </summary>
static partial class GPEdit
{
    /// <summary>
    /// World distance between a spline's two end vertices under which releasing a dragged end asks to merge
    /// them into a loop. 0 = never ask.
    /// </summary>
    internal static float LoopMergeDistance => Mathf.Max(0f, EditoolsSettings.Current.greyLoopMergeDistance);

    // End vertices closer than this (world units) are in one place: closing the loop merges them.
    const float k_CoincidentEnds = 1e-3f;

    /// <summary>World distance between a spline's first and last vertex.</summary>
    static float SplineEndDistance(GPSpline sp) => Vector3.Distance(sp.GetWorldVertexPos(0), sp.GetWorldVertexPos(sp.Count - 1));

    /// <summary>True when releasing <paramref name="vertex"/> where it is asks to merge the spline's two ends.</summary>
    static bool IsLoopMergeEnd(GPSpline sp, int vertex)
    {
        float distance = LoopMergeDistance;
        return distance > 0f && !sp.IsClosed && sp.Count > 2 && (vertex == 0 || vertex == sp.Count - 1)
            && SplineEndDistance(sp) <= distance;
    }

    /// <summary>
    /// The end vertices a finished vertex drag moved: the dragged vertex first, then the selected ones that
    /// moved with it. One entry per spline.
    /// </summary>
    static void CollectLoopMergeEnds(List<(GreyPrimitive primitive, bool keepLast)> ends)
    {
        AddLoopMergeEnd(ends, s_sp, s_spVertex);
        foreach (var entry in s_spFollowers) AddLoopMergeEnd(ends, entry.sp, entry.vertex);
    }

    static void AddLoopMergeEnd(List<(GreyPrimitive primitive, bool keepLast)> ends, GPSpline sp, int vertex)
    {
        if (!IsLoopMergeEnd(sp, vertex)) return;
        var primitive = (GreyPrimitive)sp.Obj;
        foreach (var end in ends)
            if (ReferenceEquals(end.primitive, primitive)) return;
        // The moved vertex is the one that goes: moving the first vertex keeps the last one's values.
        ends.Add((primitive, vertex == 0));
    }

    /// <summary>
    /// Asks whether to merge the two end vertices of a road or pipe, and merges them on yes. Runs after the
    /// drag's own event, so the dialog does not open inside it.
    /// </summary>
    static void OfferLoopMerge(GreyPrimitive primitive, bool keepLast)
        => EditorApplication.delayCall += () => AskLoopMerge(primitive, keepLast);

    static void AskLoopMerge(GreyPrimitive primitive, bool keepLast)
    {
        // Legitimate filter: the object can be deleted, or an undo can change its spline, before the dialog opens.
        if (primitive == null) return;
        var sp = CreateSplineBinding(primitive);
        if (sp == null || sp.IsClosed || SplineEndDistance(sp) > LoopMergeDistance) return;

        if (!sp.CanCloseLoop)
        {
            // Legitimate filter: without a Scene View there is nowhere to show the note.
            var view = SceneView.lastActiveSceneView;
            if (view != null)
                view.ShowNotification(new GUIContent($"A loop needs at least {Greyroad.MinClosedVertices} vertices after the merge"), 2.5);
            return;
        }

        bool linked = sp.IsAnchoredVertex(0) || sp.IsAnchoredVertex(sp.Count - 1);
        string message = $"Merge the two end vertices of '{primitive.name}' into one and close the loop?";
        if (linked) message += "\n\nIts linked end is unlinked.";
        if (!EditorUtility.DisplayDialog("Close Loop", message, "Merge", "Cancel")) return;
        ApplyLoopChange(sp, "Close Loop", () => sp.CloseLoop(keepLast));
    }

    /// <summary>True when <paramref name="primitive"/> is a road or pipe whose spline is a closed loop.</summary>
    internal static bool IsSplineLoop(GreyPrimitive primitive)
    {
        var sp = CreateSplineBinding(primitive);
        return sp != null && sp.IsClosed;
    }

    /// <summary>True when <see cref="SetSplineLoop"/> can change <paramref name="primitive"/>: a closed loop can open, and an open spline with enough vertices can close.</summary>
    internal static bool CanSetSplineLoop(GreyPrimitive primitive)
    {
        var sp = CreateSplineBinding(primitive);
        return sp != null && (sp.IsClosed || sp.CanCloseWithSegment);
    }

    /// <summary>
    /// Closes or opens the loop of a road or pipe, as one undo step. Closing adds a segment from the last
    /// vertex to the first, or merges the two when they are in one place. Opening splits the loop at its
    /// first vertex: the new last vertex lies on top of the first.
    /// </summary>
    internal static void SetSplineLoop(GreyPrimitive primitive, bool closed)
    {
        var sp = CreateSplineBinding(primitive);
        if (sp == null)
        {
            Debug.LogError($"[GPEdit] SetSplineLoop on '{primitive.name}': not a road or a pipe.", primitive);
            return;
        }
        if (sp.IsClosed == closed) return;
        if (!closed) ApplyLoopChange(sp, "Open Loop", sp.OpenLoop);
        else if (sp.CanCloseLoop && SplineEndDistance(sp) <= k_CoincidentEnds) ApplyLoopChange(sp, "Close Loop", () => sp.CloseLoop(false));
        else ApplyLoopChange(sp, "Close Loop", sp.CloseLoopWithSegment);
    }

    static void ApplyLoopChange(GPSpline sp, string label, System.Action change)
    {
        // Closing and opening shift vertex indices.
        ClearSubSelection();
        Undo.IncrementCurrentGroup();
        int group = Undo.GetCurrentGroup();
        Undo.SetCurrentGroupName(label);
        Undo.RegisterCompleteObjectUndo(sp.Transform, label);
        Undo.RegisterCompleteObjectUndo(sp.Obj, label);
        sp.RegisterDependentsUndo(label);
        sp.RegisterLoopUndo(label);
        change();
        sp.RecenterPivot();
        GreyPrimitiveEditor.RebuildPrimitiveAndDependents((GreyPrimitive)sp.Obj);
        EditorUtility.SetDirty(sp.Obj);
        EditorUtility.SetDirty(sp.Transform);
        Undo.CollapseUndoOperations(group);
        SceneView.RepaintAll();
    }

    /// <summary>
    /// World normal of the plane a symmetric drag mirrors across. An open spline mirrors across its main axis.
    /// A closed one mirrors around its first vertex, across the direction between that vertex's two neighbours.
    /// </summary>
    static Vector3 SplineMirrorAxis(GPSpline sp)
    {
        if (!sp.IsClosed) return sp.MainAxisWorld;
        Vector3 across = sp.GetWorldVertexPos(sp.Count - 1) - sp.GetWorldVertexPos(1);
        return across.sqrMagnitude > 1e-8f ? across.normalized : sp.MainAxisWorld;
    }

    /// <summary>Index of the vertex a symmetric drag changes along with <paramref name="vertex"/>; the same index when it has none.</summary>
    static int SplineMirrorIndex(GPSpline sp, int vertex)
        => sp.IsClosed ? (sp.Count - vertex) % sp.Count : sp.Count - 1 - vertex;

    /// <summary>During a drag of an end vertex: marks the other end while a release would ask to merge the two.</summary>
    static void DrawLoopMergeHint()
    {
        if (s_spDrag != SpDrag.VertexMove && s_spDrag != SpDrag.Extend) return;
        if (!IsLoopMergeEnd(s_sp, s_spVertex)) return;
        GPEditShared.DrawDot(s_sp.GetWorldVertexPos(s_spVertex == 0 ? s_sp.Count - 1 : 0), GPEditShared.Create, 0.1f);
    }
}
#endif

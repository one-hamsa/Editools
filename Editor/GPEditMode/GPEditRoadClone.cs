#if UNITY_EDITOR
using UnityEditor;
using UnityEngine;
using UnityEngine.Pool;

/// <summary>
/// Road Clone. Clone (Greyroad Inspector) creates a second road in the same place that shares the
/// source's spline (the shared spline on <see cref="Greyroad"/>): a spline edit to either road
/// changes both. Transform, cross-section, subdivisions, smoothing, texture mapping, faces, gaps,
/// renderer settings, ledges, branches and Booleans stay per road.
/// </summary>
static partial class GPEdit
{
    /// <summary>Creates a road that shares <paramref name="source"/>'s spline, with the source's pose and settings, as one undo step, and selects it.</summary>
    internal static void CloneRoad(Greyroad source)
    {
        const string label = "Clone Road";
        Undo.IncrementCurrentGroup();
        int group = Undo.GetCurrentGroup();
        Undo.SetCurrentGroupName(label);

        Transform st = source.transform;
        // Beside the source, outside its ledge folder and outside any Boolean it feeds.
        Transform parent = GreyPrimitiveSettings.OutsideGroups(st.parent);
        var go = GreyPrimitiveSettings.PlacePrimitive<Greyroad>(source.name + " Clone", st.position, st.rotation, parent,
            meshCollider: source.GetComponent<MeshCollider>() != null, select: false);
        MatchWorldScale(go.transform, st);

        var clone = CopyPrimitiveSettings<Greyroad>(source, go);
        // A Boolean hides its inputs' renderer and collider; the clone is in no Boolean.
        go.GetComponent<MeshRenderer>().enabled = true;
        if (go.TryGetComponent<MeshCollider>(out var collider)) collider.enabled = true;
        clone.CopyRoadSettingsFrom(source);

        using var sharedScope = ListPool<Greyroad>.Get(out var shared);
        source.GetSharedSplineRoads(shared);
        Undo.RegisterCompleteObjectUndo(source, label);
        foreach (var road in shared) Undo.RegisterCompleteObjectUndo(road, label);
        clone.ShareSplineWith(source);
        clone.RebuildMesh();
        EditorUtility.SetDirty(source);
        foreach (var road in shared) EditorUtility.SetDirty(road);
        EditorUtility.SetDirty(clone);

        Undo.CollapseUndoOperations(group);
        Selection.activeGameObject = go;
    }

    /// <summary>Stops a road sharing its spline with the roads it was cloned with; every road keeps its shape. One undo step.</summary>
    internal static void UnshareRoadSpline(Greyroad road)
    {
        const string label = "Unlink Road Clone";
        Undo.IncrementCurrentGroup();
        int group = Undo.GetCurrentGroup();
        Undo.SetCurrentGroupName(label);
        using var sharedScope = ListPool<Greyroad>.Get(out var shared);
        road.GetSharedSplineRoads(shared);
        Undo.RegisterCompleteObjectUndo(road, label);
        foreach (var other in shared) Undo.RegisterCompleteObjectUndo(other, label);
        road.UnshareSpline();
        EditorUtility.SetDirty(road);
        foreach (var other in shared) EditorUtility.SetDirty(other);
        Undo.CollapseUndoOperations(group);
    }
}
#endif

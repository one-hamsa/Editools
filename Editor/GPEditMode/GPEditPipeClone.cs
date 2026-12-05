#if UNITY_EDITOR
using UnityEditor;
using UnityEngine;
using UnityEngine.Pool;

/// <summary>
/// Pipe Clone. Clone (Greypipe Inspector) creates a second pipe in the same place that shares the
/// source's spline (the shared spline on <see cref="Greypipe"/>): a spline edit to either pipe
/// changes both. Transform, girth, shell, subdivisions, texture mapping, caps, gaps, renderer settings
/// and Booleans stay per pipe.
/// </summary>
static partial class GPEdit
{
    /// <summary>Creates a pipe that shares <paramref name="source"/>'s spline, with the source's pose and settings, as one undo step, and selects it.</summary>
    internal static void ClonePipe(Greypipe source)
    {
        const string label = "Clone Pipe";
        Undo.IncrementCurrentGroup();
        int group = Undo.GetCurrentGroup();
        Undo.SetCurrentGroupName(label);

        Transform st = source.transform;
        Transform parent = st.parent;
        // A pipe inside a Boolean sits under its Boolean Result; the clone goes beside the outermost one.
        for (var owner = GreyGeometry.Owner(source); owner != null; owner = GreyGeometry.Owner(owner))
            parent = owner.transform.parent;
        var go = GreyPrimitiveSettings.PlacePrimitive<Greypipe>(source.name + " Clone", st.position, st.rotation, parent,
            meshCollider: source.GetComponent<MeshCollider>() != null, select: false);
        MatchWorldScale(go.transform, st);

        var clone = CopyPrimitiveSettings<Greypipe>(source, go);
        // A Boolean hides its inputs' renderer and collider; the clone is in no Boolean.
        go.GetComponent<MeshRenderer>().enabled = true;
        if (go.TryGetComponent<MeshCollider>(out var collider)) collider.enabled = true;
        clone.BaseGirth = source.BaseGirth;
        clone.LengthSubdivMultiplier = source.LengthSubdivMultiplier;
        clone.GirthSubdivMultiplier = source.GirthSubdivMultiplier;
        clone.UvUMultiplier = source.UvUMultiplier;
        clone.UvVMultiplier = source.UvVMultiplier;
        clone.UvUOffset = source.UvUOffset;
        clone.UvVOffset = source.UvVOffset;
        clone.ArcStartDegrees = source.ArcStartDegrees;
        clone.ArcEndDegrees = source.ArcEndDegrees;
        clone.StartCap = source.StartCap;
        clone.EndCap = source.EndCap;
        clone.DoubleSided = source.DoubleSided;
        clone.ShellWidth = source.ShellWidth;
        clone.CopyGapsFrom(source);

        using var sharedScope = ListPool<Greypipe>.Get(out var shared);
        source.GetSharedSplinePipes(shared);
        Undo.RegisterCompleteObjectUndo(source, label);
        foreach (var pipe in shared) Undo.RegisterCompleteObjectUndo(pipe, label);
        clone.ShareSplineWith(source);
        clone.RebuildMesh();
        EditorUtility.SetDirty(source);
        foreach (var pipe in shared) EditorUtility.SetDirty(pipe);
        EditorUtility.SetDirty(clone);

        Undo.CollapseUndoOperations(group);
        Selection.activeGameObject = go;
    }

    /// <summary>Stops a pipe sharing its spline with the pipes it was cloned with; every pipe keeps its shape. One undo step.</summary>
    internal static void UnsharePipeSpline(Greypipe pipe)
    {
        const string label = "Unlink Pipe Clone";
        Undo.IncrementCurrentGroup();
        int group = Undo.GetCurrentGroup();
        Undo.SetCurrentGroupName(label);
        using var sharedScope = ListPool<Greypipe>.Get(out var shared);
        pipe.GetSharedSplinePipes(shared);
        Undo.RegisterCompleteObjectUndo(pipe, label);
        foreach (var other in shared) Undo.RegisterCompleteObjectUndo(other, label);
        pipe.UnshareSpline();
        EditorUtility.SetDirty(pipe);
        foreach (var other in shared) EditorUtility.SetDirty(other);
        Undo.CollapseUndoOperations(group);
    }

    /// <summary>Gives <paramref name="target"/> the world scale of <paramref name="source"/> under its own parent.</summary>
    static void MatchWorldScale(Transform target, Transform source)
    {
        if (target.parent == source.parent)
        {
            target.localScale = source.localScale;
            return;
        }
        Vector3 scale = source.lossyScale;
        Vector3 parentScale = target.parent != null ? target.parent.lossyScale : Vector3.one;
        target.localScale = new Vector3(
            Mathf.Approximately(parentScale.x, 0f) ? scale.x : scale.x / parentScale.x,
            Mathf.Approximately(parentScale.y, 0f) ? scale.y : scale.y / parentScale.y,
            Mathf.Approximately(parentScale.z, 0f) ? scale.z : scale.z / parentScale.z);
    }
}
#endif

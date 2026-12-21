#if UNITY_EDITOR
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;
using UnityEngine.Pool;

/// <summary>
/// Keeps linked roads and pipes attached while Transforms move, with any tool: when a selected
/// object moves, the ledges and branch roads of every Greyroad in it and the linked pipes of every
/// Greypipe in it are rebuilt from the new pose, and a moved ledge, branch road or linked pipe is
/// rebuilt back onto its source. Driven from the Scene View by <see cref="GreyboxSeamSolver"/>; it
/// does work only on a frame where a selected Transform moved.
/// </summary>
static class GreySplineLinkWatcher
{
    static readonly Dictionary<EntityId, Matrix4x4> s_lastMatrix = new Dictionary<EntityId, Matrix4x4>();
    static bool s_ownsDeferredPersist;

    internal static void OnSelectionChanged()
    {
        FinishDeferredPersist();
        s_lastMatrix.Clear();
    }

    internal static void OnSceneGui(SceneView sv)
    {
        Event e = Event.current;
        bool released = e.rawType == EventType.MouseUp || GUIUtility.hotControl == 0;
        if (e.type != EventType.Repaint && e.type != EventType.MouseDrag && e.rawType != EventType.MouseUp)
        {
            if (released) FinishDeferredPersist();
            return;
        }

        using var dependentsScope = ListPool<GreyPrimitive>.Get(out var dependents);
        CollectMovedDependents(dependents);
        try
        {
            if (dependents.Count == 0) return;
            // Mid-drag rebuilds update the live mesh only; another tool may already own that scope.
            if (!released && !GreyPrimitive.IsPersistenceDeferred)
            {
                GreyPrimitive.BeginDeferredPersist();
                s_ownsDeferredPersist = true;
            }
            foreach (var primitive in dependents)
            {
                primitive.RebuildMesh();
                EditorUtility.SetDirty(primitive);
            }
            sv.Repaint();
        }
        finally
        {
            if (released) FinishDeferredPersist();
        }
    }

    /// <summary>Roads and pipes to rebuild because a selected Transform moved since the last check.</summary>
    static void CollectMovedDependents(List<GreyPrimitive> dependents)
    {
        Transform[] selection = Selection.transforms;
        if (selection == null || selection.Length == 0) return;

        using var roadsScope = ListPool<Greyroad>.Get(out var roads);
        using var linkedScope = ListPool<Greyroad>.Get(out var linked);
        using var pipesScope = ListPool<Greypipe>.Get(out var pipes);
        using var linkedPipesScope = ListPool<Greypipe>.Get(out var linkedPipes);
        using var addedScope = HashSetPool<EntityId>.Get(out var added);
        foreach (Transform t in selection)
        {
            if (t == null) continue; // Selection can contain objects deleted during the event.
            Matrix4x4 matrix = t.localToWorldMatrix;
            EntityId id = t.GetEntityId();
            bool known = s_lastMatrix.TryGetValue(id, out Matrix4x4 previous);
            if (known && previous == matrix) continue;
            s_lastMatrix[id] = matrix;
            if (!known) continue; // first sighting: record the baseline only

            t.GetComponentsInChildren(true, roads);
            foreach (var road in roads)
            {
                if (road.IsLedge || road.IsBranch || road.IsEndBranch) Add(road, dependents, added);
                road.GetLedges(linked);
                foreach (var ledge in linked) Add(ledge, dependents, added);
                road.GetBranches(linked);
                foreach (var branch in linked) Add(branch, dependents, added);
            }

            t.GetComponentsInChildren(true, pipes);
            foreach (var pipe in pipes)
            {
                if (pipe.IsAnchored(false) || pipe.IsAnchored(true)) Add(pipe, dependents, added);
                pipe.GetBranches(linkedPipes);
                foreach (var branch in linkedPipes) Add(branch, dependents, added);
            }
        }
    }

    static void Add(GreyPrimitive primitive, List<GreyPrimitive> dependents, HashSet<EntityId> added)
    {
        if (added.Add(primitive.GetEntityId())) dependents.Add(primitive);
    }

    static void FinishDeferredPersist()
    {
        if (!s_ownsDeferredPersist) return;
        s_ownsDeferredPersist = false;
        GreyPrimitive.EndDeferredPersist();
    }
}
#endif

using System.Collections.Generic;
using UnityEditor;
using UnityEngine;
using UnityEngine.Pool;

[CustomEditor(typeof(GreyPrimitive), true)]
[CanEditMultipleObjects]
public class GreyPrimitiveEditor : Editor
{
    static readonly GUIContent s_booleanLabel = new GUIContent(
        "Add Operator",
        "Grey object to subtract from this one: a primitive, a linked group or another Boolean. Drag it here or " +
        "use Pick. This object stays, shows the cut and gets 'Boolean' in its name; the Operator moves under it " +
        "and stops rendering. An Operator already used by another Boolean stays in place and is shared.");

    static readonly GUIContent s_operatorLabel = new GUIContent(
        "Operator",
        "A Grey object subtracted from this one, with the material of the faces it cuts (empty = this object's " +
        "first material). Choose another object to replace it, or None to remove it.");

    static readonly GUIContent s_removeCutLabel = new GUIContent(
        "X",
        "Remove this Operator. It moves out next to this object and renders again.");

    static readonly GUIContent s_resultOperatorLabel = new GUIContent(
        "Result Operator",
        "The Operator of the Boolean Result this object is the Subject of. Clear the field to undo that Boolean " +
        "only. Add further Operators on the Boolean Result itself.");

    static readonly GUIContent s_cutMaterialLabel = new GUIContent(
        "Cut Material",
        "Material for the faces the Operator cuts. Empty = the cut faces use the Subject's material. " +
        "Assigned = the Boolean Result gets an extra material slot for the cut faces only.");

    static readonly GUIContent s_pickLabel = new GUIContent(
        "Pick",
        "Click a Grey object in the Scene View or Hierarchy to use as the Operator. Esc cancels.");

    static readonly GUIContent s_pickingLabel = new GUIContent(
        "Picking…",
        "Waiting for a Grey object click in the Scene View or Hierarchy. Esc cancels.");

    static readonly GUIContent s_rebuildLabel = new GUIContent(
        "Rebuild Mesh",
        "Regenerate this object's mesh and every Boolean Result that uses it.");

    static readonly GUIContent s_setColliderLabel = new GUIContent(
        "Set Collider",
        "Assign the generated mesh to this object's MeshCollider.");

    static readonly GUIContent s_recenterLabel = new GUIContent(
        "Recenter Pivot",
        "Move the pivot to the center of the box's bounding box, shifting the transform so the geometry " +
        "stays put.");

    static readonly GUIContent s_unlinkRoadLabel = new GUIContent(
        "Unlink",
        "Stop following the source road. The road keeps its current shape and becomes a normal road.");

    static readonly GUIContent s_unlinkPipeLabel = new GUIContent(
        "Unlink",
        "Free this end from the pipe it is linked to. The pipe keeps its current shape.");

    static readonly GUIContent s_clonePipeLabel = new GUIContent(
        "Clone",
        "Create a second pipe in the same place that shares this pipe's spline: a spline edit to either pipe " +
        "changes both. Each pipe keeps its own Transform, girth, shell, subdivisions, caps, material and Boolean.");

    static readonly GUIContent s_unsharePipeLabel = new GUIContent(
        "Unlink",
        "Stop sharing the spline with the pipes this one was cloned with. Every pipe keeps its current shape.");

    static readonly GUIContent s_addLedgeLabel = new GUIContent(
        "Add Ledge",
        "Create a ledge along one whole edge of this road. RMB-drag along an edge in Edit Mode for a partial one.");

    static readonly GUIContent s_ledgeLeftLabel = new GUIContent(
        "Left",
        "Create a ledge along the whole left edge of this road.");

    static readonly GUIContent s_ledgeRightLabel = new GUIContent(
        "Right",
        "Create a ledge along the whole right edge of this road.");

    internal static readonly GUIContent ExplodeLabel = new GUIContent(
        "Explode Boolean",
        "Undo the whole Boolean this object belongs to, including nested Booleans and groups. Every input returns " +
        "to the outermost Boolean's parent as a separate, visible primitive. Linked boxes stay linked in a link " +
        "folder. Operators also used by other Booleans stay with them.");

    // Rebuilds are push-only: every path that mutates the primitive's state explicitly triggers
    // RebuildMesh. Inspector edits go through the change-check below. Undo/redo rebuilds are
    // handled by GreyboxUndoRebuilder, which rebuilds only what the undo actually touched.
    protected virtual void OnEnable()
    {
        GreyBooleanLiveWatcher.Acquire();
    }

    // Frame Selected (F) frames the Edit Mode sub-object selection when there is one. Protected, not
    // private: Unity finds these by reflection on the derived editor type (GreyboxEditor).
    protected bool HasFrameBounds() => GPEdit.TryGetSubSelectionBounds(out _);

    protected Bounds OnGetFrameBounds()
    {
        GPEdit.TryGetSubSelectionBounds(out var bounds);
        return bounds;
    }

    protected virtual void OnDisable()
    {
        GreyBooleanLiveWatcher.Release();
    }

    public override void OnInspectorGUI()
    {
        var prim = (GreyPrimitive)target;
        bool isLive = prim.MeshIsLive;

        var rect = EditorGUILayout.GetControlRect(false, EditorGUIUtility.singleLineHeight);
        var label = isLive ? "Mesh: Live" : "Mesh: Serialized";
        var color = isLive ? new Color(1f, 0.75f, 0.3f) : new Color(0.4f, 0.8f, 0.4f);

        var style = new GUIStyle(EditorStyles.miniLabel)
        {
            fontStyle = FontStyle.Bold,
            normal = { textColor = color }
        };
        EditorGUI.LabelField(rect, label, style);

        serializedObject.Update();
        EditorGUI.BeginChangeCheck();
        DrawPropertiesExcluding(serializedObject, "m_Script", "_booleanOperator", "_booleanCutMaterial");
        DrawBooleanRow();
        bool changed = EditorGUI.EndChangeCheck();
        serializedObject.ApplyModifiedProperties();

        if (changed) RebuildAndSyncTargets();

        EditorGUILayout.Space();
        using (new EditorGUILayout.HorizontalScope())
        {
            if (GUILayout.Button(s_rebuildLabel))
                RebuildAndSyncTargets();
            if (prim.UsesColliderMesh && GUILayout.Button(s_setColliderLabel))
                foreach (var t in targets)
                    if (t is GreyPrimitive p) p.ApplyColliderMesh();
        }

        if (prim is Greybox && GUILayout.Button(s_recenterLabel))
            foreach (var t in targets)
                if (t is Greybox g) RecenterGreyboxPivot(g);

        if ((prim is GreyBooleanResult || prim.HasBooleanCuts || GreyGeometry.Owner(prim) != null) && GUILayout.Button(ExplodeLabel))
        {
            // One target can sit inside another target's tree, which the first Explode already destroyed.
            foreach (var t in targets)
                if (t != null) GreyBooleanOrchestrator.Explode((GreyPrimitive)t);
            GUIUtility.ExitGUI();
        }

        if (targets.Length == 1 && prim is Greyroad road)
        {
            // A ledge cannot have ledges.
            if (!road.IsLedge) DrawAddLedgeRow(road);
            if (road.IsLedge) DrawLinkRow("Ledge of " + road.LedgeSource.name, s_unlinkRoadLabel, () => GPEdit.UnlinkLedge(road));
            if (road.IsBranch) DrawLinkRow("Start on " + road.BranchSource.name, s_unlinkRoadLabel, () => GPEdit.UnlinkBranch(road, false));
            if (road.IsEndBranch) DrawLinkRow("End on " + road.AnchorSource(true).name, s_unlinkRoadLabel, () => GPEdit.UnlinkBranch(road, true));
        }

        if (targets.Length == 1 && prim is Greypipe pipe)
        {
            if (pipe.IsAnchored(false)) DrawLinkRow("Start on " + pipe.AnchorSource(false).name, s_unlinkPipeLabel, () => GPEdit.UnlinkPipeEnd(pipe, false));
            if (pipe.IsAnchored(true)) DrawLinkRow("End on " + pipe.AnchorSource(true).name, s_unlinkPipeLabel, () => GPEdit.UnlinkPipeEnd(pipe, true));
            if (pipe.SharesSpline) DrawLinkRow(SharedSplineText(pipe), s_unsharePipeLabel, () => GPEdit.UnsharePipeSpline(pipe));
            DrawClonePipeRow(pipe);
        }
    }

    static void DrawClonePipeRow(Greypipe pipe)
    {
        EditorGUILayout.Space();
        // The new pipe becomes the selection, so this Inspector's layout ends here.
        if (GUILayout.Button(s_clonePipeLabel))
        {
            GPEdit.ClonePipe(pipe);
            GUIUtility.ExitGUI();
        }
    }

    static string SharedSplineText(Greypipe pipe)
    {
        using var sharedScope = ListPool<Greypipe>.Get(out var shared);
        pipe.GetSharedSplinePipes(shared);
        string text = "Shares spline with " + shared[0].name;
        return shared.Count == 1 ? text : text + " and " + (shared.Count - 1) + " more";
    }

    static void DrawAddLedgeRow(Greyroad road)
    {
        EditorGUILayout.Space();
        using (new EditorGUILayout.HorizontalScope())
        {
            EditorGUILayout.PrefixLabel(s_addLedgeLabel);
            // The new ledge becomes the selection, so this Inspector's layout ends here.
            if (GUILayout.Button(s_ledgeLeftLabel))
            {
                GPEdit.CreateFullLedge(road, -1);
                GUIUtility.ExitGUI();
            }
            if (GUILayout.Button(s_ledgeRightLabel))
            {
                GPEdit.CreateFullLedge(road, 1);
                GUIUtility.ExitGUI();
            }
        }
    }

    static void DrawLinkRow(string text, GUIContent unlinkLabel, System.Action unlink)
    {
        EditorGUILayout.Space();
        using (new EditorGUILayout.HorizontalScope(EditorStyles.helpBox))
        {
            EditorGUILayout.LabelField(text, EditorStyles.miniLabel);
            if (GUILayout.Button(unlinkLabel, GUILayout.Width(70f)))
            {
                unlink();
                GUIUtility.ExitGUI();
            }
        }
    }

    // Re-origin a Greybox at its bounding-box center: shift every corner by -center in local space and
    // push the transform by +center in world space, so the geometry doesn't visibly move. Seam-welded
    // partners need no resync — nothing changes in world space.
    internal static void RecenterGreyboxPivot(Greybox gb, bool rebuild = true)
    {
        var corners = gb.Corners;
        Vector3 min = corners[0], max = corners[0];
        for (int i = 1; i < corners.Length; i++)
        {
            min = Vector3.Min(min, corners[i]);
            max = Vector3.Max(max, corners[i]);
        }
        Vector3 center = (min + max) * 0.5f;
        if (center.sqrMagnitude < 1e-12f) return; // already centered

        Undo.RegisterCompleteObjectUndo(gb, "Recenter Greybox Pivot");
        Undo.RegisterCompleteObjectUndo(gb.transform, "Recenter Greybox Pivot");

        using var posesScope = ListPool<(Transform child, Pose pose)>.Get(out var childPoses);
        RecordChildWorldPoses(gb.transform, childPoses, "Recenter Greybox Pivot");
        gb.transform.position += gb.transform.TransformVector(center);
        RestoreChildWorldPoses(childPoses);

        for (int i = 0; i < corners.Length; i++)
            corners[i] -= center;

        if (rebuild)
        {
            gb.RebuildMesh();
            GreyBooleanOrchestrator.ReBakeFrom(gb);
        }
        EditorUtility.SetDirty(gb);
    }

    // A pivot recenter moves and rotates the primitive's transform. Record its children's world poses before
    // it and restore them after it, so children (Boolean Operators and anything else parented under it) stay put.
    internal static void RecordChildWorldPoses(Transform parent, List<(Transform child, Pose pose)> poses, string undoName)
    {
        for (int i = 0; i < parent.childCount; i++)
        {
            var child = parent.GetChild(i);
            Undo.RecordObject(child, undoName);
            poses.Add((child, new Pose(child.position, child.rotation)));
        }
    }

    internal static void RestoreChildWorldPoses(List<(Transform child, Pose pose)> poses)
    {
        foreach (var (child, pose) in poses)
        {
            child.SetPositionAndRotation(pose.position, pose.rotation);
            EditorUtility.SetDirty(child);
        }
    }

    // The Boolean controls are exposed on Greybox, Greyroad (roads and ledges), Greypipe, linked groups and
    // Boolean Results, for one selected object.
    void DrawBooleanRow()
    {
        if (targets.Length == 1 && SupportsBoolean((GreyPrimitive)target)) DrawBooleanControls((GreyPrimitive)target);
    }

    internal static bool SupportsBoolean(GreyPrimitive primitive) =>
        primitive is Greybox || primitive is Greyroad || primitive is Greypipe || primitive is GreyBooleanResult
        || primitive is GreyboxCompound;

    /// <summary>
    /// Draws the Operators that cut the selected primitive's cut target (see
    /// <see cref="GreyBooleanOrchestrator.CutTarget"/>), one row each, and the row that adds one. A Subject
    /// inside a Boolean Result also gets the Operator field of that result. Every change is applied at once.
    /// </summary>
    static void DrawBooleanControls(GreyPrimitive selected)
    {
        var subject = GreyBooleanOrchestrator.EditSubject(selected);
        if (subject.BooleanOperator != null) DrawResultOperator(subject);

        var target = GreyBooleanOrchestrator.CutTarget(selected);
        var cuts = target.BooleanCuts;
        for (int i = 0; i < cuts.Count; i++)
        {
            using (new EditorGUILayout.HorizontalScope())
            {
                var current = cuts[i].Operator;
                EditorGUI.BeginChangeCheck();
                var chosen = EditorGUILayout.ObjectField(s_operatorLabel, current != null ? current.gameObject : null,
                    typeof(GameObject), true) as GameObject;
                if (EditorGUI.EndChangeCheck())
                {
                    var picked = GreyBooleanOrchestrator.ResolveObject(chosen);
                    // An object that is no Grey object is not an Operator; the row stays as it is.
                    if (chosen == null || (picked != null && picked != current))
                    {
                        GreyBooleanOrchestrator.RemoveCut(target, i);
                        if (picked != null) GreyBooleanOrchestrator.AddCut(target, picked);
                        GUIUtility.ExitGUI();
                    }
                }

                EditorGUI.BeginChangeCheck();
                var material = EditorGUILayout.ObjectField(cuts[i].CutMaterial, typeof(Material), false,
                    GUILayout.Width(90f)) as Material;
                if (EditorGUI.EndChangeCheck())
                {
                    GreyBooleanOrchestrator.SetCutMaterial(target, i, material);
                    GUIUtility.ExitGUI();
                }

                if (GUILayout.Button(s_removeCutLabel, GUILayout.Width(22f)))
                {
                    GreyBooleanOrchestrator.RemoveCut(target, i);
                    GUIUtility.ExitGUI();
                }
            }
        }

        DrawAddOperator(selected);
    }

    /// <summary>The button that starts picking an Operator for the selected primitive in the Scene View or Hierarchy.</summary>
    internal static void DrawPickButton(GreyPrimitive selected, params GUILayoutOption[] options)
    {
        var subject = GreyBooleanOrchestrator.EditSubject(selected);
        bool picking = GreyBooleanPicker.IsPicking && GreyBooleanPicker.PickingSubject == subject;
        if (GUILayout.Button(picking ? s_pickingLabel : s_pickLabel, options)) GreyBooleanPicker.Begin(subject);
    }

    // The row that adds an Operator to the selected primitive's cut target: a field to drop a Grey object
    // on, and the Pick button.
    static void DrawAddOperator(GreyPrimitive selected)
    {
        using (new EditorGUILayout.HorizontalScope())
        {
            EditorGUI.BeginChangeCheck();
            var dropped = EditorGUILayout.ObjectField(s_booleanLabel, null, typeof(GameObject), true) as GameObject;
            if (EditorGUI.EndChangeCheck())
            {
                var picked = GreyBooleanOrchestrator.ResolveObject(dropped);
                if (picked != null)
                {
                    GreyBooleanOrchestrator.AddCut(selected, picked);
                    GUIUtility.ExitGUI();
                }
            }
            DrawPickButton(selected, GUILayout.Width(64f));
        }
    }

    // The Operator and the cut material of a Boolean Result, which are fields of its Subject.
    static void DrawResultOperator(GreyPrimitive subject)
    {
        using var settings = new SerializedObject(subject);
        var prop = settings.FindProperty("_booleanOperator");
        EditorGUI.BeginChangeCheck();
        var current = prop.objectReferenceValue as GreyPrimitive;
        var chosen = EditorGUILayout.ObjectField(s_resultOperatorLabel, current != null ? current.gameObject : null,
            typeof(GameObject), true) as GameObject;
        if (EditorGUI.EndChangeCheck())
        {
            var picked = GreyBooleanOrchestrator.ResolveObject(chosen);
            if (chosen == null || picked != null) prop.objectReferenceValue = picked;
        }
        EditorGUILayout.PropertyField(settings.FindProperty("_booleanCutMaterial"), s_cutMaterialLabel);
        if (!settings.ApplyModifiedProperties()) return;
        GreyBooleanOrchestrator.Sync(subject);
        GreyBooleanOrchestrator.ReBakeFrom(subject);
    }

    void RebuildAndSyncTargets()
    {
        GreyBooleanOrchestrator.DeferWhileControlHeld();
        foreach (var t in targets)
            if (t is GreyPrimitive p)
            {
                if (p is Greybox gb && GreyPrimitiveSettings.AutoUpdatePivot)
                    RecenterGreyboxPivot(gb, rebuild: false);
                RebuildMeshWithSharedSplinePipes(p);
                GreyBooleanOrchestrator.Sync(p);
                // A road's or a pipe's rebuild above already re-baked the results that reference it.
                if (!GreyBooleanOrchestrator.RebakesOnRebuild(p)) GreyBooleanOrchestrator.ReBakeFrom(p);
            }
    }

    // Rebuilds a primitive. A pipe's rebuild also rebuilds the pipes sharing its spline whose vertices
    // it changed; the Booleans those feed are re-baked here when a rebuild does not re-bake by itself.
    static void RebuildMeshWithSharedSplinePipes(GreyPrimitive prim)
    {
        if (!(prim is Greypipe pipe) || !pipe.SharesSpline || GreyBooleanOrchestrator.RebakesOnRebuild(prim))
        {
            prim.RebuildMesh();
            return;
        }

        using var rebuiltScope = ListPool<GreyPrimitive>.Get(out var rebuilt);
        using var sharedScope = ListPool<Greypipe>.Get(out var shared);
        System.Action<GreyPrimitive> record = rebuilt.Add;
        GreyPrimitive.Rebuilt += record;
        try
        {
            pipe.RebuildMesh();
        }
        finally
        {
            GreyPrimitive.Rebuilt -= record;
        }
        pipe.GetSharedSplinePipes(shared);
        foreach (var other in shared)
            if (rebuilt.Contains(other)) GreyBooleanOrchestrator.ReBakeFrom(other);
    }

    // Rebuild a single primitive together with everything derived from it — its own boolean,
    // any result that references it, and any seam-welded boxes. Called by GreyboxUndoRebuilder
    // for each primitive an undo/redo actually touched.
    internal static void RebuildPrimitiveAndDependents(GreyPrimitive prim)
    {
        if (prim == null) return;
        GreyBooleanOrchestrator.DeferWhileControlHeld();
        RebuildMeshWithSharedSplinePipes(prim);
        GreyBooleanOrchestrator.Sync(prim);       // reconcile prim's own boolean (a changed/cleared operator)
        // Re-bake any result that references prim, up the chain. A road's or a pipe's rebuild above already did.
        if (!GreyBooleanOrchestrator.RebakesOnRebuild(prim)) GreyBooleanOrchestrator.ReBakeFrom(prim);
        if (prim is Greybox gb)
            GreyboxSeamSolver.RebuildSeamPartners(gb);
    }
}

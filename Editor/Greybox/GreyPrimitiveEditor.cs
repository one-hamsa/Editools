using UnityEditor;
using UnityEngine;
using UnityEngine.Pool;

[CustomEditor(typeof(GreyPrimitive), true)]
[CanEditMultipleObjects]
public class GreyPrimitiveEditor : Editor
{
    static readonly GUIContent s_booleanLabel = new GUIContent(
        "Boolean",
        "Grey object to subtract from this one: a primitive, a linked group or a Boolean Result. Drag it here " +
        "or use Pick. Creates a Boolean Result that holds both inputs. An Operator already used by another " +
        "Boolean stays in place and is shared. Clear the field to undo this Boolean only.");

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

        if ((prim is GreyBooleanResult || GreyGeometry.Owner(prim) != null) && GUILayout.Button(ExplodeLabel))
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

        for (int i = 0; i < gb.transform.childCount; i++)
        {
            var child = gb.transform.GetChild(i);
            Undo.RegisterCompleteObjectUndo(child, "Recenter Greybox Pivot");
            child.localPosition -= center;
        }

        gb.transform.position += gb.transform.TransformVector(center);
        for (int i = 0; i < corners.Length; i++)
            corners[i] -= center;

        if (rebuild)
        {
            gb.RebuildMesh();
            GreyBooleanOrchestrator.ReBakeFrom(gb);
        }
        EditorUtility.SetDirty(gb);
    }

    // The Boolean field is exposed on Greybox, Greyroad (roads and ledges), Greypipe and Boolean Results
    // (so it can be chained). Drawn with a Pick button beside it.
    void DrawBooleanRow()
    {
        if (!(target is Greybox) && !(target is Greyroad) && !(target is Greypipe) && !(target is GreyBooleanResult)
            && !(target is GreyboxCompound)) return;

        var subject = GreyBooleanOrchestrator.EditSubject((GreyPrimitive)target);
        var settings = subject == target ? serializedObject : new SerializedObject(subject);
        if (settings != serializedObject) settings.Update();
        var prop = settings.FindProperty("_booleanOperator");
        EditorGUI.BeginChangeCheck();
        DrawBooleanInput(settings, subject, s_booleanLabel);
        if (prop.objectReferenceValue != null)
            EditorGUILayout.PropertyField(settings.FindProperty("_booleanCutMaterial"), s_cutMaterialLabel);
        bool changed = EditorGUI.EndChangeCheck();
        if (settings != serializedObject && changed)
        {
            settings.ApplyModifiedProperties();
            GreyBooleanOrchestrator.Sync(subject);
        }
    }

    internal static bool DrawBooleanInput(SerializedObject settings, GreyPrimitive subject, GUIContent label)
    {
        var prop = settings.FindProperty("_booleanOperator");
        EditorGUI.BeginChangeCheck();
        using (new EditorGUILayout.HorizontalScope())
        {
            var current = prop.objectReferenceValue as GreyPrimitive;
            EditorGUI.showMixedValue = prop.hasMultipleDifferentValues;
            EditorGUI.BeginChangeCheck();
            var selected = EditorGUILayout.ObjectField(label, current != null ? current.gameObject : null,
                typeof(GameObject), true) as GameObject;
            if (EditorGUI.EndChangeCheck())
            {
                var picked = GreyBooleanOrchestrator.ResolveObject(selected);
                if (selected == null || picked != null) prop.objectReferenceValue = picked;
            }
            EditorGUI.showMixedValue = false;
            bool picking = GreyBooleanPicker.IsPicking && GreyBooleanPicker.PickingSubject == subject;
            if (GUILayout.Button(picking ? s_pickingLabel : s_pickLabel, GUILayout.Width(64f))) GreyBooleanPicker.Begin(subject);
        }
        return EditorGUI.EndChangeCheck();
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

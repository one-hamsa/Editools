#if UNITY_EDITOR
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;
using UnityEngine.Pool;
using UnityEngine.SceneManagement;

// Owns structural changes to the geometry graph. Welds and folders do not define Boolean inputs.
static class GreyBooleanOrchestrator
{
    const string k_Label = "Edit Boolean";
    const string k_ExplodeLabel = "Explode Boolean";
    static readonly Dictionary<int, GreyPrimitive> s_nodes = new Dictionary<int, GreyPrimitive>();
    static readonly Dictionary<int, long> s_structure = new Dictionary<int, long>();
    static readonly HashSet<int> s_pending = new HashSet<int>();

    // ─── Cuts in place ──────────────────────────────────────────
    // A new Boolean lives on the object it cuts (GreyPrimitive.BooleanCuts): the object keeps its place
    // and shows the cut mesh, and each Operator becomes a hidden child of it. Booleans made as a
    // 'Boolean Result' parent (Reconcile and Teardown below) keep working and are not converted.

    const string k_AddCutLabel = "Add Boolean Operator";
    const string k_RemoveCutLabel = "Remove Boolean Operator";
    const string k_CutMaterialLabel = "Set Boolean Cut Material";
    // Appended to the name of an object while it is cut.
    const string k_CutNameSuffix = " Boolean";

    /// <summary>
    /// The primitive a new Operator of the selected one is added to: the linked group of a grouped box, the
    /// outermost Boolean Result of a Subject inside one, else the primitive itself.
    /// </summary>
    internal static GreyPrimitive CutTarget(GreyPrimitive selected)
    {
        var target = EditSubject(selected);
        // The bound only keeps a corrupt scene from hanging the walk.
        for (int i = 0; i < 256; i++)
        {
            var result = FindResultFor(target);
            if (result == null) break;
            target = result;
        }
        return target;
    }

    /// <summary>
    /// Adds <paramref name="op"/> as the last Operator of the selected primitive's cut target (see
    /// <see cref="CutTarget"/>). The Operator moves under the target and stops rendering; one that another
    /// Boolean or group already uses stays where it is and is shared. Returns false, with a warning and
    /// nothing changed, when the Operator cannot cut the target.
    /// </summary>
    internal static bool AddCut(GreyPrimitive selected, GreyPrimitive op)
    {
        var target = CutTarget(selected);
        if (target.HasBooleanOperator(op))
        {
            Debug.LogWarning("[GreyBoolean] This object already uses that Operator.", target);
            return false;
        }
        if (!CanOperate(target, op, operatorMayBeChild: true) || !CanPrepare(target, false) || !CanPrepare(op, false)) return false;

        Undo.IncrementCurrentGroup();
        int undoGroup = Undo.GetCurrentGroup();
        Undo.SetCurrentGroupName(k_AddCutLabel);

        target = ResolveLinkedInput(target);
        using var consumersScope = ListPool<GreyPrimitive>.Get(out var consumers);
        CollectConsumers(op, consumers);
        bool sharedOperator = consumers.Count > 0;
        bool keepOperatorHierarchy = sharedOperator
            || (op.transform.parent != null && op.transform.parent.GetComponentInParent<GreyBooleanResult>(true) != null);
        if (!keepOperatorHierarchy) op = ResolveLinkedInput(op, true);
        EnsureManagedInput(target);

        Undo.RegisterCompleteObjectUndo(target, k_AddCutLabel);
        bool firstCut = !target.HasBooleanCuts;
        target.AddBooleanCut(op, null);
        if (!sharedOperator) SetOwner(op, target);
        if (!keepOperatorHierarchy) MoveInput(op, target.transform);
        if (firstCut) SetCutNameSuffix(target, true);
        MarkChanged(target);

        Register(target);
        RebuildTree(target);
        ReBakeFrom(target);
        Undo.CollapseUndoOperations(undoGroup);
        return true;
    }

    /// <summary>
    /// True when <paramref name="op"/> can become an Operator of the selected primitive's cut target: a
    /// Grey object that is not the target, not already one of its Operators and not tied to it by
    /// ownership, hierarchy or linked geometry. Logs nothing, for a picker that filters what it accepts.
    /// </summary>
    internal static bool CanAddCut(GreyPrimitive selected, GreyPrimitive op)
    {
        // Legitimate filter: nothing, or no Grey object, under the cursor.
        if (op == null) return false;
        var target = CutTarget(selected);
        return op != target && !target.HasBooleanOperator(op) && OperateBlocker(target, op, operatorMayBeChild: true) == null;
    }

    /// <summary>
    /// Removes the cut at <paramref name="index"/> of a primitive's own cuts. Its Operator, unless another
    /// Boolean still uses it, moves out next to the primitive and renders again.
    /// </summary>
    internal static void RemoveCut(GreyPrimitive target, int index)
    {
        Undo.IncrementCurrentGroup();
        int undoGroup = Undo.GetCurrentGroup();
        Undo.SetCurrentGroupName(k_RemoveCutLabel);

        var op = target.BooleanCuts[index].Operator;
        Undo.RegisterCompleteObjectUndo(target, k_RemoveCutLabel);
        target.RemoveBooleanCutAt(index);
        // Legitimate filter: a deleted Operator has nothing to release; the same Operator can cut twice.
        if (op != null && !target.HasBooleanOperator(op)) Release(op, target, target.transform.parent);
        if (!target.HasBooleanCuts) SetCutNameSuffix(target, false);
        MarkChanged(target);

        RebuildCutTarget(target);
        Undo.CollapseUndoOperations(undoGroup);
    }

    /// <summary>Sets the material of the faces the cut at <paramref name="index"/> carves.</summary>
    internal static void SetCutMaterial(GreyPrimitive target, int index, Material material)
    {
        Undo.RegisterCompleteObjectUndo(target, k_CutMaterialLabel);
        target.BooleanCuts[index].CutMaterial = material;
        MarkChanged(target);
        RebuildCutTarget(target);
    }

    // Rebuilds a primitive whose own cuts changed, with its inputs and what is built from it. Without
    // cuts left it is no node of the geometry tree any more, so its own mesh is rebuilt here.
    static void RebuildCutTarget(GreyPrimitive target)
    {
        if (!target.HasBooleanCuts)
        {
            target.RebuildMesh();
            ApplyResultMaterials(target);
        }
        RebuildTree(target);
        ReBakeFrom(target);
    }

    static void MarkChanged(GreyPrimitive target)
    {
        EditorUtility.SetDirty(target);
        PrefabUtility.RecordPrefabInstancePropertyModifications(target);
    }

    static void SetCutNameSuffix(GreyPrimitive target, bool cut)
    {
        string name = target.gameObject.name;
        bool hasSuffix = name.EndsWith(k_CutNameSuffix, System.StringComparison.Ordinal);
        if (hasSuffix == cut) return;
        Undo.RecordObject(target.gameObject, cut ? k_AddCutLabel : k_RemoveCutLabel);
        target.gameObject.name = cut ? name + k_CutNameSuffix : name.Substring(0, name.Length - k_CutNameSuffix.Length);
    }

    // ─── Edit-drag rebuilds of primitives cut in place ──────────

    static bool s_bakingScheduledCuts;

    [InitializeOnLoadMethod]
    static void HookCutBakeScheduler()
    {
        GreyPrimitive.CutBakeScheduler = ScheduleCutBake;
        GreyPrimitive.Rebuilt += FollowRebuild;
    }

    // A primitive cut in place re-cuts whenever it is rebuilt. During an edit its rebuilds are coalesced
    // like those of every other Boolean, so only the coalesced pass lets it bake.
    static bool ScheduleCutBake(GreyPrimitive primitive)
    {
        if (s_bakingScheduledCuts) return false;
        using var scope = ListPool<GreyPrimitive>.Get(out var changed);
        changed.Add(primitive);
        RebuildChangedCoalesced(changed);
        return true;
    }

    // ─── Following rebuilds ─────────────────────────────────────
    // Whatever is built from a primitive (a Boolean, a compound) is rebuilt after every rebuild of that
    // primitive, whoever started it. A caller that re-bakes them itself (ReBakeFrom, RebuildChanged,
    // RebuildTree) keeps doing so at once; a rebuild nobody followed up is followed here on the next
    // editor update, once per consumer, inputs first.

    static readonly List<GreyPrimitive> s_followPending = new List<GreyPrimitive>(8);
    static bool s_followScheduled;
    // Above zero while RebuildChanged or RebuildTree rebuilds nodes itself, in order.
    static int s_orderedPasses;

    static void FollowRebuild(GreyPrimitive primitive)
    {
        // An ordered pass, and the closing pass of an edit, rebuild every consumer themselves.
        if (s_orderedPasses > 0 || GreyPrimitive.IsFlushingDeferredPersist) return;
        // A spline primitive is followed at once while Edit Mode is on (OnPrimitiveRebuilt).
        if (RebakesOnRebuild(primitive)) return;
        // Prefab assets are re-baked by the apply guard only; Play mode never re-cuts.
        if (EditorUtility.IsPersistent(primitive) || EditorApplication.isPlayingOrWillChangePlaymode) return;

        using var scope = ListPool<GreyPrimitive>.Get(out var consumers);
        CollectConsumers(primitive, consumers);
        if (consumers.Count == 0) return;
        if (GreyPrimitive.IsPersistenceDeferred)
        {
            RebuildChangedCoalesced(consumers);
            return;
        }
        foreach (var consumer in consumers)
            if (!s_followPending.Contains(consumer)) s_followPending.Add(consumer);
        if (s_followScheduled) return;
        s_followScheduled = true;
        EditorApplication.update += RebuildFollowers;
    }

    /// <summary>
    /// Until the returned scope is disposed, rebuilds are not followed. For a caller that rebuilds a whole
    /// set of primitives itself, the things built from them included (a density change, the split of
    /// duplicated objects off their sources' meshes).
    /// </summary>
    internal static OwnedRebuilds OwnRebuilds()
    {
        s_orderedPasses++;
        return default;
    }

    internal readonly struct OwnedRebuilds : System.IDisposable
    {
        public void Dispose() => s_orderedPasses--;
    }

    static void RebuildFollowers()
    {
        EditorApplication.update -= RebuildFollowers;
        s_followScheduled = false;
        if (s_followPending.Count == 0) return;
        using var scope = ListPool<GreyPrimitive>.Get(out var changed);
        changed.AddRange(s_followPending);
        s_followPending.Clear();
        RebuildChangedCoalesced(changed);
        SceneView.RepaintAll();
    }

    public static void Sync(GreyPrimitive prim)
    {
        if (prim == null || !s_pending.Add(prim.GetInstanceID())) return;
        int id = prim.GetInstanceID();
        EditorApplication.delayCall += () =>
        {
            s_pending.Remove(id);
            if (prim != null) Reconcile(prim);
        };
    }

    internal static GreyPrimitive ResolveObject(GameObject go)
    {
        if (go == null) return null;
        var primitive = go.GetComponent<GreyPrimitive>();
        if (primitive != null) return primitive;
        var seed = go.GetComponentInChildren<Greybox>(true);
        if (seed != null)
        {
            using var scope = ListPool<Greybox>.Get(out var boxes);
            GreyboxLinkHierarchy.Collect(seed, boxes);
            if (GreyboxLinkHierarchy.ExclusiveParent(go.transform, boxes)) return seed;
        }
        return go.GetComponentInParent<GreyPrimitive>();
    }

    internal static GreyPrimitive EditSubject(GreyPrimitive input)
        => input is Greybox && GreyGeometry.Owner(input) is GreyboxCompound compound ? compound : input;

    static GreyBooleanResult FindResultFor(GreyPrimitive subject)
        => GreyGeometry.Owner(subject) is GreyBooleanResult result && result.Subject == subject ? result : null;

    static void Reconcile(GreyPrimitive prim)
    {
        var result = FindResultFor(prim);
        var op = prim.BooleanOperator;
        if (op == null)
        {
            if (result != null && result.Operator != null) Teardown(result);
            else ReBakeFrom(prim);
            return;
        }

        var opOwner = GreyGeometry.Owner(op);
        bool sharedOperator = opOwner != null && opOwner != result;
        using var consumersScope = ListPool<GreyPrimitive>.Get(out var consumers);
        CollectConsumers(op, consumers);
        foreach (var consumer in consumers)
            if (consumer != result) sharedOperator = true;
        bool keepOperatorHierarchy = sharedOperator
            || (op.transform.parent != null
                && op.transform.parent.GetComponentInParent<GreyBooleanResult>(true) != null);
        if (!CanOperate(EditSubject(prim), op) || !CanPrepare(prim) || !CanPrepare(op, false)) return;
        int undoGroup = Undo.GetCurrentGroup();
        var subject = ResolveLinkedInput(prim);
        if (!keepOperatorHierarchy) op = ResolveLinkedInput(op, true);
        if (subject != prim)
        {
            SetBoolean(subject, op, prim.BooleanCutMaterial);
            SetBoolean(prim, null, prim.BooleanCutMaterial);
        }
        else if (op != subject.BooleanOperator) SetBoolean(subject, op, subject.BooleanCutMaterial);
        result = FindResultFor(subject);
        bool created = result == null;
        if (created) result = CreateResultWrapper(subject);
        var previousOperator = result.Operator;
        Undo.RegisterCompleteObjectUndo(result, k_Label);
        result.Configure(subject, op);
        if (previousOperator != null && previousOperator != op)
            Release(previousOperator, result, GreyGeometry.Root(result).transform.parent);
        SetOwner(subject, result);
        if (!sharedOperator) SetOwner(op, result);
        if (!keepOperatorHierarchy) MoveInput(op, result.transform);
        CopySettings(subject, result, created);
        Register(result);
        RebuildTree(result);
        ReBakeFrom(result);
        if (created) Selection.activeObject = result.gameObject;
        Undo.CollapseUndoOperations(undoGroup);
    }

    // A cut in place keeps its Operators as children, so there the Operator may already be below the Subject.
    static bool CanOperate(GreyPrimitive subject, GreyPrimitive op, bool operatorMayBeChild = false)
    {
        string reason = OperateBlocker(subject, op, operatorMayBeChild);
        if (reason == null) return true;
        Debug.LogWarning("[GreyBoolean] " + reason, subject);
        return false;
    }

    /// <summary>Why <paramref name="op"/> cannot cut <paramref name="subject"/>; null when it can.</summary>
    static string OperateBlocker(GreyPrimitive subject, GreyPrimitive op, bool operatorMayBeChild)
    {
        string reason = null;
        if (op == null || GreyGeometry.Contains(subject, op) || GreyGeometry.Contains(op, subject))
            reason = "A Boolean cannot subtract itself or one of its own geometry inputs.";
        else if (!subject.CanBeBooleanInput || !op.CanBeBooleanInput)
            reason = "A Grey object without a volume (a Greyquad) cannot be cut or used as an Operator.";
        else if (subject.transform.IsChildOf(op.transform) || (!operatorMayBeChild && op.transform.IsChildOf(subject.transform)))
            reason = "Boolean inputs cannot contain one another in the hierarchy.";
        else if (subject.gameObject.scene != op.gameObject.scene || EditorUtility.IsPersistent(subject)
            || EditorUtility.IsPersistent(op)) reason = "Boolean inputs must belong to the same scene or prefab stage.";
        if (reason == null)
        {
            using var subjectScope = HashSetPool<int>.Get(out var subjectInputs);
            using var operatorScope = HashSetPool<int>.Get(out var operatorInputs);
            CollectProspectiveInputs(subject, subjectInputs);
            CollectProspectiveInputs(op, operatorInputs);
            if (subjectInputs.Overlaps(operatorInputs)) reason = "A Boolean's complete inputs must not share linked geometry.";
        }
        return reason;
    }

    static void CollectProspectiveInputs(GreyPrimitive root, HashSet<int> inputs)
    {
        using var nodesScope = ListPool<GreyPrimitive>.Get(out var nodes);
        using var boxesScope = ListPool<Greybox>.Get(out var boxes);
        nodes.Add(root);
        for (int i = 0; i < nodes.Count; i++)
        {
            var node = nodes[i];
            if (node == null || !inputs.Add(node.GetInstanceID())) continue;
            node.GetBooleanOperators(nodes);
            if (node is GreyBooleanResult result) { nodes.Add(result.Subject); nodes.Add(result.Operator); }
            else if (node is GreyboxCompound compound) nodes.AddRange(compound.Parts);
            else if (node is Greybox box)
            {
                boxes.Clear();
                GreyboxLinkHierarchy.Collect(box, boxes);
                foreach (var member in boxes)
                {
                    nodes.Add(member);
                    if (OperandScope(member) is GreyboxCompound group) nodes.Add(group);
                }
            }
        }
    }

    static bool CanMove(GreyPrimitive input)
    {
        var stage = UnityEditor.SceneManagement.PrefabStageUtility.GetPrefabStage(input.gameObject);
        return !EditorUtility.IsPersistent(input)
            && (input.hideFlags & HideFlags.NotEditable) == 0
            && (input.gameObject.hideFlags & HideFlags.NotEditable) == 0
            && (stage == null || stage.prefabContentsRoot != input.gameObject)
            && (!PrefabUtility.IsPartOfNonAssetPrefabInstance(input)
                || PrefabUtility.IsOutermostPrefabInstanceRoot(input.gameObject));
    }

    static bool CanPrepare(GreyPrimitive input, bool requireMovement = true)
    {
        if (requireMovement && !CanMove(input))
        {
            Debug.LogWarning("[GreyBoolean] Open the prefab to edit its internal inputs; keep geometry below the prefab contents root.", input);
            return false;
        }
        if (!(input is Greybox box)) return true;
        using var scope = ListPool<Greybox>.Get(out var boxes);
        GreyboxLinkHierarchy.Collect(box, boxes);
        return boxes.Count < 2 || GreyboxLinkHierarchy.Validate(boxes, requireMovement);
    }

    static GreyPrimitive ResolveLinkedInput(GreyPrimitive input, bool preserveHierarchy = false)
    {
        if (!(input is Greybox box)) return input;
        using var scope = ListPool<Greybox>.Get(out var boxes);
        GreyboxLinkHierarchy.Collect(box, boxes);
        if (boxes.Count < 2 && !(GreyGeometry.Owner(box) is GreyboxCompound)) return input;
        if (preserveHierarchy)
        {
            preserveHierarchy = false;
            var destination = GreyboxLinkHierarchy.GroupParent(boxes);
            foreach (var member in boxes)
                if (!CanMove(member) || !GreyboxLinkHierarchy.CanPreserveAttachments(member, destination, boxes))
                {
                    preserveHierarchy = true;
                    break;
                }
        }
        return EnsureLinkedGroup(boxes, preserveHierarchy);
    }

    internal static GreyPrimitive OperandScope(Greybox box)
    {
        GreyPrimitive node = box;
        var owner = GreyGeometry.Owner(node);
        while (owner is GreyboxCompound) { node = owner; owner = GreyGeometry.Owner(node); }
        // An input of a Boolean Result, or the Operator of a primitive cut in place.
        bool booleanInput = owner is GreyBooleanResult || (owner != null && owner.HasBooleanOperator(node));
        return booleanInput || node is GreyboxCompound ? node : null;
    }

    internal static void EnsureManagedInput(GreyPrimitive input)
    {
        var root = GreyGeometry.Root(input);
        if (root.GetComponentInParent<GreyPrimitiveManager>(true) != null || root.GetComponentInParent<GreyMeshGroup>(true) != null) return;
        var parent = GreyPrimitiveSettings.ResolveParent(root.transform.parent, root.gameObject.scene, root.transform);
        if (input is Greybox box)
        {
            using var scope = ListPool<Greybox>.Get(out var boxes);
            GreyboxLinkHierarchy.Collect(box, boxes);
            foreach (var member in boxes)
            {
                var memberRoot = GreyGeometry.Root(member);
                if (memberRoot.GetComponentInParent<GreyPrimitiveManager>(true) == null)
                    MoveInput(memberRoot, parent);
            }
        }
        else MoveInput(root, parent);
    }

    // Promote a linked component into one explicit input, reusing its organizational folder.
    internal static GreyboxCompound EnsureLinkedGroup(List<Greybox> boxes, bool preserveHierarchy = false)
    {
        using var foldersScope = ListPool<Transform>.Get(out var folders);
        GreyboxLinkHierarchy.CollectFolders(boxes, folders);
        GreyPrimitive scope = null;
        foreach (var box in boxes)
        {
            var candidate = OperandScope(box);
            if (candidate != null && (scope == null || GreyGeometry.Owner(candidate) != null)) scope = candidate;
        }
        GreyboxCompound compound = scope as GreyboxCompound;
        if (compound == null)
        {
            var source = scope != null ? scope : boxes[0];
            var owner = GreyGeometry.Owner(source);
            Transform folder = owner == null && !preserveHierarchy ? GreyboxLinkHierarchy.GroupParent(boxes) : null;
            GameObject go;
            if (folder != null) go = folder.gameObject;
            else
            {
                go = new GameObject("Linked Greyboxes");
                SceneManager.MoveGameObjectToScene(go, source.gameObject.scene);
                go.transform.SetParent(source.transform.parent, false);
                go.transform.localPosition = source.transform.localPosition;
                go.transform.localRotation = source.transform.localRotation;
                go.transform.localScale = source.transform.localScale;
                Undo.RegisterCreatedObjectUndo(go, k_Label);
            }
            var managedParent = GreyPrimitiveSettings.ResolveParent(go.transform.parent, go.scene, go.transform);
            if (go.transform.parent != managedParent)
                Undo.SetTransformParent(go.transform, managedParent, k_Label);
            compound = Undo.AddComponent<GreyboxCompound>(go);
            compound.SubdivisionMultiplier = source.SubdivisionMultiplier;
            compound.PlanarUv = source.PlanarUv;
            compound.FlipFaces = source.FlipFaces;
            go.layer = source.gameObject.layer;
            go.isStatic = source.gameObject.isStatic;
            compound.GetComponent<MeshRenderer>().sharedMaterials = source.GetComponent<MeshRenderer>().sharedMaterials;
            if (owner != null) ReplaceInput(owner, source, compound);
            if (owner is GreyBooleanResult result && result.Subject == compound)
            {
                SetBoolean(compound, source.BooleanOperator, source.BooleanCutMaterial);
                SetBoolean(source, null, source.BooleanCutMaterial);
            }
        }
        Undo.RegisterCompleteObjectUndo(compound, k_Label);
        using var oldGroupsScope = ListPool<GreyboxCompound>.Get(out var oldGroups);
        boxes.Sort((a, b) => GreyboxLinkHierarchy.Depth(b.transform).CompareTo(GreyboxLinkHierarchy.Depth(a.transform)));
        foreach (var box in boxes)
        {
            var owner = GreyGeometry.Owner(box);
            if (owner is GreyboxCompound previous && previous != compound)
            {
                Undo.RegisterCompleteObjectUndo(previous, k_Label);
                previous.Parts.Remove(box);
                if (!oldGroups.Contains(previous)) oldGroups.Add(previous);
            }
            if (!compound.Parts.Contains(box)) compound.Parts.Add(box);
            SetOwner(box, compound);
            if (!preserveHierarchy) GreyboxLinkHierarchy.MoveBox(box, compound.transform, k_Label);
        }
        foreach (var old in oldGroups)
            if (old.Parts.Count == 0 && old.transform.childCount == 0 && GreyGeometry.Owner(old) == null)
                Undo.DestroyObjectImmediate(old.gameObject);
        GreyboxLinkHierarchy.RemoveEmptyFolders(folders, compound.transform);
        EditorUtility.SetDirty(compound);
        Register(compound);
        return compound;
    }

    internal static void IncludeLinkedBox(Greybox source, Greybox added)
    {
        if (OperandScope(source) == null) return;
        using var scope = ListPool<Greybox>.Get(out var boxes);
        GreyboxLinkHierarchy.Collect(source, boxes);
        if (!boxes.Contains(added)) boxes.Add(added);
        EnsureLinkedGroup(boxes);
        ReBakeFrom(source);
    }

    static GreyBooleanResult CreateResultWrapper(GreyPrimitive subject)
    {
        EnsureManagedInput(subject);
        var owner = GreyGeometry.Owner(subject);
        var st = subject.transform;
        var go = new GameObject("Boolean Result");
        SceneManager.MoveGameObjectToScene(go, subject.gameObject.scene);
        Undo.RegisterCreatedObjectUndo(go, k_Label);
        var rt = go.transform;
        rt.SetParent(st.parent, false);
        rt.localPosition = st.localPosition;
        rt.localRotation = st.localRotation;
        rt.localScale = st.localScale;
        rt.SetSiblingIndex(st.GetSiblingIndex());
        go.SetActive(subject.gameObject.activeSelf);
        var result = Undo.AddComponent<GreyBooleanResult>(go);
        Undo.AddComponent<MeshCollider>(go);
        if (owner != null) ReplaceInput(owner, subject, result);
        MoveInput(subject, rt);
        return result;
    }

    static void ReplaceInput(GreyPrimitive owner, GreyPrimitive previous, GreyPrimitive replacement)
    {
        Undo.RegisterCompleteObjectUndo(owner, k_Label);
        // The Operator of a primitive cut in place.
        if (owner.HasBooleanOperator(previous))
            owner.ReplaceBooleanOperator(previous, replacement);
        else if (owner is GreyBooleanResult result)
        {
            if (result.Subject == previous)
            {
                result.Configure(replacement, result.Operator);
                SetBoolean(replacement, result.Operator, previous.BooleanCutMaterial);
            }
            else
            {
                result.Configure(result.Subject, replacement);
                if (result.Subject != null) SetBoolean(result.Subject, replacement, result.Subject.BooleanCutMaterial);
            }
        }
        else if (owner is GreyboxCompound compound)
        {
            int index = compound.Parts.IndexOf(previous);
            if (index >= 0) compound.Parts[index] = replacement;
        }
        SetOwner(replacement, owner);
        SetOwner(previous, null);
        EditorUtility.SetDirty(owner);
    }

    static void SetOwner(GreyPrimitive input, GreyPrimitive owner)
    {
        if (input == null || input.GeometryOwner == owner) return;
        Undo.RecordObject(input, k_Label);
        input.GeometryOwner = owner;
        EditorUtility.SetDirty(input);
        PrefabUtility.RecordPrefabInstancePropertyModifications(input);
    }

    static void SetBoolean(GreyPrimitive subject, GreyPrimitive op, Material material)
    {
        var settings = new SerializedObject(subject);
        settings.FindProperty("_booleanOperator").objectReferenceValue = op;
        settings.FindProperty("_booleanCutMaterial").objectReferenceValue = material;
        settings.ApplyModifiedProperties();
    }

    static void Teardown(GreyBooleanResult result)
    {
        var owner = GreyGeometry.Owner(result);
        var host = result.transform.parent;
        var subject = result.Subject;
        var op = result.Operator;
        if (subject != null)
        {
            MoveInput(subject, host);
            if (owner != null) ReplaceInput(owner, result, subject);
            else SetOwner(subject, null);
        }
        Undo.RegisterCompleteObjectUndo(result, k_Label);
        result.Configure(subject, null);
        var root = owner != null ? GreyGeometry.Root(owner) : result;
        Release(op, result, root != null ? root.transform.parent : host);
        if (op != null && op.transform.IsChildOf(result.transform)) MoveInput(op, host);
        // The Operators the result itself was cut by go with it.
        using (ListPool<GreyPrimitive>.Get(out var ownOperators))
        {
            result.GetBooleanOperators(ownOperators);
            result.ClearBooleanCuts();
            foreach (var ownOperator in ownOperators) Release(ownOperator, result, host);
        }
        // Preserve unrelated children rather than deleting them with the wrapper.
        MoveUnrelatedChildren(result.transform, host, k_Label);
        Undo.DestroyObjectImmediate(result.gameObject);
        ReBakeFrom(op);
        if (subject != null)
        {
            RebuildTree(GreyGeometry.Root(subject));
            ReBakeFrom(subject);
        }
    }

    // Dissolves the whole geometry tree containing the input into independent, visible primitives under the
    // root's parent. Inputs also consumed outside the tree stay with those consumers; welded groups keep a link folder.
    internal static void Explode(GreyPrimitive input)
    {
        var root = GreyGeometry.Root(input);
        if (root == null) return; // Root has already logged an ownership cycle.
        using var nodesScope = ListPool<GreyPrimitive>.Get(out var nodes);
        using var leavesScope = ListPool<GreyPrimitive>.Get(out var leaves);
        using var sharedScope = ListPool<GreyPrimitive>.Get(out var shared);
        using var pendingScope = ListPool<GreyPrimitive>.Get(out var pending);
        using var consumersScope = ListPool<GreyPrimitive>.Get(out var consumers);
        using var visitedScope = HashSetPool<int>.Get(out var visited);
        // The primitives of the tree that are cut in place. They stay; their Operators leave them.
        using var cutHostsScope = ListPool<GreyPrimitive>.Get(out var cutHosts);
        bool hasResult = false;
        pending.Add(root);
        for (int i = 0; i < pending.Count; i++)
        {
            var node = pending[i];
            if (node == null || !visited.Add(node.GetInstanceID())) continue;
            consumers.Clear();
            CollectConsumers(node, consumers);
            // Inputs of one tree never overlap, so a second consumer always lies outside the tree.
            if (consumers.Count > 1) { shared.Add(node); continue; }
            if (node.HasBooleanCuts)
            {
                cutHosts.Add(node);
                node.GetBooleanOperators(pending);
            }
            if (node is GreyBooleanResult result)
            {
                hasResult = true;
                nodes.Add(result);
                pending.Add(result.Subject);
                pending.Add(result.Operator);
            }
            else if (node is GreyboxCompound compound)
            {
                nodes.Add(compound);
                pending.AddRange(compound.Parts);
            }
            else leaves.Add(node);
        }
        if (!hasResult && cutHosts.Count == 0)
        {
            Debug.LogWarning("[GreyBoolean] Explode needs a Boolean; this geometry contains none.", input);
            return;
        }
        foreach (var node in nodes)
            if (!CanMove(node))
            {
                Debug.LogWarning("[GreyBoolean] Open the prefab to explode its internal Booleans.", node);
                return;
            }
        foreach (var leaf in leaves)
            if (InsideNodes(leaf.transform, nodes) && !CanMove(leaf))
            {
                Debug.LogWarning("[GreyBoolean] Open the prefab to explode its internal Booleans.", leaf);
                return;
            }

        Undo.IncrementCurrentGroup();
        int undoGroup = Undo.GetCurrentGroup();
        Undo.SetCurrentGroupName(k_ExplodeLabel);
        var host = root.transform.parent;

        using var treeScope = HashSetPool<int>.Get(out var tree);
        foreach (var node in nodes) tree.Add(node.GetInstanceID());
        foreach (var cutHost in cutHosts) tree.Add(cutHost.GetInstanceID());
        foreach (var kept in shared)
        {
            consumers.Clear();
            CollectConsumers(kept, consumers);
            GreyPrimitive consumer = null;
            foreach (var candidate in consumers)
                if (!tree.Contains(candidate.GetInstanceID())) { consumer = candidate; break; }
            if (kept.GeometryOwner == null || tree.Contains(kept.GeometryOwner.GetInstanceID())) SetOwner(kept, consumer);
            if (InsideNodes(kept.transform, nodes) || BelowAnother(kept, cutHosts)) MoveInput(kept, host);
        }

        // A primitive cut in place gives up its cuts first, so it is whole again when it leaves the tree.
        foreach (var cutHost in cutHosts)
        {
            Undo.RegisterCompleteObjectUndo(cutHost, k_ExplodeLabel);
            cutHost.ClearBooleanCuts();
            SetCutNameSuffix(cutHost, false);
            MarkChanged(cutHost);
        }

        // Move nested members first so moving an ancestor cannot change their world geometry.
        leaves.Sort((a, b) => GreyboxLinkHierarchy.Depth(b.transform).CompareTo(GreyboxLinkHierarchy.Depth(a.transform)));
        foreach (var leaf in leaves)
        {
            if (leaf.BooleanOperator != null) SetBoolean(leaf, null, leaf.BooleanCutMaterial);
            SetOwner(leaf, null);
            if (InsideNodes(leaf.transform, nodes) || BelowAnother(leaf, cutHosts)) MoveInput(leaf, host);
            SetEnabled(leaf, true);
        }
        // Only the leaves need their own mesh back; a Boolean Result or a compound among them is destroyed below.
        foreach (var leaf in leaves)
            if (cutHosts.Contains(leaf))
            {
                leaf.RebuildMesh();
                ApplyResultMaterials(leaf);
            }

        // Preserve unrelated children rather than deleting them with the wrappers.
        nodes.Sort((a, b) => GreyboxLinkHierarchy.Depth(b.transform).CompareTo(GreyboxLinkHierarchy.Depth(a.transform)));
        foreach (var node in nodes)
        {
            MoveUnrelatedChildren(node.transform, host, k_ExplodeLabel);
            Undo.DestroyObjectImmediate(node.gameObject);
        }

        using var organizedScope = HashSetPool<int>.Get(out var organized);
        using var boxesScope = ListPool<Greybox>.Get(out var boxes);
        foreach (var leaf in leaves)
        {
            if (!(leaf is Greybox box) || organized.Contains(box.GetInstanceID())) continue;
            boxes.Clear();
            GreyboxLinkHierarchy.Collect(box, boxes);
            foreach (var member in boxes) organized.Add(member.GetInstanceID());
            if (boxes.Count > 1) GreyboxLinkHierarchy.Organize(box, k_ExplodeLabel);
        }
        foreach (var kept in shared) ReBakeFrom(kept);

        var selection = new Object[leaves.Count];
        for (int i = 0; i < leaves.Count; i++) selection[i] = leaves[i].gameObject;
        Selection.objects = selection;
        Undo.CollapseUndoOperations(undoGroup);
    }

    static bool InsideNodes(Transform transform, List<GreyPrimitive> nodes)
    {
        foreach (var node in nodes)
            if (transform.IsChildOf(node.transform)) return true;
        return false;
    }

    /// <summary>True when a primitive sits below one of the others in the hierarchy.</summary>
    static bool BelowAnother(GreyPrimitive primitive, List<GreyPrimitive> others)
    {
        foreach (var other in others)
            if (other != primitive && primitive.transform.IsChildOf(other.transform)) return true;
        return false;
    }

    static void MoveInput(GreyPrimitive input, Transform parent)
    {
        if (input.transform.parent == parent || !CanMove(input)) return;
        var boxes = input.GetComponentsInChildren<Greybox>(true);
        var corners = new Vector3[boxes.Length][];
        for (int i = 0; i < boxes.Length; i++) corners[i] = boxes[i].GetWorldCorners();
        bool active = input.gameObject.activeInHierarchy;
        try { Undo.SetTransformParent(input.transform, parent, k_Label); }
        catch (System.Exception exception)
        {
            Debug.LogError("[GreyBoolean] Could not move the input; continuing with its existing hierarchy.", input);
            Debug.LogException(exception, input);
        }
        if (input.transform.parent != parent) return;
        if (!active && input.gameObject.activeInHierarchy)
        {
            Undo.RecordObject(input.gameObject, k_Label);
            input.gameObject.SetActive(false);
        }
        for (int i = 0; i < boxes.Length; i++)
        {
            var box = boxes[i];
            Undo.RegisterCompleteObjectUndo(box, k_Label);
            for (int corner = 0; corner < 8; corner++) box.Corners[corner] = box.transform.InverseTransformPoint(corners[i][corner]);
            box.RebuildMesh();
            EditorUtility.SetDirty(box);
            PrefabUtility.RecordPrefabInstancePropertyModifications(box);
        }
        PrefabUtility.RecordPrefabInstancePropertyModifications(input.transform);
    }

    // Detaches an input from the Boolean that stops using it (a Boolean Result, or a primitive cut in place).
    static void Release(GreyPrimitive input, GreyPrimitive releasing, Transform host)
    {
        if (input == null) return;
        using var consumersScope = ListPool<GreyPrimitive>.Get(out var consumers);
        CollectConsumers(input, consumers);
        if (input.GeometryOwner == releasing)
        {
            SetOwner(input, consumers.Count > 0 ? consumers[0] : null);
            if (consumers.Count == 0) MoveInput(input, host);
        }
        if (input is GreyboxCompound || input is GreyBooleanResult || input.HasBooleanCuts) RebuildTree(input);
        using var scope = HashSetPool<int>.Get(out var visited);
        RefreshVisibility(input, false, visited);
    }

    public static void ReBakeFrom(GreyPrimitive moved)
    {
        if (moved == null) return;
        using var scope = ListPool<GreyPrimitive>.Get(out var changed);
        CollectConsumers(moved, changed);
        RebuildChangedCoalesced(changed);
    }

    // ─── Coalesced rebuilds during an edit ──────────────────────
    // An edit drag raises far more events than a Boolean can be re-cut for: every mouse move, and every
    // repeat of a held key. Rebuilding on each one lets the events pile up, so the drag falls further and
    // further behind and the release waits for the whole backlog.

    static readonly List<GreyPrimitive> s_pendingNodes = new List<GreyPrimitive>(8);
    static bool s_pendingScheduled, s_endingHooked;
    static double s_nextRebuildTime;

    /// <summary>
    /// Rebuilds the given nodes (and what is built from them) like <see cref="RebuildChanged"/>. During an
    /// edit (persistence deferred) the request is only recorded: all requests are rebuilt together on an
    /// editor update, never more often than the last rebuild took, so input is handled in between. Whatever
    /// is still waiting when the edit ends is rebuilt once, in full, by the closing pass of the scope.
    /// </summary>
    internal static void RebuildChangedCoalesced(List<GreyPrimitive> changed)
    {
        if (!GreyPrimitive.IsPersistenceDeferred)
        {
            RebuildChanged(changed);
            return;
        }
        foreach (var node in changed)
            if (node != null && !s_pendingNodes.Contains(node)) s_pendingNodes.Add(node);
        if (s_pendingNodes.Count == 0) return;
        if (!s_endingHooked)
        {
            GreyPrimitive.DeferredPersistEnding += QueuePendingForClosingPass;
            s_endingHooked = true;
        }
        if (s_pendingScheduled) return;
        EditorApplication.update += RebuildPending;
        s_pendingScheduled = true;
    }

    static void RebuildPending()
    {
        if (EditorApplication.timeSinceStartup < s_nextRebuildTime) return;
        EditorApplication.update -= RebuildPending;
        s_pendingScheduled = false;
        if (s_pendingNodes.Count == 0) return;
        using var scope = ListPool<GreyPrimitive>.Get(out var changed);
        changed.AddRange(s_pendingNodes);
        s_pendingNodes.Clear();
        double started = EditorApplication.timeSinceStartup;
        s_bakingScheduledCuts = true;
        try
        {
            RebuildChanged(changed);
        }
        finally
        {
            s_bakingScheduledCuts = false;
        }
        double spent = EditorApplication.timeSinceStartup - started;
        // The editor gets at least as long for input as the rebuild took.
        s_nextRebuildTime = EditorApplication.timeSinceStartup + System.Math.Min(spent, 0.5d);
        SceneView.RepaintAll();
    }

    // The scope that is closing rebuilds every primitive touched during it once, inputs first; the nodes
    // still waiting, and everything built from them, join that pass instead of being rebuilt twice.
    static void QueuePendingForClosingPass()
    {
        if (s_pendingNodes.Count == 0) return;
        using var visitedScope = HashSetPool<int>.Get(out var visited);
        using var pendingScope = ListPool<GreyPrimitive>.Get(out var pending);
        pending.AddRange(s_pendingNodes);
        s_pendingNodes.Clear();
        for (int i = 0; i < pending.Count; i++)
        {
            var current = pending[i];
            if (current == null || !visited.Add(current.GetInstanceID())) continue;
            GreyPrimitive.QueueDeferredRebuild(current);
            CollectConsumers(current, pending);
        }
    }

    static bool s_ownsControlScope;

    /// <summary>
    /// Call before rebuilding a primitive from an Inspector or panel control. While that control is held (a
    /// slider or a label being dragged), rebuilds are deferred as in a Scene View drag, so Booleans are cut
    /// as drafts; the scope closes, and everything is rebuilt in full, on the first editor update after the
    /// control is released. Nothing happens for a change that is not a drag.
    /// </summary>
    internal static void DeferWhileControlHeld()
    {
        if (s_ownsControlScope || GUIUtility.hotControl == 0 || GreyPrimitive.IsPersistenceDeferred) return;
        GreyPrimitive.BeginDeferredPersist();
        s_ownsControlScope = true;
        EditorApplication.update += EndControlScopeWhenReleased;
    }

    static void EndControlScopeWhenReleased()
    {
        if (GUIUtility.hotControl != 0) return;
        EditorApplication.update -= EndControlScopeWhenReleased;
        s_ownsControlScope = false;
        GreyPrimitive.EndDeferredPersist();
    }

    static bool s_followingSplines;

    /// <summary>
    /// While on, every rebuild of a spline primitive (a road, a ledge or a pipe) re-bakes the Booleans it
    /// feeds. These rebuild from many places (spline, ledge and gap edits, a ledge following its source
    /// road), unlike boxes, whose edit paths call <see cref="ReBakeFrom"/> themselves. Switched by the
    /// Edit Mode Scene View hook (GPEdit).
    /// </summary>
    internal static void FollowSplineRebuilds(bool follow)
    {
        if (follow == s_followingSplines) return;
        s_followingSplines = follow;
        if (follow) GreyPrimitive.Rebuilt += OnPrimitiveRebuilt;
        else GreyPrimitive.Rebuilt -= OnPrimitiveRebuilt;
    }

    static bool IsSplinePrimitive(GreyPrimitive primitive) => primitive is Greyroad || primitive is Greypipe;

    /// <summary>True when rebuilding this primitive re-bakes the Booleans it feeds without a <see cref="ReBakeFrom"/> call.</summary>
    internal static bool RebakesOnRebuild(GreyPrimitive primitive) => s_followingSplines && IsSplinePrimitive(primitive);

    static void OnPrimitiveRebuilt(GreyPrimitive primitive)
    {
        // The drag-end pass rebuilds every primitive touched during the drag once, results included, inputs first.
        if (!IsSplinePrimitive(primitive) || GreyPrimitive.IsFlushingDeferredPersist) return;
        ReBakeFrom(primitive);
    }

    internal static void CollectConsumers(GreyPrimitive input, List<GreyPrimitive> consumers)
    {
        var owner = GreyGeometry.Owner(input);
        if (owner != null && !s_nodes.ContainsKey(owner.GetInstanceID())) consumers.Add(owner);
        foreach (var candidate in s_nodes.Values)
            if (candidate != null && GreyGeometry.Owns(candidate, input)) consumers.Add(candidate);
    }

    // Rebuild each affected node once, after its inputs, even when multiple inputs moved together.
    internal static void RebuildChanged(List<GreyPrimitive> changed)
    {
        s_orderedPasses++;
        try
        {
            RebuildChangedNodes(changed);
        }
        finally
        {
            s_orderedPasses--;
        }
    }

    static void RebuildChangedNodes(List<GreyPrimitive> changed)
    {
        using var dirtyScope = HashSetPool<int>.Get(out var dirty);
        using var rootsScope = ListPool<GreyPrimitive>.Get(out var roots);
        using var pendingScope = ListPool<GreyPrimitive>.Get(out var pending);
        pending.AddRange(changed);
        for (int i = 0; i < pending.Count; i++)
        {
            var current = pending[i];
            if (current == null || !dirty.Add(current.GetInstanceID())) continue;
            int count = pending.Count;
            CollectConsumers(current, pending);
            if (pending.Count == count) roots.Add(current);
        }
        using var visitedScope = HashSetPool<int>.Get(out var visited);
        using var activeScope = HashSetPool<int>.Get(out var active);
        foreach (var root in roots)
        {
            if (!RebuildNode(root, visited, active, dirty)) continue;
            using var visibilityScope = HashSetPool<int>.Get(out var visible);
            RefreshVisibility(root, false, visible);
        }
    }

    internal static void RebuildTree(GreyPrimitive root)
    {
        using var visitedScope = HashSetPool<int>.Get(out var visited);
        using var activeScope = HashSetPool<int>.Get(out var active);
        s_orderedPasses++;
        try
        {
            if (!RebuildNode(root, visited, active)) return;
        }
        finally
        {
            s_orderedPasses--;
        }
        visited.Clear();
        RefreshVisibility(root, false, visited);
    }

    static bool RebuildNode(GreyPrimitive node, HashSet<int> visited, HashSet<int> active, HashSet<int> dirty = null)
    {
        if (node == null) return true; // Deleted inputs contribute an empty solid.
        int id = node.GetInstanceID();
        if (visited.Contains(id)) return true;
        if (!active.Add(id)) { Debug.LogError("[GreyBoolean] Geometry inputs contain a cycle.", node); return false; }
        // The Operators of a primitive cut in place are its inputs, whatever its type.
        bool cutInPlace = node.HasBooleanCuts;
        if (cutInPlace)
        {
            using var operatorsScope = ListPool<GreyPrimitive>.Get(out var operators);
            node.GetBooleanOperators(operators);
            foreach (var op in operators) if (!RebuildNode(op, visited, active, dirty)) return false;
        }
        if (node is GreyBooleanResult result)
        {
            if (!RebuildNode(result.Subject, visited, active, dirty) || !RebuildNode(result.Operator, visited, active, dirty)) return false;
            if (dirty == null || dirty.Contains(id))
            {
                result.RebuildMesh();
                ApplyResultMaterials(result);
                s_followPending.Remove(result);
            }
        }
        else if (node is GreyboxCompound compound)
        {
            foreach (var part in compound.Parts) if (!RebuildNode(part, visited, active, dirty)) return false;
            if (dirty == null || dirty.Contains(id))
            {
                compound.RebuildMesh();
                if (cutInPlace) ApplyResultMaterials(compound);
                s_followPending.Remove(compound);
            }
        }
        else if (cutInPlace ? dirty == null || dirty.Contains(id) : dirty != null && dirty.Contains(id))
        {
            node.RebuildMesh();
            if (cutInPlace) ApplyResultMaterials(node);
            s_followPending.Remove(node);
        }
        active.Remove(id);
        visited.Add(id);
        Register(node);
        if (s_nodes.ContainsKey(id)) s_structure[id] = StructureSignature(node);
        return true;
    }

    static void RefreshVisibility(GreyPrimitive node, bool consumed, HashSet<int> visited)
    {
        if (node == null || !visited.Add(node.GetInstanceID())) return;
        consumed |= IsConsumed(node);
        // A compound shows nothing itself, its parts do; cut in place it shows the cut mesh instead of them.
        bool cutInPlace = node.HasBooleanCuts;
        SetEnabled(node, !consumed && (cutInPlace || !(node is GreyboxCompound)));
        if (cutInPlace)
        {
            using var operatorsScope = ListPool<GreyPrimitive>.Get(out var operators);
            node.GetBooleanOperators(operators);
            foreach (var op in operators) RefreshVisibility(op, true, visited);
        }
        if (node is GreyBooleanResult result)
        {
            RefreshVisibility(result.Subject, true, visited);
            RefreshVisibility(result.Operator, true, visited);
        }
        else if (node is GreyboxCompound compound)
            foreach (var part in compound.Parts) RefreshVisibility(part, consumed || cutInPlace, visited);
    }

    // True when something built from the input is shown in its place: a Boolean Result, a primitive that
    // uses it as an Operator, or a compound that is cut in place, anywhere up the chain of its consumers.
    static bool IsConsumed(GreyPrimitive input)
    {
        using var pendingScope = ListPool<GreyPrimitive>.Get(out var pending);
        using var scope = ListPool<GreyPrimitive>.Get(out var consumers);
        using var visitedScope = HashSetPool<int>.Get(out var visited);
        pending.Add(input);
        for (int i = 0; i < pending.Count; i++)
        {
            var node = pending[i];
            consumers.Clear();
            CollectConsumers(node, consumers);
            foreach (var consumer in consumers)
            {
                if (!visited.Add(consumer.GetInstanceID())) continue;
                if (consumer is GreyBooleanResult || consumer.HasBooleanOperator(node)
                    || (consumer is GreyboxCompound && consumer.HasBooleanCuts)) return true;
                pending.Add(consumer);
            }
        }
        return false;
    }

    static void MoveUnrelatedChildren(Transform wrapper, Transform host, string label)
    {
        for (int i = 0; i < wrapper.childCount;)
        {
            var child = wrapper.GetChild(i);
            if (GreyPrimitive.IsGeneratedLodChild(child)) i++;
            else Undo.SetTransformParent(child, host, label);
        }
    }

    static void SetEnabled(GreyPrimitive node, bool enabled)
    {
        var renderer = node.GetComponent<MeshRenderer>();
        var group = renderer != null ? GreyMeshGroupUpdates.Owner(renderer) : null;
        bool draw = enabled && (group == null || group.DrawSeparately);
        if (renderer != null && renderer.enabled != draw)
        {
            Undo.RecordObject(renderer, k_Label);
            renderer.enabled = draw;
            GreyPrimitiveLodBaker.Schedule(node);
            EditorUtility.SetDirty(renderer);
            PrefabUtility.RecordPrefabInstancePropertyModifications(renderer);
        }
        var collider = node.GetComponent<MeshCollider>();
        if (collider != null && collider.enabled != enabled)
        {
            Undo.RecordObject(collider, k_Label);
            collider.enabled = enabled;
            EditorUtility.SetDirty(collider);
            PrefabUtility.RecordPrefabInstancePropertyModifications(collider);
        }
    }

    internal static void Register(GreyPrimitive node)
    {
        if (node == null || EditorUtility.IsPersistent(node) || !node.gameObject.scene.IsValid()) return;
        if (!(node is GreyboxCompound || node is GreyBooleanResult || node.HasBooleanCuts)) return;
        int id = node.GetInstanceID();
        s_nodes[id] = node;
        if (!s_structure.ContainsKey(id)) s_structure[id] = StructureSignature(node);
    }

    static long StructureSignature(GreyPrimitive node)
    {
        long h = 17;
        foreach (var cut in node.BooleanCuts) h = h * 31 + (cut.Operator != null ? cut.Operator.GetInstanceID() : 0);
        if (node is GreyBooleanResult result)
        {
            h = h * 31 + (result.Subject != null ? result.Subject.GetInstanceID() : 0);
            h = h * 31 + (result.Operator != null ? result.Operator.GetInstanceID() : 0);
        }
        else if (node is GreyboxCompound compound)
            foreach (var part in compound.Parts) h = h * 31 + (part != null ? part.GetInstanceID() : 0);
        return h;
    }

    // Called by the existing scene/object-change hook, including deletion and Undo without a selection.
    internal static void RefreshStructure()
    {
        using var nodesScope = ListPool<GreyPrimitive>.Get(out var nodes);
        using var removedScope = ListPool<int>.Get(out var removed);
        foreach (var pair in s_nodes)
        {
            if (pair.Value == null) { removed.Add(pair.Key); continue; }
            if (s_structure[pair.Key] != StructureSignature(pair.Value)) nodes.Add(pair.Value);
        }
        foreach (int id in removed) { s_nodes.Remove(id); s_structure.Remove(id); }
        RebuildChanged(nodes);
    }

    static void CopySettings(GreyPrimitive subject, GreyBooleanResult result, bool created)
    {
        var sr = subject.GetComponent<MeshRenderer>();
        var rr = result.GetComponent<MeshRenderer>();
        if (sr != null && rr != null)
        {
            // Slot 0 (Subject faces): seeded from the subject only when the result is first created;
            // afterwards the result owns it so an artist's override survives re-bakes.
            Material slot0 = created ? sr.sharedMaterial : rr.sharedMaterial;
            ApplyResultMaterials(result, slot0);
            Undo.RecordObject(rr, "Sync Boolean Result settings");
            rr.shadowCastingMode = sr.shadowCastingMode;
        }

        var go = result.gameObject;
        go.isStatic = subject.gameObject.isStatic;
        go.layer    = subject.gameObject.layer;
    }

    // Rebuild the material array of a Boolean (a Boolean Result or a primitive cut in place) to match its
    // submesh split: slot 0 (its own Subject material)
    // followed by one slot per cut level that has a material, innermost first. Levels without a material
    // share slot 0, so an artist's assigned cut materials all survive further booleans.
    static void ApplyResultMaterials(GreyPrimitive result, Material slot0)
    {
        var rr = result.GetComponent<MeshRenderer>();
        if (rr == null) return;
        using var scope = ListPool<Material>.Get(out var mats);
        mats.Add(slot0);
        foreach (var m in result.CollectCutMaterials())
            if (m != null) mats.Add(m);
        var current = rr.sharedMaterials;
        bool changed = current.Length != mats.Count;
        for (int i = 0; !changed && i < current.Length; i++) changed = current[i] != mats[i];
        if (!changed) return;
        Undo.RecordObject(rr, "Sync Boolean Result materials");
        rr.sharedMaterials = mats.ToArray();
    }

    static void ApplyResultMaterials(GreyPrimitive result)
    {
        var rr = result.GetComponent<MeshRenderer>();
        if (rr != null) ApplyResultMaterials(result, rr.sharedMaterial);
    }

}
#endif

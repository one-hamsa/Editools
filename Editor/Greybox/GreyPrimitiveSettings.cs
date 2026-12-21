#if UNITY_EDITOR
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;

/// <summary>
/// Shared creation defaults for the Grey Primitive family and the Grey Primitives gate. Values live
/// in <see cref="EditoolsSettings"/> and are edited in its inspector.
/// </summary>
static class GreyPrimitiveSettings
{
    /// <summary>Gate for creation shortcuts, menu items and Edit Mode.</summary>
    internal static bool Enabled => EditoolsSettings.Current.greyPrimitivesEnabled;

    /// <summary>Gate check for the Scene View creation shortcuts.</summary>
    internal static bool CanCreate => EditoolsOverlay.IsActive && Enabled;

    internal static bool AutoUpdatePivot => EditoolsSettings.Current.greyAutoUpdatePivot;
    internal static Material DefaultMaterial => EditoolsSettings.Current.greyDefaultMaterial;
    internal static bool DefaultStatic => EditoolsSettings.Current.greyDefaultStatic;
    internal static int DefaultLayer => EditoolsSettings.Current.greyDefaultLayer;
    internal static bool DefaultMeshCollider => EditoolsSettings.Current.greyDefaultMeshCollider;

    /// <summary>Cast Shadows default for new primitives of type <typeparamref name="T"/>.</summary>
    internal static bool DefaultShadowCasting<T>() where T : GreyPrimitive
    {
        var settings = EditoolsSettings.Current;
        if (typeof(T) == typeof(Greypipe)) return settings.greypipeCastShadows;
        if (typeof(T) == typeof(Greyroad)) return settings.greyroadCastShadows;
        if (typeof(T) == typeof(Greyquad)) return settings.greyquadCastShadows;
        return settings.greyboxCastShadows;
    }

    internal static Material GetOrCreateDefaultMaterial()
    {
        var mat = DefaultMaterial;
        if (mat != null) return mat;
        return AssetDatabase.GetBuiltinExtraResource<Material>("Default-Material.mat");
    }

    // meshCollider / castShadows override the shared prefs when set; null falls back to the
    // DefaultMeshCollider / per-type DefaultShadowCasting settings (Greyquad hardcodes no collider).
    internal static GameObject PlacePrimitive<T>(string name, Vector3 worldPos, Quaternion worldRot, Transform parent,
        bool? meshCollider = null, bool? castShadows = null, bool select = true)
        where T : GreyPrimitive
    {
        int undoGroup = Undo.GetCurrentGroup();
        parent = ResolveParent(parent);
        var go = new GameObject(name);
        SceneManager.MoveGameObjectToScene(go, parent.gameObject.scene);
        go.transform.SetParent(parent, false);
        Undo.RegisterCreatedObjectUndo(go, $"Create {name}");

        // The collider goes first: adding the primitive rebuilds its mesh, which assigns the collider
        // mesh and its Convex flag to a MeshCollider that is already there.
        if (meshCollider ?? DefaultMeshCollider) go.AddComponent<MeshCollider>();
        go.AddComponent<T>();

        var mr = go.GetComponent<MeshRenderer>();
        if (mr != null)
        {
            mr.sharedMaterial     = GetOrCreateDefaultMaterial();
            mr.shadowCastingMode  = (castShadows ?? DefaultShadowCasting<T>()) ? ShadowCastingMode.On : ShadowCastingMode.Off;
        }

        go.transform.position = worldPos;
        go.transform.rotation = worldRot;

        go.isStatic = DefaultStatic;
        go.layer    = DefaultLayer;

        if (select) Selection.activeObject = go;
        Undo.CollapseUndoOperations(undoGroup);
        return go;
    }

    /// <summary>
    /// The parent for a primitive the user creates under <paramref name="parent"/>: that object, unless it
    /// is, or lies inside, a linked group or a Boolean. Then it is the parent of the outermost such group,
    /// so the new primitive lands beside the group and never inside it.
    /// </summary>
    internal static Transform OutsideGroups(Transform parent)
    {
        Transform outermost = null;
        for (var ancestor = parent; ancestor != null; ancestor = ancestor.parent)
            if (IsGroup(ancestor)) outermost = ancestor;
        return outermost != null ? outermost.parent : parent;
    }

    // A Boolean (a Boolean Result, or a primitive cut by Operators), a linked group of boxes (its compound
    // or its plain folder), or the folder of a road and its ledges.
    static bool IsGroup(Transform candidate)
    {
        if (candidate.TryGetComponent<GreyMeshGroup>(out _)) return true;
        if (candidate.TryGetComponent<GreyPrimitive>(out var primitive))
            return primitive is GreyBooleanResult || primitive is GreyboxCompound || primitive.HasBooleanCuts;
        return GreyboxLinkHierarchy.IsLinkFolder(candidate) || GPEdit.IsLedgeGroupFolder(candidate)
            || HoldsLedgeAndSource(candidate);
    }

    // A plain folder that holds a ledge and its source road, each directly or inside a Boolean Result.
    // Unlike GPEdit.IsLedgeGroupFolder, other children (such as a linked group of boxes) are allowed.
    static bool HoldsLedgeAndSource(Transform folder)
    {
        if (!GreyboxLinkHierarchy.PlainFolder(folder)) return false;
        foreach (Transform child in folder)
        {
            if (IsLedgeWithSourceIn(child, folder)) return true;
            if (!child.TryGetComponent<GreyBooleanResult>(out _)) continue;
            foreach (Transform input in child)
                if (IsLedgeWithSourceIn(input, folder)) return true;
        }
        return false;
    }

    static bool IsLedgeWithSourceIn(Transform member, Transform folder)
        => member.TryGetComponent<Greyroad>(out var road) && road.IsLedge && IsFolderMember(road.LedgeSource.transform, folder);

    // Directly in the folder, or inside a Boolean Result that is.
    static bool IsFolderMember(Transform member, Transform folder)
    {
        var parent = member.parent;
        if (parent == folder) return true;
        // Legitimate filter: a scene-root source is in no folder.
        return parent != null && parent.parent == folder && parent.TryGetComponent<GreyBooleanResult>(out _);
    }

    internal static Transform ResolveParent(Transform parent, Scene scene = default, Transform excludedRoot = null)
    {
        if (parent != null && (parent.GetComponentInParent<GreyPrimitiveManager>(true) != null ||
            parent.GetComponentInParent<GreyMeshGroup>(true) != null))
            return parent;

        var stage = parent != null ? PrefabStageUtility.GetPrefabStage(parent.gameObject)
            : PrefabStageUtility.GetCurrentPrefabStage();
        if (parent != null) scene = parent.gameObject.scene;
        else if (!scene.IsValid())
            scene = stage != null ? stage.scene
                : Selection.activeGameObject != null ? Selection.activeGameObject.scene : SceneManager.GetActiveScene();
        if (!scene.IsValid()) scene = SceneManager.GetActiveScene();
        if (stage != null && stage.scene != scene) stage = null;

        Transform closest = null;
        int closestDistance = int.MaxValue;
        var roots = stage != null ? new[] { stage.prefabContentsRoot } : scene.GetRootGameObjects();
        foreach (var root in roots)
            foreach (var manager in root.GetComponentsInChildren<GreyPrimitiveManager>(true))
            {
                if (excludedRoot != null && manager.transform.IsChildOf(excludedRoot)) continue;
                if (manager.Primary) return manager.transform;
                int distance = HierarchyDistance(parent, manager.transform);
                if (distance >= closestDistance) continue;
                closest = manager.transform;
                closestDistance = distance;
            }
        if (closest != null) return closest;

        var geometry = new GameObject("Geometry");
        SceneManager.MoveGameObjectToScene(geometry, scene);
        if (stage != null) geometry.transform.SetParent(stage.prefabContentsRoot.transform, false);
        geometry.transform.position = Vector3.zero;
        geometry.transform.rotation = Quaternion.identity;
        Undo.RegisterCreatedObjectUndo(geometry, "Create Geometry");
        Undo.AddComponent<GreyPrimitiveManager>(geometry);
        return geometry.transform;
    }

    static int HierarchyDistance(Transform from, Transform to)
    {
        int up = 0;
        for (var ancestor = from; ancestor != null; ancestor = ancestor.parent, up++)
        {
            int down = 0;
            for (var candidate = to; candidate != null; candidate = candidate.parent, down++)
                if (candidate == ancestor) return up + down;
        }
        for (var candidate = to; candidate != null; candidate = candidate.parent) up++;
        return up;
    }

}
#endif

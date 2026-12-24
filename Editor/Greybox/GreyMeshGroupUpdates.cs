using System.Collections.Generic;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Pool;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

/// <summary>Refreshes affected groups after their sources finish computing, including a drag or Undo.</summary>
[InitializeOnLoad]
static class GreyMeshGroupUpdates
{
    static readonly Dictionary<MeshRenderer, GreyMeshGroup> s_owners = new();
    static readonly Dictionary<Transform, HashSet<GreyMeshGroup>> s_dependents = new();
    static readonly Dictionary<GreyMeshGroup, int> s_signatures = new();
    static readonly HashSet<GreyMeshGroup> s_pending = new();
    static bool s_indexDirty = true;
    static bool s_scheduled;
    static bool s_undo;

    static GreyMeshGroupUpdates()
    {
        GreyPrimitive.Rebuilt += OnRebuilt;
        GreyMeshGroup.ChildrenChanged += Invalidate;
        ObjectChangeEvents.changesPublished += OnChanges;
        EditorApplication.hierarchyChanged += Invalidate;
        Undo.undoRedoPerformed += OnUndo;
        PrefabUtility.prefabInstanceUpdated += OnPrefabUpdated;
        EditorSceneManager.sceneOpened += OnSceneOpened;
        EditorApplication.playModeStateChanged += OnPlayMode;
        Schedule();
    }

    static void OnUndo()
    {
        s_undo = true;
        Invalidate();
    }

    static void OnSceneOpened(Scene scene, OpenSceneMode mode) => Invalidate();

    static void OnPlayMode(PlayModeStateChange mode)
    {
        if (mode == PlayModeStateChange.ExitingEditMode) Flush();
        if (mode == PlayModeStateChange.EnteredEditMode) Invalidate();
    }

    internal static void Relink(PrefabStage stage)
    {
        var groups = stage.prefabContentsRoot.GetComponentsInChildren<GreyMeshGroup>(true);
        if (groups.Length == 0) return;
        var asset = AssetDatabase.LoadAssetAtPath<GameObject>(stage.assetPath);
        var originals = asset.GetComponentsInChildren<GreyMeshGroup>(true);
        if (groups.Length != originals.Length)
        {
            Debug.LogError("Grey Mesh Group count differs between the prefab and its stage.", stage.prefabContentsRoot);
            return;
        }
        for (int i = 0; i < groups.Length; i++)
        {
            var mesh = originals[i].GetComponent<MeshFilter>().sharedMesh;
            var filter = groups[i].GetComponent<MeshFilter>();
            if (mesh != null && groups[i].OwnedMesh == null && filter.sharedMesh != mesh)
                filter.sharedMesh = mesh;
        }
        Invalidate();
    }

    internal static void AfterPrefabSave(GameObject root)
    {
        using var scope = ListPool<GreyMeshGroup>.Get(out var groups);
        root.GetComponentsInChildren(true, groups);
        foreach (var group in groups)
        {
            var mesh = group.OwnedMesh;
            if (mesh != null && AssetDatabase.Contains(mesh)) AssetDatabase.SaveAssetIfDirty(mesh);
        }
    }

    static void Schedule()
    {
        if (s_scheduled) return;
        s_scheduled = true;
        EditorApplication.update += Flush;
    }

    public static void Invalidate()
    {
        s_indexDirty = true;
        Schedule();
    }

    public static GreyMeshGroup Owner(MeshRenderer source)
    {
        if (s_indexDirty) Index();
        return s_owners.TryGetValue(source, out var group) ? group : null;
    }

    static void Watch(Transform t, GreyMeshGroup group)
    {
        for (; t != null; t = t.parent)
        {
            if (!s_dependents.TryGetValue(t, out var groups))
                s_dependents.Add(t, groups = HashSetPool<GreyMeshGroup>.Get());
            if (!groups.Add(group)) break;
        }
    }

    static void Index()
    {
        s_indexDirty = false;
        s_owners.Clear();
        foreach (var groups in s_dependents.Values) HashSetPool<GreyMeshGroup>.Release(groups);
        s_dependents.Clear();
        using var scope = ListPool<GreyMeshGroup>.Get(out var removed);
        foreach (var pair in s_signatures)
            if (pair.Key == null) removed.Add(pair.Key);
        foreach (var dead in removed) s_signatures.Remove(dead);

        using var allScope = ListPool<GreyMeshGroup>.Get(out var all);
        var stage = PrefabStageUtility.GetCurrentPrefabStage();
        if (stage != null && stage.prefabContentsRoot != null)
            stage.prefabContentsRoot.GetComponentsInChildren(true, all);
        all.AddRange(Object.FindObjectsByType<GreyMeshGroup>(FindObjectsInactive.Include, FindObjectsSortMode.None));
        if (!EditorApplication.isPlayingOrWillChangePlaymode && !BuildPipeline.isBuildingPlayer)
        {
            foreach (var group in all)
                if (group.gameObject.scene.isLoaded) GreyMeshGroupEditor.DetachDeparted(group);
            foreach (var group in all)
                if (group.gameObject.scene.isLoaded) GreyMeshGroupEditor.IncludeChildren(group);
        }
        foreach (var group in all) Register(group);
    }

    static void Register(GreyMeshGroup group)
    {
        if (!group.gameObject.scene.isLoaded) return;
        Watch(group.transform, group);
        foreach (var part in group.Sources)
        {
            var r = part.renderer;
            if (r == null) continue;
            s_owners[r] = group;
            Watch(r.transform, group);
        }
        Check(group);
    }

    static void OnRebuilt(GreyPrimitive primitive)
    {
        if (EditorApplication.isPlayingOrWillChangePlaymode || BuildPipeline.isBuildingPlayer) return;
        if (!primitive.TryGetComponent<MeshRenderer>(out var source)) return;
        if (!s_owners.TryGetValue(source, out var group) || group == null)
        {
            if (source.GetComponentInParent<GreyMeshGroup>(true) != null) Invalidate();
            return;
        }
        s_pending.Add(group);
        Schedule();
    }

    static void OnPrefabUpdated(GameObject instance)
    {
        if (instance == null || !s_dependents.TryGetValue(instance.transform, out var groups)) return;
        foreach (var group in groups)
            if (group != null) Check(group);
    }

    static void OnChanges(ref ObjectChangeEventStream stream)
    {
        if (EditorApplication.isPlayingOrWillChangePlaymode || BuildPipeline.isBuildingPlayer) return;
        for (int i = 0; i < stream.length; i++)
        {
            var kind = stream.GetEventType(i);
            if (kind == ObjectChangeKind.ChangeGameObjectParent || kind == ObjectChangeKind.ChangeGameObjectStructure)
            {
                Invalidate();
                continue;
            }
            if (kind != ObjectChangeKind.ChangeGameObjectOrComponentProperties) continue;
            stream.GetChangeGameObjectOrComponentPropertiesEvent(i, out var change);
            var changed = EditorUtility.EntityIdToObject(change.instanceId);
            if (changed is GreyMeshGroup) { Invalidate(); continue; }
            Transform t = changed switch
            {
                Transform tr => tr,
                MeshFilter filter => filter.transform,
                MeshRenderer renderer => renderer.transform,
                IGreyMeshMaterialOverrides overrides => ((Component)overrides).transform,
                GameObject go => go.transform,
                _ => null
            };
            if (t == null || !s_dependents.TryGetValue(t, out var groups)) continue;
            foreach (var group in groups)
                if (group != null) Check(group);
        }
    }

    // Rebuilt also invalidates geometry changes with the same vertex count and mesh identity.
    static int Signature(GreyMeshGroup group)
    {
        var hash = new System.HashCode();
        using var scope = ListPool<Material>.Get(out var materials);
        foreach (var part in group.Sources)
        {
            var r = part.renderer;
            if (r == null) continue;
            hash.Add(r.GetInstanceID());
            hash.Add(part.slot);
            hash.Add(GreyMeshGroupBaker.RelativeTo(group.transform, r.transform));
            hash.Add(r.gameObject.activeInHierarchy);
            if (r.TryGetComponent<MeshFilter>(out var f))
            {
                var mesh = f.sharedMesh;
                hash.Add(mesh);
                if (mesh != null) hash.Add(EditorUtility.GetDirtyCount(mesh));
            }
            r.GetSharedMaterials(materials);
            foreach (var material in materials) hash.Add(material);
            if (r.TryGetComponent<IGreyMeshMaterialOverrides>(out var overrides))
            {
                var component = (Behaviour)overrides;
                hash.Add(component.GetInstanceID());
                hash.Add(component.enabled);
                hash.Add(EditorUtility.GetDirtyCount(component));
            }
        }
        return hash.ToHashCode();
    }

    static void Check(GreyMeshGroup group)
    {
        if (!group.gameObject.activeInHierarchy || s_pending.Contains(group)) return;
        int signature = Signature(group);
        if ((s_signatures.TryGetValue(group, out int previous) && signature != previous)
            || group.GetComponent<MeshFilter>().sharedMesh == null
            || (group.GeneratedSlots.Count > 0 && !group.TryGetComponent<IGreyMeshMaterialOverrides>(out _)))
        {
            s_pending.Add(group);
            Schedule();
        }
        s_signatures[group] = signature;
    }

    internal static void BeforeSave(GameObject root)
    {
        if (EditorApplication.isPlaying || BuildPipeline.isBuildingPlayer) return;
        using var scope = ListPool<GreyMeshGroup>.Get(out var groups);
        root.GetComponentsInChildren(true, groups);
        if (groups.Count == 0) return;
        foreach (var group in groups)
        {
            GreyMeshGroupEditor.DetachDeparted(group);
            GreyMeshGroupEditor.IncludeChildren(group);
            Check(group);
        }
        Flush();
    }

    static void Flush()
    {
        EditorApplication.update -= Flush;
        s_scheduled = false;
        if (EditorApplication.isPlaying || BuildPipeline.isBuildingPlayer) return;
        if (s_indexDirty) Index();
        if (s_undo)
        {
            s_undo = false;
            // Undo can restore the faces of a split box before its computed mesh catches up.
            using var scopeUndo = ListPool<Greybox>.Get(out var stale);
            foreach (var source in s_owners.Keys)
                if (source != null && source.TryGetComponent<Greybox>(out var box) && box.MeshIsStale)
                    stale.Add(box);
            foreach (var box in stale)
                if (box != null && box.MeshIsStale) GreyPrimitiveEditor.RebuildPrimitiveAndDependents(box);
        }
        if (s_pending.Count == 0) return;
        using var scope = ListPool<GreyMeshGroup>.Get(out var batch);
        batch.AddRange(s_pending);
        s_pending.Clear();
        foreach (var group in batch)
        {
            if (group == null || !group.gameObject.activeInHierarchy) continue;
            GreyMeshGroupBaker.Rebuild(group);
            s_signatures[group] = Signature(group);
        }
        SceneView.RepaintAll();
    }
}

using System.Collections.Generic;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

public sealed partial class GreyPrimitiveLodBaker
{
    const string k_ChildPrefix = GreyPrimitive.LodChildPrefix;

    static bool HasOutput(GreyPrimitive primitive)
    {
        var parent = primitive.transform;
        for (int i = 0; i < parent.childCount; i++)
            if (GreyPrimitive.IsGeneratedLodChild(parent.GetChild(i))) return true;
        return false;
    }

    static MeshFilter FindLevel(GreyPrimitive primitive, int index)
    {
        string name = k_ChildPrefix + index;
        foreach (Transform child in primitive.transform)
            if (child.name == name && GreyPrimitive.IsGeneratedLodChild(child)) return child.GetComponent<MeshFilter>();
        return null;
    }

    static void Record(Object obj)
    {
        EditorUtility.SetDirty(obj);
        if (!EditorUtility.IsPersistent(obj) && PrefabUtility.IsPartOfPrefabInstance(obj))
            PrefabUtility.RecordPrefabInstancePropertyModifications(obj);
    }

    internal static bool NeedsPrefabRepair(GreyPrimitive primitive)
    {
        var group = primitive.GeneratedLodGroup;
        if (group == null) return false;
        for (int i = 1; i < group.lodCount; i++)
        {
            var filter = FindLevel(primitive, i);
            if (filter == null || filter.sharedMesh == null || !EditorUtility.IsPersistent(filter.sharedMesh)
                || AssetDatabase.GetMainAssetTypeAtPath(AssetDatabase.GetAssetPath(filter.sharedMesh)) == typeof(GreySceneMeshes))
                return true;
        }
        return false;
    }

    // An apply can transfer the hierarchy to a prefab, but its scene meshes cannot follow.
    internal static void RepairPrefab(GreyPrimitive primitive)
    {
        if (primitive.GeneratedLodGroup == null || !PrefabUtility.IsPartOfPrefabAsset(primitive)) return;
        primitive.LodBakeSignature = 0;
        new GreyPrimitiveLodBaker().Refresh(primitive);
        EditorUtility.SetDirty(primitive);
        AssetDatabase.SaveAssetIfDirty(primitive);
    }

    static bool HasGeneratedRenderers(GreyPrimitive primitive, MeshRenderer source, LOD[] levels)
    {
        if (levels.Length == 0 || levels[0].renderers.Length != 1 || levels[0].renderers[0] != source) return false;
        for (int i = 1; i < levels.Length; i++)
        {
            var filter = FindLevel(primitive, i);
            if (filter == null || levels[i].renderers.Length != 1
                || !filter.TryGetComponent<MeshRenderer>(out var renderer) || renderer != levels[i].renderers[0])
                return false;
        }
        return true;
    }

    static bool CanReuse(GreyPrimitive primitive, MeshRenderer source)
    {
        var group = primitive.GeneratedLodGroup;
        // Every candidate had at least as many triangles as the preceding level.
        if (group == null) return !HasOutput(primitive);
        var levels = group.GetLODs();
        if (!HasGeneratedRenderers(primitive, source, levels)) return false;
        for (int i = 1; i < levels.Length; i++)
        {
            var renderer = (MeshRenderer)levels[i].renderers[0];
            if (renderer.GetComponent<MeshFilter>().sharedMesh == null) return false;
            SyncRenderer(source, renderer);
        }
        return true;
    }

    static void SyncRenderer(MeshRenderer source, MeshRenderer renderer)
    {
        var go = renderer.gameObject;
        if (!go.activeSelf)
        {
            go.SetActive(true);
            Record(go);
        }
        var t = go.transform;
        if (t.localPosition != Vector3.zero || t.localRotation != Quaternion.identity || t.localScale != Vector3.one)
        {
            t.SetLocalPositionAndRotation(Vector3.zero, Quaternion.identity);
            t.localScale = Vector3.one;
            Record(t);
        }

        var flags = GameObjectUtility.GetStaticEditorFlags(source.gameObject);
        if (go.layer != source.gameObject.layer || GameObjectUtility.GetStaticEditorFlags(go) != flags)
        {
            go.layer = source.gameObject.layer;
            GameObjectUtility.SetStaticEditorFlags(go, flags);
            Record(go);
        }

        int before = EditorUtility.GetDirtyCount(renderer);
        EditorUtility.CopySerializedIfDifferent(source, renderer);
        if (SceneMaterialOverride.TryGetOriginalMaterials(source, out var originals)
            && !SceneMaterialOverride.TryGetOriginalMaterials(renderer, out _))
            renderer.sharedMaterials = originals;
        if (before != EditorUtility.GetDirtyCount(renderer)) Record(renderer);
    }

    MeshRenderer WriteLevel(GreyPrimitive primitive, MeshRenderer source, int index, Mesh mesh)
    {
        var filter = FindLevel(primitive, index);
        if (filter == null)
        {
            var go = new GameObject(k_ChildPrefix + index, typeof(MeshFilter), typeof(MeshRenderer));
            SceneManager.MoveGameObjectToScene(go, primitive.gameObject.scene);
            go.transform.SetParent(primitive.transform, false);
            go.hideFlags = HideFlags.HideInHierarchy;
            filter = go.GetComponent<MeshFilter>();
            filter.hideFlags = HideFlags.HideInInspector;
        }

        mesh.name = $"Grey Auto LOD {index} Mesh";
        var old = filter.sharedMesh;
        var path = primitive.GetContainingPrefabPath();
        if (CanWriteMesh(filter, old, path))
        {
            EditorUtility.CopySerialized(mesh, old);
            EditorUtility.SetDirty(old);
            Object.DestroyImmediate(mesh);
        }
        else
        {
            if (path != null)
            {
                AssetDatabase.AddObjectToAsset(mesh, path);
                EditorUtility.SetDirty(mesh);
            }
            filter.sharedMesh = mesh;
            Record(filter);
        }
        var renderer = filter.GetComponent<MeshRenderer>();
        SyncRenderer(source, renderer);
        return renderer;
    }

    Dictionary<int, int> _meshOwners;
    Transform _container;

    // One ownership check per batch. A duplicate can still reference the original's mesh.
    bool CanWriteMesh(MeshFilter filter, Mesh mesh, string path)
    {
        if (mesh == null || !mesh.name.StartsWith(k_ChildPrefix, System.StringComparison.Ordinal)) return false;
        if (path == null ? EditorUtility.IsPersistent(mesh) : AssetDatabase.GetAssetPath(mesh) != path)
            return false;

        var container = path != null ? filter.transform.root : null;
        if (_meshOwners == null || _container != container)
        {
            _container = container;
            _meshOwners = new Dictionary<int, int>();
            var filters = container != null ? container.GetComponentsInChildren<MeshFilter>(true)
                : Object.FindObjectsByType<MeshFilter>(FindObjectsInactive.Include, FindObjectsSortMode.None);
            foreach (var other in filters) RegisterMesh(other);
        }
        return _meshOwners.TryGetValue(mesh.GetInstanceID(), out int owner) && owner == filter.GetInstanceID();
    }

    void RegisterMesh(MeshFilter filter)
    {
        var mesh = filter.sharedMesh;
        if (mesh == null) return;
        int id = mesh.GetInstanceID();
        if (!_meshOwners.TryAdd(id, filter.GetInstanceID())) _meshOwners[id] = 0;
    }

    void RemoveAfter(GreyPrimitive primitive, int count)
    {
        var parent = primitive.transform;
        for (int i = parent.childCount - 1; i >= 0; i--)
        {
            var child = parent.GetChild(i);
            if (!GreyPrimitive.IsGeneratedLodChild(child) || !int.TryParse(child.name.Substring(k_ChildPrefix.Length), out int index)
                || index <= count) continue;

            var go = child.gameObject;
            var filter = child.GetComponent<MeshFilter>();
            var mesh = filter.sharedMesh;
            var path = primitive.GetContainingPrefabPath();
            bool owned = CanWriteMesh(filter, mesh, path);
            if (EditorUtility.IsPersistent(go) || PrefabUtility.GetCorrespondingObjectFromSource(go) != null)
            {
                // The instance must keep children inherited from its prefab.
                if (!go.activeSelf) continue;
                go.SetActive(false);
                Record(go);
                if (owned)
                {
                    var original = PrefabUtility.GetCorrespondingObjectFromSource(filter);
                    filter.sharedMesh = original != null ? original.sharedMesh : null;
                    Record(filter);
                }
            }
            else Object.DestroyImmediate(go);

            if (!owned) continue;
            if (path != null) AssetDatabase.RemoveObjectFromAsset(mesh);
            else Object.DestroyImmediate(mesh);
        }
    }

    void Clear(GreyPrimitive primitive)
    {
        var group = primitive.GeneratedLodGroup;
        RemoveAfter(primitive, 0);
        if (group != null)
        {
            if (EditorUtility.IsPersistent(group) || PrefabUtility.GetCorrespondingObjectFromSource(group) != null)
            {
                if (!EditorUtility.IsPersistent(group)) group.ForceLOD(-1);
                if (group.lodCount == 1 && primitive.LodBakeSignature == 0) return;
                group.SetLODs(new[] { new LOD(0f, new Renderer[] { primitive.GetComponent<MeshRenderer>() }) });
                Record(group);
            }
            else
            {
                Object.DestroyImmediate(group);
                primitive.GeneratedLodGroup = null;
            }
        }
        primitive.LodBakeSignature = 0;
        Record(primitive);
    }

    internal static void RelinkStageMeshes(GreyPrimitive primitive, GreyPrimitive asset)
    {
        var group = asset.GeneratedLodGroup;
        if (group == null) return;
        for (int i = 1; i < group.lodCount; i++)
        {
            var local = FindLevel(primitive, i);
            var original = FindLevel(asset, i);
            if (local != null && original != null && !EditorUtility.IsPersistent(local.sharedMesh)
                && EditorUtility.IsPersistent(original.sharedMesh))
                local.sharedMesh = original.sharedMesh;
        }
    }
}

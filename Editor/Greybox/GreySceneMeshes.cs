using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;
using UnityEngine.Pool;
using UnityEngine.SceneManagement;

/// <summary>Generated meshes for the opted-in Grey Primitive hierarchies of one scene.</summary>
public sealed class GreySceneMeshes : ScriptableObject
{
    static readonly Dictionary<Scene, HashSet<Mesh>> PendingRemoval = new();

    static string AssetPath(string scenePath) => scenePath.Substring(0, scenePath.Length - ".unity".Length) + " Grey Meshes.asset";

    internal static void Store(Scene scene, GameObject[] roots, string scenePath)
    {
        PendingRemoval.Remove(scene);
        if (EditorApplication.isPlayingOrWillChangePlaymode || BuildPipeline.isBuildingPlayer
            || !scenePath.StartsWith("Assets/") || !scenePath.EndsWith(".unity")) return;

        using var managerScope = ListPool<GreyPrimitiveManager>.Get(out var managers);
        using var meshScope = HashSetPool<Mesh>.Get(out var meshes);
        bool enabled = false;
        foreach (var root in roots)
        {
            root.GetComponentsInChildren(true, managers);
            foreach (var manager in managers)
            {
                if (!manager.SaveMeshesAsSeparateAsset) continue;
                enabled = true;
                Collect(manager, meshes);
            }
        }
        if (!enabled) return;

        var path = AssetPath(scenePath);
        var asset = AssetDatabase.LoadAssetAtPath<GreySceneMeshes>(path);
        if (asset != null && !AssetDatabase.IsOpenForEdit(asset))
        {
            Debug.LogError($"[Greybox] Cannot write {path}. Keeping generated meshes in the scene.");
            return;
        }
        if (asset != null && scene.path == scenePath)
        {
            HashSet<Mesh> unused = null;
            foreach (var item in AssetDatabase.LoadAllAssetRepresentationsAtPath(path))
                if (item is Mesh mesh && !meshes.Contains(mesh))
                    (unused ??= new HashSet<Mesh>()).Add(mesh);
            if (unused != null) PendingRemoval.Add(scene, unused);
        }

        meshes.RemoveWhere(EditorUtility.IsPersistent);
        if (meshes.Count == 0) return;
        if (asset == null)
        {
            if (File.Exists(path) || !string.IsNullOrEmpty(AssetDatabase.AssetPathToGUID(path, AssetPathToGUIDOptions.OnlyExistingAssets)))
            {
                Debug.LogError($"[Greybox] Cannot store meshes at {path}. Another asset uses this path.");
                return;
            }
            asset = CreateInstance<GreySceneMeshes>();
            AssetDatabase.CreateAsset(asset, path);
        }
        if (!AssetDatabase.Contains(asset)) return;

        // Promote the mesh itself. Filters, colliders and prefab overrides can all refer to it.
        foreach (var mesh in meshes)
        {
            AssetDatabase.AddObjectToAsset(mesh, asset);
            EditorUtility.SetDirty(mesh);
        }
        EditorUtility.SetDirty(asset);
        AssetDatabase.SaveAssetIfDirty(asset);
    }

    internal static void AfterSave(Scene scene)
    {
        if (!PendingRemoval.Remove(scene, out var unused)) return;

        // A retired bake can still be used by an unrelated component or another open scene.
        for (int i = 0; i < SceneManager.sceneCount; ++i)
        {
            var loaded = SceneManager.GetSceneAt(i);
            if (!loaded.isLoaded) continue;
            foreach (var dependency in EditorUtility.CollectDependencies(loaded.GetRootGameObjects()))
                if (dependency is Mesh mesh) unused.Remove(mesh);
            if (unused.Count == 0) return;
        }

        var path = AssetPath(scene.path);
        if (GreySceneMeshReferences.UsedElsewhere(path, scene.path)) return;
        var asset = AssetDatabase.LoadAssetAtPath<GreySceneMeshes>(path);
        foreach (var mesh in unused)
            AssetDatabase.RemoveObjectFromAsset(mesh);
        EditorUtility.SetDirty(asset);
        AssetDatabase.SaveAssetIfDirty(asset);
    }

    static void Collect(GreyPrimitiveManager manager, HashSet<Mesh> meshes)
    {
        using var primitiveScope = ListPool<GreyPrimitive>.Get(out var primitives);
        manager.GetComponentsInChildren(true, primitives);
        using var instanceScope = HashSetPool<GameObject>.Get(out var instances);
        foreach (var primitive in primitives)
        {
            if (PrefabUtility.IsPartOfPrefabInstance(primitive))
                instances.Add(PrefabUtility.GetOutermostPrefabInstanceRoot(primitive));
            Include(primitive.BakedRenderMesh);
            Include(primitive.ColliderMesh);
            var parent = primitive.transform;
            for (int i = 0; i < parent.childCount; i++)
            {
                var child = parent.GetChild(i);
                if (GreyPrimitive.IsGeneratedLodChild(child))
                    Include(child.GetComponent<MeshFilter>().sharedMesh);
            }
        }

        // A prefab can retain serialized Grey overrides even when the live component uses a different mesh.
        foreach (var instance in instances)
        {
            if (instance == null || !instance.transform.IsChildOf(manager.transform)) continue;
            var overrides = PrefabUtility.GetPropertyModifications(instance);
            if (overrides == null) continue;
            foreach (var property in overrides)
                if (property.target is GreyPrimitive && property.propertyPath is "_mesh" or "_colliderMesh")
                    Include(property.objectReference as Mesh);
        }

        using var groupScope = ListPool<GreyMeshGroup>.Get(out var groups);
        manager.GetComponentsInChildren(true, groups);
        foreach (var group in groups)
            Include(group.GetComponent<MeshFilter>().sharedMesh);

        void Include(Mesh mesh)
        {
            if (mesh != null && (mesh.hideFlags & HideFlags.DontSaveInEditor) == 0)
                meshes.Add(mesh);
        }
    }
}

// A closed scene copy or a prefab can still use an earlier mesh. Check the project once,
// then only assets imported or moved since the last check for this scene.
sealed class GreySceneMeshReferences : AssetPostprocessor
{
    static string s_checkedPath;
    static readonly HashSet<string> s_changed = new();
    static readonly HashSet<string> s_users = new();

    static void OnPostprocessAllAssets(string[] imported, string[] deleted, string[] moved, string[] movedFrom)
    {
        if (s_checkedPath == null) return;
        s_changed.UnionWith(imported);
        s_changed.UnionWith(moved);
        s_users.ExceptWith(deleted);
        s_users.ExceptWith(movedFrom);
        s_changed.ExceptWith(deleted);
        s_changed.ExceptWith(movedFrom);
    }

    internal static bool UsedElsewhere(string path, string scenePath)
    {
        if (s_checkedPath != path)
        {
            s_users.Clear();
            s_changed.Clear();
            s_changed.UnionWith(AssetDatabase.GetAllAssetPaths());
            s_checkedPath = path;
        }
        foreach (var file in s_changed)
        {
            if (file == path || file == scenePath) continue;
            if (!file.EndsWith(".unity", System.StringComparison.OrdinalIgnoreCase)
                && !file.EndsWith(".prefab", System.StringComparison.OrdinalIgnoreCase)
                && !file.EndsWith(".asset", System.StringComparison.OrdinalIgnoreCase)) continue;
            if (System.Array.IndexOf(AssetDatabase.GetDependencies(file, recursive: false), path) >= 0)
                s_users.Add(file);
            else
                s_users.Remove(file);
        }
        s_changed.Clear();
        return s_users.Count > 0;
    }
}

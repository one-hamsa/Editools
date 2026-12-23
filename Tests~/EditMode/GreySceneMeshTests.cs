using System;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

/// <summary>Run with RunScript.cs in Edit mode. Saves and reopens only a temporary additive scene.</summary>
public static class GreySceneMeshTests
{
    public static string Run(string args)
    {
        if (EditorApplication.isPlayingOrWillChangePlaymode || GreyPrimitive.IsPersistenceDeferred
            || PrefabStageUtility.GetCurrentPrefabStage() != null)
            return "GreySceneMeshTests: finish the edit and exit Play or Prefab mode first.";

        var previous = SceneManager.GetActiveScene();
        var selection = Selection.objects;
        string guid = AssetDatabase.CreateFolder("Assets", "GreySceneMeshTests_" + Guid.NewGuid().ToString("N"));
        string folder = AssetDatabase.GUIDToAssetPath(guid);
        if (string.IsNullOrEmpty(folder)) return "GreySceneMeshTests: FAIL creating temporary folder.";
        string path = folder + "/Storage.unity";
        Scene scene = default;
        try
        {
            scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
            Check(SceneManager.GetActiveScene() == scene || SceneManager.SetActiveScene(scene), "Cannot activate test scene.");
            CreateHierarchy();
            var root = SaveAndReopen();
            CheckStorage(root, folder, false);
            Check(StoredMeshes(folder) == 0, "A default manager wrote mesh assets.");

            var manager = root.Find("Managed").GetComponent<GreyPrimitiveManager>();
            var original = Snapshot(manager);
            manager.SaveMeshesAsSeparateAsset = true;
            EditorUtility.SetDirty(manager);
            root = SaveAndReopen();
            CheckStorage(root, folder, true);
            CheckGeometry(root, original);
            int baseline = StoredMeshes(folder);
            foreach (bool saveBeforeUndo in new[] { false, true })
            {
                CheckUndo(root.Find("Managed/Nested/Box").GetComponent<Greybox>(), saveBeforeUndo);
                root = SaveAndReopen();
                CheckStorage(root, folder, true);
                CheckGeometry(root, original);
                Check(StoredMeshes(folder) == baseline, $"Undo left stale meshes (saved before Undo: {saveBeforeUndo}).");
            }

            Box(root.Find("Managed"), "Disposable");
            root = SaveAndReopen();
            Check(StoredMeshes(folder) == baseline + 2, "Expected a render mesh and collider for the new box.");
            Undo.IncrementCurrentGroup();
            int deletion = Undo.GetCurrentGroup();
            Undo.DestroyObjectImmediate(root.Find("Managed/Disposable").gameObject);
            Check(EditorSceneManager.SaveScene(scene), "Saving the deletion failed.");
            Undo.RevertAllDownToGroup(deletion);
            root = SaveAndReopen();
            CheckStorage(root, folder, true);
            Check(root.Find("Managed/Disposable") != null && StoredMeshes(folder) == baseline + 2,
                "Undo after saving a deletion did not restore the box and its meshes.");
            Object.DestroyImmediate(root.Find("Managed/Disposable").gameObject);
            root = SaveAndReopen();
            CheckStorage(root, folder, true);
            CheckGeometry(root, original);
            Check(StoredMeshes(folder) == baseline, "A deletion-only save retained the deleted box's meshes.");

            var source = root.Find("Managed/Nested/Box").GetComponent<Greybox>();
            var copy = GameObjectUtility.DuplicateGameObject(source.gameObject).GetComponent<Greybox>();
            copy.name = "Copy";
            Edit(copy, 0.25f);
            CheckIndependent(source, copy);
            root = SaveAndReopen();
            CheckStorage(root, folder, true);
            CheckIndependent(root.Find("Managed/Nested/Box").GetComponent<Greybox>(),
                root.Find("Managed/Nested/Copy").GetComponent<Greybox>());

            int stored = StoredMeshes(folder);
            Check(stored > 0, "No meshes found in the test assets.");
            root = SaveAndReopen();
            CheckStorage(root, folder, true);
            Check(StoredMeshes(folder) == stored, "Saving without edits left stale meshes.");
            for (int i = 0; i < 3; ++i)
            {
                var managed = root.Find("Managed");
                Edit(managed.Find("Nested/Box").GetComponent<Greybox>(), 0.125f);
                Edit(managed.Find("Group/A").GetComponent<Greybox>(), 0.125f);
                GreyMeshGroupBaker.Rebuild(managed.Find("Group").GetComponent<GreyMeshGroup>());
                GreyPrimitiveLodBaker.BakeHierarchy(managed.Find("Nested").gameObject);
                var expected = Snapshot(managed);
                root = SaveAndReopen();
                CheckStorage(root, folder, true);
                CheckGeometry(root, expected);
                var live = root.GetComponentsInChildren<MeshFilter>(true).Select(f => f.sharedMesh)
                    .Concat(root.GetComponentsInChildren<MeshCollider>(true).Select(c => c.sharedMesh))
                    .Where(m => AssetDatabase.Contains(m)).Distinct().Count();
                Check(StoredMeshes(folder) == live, $"Edit {i + 1} stored {StoredMeshes(folder)} meshes, using {live}.");
                Check(StoredMeshes(folder) == stored, $"Edit {i + 1} changed the stored mesh count.");
            }

            string duplicatePath = folder + "/Duplicate.unity";
            var duplicateGeometry = Snapshot(root.Find("Managed"));
            string savedCopy = folder + "/SaveAsCopy.unity";
            Check(EditorSceneManager.SaveScene(scene, savedCopy, true) && scene.path == path, "Save As Copy changed the source.");
            Check(AssetDatabase.CopyAsset(path, duplicatePath), "Cannot copy the scene.");
            source = root.Find("Managed/Nested/Box").GetComponent<Greybox>();
            Edit(source, 0.125f);
            var edited = source.BakedRenderMesh.vertices;
            root = SaveAndReopen();
            CheckStorage(root, folder, true);
            Check(root.Find("Managed/Nested/Box").GetComponent<Greybox>().BakedRenderMesh.vertices.SequenceEqual(edited),
                "The original scene lost its edit after duplication.");

            manager = root.Find("Managed").GetComponent<GreyPrimitiveManager>();
            manager.SaveMeshesAsSeparateAsset = false;
            EditorUtility.SetDirty(manager);
            Edit(manager.transform.Find("Nested/Copy").GetComponent<Greybox>(), 0.125f);
            root = SaveAndReopen();
            copy = root.Find("Managed/Nested/Copy").GetComponent<Greybox>();
            Check(copy.Corners[7].x == 0.875f && copy.BakedRenderMesh != null && copy.ColliderMesh != null
                && !AssetDatabase.Contains(copy.BakedRenderMesh) && !AssetDatabase.Contains(copy.ColliderMesh),
                "Opting out did not restore embedded storage for new edits.");
            Check(AssetDatabase.Contains(root.Find("Managed/Inactive").GetComponent<Greybox>().BakedRenderMesh),
                "Opting out invalidated an existing mesh asset.");

            root = Reopen(duplicatePath);
            CheckStorage(root, folder, true);
            CheckGeometry(root, duplicateGeometry);
            root = Reopen(savedCopy);
            CheckStorage(root, folder, true);
            CheckGeometry(root, duplicateGeometry);
            return "GreySceneMeshTests: PASS";
        }
        catch (Exception e)
        {
            return "GreySceneMeshTests: FAIL\n" + e;
        }
        finally
        {
            if (previous.IsValid() && previous.isLoaded) SceneManager.SetActiveScene(previous);
            bool closed = !scene.IsValid() || !scene.isLoaded || EditorSceneManager.CloseScene(scene, true);
            Selection.objects = selection;
            Check(closed, $"Could not close the test scene. Kept {folder}.");
            if (AssetDatabase.AssetPathToGUID(folder) == guid)
                Check(AssetDatabase.DeleteAsset(folder), $"Failed to clean up {folder}.");
        }

        Transform SaveAndReopen()
        {
            EditorSceneManager.MarkSceneDirty(scene);
            Check(EditorSceneManager.SaveScene(scene, path), "Saving failed.");
            return Reopen(path);
        }

        Transform Reopen(string scenePath)
        {
            Check(EditorSceneManager.CloseScene(scene, true), "Closing failed.");
            scene = EditorSceneManager.OpenScene(scenePath, OpenSceneMode.Additive);
            Check(SceneManager.GetActiveScene() == scene || SceneManager.SetActiveScene(scene), "Reopening failed.");
            return scene.GetRootGameObjects().Single(go => go.name == "Test").transform;
        }
    }

    static void CreateHierarchy()
    {
        var root = new GameObject("Test").transform;
        var managed = Child(root, "Managed").AddComponent<GreyPrimitiveManager>();
        var nested = Child(managed.transform, "Nested").AddComponent<GreyPrimitiveManager>();
        nested.OverrideLod = true;
        nested.MinLodTriangles = 0;
        nested.LodLevels.Add(new GreyPrimitiveManager.LodLevel(0.15f, 0.5f));
        var box = Box(nested.transform, "Box");
        box.transform.localScale = Vector3.one * 4f;
        box.SubdivisionMultiplier = 2f;
        box.RebuildMesh();
        GreyPrimitiveLodBaker.BakeHierarchy(nested.gameObject);

        var group = Child(managed.transform, "Group").AddComponent<GreyMeshGroup>();
        foreach (string name in new[] { "A", "B" })
        {
            var part = Box(group.transform, name);
            if (name == "B") part.transform.localPosition = Vector3.right;
            var renderer = part.GetComponent<MeshRenderer>();
            renderer.enabled = false;
            group.Sources.Add(new GreyMeshGroup.Source(renderer));
        }
        GreyMeshGroupBaker.Rebuild(group);
        var inactive = Box(managed.transform, "Inactive");
        var mesh = inactive.BakedRenderMesh;
        mesh.colors32 = Enumerable.Repeat(new Color32(17, 83, 195, 230), mesh.vertexCount).ToArray();
        inactive.gameObject.SetActive(false);

        // Even a mesh identical to a generated one is out of scope on an unrelated filter.
        Child(managed.transform, "Other").AddComponent<MeshFilter>().sharedMesh = Object.Instantiate(box.BakedRenderMesh);
        var sibling = Child(root, "Default").AddComponent<GreyPrimitiveManager>();
        Box(sibling.transform, "Box");
    }

    static GameObject Child(Transform parent, string name)
    {
        var go = new GameObject(name);
        go.transform.SetParent(parent, false);
        return go;
    }

    static Greybox Box(Transform parent, string name)
    {
        var go = Child(parent, name);
        go.AddComponent<MeshCollider>();
        var box = go.AddComponent<Greybox>();
        box.RebuildMesh();
        go.GetComponent<MeshRenderer>().sharedMaterial = AssetDatabase.GetBuiltinExtraResource<Material>("Default-Material.mat");
        return box;
    }

    static void CheckStorage(Transform root, string folder, bool separate)
    {
        var managed = root.Find("Managed");
        Check(managed.GetComponent<GreyPrimitiveManager>().SaveMeshesAsSeparateAsset == separate, "Wrong manager setting.");
        Check(!managed.Find("Nested").GetComponent<GreyPrimitiveManager>().SaveMeshesAsSeparateAsset
            && !root.Find("Default").GetComponent<GreyPrimitiveManager>().SaveMeshesAsSeparateAsset,
            "Unconfigured manager opted in.");
        foreach (var box in root.GetComponentsInChildren<Greybox>(true))
        {
            bool external = separate && box.transform.IsChildOf(managed);
            Check(box.BakedRenderMesh == box.GetComponent<MeshFilter>().sharedMesh
                && box.ColliderMesh == box.GetComponent<MeshCollider>().sharedMesh, $"{box.name} lost a mesh binding.");
            CheckMesh(box.BakedRenderMesh, external);
            CheckMesh(box.ColliderMesh, external);
            Check(box.ColliderMesh.triangles.Length == 36, $"{box.name} collider changed.");
        }
        var lod = managed.Find("Nested/Box").GetComponent<Greybox>().GeneratedLodGroup;
        Check(lod != null && lod.lodCount == 2, "Lost generated LOD.");
        CheckMesh(lod.GetLODs()[1].renderers.Single().GetComponent<MeshFilter>().sharedMesh, separate);
        var inactive = managed.Find("Inactive").GetComponent<Greybox>();
        var painted = inactive.BakedRenderMesh;
        Check(!inactive.gameObject.activeSelf && painted.colors32.SequenceEqual(
            Enumerable.Repeat(new Color32(17, 83, 195, 230), painted.vertexCount)), "Inactive mesh lost vertex colors.");
        var group = managed.Find("Group").GetComponent<GreyMeshGroup>();
        Check(group.Sources.Count == 2 && group.Sources.All(s => s.renderer != null && !s.renderer.enabled),
            "Merged sources changed.");
        CheckMesh(group.GetComponent<MeshFilter>().sharedMesh, separate);
        CheckMesh(managed.Find("Other").GetComponent<MeshFilter>().sharedMesh, false);
        if (separate && EditorSettings.serializationMode == SerializationMode.ForceText)
        {
            int count = File.ReadLines(root.gameObject.scene.path).Count(line => line.StartsWith("--- !u!43 &", StringComparison.Ordinal));
            Check(count == 3, $"Expected just the default box, its collider and the unrelated mesh in the scene, found {count}.");
        }

        void CheckMesh(Mesh mesh, bool external)
        {
            Check(mesh != null && mesh.vertexCount > 0, "Missing or empty mesh.");
            Check(AssetDatabase.Contains(mesh) == external, $"Wrong storage for {mesh.name}.");
            if (external) Check(AssetDatabase.GetAssetPath(mesh).StartsWith(folder + "/", StringComparison.Ordinal),
                $"{mesh.name} is outside the test folder.");
        }
    }

    static int StoredMeshes(string folder) => AssetDatabase.FindAssets("", new[] { folder })
        .Select(AssetDatabase.GUIDToAssetPath)
        .Where(path => !path.EndsWith(".unity", StringComparison.Ordinal) && !AssetDatabase.IsValidFolder(path))
        .SelectMany(AssetDatabase.LoadAllAssetsAtPath).OfType<Mesh>().Count();

    static (Vector3[] vertices, int[] indices)[] Snapshot(Component managed) =>
        managed.GetComponentsInChildren<MeshFilter>(true).Select(f => f.sharedMesh)
            .Concat(managed.GetComponentsInChildren<MeshCollider>(true).Select(c => c.sharedMesh))
            .Select(m => (m.vertices, m.triangles)).ToArray();

    static void CheckGeometry(Transform root, (Vector3[] vertices, int[] indices)[] expected)
    {
        var actual = Snapshot(root.Find("Managed"));
        Check(expected.Length == actual.Length, "Mesh count changed.");
        for (int i = 0; i < actual.Length; ++i)
            Check(expected[i].vertices.SequenceEqual(actual[i].vertices) && expected[i].indices.SequenceEqual(actual[i].indices),
                $"Mesh {i} changed on save.");
    }

    static void Edit(Greybox box, float offset)
    {
        box.Corners[7] += Vector3.right * offset;
        box.RebuildMesh();
        EditorUtility.SetDirty(box);
    }

    static void CheckUndo(Greybox box, bool saveBeforeUndo)
    {
        var corner = box.Corners[7];
        var vertices = box.BakedRenderMesh.vertices;
        Undo.IncrementCurrentGroup();
        int group = Undo.GetCurrentGroup();
        try
        {
            Undo.RegisterCompleteObjectUndo(box, "Edit test corner");
            Edit(box, 0.25f);
            Check(!vertices.SequenceEqual(box.BakedRenderMesh.vertices), "Corner edit did not rebuild.");
            if (saveBeforeUndo)
                Check(EditorSceneManager.SaveScene(box.gameObject.scene), "Save before Undo failed.");
        }
        finally
        {
            Undo.RevertAllDownToGroup(group);
        }
        Check(box.Corners[7] == corner, "Undo lost the source corner.");
        // The normal Undo rebake runs on the next editor update. This test runs synchronously.
        box.RebuildMesh();
        Check(vertices.SequenceEqual(box.BakedRenderMesh.vertices), "Undo lost render geometry.");
    }

    static void CheckIndependent(Greybox source, Greybox copy)
    {
        Check(copy.transform.childCount == 1 && GreyPrimitive.IsGeneratedLodChild(copy.transform.GetChild(0)),
            "Duplicate lost or added a lower level.");
        Check(source.BakedRenderMesh != copy.BakedRenderMesh && source.ColliderMesh != copy.ColliderMesh,
            "Duplicate still shares the source's editable meshes.");
        Check(source.Corners[7].x == 0.5f && copy.Corners[7].x == 0.75f
            && !source.BakedRenderMesh.vertices.SequenceEqual(copy.BakedRenderMesh.vertices)
            && !source.ColliderMesh.vertices.SequenceEqual(copy.ColliderMesh.vertices), "Duplicate edit changed the source.");
    }

    static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}

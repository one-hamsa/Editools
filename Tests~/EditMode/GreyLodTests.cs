using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Pool;
using UnityEngine.SceneManagement;
using LodLevel = GreyPrimitiveManager.LodLevel;

/// <summary>Run with RunScript.cs in Edit Mode. All test geometry lives in a temporary preview scene.</summary>
public static class GreyLodTests
{
    public static string RunAll() => Run(null);

    public static string Run(string args)
    {
        if (EditorApplication.isPlayingOrWillChangePlaymode || GreyPrimitive.IsPersistenceDeferred)
            return "GreyLodTests: finish the edit or exit Play mode first.";

        using var scope = HashSetPool<Mesh>.Get(out var meshes);
        var scene = EditorSceneManager.NewPreviewScene();
        try
        {
            var root = new GameObject("GreyLodTests");
            SceneManager.MoveGameObjectToScene(root, scene);
            var manager = root.AddComponent<GreyPrimitiveManager>();
            var nested = Child(root, "Nested").AddComponent<GreyPrimitiveManager>();
            CheckInheritance(manager, nested);
            CheckBakes(nested, meshes);
            CheckAlternateMeshes(root, meshes);
            CheckUnusedCollider(root, meshes);
            return "GreyLodTests: PASS";
        }
        catch (Exception e)
        {
            return "GreyLodTests: FAIL\n" + e;
        }
        finally
        {
            foreach (var obj in scene.GetRootGameObjects()) CollectMeshes(obj, meshes);
            EditorSceneManager.ClosePreviewScene(scene);
            foreach (var mesh in meshes)
                if (mesh != null && !EditorUtility.IsPersistent(mesh)) UnityEngine.Object.DestroyImmediate(mesh);
        }
    }

    static GameObject Child(GameObject parent, string name)
    {
        var child = new GameObject(name);
        SceneManager.MoveGameObjectToScene(child, parent.scene);
        child.transform.SetParent(parent.transform, false);
        return child;
    }

    static void CollectMeshes(GameObject root, HashSet<Mesh> meshes)
    {
        foreach (var filter in root.GetComponentsInChildren<MeshFilter>(true)) meshes.Add(filter.sharedMesh);
        foreach (var collider in root.GetComponentsInChildren<MeshCollider>(true)) meshes.Add(collider.sharedMesh);
    }

    static void CheckInheritance(GreyPrimitiveManager parent, GreyPrimitiveManager nested)
    {
        var leaf = Child(nested.gameObject, "Leaf").transform;
        GreyPrimitiveManager Settings() => GreyPrimitiveManager.ResolveLodSettings(leaf);
        Check(Settings() == null, "A new hierarchy must leave Auto LOD off.");
        parent.OverrideLod = true;
        parent.MinLodTriangles = 0;
        parent.LodLevels.Add(new LodLevel(0.15f, 0.5f));
        parent.LodLevels.Add(new LodLevel(0.06f, 0.25f));
        nested.gameObject.SetActive(false);
        Check(Settings() == parent, "Inactive hierarchy lost its inherited settings.");
        nested.OverrideLod = true;
        Check(Settings() == nested && nested.ComputeLodSignature() == parent.ComputeLodSignature(),
            "The first override must copy the effective parent settings.");
        nested.LodLevels.Clear();
        Check(Settings() == nested && parent.LodLevels.Count == 2, "Empty override must stop inheritance locally.");
        nested.OverrideLod = false;
        Check(Settings() == parent, "Inherit must resume the parent settings.");
        nested.OverrideLod = true;
        Check(Settings().LodLevels.Count == 0, "Returning to Override lost the empty local list.");
        nested.CopyLodFromParent();
        parent.LodLevels.Clear();
        Check(Settings().LodLevels.Count == 2 && Settings().MinLodTriangles == 0, "Copy from Parent must be independent.");
        parent.LodLevels.Add(new LodLevel(0.11f, 0.25f));
        nested.gameObject.SetActive(true);
    }

    static void CheckBakes(GreyPrimitiveManager manager, HashSet<Mesh> meshes)
    {
        var root = manager.gameObject;
        void Bake()
        {
            GreyPrimitiveLodBaker.BakeHierarchy(root);
            CollectMeshes(root, meshes);
        }

        var go = Child(root, "Box");
        var attachment = Child(go, "LOD1");
        go.transform.localScale = Vector3.one * 4f;
        go.layer = 2;
        GameObjectUtility.SetStaticEditorFlags(go, StaticEditorFlags.BatchingStatic);
        var collider = go.AddComponent<MeshCollider>();
        var box = go.AddComponent<Greybox>();
        box.SubdivisionMultiplier = 2f;
        box.RebuildMesh();
        var source = go.GetComponent<MeshRenderer>();
        source.sharedMaterial = AssetDatabase.GetBuiltinExtraResource<Material>("Default-Material.mat");
        var render = box.BakedRenderMesh;
        var collision = box.ColliderMesh;
        Bake();
        var group = go.GetComponent<LODGroup>();
        Check(group != null && group.lodCount == 3, "Expected the source and two lower levels.");
        var levels = group.GetLODs();
        Check(levels[0].renderers[0] == source && levels[0].screenRelativeTransitionHeight == 0.15f
            && levels[1].screenRelativeTransitionHeight == 0.06f && levels[2].screenRelativeTransitionHeight == 0f,
            "Transitions must enter each configured level and keep the last one visible.");
        for (int i = 1; i < levels.Length; i++)
        {
            var lower = levels[i].renderers[0];
            var t = lower.transform;
            Check(t.parent == go.transform && t.localScale == Vector3.one && t.localPosition == Vector3.zero
                && t.localRotation == Quaternion.identity, $"LOD{i} does not align with the source.");
            Check((lower.gameObject.hideFlags & HideFlags.HideInHierarchy) != 0
                && (lower.gameObject.hideFlags & HideFlags.DontSave) == 0, $"LOD{i} must be hidden and saved.");
            Check(lower.sharedMaterial == source.sharedMaterial && lower.gameObject.layer == go.layer
                && (GameObjectUtility.GetStaticEditorFlags(lower.gameObject) & StaticEditorFlags.BatchingStatic) != 0,
                $"LOD{i} lost source renderer settings.");
            Check(!lower.TryGetComponent<Collider>(out _) && !lower.TryGetComponent<GreyPrimitive>(out _),
                $"LOD{i} must contain only render geometry.");
            CheckTriangles(lower.GetComponent<MeshFilter>().sharedMesh, i == 1 ? 192 : 48);
        }
        Check(box.BakedRenderMesh == render && source.GetComponent<MeshFilter>().sharedMesh == render
            && collider.sharedMesh == collision && box.SubdivisionMultiplier == 2f, "The bake changed the source.");
        CheckTriangles(render, 768);
        CheckTriangles(collision, 12);
        CheckDuplicate(box, meshes);

        // Simulate Undo restoring only the Greybox state after a delayed bake.
        box.GeneratedLodGroup = null;
        Bake();
        Check(group != null && box.GeneratedLodGroup == group && group.lodCount == 3
            && group.GetLODs()[2].renderers[0] != null && go.transform.childCount == 3,
            "An eligible box must recover its generated group without duplicating levels.");

        manager.MinLodTriangles = 256;
        box.GeneratedLodGroup = null;
        box.SubdivisionMultiplier = 1f;
        box.RebuildMesh();
        Bake();
        CheckTriangles(box.BakedRenderMesh, 192);
        Check(!go.TryGetComponent<LODGroup>(out _) && go.transform.childCount == 1 && attachment != null
            && source.enabled && go.GetComponent<MeshFilter>().sharedMesh == box.BakedRenderMesh,
            "Undo below the minimum must remove the group together with its lower renderers.");

        box.SubdivisionMultiplier = 2f;
        box.RebuildMesh();
        Bake();
        source.enabled = false;
        Bake();
        Check(!source.enabled && !go.TryGetComponent<LODGroup>(out _) && go.transform.childCount == 1,
            "A disabled source must not leave a visible lower level.");
        source.enabled = true;
        Bake();
        Check(go.GetComponent<LODGroup>().lodCount == 3, "Re-enabling the source must restore its levels.");
        foreach (var renderer in go.GetComponentsInChildren<MeshRenderer>(true))
            Check(renderer.enabled, "A restored level still has a disabled renderer.");

        manager.OverrideLod = false;
        Bake();
        Check(go.GetComponent<LODGroup>().GetLODs()[0].screenRelativeTransitionHeight == 0.11f,
            "Inherit must update an existing bake.");
        manager.OverrideLod = true;
        manager.LodLevels[0] = new LodLevel(0.15f, 0.99f);
        Bake();
        var reduced = go.GetComponent<LODGroup>().GetLODs();
        Check(reduced.Length == 2 && reduced[0].screenRelativeTransitionHeight == 0.06f,
            "An unchanged intermediate mesh must not move the next transition.");
        manager.MinLodTriangles = 769;
        Bake();
        Check(!go.TryGetComponent<LODGroup>(out _) && go.transform.childCount == 1 && attachment != null,
            "Below the minimum, remove only generated output.");
        manager.MinLodTriangles = 768;
        Bake();
        Check(go.TryGetComponent<LODGroup>(out _), "The minimum triangle count must be inclusive.");
        manager.LodLevels.Clear();
        Bake();
        Check(!go.TryGetComponent<LODGroup>(out _) && go.transform.childCount == 1 && attachment != null,
            "An empty override must remove generated groups and renderers.");

        manager.LodLevels.Add(new LodLevel(0.1f, 0.5f));
        var ancestor = root.AddComponent<LODGroup>();
        ancestor.SetLODs(new[] { new LOD(0.04f, new Renderer[] { source }) });
        Bake();
        Check(!go.TryGetComponent<LODGroup>(out _) && go.transform.childCount == 1
            && ancestor.GetLODs()[0].renderers[0] == source, "An ancestor already owns this renderer.");
        UnityEngine.Object.DestroyImmediate(ancestor);

        var manual = go.AddComponent<LODGroup>();
        manual.SetLODs(new[] { new LOD(0.03f, new Renderer[] { source }) });
        Bake();
        Check(manual != null && manual.lodCount == 1 && manual.GetLODs()[0].screenRelativeTransitionHeight == 0.03f
            && go.transform.childCount == 1, "An authored group must survive Auto LOD.");

        attachment.name = GreyPrimitive.LodChildPrefix + 1;
        attachment.AddComponent<MeshFilter>().sharedMesh = box.BakedRenderMesh;
        var authored = attachment.AddComponent<MeshRenderer>();
        manual.SetLODs(new[] { new LOD(0.05f, new Renderer[] { source }), new LOD(0f, new Renderer[] { authored }) });
        Bake();
        Check(box.GeneratedLodGroup == null && manual != null && manual.lodCount == 2
            && manual.GetLODs()[1].renderers[0] == authored && authored != null,
            "A matching name and threshold must not transfer ownership of an authored group.");
    }

    static void CheckUnusedCollider(GameObject root, HashSet<Mesh> meshes)
    {
        Greybox Box(GameObject parent, string name)
        {
            var box = Child(parent, name).AddComponent<Greybox>();
            box.RebuildMesh();
            meshes.Add(box.BakedRenderMesh);
            meshes.Add(box.ColliderMesh);
            return box;
        }

        var plain = Box(root, "Plain");
        var render = plain.BakedRenderMesh;
        Check(plain.ClearStaleColliderMesh() && plain.ColliderMesh == null && plain.BakedRenderMesh == render,
            "Without a MeshCollider the save must drop only the collider mesh.");
        Check(!plain.ClearStaleColliderMesh(), "A second save must find nothing to drop.");

        var collider = plain.gameObject.AddComponent<MeshCollider>();
        plain.ApplyColliderMesh();
        meshes.Add(plain.ColliderMesh);
        Check(plain.ColliderMesh != null && collider.sharedMesh == plain.ColliderMesh,
            "Set Collider must bake the dropped collider mesh again.");
        CheckTriangles(plain.ColliderMesh, 12);
        Check(!plain.ClearStaleColliderMesh() && collider.sharedMesh == plain.ColliderMesh,
            "A MeshCollider must keep its collider mesh.");

        var compound = Child(root, "Compound").AddComponent<GreyboxCompound>();
        var part = Box(compound.gameObject, "Part");
        compound.Parts.Add(part);
        Check(!part.ClearStaleColliderMesh() && part.ColliderMesh != null,
            "A compound must keep the collider meshes of its parts.");
    }

    static void CheckDuplicate(Greybox original, HashSet<Mesh> meshes)
    {
        Mesh FirstLevel(Greybox box) =>
            box.GetComponent<LODGroup>().GetLODs()[1].renderers[0].GetComponent<MeshFilter>().sharedMesh;

        var shared = FirstLevel(original);
        var copy = UnityEngine.Object.Instantiate(original, original.transform.parent, false);
        Check(FirstLevel(copy) == shared, "Expected a duplicate with shared lower meshes before its first bake.");
        var local = copy.gameObject.AddComponent<GreyPrimitiveManager>();
        local.OverrideLod = true;
        local.LodLevels.Clear();
        local.LodLevels.Add(new LodLevel(0.08f, 0.25f));
        GreyPrimitiveLodBaker.BakeHierarchy(copy.gameObject);
        CollectMeshes(copy.gameObject, meshes);
        Check(FirstLevel(copy) != shared && FirstLevel(original) == shared && original.GeneratedLodGroup.lodCount == 3,
            "Changing the duplicate's levels must leave the original bake intact.");
        CheckTriangles(FirstLevel(copy), 48);
        CheckTriangles(shared, 192);
        CheckTriangles(original.GeneratedLodGroup.GetLODs()[2].renderers[0].GetComponent<MeshFilter>().sharedMesh, 48);
        UnityEngine.Object.DestroyImmediate(copy.gameObject);
    }

    static void CheckAlternateMeshes(GameObject root, HashSet<Mesh> meshes)
    {
        var target = new Mesh { name = "Quad LOD" };
        meshes.Add(target);
        var quad = Child(root, "Quad").AddComponent<Greyquad>();
        quad.transform.localScale = Vector3.one * 8f;
        quad.PlanarUv = PlanarUvProjection.YLocal;
        quad.FlipFaces = true;
        quad.RebuildMesh();
        quad.GenerateLodMesh(target, new LodLevel(0.15f, 0.5f));
        CheckTriangles(target, 32);
        Check(target.normals[0] == Vector3.down && target.uv[0] == quad.BakedRenderMesh.uv[0],
            "A lower level must retain face flip and planar UV projection.");

        var compound = Child(root, "Compound").AddComponent<GreyboxCompound>();
        quad.GetComponent<MeshRenderer>().enabled = false;
        compound.Parts.Add(quad);
        compound.RebuildMesh();
        compound.GenerateLodMesh(target, new LodLevel(0.15f, 0.5f));
        CheckTriangles(target, 32);
        CheckTriangles(compound.BakedRenderMesh, 128);
        CheckTriangles(quad.BakedRenderMesh, 128);

        target.name = "Pipe LOD";
        var pipe = Child(root, "Pipe").AddComponent<Greypipe>();
        pipe.Vertices.Clear();
        pipe.Vertices.AddRange(Greypipe.CreateDefaultVertices(8f));
        pipe.BaseGirth = 1f;
        pipe.GirthSubdivMultiplier = 2f;
        pipe.RebuildMesh();
        pipe.GenerateLodMesh(target, new LodLevel(0.15f, 0.5f));
        CheckTriangles(target, 64);
        pipe.GenerateLodMesh(target, new LodLevel(0.15f, 0.5f, 1f, 0.5f, 1f, 1f, 1f));
        CheckTriangles(target, 128);
        CheckTriangles(pipe.BakedRenderMesh, 256);

        target.name = "Road LOD";
        var road = Child(root, "Road").AddComponent<Greyroad>();
        road.Vertices.Clear();
        road.Vertices.AddRange(Greyroad.CreateDefaultVertices(8f));
        road.BaseWidth = 8f;
        road.BaseHeight = 4f;
        road.RebuildMesh();
        road.GenerateLodMesh(target, new LodLevel(0.15f, 0.5f));
        CheckTriangles(target, 64);
        road.GenerateLodMesh(target, new LodLevel(0.15f, 1f, 1f, 1f, 0.5f, 0.25f, 0.5f));
        CheckTriangles(target, 48);
        CheckTriangles(road.BakedRenderMesh, 256);
    }

    static void CheckTriangles(Mesh mesh, int expected)
    {
        int actual = mesh.triangles.Length / 3;
        Check(actual == expected, $"{mesh.name} has {actual} triangles. Expected {expected}.");
    }

    static void Check(bool success, string message)
    {
        if (!success) throw new InvalidOperationException(message);
    }
}

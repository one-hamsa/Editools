using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

/// <summary>Run with RunScript.cs in Edit mode. All geometry stays in a preview scene.</summary>
public static class GreyMeshGroupTests
{
    public static string Run(string args)
    {
        if (EditorApplication.isPlayingOrWillChangePlaymode || GreyPrimitive.IsPersistenceDeferred)
            return "Finish the edit or exit Play mode first.";

        var selection = Selection.objects;
        var meshes = new HashSet<Mesh>();
        var scene = EditorSceneManager.NewPreviewScene();
        try
        {
            var root = new GameObject("Group tests");
            SceneManager.MoveGameObjectToScene(root, scene);
            root.transform.SetPositionAndRotation(new Vector3(18, 4, 9), Quaternion.Euler(10, 25, 5));
            var a = Box(root, -3);
            var b = Box(root, 3);
            b.transform.localScale = new Vector3(-2, 1, 1);
            var collider = a.GetComponent<MeshCollider>();
            var group = GreyMeshGroupEditor.MergeChildren(root);
            Check(group.gameObject == root && root.transform.childCount == 2, "The parent must own the combined mesh");
            var output = group.GetComponent<MeshFilter>();
            var mesh = output.sharedMesh;
            meshes.Add(mesh);
            Check(!a.enabled && !b.enabled && collider.enabled && collider.sharedMesh != null, "Renderer or collider state");
            Check(group.GetComponent<MeshRenderer>().enabled && mesh.subMeshCount == 1, "Shared material");
            CheckVertices(group);
            var ray = new Ray(b.transform.TransformPoint(Vector3.up * 0.5f) - root.transform.forward * 3, root.transform.forward);
            Check(GreyMeshGroupEditor.Pick(group, ray) == b, "Pick mirrored source");

            int count = mesh.triangles.Length;
            var primitive = a.GetComponent<Greybox>();
            primitive.SetFaceVisible(0, false);
            primitive.RebuildMesh();
            b.transform.localPosition += Vector3.up;
            GreyMeshGroupBaker.Rebuild(group);
            Check(mesh == output.sharedMesh && mesh.triangles.Length < count, "Refresh computed geometry");
            CheckVertices(group);

            b.gameObject.tag = "EditorOnly";
            group.Sources[1] = new GreyMeshGroup.Source(b, 1, true);
            GreyMeshGroupBaker.Rebuild(group);
            Check(mesh.subMeshCount == 2 && mesh.GetIndexCount(1) > 0, "Preserve independent material overrides");
            b.gameObject.SetActive(false);
            GreyMeshGroupBaker.Rebuild(group);
            Check(mesh.vertexCount == a.GetComponent<MeshFilter>().sharedMesh.vertexCount, "Exclude inactive source");
            b.gameObject.SetActive(true);
            GreyMeshGroupEditor.Ungroup(group);
            Check(a.enabled && b.enabled && !b.CompareTag("EditorOnly") && collider.enabled, "Restore sources");
            Check(root != null && root.transform.childCount == 2 && !root.TryGetComponent<MeshRenderer>(out _), "Preserve parent");
            var third = Box(root, 6);
            var subset = GreyMeshGroupEditor.Create(new[] { a, b });
            Check(subset.transform.parent == root.transform && a.transform.parent == subset.transform
                && b.transform.parent == subset.transform && third.transform.parent == root.transform, "Group only selected children");
            CheckVertices(subset);
            return "GreyMeshGroupTests: PASS";
        }
        catch (Exception e)
        {
            return "GreyMeshGroupTests: FAIL\n" + e;
        }
        finally
        {
            Selection.objects = selection;
            foreach (var root in scene.GetRootGameObjects())
            {
                foreach (var filter in root.GetComponentsInChildren<MeshFilter>(true)) meshes.Add(filter.sharedMesh);
                foreach (var collider in root.GetComponentsInChildren<MeshCollider>(true)) meshes.Add(collider.sharedMesh);
            }
            EditorSceneManager.ClosePreviewScene(scene);
            foreach (var mesh in meshes)
                if (mesh != null && !EditorUtility.IsPersistent(mesh)) Object.DestroyImmediate(mesh);
        }
    }

    static MeshRenderer Box(GameObject root, float x)
    {
        var go = new GameObject("Source", typeof(MeshFilter), typeof(MeshRenderer), typeof(MeshCollider));
        SceneManager.MoveGameObjectToScene(go, root.scene);
        go.transform.SetParent(root.transform, false);
        go.transform.localPosition = Vector3.right * x;
        go.AddComponent<Greybox>().RebuildMesh();
        var renderer = go.GetComponent<MeshRenderer>();
        renderer.sharedMaterial = AssetDatabase.GetBuiltinExtraResource<Material>("Default-Material.mat");
        return renderer;
    }

    static void CheckVertices(GreyMeshGroup group)
    {
        var vertices = group.GetComponent<MeshFilter>().sharedMesh.vertices;
        int index = 0;
        foreach (var source in group.Sources)
        {
            var r = source.renderer;
            foreach (var v in r.GetComponent<MeshFilter>().sharedMesh.vertices)
                Check((group.transform.TransformPoint(vertices[index++]) - r.transform.TransformPoint(v)).sqrMagnitude < 1e-8f,
                    "Source vertex moved");
        }
        Check(index == vertices.Length, "Vertex count");
    }

    static void Check(bool valid, string message)
    {
        if (!valid) throw new InvalidOperationException(message);
    }
}

using System.Collections.Generic;
using Unity.Collections;
using UnityEditor;
using UnityEngine;
using UnityEngine.Pool;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

[CustomEditor(typeof(GreyMeshGroup))]
public sealed class GreyMeshGroupEditor : Editor
{
    const string Menu = "One Hamsa/Editools/Greybox/Grey Mesh Group";
    const string Context = "GameObject/One Hamsa/Editools/Grey Mesh Group";
    const string Label = "Grey Mesh Group";

    static bool IsParent(GameObject go) =>
        go != null && go.scene.IsValid() && go.activeInHierarchy && go.transform.childCount > 0 &&
        !go.CompareTag("EditorOnly") && !go.TryGetComponent<Renderer>(out _) && !go.TryGetComponent<MeshFilter>(out _);

    static void ParentButton(Editor editor)
    {
        if (EditorApplication.isPlayingOrWillChangePlaymode || editor.target is not GameObject go ||
            editor.targets.Length != 1 || !IsParent(go)) return;
        // Only show the shortcut on a container of grey primitives.
        int count = 0;
        foreach (Transform child in go.transform)
        {
            if (!child.TryGetComponent<GreyPrimitive>(out _) || !child.TryGetComponent<MeshRenderer>(out var r) ||
                !r.enabled || !child.gameObject.activeSelf) continue;
            if (++count == 2) break;
        }
        if (count < 2) return;
        if (GUILayout.Button("Merge Child Meshes"))
        {
            MergeChildren(go);
            GUIUtility.ExitGUI();
        }
    }

    [MenuItem(Menu, priority = 125)]
    [MenuItem(Context, priority = 125)]
    static void CreateFromSelection()
    {
        var selected = Selection.gameObjects;
        if (selected.Length == 1)
        {
            MergeChildren(selected[0]);
            return;
        }
        using var scope = ListPool<MeshRenderer>.Get(out var sources);
        foreach (var go in selected)
        {
            if (!go.TryGetComponent<MeshRenderer>(out var r) || !CanMerge(r, sources))
            {
                EditorUtility.DisplayDialog(Label, "Select a parent or visible grey primitives with matching layers and shadows.", "OK");
                return;
            }
            sources.Add(r);
        }
        Create(sources);
    }

    static bool CanMerge(MeshRenderer renderer, List<MeshRenderer> sources) =>
        renderer.enabled && renderer.gameObject.activeInHierarchy && renderer.TryGetComponent<GreyPrimitive>(out _) &&
        GreyMeshGroupUpdates.Owner(renderer) == null && (sources.Count == 0 || Compatible(sources[0], renderer));

    public static GreyMeshGroup MergeChildren(GameObject parent)
    {
        using var candidatesScope = ListPool<MeshRenderer>.Get(out var candidates);
        using var scope = ListPool<MeshRenderer>.Get(out var sources);
        parent.GetComponentsInChildren(false, candidates);
        foreach (var r in candidates)
        {
            if (!r.enabled || !r.TryGetComponent<GreyPrimitive>(out _)) continue;
            if (!CanMerge(r, sources))
            {
                EditorUtility.DisplayDialog(Label, "Child primitives must have matching layers and shadow settings.", "OK");
                return null;
            }
            sources.Add(r);
        }
        if (sources.Count < 2 || !IsParent(parent))
        {
            EditorUtility.DisplayDialog(Label, "Choose a parent with two or more visible grey primitives and no mesh of its own.", "OK");
            return null;
        }
        return Attach(parent, sources);
    }

    [MenuItem(Menu, isValidateFunction: true)]
    [MenuItem(Context, isValidateFunction: true)]
    static bool CanCreate() => !EditorApplication.isPlayingOrWillChangePlaymode &&
        (Selection.gameObjects.Length > 1 || IsParent(Selection.activeGameObject));

    static bool Compatible(MeshRenderer first, MeshRenderer other) =>
        first.gameObject.scene == other.gameObject.scene && first.gameObject.layer == other.gameObject.layer &&
        first.shadowCastingMode == other.shadowCastingMode && first.receiveShadows == other.receiveShadows &&
        first.renderingLayerMask == other.renderingLayerMask;

    public static GreyMeshGroup Create(IReadOnlyList<MeshRenderer> sources)
    {
        if (sources.Count < 2)
        {
            Debug.LogError("Select at least two grey primitives.");
            return null;
        }
        var parent = sources[0].transform.parent;
        bool wholeParent = parent != null && IsParent(parent.gameObject) && parent.childCount == sources.Count;
        foreach (var source in sources)
        {
            if (source.transform.parent != parent) wholeParent = false;
            while (parent != null && !source.transform.IsChildOf(parent)) parent = parent.parent;
        }
        if (wholeParent) return Attach(parent.gameObject, sources);
        foreach (var source in sources)
        {
            if (PrefabUtility.IsPartOfNonAssetPrefabInstance(source) && !PrefabUtility.IsOutermostPrefabInstanceRoot(source.gameObject))
            {
                EditorUtility.DisplayDialog(Label, "Select the prefab parent or group its children in Prefab Mode.", "OK");
                return null;
            }
            if (source.transform.parent != parent)
            {
                EditorUtility.DisplayDialog(Label, "Select one parent to merge its descendants, or select siblings to group them.", "OK");
                return null;
            }
        }
        return Attach(null, sources);
    }

    static GreyMeshGroup Attach(GameObject go, IReadOnlyList<MeshRenderer> sources)
    {
        Undo.IncrementCurrentGroup();
        int undo = Undo.GetCurrentGroup();
        var first = sources[0];
        if (go == null)
        {
            go = new GameObject(Label);
            SceneManager.MoveGameObjectToScene(go, first.gameObject.scene);
            go.transform.SetParent(first.transform.parent, false);
            go.transform.SetSiblingIndex(first.transform.GetSiblingIndex());
            Undo.RegisterCreatedObjectUndo(go, Label);
            foreach (var source in sources)
                Undo.SetTransformParent(source.transform, go.transform, false, Label);
        }

        var flags = GameObjectUtility.GetStaticEditorFlags(first.gameObject);
        foreach (var source in sources) flags &= GameObjectUtility.GetStaticEditorFlags(source.gameObject);
        var group = Undo.AddComponent<GreyMeshGroup>(go);
        Undo.RecordObject(group, Label);
        group.UseChildren(go.layer, (int)GameObjectUtility.GetStaticEditorFlags(go));
        Undo.RecordObject(go, Label);
        go.layer = first.gameObject.layer;
        GameObjectUtility.SetStaticEditorFlags(go, flags);
        GreyMeshGroupBaker.Record(go);
        EditorUtility.CopySerialized(first, go.GetComponent<MeshRenderer>());
        foreach (var source in sources)
        {
            group.Sources.Add(new GreyMeshGroup.Source(source));
            SetVisible(source, false);
        }
        Changed(group);
        Undo.SetCurrentGroupName(Label);
        Undo.CollapseUndoOperations(undo);
        Selection.activeGameObject = go;
        return group;
    }


    static void SetVisible(MeshRenderer source, bool enabled)
    {
        Undo.RecordObject(source, Label);
        source.enabled = enabled;
        GreyMeshGroupBaker.Record(source);
        if (source.TryGetComponent<GreyPrimitive>(out var primitive)) GreyPrimitiveLodBaker.Schedule(primitive);
    }

    static void Restore(GreyMeshGroup.Source part)
    {
        var source = part.renderer;
        if (source == null) return;
        if (part.restoreTag && source.CompareTag("EditorOnly"))
        {
            Undo.RecordObject(source.gameObject, Label);
            source.gameObject.tag = "Untagged";
            GreyMeshGroupBaker.Record(source.gameObject);
        }
        SetVisible(source, true);
    }

    static void Changed(GreyMeshGroup group)
    {
        GreyMeshGroupBaker.Record(group);
        GreyMeshGroupUpdates.Invalidate();
        GreyMeshGroupBaker.Rebuild(group);
        SceneView.RepaintAll();
    }

    static void ShowSeparately(GreyMeshGroup group, bool separate)
    {
        Undo.RecordObject(group, Label);
        group.DrawSeparately = separate;
        foreach (var part in group.Sources)
        {
            if (part.renderer == null) continue;
            if (separate) Restore(part);
            else
            {
                if (part.restoreTag && part.renderer.CompareTag("Untagged"))
                {
                    Undo.RecordObject(part.renderer.gameObject, Label);
                    part.renderer.gameObject.tag = "EditorOnly";
                    GreyMeshGroupBaker.Record(part.renderer.gameObject);
                }
                SetVisible(part.renderer, false);
            }
        }
        SetVisible(group.GetComponent<MeshRenderer>(), !separate);
        Changed(group);
    }

    internal static void DetachDeparted(GreyMeshGroup group)
    {
        if (!group.UsesChildren) return;
        for (int i = group.Sources.Count - 1; i >= 0; i--)
        {
            var part = group.Sources[i];
            var source = part.renderer;
            if (source != null && source.transform.IsChildOf(group.transform)) continue;
            if (source != null && !group.DrawSeparately) Restore(part);
            group.Sources.RemoveAt(i);
            GreyMeshGroupBaker.Record(group);
        }
    }

    internal static void IncludeChildren(GreyMeshGroup group)
    {
        if (!group.UsesChildren || group.DrawSeparately) return;
        var output = group.GetComponent<MeshRenderer>();
        // Restoring a split can recreate its renderer with the default enabled state.
        foreach (var part in group.Sources)
            if (part.renderer != null && part.renderer.enabled) SetVisible(part.renderer, false);
        using var scope = ListPool<GreyPrimitive>.Get(out var children);
        group.GetComponentsInChildren(true, children);
        foreach (var child in children)
        {
            if (!child.TryGetComponent<MeshRenderer>(out var source) || !source.enabled ||
                child.GetComponentInParent<GreyMeshGroup>(true) != group || !Compatible(output, source)) continue;
            group.Sources.Add(new GreyMeshGroup.Source(source));
            GreyMeshGroupBaker.Record(group);
            SetVisible(source, false);
        }
    }


    internal static void IncludeLinkedBox(Greybox source, Greybox added)
    {
        var group = GreyMeshGroupUpdates.Owner(source.GetComponent<MeshRenderer>());
        if (group == null) return;
        if (group.UsesChildren && !added.transform.IsChildOf(group.transform))
            Undo.SetTransformParent(added.transform, source.transform.parent, Label);
        var renderer = added.GetComponent<MeshRenderer>();
        var original = source.GetComponent<MeshRenderer>();
        var addedPart = new GreyMeshGroup.Source(renderer);
        foreach (var part in group.Sources)
        {
            if (part.renderer == renderer) return;
            if (part.renderer == original) addedPart = new GreyMeshGroup.Source(renderer, part.slot, part.restoreTag);
        }
        Undo.RecordObject(group, Label);
        group.Sources.Add(addedPart);
        SetVisible(renderer, group.DrawSeparately);
        GreyMeshGroupBaker.Record(group);
        GreyMeshGroupUpdates.Invalidate();
    }

    [ToggleEditModeShortcutHandler]
    static bool EditSelectedGroup()
    {
        var go = Selection.activeGameObject;
        if (go == null || !go.TryGetComponent<GreyMeshGroup>(out var group)) return false;
        EditSources(group);
        return true;
    }

    internal static void EditSources(GreyMeshGroup group)
    {
        using var scope = ListPool<Object>.Get(out var selection);
        bool grey = false;
        foreach (var part in group.Sources)
        {
            var r = part.renderer;
            if (r == null) continue;
            if (r.TryGetComponent<GreyPrimitive>(out _)) grey = true;
            selection.Add(r.gameObject);
        }
        if (selection.Count == 0) return;
        Selection.objects = selection.ToArray();
        if (grey) GPEdit.Enabled = true;
    }

    static void SelectSource(MeshRenderer source)
    {
        Selection.activeGameObject = source.gameObject;
        if (source.TryGetComponent<GreyPrimitive>(out _)) GPEdit.Enabled = true;
        EditorGUIUtility.PingObject(source.gameObject);
        SceneView.RepaintAll();
    }

    public override void OnInspectorGUI()
    {
        var group = (GreyMeshGroup)target;
        using var disabled = new EditorGUI.DisabledScope(EditorApplication.isPlayingOrWillChangePlaymode || EditorUtility.IsPersistent(group));
        bool merged = EditorGUILayout.Toggle("Merge Child Meshes", !group.DrawSeparately);
        if (merged == group.DrawSeparately) ShowSeparately(group, !merged);
        EditorGUILayout.HelpBox("Double-click a piece to edit it. Move grey primitives into or out of this parent to change the mesh.", MessageType.Info);
        using (new EditorGUILayout.HorizontalScope())
        {
            if (GUILayout.Button("Edit Sources")) EditSources(group);
            if (GUILayout.Button("Rebuild")) Changed(group);
        }
        EditorGUILayout.Space();
        EditorGUILayout.LabelField($"Sources ({group.Sources.Count})", EditorStyles.boldLabel);
        for (int i = 0; i < group.Sources.Count; i++)
        {
            using var row = new EditorGUILayout.HorizontalScope();
            var source = group.Sources[i].renderer;
            using (new EditorGUI.DisabledScope(true))
                EditorGUILayout.ObjectField(source, typeof(MeshRenderer), true);
            using (new EditorGUI.DisabledScope(source == null))
                if (GUILayout.Button("Edit", GUILayout.Width(44))) SelectSource(source);
        }
        if (GUILayout.Button("Ungroup") && EditorUtility.DisplayDialog(Label,
                "Restore all source renderers and remove this group?", "Ungroup", "Cancel"))
        {
            Ungroup(group);
            GUIUtility.ExitGUI();
        }
    }

    public static void Ungroup(GreyMeshGroup group)
    {
        Undo.IncrementCurrentGroup();
        int undo = Undo.GetCurrentGroup();
        var go = group.gameObject;
        foreach (var part in group.Sources)
            Restore(part);
        var renderer = go.GetComponent<MeshRenderer>();
        var filter = go.GetComponent<MeshFilter>();
        if (group.UsesChildren)
        {
            Undo.RecordObject(go, Label);
            go.layer = group.ParentLayer;
            GameObjectUtility.SetStaticEditorFlags(go, (StaticEditorFlags)group.ParentFlags);
            GreyMeshGroupBaker.Record(go);
        }
        var helper = GreyMeshGroupBaker.RemoveOverrides(group);
        Undo.DestroyObjectImmediate(group);
        if (go.GetComponents<Component>().Length == (helper != null ? 4 : 3) ||
            (go.TryGetComponent<GreyPrimitiveManager>(out _) && !go.TryGetComponent<IGreyMeshMaterialOverrides>(out _)))
        {
            if (helper != null) Object.DestroyImmediate(helper);
            Undo.DestroyObjectImmediate(renderer);
            Undo.DestroyObjectImmediate(filter);
        }
        else SetVisible(renderer, false);
        Undo.SetCurrentGroupName("Ungroup Grey Mesh Group");
        Undo.CollapseUndoOperations(undo);
        GreyMeshGroupUpdates.Invalidate();
    }

    [InitializeOnLoadMethod]
    static void RegisterTools()
    {
        Editor.finishedDefaultHeaderGUI += ParentButton;
        SceneView.beforeSceneGui += OnBeforeSceneGUI;
    }

    static void OnBeforeSceneGUI(SceneView view)
    {
        var e = Event.current;
        if (e.type != EventType.MouseDown || e.button != 0 || e.clickCount != 2 || e.modifiers != EventModifiers.None ||
            EditorApplication.isPlayingOrWillChangePlaymode || GreyBooleanPicker.PickingSubject != null) return;
        // Resolve the renderer under the cursor even when Unity selects the outer prefab first.
        var go = HandleUtility.PickGameObject(e.mousePosition, false);
        if (go == null || !go.TryGetComponent<GreyMeshGroup>(out var group)) return;
        var hit = Pick(group, HandleUtility.GUIPointToWorldRay(e.mousePosition));
        if (hit == null) return;
        e.Use();
        SelectSource(hit);
    }

    // Raycast the computed triangles so thin markings and controls without colliders are pickable.
    public static MeshRenderer Pick(GreyMeshGroup group, Ray ray)
    {
        float nearest = float.PositiveInfinity;
        MeshRenderer picked = null;
        foreach (var source in group.Sources)
        {
            var r = source.renderer;
            if (r == null || !r.gameObject.activeInHierarchy || !r.TryGetComponent<MeshFilter>(out var filter)) continue;
            var mesh = filter.sharedMesh;
            if (mesh == null) continue;
            var matrix = r.transform.worldToLocalMatrix;
            var origin = matrix.MultiplyPoint3x4(ray.origin);
            var direction = matrix.MultiplyVector(ray.direction);
            if (!mesh.bounds.IntersectRay(new Ray(origin, direction))) continue;
            using var read = MeshUtility.AcquireReadOnlyMeshData(mesh);
            var data = read[0];
            using var vertices = new NativeArray<Vector3>(data.vertexCount, Allocator.Temp);
            data.GetVertices(vertices);
            for (int sub = 0; sub < data.subMeshCount; sub++)
            {
                var desc = data.GetSubMesh(sub);
                if (desc.topology != MeshTopology.Triangles) continue;
                using var indices = new NativeArray<int>(desc.indexCount, Allocator.Temp);
                data.GetIndices(indices, sub);
                for (int j = 0; j < indices.Length; j += 3)
                {
                    var a = vertices[indices[j]];
                    var ab = vertices[indices[j + 1]] - a;
                    var ac = vertices[indices[j + 2]] - a;
                    var p = Vector3.Cross(direction, ac);
                    float det = Vector3.Dot(ab, p);
                    if (Mathf.Abs(det) < 1e-10f) continue;
                    var delta = origin - a;
                    float u = Vector3.Dot(delta, p) / det;
                    if (u < 0 || u > 1) continue;
                    var q = Vector3.Cross(delta, ab);
                    float v = Vector3.Dot(direction, q) / det;
                    if (v < 0 || u + v > 1) continue;
                    float distance = Vector3.Dot(ac, q) / det;
                    if (distance < 0 || distance >= nearest) continue;
                    nearest = distance;
                    picked = r;
                }
            }
        }
        return picked;
    }
}

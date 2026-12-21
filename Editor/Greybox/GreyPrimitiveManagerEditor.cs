using System.Collections.Generic;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Pool;

[CustomEditor(typeof(GreyPrimitiveManager))]
[CanEditMultipleObjects]
public class GreyPrimitiveManagerEditor : Editor
{
    // Push-only propagation: inspector edits on the manager push RebuildMesh to every descendant
    // primitive via the change-check below. Undo/redo restores serialized fields but the children's
    // meshes were built from pre-undo manager values — so we re-push, but only when the undo actually
    // changed this manager. Each selected manager's density signature is cached so an undo elsewhere
    // is a cheap O(1) comparison instead of a fan-out over every descendant.
    static readonly GUIContent s_rebuildAllLabel = new GUIContent(
        "Rebuild All",
        "Regenerate every grey primitive in the open scenes (or the open prefab), including primitives " +
        "under other managers. Each primitive uses its own manager's settings. Boolean Results re-bake " +
        "after their inputs.");

    static readonly string[] s_lodModes = { "Inherit", "Override" };
    static readonly GUIContent s_copyLodLabel = new GUIContent("Copy from Parent",
        "Replace local levels and the triangle threshold with the effective parent settings.");
    static readonly GUIContent s_screenHeightLabel = new GUIContent("Screen Height (%)",
        "Switch to this level below this percentage of screen height. Unity applies the Quality Settings LOD bias.");
    const float k_MinHeight = 0.001f;

    int[] _lastSignatures;
    static readonly Dictionary<int, GreyPrimitiveManager> s_managers = new Dictionary<int, GreyPrimitiveManager>();
    static readonly Dictionary<int, GreyPrimitiveManager> s_primaries = new Dictionary<int, GreyPrimitiveManager>();

    internal static void Register(GreyPrimitiveManager manager)
    {
        if (manager == null || EditorUtility.IsPersistent(manager) || !manager.gameObject.scene.IsValid()) return;
        s_managers[manager.GetInstanceID()] = manager;
    }

    static void MakePrimary(GreyPrimitiveManager manager)
    {
        var scene = manager.gameObject.scene;
        if (!scene.IsValid() || !scene.isLoaded) return;
        Register(manager);
        s_primaries[scene.handle] = manager;
        foreach (var root in scene.GetRootGameObjects())
            foreach (var other in root.GetComponentsInChildren<GreyPrimitiveManager>(true))
            {
                Register(other);
                if (other != manager && other.Primary) ClearPrimary(other, recordUndo: true);
            }
    }

    static void ClearPrimary(GreyPrimitiveManager manager, bool recordUndo)
    {
        var settings = new SerializedObject(manager);
        settings.FindProperty("_primary").boolValue = false;
        if (recordUndo) settings.ApplyModifiedProperties();
        else
        {
            settings.ApplyModifiedPropertiesWithoutUndo();
            EditorUtility.SetDirty(manager);
            UnityEditor.PrefabUtility.RecordPrefabInstancePropertyModifications(manager);
            EditorSceneManager.MarkSceneDirty(manager.gameObject.scene);
        }
    }

    internal static void NormalizePrimaryManagers()
    {
        using var scope = ListPool<int>.Get(out var removed);
        foreach (var pair in s_primaries)
            if (pair.Value == null || !pair.Value.Primary || pair.Value.gameObject.scene.handle != pair.Key
                || !pair.Value.gameObject.scene.isLoaded) removed.Add(pair.Key);
        foreach (int id in removed) s_primaries.Remove(id);
        removed.Clear();
        foreach (var pair in s_managers)
        {
            var manager = pair.Value;
            if (manager == null || !manager.gameObject.scene.isLoaded) { removed.Add(pair.Key); continue; }
            if (!manager.Primary) continue;
            int scene = manager.gameObject.scene.handle;
            if (!s_primaries.TryGetValue(scene, out var primary)) s_primaries[scene] = manager;
            else if (primary != manager) ClearPrimary(manager, recordUndo: false);
        }
        foreach (int id in removed) s_managers.Remove(id);
    }

    void OnEnable()
    {
        foreach (var item in targets) Register(item as GreyPrimitiveManager);
        Undo.undoRedoPerformed += OnUndoRedo;
        CaptureSignatures();
    }

    void OnDisable() => Undo.undoRedoPerformed -= OnUndoRedo;

    void CaptureSignatures()
    {
        _lastSignatures = new int[targets.Length];
        for (int i = 0; i < targets.Length; i++)
            _lastSignatures[i] = targets[i] is GreyPrimitiveManager mgr ? mgr.ComputeDensitySignature() : 0;
    }

    // GreyboxUndoRebuilder pushes the rebuild after an undo that changed a manager's density; this
    // Inspector only takes the restored values as its baseline for the next edit.
    void OnUndoRedo() => CaptureSignatures();

    public override void OnInspectorGUI()
    {
        EditorGUI.BeginChangeCheck();
        DrawDefaultInspector();
        if (EditorGUI.EndChangeCheck())
        {
            if (_lastSignatures == null || _lastSignatures.Length != targets.Length)
                CaptureSignatures();

            for (int i = 0; i < targets.Length; i++)
                if (targets[i] is GreyPrimitiveManager mgr)
                {
                    if (mgr.Primary) MakePrimary(mgr);
                    int signature = mgr.ComputeDensitySignature();
                    if (_lastSignatures[i] != signature) PushRebuildToChildren(mgr);
                    _lastSignatures[i] = signature;
                }
        }

        DrawAutoLod();

        EditorGUILayout.Space();
        if (GUILayout.Button(s_rebuildAllLabel))
            RebuildAllLoadedPrimitives(((GreyPrimitiveManager)target).gameObject);
    }

    void DrawAutoLod()
    {
        EditorGUILayout.Space();
        EditorGUILayout.LabelField("Auto LOD", EditorStyles.boldLabel);
        if (targets.Length != 1)
        {
            EditorGUILayout.HelpBox("Select one manager to edit Auto LOD settings.", MessageType.Info);
            return;
        }

        var manager = (GreyPrimitiveManager)target;
        var parent = GreyPrimitiveManager.ResolveLodSettings(manager.transform.parent);
        bool local = manager.OverrideLod;
        bool nextLocal;
        bool copy = false;
        using (new EditorGUILayout.HorizontalScope())
        {
            nextLocal = EditorGUILayout.Popup("Mode", local ? 1 : 0, s_lodModes) == 1;
            if (local && parent != null) copy = GUILayout.Button(s_copyLodLabel, GUILayout.ExpandWidth(false));
        }
        if (copy || nextLocal != local)
        {
            Undo.RecordObject(manager, copy ? "Copy Auto LOD from Parent" : "Set Auto LOD Mode");
            if (copy) manager.CopyLodFromParent();
            else manager.OverrideLod = nextLocal;
            PrefabUtility.RecordPrefabInstancePropertyModifications(manager);
            serializedObject.Update();
            GreyPrimitiveLodBaker.ScheduleHierarchy(manager.gameObject);
            GUIUtility.ExitGUI();
        }

        if (parent != null)
        {
            string label = !local ? "Inherited from" :
                manager.ComputeLodSignature() == parent.ComputeLodSignature() ? "Matches" : "Differs from";
            using (new EditorGUI.DisabledScope(true))
                EditorGUILayout.ObjectField(label, parent, typeof(GreyPrimitiveManager), true);
        }
        else if (!local)
        {
            EditorGUILayout.HelpBox("No inherited LODs. Select Override to add levels.", MessageType.Info);
            return;
        }

        using var inherited = local ? null : new SerializedObject(parent);
        using (new EditorGUI.DisabledScope(!local))
            DrawLodLevels(inherited ?? serializedObject, local);
        if (local && serializedObject.ApplyModifiedProperties())
            GreyPrimitiveLodBaker.ScheduleHierarchy(manager.gameObject);
    }

    static void DrawLodLevels(SerializedObject settings, bool editable)
    {
        EditorGUILayout.PropertyField(settings.FindProperty("_minLodTriangles"), new GUIContent("Min LOD0 Triangles"));
        var levels = settings.FindProperty("_lodLevels");
        int count = levels.arraySize;
        if (count == 0)
            EditorGUILayout.HelpBox("Auto LOD is off. Only the original mesh is used.", MessageType.Info);

        float previousHeight = 1f + k_MinHeight;
        float previousScale = 1f;
        for (int i = 0; i < count; i++)
        {
            var level = levels.GetArrayElementAtIndex(i);
            using var box = new EditorGUILayout.VerticalScope(EditorStyles.helpBox);
            using (new EditorGUILayout.HorizontalScope())
            {
                EditorGUILayout.LabelField($"LOD {i + 1}", EditorStyles.boldLabel);
                if (editable && GUILayout.Button("Remove", GUILayout.ExpandWidth(false)))
                {
                    levels.DeleteArrayElementAtIndex(i);
                    return;
                }
            }

            var height = level.FindPropertyRelative("_screenHeight");
            float minHeight = i + 1 < count
                ? levels.GetArrayElementAtIndex(i + 1).FindPropertyRelative("_screenHeight").floatValue + k_MinHeight
                : k_MinHeight;
            var rect = EditorGUILayout.GetControlRect();
            using (new EditorGUI.PropertyScope(rect, s_screenHeightLabel, height))
            {
                EditorGUI.BeginChangeCheck();
                float percent = EditorGUI.Slider(rect, s_screenHeightLabel, height.floatValue * 100f,
                    minHeight * 100f, (previousHeight - k_MinHeight) * 100f);
                if (EditorGUI.EndChangeCheck()) height.floatValue = percent / 100f;
            }
            previousHeight = height.floatValue;
            var scale = level.FindPropertyRelative("_subdivisionMultiplier");
            EditorGUILayout.PropertyField(scale);
            previousScale = scale.floatValue;
            var axes = level.FindPropertyRelative("_overrideAxisMultipliers");
            EditorGUILayout.PropertyField(axes);
            if (!axes.boolValue) continue;
            EditorGUILayout.PropertyField(level.FindPropertyRelative("_pipeLength"));
            EditorGUILayout.PropertyField(level.FindPropertyRelative("_pipeGirth"));
            EditorGUILayout.PropertyField(level.FindPropertyRelative("_roadLength"));
            EditorGUILayout.PropertyField(level.FindPropertyRelative("_roadWidth"));
            EditorGUILayout.PropertyField(level.FindPropertyRelative("_roadSide"));
        }

        if (!editable || count >= GreyPrimitiveManager.MaxLodLevels) return;
        using (new EditorGUI.DisabledScope(previousHeight < 2f * k_MinHeight))
            if (GUILayout.Button($"Add LOD {count + 1}"))
            {
                float height = count == 0 ? 0.15f : Mathf.Max(k_MinHeight, previousHeight * 0.4f);
                levels.arraySize++;
                levels.GetArrayElementAtIndex(count).boxedValue = new GreyPrimitiveManager.LodLevel(height, previousScale * 0.5f);
            }
    }

    /// <summary>Rebuilds every primitive under a manager after a density change, each once.</summary>
    internal static void PushRebuildToChildren(GreyPrimitiveManager manager)
    {
        // The push rebuilds the Booleans and compounds under the manager along with their inputs.
        using (GreyBooleanOrchestrator.OwnRebuilds())
            manager.PushRebuildToChildren();
    }

    // RebuildChanged rebuilds each primitive once, inputs before the Boolean Results and compounds that use them.
    static void RebuildAllLoadedPrimitives(GameObject context)
    {
        using var scope = ListPool<GreyPrimitive>.Get(out var primitives);
        primitives.AddRange(GreyPrimitive.LoadedPrimitives(context));
        GreyBooleanOrchestrator.RebuildChanged(primitives);
    }
}

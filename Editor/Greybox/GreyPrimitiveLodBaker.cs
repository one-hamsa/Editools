using System.Collections.Generic;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Pool;
using Object = UnityEngine.Object;

/// <summary>Bakes automatic render levels for edited grey primitives. Unity selects the visible renderer.</summary>
public sealed partial class GreyPrimitiveLodBaker
{
    GreyPrimitiveLodBaker() { }

    const double k_IdleSeconds = 0.2;
    static readonly Dictionary<int, GreyPrimitive> s_pending = new Dictionary<int, GreyPrimitive>();
    static double s_bakeAfter;

    internal static void Register()
    {
        GreyPrimitive.Rebuilt += OnRebuilt;
        ObjectChangeEvents.changesPublished += OnChanges;
        PrefabUtility.prefabInstanceUpdated += ScheduleHierarchy;
        EditorApplication.playModeStateChanged += OnPlayModeChanged;
    }

    static bool IsEditable(GameObject go)
    {
        return go != null && !EditorUtility.IsPersistent(go) && go.scene.IsValid() && go.scene.isLoaded
            && (!EditorSceneManager.IsPreviewScene(go.scene) || PrefabStageUtility.GetPrefabStage(go) != null);
    }

    static void OnRebuilt(GreyPrimitive primitive)
    {
        if (EditorApplication.isPlayingOrWillChangePlaymode || !IsEditable(primitive.gameObject)) return;
        // A distant object must also show the editable mesh while a handle is down.
        var group = primitive.GeneratedLodGroup;
        if (group != null && group.gameObject == primitive.gameObject) group.ForceLOD(0);
        if (GreyPrimitive.IsPersistenceDeferred) return;
        primitive.LodBakeSignature = 0;
        Schedule(primitive);
    }

    internal static void ScheduleHierarchy(GameObject root)
    {
        if (EditorApplication.isPlayingOrWillChangePlaymode || !IsEditable(root)) return;
        using var scope = ListPool<GreyPrimitive>.Get(out var primitives);
        root.GetComponentsInChildren(true, primitives);
        foreach (var primitive in primitives) Schedule(primitive);
    }

    internal static void Schedule(GreyPrimitive primitive)
    {
        if (EditorApplication.isPlayingOrWillChangePlaymode || !IsEditable(primitive.gameObject)) return;
        if (primitive.GeneratedLodGroup == null && primitive.LodBakeSignature == 0
            && GreyPrimitiveManager.ResolveLodSettings(primitive.transform) == null) return;
        if (s_pending.Count == 0) EditorApplication.update += BakeWhenIdle;
        s_pending[primitive.GetInstanceID()] = primitive;
        s_bakeAfter = EditorApplication.timeSinceStartup + k_IdleSeconds;
    }

    static void OnChanges(ref ObjectChangeEventStream stream)
    {
        if (EditorApplication.isPlayingOrWillChangePlaymode || BuildPipeline.isBuildingPlayer) return;
        for (int i = 0; i < stream.length; i++)
        {
            switch (stream.GetEventType(i))
            {
                case ObjectChangeKind.ChangeGameObjectOrComponentProperties:
                    stream.GetChangeGameObjectOrComponentPropertiesEvent(i, out var properties);
                    var obj = EditorUtility.EntityIdToObject(properties.instanceId);
                    if (obj is GreyPrimitiveManager manager) ScheduleHierarchy(manager.gameObject);
                    else if (obj is LODGroup group
                        && (!group.TryGetComponent<GreyPrimitive>(out var owner) || owner.GeneratedLodGroup != group))
                        ScheduleHierarchy(group.gameObject);
                    else if (obj is MeshRenderer renderer && renderer.TryGetComponent<GreyPrimitive>(out var source))
                        Schedule(source);
                    else if (obj is GameObject go && go.TryGetComponent<GreyPrimitive>(out var primitive))
                        Schedule(primitive);
                    break;
                case ObjectChangeKind.ChangeGameObjectParent:
                    stream.GetChangeGameObjectParentEvent(i, out var parent);
                    ScheduleHierarchy(EditorUtility.EntityIdToObject(parent.instanceId) as GameObject);
                    break;
                case ObjectChangeKind.CreateGameObjectHierarchy:
                    stream.GetCreateGameObjectHierarchyEvent(i, out var created);
                    ScheduleHierarchy(EditorUtility.EntityIdToObject(created.instanceId) as GameObject);
                    break;
                case ObjectChangeKind.ChangeGameObjectStructure:
                    stream.GetChangeGameObjectStructureEvent(i, out var structure);
                    ScheduleHierarchy(EditorUtility.EntityIdToObject(structure.instanceId) as GameObject);
                    break;
                case ObjectChangeKind.ChangeGameObjectStructureHierarchy:
                    stream.GetChangeGameObjectStructureHierarchyEvent(i, out var hierarchy);
                    ScheduleHierarchy(EditorUtility.EntityIdToObject(hierarchy.instanceId) as GameObject);
                    break;
            }
        }
    }

    static void BakeWhenIdle()
    {
        if (EditorApplication.isPlayingOrWillChangePlaymode || GreyPrimitive.IsPersistenceDeferred
            || GUIUtility.hotControl != 0 || EditorApplication.timeSinceStartup < s_bakeAfter) return;
        Flush();
    }

    static void OnPlayModeChanged(PlayModeStateChange change)
    {
        if (change == PlayModeStateChange.ExitingEditMode) Flush();
    }

    static void Flush()
    {
        using var scope = ListPool<GreyPrimitive>.Get(out var batch);
        batch.AddRange(s_pending.Values);
        s_pending.Clear();
        EditorApplication.update -= BakeWhenIdle;
        var baker = new GreyPrimitiveLodBaker();
        foreach (var primitive in batch)
            if (primitive != null && IsEditable(primitive.gameObject)) baker.Refresh(primitive);
    }

    /// <summary>Finish pending bakes and check inherited settings, including edits made immediately before save.</summary>
    internal static void BeforeSave(GreyPrimitive[] primitives)
    {
        if (EditorApplication.isPlaying || BuildPipeline.isBuildingPlayer || primitives.Length == 0) return;
        if (GreyPrimitive.IsPersistenceDeferred)
            foreach (var primitive in primitives)
                if (primitive.GeneratedLodGroup != null || GreyPrimitiveManager.ResolveLodSettings(primitive.transform) != null)
                {
                    GreyPrimitive.EndDeferredPersist();
                    break;
                }
        var baker = new GreyPrimitiveLodBaker();
        foreach (var primitive in primitives)
        {
            s_pending.Remove(primitive.GetInstanceID());
            baker.Refresh(primitive);
        }
        if (s_pending.Count == 0) EditorApplication.update -= BakeWhenIdle;
    }

    /// <summary>Synchronously regenerate the levels under a scene or prefab stage object.</summary>
    public static void BakeHierarchy(GameObject root)
    {
        if (EditorApplication.isPlaying || EditorUtility.IsPersistent(root) || !root.scene.IsValid()) return;
        var primitives = root.GetComponentsInChildren<GreyPrimitive>(true);
        foreach (var primitive in primitives) primitive.LodBakeSignature = 0;
        BeforeSave(primitives);
    }

    static int TriangleCount(Mesh mesh)
    {
        int count = 0;
        for (int i = 0; i < mesh.subMeshCount; i++)
            if (mesh.GetTopology(i) == MeshTopology.Triangles) count += (int)mesh.GetIndexCount(i) / 3;
        return count;
    }

    void Refresh(GreyPrimitive primitive)
    {
        var group = primitive.GeneratedLodGroup;
        if (group != null && group.gameObject != primitive.gameObject)
        {
            Debug.LogError($"[Greybox] '{primitive.name}' references another object's Auto LOD group.", primitive);
            return;
        }
        // Undo can restore the primitive's empty reference while the generated group and children remain.
        if (group == null && primitive.TryGetComponent(out group))
        {
            if (group.lodCount < 2 || !HasGeneratedRenderers(primitive, primitive.GetComponent<MeshRenderer>(), group.GetLODs()))
                return;
            primitive.GeneratedLodGroup = group;
            primitive.LodBakeSignature = 0;
        }

        var settings = GreyPrimitiveManager.ResolveLodSettings(primitive.transform);
        if (settings == null || settings.LodLevels.Count == 0)
        {
            if (group != null || primitive.LodBakeSignature != 0 || HasOutput(primitive)) Clear(primitive);
            return;
        }
        var mesh = primitive.BakedRenderMesh;
        var source = primitive.GetComponent<MeshRenderer>();
        int triangles = mesh != null ? TriangleCount(mesh) : 0;
        if (triangles <= 1 || triangles < settings.MinLodTriangles || !source.enabled
            || source.additionalVertexStreams != null || primitive.GetComponent<MeshFilter>().sharedMesh != mesh
            || UsesAncestorLod(source))
        {
            if (group != null || primitive.LodBakeSignature != 0 || HasOutput(primitive)) Clear(primitive);
            return;
        }

        var density = primitive.GetComponentInParent<GreyPrimitiveManager>(true);
        int signature = unchecked((settings.ComputeLodSignature() * 31 + density.ComputeDensitySignature()) * 31 + triangles);
        if (signature == 0) signature = 1;
        try
        {
            if (signature == primitive.LodBakeSignature && CanReuse(primitive, source)) return;
            primitive.LodBakeSignature = Bake(primitive, source, settings, triangles) ? signature : 0;
            Record(primitive);
        }
        catch (System.Exception e)
        {
            Debug.LogError($"[Greybox] Auto LOD failed on '{primitive.name}'. Keeping the original mesh.", primitive);
            Debug.LogException(e, primitive);
            Clear(primitive);
        }
        finally
        {
            if (primitive.GeneratedLodGroup != null && !EditorUtility.IsPersistent(primitive))
                primitive.GeneratedLodGroup.ForceLOD(-1);
        }
    }

    static bool UsesAncestorLod(MeshRenderer source)
    {
        for (var t = source.transform.parent; t != null; t = t.parent)
        {
            if (!t.TryGetComponent<LODGroup>(out var group)) continue;
            if (t.TryGetComponent<GreyPrimitive>(out var owner) && owner.GeneratedLodGroup == group) continue;
            foreach (var lod in group.GetLODs())
                if (System.Array.IndexOf(lod.renderers, source) >= 0) return true;
        }
        return false;
    }

    bool Bake(GreyPrimitive primitive, MeshRenderer source, GreyPrimitiveManager settings, int triangles)
    {
        using var scope = ListPool<(float height, Mesh mesh)>.Get(out var levels);
        Mesh candidate = null;
        float upper = float.PositiveInfinity;
        try
        {
            foreach (var level in settings.LodLevels)
            {
                if (levels.Count == GreyPrimitiveManager.MaxLodLevels) break;
                if (level.ScreenHeight <= 0f || level.ScreenHeight >= upper) continue;
                if (candidate == null) candidate = new Mesh();
                primitive.GenerateLodMesh(candidate, level);
                int count = TriangleCount(candidate);
                if (count == 0 || count >= triangles || candidate.subMeshCount != primitive.BakedRenderMesh.subMeshCount)
                    continue;

                levels.Add((level.ScreenHeight, candidate));
                upper = level.ScreenHeight;
                triangles = count;
                candidate = null;
            }

            if (levels.Count == 0)
            {
                Clear(primitive);
                return true;
            }

            // An asset repair can fill slots from an apply. Only a scene or stage can add children.
            if (EditorUtility.IsPersistent(primitive))
                for (int i = 1; i <= levels.Count; i++)
                    if (FindLevel(primitive, i) == null)
                    {
                        Clear(primitive);
                        return false;
                    }

            var lods = new LOD[levels.Count + 1];
            var current = source;
            for (int i = 0; i < levels.Count; i++)
            {
                lods[i] = new LOD(levels[i].height, new Renderer[] { current });
                current = WriteLevel(primitive, source, i + 1, levels[i].mesh);
                levels[i] = default;
            }
            lods[levels.Count] = new LOD(0f, new Renderer[] { current });
            RemoveAfter(primitive, levels.Count);
            var group = primitive.GeneratedLodGroup;
            if (group == null)
            {
                group = primitive.gameObject.AddComponent<LODGroup>();
                primitive.GeneratedLodGroup = group;
            }
            group.fadeMode = LODFadeMode.None;
            group.SetLODs(lods);
            group.RecalculateBounds();
            Record(group);
            return true;
        }
        finally
        {
            if (candidate != null) Object.DestroyImmediate(candidate);
            foreach (var level in levels)
                if (level.mesh != null && !EditorUtility.IsPersistent(level.mesh)) Object.DestroyImmediate(level.mesh);
        }
    }
}

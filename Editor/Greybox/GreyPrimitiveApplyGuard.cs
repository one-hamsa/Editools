using System.Collections.Generic;
using UnityEditor;
using UnityEngine;
using UnityEngine.Pool;

/// <summary>
/// Keeps prefab bakes intact when instance overrides are applied. An instance bake is
/// scene-embedded, so applying its mesh references pushes scene-object references into the prefab
/// file — Unity nulls them, breaking every instance that follows the prefab. When the apply (or an
/// undo/redo of one) has finished, any grey primitive in the prefab left without a valid embedded
/// bake is re-baked directly on the asset (fresh sub-assets, saved), and grey bake meshes orphaned
/// by the apply are swept from the file. The instance applied with Apply All then drops its local
/// bake and shows the prefab's.
/// Net effect: applying a local bake means "re-bake the prefab with the applied parameters".
/// </summary>
/// <summary>Tells <see cref="GreyPrimitiveApplyGuard"/> about every prefab asset the editor creates.</summary>
sealed class GreyPrefabCreationHook : AssetModificationProcessor
{
    const string k_PrefabMetaSuffix = ".prefab.meta";

    // Unity reports a new asset by the path of its .meta file.
    static void OnWillCreateAsset(string assetName)
    {
        if (!assetName.EndsWith(k_PrefabMetaSuffix, System.StringComparison.OrdinalIgnoreCase)) return;
        GreyPrimitiveApplyGuard.NotePrefabCreated(assetName.Substring(0, assetName.Length - ".meta".Length));
    }
}

[InitializeOnLoad]
static class GreyPrimitiveApplyGuard
{
    // Prefab-asset primitives reported without a valid bake during the current apply or undo/redo.
    // Filled by prefabInstanceUpdated, re-baked when the operation ends; entries left by any other
    // instance-update flow are dropped on the next editor update.
    static readonly HashSet<GreyPrimitive> s_invalidSources = new HashSet<GreyPrimitive>();

    static GreyPrimitiveApplyGuard()
    {
        PrefabUtility.prefabInstanceUpdated -= OnPrefabInstanceUpdated;
        PrefabUtility.prefabInstanceUpdated += OnPrefabInstanceUpdated;
        PrefabUtility.prefabInstanceApplied -= OnPrefabInstanceApplied;
        PrefabUtility.prefabInstanceApplied += OnPrefabInstanceApplied;
        Undo.undoRedoPerformed -= OnUndoRedoPerformed;
        Undo.undoRedoPerformed += OnUndoRedoPerformed;
    }

    // Fires for every instance of the prefab while Unity propagates an apply, and for the prefab
    // asset root itself on a component or property apply. Only records here: re-baking the asset
    // while Unity is still updating instances makes it record the instances' stale (nulled) mesh
    // references as overrides against the re-baked prefab. Skipped while the editor is internally
    // rewriting state (import, compile, play-mode transition, build).
    static void OnPrefabInstanceUpdated(GameObject root)
    {
        if (EditorApplication.isPlayingOrWillChangePlaymode != EditorApplication.isPlaying
            || EditorApplication.isCompiling
            || EditorApplication.isUpdating
            || BuildPipeline.isBuildingPlayer)
            return;

        foreach (var prim in root.GetComponentsInChildren<GreyPrimitive>(includeInactive: true))
        {
            var source = PrefabUtility.IsPartOfPrefabAsset(prim)
                ? prim
                : PrefabUtility.GetCorrespondingObjectFromSource(prim);
            // Legitimate filter: an object added on top of the instance has no source — nothing
            // of it was applied.
            if (source == null) continue;
            if (source.PrefabAssetBakeIsValid() && !GreyPrimitiveLodBaker.NeedsPrefabRepair(source)) continue;

            if (s_invalidSources.Count == 0)
            {
                EditorApplication.update -= DropUnhandledSources;
                EditorApplication.update += DropUnhandledSources;
            }
            s_invalidSources.Add(source);
        }
    }

    // Fires once after all instances were updated. The root is the applied instance for Apply All,
    // the prefab asset root for a component or property apply.
    static void OnPrefabInstanceApplied(GameObject root)
    {
        using var rebakedScope = HashSetPool<GreyPrimitive>.Get(out var rebaked);
        RebakeInvalidSources(rebaked);
        if (rebaked.Count == 0 || PrefabUtility.IsPartOfPrefabAsset(root)) return;

        // Apply All leaves the instance overriding only the mesh references Unity could not apply;
        // reverting them makes it follow the prefab bake that now holds the same geometry.
        foreach (var prim in root.GetComponentsInChildren<GreyPrimitive>(includeInactive: true))
            if (rebaked.Contains(PrefabUtility.GetCorrespondingObjectFromSource(prim)))
                prim.RevertLocalBakeIfUnmodified();
    }

    // Undoing an apply restores the prefab's references to the bake the apply replaced, which was
    // swept from the file — the prefab needs a fresh bake of the restored parameters.
    static void OnUndoRedoPerformed()
    {
        using var rebakedScope = HashSetPool<GreyPrimitive>.Get(out var rebaked);
        RebakeInvalidSources(rebaked);
    }

    // Paths of prefab assets the editor is creating, and the editor updates each has been waited for.
    static readonly List<string> s_createdPaths = new List<string>(2);
    static int s_createdWaits;
    // A prefab that has not been imported after this many editor updates was never written.
    const int k_MaxCreatedWaits = 600;

    /// <summary>
    /// Call when a prefab asset is being created at <paramref name="path"/>. A prefab made from baked scene
    /// objects references their scene-embedded meshes, which the file cannot hold, so its primitives have no
    /// bake. Once the asset is imported they are baked on it, and its instances then drop their local bakes.
    /// </summary>
    internal static void NotePrefabCreated(string path)
    {
        if (s_createdPaths.Contains(path)) return;
        if (s_createdPaths.Count == 0)
        {
            s_createdWaits = 0;
            EditorApplication.update += RebakeCreatedPrefabs;
        }
        s_createdPaths.Add(path);
    }

    static void RebakeCreatedPrefabs()
    {
        // The asset is written only once the editor has finished importing it.
        if (EditorApplication.isCompiling || EditorApplication.isUpdating) return;

        using var rootsScope = HashSetPool<GameObject>.Get(out var assetRoots);
        for (int i = s_createdPaths.Count - 1; i >= 0; i--)
        {
            var assetRoot = AssetDatabase.LoadAssetAtPath<GameObject>(s_createdPaths[i]);
            // Legitimate filter: the import has not produced the prefab yet.
            if (assetRoot == null) continue;
            s_createdPaths.RemoveAt(i);
            foreach (var prim in assetRoot.GetComponentsInChildren<GreyPrimitive>(includeInactive: true))
            {
                if (prim.PrefabAssetBakeIsValid() && !GreyPrimitiveLodBaker.NeedsPrefabRepair(prim)) continue;
                s_invalidSources.Add(prim);
                assetRoots.Add(assetRoot);
            }
        }
        if (s_createdPaths.Count == 0 || ++s_createdWaits > k_MaxCreatedWaits)
        {
            s_createdPaths.Clear();
            EditorApplication.update -= RebakeCreatedPrefabs;
        }
        if (assetRoots.Count == 0) return;

        using var rebakedScope = HashSetPool<GreyPrimitive>.Get(out var rebaked);
        RebakeInvalidSources(rebaked);
        if (rebaked.Count == 0) return;
        foreach (var assetRoot in assetRoots)
            foreach (var instance in PrefabUtility.FindAllInstancesOfPrefab(assetRoot))
                foreach (var prim in instance.GetComponentsInChildren<GreyPrimitive>(includeInactive: true))
                    if (rebaked.Contains(PrefabUtility.GetCorrespondingObjectFromSource(prim)))
                        prim.RevertLocalBakeIfUnmodified();
    }

    static void DropUnhandledSources()
    {
        EditorApplication.update -= DropUnhandledSources;
        s_invalidSources.Clear();
    }

    // Re-bakes each recorded source still invalid and sweeps its prefab file. Re-baking fires
    // prefabInstanceUpdated again, so the recorded set is copied out first.
    static void RebakeInvalidSources(HashSet<GreyPrimitive> rebaked)
    {
        if (s_invalidSources.Count == 0) return;
        using var sourcesScope = ListPool<GreyPrimitive>.Get(out var sources);
        sources.AddRange(s_invalidSources);
        s_invalidSources.Clear();

        using var pathsScope = HashSetPool<string>.Get(out var rebakedPaths);
        foreach (var source in sources)
        {
            if (source.PrefabAssetBakeIsValid() && !GreyPrimitiveLodBaker.NeedsPrefabRepair(source)) continue;
            if (!source.PrefabAssetBakeIsValid()) source.RebuildMesh();
            GreyPrimitiveLodBaker.RepairPrefab(source);
            rebaked.Add(source);
            rebakedPaths.Add(AssetDatabase.GetAssetPath(source));
        }

        // The prefab's previous embedded bake becomes unreferenced the moment the applied fields
        // overwrite the references.
        using var orphansScope = ListPool<Mesh>.Get(out var orphans);
        foreach (var path in rebakedPaths)
        {
            orphans.Clear();
            GreyMeshOrphanSweep.CollectUnreferencedGreyMeshes(path, orphans);
            GreyMeshOrphanSweep.RemoveAndSave(path, orphans);
        }
    }
}

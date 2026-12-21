#if UNITY_EDITOR
using System.Collections.Generic;
using UnityEngine;
using UnityEditor;
using UnityEditor.SceneManagement;

public abstract partial class GreyPrimitive
{
    [SerializeField, HideInInspector, Tooltip("The LOD group owned by Auto LOD. Authored groups are left alone.")]
    LODGroup _generatedLodGroup;
    [SerializeField, HideInInspector, Tooltip("Settings of the last automatic LOD bake, including bakes with no simpler mesh.")]
    int _lodBakeSignature;

    public LODGroup GeneratedLodGroup { get => _generatedLodGroup; set => _generatedLodGroup = value; }
    public int LodBakeSignature { get => _lodBakeSignature; set => _lodBakeSignature = value; }

    public const string LodChildPrefix = "Grey Auto LOD ";

    /// <summary>Scene geometry tools should sample the original renderer only.</summary>
    public static bool IsGeneratedLodChild(Transform child)
    {
        return (child.gameObject.hideFlags & HideFlags.HideInHierarchy) != 0
            && child.name.StartsWith(LodChildPrefix, System.StringComparison.Ordinal)
            && child.TryGetComponent<MeshFilter>(out var filter)
            && (filter.hideFlags & HideFlags.HideInInspector) != 0;
    }

    /// <summary>Ensures live mesh objects exist to write geometry into, with no AssetDatabase work —
    /// existing meshes this bake may write into are reused as-is and only their contents are
    /// regenerated; anything else is split off first. Used while a drag is deferred; the real bake
    /// target selection runs in <see cref="PrepareBakeTargets"/> at drag end.</summary>
    void EnsureLiveMeshTargets()
    {
        string containerPath = GetContainingPrefabPath();
        if (!CanWriteLiveInto(_mesh, _meshOwnerId, containerPath))
        {
            _mesh = new Mesh { name = $"{GetType().Name} Mesh" };
            _meshOwnerId = GetInstanceID();
        }
        if (UsesColliderMesh && !CanWriteLiveInto(_colliderMesh, _colliderMeshOwnerId, containerPath))
        {
            _colliderMesh = new Mesh { name = $"{GetType().Name} Collider" };
            _colliderMeshOwnerId = GetInstanceID();
        }
    }

    // A mesh is a legal live-write target only when this bake would own it anyway: an asset-contained
    // mesh only inside the container (prefab stage / asset) it's embedded in — a drag on a prefab
    // instance must fork instead of deforming the shared prefab bake in memory — and a scene-embedded
    // mesh only when this primitive owns it (see OwnsSceneEmbeddedMesh).
    bool CanWriteLiveInto(Mesh mesh, int ownerId, string containerPath)
    {
        if (mesh == null) return false;
        if (AssetDatabase.Contains(mesh))
            return containerPath != null && AssetDatabase.GetAssetPath(mesh) == containerPath;
        return OwnsSceneEmbeddedMesh(mesh, ownerId);
    }

    // Scene-embedded meshes confirmed by the reference scan in OwnsSceneEmbeddedMesh. The serialized
    // owner ids are stale after a scene load and stay that way (rewriting them churns the scene), so
    // these keep the scan to once per mesh per load instead of once per drag tick.
    [System.NonSerialized] Mesh _ownedMesh;
    [System.NonSerialized] Mesh _ownedColliderMesh;

    /// <summary>
    /// True when the scene-embedded <paramref name="mesh"/> belongs to this primitive: it created the
    /// mesh since the scene was loaded, or no other primitive references it. A duplicated object still
    /// shares the source's mesh and must split off before writing geometry into it. Instance ids
    /// change on every scene load, so after a load the reference check is what keeps an unshared
    /// mesh - a rebuild then rewrites it in place instead of replacing the Mesh object.
    /// </summary>
    bool OwnsSceneEmbeddedMesh(Mesh mesh, int ownerId)
    {
        if (ownerId == GetInstanceID()) return true;
        if (ReferenceEquals(mesh, _ownedMesh) || ReferenceEquals(mesh, _ownedColliderMesh)) return true;
        if (IsReferencedByOtherPrimitive(mesh)) return false;

        if (ReferenceEquals(mesh, _mesh)) _ownedMesh = mesh;
        else _ownedColliderMesh = mesh;
        return true;
    }

    /// <summary>
    /// Every primitive in the open prefab stage when <paramref name="context"/> is inside one,
    /// otherwise every primitive in the loaded scenes. Includes inactive objects.
    /// </summary>
    public static GreyPrimitive[] LoadedPrimitives(GameObject context)
    {
        var stage = PrefabStageUtility.GetPrefabStage(context);
        return stage != null
            ? stage.prefabContentsRoot.GetComponentsInChildren<GreyPrimitive>(includeInactive: true)
            : FindObjectsByType<GreyPrimitive>(FindObjectsInactive.Include, FindObjectsSortMode.None);
    }

    bool IsReferencedByOtherPrimitive(Mesh mesh)
    {
        foreach (var other in LoadedPrimitives(gameObject))
            if (other != this && (other._mesh == mesh || other._colliderMesh == mesh))
                return true;
        return false;
    }

    /// <summary>
    /// Gives freshly duplicated or pasted primitives their own meshes. <paramref name="created"/> holds
    /// every primitive of the hierarchies just created. One scan of the loaded primitives collects the
    /// scene-embedded meshes that primitives outside that set reference; each created primitive whose
    /// render or collider mesh is among them drops the reference and rebuilds, so the bake creates new
    /// Mesh objects without scanning again. Sources keep their meshes. Asset-contained (prefab) bakes
    /// are shared by design and are left alone. The prefab stage is decided once, from the first
    /// primitive.
    /// </summary>
    public static void SplitSharedSceneEmbeddedMeshes(List<GreyPrimitive> created)
    {
        if (created.Count == 0) return;
        using var createdScope = UnityEngine.Pool.HashSetPool<int>.Get(out var createdIds);
        using var sharedScope = UnityEngine.Pool.HashSetPool<int>.Get(out var sharedMeshIds);
        foreach (var primitive in created) createdIds.Add(primitive.GetInstanceID());
        foreach (var other in LoadedPrimitives(created[0].gameObject))
        {
            if (createdIds.Contains(other.GetInstanceID())) continue;
            if (other._mesh != null) sharedMeshIds.Add(other._mesh.GetInstanceID());
            if (other._colliderMesh != null) sharedMeshIds.Add(other._colliderMesh.GetInstanceID());
        }
        foreach (var primitive in created)
        {
            bool splitMesh = IsSharedSceneEmbeddedMesh(primitive._mesh, sharedMeshIds);
            bool splitCollider = primitive.UsesColliderMesh && IsSharedSceneEmbeddedMesh(primitive._colliderMesh, sharedMeshIds);
            if (!splitMesh && !splitCollider) continue;
            // A null slot makes PrepareBakeTargets create a fresh mesh without another ownership scan.
            if (splitMesh) primitive._mesh = null;
            if (splitCollider) primitive._colliderMesh = null;
            primitive.RebuildMesh();
        }
    }

    static bool IsSharedSceneEmbeddedMesh(Mesh mesh, HashSet<int> sharedMeshIds) =>
        mesh != null && !AssetDatabase.Contains(mesh) && sharedMeshIds.Contains(mesh.GetInstanceID());

    // ─── Mesh persistence (editor) ───────────────────────────────

    // Bake state computed by PrepareBakeTargets, consumed by PersistBakedMeshes after generation.
    [System.NonSerialized] string _bakeContainerPath;
    [System.NonSerialized] bool _bakeEmbedMeshes;

    /// <summary>
    /// Decides, before generation, which Mesh objects this bake writes into.
    /// Scene-owned (plain scene object, prefab instance in a scene, unpacked/detached object):
    /// scene-embedded meshes, recreated when another primitive shares them (a duplicated object
    /// splits off its own mesh) or when the current mesh is asset-contained — the first local bake
    /// on a prefab instance forks off the prefab's embedded bake this way, and the changed
    /// references serialize as regular prefab instance overrides. The prefab's own bake is never
    /// written into from a scene.
    /// Prefab stage / prefab asset: writes in place into the mesh embedded in this prefab when this
    /// component owns it — no serialized change at all. Otherwise (first bake, mesh trapped in a
    /// scene file or an external asset, duplicated object or duplicated prefab) fresh meshes are
    /// created here and PersistBakedMeshes embeds them into the prefab file as sub-assets.
    /// </summary>
    void PrepareBakeTargets()
    {
        _bakeContainerPath = GetContainingPrefabPath();
        _bakeEmbedMeshes = false;

        if (_bakeContainerPath == null)
        {
            bool detach = _mesh != null && AssetDatabase.Contains(_mesh);
            if (detach || _mesh == null || !OwnsSceneEmbeddedMesh(_mesh, _meshOwnerId))
            {
                _mesh = new Mesh { name = $"{GetType().Name} Mesh" };
                _meshOwnerId = GetInstanceID();
            }
            if (UsesColliderMesh)
            {
                bool detachCollider = _colliderMesh != null && AssetDatabase.Contains(_colliderMesh);
                if (detachCollider || _colliderMesh == null || !OwnsSceneEmbeddedMesh(_colliderMesh, _colliderMeshOwnerId))
                {
                    _colliderMesh = new Mesh { name = $"{GetType().Name} Collider" };
                    _colliderMeshOwnerId = GetInstanceID();
                }
            }
            _meshOwnerGuid = string.Empty;
            return;
        }

        string containerGuid = AssetDatabase.AssetPathToGUID(_bakeContainerPath);
        bool meshShared = MeshSharedWithinContainer();
        bool writeInPlace = _mesh != null
                            && AssetDatabase.GetAssetPath(_mesh) == _bakeContainerPath
                            && _meshOwnerGuid == containerGuid
                            && !meshShared;
        if (!writeInPlace)
        {
            // A superseded bake embedded in this prefab is dead weight once replaced — remove it so
            // re-bakes don't accumulate sub-assets. A mesh shared with another primitive under the
            // same root (duplicated object) belongs to the original and stays.
            if (!meshShared)
            {
                if (_mesh != null && AssetDatabase.GetAssetPath(_mesh) == _bakeContainerPath)
                    AssetDatabase.RemoveObjectFromAsset(_mesh);
                if (_colliderMesh != null && AssetDatabase.GetAssetPath(_colliderMesh) == _bakeContainerPath)
                    AssetDatabase.RemoveObjectFromAsset(_colliderMesh);
            }
            _mesh = new Mesh { name = $"{GetType().Name} Mesh" };
            _meshOwnerId = 0;
            if (UsesColliderMesh)
            {
                _colliderMesh = new Mesh { name = $"{GetType().Name} Collider" };
                _colliderMeshOwnerId = 0;
            }
            _meshOwnerGuid = containerGuid;
            _bakeEmbedMeshes = true;
        }
        else if (UsesColliderMesh && (_colliderMesh == null || !AssetDatabase.Contains(_colliderMesh)))
        {
            // The render mesh is embedded but has no collider twin yet — bake one; PersistBakedMeshes
            // embeds it into the same prefab.
            _colliderMesh = new Mesh { name = $"{GetType().Name} Collider" };
        }
    }

    /// <summary>
    /// Path of the prefab asset whose file owns this primitive's baked meshes — the open prefab
    /// stage, or the prefab asset itself when this component lives directly inside one. Null for
    /// anything whose serialized state lands in a scene file: plain scene objects, objects added on
    /// top of a prefab instance, and prefab instances themselves — an instance bake is local by
    /// design (scene-embedded mesh, referenced through instance overrides), never a write into the
    /// shared prefab.
    /// </summary>
    public string GetContainingPrefabPath()
    {
        var stage = PrefabStageUtility.GetPrefabStage(gameObject);
        if (stage != null) return stage.assetPath;

        if (PrefabUtility.IsPartOfPrefabAsset(this))
            return AssetDatabase.GetAssetPath(this);

        return null;
    }

    /// <summary>
    /// True when another primitive under the same prefab root references this component's render
    /// mesh — i.e. this object is a duplicate still pointing at the original's bake, and must split
    /// off to its own asset instead of overwriting the original's. Two instances of the same prefab
    /// legitimately share a mesh but are never under the same root, so they don't trip this.
    /// </summary>
    bool MeshSharedWithinContainer()
    {
        var stage = PrefabStageUtility.GetPrefabStage(gameObject);
        GameObject root = stage != null
            ? stage.prefabContentsRoot
            : PrefabUtility.GetNearestPrefabInstanceRoot(gameObject);
        if (root == null) root = transform.root.gameObject;

        foreach (var other in root.GetComponentsInChildren<GreyPrimitive>(includeInactive: true))
            if (other != this && other._mesh == _mesh)
                return true;
        return false;
    }

    /// <summary>
    /// Saves freshly baked meshes after generation. Scene-embedded meshes are carried by the scene
    /// file — the component is just dirtied so the scene knows to save, and on a prefab instance
    /// the changed mesh-reference fields are recorded as instance overrides (unrecorded, the next
    /// prefab merge — scene reload, play mode, prefab reimport — would silently revert the bake to
    /// the prefab's meshes). Prefab-owned meshes are embedded into the prefab file itself as
    /// sub-assets (render mesh + collider twin): added here on a fresh bake, or just marked dirty
    /// on an in-place bake. The actual disk write happens on save — a prefab stage save serializes
    /// the embedded meshes with the file, a scene save triggers the save hook — so inspector drags
    /// never hit the disk per tick.
    /// </summary>
    void PersistBakedMeshes()
    {
        if (_bakeContainerPath == null)
        {
            if (PrefabUtility.IsPartOfPrefabInstance(this))
                PrefabUtility.RecordPrefabInstancePropertyModifications(this);
            EditorUtility.SetDirty(this);
            return;
        }

        if (_bakeEmbedMeshes)
        {
            AssetDatabase.AddObjectToAsset(_mesh, _bakeContainerPath);
            EditorUtility.SetDirty(_mesh);
            if (UsesColliderMesh && _colliderMesh != null)
            {
                AssetDatabase.AddObjectToAsset(_colliderMesh, _bakeContainerPath);
                EditorUtility.SetDirty(_colliderMesh);
            }

            EditorUtility.SetDirty(this);
            WritePrefabIfDirty();
        }
        else
        {
            EditorUtility.SetDirty(_mesh);
            if (UsesColliderMesh && _colliderMesh != null)
            {
                if (!AssetDatabase.Contains(_colliderMesh))
                {
                    AssetDatabase.AddObjectToAsset(_colliderMesh, _bakeContainerPath);
                    EditorUtility.SetDirty(this);
                    WritePrefabIfDirty();
                }
                EditorUtility.SetDirty(_colliderMesh);
            }
        }
    }

    /// <summary>
    /// Writes the prefab file after a bake directly on the prefab asset, so freshly embedded
    /// sub-assets exist on disk. Inside a prefab stage this is a no-op — writing the file under the
    /// open stage would conflict with it; the stage save serializes the sub-assets and references.
    /// </summary>
    void WritePrefabIfDirty()
    {
        if (PrefabStageUtility.GetPrefabStage(gameObject) == null)
            AssetDatabase.SaveAssetIfDirty(_mesh);
    }

    /// <summary>
    /// True when this component's baked meshes live inside the prefab file that owns it — the
    /// healthy state for a component in a prefab asset. False after an instance's local bake was
    /// applied onto the prefab: the applied references then point at a scene-embedded (or nulled)
    /// mesh and the owner guid no longer matches. GreyPrimitiveApplyGuard checks this after every
    /// apply and re-bakes the asset to restore an embedded bake. Meaningful only on prefab asset
    /// objects; anything scene-owned reports true (nothing to validate).
    /// </summary>
    public bool PrefabAssetBakeIsValid()
    {
        string path = AssetDatabase.GetAssetPath(this);
        if (string.IsNullOrEmpty(path)) return true;
        if (_mesh == null || AssetDatabase.GetAssetPath(_mesh) != path) return false;
        if (_meshOwnerGuid != AssetDatabase.AssetPathToGUID(path)) return false;
        if (UsesColliderMesh && (_colliderMesh == null || AssetDatabase.GetAssetPath(_colliderMesh) != path))
            return false;
        return true;
    }

    // Serialized fields that bind this primitive to its baked meshes. A local bake on a prefab
    // instance overrides exactly these; none of them is a geometry parameter.
    static readonly string[] s_meshBindingFields =
        { nameof(_mesh), nameof(_colliderMesh), nameof(_meshOwnerId), nameof(_colliderMeshOwnerId), nameof(_meshOwnerGuid),
            nameof(_lodBakeSignature) };

    /// <summary>
    /// Makes this prefab instance show the prefab's bake again when its local bake no longer differs
    /// from it: when this component overrides nothing but its mesh references, those overrides are
    /// reverted here and on the MeshFilter / MeshCollider. Returns false, changing nothing, when any
    /// other property of this component is still overridden.
    /// </summary>
    public bool RevertLocalBakeIfUnmodified()
    {
        using var serialized = new SerializedObject(this);
        var property = serialized.GetIterator();
        while (property.Next(enterChildren: true))
        {
            if (!property.prefabOverride) continue;
            string path = property.propertyPath;
            int dot = path.IndexOf('.');
            if (System.Array.IndexOf(s_meshBindingFields, dot < 0 ? path : path.Substring(0, dot)) < 0)
                return false;
        }

        foreach (var field in s_meshBindingFields)
            RevertPropertyOverride(serialized.FindProperty(field));
        RevertMeshOverride(GetComponent<MeshFilter>());
        if (_generatedLodGroup != null)
            foreach (Transform child in transform)
            {
                if (!IsGeneratedLodChild(child)) continue;
                var filter = child.GetComponent<MeshFilter>();
                var original = PrefabUtility.GetCorrespondingObjectFromSource(filter);
                if (original != null && original.sharedMesh != null) RevertMeshOverride(filter);
            }
        // Legitimate filter: the MeshCollider is optional on every grey type.
        if (TryGetComponent<MeshCollider>(out var mc)) RevertMeshOverride(mc);
        return true;
    }

    static void RevertMeshOverride(Component meshHolder)
    {
        using var serialized = new SerializedObject(meshHolder);
        RevertPropertyOverride(serialized.FindProperty("m_Mesh"));
    }

    static void RevertPropertyOverride(SerializedProperty property)
    {
        if (property.prefabOverride)
            PrefabUtility.RevertPropertyOverride(property, InteractionMode.UserAction);
    }

    /// <summary>Render mesh of the last bake — for editor tooling that needs the serialized
    /// reference itself (e.g. the apply guard's orphan sweep keep-set), independent of what the
    /// MeshFilter currently shows.</summary>
    public Mesh BakedRenderMesh => _mesh;

    /// <summary>
    /// Points this prefab stage primitive's mesh references (baked render/collider fields,
    /// MeshFilter, MeshCollider) back at the meshes the prefab file holds, taken from
    /// <paramref name="source"/>, the same primitive on the prefab asset. Prefab Mode loads the
    /// prefab's Mesh sub-assets as stage-owned copies, and a stage save writes references to those
    /// copies as null. Only non-persistent references are replaced, so a mesh baked in this stage
    /// session (already embedded) is kept. Does not dirty the stage.
    /// </summary>
    public void RelinkStageMeshes(GreyPrimitive source)
    {
        _mesh = PersistentCounterpart(_mesh, source._mesh);
        _colliderMesh = PersistentCounterpart(_colliderMesh, source._colliderMesh);

        var mf = GetComponent<MeshFilter>();
        var filterMesh = PersistentCounterpart(mf.sharedMesh, source.GetComponent<MeshFilter>().sharedMesh);
        if (filterMesh != mf.sharedMesh) mf.sharedMesh = filterMesh;

        // Legitimate filter: the MeshCollider is optional on every grey type.
        if (TryGetComponent<MeshCollider>(out var mc))
        {
            var colliderMesh = PersistentCounterpart(mc.sharedMesh, source.GetComponent<MeshCollider>().sharedMesh);
            if (colliderMesh != mc.sharedMesh) mc.sharedMesh = colliderMesh;
        }
    }

    static Mesh PersistentCounterpart(Mesh stageMesh, Mesh assetMesh) =>
        stageMesh != null && !EditorUtility.IsPersistent(stageMesh) && assetMesh != null && EditorUtility.IsPersistent(assetMesh)
            ? assetMesh
            : stageMesh;
}
#endif

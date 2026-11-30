using System.Collections.Generic;
using UnityEngine;
#if UNITY_EDITOR
using UnityEditor;
using UnityEditor.SceneManagement;
#endif

/// <summary>
/// Planar UV projection mode for a grey primitive. <see cref="None"/> keeps each type's own UVs
/// (per-face for Greybox, grid for the others). Any other value replaces the baked UVs with a flat
/// projection onto the plane whose normal is the named axis, normalized to fill 0–1 across the
/// object's bounding box on that plane. "Local" projects in the object's local space; "Global" in
/// world space (computed at bake time, so it doesn't follow later moves until the next rebake).
/// </summary>
public enum PlanarUvProjection
{
    None = 0,
    XLocal,
    YLocal,
    ZLocal,
    XGlobal,
    YGlobal,
    ZGlobal,
}

/// <summary>
/// Whether a grey primitive's rebuild sets <c>MeshCollider.convex</c>. On sets it from the shape on
/// every rebuild; Off never writes the flag, so it stays as set on the MeshCollider.
/// </summary>
public enum GreyAutoConvexMode
{
    UseEditoolsSetting = 0,
    On,
    Off,
}

/// <summary>One Boolean cut of a grey primitive: an Operator subtracted from it, and the material of the faces it carves.</summary>
[System.Serializable]
public sealed class GreyBooleanCut
{
    [SerializeField]
    [Tooltip("The Grey object subtracted from this one. It stops rendering while it cuts.")]
    GreyPrimitive _operator;

    [SerializeField]
    [Tooltip("Optional material for the faces this Operator carves out. Empty = those faces keep the " +
             "object's first material. Assigned = the object gets one more material slot holding it.")]
    Material _cutMaterial;

    public GreyPrimitive Operator { get => _operator; set => _operator = value; }
    public Material CutMaterial { get => _cutMaterial; set => _cutMaterial = value; }
}

/// <summary>
/// Base class for grey primitives. Owns the serialized mesh and exposes <see cref="RebuildMesh"/>;
/// rebuilds run only when explicitly triggered — inspector change-check, scene tools, undo/redo,
/// the "Rebuild Mesh" button, <see cref="Reset"/>, or the split of a freshly duplicated or pasted
/// copy off its source's scene-embedded meshes (SplitSharedSceneEmbeddedMeshes, driven by
/// GreyboxSeamVisibility from the hierarchy-creation change event). Nothing rebuilds on load,
/// domain reload, or any other Unity callback.
///
/// Mesh persistence: a primitive on a plain scene object keeps its meshes scene-embedded (serialized
/// into the scene file). A primitive baked inside a prefab (prefab stage, or directly on the asset)
/// embeds its meshes inside the prefab file itself, as sub-assets — no external mesh files; the
/// prefab and its instances reference that embedded bake. Prefab Mode loads those sub-assets as
/// stage-owned copies; GreyPrimitiveSaveHook points the stage back at the file's meshes when it
/// opens, so a stage save keeps them. Rebaking a prefab instance in a scene
/// never touches the prefab: the bake forks to a fresh scene-embedded mesh and the changed
/// references serialize as regular prefab instance overrides — revert restores the prefab's bake,
/// and applying the overrides re-bakes the prefab (see GreyPrimitiveApplyGuard).
/// </summary>
[RequireComponent(typeof(MeshFilter), typeof(MeshRenderer))]
public abstract class GreyPrimitive : MonoBehaviour
{
    [SerializeField]
    [Tooltip("Coefficient applied to the GreyPrimitiveManager's vertex density. " +
             "1 = use manager density as-is. 0 = disable subdivision on this primitive.")]
    float _subdivisionMultiplier = 1f;

    public float SubdivisionMultiplier
    {
        get => _subdivisionMultiplier;
        set => _subdivisionMultiplier = value;
    }

    // ─── Planar UV ───────────────────────────────────────────────

    [SerializeField]
    [Tooltip("Replace the baked UVs with a flat projection onto a plane. None keeps this type's own " +
             "UVs. The axis names the plane normal; Local projects in object space, Global in world " +
             "space (baked once — rebuild to refresh after moving). The projection is normalized to " +
             "fill 0–1 across the object's bounding box on that plane (the box is padded 1% per side " +
             "to avoid edge tiling). On a Greybox the UV tile scale further multiplies the result.")]
    PlanarUvProjection _planarUv = PlanarUvProjection.None;

    public PlanarUvProjection PlanarUv
    {
        get => _planarUv;
        set => _planarUv = value;
    }

    /// <summary>Extra multiplier applied to the normalized planar UVs. 1 for most types; Greybox
    /// overrides it with its UV tile scale so the existing field keeps tiling the projection.</summary>
    protected virtual float PlanarUvMultiplier => 1f;

    // ─── Flip Faces ──────────────────────────────────────────────

    [SerializeField]
    [Tooltip("Flip the mesh inside-out — reverses every triangle's winding and its normals so the " +
             "faces render from the other side. Useful for turning a box into a room. Applied to the " +
             "render mesh and the collider mesh on each rebuild.")]
    bool _flipFaces;

    public bool FlipFaces
    {
        get => _flipFaces;
        set => _flipFaces = value;
    }

    // ─── Auto Convex ─────────────────────────────────────────────

    [SerializeField]
    [Tooltip("Whether a rebuild sets Convex on this object's MeshCollider. On: Convex is enabled only " +
             "for a Greybox with at least 2 visible faces, Flip Faces off, no Boolean, and corners forming " +
             "a convex shape; every other shape gets Convex disabled. Off: the rebuild leaves Convex as set on " +
             "the MeshCollider. Use Editools Setting follows Editools Settings > Grey Primitives > " +
             "Auto Convex. Trigger colliders are never changed.")]
    GreyAutoConvexMode _autoConvex = GreyAutoConvexMode.UseEditoolsSetting;

    public GreyAutoConvexMode AutoConvex
    {
        get => _autoConvex;
        set => _autoConvex = value;
    }

    /// <summary>Auto convex state of primitives set to <see cref="GreyAutoConvexMode.UseEditoolsSetting"/>. Set from Editools Settings.</summary>
    public static bool AutoConvexDefault { get; set; } = true;

    /// <summary>
    /// True when the convex hull of the collider mesh stays inside the shape, behind its faces, so a
    /// convex MeshCollider covers no space in front of a face.
    /// </summary>
    protected virtual bool ConvexHullStaysInsideShape => false;

    bool AutoConvexEnabled => _autoConvex == GreyAutoConvexMode.On
        || (_autoConvex == GreyAutoConvexMode.UseEditoolsSetting && AutoConvexDefault);

    bool ShouldColliderBeConvex()
    {
#if UNITY_EDITOR
        // A convex collider cooks its hull on every mesh assignment; the drag-end rebuild decides.
        if (s_deferPersist) return false;
#endif
        return !_flipFaces && _booleanOperator == null && !HasBooleanCuts && GreyGeometry.Owner(this) == null
            && ConvexHullStaysInsideShape;
    }

    // ─── Boolean ─────────────────────────────────────────────────
    // Optional CSG subtraction, in place: the primitive keeps its object and shows its own shape minus
    // every Operator of its cuts, in order (see GreyBooleanBake / GreyBooleanOrchestrator). Lives on the
    // base so any grey type, including a GreyBooleanResult, can be cut.

    [SerializeField, HideInInspector]
    [Tooltip("The Operators subtracted from this object, in order, each with the material of the faces it carves. " +
             "While the list is not empty the object shows the cut mesh. Edited by the Boolean controls.")]
    List<GreyBooleanCut> _booleanCuts = new List<GreyBooleanCut>();

    public IReadOnlyList<GreyBooleanCut> BooleanCuts => _booleanCuts;

    /// <summary>True when this primitive shows its shape cut by Operators of its own.</summary>
    public bool HasBooleanCuts => _booleanCuts.Count > 0;

    /// <summary>True when <paramref name="op"/> is the Operator of one of this primitive's cuts.</summary>
    public bool HasBooleanOperator(GreyPrimitive op)
    {
        // Legitimate filter: a cut whose Operator was deleted matches no primitive.
        if (op == null) return false;
        foreach (var cut in _booleanCuts)
            if (cut.Operator == op) return true;
        return false;
    }

    /// <summary>Appends the Operator of every cut, in order. A deleted Operator is appended as null.</summary>
    public void GetBooleanOperators(List<GreyPrimitive> operators)
    {
        foreach (var cut in _booleanCuts) operators.Add(cut.Operator);
    }

    /// <summary>Adds a cut after the existing ones. The caller rebuilds the mesh.</summary>
    public void AddBooleanCut(GreyPrimitive op, Material cutMaterial)
    {
        _booleanCuts.Add(new GreyBooleanCut { Operator = op, CutMaterial = cutMaterial });
        InvalidateBooleanBake();
    }

    /// <summary>Removes the cut at <paramref name="index"/>. The caller rebuilds the mesh.</summary>
    public void RemoveBooleanCutAt(int index)
    {
        _booleanCuts.RemoveAt(index);
        InvalidateBooleanBake();
    }

    /// <summary>Removes every cut. The caller rebuilds the mesh.</summary>
    public void ClearBooleanCuts()
    {
        _booleanCuts.Clear();
        InvalidateBooleanBake();
    }

    void InvalidateBooleanBake()
    {
#if UNITY_EDITOR
        _booleanBake?.Invalidate();
#endif
    }

    // Booleans made before primitives were cut in place: this primitive is the Subject, the reference is
    // the Operator, and a baked 'Boolean Result' parent holds Subject−Operator (see GreyBooleanResult).
    // Read and kept up to date for those; new cuts use the list above.

    [SerializeField]
    [Tooltip("Optional Operator to subtract from this object. Drag any Grey object here (or use Pick). " +
             "When set, this object and the Operator stop rendering and a parent 'Boolean Result' mesh " +
             "is baked as Subject minus Operator, inheriting this object's material, shadow/static " +
             "settings, and (for a Greybox) per-face visibility. Clear it to restore normal rendering.")]
    GreyPrimitive _booleanOperator;

    public GreyPrimitive BooleanOperator => _booleanOperator;

    [SerializeField]
    [Tooltip("Optional material for the faces the Operator carves out. Shown only while an Operator is " +
             "set. Empty = the whole result keeps one material slot, as before. Assign one and the " +
             "Boolean Result gets a second material slot holding it, applied to the cut faces only; " +
             "clear it to drop back to a single slot.")]
    Material _booleanCutMaterial;

    public Material BooleanCutMaterial => _booleanCutMaterial;

    [SerializeField, HideInInspector]
    [Tooltip("The compound or Boolean that owns this geometry input. Organizational folders do not own geometry.")]
    GreyPrimitive _geometryOwner;

    public GreyPrimitive GeometryOwner { get => _geometryOwner; set => _geometryOwner = value; }

    // ─── Mesh ───────────────────────────────────────────────────

    [SerializeField, HideInInspector]
    Mesh _mesh;
    [SerializeField, HideInInspector]
    int _meshOwnerId;
    protected Mesh SharedMesh => _mesh;

    // GUID of the prefab asset the baked meshes are embedded in as sub-assets; empty when the meshes
    // are scene-embedded (plain scene object). When set, the owner-id fields are meaningless — the
    // asset itself is the identity, valid on the prefab and on every instance of it.
    [SerializeField, HideInInspector]
    string _meshOwnerGuid;

    // Unsubdivided twin of the render mesh, for collision. Same shape, far fewer triangles — owned and
    // serialized exactly like _mesh. Baked by re-running GenerateMesh with subdivision suppressed.
    [SerializeField, HideInInspector]
    Mesh _colliderMesh;
    [SerializeField, HideInInspector]
    int _colliderMeshOwnerId;
    public Mesh ColliderMesh => _colliderMesh;

    /// <summary>True when this primitive bakes a separate unsubdivided collider mesh: its type always does
    /// (Greybox, compound, Boolean Result), or it is cut by Operators. False means the MeshCollider just
    /// uses the render mesh (an uncut Greypipe or Greyroad).</summary>
    public bool UsesColliderMesh => AlwaysBakesColliderMesh || HasBooleanCuts;

    /// <summary>True for types that bake a collider mesh whether they are cut or not.</summary>
    protected virtual bool AlwaysBakesColliderMesh => false;

    // When true, ComputeEffectiveDensity returns 0 so GenerateMesh produces the minimal (collision) form.
    [System.NonSerialized] bool _suppressSubdivision;
    protected internal bool SubdivisionSuppressed => _suppressSubdivision;

#if UNITY_EDITOR
    [System.NonSerialized] bool _meshIsLive;
    public bool MeshIsLive => _meshIsLive;

    /// <summary>Called by the save hook after a scene/prefab save. Writes the prefab the meshes
    /// are embedded in if they're dirty — a scene save doesn't touch the prefab file (a prefab
    /// stage save does, making this a no-op there). Scene-embedded meshes are persisted by the
    /// scene save, so they need nothing here.</summary>
    public void NotifyMeshSaved()
    {
        if (!string.IsNullOrEmpty(_meshOwnerGuid) && _mesh != null)
            AssetDatabase.SaveAssetIfDirty(_mesh);
        _meshIsLive = false;
    }

    /// <summary>
    /// Drops a stale collider twin from a type that reuses the render mesh for collision
    /// (<see cref="UsesColliderMesh"/> == false, e.g. Greypipe, Greyroad). Such a twin only exists
    /// as leftover serialized data from an older bake; nothing rebuilds or references it, so it's
    /// dead weight in the scene/prefab. Called pre-save by the save hook. No-op for collider-mesh
    /// types and when the field is already clear. Returns true when it cleared something.
    /// A scene-embedded twin is dropped just by nulling the reference (the save won't serialize an
    /// unreferenced object); a twin embedded as this primitive's own prefab sub-asset is also
    /// removed from the asset, guarded so a mesh a sibling still shares is never yanked.
    /// On a prefab instance, a twin still embedded in an asset is the prefab's state, not this
    /// instance's — the prefab's own save clears it; nulling it here would only spam an override.
    /// </summary>
    public bool ClearStaleColliderMesh()
    {
        if (UsesColliderMesh) return false;
        if (_colliderMesh == null && _colliderMeshOwnerId == 0) return false;

        if (_colliderMesh != null && AssetDatabase.Contains(_colliderMesh)
            && PrefabUtility.GetCorrespondingObjectFromSource(this) != null)
            return false;

        if (_colliderMesh != null
            && _colliderMesh.name == $"{GetType().Name} Collider"
            && AssetDatabase.Contains(_colliderMesh)
            && AssetDatabase.GetAssetPath(_colliderMesh) == GetContainingPrefabPath()
            && !MeshSharedWithinContainer())
        {
            AssetDatabase.RemoveObjectFromAsset(_colliderMesh);
        }

        _colliderMesh = null;
        _colliderMeshOwnerId = 0;
        return true;
    }

    protected virtual void Reset()
    {
        ResetToDefaults();
        RebuildMesh();
    }
#endif

    // ─── Public API ──────────────────────────────────────────────

    public void RebuildMesh()
    {
#if UNITY_EDITOR
        _meshIsLive = true;
#else
        // Operators are subtracted in the editor only; the serialized mesh is the cut one and stays.
        if (HasBooleanCuts) return;
#endif
        OnBeforeRebuild();

#if UNITY_EDITOR
        // A primitive with Operators re-cuts on every rebuild, too slow for each event of an edit drag.
        // The scheduler takes the request and rebuilds the primitive later; only the mesh waits, and the
        // scope's closing pass rebuilds it in any case.
        if (s_deferPersist && HasBooleanCuts && CutBakeScheduler != null && CutBakeScheduler(this))
            s_deferredPersist.Add(this);
        else
#endif
            BakeMeshes();

        OnAfterRebuild();
#if UNITY_EDITOR
        Rebuilt?.Invoke(this);
#endif
    }

    void BakeMeshes()
    {
#if UNITY_EDITOR
        // During an interactive tool drag, regenerate the live mesh only — all AssetDatabase / prefab
        // persistence is deferred to drag end (see BeginDeferredPersist) so dragging a face doesn't
        // trigger a synchronous prefab reimport on every tick.
        if (s_deferPersist)
        {
            EnsureLiveMeshTargets();
            s_deferredPersist.Add(this);
        }
        else
        {
            PrepareBakeTargets();
        }
#else
        EnsureMesh();
#endif
        GenerateShownMesh(_mesh);
        _mesh.RecalculateBounds();
        ApplyPlanarUv(_mesh);
        ApplyFaceFlip(_mesh);

        // A primitive that bakes a collider mesh (see UsesColliderMesh) generates an unsubdivided twin
        // from the same inputs and feeds it to the MeshCollider. Others just point the collider at the
        // render mesh — no separate bake.
        Mesh colliderMesh = _mesh;
        if (UsesColliderMesh)
        {
#if !UNITY_EDITOR
            EnsureColliderMesh();
#endif
            _suppressSubdivision = true;
            GenerateShownMesh(_colliderMesh);
            _suppressSubdivision = false;
            _colliderMesh.RecalculateBounds();
            ApplyFaceFlip(_colliderMesh);
            StripToCollisionData(_colliderMesh);
            colliderMesh = _colliderMesh;
        }

        var mf = GetComponent<MeshFilter>();
        if (mf != null) mf.sharedMesh = _mesh;

        var mc = GetComponent<MeshCollider>();
        if (mc != null) AssignColliderMesh(mc, colliderMesh);

#if UNITY_EDITOR
        if (!s_deferPersist) PersistBakedMeshes();
#endif
    }

    /// <summary>Writes the mesh this primitive shows: its own shape, or that shape cut by its Operators.</summary>
    void GenerateShownMesh(Mesh mesh)
    {
#if UNITY_EDITOR
        if (HasBooleanCuts)
        {
            BooleanBake.GenerateMesh(mesh);
            return;
        }
#endif
        GenerateMesh(mesh);
    }

#if UNITY_EDITOR
    /// <summary>Injects the (freshly baked) collider mesh into a MeshCollider on this object — the
    /// "Set Collider" button, for when a collider is added manually after the mesh was built.</summary>
    public void ApplyColliderMesh()
    {
        bool assetBacked = !string.IsNullOrEmpty(_meshOwnerGuid);
        if (_colliderMesh == null || (!assetBacked && !OwnsSceneEmbeddedMesh(_colliderMesh, _colliderMeshOwnerId)))
            RebuildMesh();

        var mc = GetComponent<MeshCollider>();
        if (mc == null)
        {
            Debug.LogError($"[Greybox] '{name}' has no MeshCollider to set — add one first.");
            return;
        }
        AssignColliderMesh(mc, _colliderMesh);
    }
#endif

    /// <summary>Sets the MeshCollider's mesh and, when Auto Convex applies, its Convex flag.</summary>
    void AssignColliderMesh(MeshCollider mc, Mesh colliderMesh)
    {
        // A trigger MeshCollider must stay convex, and it blocks nothing.
        bool autoConvex = AutoConvexEnabled && !mc.isTrigger;
        bool convex = autoConvex && ShouldColliderBeConvex();
        // Cleared before the assignment so a hull is not cooked for a mesh that must not have one.
        if (autoConvex && !convex) mc.convex = false;
        mc.sharedMesh = colliderMesh;
        if (convex) mc.convex = true;
    }

    // ─── Subdivision ─────────────────────────────────────────────

    protected internal float ComputeEffectiveDensity()
    {
        if (_suppressSubdivision) return 0f;
        float multiplier = Mathf.Max(0f, _subdivisionMultiplier);
#if UNITY_EDITOR
        // Heavy types are meshed without subdivision during an edit drag; the drag-end rebuild restores
        // it. Zero, not a small density: the Boolean mesher merges outline corners closer than half
        // a grid cell, so a very coarse grid bends cuts, while zero keeps the exact outline.
        if (IsDraftBake) return 0f;
#endif
        if (multiplier == 0f) return 0f;
        var manager = GetComponentInParent<GreyPrimitiveManager>();
        float density = manager != null ? manager.VertexDensity : 0f;
        return density * multiplier;
    }

    /// <summary>
    /// Cells along a surface of <paramref name="worldLength"/> (world units): one per unit at density 1,
    /// one cell at least. A density of 0 leaves the surface undivided.
    /// </summary>
    protected internal static int Segments(float worldLength, float density) =>
        density > 0f ? Mathf.Max(1, Mathf.RoundToInt(worldLength * density)) : 1;

    // ─── Planar UV ───────────────────────────────────────────────

    /// <summary>
    /// When <see cref="_planarUv"/> is set, overwrites the mesh's UV0 with a flat projection onto the
    /// plane whose normal is the chosen axis, in local or world space. The two in-plane components map
    /// to (u, v), normalized so the object's bounding box on that plane fills 0–1 — with the box padded
    /// 1% on each side so the texture never tiles right at the edges. <see cref="PlanarUvMultiplier"/>
    /// scales the result (Greybox feeds its UV tile scale through it). No-op when set to None.
    /// </summary>
    void ApplyPlanarUv(Mesh mesh)
    {
        if (_planarUv == PlanarUvProjection.None) return;

        int code  = (int)_planarUv - 1; // 0..5
        int axis   = code % 3;          // 0=X, 1=Y, 2=Z plane normal
        bool world = code >= 3;         // Local (0..2) vs Global (3..5)
        int uComp  = (axis + 1) % 3;    // the two in-plane components
        int vComp  = (axis + 2) % 3;

        var verts = mesh.vertices;
        int n = verts.Length;
        if (n == 0) return;

        // Project each vertex into the chosen space and find the plane-space bounds in one pass.
        var planar = new Vector2[n];
        float uMin = float.MaxValue, uMax = float.MinValue;
        float vMin = float.MaxValue, vMax = float.MinValue;
        for (int i = 0; i < n; i++)
        {
            Vector3 p = world ? transform.TransformPoint(verts[i]) : verts[i];
            float u = p[uComp];
            float v = p[vComp];
            planar[i] = new Vector2(u, v);
            if (u < uMin) uMin = u; if (u > uMax) uMax = u;
            if (v < vMin) vMin = v; if (v > vMax) vMax = v;
        }

        // Pad the box 1% per side, then normalize so the projection fills 0–1 across it.
        float uPad = (uMax - uMin) * 0.01f;
        float vPad = (vMax - vMin) * 0.01f;
        uMin -= uPad; uMax += uPad;
        vMin -= vPad; vMax += vPad;

        float uRange = uMax - uMin;
        float vRange = vMax - vMin;
        float uInv = uRange > 1e-6f ? 1f / uRange : 0f;
        float vInv = vRange > 1e-6f ? 1f / vRange : 0f;
        float mult = PlanarUvMultiplier;

        var uvs = new Vector2[n];
        for (int i = 0; i < n; i++)
            uvs[i] = new Vector2((planar[i].x - uMin) * uInv * mult,
                                 (planar[i].y - vMin) * vInv * mult);

        mesh.uv = uvs;
    }

    // ─── Flip Faces ──────────────────────────────────────────────

    /// <summary>
    /// When <see cref="_flipFaces"/> is set, turns the mesh inside-out: reverses each triangle's
    /// winding (per submesh) and negates every normal, so the surface renders from the opposite side.
    /// No-op when off.
    /// </summary>
    void ApplyFaceFlip(Mesh mesh)
    {
        if (!_flipFaces) return;

        for (int sm = 0; sm < mesh.subMeshCount; sm++)
        {
            var tris = mesh.GetTriangles(sm);
            for (int i = 0; i < tris.Length; i += 3)
                (tris[i + 1], tris[i + 2]) = (tris[i + 2], tris[i + 1]);
            mesh.SetTriangles(tris, sm);
        }

        var normals = mesh.normals;
        for (int i = 0; i < normals.Length; i++)
            normals[i] = -normals[i];
        mesh.normals = normals;
    }

    // ─── Collider data ───────────────────────────────────────────

    /// <summary>
    /// Reduces a collider mesh to the data a MeshCollider reads: positions and one triangle list.
    /// Normals, UVs and submesh slots are dropped, and vertices at the same position share one index.
    /// </summary>
    static void StripToCollisionData(Mesh mesh)
    {
        var verts = mesh.vertices;
        var remap = new int[verts.Length];
        using var weldedScope = UnityEngine.Pool.ListPool<Vector3>.Get(out var welded);
        using var indexScope = UnityEngine.Pool.DictionaryPool<Vector3, int>.Get(out var indexOfPosition);
        for (int i = 0; i < verts.Length; i++)
        {
            if (!indexOfPosition.TryGetValue(verts[i], out int index))
            {
                index = welded.Count;
                indexOfPosition.Add(verts[i], index);
                welded.Add(verts[i]);
            }
            remap[i] = index;
        }

        using var trisScope = UnityEngine.Pool.ListPool<int>.Get(out var tris);
        using var subMeshScope = UnityEngine.Pool.ListPool<int>.Get(out var subMeshTris);
        for (int sm = 0; sm < mesh.subMeshCount; sm++)
        {
            mesh.GetTriangles(subMeshTris, sm);
            foreach (int vi in subMeshTris) tris.Add(remap[vi]);
        }

        // Clear(false) drops the vertex layout too, so no empty normal/UV channels stay serialized.
        mesh.Clear(false);
        mesh.indexFormat = welded.Count > 65535
            ? UnityEngine.Rendering.IndexFormat.UInt32
            : UnityEngine.Rendering.IndexFormat.UInt16;
        mesh.SetVertices(welded);
        mesh.subMeshCount = 1;
        mesh.SetTriangles(tris, 0);
    }

    // ─── Abstract ────────────────────────────────────────────────

    protected abstract void GenerateMesh(Mesh mesh);
    protected abstract void ResetToDefaults();

    protected virtual void OnBeforeRebuild() { }

    /// <summary>Runs after every <see cref="RebuildMesh"/>. Override to rebuild primitives derived from this one.</summary>
    protected virtual void OnAfterRebuild() { }

    // ─── Mesh lifecycle (player build) ───────────────────────────
    // In the editor PrepareBakeTargets supersedes these. An asset-backed mesh (prefab-owned bake) is
    // never replaced here — the asset is the identity, valid on any instance regardless of ids.

    void EnsureMesh()
    {
        if (_mesh != null && (!string.IsNullOrEmpty(_meshOwnerGuid) || _meshOwnerId == GetInstanceID()))
            return;
        _mesh = new Mesh { name = $"{GetType().Name} Mesh" };
        _meshOwnerId = GetInstanceID();
    }

    void EnsureColliderMesh()
    {
        if (_colliderMesh != null && (!string.IsNullOrEmpty(_meshOwnerGuid) || _colliderMeshOwnerId == GetInstanceID()))
            return;
        _colliderMesh = new Mesh { name = $"{GetType().Name} Collider" };
        _colliderMeshOwnerId = GetInstanceID();
    }

#if UNITY_EDITOR
    // ─── Interactive-drag persistence deferral (editor) ──────────
    // While an editor tool is mid-drag, RebuildMesh regenerates the live mesh but skips every
    // AssetDatabase / prefab write — otherwise each tick of the drag fires a synchronous prefab
    // reimport ("Importing…" bar) that interrupts the drag. Touched primitives queue here and bake
    // + persist once when the tool ends the scope.
    static bool s_deferPersist;
    public static bool IsPersistenceDeferred => s_deferPersist;

    /// <summary>
    /// Raised at the end of every <see cref="RebuildMesh"/>, after <see cref="OnAfterRebuild"/>. Editor
    /// code subscribes to follow rebuilds it does not start itself (a ledge rebuilt by its source road).
    /// </summary>
    public static event System.Action<GreyPrimitive> Rebuilt;

    static bool s_flushingDeferredPersist;

    /// <summary>
    /// True while <see cref="EndDeferredPersist"/> rebuilds the primitives touched during the scope. It
    /// rebuilds each of them once, inputs first, so a <see cref="Rebuilt"/> handler must not start more rebuilds.
    /// </summary>
    public static bool IsFlushingDeferredPersist => s_flushingDeferredPersist;

    /// <summary>
    /// When set, types that opt in (<see cref="UsesDraftDensity"/>) are meshed without subdivision
    /// while persistence is deferred, i.e. during an edit drag. Set from Editools Settings.
    /// </summary>
    public static bool DraftWhileDeferred { get; set; } = true;

    /// <summary>True for types too heavy to mesh at full subdivision on every drag event (Boolean Results).</summary>
    protected virtual bool UsesDraftDensity => false;

    /// <summary>
    /// True while this primitive is meshed as a draft: a type that opts in (<see cref="UsesDraftDensity"/>)
    /// or a primitive cut by Operators, during an edit (persistence deferred), with
    /// <see cref="DraftWhileDeferred"/> on.
    /// </summary>
    protected internal bool IsDraftBake => s_deferPersist && (UsesDraftDensity || HasBooleanCuts) && DraftWhileDeferred;

    /// <summary>
    /// Adds the primitives this type is built from (a Boolean Result's inputs, a compound's parts). The
    /// Operators of the primitive's own cuts are not part of it; see <see cref="GetBooleanOperators"/>.
    /// </summary>
    protected virtual void CollectGeometryInputs(List<GreyPrimitive> inputs) { }

    // ─── Boolean bake (editor) ───────────────────────────────────

    [System.NonSerialized] GreyBooleanBake _booleanBake;

    /// <summary>The bake of this primitive's cut solid and mesh. Meaningful while <see cref="IsBooleanSolid"/>.</summary>
    internal GreyBooleanBake BooleanBake => _booleanBake ??= new GreyBooleanBake(this);

    /// <summary>
    /// True when this primitive's solid is a baked cut (a primitive cut by Operators, a Boolean Result):
    /// another Boolean that takes it as an input reads the bake, not the primitive's uncut shape.
    /// </summary>
    internal bool IsBooleanSolid => BooleanLevelCount > 0;

    /// <summary>The primitive whose shape this one's cut levels are subtracted from: itself, or a Boolean Result's Subject.</summary>
    internal virtual GreyPrimitive BooleanBase => this;

    /// <summary>Number of cut levels <see cref="CollectBooleanLevels"/> adds.</summary>
    internal virtual int BooleanLevelCount => _booleanCuts.Count;

    /// <summary>Adds this primitive's own cut levels, in the order they are subtracted.</summary>
    internal virtual void CollectBooleanLevels(List<GreyBooleanBake.Level> levels)
    {
        foreach (var cut in _booleanCuts)
            levels.Add(new GreyBooleanBake.Level { op = cut.Operator, cuts = cut.Operator != null && cut.Operator != this });
    }

    /// <summary>Adds the cut material of each of this primitive's own cut levels, in the same order.</summary>
    internal virtual void CollectOwnCutMaterials(List<Material> materials)
    {
        foreach (var cut in _booleanCuts) materials.Add(cut.CutMaterial);
    }

    /// <summary>The cut material of every cut level in this primitive's solid, innermost first.</summary>
    public List<Material> CollectCutMaterials() => BooleanBake.CollectCutMaterials();

    /// <summary>Writes this primitive's own uncut shape, for a bake that cuts it in place.</summary>
    internal void GenerateOwnShape(Mesh mesh) => GenerateMesh(mesh);

    /// <summary>
    /// Decides whether the mesh of a primitive cut by Operators waits when it is rebuilt during an edit
    /// (persistence deferred). Returns true when it takes the request: the caller skips the mesh, and the
    /// scheduler rebuilds the primitive later. Set by the editor code that coalesces Boolean rebuilds.
    /// </summary>
    public static System.Func<GreyPrimitive, bool> CutBakeScheduler { get; set; }

    // ─── Curved Boolean input (editor bake) ──────────────────────

    /// <summary>
    /// True for a curved type (Greyroad, Greypipe). A Boolean builds such an input's solid from its rings
    /// with <see cref="AddSolidPatches"/> instead of reading its render mesh, which may be open.
    /// </summary>
    internal virtual bool HasSolidPatches => false;

    /// <summary>The <see cref="CsgSourcePatch.surface"/> ids of one input are below this.</summary>
    internal const int MaxSolidSurfaces = 8;

    /// <summary>
    /// Adds the primitive's closed solid in local space, for a Boolean bake: every face, whether it is
    /// rendered or not (a hidden face is marked, not left out). The ring steps near one of the
    /// <paramref name="regions"/> (bounds in the space <paramref name="toRegion"/> maps local points into;
    /// null = the whole primitive) go to <paramref name="inside"/> as strips of quads, closed off by
    /// internal caps: the Boolean cuts those and rebuilds each strip's surface. The other steps go to
    /// <paramref name="outside"/> as the render mesh's own triangles when given, else are left out.
    /// A <paramref name="draft"/> keeps only the rings and sides the shape needs, for a bake repeated on
    /// every event of an edit drag. A <paramref name="ringSpacing"/> (world units; 0 = the primitive's own
    /// rings) asks for rings spaced evenly at about that distance, for a cutter whose own rings nobody sees.
    /// </summary>
    internal virtual void AddSolidPatches(Matrix4x4 toRegion, List<Bounds> regions, bool draft, float ringSpacing,
        List<CsgSourcePatch> inside, List<CsgSourcePatch> outside) { }

    /// <summary>
    /// Bounds of the primitive's solid in the space <paramref name="toSpace"/> maps local points into.
    /// False when it has no solid.
    /// </summary>
    internal virtual bool TryGetSolidBounds(Matrix4x4 toSpace, out Bounds bounds)
    {
        bounds = default;
        return false;
    }

    /// <summary>
    /// The ring steps whose bounds touch one of the regions, plus one step on each side so the internal
    /// caps stay clear of whatever fills the regions. <paramref name="ringBounds"/> holds the bounds of
    /// every ring, in the regions' space.
    /// </summary>
    protected static bool[] StepsNearRegions(Bounds[] ringBounds, List<Bounds> regions)
    {
        int steps = ringBounds.Length - 1;
        var touching = new bool[steps];
        foreach (Bounds given in regions)
        {
            Bounds region = given;
            region.Expand(region.size.magnitude * 0.002f + 0.0004f);
            for (int step = 0; step < steps; step++)
            {
                if (touching[step]) continue;
                Bounds bounds = ringBounds[step];
                bounds.Encapsulate(ringBounds[step + 1]);
                touching[step] = bounds.Intersects(region);
            }
        }
        var near = new bool[steps];
        for (int step = 0; step < steps; step++)
            near[step] = touching[step] || (step > 0 && touching[step - 1]) || (step < steps - 1 && touching[step + 1]);
        return near;
    }
    static readonly System.Collections.Generic.HashSet<GreyPrimitive> s_deferredPersist =
        new System.Collections.Generic.HashSet<GreyPrimitive>();

    /// <summary>Opens a deferral scope: until <see cref="EndDeferredPersist"/>, RebuildMesh updates
    /// only the live mesh and skips persistence. Call from an editor tool when an interactive
    /// geometry drag begins.</summary>
    public static void BeginDeferredPersist() => s_deferPersist = true;

    /// <summary>
    /// Raised at the start of <see cref="EndDeferredPersist"/>, before it rebuilds anything. A handler
    /// can still add primitives to that pass with <see cref="QueueDeferredRebuild"/>.
    /// </summary>
    public static event System.Action DeferredPersistEnding;

    /// <summary>Adds a primitive to the ones the current deferral scope rebuilds when it closes.</summary>
    public static void QueueDeferredRebuild(GreyPrimitive primitive) => s_deferredPersist.Add(primitive);

    /// <summary>Closes the deferral scope and bakes + persists every primitive touched during it,
    /// once each. Call when the drag finishes.</summary>
    public static void EndDeferredPersist()
    {
        DeferredPersistEnding?.Invoke();
        s_deferPersist = false;
        var done = new HashSet<GreyPrimitive>();
        s_flushingDeferredPersist = true;
        try
        {
            foreach (var gp in s_deferredPersist) RebuildDeferred(gp, done);
        }
        finally
        {
            s_flushingDeferredPersist = false;
            s_deferredPersist.Clear();
        }
    }

    // Inputs first: a compound combines its parts' finished meshes and a Boolean Result reads its
    // inputs' finished solids, so either one rebuilt before an input keeps that input's drag-time state.
    static void RebuildDeferred(GreyPrimitive gp, HashSet<GreyPrimitive> done)
    {
        // Deleted during the drag, or already rebuilt (which also ends a reference cycle).
        if (gp == null || !done.Add(gp)) return;
        var inputs = new List<GreyPrimitive>();
        gp.CollectGeometryInputs(inputs);
        gp.GetBooleanOperators(inputs);
        foreach (var input in inputs)
            if (input != null && s_deferredPersist.Contains(input)) RebuildDeferred(input, done);
        gp.RebuildMesh();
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
    string GetContainingPrefabPath()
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
        { nameof(_mesh), nameof(_colliderMesh), nameof(_meshOwnerId), nameof(_colliderMeshOwnerId), nameof(_meshOwnerGuid) };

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
#endif
}

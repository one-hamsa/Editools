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
public abstract partial class GreyPrimitive : MonoBehaviour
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

    /// <summary>
    /// Makes <paramref name="replacement"/> the Operator of every cut that uses <paramref name="previous"/>.
    /// The caller rebuilds the mesh.
    /// </summary>
    public void ReplaceBooleanOperator(GreyPrimitive previous, GreyPrimitive replacement)
    {
        foreach (var cut in _booleanCuts)
            if (cut.Operator == previous) cut.Operator = replacement;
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
    /// Drops a collider twin nothing uses, so it is not saved. Called pre-save by the save hook. Either
    /// the type reuses the render mesh for collision (<see cref="UsesColliderMesh"/> == false, e.g.
    /// Greypipe, Greyroad) and the twin is left over from an older bake, or the twin of a plain scene
    /// object has no reader (<see cref="HasUnreadSceneColliderMesh"/>); the next rebuild bakes that one
    /// again. No-op when the field is already clear. Returns true when it cleared something.
    /// A scene-embedded twin is dropped just by nulling the reference (the save won't serialize an
    /// unreferenced object); a twin embedded as this primitive's own prefab sub-asset is also
    /// removed from the asset, guarded so a mesh a sibling still shares is never yanked.
    /// On a prefab instance, a twin still embedded in an asset is the prefab's state, not this
    /// instance's — the prefab's own save clears it; nulling it here would only spam an override.
    /// </summary>
    public bool ClearStaleColliderMesh()
    {
        if (_colliderMesh == null && _colliderMeshOwnerId == 0) return false;
        if (UsesColliderMesh && !HasUnreadSceneColliderMesh()) return false;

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

    // The readers of a twin are this object's MeshCollider and the compound this primitive is a part of.
    // Prefab bakes and prefab instances keep theirs: PrefabAssetBakeIsValid requires it in the asset, and
    // clearing it on an instance would add an override.
    bool HasUnreadSceneColliderMesh() =>
        !TryGetComponent<MeshCollider>(out _)
        && GreyGeometry.Owner(this) is not GreyboxCompound
        && !PrefabUtility.IsPartOfPrefabInstance(this)
        && GetContainingPrefabPath() == null;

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
        GreyBakeLog.Record(this, IsDraftBake, !s_deferPersist);
#else
        EnsureMesh();
#endif
#if !UNITY_EDITOR
        if (UsesColliderMesh) EnsureColliderMesh();
#endif
        // A primitive without a collider mesh points the MeshCollider at the render mesh.
        Mesh colliderMesh = GenerateBakedMeshes(_mesh, _colliderMesh) ? _colliderMesh : _mesh;

        var mf = GetComponent<MeshFilter>();
        if (mf != null) mf.sharedMesh = _mesh;

        var mc = GetComponent<MeshCollider>();
        if (mc != null) AssignColliderMesh(mc, colliderMesh);

#if UNITY_EDITOR
        if (!s_deferPersist) PersistBakedMeshes();
#endif
    }

    /// <summary>
    /// Writes what a rebuild bakes: the shown shape with planar UVs and face flip into
    /// <paramref name="renderMesh"/> and, for a primitive that bakes one (<see cref="UsesColliderMesh"/>),
    /// its unsubdivided collision twin into <paramref name="colliderMesh"/>. Returns
    /// <see cref="UsesColliderMesh"/>.
    /// </summary>
    bool GenerateBakedMeshes(Mesh renderMesh, Mesh colliderMesh)
    {
        GenerateRenderMesh(renderMesh);
        if (!UsesColliderMesh) return false;

        _suppressSubdivision = true;
        GenerateShownMesh(colliderMesh);
        _suppressSubdivision = false;
        colliderMesh.RecalculateBounds();
        ApplyFaceFlip(colliderMesh);
        StripToCollisionData(colliderMesh);
        return true;
    }

    void GenerateRenderMesh(Mesh mesh)
    {
        GenerateShownMesh(mesh);
        mesh.RecalculateBounds();
        ApplyPlanarUv(mesh);
        ApplyFaceFlip(mesh);
    }

#if UNITY_EDITOR
    // A ledge samples its source road, and a cut samples its inputs. All use the same level
    // for this synchronous mesh generation, without changing any of their authored settings.
    protected static GreyPrimitiveManager.LodLevel? BakingLod { get; private set; }

    /// <summary>Generates a lower render level from the current inputs after the primary bake.</summary>
    public void GenerateLodMesh(Mesh target, GreyPrimitiveManager.LodLevel level)
    {
        if (target == null || target == _mesh || target == _colliderMesh)
        {
            Debug.LogError($"[GreyPrimitive] '{name}' needs a separate target mesh for its LOD.", this);
            return;
        }

        var previous = BakingLod;
        BakingLod = level;
        try
        {
            target.Clear(false);
            GenerateRenderMesh(target);
        }
        finally
        {
            BakingLod = previous;
        }
    }

    /// <summary>
    /// Generates what <see cref="RebuildMesh"/> would bake into the given meshes. The primitive's own
    /// meshes, MeshFilter and MeshCollider are not touched and nothing is persisted. Returns whether
    /// <paramref name="colliderMesh"/> was written.
    /// </summary>
    internal bool GenerateMeshesInto(Mesh renderMesh, Mesh colliderMesh)
    {
        OnBeforeRebuild();
        return GenerateBakedMeshes(renderMesh, colliderMesh);
    }
#endif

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
        float density = ComputeSourceDensity();
#if UNITY_EDITOR
        if (BakingLod is { } level) density *= level.SubdivisionMultiplier;
#endif
        return density;
    }

    /// <summary>Density before Auto LOD. Pipes and roads apply the level once per axis, including bends.</summary>
    protected float ComputeSourceDensity()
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
        var manager = GetComponentInParent<GreyPrimitiveManager>(includeInactive: true);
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
}

using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

/// <summary>
/// Procedural deformable box primitive. Stores 8 corner positions in local space
/// and rebuilds a mesh from them on demand. Pivot is at center-bottom.
///
/// Corner index encoding matches QuickTransform's box convention:
///   bit0 = X sign (0=negative, 1=positive)
///   bit1 = Y sign (0=bottom,   1=top)
///   bit2 = Z sign (0=negative, 1=positive)
///
/// Default shape: 1x1x1 unit cube, Y range [0,1], XZ range [-0.5, 0.5].
///
/// Adaptive subdivision: a GreyPrimitiveManager anywhere above in the hierarchy
/// supplies a vertex density (verts/meter). Each face scales the box density
/// and uses the world lengths of its edges.
/// Edit-time: rebuilt whenever scale or manager density changes.
/// Runtime: the serialized bake loads as-is — nothing rebuilds.
/// </summary>
public class Greybox : GreyPrimitive
{
    // ─── Corner data ────────────────────────────────────────────

    [SerializeField]
    [Tooltip("8 local-space corner positions. Index bits: bit0=+X, bit1=+Y, bit2=+Z.")]
    Vector3[] _corners = DefaultCorners();

    public Vector3[] Corners => _corners;

    // ─── Face visibility ────────────────────────────────────────

    [SerializeField]
    [Tooltip("6 flags controlling which faces are included in the mesh. " +
             "Toggle via W + middle-click on a face in the Scene View. " +
             "Indices match QuickTransform face convention: 0=+X, 1=-X, 2=+Y, 3=-Y, 4=+Z, 5=-Z.")]
    bool[] _activeFaces = DefaultActiveFaces();

    public bool[] ActiveFaces => _activeFaces;

    [SerializeField, HideInInspector]
    [Tooltip("Scale subdivision density per face. 1 uses the box density. 0 leaves the face undivided.")]
    float[] _faceSubdivisionMultipliers = DefaultFaceSubdivisionMultipliers();

    float[] FaceSubdivisionMultipliers
    {
        get
        {
            if (_faceSubdivisionMultipliers == null || _faceSubdivisionMultipliers.Length != 6)
                _faceSubdivisionMultipliers = DefaultFaceSubdivisionMultipliers();
            return _faceSubdivisionMultipliers;
        }
    }

    public float GetFaceSubdivisionMultiplier(int face) => FaceSubdivisionMultipliers[face];

    public void SetFaceSubdivisionMultiplier(int face, float multiplier)
    {
        if (float.IsFinite(multiplier)) FaceSubdivisionMultipliers[face] = Mathf.Max(0f, multiplier);
    }

    // Signature of the inputs the mesh was last generated from. Not serialized, so an undo
    // restores the corners and face settings around it and the mismatch marks the mesh stale.
    [System.NonSerialized] int _builtInputSignature;
    [System.NonSerialized] bool _hasBuiltInputSignature;

    /// <summary>
    /// True when the mesh was generated in this session from corners and face settings that
    /// differ from the current ones (typically after an undo or redo). False until the first
    /// generation of the session.
    /// </summary>
    public bool MeshIsStale => _hasBuiltInputSignature && _builtInputSignature != ComputeMeshInputSignature();

    int ComputeMeshInputSignature()
    {
        unchecked
        {
            int hash = 17;
            for (int i = 0; i < 8; i++) hash = hash * 31 + _corners[i].GetHashCode();
            for (int face = 0; face < 6; face++)
            {
                hash = hash * 31 + (IsFaceVisible(face) ? 1 : 0);
                hash = hash * 31 + GetFaceSubdivisionMultiplier(face).GetHashCode();
            }
            return hash;
        }
    }

    [System.Serializable]
    struct FaceLink
    {
        public Greybox other;
        public int face;
    }

    [SerializeField, HideInInspector]
    [Tooltip("Faces restored when their welded neighbours are deleted.")]
    List<FaceLink> _faceLinks = new List<FaceLink>();

    public bool IsFaceVisible(int face)
    {
        if (_activeFaces[face]) return true;
        bool orphaned = false;
        foreach (var link in _faceLinks)
        {
            if (link.face != face) continue;
            if (link.other != null) return false;
            orphaned = true;
        }
        return orphaned;
    }

    public bool[] VisibleFaces
    {
        get
        {
            var faces = new bool[6];
            for (int face = 0; face < 6; face++) faces[face] = IsFaceVisible(face);
            return faces;
        }
    }

    public void SetFaceVisible(int face, bool visible)
    {
        _activeFaces[face] = visible;
        _faceLinks.RemoveAll(link => link.face == face && link.other == null);
    }

    bool RememberFaceLink(Greybox other, int[] corners)
    {
        if (other == null || corners == null || corners.Length != 4) return false;
        int mask = 0;
        foreach (int corner in corners) mask |= 1 << corner;
        for (int face = 0; face < 6; face++)
        {
            int faceMask = 0, axisBit = 1 << (face / 2);
            for (int corner = 0; corner < 8; corner++)
                if (((corner & axisBit) != 0) == (face % 2 == 0)) faceMask |= 1 << corner;
            if (mask != faceMask) continue;
            foreach (var link in _faceLinks)
                if (link.other == other && link.face == face) return false;
            _faceLinks.Add(new FaceLink { other = other, face = face });
            return true;
        }
        return false;
    }

    // Preserve both sides of older parent/child welds before either endpoint disappears.
    public bool RememberSeamFaces()
    {
        bool changed = false;
        using var scope = UnityEngine.Pool.ListPool<Seam>.Get(out var seams);
        GetSeams(seams);
        foreach (var seam in seams) changed |= RememberFaceLink(seam.other, seam.corners);
        return changed;
    }


    // ─── UV ─────────────────────────────────────────────────────

    [SerializeField]
    [Tooltip("UV tiling scale. 1 = one texture repeat per meter of world-space face extent. " +
             "Higher values tile the texture more tightly. 0 = the mesh has no UVs, unless a Planar UV " +
             "projection is set (then 0 acts as 1).")]
    float _uvTileScale = 0f;

    public float UvTileScale => _uvTileScale;

    // When a planar UV projection is active (see GreyPrimitive.PlanarUv), the tile scale multiplies
    // the normalized projection — so >1 tiles it — instead of scaling the per-face UVs in GenerateMesh.
    protected override float PlanarUvMultiplier => _uvTileScale == 0f ? 1f : _uvTileScale;

    protected override bool AlwaysBakesColliderMesh => true; // bakes a low-poly collider twin

#if UNITY_EDITOR
    internal override SolidForm OwnSolidForm => SolidForm.Box;

    internal override void GetBoxSolid(out Vector3[] corners, out bool[] visibleFaces, out float uvTileScale,
        out float[] faceSubdivisionMultipliers)
    {
        corners = _corners;
        visibleFaces = VisibleFaces;
        uvTileScale = _uvTileScale;
        faceSubdivisionMultipliers = FaceSubdivisionMultipliers;
    }
#endif

    // Both relative to the corner bounds diagonal.
    // How far a corner of another face may sit in front of a face's plane.
    const float k_ConvexTolerance = 1e-4f;
    // How far a face's fourth corner may sit off the plane of its other three (a non-planar face).
    const float k_MaxFaceTwist = 0.1f;

    // The 8 corners form a convex shape: the corners of the other faces are on or behind every face.
    // The hull is cooked from the visible faces' corners, so with hidden faces it stays inside that
    // shape, behind every visible face. A single visible face has only coplanar corners: no hull.
    // A non-planar face is accepted up to k_MaxFaceTwist: the hull then covers the fold along the
    // face's diagonal.
    protected override bool ConvexHullStaysInsideShape
    {
        get
        {
            int visibleFaces = 0;
            for (int face = 0; face < 6; face++)
                if (IsFaceVisible(face)) visibleFaces++;
            if (visibleFaces < 2) return false;

            Vector3 min = _corners[0], max = _corners[0];
            for (int i = 1; i < 8; i++)
            {
                min = Vector3.Min(min, _corners[i]);
                max = Vector3.Max(max, _corners[i]);
            }
            float diagonal = (max - min).magnitude;
            float tolerance = diagonal * k_ConvexTolerance;
            float maxTwist = diagonal * k_MaxFaceTwist;

            bool hasVolume = false;
            for (int face = 0; face < 6; face++)
            {
                int fixedComp = s_faceParams[face, 0];
                int fixedVal  = s_faceParams[face, 1];
                int sComp     = s_faceParams[face, 2];
                int tComp     = s_faceParams[face, 3];

                // The face's corners in winding order.
                Vector3 a = SampleFace(fixedComp, fixedVal, sComp, tComp, 0f, 0f);
                Vector3 b = SampleFace(fixedComp, fixedVal, sComp, tComp, 1f, 0f);
                Vector3 c = SampleFace(fixedComp, fixedVal, sComp, tComp, 1f, 1f);
                Vector3 d = SampleFace(fixedComp, fixedVal, sComp, tComp, 0f, 1f);

                // Both diagonals: the hull of a non-planar face can use either one.
                if (!CornersBehindTriangle(a, b, c, fixedComp, fixedVal, tolerance, maxTwist, ref hasVolume)) return false;
                if (!CornersBehindTriangle(a, c, d, fixedComp, fixedVal, tolerance, maxTwist, ref hasVolume)) return false;
                if (!CornersBehindTriangle(a, b, d, fixedComp, fixedVal, tolerance, maxTwist, ref hasVolume)) return false;
                if (!CornersBehindTriangle(b, c, d, fixedComp, fixedVal, tolerance, maxTwist, ref hasVolume)) return false;
            }
            // Coplanar corners have no hull to cook.
            return hasVolume;
        }
    }

    bool CornersBehindTriangle(Vector3 a, Vector3 b, Vector3 c, int fixedComp, int fixedVal,
        float tolerance, float maxTwist, ref bool hasVolume)
    {
        // Unnormalized: distances are compared scaled by the normal's length, which stays exact on tiny meshes.
        Vector3 normal = Vector3.Cross(b - a, c - a);
        float normalLength = normal.magnitude;
        // A face collapsed to an edge or a point (a wedge) has no surface to test.
        if (normalLength == 0f) return true;

        for (int i = 0; i < 8; i++)
        {
            float distance = Vector3.Dot(normal, _corners[i] - a);
            bool onFace = ((i >> fixedComp) & 1) == fixedVal;
            if (onFace)
            {
                if (Mathf.Abs(distance) > maxTwist * normalLength) return false;
                continue;
            }
            if (distance > tolerance * normalLength) return false;
            if (distance < -tolerance * normalLength) hasVolume = true;
        }
        return true;
    }

    // ─── Seam Link ──────────────────────────────────────────────
    //
    // A "linked" greybox is produced by QuickTransform's RMB extrude. Its seam face is welded 1:1
    // to the face on _linkedParent it grew from: the four shared corners are kept coincident in
    // WORLD space whenever either box is edited. The bond is a plain reference, independent of the
    // transform hierarchy — so each box moves/rotates/scales exactly like a standalone object —
    // and is editor-only authoring data with no runtime effect. It is severed only by Unlink.

    [SerializeField]
    [HideInInspector]
    [Tooltip("The greybox this box's seam face is welded to (its extrude source). Null = not linked.")]
    Greybox _linkedParent;

    [SerializeField]
    [HideInInspector]
    [Tooltip("Corner indices on THIS box forming the shared seam face, paired 1:1 with _linkParentCorners.")]
    int[] _linkChildCorners;

    [SerializeField]
    [HideInInspector]
    [Tooltip("Corner indices on _linkedParent the seam is welded to, paired 1:1 with _linkChildCorners.")]
    int[] _linkParentCorners;

    [SerializeField]
    [HideInInspector]
    [Tooltip("Reverse index: boxes whose seam is welded to this one. Lets a parent reach its linked " +
             "children without relying on the hierarchy.")]
    List<Greybox> _seamChildren = new List<Greybox>();

    public Greybox       LinkedParent      => _linkedParent;
    public int[]         LinkChildCorners  => _linkChildCorners;
    public int[]         LinkParentCorners => _linkParentCorners;
    public List<Greybox> SeamChildren      => _seamChildren;

    [System.Serializable]
    public struct Seam
    {
        public Greybox other;
        public int[] corners;
        public int[] otherCorners;
        public bool IsAlive => other != null && corners != null && corners.Length == 4
            && otherCorners != null && otherCorners.Length == 4;
    }

    [SerializeField, HideInInspector]
    [Tooltip("Additional bidirectional face welds created by subdivisions.")]
    List<Seam> _additionalSeams = new List<Seam>();

    /// <summary>All live face welds, including older parent/child links.</summary>
    public void GetSeams(List<Seam> seams)
    {
        seams.Clear();
        if (IsLinkAlive)
            seams.Add(new Seam { other = _linkedParent, corners = _linkChildCorners, otherCorners = _linkParentCorners });
        if (_seamChildren != null)
            foreach (var child in _seamChildren)
                if (child != null && child.IsLinkAlive && child.LinkedParent == this)
                    seams.Add(new Seam { other = child, corners = child.LinkParentCorners, otherCorners = child.LinkChildCorners });
        if (_additionalSeams != null)
            foreach (var seam in _additionalSeams)
                if (seam.IsAlive) seams.Add(seam);
    }

    public void AddSeamLink(Greybox other, int[] corners, int[] otherCorners)
    {
        if (_additionalSeams == null) _additionalSeams = new List<Seam>();
        if (other._additionalSeams == null) other._additionalSeams = new List<Seam>();
        RememberFaceLink(other, corners);
        other.RememberFaceLink(this, otherCorners);
        _additionalSeams.Add(new Seam { other = other, corners = corners, otherCorners = otherCorners });
        other._additionalSeams.Add(new Seam { other = this, corners = otherCorners, otherCorners = corners });
    }

    public void UnlinkAll()
    {
        for (int face = 0; face < 6; face++) _activeFaces[face] = IsFaceVisible(face);
        foreach (var link in _faceLinks)
            if (link.other != null) link.other._faceLinks.RemoveAll(other => other.other == this);
        _faceLinks.Clear();
        Unlink();
        if (_seamChildren != null)
        {
            for (int i = _seamChildren.Count - 1; i >= 0; i--)
            {
                var child = _seamChildren[i];
                if (child != null && child.LinkedParent == this) child.Unlink();
            }
            _seamChildren.Clear();
        }
        if (_additionalSeams == null) return;
        foreach (var seam in _additionalSeams)
            if (seam.other != null && seam.other._additionalSeams != null)
                seam.other._additionalSeams.RemoveAll(link => link.other == this);
        _additionalSeams.Clear();
    }

    /// <summary>True when this box's seam is welded to a parent (valid reference + pairing).</summary>
    public bool IsLinkAlive =>
        _linkedParent != null
        && _linkChildCorners  != null && _linkChildCorners.Length  == 4
        && _linkParentCorners != null && _linkParentCorners.Length == 4;

    /// <summary>True when this box takes part in any seam — as a child, or as a welded parent.</summary>
    public bool HasSeam => IsLinkAlive || (_seamChildren != null && _seamChildren.Count > 0)
        || (_additionalSeams != null && _additionalSeams.Count > 0);

    /// <summary>Bind this box's seam face to a parent face (child side). Pairing arrays must be length 4.</summary>
    public void SetSeamLink(Greybox parent, int[] childCorners, int[] parentCorners)
    {
        RememberFaceLink(parent, childCorners);
        parent.RememberFaceLink(this, parentCorners);
        _linkedParent      = parent;
        _linkChildCorners  = childCorners;
        _linkParentCorners = parentCorners;
    }

    /// <summary>Record a child whose seam is welded to this box (parent side of the reverse index).</summary>
    public void AddSeamChild(Greybox child)
    {
        if (_seamChildren == null) _seamChildren = new List<Greybox>();
        if (!_seamChildren.Contains(child)) _seamChildren.Add(child);
    }

    /// <summary>Sever this box's seam link (child side) and drop it from its parent's reverse index.</summary>
    public void Unlink()
    {
        if (_linkedParent != null)
        {
            _linkedParent._faceLinks.RemoveAll(link => link.other == this);
            _faceLinks.RemoveAll(link => link.other == _linkedParent);
            if (_linkedParent._seamChildren != null) _linkedParent._seamChildren.Remove(this);
        }
        _linkedParent      = null;
        _linkChildCorners  = null;
        _linkParentCorners = null;
    }

    // Per face: [fixedComp, fixedVal, sComp, tComp]
    static readonly int[,] s_faceParams = new int[6, 4]
    {
        { 0, 1, 1, 2 }, // face 0 (+X): u=1, s->v(Y), t->w(Z)
        { 0, 0, 2, 1 }, // face 1 (-X): u=0, s->w(Z), t->v(Y)
        { 1, 1, 2, 0 }, // face 2 (+Y): v=1, s->w(Z), t->u(X)
        { 1, 0, 0, 2 }, // face 3 (-Y): v=0, s->u(X), t->w(Z)
        { 2, 1, 0, 1 }, // face 4 (+Z): w=1, s->u(X), t->v(Y)
        { 2, 0, 1, 0 }, // face 5 (-Z): w=0, s->v(Y), t->u(X)
    };

    // ─── GreyPrimitive overrides ─────────────────────────────────

    protected override void OnBeforeRebuild() => ValidateArrays();

    protected override void ResetToDefaults()
    {
        _corners     = DefaultCorners();
        _activeFaces = DefaultActiveFaces();
        _faceSubdivisionMultipliers = DefaultFaceSubdivisionMultipliers();
    }

    protected override void GenerateMesh(Mesh mesh)
    {
        float effective = ComputeEffectiveDensity();

        var faceRows = new int[6];
        var faceCols = new int[6];
        for (int face = 0; face < 6; face++)
        {
            if (!IsFaceVisible(face)) continue;
            ComputeFaceCuts(face, effective * GetFaceSubdivisionMultiplier(face), out int sc, out int tc);
            faceRows[face] = sc + 2;
            faceCols[face] = tc + 2;
        }

        int totalVerts = 0, totalTris = 0;
        for (int face = 0; face < 6; face++)
        {
            if (!IsFaceVisible(face)) continue;
            totalVerts += faceRows[face] * faceCols[face];
            totalTris  += (faceRows[face] - 1) * (faceCols[face] - 1) * 2;
        }

        bool writeUvs = _uvTileScale != 0f;
        var verts   = new Vector3[totalVerts];
        var normals = new Vector3[totalVerts];
        var uvs     = writeUvs ? new Vector2[totalVerts] : null;
        var tris    = new int[totalTris * 3];

        int vBase = 0, tBase = 0;

        for (int face = 0; face < 6; face++)
        {
            if (!IsFaceVisible(face)) continue;

            int fixedComp = s_faceParams[face, 0];
            int fixedVal  = s_faceParams[face, 1];
            int sComp     = s_faceParams[face, 2];
            int tComp     = s_faceParams[face, 3];
            int rows      = faceRows[face];
            int cols      = faceCols[face];

            Vector3 ca = SampleFace(fixedComp, fixedVal, sComp, tComp, 0f, 0f);
            Vector3 cb = SampleFace(fixedComp, fixedVal, sComp, tComp, 1f, 0f);
            Vector3 cd = SampleFace(fixedComp, fixedVal, sComp, tComp, 0f, 1f);
            Vector3 faceNormal = Vector3.Cross(cb - ca, cd - ca).normalized;

            Vector3 lossyScale = transform.lossyScale;
            float sScale = Mathf.Abs(lossyScale[sComp]);
            float tScale = Mathf.Abs(lossyScale[tComp]);

            for (int j = 0; j < rows; j++)
            {
                float s = j / (float)(rows - 1);
                for (int k = 0; k < cols; k++)
                {
                    float t   = k / (float)(cols - 1);
                    int   vi  = vBase + j * cols + k;
                    Vector3 p = SampleFace(fixedComp, fixedVal, sComp, tComp, s, t);
                    verts[vi]   = p;
                    normals[vi] = faceNormal;
                    if (writeUvs)
                        uvs[vi] = new Vector2(p[sComp] * sScale * _uvTileScale,
                                              p[tComp] * tScale * _uvTileScale);
                }
            }

            for (int j = 0; j < rows - 1; j++)
            {
                for (int k = 0; k < cols - 1; k++)
                {
                    int v0 = vBase + j       * cols + k;
                    int v1 = vBase + (j + 1) * cols + k;
                    int v2 = vBase + (j + 1) * cols + (k + 1);
                    int v3 = vBase + j       * cols + (k + 1);

                    tris[tBase]     = v0;
                    tris[tBase + 1] = v1;
                    tris[tBase + 2] = v2;
                    tris[tBase + 3] = v0;
                    tris[tBase + 4] = v2;
                    tris[tBase + 5] = v3;
                    tBase += 6;
                }
            }

            vBase += rows * cols;
        }

        // Clear(false) drops the vertex layout, so a UV channel from an earlier bake doesn't stay serialized.
        mesh.Clear(false);
        mesh.indexFormat = totalVerts > 65535 ? IndexFormat.UInt32 : IndexFormat.UInt16;
        mesh.vertices  = verts;
        mesh.normals   = normals;
        if (writeUvs) mesh.uv = uvs;
        mesh.triangles = tris;

#if UNITY_EDITOR
        if (BakingLod.HasValue) return;
#endif
        _builtInputSignature = ComputeMeshInputSignature();
        _hasBuiltInputSignature = true;
    }

    // ─── Public API ──────────────────────────────────────────────

    public Vector3[] GetWorldCorners()
    {
        var result = new Vector3[8];
        GetWorldCorners(result);
        return result;
    }

    public void GetWorldCorners(Vector3[] dst)
    {
        for (int i = 0; i < 8; i++)
            dst[i] = transform.TransformPoint(_corners[i]);
    }

    // ─── Subdivision ─────────────────────────────────────────────

    void ComputeFaceCuts(int face, float effective, out int sCuts, out int tCuts)
    {
        if (effective <= 0f) { sCuts = 0; tCuts = 0; return; }

        int fixedComp = s_faceParams[face, 0];
        int fixedVal  = s_faceParams[face, 1];
        int sComp     = s_faceParams[face, 2];
        int tComp     = s_faceParams[face, 3];

        Vector3 p00 = SampleFace(fixedComp, fixedVal, sComp, tComp, 0f, 0f);
        Vector3 p10 = SampleFace(fixedComp, fixedVal, sComp, tComp, 1f, 0f);
        Vector3 p01 = SampleFace(fixedComp, fixedVal, sComp, tComp, 0f, 1f);
        Vector3 p11 = SampleFace(fixedComp, fixedVal, sComp, tComp, 1f, 1f);

        float sLen = (transform.TransformVector(p10 - p00).magnitude
                    + transform.TransformVector(p11 - p01).magnitude) * 0.5f;
        float tLen = (transform.TransformVector(p01 - p00).magnitude
                    + transform.TransformVector(p11 - p10).magnitude) * 0.5f;

        sCuts = Mathf.Max(1, Mathf.RoundToInt(sLen * effective)) - 1;
        tCuts = Mathf.Max(1, Mathf.RoundToInt(tLen * effective)) - 1;
    }

    Vector3 TriLerp(float u, float v, float w)
    {
        Vector3 c00 = Vector3.Lerp(_corners[0], _corners[1], u);
        Vector3 c10 = Vector3.Lerp(_corners[2], _corners[3], u);
        Vector3 c01 = Vector3.Lerp(_corners[4], _corners[5], u);
        Vector3 c11 = Vector3.Lerp(_corners[6], _corners[7], u);
        return Vector3.Lerp(Vector3.Lerp(c00, c10, v), Vector3.Lerp(c01, c11, v), w);
    }

    Vector3 SampleFace(int fixedComp, int fixedVal, int sComp, int tComp, float s, float t)
    {
        float[] uvw    = new float[3];
        uvw[fixedComp] = fixedVal;
        uvw[sComp]     = s;
        uvw[tComp]     = t;
        return TriLerp(uvw[0], uvw[1], uvw[2]);
    }

    // ─── Validation ──────────────────────────────────────────────

    void ValidateArrays()
    {
        if (_corners == null || _corners.Length != 8)
            _corners = DefaultCorners();
        if (_activeFaces == null || _activeFaces.Length != 6)
            _activeFaces = DefaultActiveFaces();
    }

    // ─── Defaults ────────────────────────────────────────────────

    public static Vector3[] DefaultCorners()
    {
        return new Vector3[]
        {
            new Vector3(-0.5f, 0f, -0.5f), // 0: -X, bot, -Z
            new Vector3( 0.5f, 0f, -0.5f), // 1: +X, bot, -Z
            new Vector3(-0.5f, 1f, -0.5f), // 2: -X, top, -Z
            new Vector3( 0.5f, 1f, -0.5f), // 3: +X, top, -Z
            new Vector3(-0.5f, 0f,  0.5f), // 4: -X, bot, +Z
            new Vector3( 0.5f, 0f,  0.5f), // 5: +X, bot, +Z
            new Vector3(-0.5f, 1f,  0.5f), // 6: -X, top, +Z
            new Vector3( 0.5f, 1f,  0.5f), // 7: +X, top, +Z
        };
    }

    static bool[] DefaultActiveFaces() =>
        new bool[] { true, true, true, true, true, true };

    static float[] DefaultFaceSubdivisionMultipliers() =>
        new float[] { 1f, 1f, 1f, 1f, 1f, 1f };
}

#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Pool;
using Editools.Geometry;

/// <summary>
/// Editor bake of a Boolean: the solid its host shows once its Operators are subtracted, and the mesh of
/// that solid. Every <see cref="GreyPrimitive"/> has one (<see cref="GreyPrimitive.BooleanBake"/>). The host
/// is either a primitive with Operators of its own, cut in place from its own uncut shape, or a
/// <see cref="GreyBooleanResult"/>, cut from its Subject. Either may be an input of another bake, which
/// then reads this bake's solid instead of the host's uncut shape.
///
/// All geometry is authored in the host's local space. Every CSG fragment is tagged with the source
/// box face it came from (Subject, Operator, or a Greybox part of a compound), so the mesh pass can
/// rebuild each face as one surface: its fragments are unioned into an outline in the face's own
/// bilinear (a, b) parameter space and meshed with the SAME grid a Greybox gives that face, so uncut
/// regions match the source box exactly (even on distorted, non-planar faces) and the cut edge is
/// clipped exactly. Surfaces without a box face (mesh-based inputs, frozen inner cuts) are meshed as a
/// planar grid aligned to their longest outline edge. A Greyroad (a road or a ledge) or a Greypipe
/// input is curved: its solid is built from its rings, every fragment keeps the input's own normals
/// and UVs, and only the part of it near the other input goes through the CSG. The boolean is computed only in
/// the editor (the mesh is serialized), so no CSG runs in a player build.
/// </summary>
sealed partial class GreyBooleanBake
{
    // Polygon tags. Subject Greybox faces keep their index 0..5 (so per-face visibility is inherited
    // and the source frame is recoverable) — including through chained results, where they refer to
    // the innermost Greybox subject. Operator Greybox faces use 20+index. Greybox parts of a compound
    // input use the part-face ranges (base + part index * 6 + face). Other bodies use the body tags.
    // Anything >= 6 is never dropped by the face-visibility filter.
    const int k_OperatorFaceBase = 20;
    const int k_SubjectBodyTag   = 100;
    const int k_OperatorBodyTag  = 101;
    const int k_HiddenSubjectFace = -1;
    // A cut's faces, once a later cut follows it, are frozen to k_CutLevelBase + level so each
    // cut level keeps a distinct identity (and its own material slot) through every later cut.
    const int k_CutLevelBase     = 200;
    const int k_SubjectPartFaceBase  = 1000;
    const int k_OperatorPartFaceBase = 2000;
    const int k_PartFaceRange        = 1000; // parts beyond range / 6 fall back to the body tag
    // A curved input (Greyroad, Greypipe) is tagged per source triangle: k_SourceBase + its index in _sources.
    // The role that triangle plays, one of the body / hidden / cut-level tags above, is stored there.
    const int k_SourceBase = 1 << 20;
    // Role of a cap that only closes the part of a curved Subject taking part in the CSG. Never in a baked solid.
    const int k_InternalCapRole = -2;

    /// <summary>One cut level of a host: an Operator subtracted from the solid the levels before it left.</summary>
    internal struct Level
    {
        public GreyPrimitive op;
        // False for a level whose Operator is deleted or is the Subject itself: it keeps its place and
        // its material slot and subtracts nothing.
        public bool cuts;
    }

    readonly GreyPrimitive _host;

    public GreyBooleanBake(GreyPrimitive host) => _host = host;

    float ComputeEffectiveDensity() => _host.ComputeEffectiveDensity();

    /// <summary>True when the primitive gives its uncut shape in the given form. False for a missing one.</summary>
    static bool HasForm(GreyPrimitive primitive, GreyPrimitive.SolidForm form) =>
        primitive is not null && primitive.OwnSolidForm == form;

    /// <summary>The corners of a <see cref="GreyPrimitive.SolidForm.Box"/> input in the host's local space.</summary>
    Vector3[] BoxCornersInHost(GreyPrimitive box, out float[] faceSubdivisionMultipliers)
    {
        box.GetBoxSolid(out Vector3[] corners, out _, out _, out faceSubdivisionMultipliers);
        return ToLocal(box.transform, corners);
    }
    bool IsDraftBake => _host.IsDraftBake;
    bool SubdivisionSuppressed => _host.SubdivisionSuppressed;
    static int Segments(float worldLength, float density) => GreyPrimitive.Segments(worldLength, density);
    const int MaxSolidSurfaces = GreyPrimitive.MaxSolidSurfaces;

    // Face index -> the 4 corner indices that form it, wound so the polygon normal points outward.
    static readonly int[,] s_faceCorners = new int[6, 4]
    {
        { 1, 3, 7, 5 }, // +X
        { 0, 4, 6, 2 }, // -X
        { 2, 6, 7, 3 }, // +Y
        { 0, 1, 5, 4 }, // -Y
        { 4, 5, 7, 6 }, // +Z
        { 0, 2, 3, 1 }, // -Z
    };

    // Source corners in the host's local space (set per bake). Null when the input isn't a Greybox.
    Vector3[] _subjLocal;
    Vector3[] _opLocal;
    // Per compound part (indexed like Parts); null entries for parts that aren't a Greybox.
    Vector3[][] _subjPartLocal;
    Vector3[][] _opPartLocal;

    // Cached subtraction from the render pass, reused by the immediately-following collider pass so the
    // (expensive) CSG only runs once per RebuildMesh. The source frames stay valid across both passes.
    CsgSolid _bakedSolid;
    bool[]   _bakedActiveFaces;
    float    _bakedUvScale;

    /// <summary>A source patch of a curved input, in the host's local space, and the tag it stands for.</summary>
    struct Source
    {
        public CsgSourcePatch patch;
        public int role;
    }

    // Source patches the polygons of _bakedSolid tagged k_SourceBase + index refer to; rebuilt with it.
    readonly List<Source> _sources = new List<Source>();
    // Surface and strip ids handed out so far; each curved input gets its own ranges, so two inputs never
    // share vertices or a strip.
    int _sourceSurfaces;
    int _sourceStrips;

    /// <summary>Drops the cached solid, so the next read of it computes it from the host's current inputs.</summary>
    public void Invalidate() => _bakedSolid = null;

    /// <summary>
    /// Writes the host's cut mesh. A collider pass (the host's subdivision suppressed) reuses the solid of
    /// the render pass before it and only meshes it minimally.
    /// </summary>
    public void GenerateMesh(Mesh mesh)
    {
        if (_host.BooleanBase == null)
        {
            mesh.Clear();
            _bakedSolid = null;
            return; // Deleted or not yet configured subject contributes no geometry.
        }

        // Collider pass (SubdivisionSuppressed) reuses the render pass's subtraction, just meshes it
        // minimally (density 0). The (expensive) CSG only runs once per RebuildMesh.
        if (!(SubdivisionSuppressed && _bakedSolid != null))
            _bakedSolid = ComputeSolid(out _bakedActiveFaces, out _bakedUvScale);

        BuildMesh(mesh, _bakedSolid, _bakedActiveFaces, _bakedUvScale);
    }
}
#endif

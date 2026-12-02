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
sealed class GreyBooleanBake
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

    // ─── Solid construction (everything in the host's local space) ─────────

    /// <summary>
    /// Computes the host's solid, its Subject minus every Operator of its cut levels in order, in the
    /// host's local space, along with the face-visibility mask and UV scale the mesh pass applies to it.
    /// Also refreshes the source box frames (the face corners the surface grids are built in).
    /// </summary>
    CsgSolid ComputeSolid(out bool[] activeFaces, out float uvScale)
    {
        var subjectPolys = new List<CsgPolygon>();
        activeFaces = null;
        uvScale = 1f;
        _subjLocal = null;
        _opLocal = null;
        _subjPartLocal = null;
        _opPartLocal = null;
        _sources.Clear();
        _sourceSurfaces = 0;
        _sourceStrips = 0;

        // A curved input cut once or several times in a row is computed from the input itself (see ComputeCurvedChainSolid).
        var chain = new List<Level>(4);
        if (TryGetCurvedChain(chain, out GreyPrimitive chainInput)) return ComputeCurvedChainSolid(chainInput, chain);

        GreyPrimitive subject = _host.BooleanBase;
        if (subject != _host && subject.IsBooleanSolid)
        {
            // A cut on top of another bake consumes that bake's exact CSG polygons, NOT its baked render
            // mesh — the quad-grid remesh is full of T-vertices whose jittery per-triangle planes
            // leak through the BSP classification, keeping inside-out operator faces in regions an
            // earlier cut already hollowed.
            AddResultPolygons(subjectPolys, subject, keepSubjectFaceTags: true, bodyTag: k_SubjectBodyTag);

            // Subject face tags survive the whole chain, so the innermost input remains the source of
            // face visibility, grid frames and UV scale — the outer bake renders those faces exactly
            // as the inner one did.
            var innermost = InnermostSubject(subject);
            if (innermost is Greybox box)
            {
                _subjLocal = ToLocal(box.transform, box.Corners);
                activeFaces = box.VisibleFaces;
                uvScale = box.UvTileScale;
            }
            else if (innermost is GreyboxCompound innerCompound)
                _subjPartLocal = PartFrames(innerCompound);
        }
        else if (subject is Greybox gb)
        {
            _subjLocal = ToLocal(gb.transform, gb.Corners);
            AddBoxPolygons(subjectPolys, _subjLocal, faceTagBase: 0);
            activeFaces = gb.VisibleFaces;
            uvScale = gb.UvTileScale;
        }
        else if (subject is GreyboxCompound compound)
        {
            _subjPartLocal = new Vector3[compound.Parts.Count][];
            AddCompoundPolygons(subjectPolys, compound, k_SubjectBodyTag, 0, _subjPartLocal);
        }
        else if (subject == _host)
            AddHostShapePolygons(subjectPolys);
        else
            AddMeshPolygons(subjectPolys, subject, k_SubjectBodyTag);

        var levels = new List<Level>(4);
        _host.CollectBooleanLevels(levels);
        // The cut levels the Subject already carries come before the host's own.
        int innerLevels = CutCount(_host) - levels.Count;

        // Every cutting level's Operator as closed cells, and the cut level its faces are frozen to (0: not frozen).
        var operators = new List<List<CsgCell>>(levels.Count);
        var frozenTags = new List<int>(levels.Count);
        for (int i = 0; i < levels.Count; i++)
        {
            if (!levels[i].cuts) continue;
            GreyPrimitive op = levels[i].op;
            bool last = i == levels.Count - 1;
            // A pipe gives its solid in cells; any other Operator is one cell.
            bool inCells = !op.IsBooleanSolid && op.HasSolidPatches;
            var opPolys = new List<CsgPolygon>();
            // The last Operator keeps its box faces, which the mesh pass rebuilds in their own frames. The
            // faces of an Operator before it are frozen to its cut level.
            if (last) AddOperatorPolygons(opPolys, op, subject, inCells);
            else if (inCells) AddCurvedPolygons(opPolys, op, k_OperatorBodyTag, RegionAround(subject), null, true);
            else AddMeshPolygons(opPolys, op, k_OperatorBodyTag);
            if (opPolys.Count == 0) continue;

            operators.Add(inCells ? CurvedOperatorCells(opPolys) : new List<CsgCell>(1) { new CsgCell(opPolys, opPolys) });
            frozenTags.Add(last ? 0 : k_CutLevelBase + innerLevels + i + 1);
        }

        var subjectFaces = new List<CsgPolygon>(subjectPolys.Count);
        var operatorFaces = new List<List<CsgPolygon>>(operators.Count);
        CsgCellSubtraction.Subtract(subjectPolys, operators, subjectFaces, operatorFaces);

        var baked = subjectFaces;
        for (int i = 0; i < operatorFaces.Count; i++)
            baked.AddRange(frozenTags[i] != 0 ? FreezeOperatorFaces(new CsgSolid(operatorFaces[i]), frozenTags[i]).polygons : operatorFaces[i]);
        return new CsgSolid(baked);
    }

    /// <summary>
    /// The closed cells of a curved Operator whose polygons were added with the faces between its cells
    /// (see <see cref="AddCurvedPolygons"/>): one per <see cref="CsgSourcePatch.cell"/>. The faces between
    /// cells only close a cell; every other polygon is a surface of the Operator.
    /// </summary>
    List<CsgCell> CurvedOperatorCells(List<CsgPolygon> opPolys)
    {
        using var closedScope = DictionaryPool<int, List<CsgPolygon>>.Get(out var closedOfCell);
        using var surfaceScope = DictionaryPool<int, List<CsgPolygon>>.Get(out var surfaceOfCell);
        using var orderScope = ListPool<int>.Get(out var order);
        foreach (var polygon in opPolys)
        {
            CsgSourcePatch patch = _sources[polygon.tag - k_SourceBase].patch;
            if (!closedOfCell.TryGetValue(patch.cell, out var closed))
            {
                closed = new List<CsgPolygon>(16);
                closedOfCell.Add(patch.cell, closed);
                surfaceOfCell.Add(patch.cell, new List<CsgPolygon>(4));
                order.Add(patch.cell);
            }
            closed.Add(polygon);
            if (patch.kind != CsgSourceKind.CellFace) surfaceOfCell[patch.cell].Add(polygon);
        }

        var cells = new List<CsgCell>(order.Count);
        foreach (int cell in order) cells.Add(new CsgCell(closedOfCell[cell], surfaceOfCell[cell]));
        return cells;
    }

    /// <summary>
    /// Adds the host's own uncut shape when the host is cut in place and its type has neither box corners
    /// nor solid patches. The host's MeshFilter holds the cut mesh, so the shape is generated again.
    /// </summary>
    void AddHostShapePolygons(List<CsgPolygon> dst)
    {
        var mesh = new Mesh();
        try
        {
            _host.GenerateOwnShape(mesh);
            var verts = mesh.vertices;
            var tris = mesh.triangles;
            for (int i = 0; i < tris.Length; i += 3)
                AddTriangle(dst, verts[tris[i]], verts[tris[i + 1]], verts[tris[i + 2]], k_SubjectBodyTag);
        }
        finally
        {
            UnityEngine.Object.DestroyImmediate(mesh);
        }
    }

    /// <summary>
    /// Adds the Operator of the host's last cut level. A curved Operator is cut down to the part near
    /// <paramref name="subjectForBounds"/>: CSG cost grows fast with the length of a road or a pipe.
    /// With <paramref name="perCell"/> a curved Operator given in cells keeps the faces that close each
    /// cell (see <see cref="AddCurvedPolygons"/>).
    /// </summary>
    void AddOperatorPolygons(List<CsgPolygon> opPolys, GreyPrimitive op, GreyPrimitive subjectForBounds, bool perCell)
    {
        if (op.IsBooleanSolid)
            AddResultPolygons(opPolys, op, keepSubjectFaceTags: false, bodyTag: k_OperatorBodyTag);
        else if (op is Greybox opBox)
        {
            _opLocal = ToLocal(opBox.transform, opBox.Corners);
            AddBoxPolygons(opPolys, _opLocal, faceTagBase: k_OperatorFaceBase);
        }
        else if (op is GreyboxCompound opCompound)
        {
            _opPartLocal = new Vector3[opCompound.Parts.Count][];
            AddCompoundPolygons(opPolys, opCompound, k_OperatorBodyTag, 0, _opPartLocal);
        }
        else if (op.HasSolidPatches)
            AddCurvedPolygons(opPolys, op, k_OperatorBodyTag, RegionAround(subjectForBounds), null, perCell);
        else
            AddMeshPolygons(opPolys, op, k_OperatorBodyTag);
    }

    /// <summary>The bounds of an input as a one-entry region list; null (no limit) when it has no bounds.</summary>
    List<Bounds> RegionAround(GreyPrimitive input) =>
        TryGetInputBounds(input, out Bounds bounds) ? new List<Bounds>(1) { bounds } : null;

    /// <summary>
    /// True when the host is cut from a curved input (a road or a pipe): it is one cut in place, or a chain
    /// of Boolean Results that ends in one (road − A − B ...). Fills <paramref name="chain"/> with every cut
    /// level between that input and the host's last, innermost first.
    /// </summary>
    bool TryGetCurvedChain(List<Level> chain, out GreyPrimitive input)
    {
        using var nodesScope = ListPool<GreyPrimitive>.Get(out var nodes);
        input = null;
        GreyPrimitive node = _host;
        // The orchestrator rejects ownership cycles; the bound only keeps a corrupt scene from hanging the bake.
        while (node != null && nodes.Count < 256)
        {
            nodes.Add(node);
            GreyPrimitive below = node.BooleanBase;
            if (below == node)
            {
                input = node;
                break;
            }
            node = below;
        }
        for (int i = nodes.Count - 1; i >= 0; i--) nodes[i].CollectBooleanLevels(chain);
        // Legitimate filter: a deleted Subject ends the chain in nothing.
        return input != null && input.HasSolidPatches;
    }

    /// <summary>
    /// Solid of a curved input (a road or a pipe) cut by every Operator of a chain, in order. CSG cost
    /// grows fast with the length of such an input, so the chain is not built on the inner result's whole
    /// solid: only the ring steps of the input near any of the Operators are cut (closed off by internal
    /// caps), by each Operator in turn, and the rest of the input joins the result untouched. An input
    /// given in cells (<see cref="CsgSourcePatch.cell"/>) is cut piece by piece (see
    /// <see cref="SplitIntoPieces"/>), so the planes of one cell never split the surface of another. An
    /// inner Operator's faces are frozen to its cut level, exactly as <see cref="AddResultPolygons"/>
    /// freezes them.
    /// </summary>
    CsgSolid ComputeCurvedChainSolid(GreyPrimitive input, List<Level> chain)
    {
        var regions = new List<Bounds>(chain.Count);
        foreach (var level in chain)
            if (level.cuts && TryGetInputBounds(level.op, out Bounds bounds)) regions.Add(bounds);

        var untouched = new List<CsgPolygon>();
        var subjectPolys = new List<CsgPolygon>();
        AddCurvedPolygons(subjectPolys, input, k_SubjectBodyTag, regions, untouched, true);

        // The polygons of every level's Operator, in chain order; empty for a level without one.
        var operators = new List<List<CsgPolygon>>(chain.Count);
        for (int i = 0; i < chain.Count; i++)
        {
            var level = chain[i];
            var opPolys = new List<CsgPolygon>();
            operators.Add(opPolys);
            if (!level.cuts) continue;
            if (i == chain.Count - 1) AddOperatorPolygons(opPolys, level.op, input, false);
            else if (!level.op.IsBooleanSolid && level.op.HasSolidPatches)
                AddCurvedPolygons(opPolys, level.op, k_OperatorBodyTag, RegionAround(input), null, false);
            else AddMeshPolygons(opPolys, level.op, k_OperatorBodyTag);
        }

        var pieces = SplitIntoPieces(subjectPolys, operators);

        for (int i = 0; i < chain.Count; i++)
        {
            var level = chain[i];
            if (!level.cuts) continue;
            bool own = i == chain.Count - 1;
            var opPolys = operators[i];

            if (opPolys.Count > 0)
            {
                // Every piece is cut by the same Operator, so it is prepared once for all of them.
                var cutter = new CsgCutter(opPolys);
                Bounds operatorBounds = PolygonBounds(opPolys);
                for (int p = 0; p < pieces.Count; p++)
                {
                    if (pieces[p].Count == 0) continue;
                    Bounds pieceBounds = PolygonBounds(pieces[p]);
                    // A piece the Operator's bounds do not reach stays as it is.
                    if (!pieceBounds.Intersects(operatorBounds)) continue;
                    pieces[p] = cutter.SubtractFrom(pieces[p], pieceBounds);
                }
            }
            if (own) continue;
            for (int p = 0; p < pieces.Count; p++)
                pieces[p] = FreezeOperatorFaces(new CsgSolid(pieces[p]), k_CutLevelBase + i + 1).polygons;
        }

        // The internal caps and the faces between cells closed the pieces for the CSG only; the untouched
        // part of the input takes the place of the caps.
        var all = new List<CsgPolygon>(subjectPolys.Count + untouched.Count);
        foreach (var piece in pieces)
            foreach (var polygon in piece)
                if (Role(polygon.tag) != k_InternalCapRole) all.Add(polygon);
        all.AddRange(untouched);
        return new CsgSolid(all);
    }

    // A cell face this close to the plane of an Operator face lies in it: ten times the CSG's own tolerance.
    const float k_CoplanarTolerance = CsgPlane.Epsilon * 10f;
    const float k_CoplanarRelativeTolerance = 5e-6f;

    /// <summary>
    /// The closed pieces a curved Subject is cut in, one by one: the whole input when it is one solid (a
    /// road), its cells when it comes in cells (a pipe). The faces that close a cell are dropped after the
    /// cut, which is right as long as the cut reaches the cells on both sides of one alike. It does not
    /// where an Operator's face lies in the plane of such a face: one cell is then cut away up to it and
    /// the other is left whole. Cells that share a face like that are joined into one piece, without the
    /// face between them, so the Operator's face shows there.
    /// </summary>
    List<List<CsgPolygon>> SplitIntoPieces(List<CsgPolygon> subjectPolys, List<List<CsgPolygon>> operators)
    {
        // Joined cells point to the cell that stands for their piece.
        using var joinedScope = DictionaryPool<int, int>.Get(out var joined);
        foreach (var polygon in subjectPolys)
        {
            CsgSourcePatch patch = _sources[polygon.tag - k_SourceBase].patch;
            if (patch.kind != CsgSourceKind.CellFace || !LiesOnOperatorFace(polygon, operators)) continue;
            int a = PieceCell(joined, patch.cell), b = PieceCell(joined, patch.otherCell);
            if (a != b) joined[a] = b;
        }

        var pieces = new List<List<CsgPolygon>>();
        using var pieceScope = DictionaryPool<int, List<CsgPolygon>>.Get(out var pieceOfCell);
        foreach (var polygon in subjectPolys)
        {
            CsgSourcePatch patch = _sources[polygon.tag - k_SourceBase].patch;
            int cell = PieceCell(joined, patch.cell);
            // A face between two cells of one piece lies inside the piece.
            if (patch.kind == CsgSourceKind.CellFace && PieceCell(joined, patch.otherCell) == cell) continue;
            if (!pieceOfCell.TryGetValue(cell, out var piece))
            {
                piece = new List<CsgPolygon>(16);
                pieceOfCell.Add(cell, piece);
                pieces.Add(piece);
            }
            piece.Add(polygon);
        }
        return pieces;
    }

    static int PieceCell(Dictionary<int, int> joined, int cell)
    {
        while (joined.TryGetValue(cell, out int next)) cell = next;
        return cell;
    }

    /// <summary>True when a polygon lies in the plane of a face of one of the Operators, within reach of that face.</summary>
    static bool LiesOnOperatorFace(CsgPolygon polygon, List<List<CsgPolygon>> operators)
    {
        Bounds bounds = new Bounds(polygon.verts[0], Vector3.zero);
        float magnitude = 0f;
        foreach (var vertex in polygon.verts)
        {
            bounds.Encapsulate(vertex);
            magnitude = Mathf.Max(magnitude, Mathf.Abs(vertex.x), Mathf.Abs(vertex.y), Mathf.Abs(vertex.z));
        }
        float tolerance = k_CoplanarTolerance + k_CoplanarRelativeTolerance * magnitude;
        bounds.Expand(tolerance * 2f);

        foreach (var opPolys in operators)
            foreach (var face in opPolys)
            {
                bool inPlane = true;
                foreach (var vertex in polygon.verts)
                    if (Mathf.Abs(Vector3.Dot(face.plane.normal, vertex) - face.plane.w) > tolerance) { inPlane = false; break; }
                if (!inPlane) continue;
                Bounds faceBounds = new Bounds(face.verts[0], Vector3.zero);
                foreach (var vertex in face.verts) faceBounds.Encapsulate(vertex);
                if (faceBounds.Intersects(bounds)) return true;
            }
        return false;
    }

    static Bounds PolygonBounds(List<CsgPolygon> polygons)
    {
        Bounds bounds = default;
        bool any = false;
        foreach (var polygon in polygons)
            foreach (var vertex in polygon.verts) Grow(ref bounds, ref any, vertex);
        return bounds;
    }

    /// <summary>Retags every Operator face of a solid to a cut level, so the next cut's Operator stays distinct.</summary>
    CsgSolid FreezeOperatorFaces(CsgSolid solid, int levelTag)
    {
        var frozen = new List<CsgPolygon>(solid.polygons.Count);
        foreach (var polygon in solid.polygons)
        {
            if (polygon.tag >= k_SourceBase)
            {
                int index = polygon.tag - k_SourceBase;
                var source = _sources[index];
                if (source.role == k_OperatorBodyTag)
                {
                    source.role = levelTag;
                    _sources[index] = source;
                }
                frozen.Add(polygon);
            }
            else frozen.Add(IsOperatorTag(polygon.tag) ? new CsgPolygon(polygon.verts, levelTag, polygon.plane) : polygon);
        }
        return new CsgSolid(frozen);
    }

    /// <summary>The body / hidden / cut-level tag a polygon tag stands for: itself, or a source triangle's role.</summary>
    int Role(int tag) => tag >= k_SourceBase ? _sources[tag - k_SourceBase].role : tag;

    /// <summary>Bounds of an input's solid in the host's local space. False when it has none (deleted or empty).</summary>
    bool TryGetInputBounds(GreyPrimitive input, out Bounds bounds)
    {
        bounds = default;
        if (input == null) return false; // Deleted inputs contribute no geometry.
        Matrix4x4 toLocal = _host.transform.worldToLocalMatrix * input.transform.localToWorldMatrix;
        if (input.HasSolidPatches) return input.TryGetSolidBounds(toLocal, out bounds);

        bool any = false;
        if (input is Greybox box)
            foreach (var corner in box.Corners) Grow(ref bounds, ref any, toLocal.MultiplyPoint3x4(corner));
        else if (input is GreyBooleanResult result)
        {
            foreach (var polygon in result.BooleanBake.GetOrComputeSolid().polygons)
                foreach (var vertex in polygon.verts) Grow(ref bounds, ref any, toLocal.MultiplyPoint3x4(vertex));
        }
        else if (input is GreyboxCompound compound)
        {
            foreach (var part in compound.Parts)
            {
                if (!TryGetInputBounds(part, out Bounds partBounds)) continue;
                Grow(ref bounds, ref any, partBounds.min);
                Grow(ref bounds, ref any, partBounds.max);
            }
        }
        else
        {
            var filter = input.GetComponent<MeshFilter>();
            var mesh = filter != null ? filter.sharedMesh : null;
            if (mesh == null) return false; // AddMeshPolygons reports the missing mesh.
            Vector3 min = mesh.bounds.min, max = mesh.bounds.max;
            for (int corner = 0; corner < 8; corner++)
                Grow(ref bounds, ref any, toLocal.MultiplyPoint3x4(new Vector3(
                    (corner & 1) == 0 ? min.x : max.x, (corner & 2) == 0 ? min.y : max.y, (corner & 4) == 0 ? min.z : max.z)));
        }
        return any;
    }

    static void Grow(ref Bounds bounds, ref bool any, Vector3 point)
    {
        if (any) bounds.Encapsulate(point);
        else bounds = new Bounds(point, Vector3.zero);
        any = true;
    }

    /// <summary>
    /// Adds the closed solid of a curved input (a road or a pipe), built from its rings instead of its
    /// render mesh, so hidden faces and gaps still give a closed shape. Every piece becomes a source, so the
    /// surface keeps the input's normals and UVs. With <paramref name="regions"/> (bounds in the host's
    /// local space) only the part of the input near any of them is added, as strips of quads the mesh pass
    /// rebuilds after the cut; the rest goes to <paramref name="untouched"/> when given, else is left out.
    /// With <paramref name="perCell"/> an input given in cells keeps the faces that close each cell, for a
    /// caller that cuts the cells one by one; without it they are left out and the input is one solid.
    /// </summary>
    void AddCurvedPolygons(List<CsgPolygon> dst, GreyPrimitive input, int role, List<Bounds> regions, List<CsgPolygon> untouched,
        bool perCell)
    {
        Matrix4x4 toLocal = _host.transform.worldToLocalMatrix * input.transform.localToWorldMatrix;
        var inside = new List<CsgSourcePatch>();
        var outside = untouched != null ? new List<CsgSourcePatch>() : null;
        // A cutter's own rings are never seen, so it is sampled at the result's cell size: the cut it
        // leaves is then divided as evenly as the rest of the result.
        float density = ComputeEffectiveDensity();
        float ringSpacing = role == k_OperatorBodyTag && density > 0f ? 1f / density : 0f;
        input.AddSolidPatches(toLocal, regions, IsDraftBake, ringSpacing, inside, outside);

        int surfaceBase = _sourceSurfaces, stripBase = _sourceStrips;
        _sourceSurfaces += MaxSolidSurfaces;
        foreach (var patch in inside) _sourceStrips = Mathf.Max(_sourceStrips, stripBase + patch.strip + 1);
        Matrix4x4 normalToLocal = toLocal.inverse.transpose;
        bool reverse = ReversesWinding(input.transform);
        AddSources(dst, inside, toLocal, normalToLocal, reverse, role, surfaceBase, stripBase, perCell);
        if (outside != null) AddSources(untouched, outside, toLocal, normalToLocal, reverse, role, surfaceBase, stripBase, perCell);
    }

    void AddSources(List<CsgPolygon> dst, List<CsgSourcePatch> patches, Matrix4x4 toLocal, Matrix4x4 normalToLocal,
        bool reverse, int role, int surfaceBase, int stripBase, bool perCell)
    {
        foreach (var source in patches)
        {
            // The faces between cells lie inside the input when it is taken as one solid.
            if (source.kind == CsgSourceKind.CellFace && !perCell) continue;
            // A hidden face still closes the solid; only the Subject's own hidden faces stay unrendered.
            int sourceRole = role;
            if (role == k_SubjectBodyTag && source.kind == CsgSourceKind.Hidden) sourceRole = k_HiddenSubjectFace;
            else if (role == k_SubjectBodyTag && (source.kind == CsgSourceKind.InternalCap || source.kind == CsgSourceKind.CellFace))
                sourceRole = k_InternalCapRole;
            AddSourcePolygons(dst, Transformed(source, toLocal, normalToLocal, reverse, surfaceBase, stripBase), sourceRole, reverse);
        }
    }

    /// <summary>
    /// Registers a source patch given in the host's local space and, with a <paramref name="dst"/>, adds
    /// its CSG polygons: the two triangles of a quad, under one tag, or the one triangle. A quad that a
    /// mirroring transform turned over (<paramref name="reverseQuad"/>) keeps its corners and gets its
    /// triangles wound the other way. Returns the tag, or -1 when the patch has no area.
    /// </summary>
    int AddSourcePolygons(List<CsgPolygon> dst, CsgSourcePatch patch, int role, bool reverseQuad = false)
    {
        bool reverse = patch.quad && reverseQuad;
        Vector3 a = reverse ? patch.p2 : patch.p1, b = reverse ? patch.p1 : patch.p2;
        Vector3 c = reverse ? patch.p3 : patch.p2, d = reverse ? patch.p2 : patch.p3;
        bool first = CsgPlane.TryFromPoints(patch.p0, a, b, out var firstPlane);
        CsgPlane secondPlane = null;
        bool second = patch.quad && CsgPlane.TryFromPoints(patch.p0, c, d, out secondPlane);
        if (!first && !second) return -1;
        _sources.Add(new Source { patch = patch, role = role });
        int tag = k_SourceBase + _sources.Count - 1;
        if (dst == null) return tag;
        if (first) dst.Add(new CsgPolygon(new List<Vector3>(3) { patch.p0, a, b }, tag, firstPlane));
        if (second) dst.Add(new CsgPolygon(new List<Vector3>(3) { patch.p0, c, d }, tag, secondPlane));
        return tag;
    }

    static CsgSourcePatch Transformed(CsgSourcePatch source, Matrix4x4 toLocal, Matrix4x4 normalToLocal, bool reverse,
        int surfaceBase, int stripBase)
    {
        var t = source;
        t.p0 = toLocal.MultiplyPoint3x4(source.p0);
        t.p1 = toLocal.MultiplyPoint3x4(source.p1);
        t.p2 = toLocal.MultiplyPoint3x4(source.p2);
        t.p3 = toLocal.MultiplyPoint3x4(source.p3);
        t.n0 = normalToLocal.MultiplyVector(source.n0).normalized;
        t.n1 = normalToLocal.MultiplyVector(source.n1).normalized;
        t.n2 = normalToLocal.MultiplyVector(source.n2).normalized;
        t.n3 = normalToLocal.MultiplyVector(source.n3).normalized;
        t.surface = surfaceBase + source.surface;
        t.strip = stripBase + source.strip;
        // A mirroring transform turns a triangle's winding over; the normals already map to the outward side.
        // A quad keeps its corner order (its strip depends on it); its polygons are wound to match instead.
        if (reverse && !t.quad)
        {
            (t.p1, t.p2) = (t.p2, t.p1);
            (t.n1, t.n2) = (t.n2, t.n1);
            (t.uv1, t.uv2) = (t.uv2, t.uv1);
            t.p3 = t.p2; t.n3 = t.n2; t.uv3 = t.uv2;
        }
        return t;
    }

    /// <summary>
    /// The solid of the host's last bake, computed on demand when no bake has run since load. Consumed by
    /// another bake that uses the host as an input (inputs re-bake before what is built from them, so a
    /// fresh outer bake sees a fresh inner solid).
    /// </summary>
    CsgSolid GetOrComputeSolid()
    {
        if (_host.BooleanBase == null) return new CsgSolid(new List<CsgPolygon>()); // not configured yet

        if (_bakedSolid == null)
            _bakedSolid = ComputeSolid(out _bakedActiveFaces, out _bakedUvScale);
        return _bakedSolid;
    }

    Vector3[] ToLocal(Transform src, Vector3[] localCorners)
    {
        var dst = new Vector3[localCorners.Length];
        for (int i = 0; i < localCorners.Length; i++)
            dst[i] = _host.transform.InverseTransformPoint(src.TransformPoint(localCorners[i]));
        return dst;
    }

    Vector3[][] PartFrames(GreyboxCompound compound)
    {
        var frames = new Vector3[compound.Parts.Count][];
        for (int i = 0; i < frames.Length && i * 6 < k_PartFaceRange; i++)
            if (compound.Parts[i] is Greybox box) frames[i] = ToLocal(box.transform, box.Corners);
        return frames;
    }

    void AddBoxPolygons(List<CsgPolygon> dst, Vector3[] corners, int faceTagBase, bool uniformTag = false,
        bool[] visibility = null, bool positionDiagonal = false)
    {
        // A reflected transform or reparented corner array must still describe an outward solid.
        float volume = 0f;
        Vector3 origin = corners[0];
        for (int face = 0; face < 6; face++)
        {
            Vector3 a = corners[s_faceCorners[face, 0]] - origin;
            Vector3 b = corners[s_faceCorners[face, 1]] - origin;
            Vector3 c = corners[s_faceCorners[face, 2]] - origin;
            Vector3 d = corners[s_faceCorners[face, 3]] - origin;
            volume += Vector3.Dot(a, Vector3.Cross(b, c)) + Vector3.Dot(a, Vector3.Cross(c, d));
        }
        bool reverse = volume < 0f;
        for (int face = 0; face < 6; face++)
        {
            Vector3 q0 = corners[s_faceCorners[face, 0]];
            Vector3 q1 = corners[s_faceCorners[face, 1]];
            Vector3 q2 = corners[s_faceCorners[face, 2]];
            Vector3 q3 = corners[s_faceCorners[face, 3]];
            int tag = uniformTag ? faceTagBase : faceTagBase + face;
            if (visibility != null && !visibility[face]) tag = k_HiddenSubjectFace;
            if (positionDiagonal && UsesOtherDiagonal(q0, q1, q2, q3))
                (q0, q1, q2, q3) = (q1, q2, q3, q0);
            AddTriangle(dst, q0, reverse ? q2 : q1, reverse ? q1 : q2, tag);
            AddTriangle(dst, q0, reverse ? q3 : q2, reverse ? q2 : q3, tag);
        }
    }

    // Generic direction: two distinct corners almost never project to the same value on it.
    static readonly Vector3 k_DiagonalOrder = new Vector3(1f, 1.6180339f, 2.4142136f);

    /// <summary>
    /// True when a quad's diagonal is q1-q3 rather than q0-q2, chosen from corner positions only: the diagonal
    /// through the corner lowest along <see cref="k_DiagonalOrder"/>. Two linked boxes list their shared face
    /// with different corner indices, so splitting by index can give them different diagonals; on a non-planar
    /// face that leaves a thin gap between the two solids, which a union keeps as faces inside the result.
    /// </summary>
    static bool UsesOtherDiagonal(Vector3 q0, Vector3 q1, Vector3 q2, Vector3 q3)
    {
        float d0 = Vector3.Dot(q0, k_DiagonalOrder), d1 = Vector3.Dot(q1, k_DiagonalOrder);
        float d2 = Vector3.Dot(q2, k_DiagonalOrder), d3 = Vector3.Dot(q3, k_DiagonalOrder);
        return Mathf.Min(d1, d3) < Mathf.Min(d0, d2);
    }

    void AddMeshPolygons(List<CsgPolygon> dst, GreyPrimitive src, int tag, int levelOffset = 0)
    {
        // An input that is itself cut is read from its bake, whatever its type.
        if (src.IsBooleanSolid)
        {
            AddResultPolygons(dst, src, tag == k_SubjectBodyTag, tag, levelOffset, keepBoxFaceTags: false);
            return;
        }
        if (src is Greybox box)
        {
            AddBoxPolygons(dst, ToLocal(box.transform, box.Corners), tag, uniformTag: true,
                visibility: tag == k_SubjectBodyTag ? box.VisibleFaces : null);
            return;
        }
        if (src is GreyboxCompound compound)
        {
            AddCompoundPolygons(dst, compound, tag, levelOffset, partFrames: null);
            return;
        }
        if (src.HasSolidPatches)
        {
            AddCurvedPolygons(dst, src, tag, null, null, false);
            return;
        }
        var mf = src.GetComponent<MeshFilter>();
        var mesh = mf != null ? mf.sharedMesh : null;
        if (mesh == null)
        {
            Debug.LogError($"[GreyBoolean] '{src.name}' has no mesh.");
            return;
        }

        var verts = mesh.vertices;
        var tris = mesh.triangles;
        bool reverse = ReversesWinding(src.transform);
        for (int i = 0; i < tris.Length; i += 3)
        {
            Vector3 a = _host.transform.InverseTransformPoint(src.transform.TransformPoint(verts[tris[i]]));
            Vector3 b = _host.transform.InverseTransformPoint(src.transform.TransformPoint(verts[tris[i + 1]]));
            Vector3 c = _host.transform.InverseTransformPoint(src.transform.TransformPoint(verts[tris[i + 2]]));
            AddTriangle(dst, a, reverse ? c : b, reverse ? b : c, tag);
        }
    }

    /// <summary>
    /// Unions a compound's parts. With <paramref name="partFrames"/> (the compound is a direct input of
    /// the host), each Greybox part keeps per-face tags and its corners are stored at its part index so
    /// the mesh pass can rebuild its faces in their own frames; nested compounds and non-box parts use
    /// the body <paramref name="tag"/>.
    /// </summary>
    void AddCompoundPolygons(List<CsgPolygon> dst, GreyboxCompound compound, int tag, int levelOffset, Vector3[][] partFrames)
    {
        var solid = new CsgSolid(new List<CsgPolygon>());
        int partFaceBase = tag == k_SubjectBodyTag ? k_SubjectPartFaceBase : k_OperatorPartFaceBase;
        for (int i = 0; i < compound.Parts.Count; i++)
        {
            var part = compound.Parts[i];
            if (part == null) continue; // Deleted pieces no longer contribute to the input.
            var polygons = new List<CsgPolygon>();
            if (partFrames != null && part is Greybox box && !part.IsBooleanSolid && i * 6 < k_PartFaceRange)
            {
                var corners = ToLocal(box.transform, box.Corners);
                partFrames[i] = corners;
                AddBoxPolygons(polygons, corners, partFaceBase + i * 6,
                    visibility: tag == k_SubjectBodyTag ? box.VisibleFaces : null, positionDiagonal: true);
            }
            else if (part is Greybox partBox && !part.IsBooleanSolid)
                AddBoxPolygons(polygons, ToLocal(partBox.transform, partBox.Corners), tag, uniformTag: true,
                    visibility: tag == k_SubjectBodyTag ? partBox.VisibleFaces : null, positionDiagonal: true);
            else
                AddMeshPolygons(polygons, part, tag, levelOffset);
            solid = CsgSolid.Union(solid, new CsgSolid(polygons));
            if (tag == k_SubjectBodyTag) levelOffset += CutCount(part);
        }
        dst.AddRange(solid.polygons);
    }

    bool ReversesWinding(Transform source)
    {
        Vector3 x = _host.transform.InverseTransformVector(source.TransformVector(Vector3.right));
        Vector3 y = _host.transform.InverseTransformVector(source.TransformVector(Vector3.up));
        Vector3 z = _host.transform.InverseTransformVector(source.TransformVector(Vector3.forward));
        return Vector3.Dot(x, Vector3.Cross(y, z)) < 0f;
    }

    static void AddTriangle(List<CsgPolygon> dst, Vector3 a, Vector3 b, Vector3 c, int tag)
    {
        if (CsgPlane.TryFromPoints(a, b, c, out var plane))
            dst.Add(new CsgPolygon(new List<Vector3>(3) { a, b, c }, tag, plane));
    }

    static bool IsSubjectFaceTag(int tag) =>
        (tag >= 0 && tag < 6) || (tag >= k_SubjectPartFaceBase && tag < k_SubjectPartFaceBase + k_PartFaceRange);

    static bool IsOperatorTag(int tag) =>
        (tag >= k_OperatorFaceBase && tag < k_OperatorFaceBase + 6) || tag == k_OperatorBodyTag
        || (tag >= k_OperatorPartFaceBase && tag < k_OperatorPartFaceBase + k_PartFaceRange);

    static bool IsCutLevelTag(int tag) => tag >= k_CutLevelBase && tag < k_SubjectPartFaceBase;

    /// <summary>
    /// Adds the exact CSG polygons of the solid another bake left (<paramref name="input"/> is a Boolean
    /// Result or a primitive cut in place), mapped into the host's local space.
    /// When <paramref name="keepSubjectFaceTags"/> (the input is our Subject), the level identity of every
    /// fragment is preserved so materials inherit through the chain: Subject faces and Subject body stay
    /// level 0, already-frozen inner cuts (>= k_CutLevelBase) keep their level, and the faces of the input's
    /// last Operator are frozen to <c>k_CutLevelBase + CutCount(input)</c>. When the input is our Operator,
    /// every fragment collapses to <paramref name="bodyTag"/> — one new cut level.
    /// </summary>
    void AddResultPolygons(List<CsgPolygon> dst, GreyPrimitive input, bool keepSubjectFaceTags, int bodyTag,
        int levelOffset = 0, bool keepBoxFaceTags = true)
    {
        GreyBooleanBake src = input.BooleanBake;
        int frozenLevel = keepSubjectFaceTags ? k_CutLevelBase + CutCount(input) + levelOffset : 0;
        var solid = src.GetOrComputeSolid();
        bool reverse = ReversesWinding(input.transform);
        Matrix4x4 toLocal = _host.transform.worldToLocalMatrix * input.transform.localToWorldMatrix;
        Matrix4x4 normalToLocal = toLocal.inverse.transpose;
        // Source patches of the input's curved inputs are copied into this bake's table, once each.
        int surfaceBase = _sourceSurfaces, stripBase = _sourceStrips;
        _sourceSurfaces += src._sourceSurfaces;
        _sourceStrips += src._sourceStrips;
        using var copiedScope = DictionaryPool<int, int>.Get(out var copiedSources);
        foreach (var p in solid.polygons)
        {
            var verts = new List<Vector3>(p.verts.Count);
            for (int i = 0; i < p.verts.Count; i++)
                verts.Add(toLocal.MultiplyPoint3x4(p.verts[i]));
            if (reverse) verts.Reverse();

            // XXX: the source plane is carried over, not refit from the moved verts. Fragments are full of
            // near-coincident verts, so a refit from 3 of them can tilt the plane by metres, and the wrong
            // plane cracks the next subtraction's BSP and keeps cutter faces outside the subject.
            Vector3 normal = normalToLocal.MultiplyVector(p.plane.normal).normalized;
            var plane = new CsgPlane(normal, Vector3.Dot(normal, toLocal.MultiplyPoint3x4(p.plane.normal * p.plane.w)));

            // A fragment of a curved input is retagged by the role of its source patch.
            bool curved = p.tag >= k_SourceBase;
            int sourceTag = curved ? src._sources[p.tag - k_SourceBase].role : p.tag;
            int tag;
            if (!keepSubjectFaceTags)
                tag = bodyTag;                                        // src is the Operator: one new cut
            else if (IsSubjectFaceTag(sourceTag) && !keepBoxFaceTags)
                tag = sourceTag < 6 && src._bakedActiveFaces != null && !src._bakedActiveFaces[sourceTag] ? k_HiddenSubjectFace : bodyTag;
            else if (IsSubjectFaceTag(sourceTag) || sourceTag == k_SubjectBodyTag || sourceTag == k_HiddenSubjectFace)
                tag = sourceTag;                                      // Subject-derived (level 0)
            else if (IsCutLevelTag(sourceTag))
                tag = sourceTag + levelOffset;                        // inner cut within this subject group
            else
                tag = frozenLevel;                                    // src's own Operator -> freeze its level

            if (curved)
            {
                if (!copiedSources.TryGetValue(p.tag, out int copied))
                {
                    var patch = Transformed(src._sources[p.tag - k_SourceBase].patch, toLocal, normalToLocal, reverse, surfaceBase, stripBase);
                    copied = AddSourcePolygons(null, patch, tag);
                    copiedSources.Add(p.tag, copied);
                }
                // Legitimate filter: a source patch that collapses in the host's space has no fragments worth keeping.
                if (copied < 0) continue;
                tag = copied;
            }

            dst.Add(new CsgPolygon(verts, tag, plane));
        }
    }

    /// <summary>
    /// Cut levels in a node's solid: those of the solid it is cut from (a Boolean Result's Subject, a
    /// compound's parts), then its own.
    /// </summary>
    static int CutCount(GreyPrimitive node)
    {
        if (node == null) return 0; // A deleted Subject has no cuts.
        int count = node.BooleanLevelCount;
        GreyPrimitive below = node.BooleanBase;
        if (below != node) count += CutCount(below);
        else if (node is GreyboxCompound compound)
            foreach (var part in compound.Parts) if (part != null) count += CutCount(part);
        return count;
    }

    /// <summary>The cut material of every cut level of the host, in level order (see <see cref="CutCount"/>).</summary>
    public List<Material> CollectCutMaterials()
    {
        var materials = new List<Material>(4);
        CollectCutMaterials(_host, materials);
        return materials;
    }

    static void CollectCutMaterials(GreyPrimitive node, List<Material> materials)
    {
        if (node == null) return; // A deleted Subject has no cuts.
        GreyPrimitive below = node.BooleanBase;
        if (below != node) CollectCutMaterials(below, materials);
        else if (node is GreyboxCompound compound)
            foreach (var part in compound.Parts) if (part != null) CollectCutMaterials(part, materials);
        node.CollectOwnCutMaterials(materials);
    }

    // The input at the bottom of a Subject chain (Result -> Result -> ... -> input).
    static GreyPrimitive InnermostSubject(GreyPrimitive node)
    {
        while (node != null && node.BooleanBase != node) node = node.BooleanBase;
        return node;
    }

    // ─── Mesh output: group fragments per source face, mesh each as a grid in its own frame ──

    void BuildMesh(Mesh mesh, CsgSolid solid, bool[] activeFaces, float uvScale)
    {
        float density = ComputeEffectiveDensity(); // vertices per world meter; 0 = outline vertices only

        var polys = new List<CsgPolygon>();
        // Fragments of curved inputs go by their source patches (see the curved pass below), not by box face.
        var curvedPolys = new List<CsgPolygon>();
        foreach (var p in solid.polygons)
        {
            if (p.tag >= k_SourceBase)
            {
                if (_sources[p.tag - k_SourceBase].role != k_HiddenSubjectFace) curvedPolys.Add(p);
                continue;
            }
            if (p.tag == k_HiddenSubjectFace || (p.tag >= 0 && p.tag < 6 && activeFaces != null && !activeFaces[p.tag])) continue;
            polys.Add(p);
        }

        var groups = GroupSurfaces(polys);

        // Each cut level (the faces one Operator carved) can carry its own material, preserved through
        // further booleans. Every level that has an assigned material gets its own submesh/slot, in
        // level order (innermost first); the Subject and any unassigned cut levels share slot 0. With
        // no cut materials anywhere this is a single submesh, exactly as before. The collider pass
        // (SubdivisionSuppressed) never splits — collision doesn't care about slots.
        var cutMats = CollectCutMaterials();       // index 0 => level 1 .. up to the outermost cut
        int levels  = cutMats.Count;               // == CutCount(_host)

        var slotForLevel = new int[levels + 1];    // cut level (0..N) -> submesh slot
        int slotCount = 1;                         // slot 0 = Subject + unassigned cuts
        for (int lvl = 1; lvl <= levels; lvl++)
            slotForLevel[lvl] = cutMats[lvl - 1] != null ? slotCount++ : 0;

        bool split = !SubdivisionSuppressed && slotCount > 1;

        var verts   = new List<Vector3>();
        var normals = new List<Vector3>();
        var uvs     = new List<Vector2>();
        var slotTris = new List<int>[split ? slotCount : 1];
        for (int i = 0; i < slotTris.Length; i++) slotTris[i] = new List<int>();

        var localToWorld = _host.transform.localToWorldMatrix;
        foreach (var group in groups)
        {
            int slot = split ? slotForLevel[GroupLevel(group, polys, levels)] : 0;
            EmitSurface(group, polys, localToWorld, density, uvScale, verts, normals, uvs, slotTris[slot]);
        }

        if (curvedPolys.Count > 0)
        {
            using var sharedScope = DictionaryPool<(Vector3, int), int>.Get(out var sharedVertices);
            // The cut part of a curved input comes as strips of quads, each rebuilt as one surface; the
            // untouched part comes as triangles, emitted as they are.
            var strips = new Dictionary<int, List<CsgPolygon>>();
            var stripOrder = new List<int>();
            // The triangles of each flat face (a pipe's cap), as indices into curvedPolys, by surface id.
            var flatFaces = new Dictionary<int, List<int>>();
            var flatOrder = new List<int>();
            for (int i = 0; i < curvedPolys.Count; i++)
            {
                var polygon = curvedPolys[i];
                var source = _sources[polygon.tag - k_SourceBase];
                if (!source.patch.quad && source.patch.flat)
                {
                    if (!flatFaces.TryGetValue(source.patch.surface, out var face))
                    {
                        face = new List<int>(16);
                        flatFaces.Add(source.patch.surface, face);
                        flatOrder.Add(source.patch.surface);
                    }
                    face.Add(i);
                    continue;
                }
                if (!source.patch.quad)
                {
                    int slot = split ? slotForLevel[RoleLevel(source.role, levels)] : 0;
                    EmitCurvedTriangle(polygon, source, uvScale, sharedVertices, verts, normals, uvs, slotTris[slot]);
                    continue;
                }
                if (!strips.TryGetValue(source.patch.strip, out var fragments))
                {
                    fragments = new List<CsgPolygon>(8);
                    strips.Add(source.patch.strip, fragments);
                    stripOrder.Add(source.patch.strip);
                }
                fragments.Add(polygon);
            }
            foreach (int strip in stripOrder)
            {
                var fragments = strips[strip];
                int role = _sources[fragments[0].tag - k_SourceBase].role;
                int slot = split ? slotForLevel[RoleLevel(role, levels)] : 0;
                EmitCurvedStrip(fragments, role, localToWorld, density, uvScale, sharedVertices, verts, normals, uvs, slotTris[slot]);
            }
            foreach (int surface in flatOrder)
            {
                var face = flatFaces[surface];
                int role = _sources[curvedPolys[face[0]].tag - k_SourceBase].role;
                int slot = split ? slotForLevel[RoleLevel(role, levels)] : 0;
                EmitFlatFace(face, curvedPolys, localToWorld, density, uvScale, sharedVertices, verts, normals, uvs, slotTris[slot]);
            }
        }

        // Clear(false) drops the vertex layout, so a UV channel from an earlier bake doesn't stay serialized.
        mesh.Clear(false);
        if (verts.Count > 65535) mesh.indexFormat = IndexFormat.UInt32;
        mesh.SetVertices(verts);
        mesh.SetNormals(normals);
        // A 0 UV tile scale on the subject Greybox means no UVs (a Planar UV projection still adds them).
        if (uvScale != 0f) mesh.SetUVs(0, uvs);
        mesh.subMeshCount = slotTris.Length;
        for (int i = 0; i < slotTris.Length; i++)
            mesh.SetTriangles(slotTris[i], i);
    }

    // The cut level a surface belongs to: 0 = Subject-derived, N (== immediateLevel) = the host's
    // own Operator, 1..N-1 = an inner Operator frozen into the chain. A group shares one source, so
    // the first decisive tag classifies the whole group.
    static int GroupLevel(List<int> group, List<CsgPolygon> polys, int immediateLevel)
    {
        foreach (int pi in group)
        {
            int tag = polys[pi].tag;
            if (IsSubjectFaceTag(tag) || tag == k_SubjectBodyTag) return 0;
            if (IsOperatorTag(tag)) return immediateLevel;
            if (IsCutLevelTag(tag)) return tag - k_CutLevelBase;
        }
        return 0;
    }

    // The cut level of a curved input's source patch, from its role (see GroupLevel).
    static int RoleLevel(int role, int immediateLevel)
    {
        if (role == k_OperatorBodyTag) return immediateLevel;
        return IsCutLevelTag(role) ? role - k_CutLevelBase : 0;
    }

    /// <summary>
    /// Emits one untouched triangle of a curved input (or a fragment of one) as a triangle fan. Each
    /// vertex takes its normal, and on a Subject surface its UV, from the source triangle by position.
    /// A cut surface is box-projected like every other cut. Vertices are shared within one surface of the input.
    /// </summary>
    static void EmitCurvedTriangle(CsgPolygon polygon, in Source source, float uvScale, Dictionary<(Vector3, int), int> sharedVertices,
        List<Vector3> verts, List<Vector3> normals, List<Vector2> uvs, List<int> tris)
    {
        CsgSourcePatch t = source.patch;
        Vector3 planeNormal = polygon.plane.normal;
        Vector3 edgeB = t.p1 - t.p0, edgeC = t.p2 - t.p0;
        // A cutter's faces end up inside-out on the result.
        bool insideOut = Vector3.Dot(Vector3.Cross(edgeB, edgeC), planeNormal) < 0f;
        bool textured = source.role == k_SubjectBodyTag;
        int shareKey = ShareKey(t.surface, textured, planeNormal, insideOut);

        double bb = Dot(edgeB, edgeB), bc = Dot(edgeB, edgeC), cc = Dot(edgeC, edgeC);
        double denominator = bb * cc - bc * bc;

        int count = polygon.verts.Count;
        Span<int> indices = count <= 32 ? stackalloc int[count] : new int[count];
        for (int i = 0; i < count; i++)
        {
            Vector3 position = polygon.verts[i];
            if (!sharedVertices.TryGetValue((position, shareKey), out int index))
            {
                // Barycentric weights of the position in the source triangle.
                Vector3 offset = position - t.p0;
                double ob = Dot(offset, edgeB), oc = Dot(offset, edgeC);
                float weightB = (float)((cc * ob - bc * oc) / denominator);
                float weightC = (float)((bb * oc - bc * ob) / denominator);
                float weightA = 1f - weightB - weightC;
                Vector3 normal = (weightA * t.n0 + weightB * t.n1 + weightC * t.n2).normalized;
                index = verts.Count;
                verts.Add(position);
                normals.Add(insideOut ? -normal : normal);
                uvs.Add(textured ? weightA * t.uv0 + weightB * t.uv1 + weightC * t.uv2 : BoxProjectUv(position, planeNormal, uvScale));
                sharedVertices.Add((position, shareKey), index);
            }
            indices[i] = index;
        }
        for (int k = 1; k + 1 < count; k++)
        {
            tris.Add(indices[0]);
            tris.Add(indices[k]);
            tris.Add(indices[k + 1]);
        }
    }

    // Vertices are shared within one surface of an input, between fragments that face the same way and,
    // when box-projected, project along the same axis.
    static int ShareKey(int surface, bool textured, Vector3 facing, bool insideOut)
    {
        float ax = Mathf.Abs(facing.x), ay = Mathf.Abs(facing.y), az = Mathf.Abs(facing.z);
        int projection = textured ? 3 : ax >= ay && ax >= az ? 0 : ay >= az ? 1 : 2;
        return ((surface * 4 + projection) << 1) | (insideOut ? 1 : 0);
    }

    /// <summary>
    /// Emits one flat face of a curved input (a pipe's cap) from its CSG fragments. A face the cut did not
    /// reach keeps the input's own triangles. A cut face is rebuilt as one planar surface, like any face
    /// without a source box face, with the UVs of a cut; if that fails it keeps its exact fragments.
    /// </summary>
    void EmitFlatFace(List<int> face, List<CsgPolygon> polys, Matrix4x4 localToWorld, float density, float uvScale,
        Dictionary<(Vector3, int), int> sharedVertices, List<Vector3> verts, List<Vector3> normals, List<Vector2> uvs, List<int> tris)
    {
        bool cut = false;
        foreach (int index in face)
            if (!IsWholeSourceTriangle(polys[index])) { cut = true; break; }
        if (!cut)
        {
            foreach (int index in face)
                EmitCurvedTriangle(polys[index], _sources[polys[index].tag - k_SourceBase], uvScale, sharedVertices, verts, normals, uvs, tris);
            return;
        }

        if (TryMeshPlanarSurface(_host.name, face, polys, localToWorld, SnapUnit(face, polys), density, uvScale,
                verts, normals, uvs, tris, out string error)) return;

        // Keep the exact solid intact if the face cannot be remeshed.
        Debug.LogWarning($"[GreyBoolean] '{_host.name}': {error} Using the exact source polygons for this face.", _host);
        foreach (int index in face)
        {
            var polygon = polys[index];
            int first = verts.Count;
            foreach (var vertex in polygon.verts) AddVert(vertex, polygon.plane.normal, uvScale, verts, normals, uvs);
            for (int k = 1; k + 1 < polygon.verts.Count; k++)
            { tris.Add(first); tris.Add(first + k); tris.Add(first + k + 1); }
        }
    }

    /// <summary>True when a fragment of a curved input's triangle is that whole triangle, untouched by the cut.</summary>
    bool IsWholeSourceTriangle(CsgPolygon polygon)
    {
        if (polygon.verts.Count != 3) return false;
        CsgSourcePatch patch = _sources[polygon.tag - k_SourceBase].patch;
        foreach (var vertex in polygon.verts)
            if (vertex != patch.p0 && vertex != patch.p1 && vertex != patch.p2) return false;
        return true;
    }

    /// <summary>
    /// Rebuilds the surface of one strip of quads of a curved input from its CSG fragments, the way a box
    /// face is rebuilt: see <see cref="TryMeshStrip"/>. A strip that cannot be rebuilt keeps its exact fragments.
    /// </summary>
    void EmitCurvedStrip(List<CsgPolygon> fragments, int role, Matrix4x4 localToWorld, float density, float uvScale,
        Dictionary<(Vector3, int), int> sharedVertices, List<Vector3> verts, List<Vector3> normals, List<Vector2> uvs, List<int> tris)
    {
        int count = 0;
        foreach (var fragment in fragments)
            count = Mathf.Max(count, _sources[fragment.tag - k_SourceBase].patch.stripIndex + 1);
        // Frames of the strip's quads that still have fragments, by their place in the strip.
        var frames = new FaceFrame[count];
        var patches = new CsgSourcePatch[count];
        var present = new bool[count];
        bool framed = true;
        foreach (var fragment in fragments)
        {
            var patch = _sources[fragment.tag - k_SourceBase].patch;
            if (present[patch.stripIndex]) continue;
            present[patch.stripIndex] = true;
            patches[patch.stripIndex] = patch;
            framed &= FaceFrame.TryCreate(patch.p0, patch.p1, patch.p2, patch.p3, out frames[patch.stripIndex]);
        }

        string error = "A quad of a curved surface is collapsed or folded.";
        if (framed && TryMeshStrip(fragments, frames, patches, present, role == k_SubjectBodyTag, localToWorld, density, uvScale,
                sharedVertices, verts, normals, uvs, tris, out error)) return;

        // Keep the exact solid intact if the strip cannot be remeshed.
        Debug.LogWarning($"[GreyBoolean] '{_host.name}': {error} Using the exact source polygons for this curved surface.", _host);
        foreach (var polygon in fragments)
        {
            int first = verts.Count;
            foreach (var vertex in polygon.verts) AddVert(vertex, polygon.plane.normal, uvScale, verts, normals, uvs);
            for (int k = 1; k + 1 < polygon.verts.Count; k++)
            { tris.Add(first); tris.Add(first + k); tris.Add(first + k + 1); }
        }
    }

    /// <summary>
    /// Meshes one strip of quads as one surface. Every fragment is mapped into the strip's 2D frame (X along
    /// the strip, one nominal quad length per quad; Y across it) through its own quad's parameter space, the
    /// fragments are unioned into one outline, and the outline is clipped by a grid fitted to it: a line at
    /// every joint of the strip (the surface bends there), the cells an uncut quad is rendered with between
    /// them, and lines through the cut corners. A Subject surface keeps the input's own cells; a cut
    /// surface is divided at the cell size the density gives, like every other face of the result. Each grid
    /// point goes back onto the CSG surface of its quad and takes its normal, and on a Subject surface its
    /// UV, from that quad's corners.
    /// </summary>
    bool TryMeshStrip(List<CsgPolygon> fragments, FaceFrame[] frames, CsgSourcePatch[] patches, bool[] present,
        bool textured, Matrix4x4 localToWorld, float density, float uvScale, Dictionary<(Vector3, int), int> sharedVertices,
        List<Vector3> verts, List<Vector3> normals, List<Vector2> uvs, List<int> tris, out string error)
    {
        int reference = Array.IndexOf(present, true);
        float lengthAlong = frames[reference].lengthA, lengthAcross = frames[reference].lengthB;
        double unit = SnapUnit(fragments);

        var outlines = new List<Vector2[]>(fragments.Count);
        using var sourceLease = DictionaryPool<IntPoint, Vector3>.Get(out var sourceVertices);
        Vector3 facing = Vector3.zero;
        foreach (var fragment in fragments)
        {
            int index = _sources[fragment.tag - k_SourceBase].patch.stripIndex;
            var frame = frames[index];
            if (index == reference && facing == Vector3.zero) facing = fragment.plane.normal;
            bool firstHalf = frame.InFirstHalf(Centroid(fragment.verts));
            var points = new Vector2[fragment.verts.Count];
            for (int k = 0; k < points.Length; k++)
            {
                Vector3 vertex = fragment.verts[k];
                Vector2 ab = frame.Project(vertex, firstHalf);
                points[k] = new Vector2((index + ab.x / frame.lengthA) * lengthAlong, ab.y / frame.lengthB * lengthAcross);
                sourceVertices.TryAdd(Snap(points[k], unit), vertex);
            }
            outlines.Add(points);
        }

        int cellsAlong = textured ? Mathf.Max(1, patches[reference].cellsA)
            : Segments(frames[reference].WorldLengthA(localToWorld), density);
        int cellsAcross = textured ? Mathf.Max(1, patches[reference].cellsB)
            : Segments(frames[reference].WorldLengthB(localToWorld), density);
        double targetAlong = density > 0f ? lengthAlong / unit / cellsAlong : 0d;
        double targetAcross = density > 0f ? lengthAcross / unit / cellsAcross : 0d;
        var joints = new List<long>(frames.Length);
        for (int k = 1; k < frames.Length; k++) joints.Add((long)Math.Round(k * (double)lengthAlong / unit));
        if (!GreyFaceOutline.TryBuild(outlines, unit, out var outline, out error)
            || !outline.TryTriangulate(targetAlong, targetAcross, out var points2D, out var indices, out error, joints))
            return false;

        // The triangulation faces the frame's normal; fragments that face the other way turn it over. A
        // cutter's faces are inside-out on the result, so their normals turn over too.
        bool flip = Vector3.Dot(frames[reference].Normal, facing) < 0f;
        var referencePatch = patches[reference];
        bool insideOut = Vector3.Dot(referencePatch.n0 + referencePatch.n1 + referencePatch.n2 + referencePatch.n3, facing) < 0f;

        var vertexIndex = new int[points2D.Count];
        for (int i = 0; i < points2D.Count; i++)
        {
            Vector2 point = outline.ToVector(points2D[i]);
            float along = point.x / lengthAlong;
            int index = Mathf.Clamp(Mathf.FloorToInt(along), 0, frames.Length - 1);
            // A point on a joint belongs to both neighbours; take the one that still has surface.
            if (!present[index])
            {
                if (index > 0 && present[index - 1]) index--;
                else if (index + 1 < frames.Length && present[index + 1]) index++;
                else { error = "A grid point of a curved surface lies outside its quads."; return false; }
            }
            float a = Mathf.Clamp01(along - index), b = Mathf.Clamp01(point.y / lengthAcross);
            var frame = frames[index];
            var patch = patches[index];
            if (!sourceVertices.TryGetValue(points2D[i], out Vector3 position))
                position = frame.OnCsgSurface(new Vector2(a * frame.lengthA, b * frame.lengthB));

            Vector3 faceNormal = flip ? -frame.Normal : frame.Normal;
            int shareKey = ShareKey(patch.surface, textured, faceNormal, insideOut);
            if (!sharedVertices.TryGetValue((position, shareKey), out int vertex))
            {
                float w0 = (1f - a) * (1f - b), w1 = a * (1f - b), w2 = a * b, w3 = (1f - a) * b;
                Vector3 normal = (w0 * patch.n0 + w1 * patch.n1 + w2 * patch.n2 + w3 * patch.n3).normalized;
                vertex = verts.Count;
                verts.Add(position);
                normals.Add(insideOut ? -normal : normal);
                uvs.Add(textured ? w0 * patch.uv0 + w1 * patch.uv1 + w2 * patch.uv2 + w3 * patch.uv3
                    : BoxProjectUv(position, faceNormal, uvScale));
                sharedVertices.Add((position, shareKey), vertex);
            }
            vertexIndex[i] = vertex;
        }
        for (int i = 0; i < indices.Count; i += 3)
        {
            tris.Add(vertexIndex[indices[i]]);
            tris.Add(vertexIndex[indices[i + (flip ? 2 : 1)]]);
            tris.Add(vertexIndex[indices[i + (flip ? 1 : 2)]]);
        }
        return true;
    }

    static double SnapUnit(List<CsgPolygon> polygons)
    {
        float magnitude = 0f;
        foreach (var polygon in polygons)
            foreach (var vertex in polygon.verts)
                magnitude = Mathf.Max(magnitude, Mathf.Abs(vertex.x), Mathf.Abs(vertex.y), Mathf.Abs(vertex.z));
        return Math.Max(2e-5d, magnitude * 2e-6d);
    }

    void EmitSurface(List<int> group, List<CsgPolygon> polys, Matrix4x4 localToWorld, float density, float uvScale,
        List<Vector3> verts, List<Vector3> normals, List<Vector2> uvs, List<int> tris)
    {
        double unit = SnapUnit(group, polys);
        string error;
        bool meshed = TryGetFaceFrame(polys[group[0]].tag, out var frame)
            ? TryMeshBoxFace(_host.name, group, polys, frame, localToWorld, unit, density, uvScale, verts, normals, uvs, tris, out error)
            : TryMeshPlanarSurface(_host.name, group, polys, localToWorld, unit, density, uvScale, verts, normals, uvs, tris, out error);
        if (meshed) return;

        // Keep the exact solid intact if an authoring outline cannot be remeshed.
        Debug.LogWarning($"[GreyBoolean] '{_host.name}': {error} Using the exact source polygons for this face.", _host);
        foreach (int index in group)
        {
            var polygon = polys[index];
            int first = verts.Count;
            foreach (var vertex in polygon.verts) AddVert(vertex, polygon.plane.normal, uvScale, verts, normals, uvs);
            for (int k = 1; k + 1 < polygon.verts.Count; k++)
            { tris.Add(first); tris.Add(first + k); tris.Add(first + k + 1); }
        }
    }

    // Faces that fail to remesh are written here (project-local, not versioned) for offline replay.
    const string k_FaceDumpFolder = "Library/GreyBooleanFailures";

    /// <summary>
    /// Writes a failed face's 2D fragments, snap unit and grid targets (the exact inputs of
    /// <see cref="GreyFaceOutline.TryBuild"/> and <see cref="GreyFaceOutline.TryTriangulate"/>) plus the
    /// fragments' 3D vertices as JSON under <see cref="k_FaceDumpFolder"/>, one file per result and face
    /// (the latest failure wins), and appends the file path to <paramref name="error"/>.
    /// </summary>
    static void WriteFaceDump(string resultName, List<int> group, List<CsgPolygon> polys, List<Vector2[]> fragments,
        double unit, double targetA, double targetB, ref string error)
    {
        try
        {
            int tag = polys[group[0]].tag;
            string folder = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(Application.dataPath), k_FaceDumpFolder);
            System.IO.Directory.CreateDirectory(folder);
            string fileName = resultName;
            foreach (char invalid in System.IO.Path.GetInvalidFileNameChars()) fileName = fileName.Replace(invalid, '_');
            string path = System.IO.Path.Combine(folder, $"{fileName}_tag{tag}.json");

            var culture = System.Globalization.CultureInfo.InvariantCulture;
            var json = new System.Text.StringBuilder();
            json.Append("{\"result\":\"").Append(JsonEscape(resultName)).Append("\",");
            json.Append("\"tag\":").Append(tag).Append(',');
            json.Append("\"error\":\"").Append(JsonEscape(error)).Append("\",");
            json.Append("\"unit\":").Append(unit.ToString("R", culture)).Append(',');
            json.Append("\"targetA\":").Append(targetA.ToString("R", culture)).Append(',');
            json.Append("\"targetB\":").Append(targetB.ToString("R", culture)).Append(',');
            json.Append("\"fragments\":[");
            for (int i = 0; i < fragments.Count; i++)
            {
                if (i > 0) json.Append(',');
                json.Append('[');
                var fragment = fragments[i];
                for (int k = 0; k < fragment.Length; k++)
                {
                    if (k > 0) json.Append(',');
                    json.Append('[').Append(fragment[k].x.ToString("R", culture)).Append(',')
                        .Append(fragment[k].y.ToString("R", culture)).Append(']');
                }
                json.Append(']');
            }
            json.Append("],\"fragments3d\":[");
            for (int i = 0; i < group.Count; i++)
            {
                if (i > 0) json.Append(',');
                json.Append('[');
                var polygon = polys[group[i]];
                for (int k = 0; k < polygon.verts.Count; k++)
                {
                    if (k > 0) json.Append(',');
                    json.Append('[').Append(polygon.verts[k].x.ToString("R", culture)).Append(',')
                        .Append(polygon.verts[k].y.ToString("R", culture)).Append(',')
                        .Append(polygon.verts[k].z.ToString("R", culture)).Append(']');
                }
                json.Append(']');
            }
            json.Append("]}");
            System.IO.File.WriteAllText(path, json.ToString());
            error += $" Fragments written to {path}.";
        }
        catch (Exception exception)
        {
            Debug.LogException(exception);
        }
    }

    static string JsonEscape(string text) => text.Replace("\\", "\\\\").Replace("\"", "\\\"");

    // Outline snap length (local units): above the float noise of CSG split vertices at the surface's
    // distance from the origin. Seam vertices that still disagree by a few units are welded by the outline.
    static double SnapUnit(List<int> group, List<CsgPolygon> polys)
    {
        float magnitude = 0f;
        foreach (int index in group)
            foreach (var vertex in polys[index].verts)
                magnitude = Mathf.Max(magnitude, Mathf.Abs(vertex.x), Mathf.Abs(vertex.y), Mathf.Abs(vertex.z));
        return Math.Max(2e-5d, magnitude * 2e-6d);
    }

    /// <summary>
    /// Meshes one source box face: fragments are mapped into the face's (a, b) parameter space (each
    /// CSG triangle half affinely, so straight cut edges stay straight), unioned, clipped by the face's
    /// Greybox grid and mapped back onto the CSG surface. The whole face shares the Greybox face normal,
    /// so the diagonal of a distorted face is not visible in flat shading.
    /// </summary>
    static bool TryMeshBoxFace(string resultName, List<int> group, List<CsgPolygon> polys, FaceFrame frame, Matrix4x4 localToWorld,
        double unit, float density, float uvScale,
        List<Vector3> verts, List<Vector3> normals, List<Vector2> uvs, List<int> tris, out string error)
    {
        var fragments = new List<Vector2[]>(group.Count);
        using var sourceLease = DictionaryPool<IntPoint, Vector3>.Get(out var sourceVertices);
        foreach (int index in group)
        {
            var polygon = polys[index];
            bool firstHalf = frame.InFirstHalf(Centroid(polygon.verts));
            var points = new Vector2[polygon.verts.Count];
            for (int k = 0; k < points.Length; k++)
            {
                Vector3 vertex = polygon.verts[k];
                points[k] = frame.Project(vertex, firstHalf);
                sourceVertices.TryAdd(Snap(points[k], unit), vertex);
            }
            fragments.Add(points);
        }
        // Cell size of the face's Greybox subdivision, so an uncut face keeps the source box grid exactly.
        double targetA = density > 0f ? frame.lengthA / unit / Segments(frame.WorldLengthA(localToWorld), density) : 0d;
        double targetB = density > 0f ? frame.lengthB / unit / Segments(frame.WorldLengthB(localToWorld), density) : 0d;
        if (!GreyFaceOutline.TryBuild(fragments, unit, out var outline, out error)
            || !outline.TryTriangulate(targetA, targetB, out var points2D, out var indices, out error))
        {
            WriteFaceDump(resultName, group, polys, fragments, unit, targetA, targetB, ref error);
            return false;
        }

        Vector3 normal = frame.Normal;
        bool flip = Vector3.Dot(normal, polys[group[0]].plane.normal) < 0f;
        if (flip) normal = -normal;
        int first = verts.Count;
        for (int i = 0; i < points2D.Count; i++)
        {
            if (!sourceVertices.TryGetValue(points2D[i], out var position))
            {
                Vector2 uv = outline.ToVector(points2D[i]);
                position = frame.OnCsgSurface(uv);
            }
            AddVert(position, normal, uvScale, verts, normals, uvs);
        }
        AddTriangles(indices, first, flip, tris);
        return true;
    }

    /// <summary>
    /// Meshes a surface with no source box face (mesh-based inputs, frozen inner cuts): fragments are
    /// unioned in a planar frame aligned to the outline's longest edge and clipped by a grid at the
    /// target density.
    /// </summary>
    static bool TryMeshPlanarSurface(string resultName, List<int> group, List<CsgPolygon> polys, Matrix4x4 localToWorld,
        double unit, float density, float uvScale,
        List<Vector3> verts, List<Vector3> normals, List<Vector2> uvs, List<int> tris, out string error)
    {
        Vector3 normal = polys[group[0]].plane.normal;
        Vector3 origin = polys[group[0]].verts[0];
        Vector3 tangent = Mathf.Abs(normal.x) < 0.9f ? Vector3.right : Vector3.up;
        Vector3 uDir = Vector3.Cross(normal, tangent).normalized;
        Vector3 vDir = Vector3.Cross(normal, uDir).normalized;

        var fragments = new List<Vector2[]>(group.Count);
        using var sourceLease = DictionaryPool<IntPoint, Vector3>.Get(out var sourceVertices);
        Project(group, polys, origin, uDir, vDir, unit, fragments, sourceVertices);
        if (TryLongestBoundaryEdge(fragments, unit, out Vector2 direction))
        {
            uDir = (direction.x * uDir + direction.y * vDir).normalized;
            vDir = Vector3.Cross(normal, uDir).normalized;
            Project(group, polys, origin, uDir, vDir, unit, fragments, sourceVertices);
        }
        // Target cell size (outline units per axis) from the density (vertices per world meter).
        float worldPerU = localToWorld.MultiplyVector(uDir).magnitude;
        float worldPerV = localToWorld.MultiplyVector(vDir).magnitude;
        double targetA = density > 0f && worldPerU > 0f ? 1d / (density * worldPerU * unit) : 0d;
        double targetB = density > 0f && worldPerV > 0f ? 1d / (density * worldPerV * unit) : 0d;
        if (!GreyFaceOutline.TryBuild(fragments, unit, out var outline, out error)
            || !outline.TryTriangulate(targetA, targetB, out var points2D, out var indices, out error))
        {
            WriteFaceDump(resultName, group, polys, fragments, unit, targetA, targetB, ref error);
            return false;
        }

        bool flip = Vector3.Dot(Vector3.Cross(uDir, vDir), normal) < 0f;
        int first = verts.Count;
        foreach (var point in points2D)
        {
            if (!sourceVertices.TryGetValue(point, out var position))
            {
                Vector2 uv = outline.ToVector(point);
                position = origin + uv.x * uDir + uv.y * vDir;
            }
            AddVert(position, normal, uvScale, verts, normals, uvs);
        }
        AddTriangles(indices, first, flip, tris);
        return true;
    }

    static void Project(List<int> group, List<CsgPolygon> polys, Vector3 origin, Vector3 uDir, Vector3 vDir, double unit,
        List<Vector2[]> fragments, Dictionary<IntPoint, Vector3> sourceVertices)
    {
        fragments.Clear();
        sourceVertices.Clear();
        foreach (int index in group)
        {
            var polygon = polys[index];
            var points = new Vector2[polygon.verts.Count];
            for (int k = 0; k < points.Length; k++)
            {
                Vector3 vertex = polygon.verts[k];
                points[k] = ProjectAB(vertex, origin, uDir, vDir);
                sourceVertices.TryAdd(Snap(points[k], unit), vertex);
            }
            fragments.Add(points);
        }
    }

    // Direction of the longest edge used by exactly one fragment (a surface boundary, not a CSG seam).
    static bool TryLongestBoundaryEdge(List<Vector2[]> fragments, double unit, out Vector2 direction)
    {
        using var countLease = DictionaryPool<(IntPoint, IntPoint), int>.Get(out var edgeCounts);
        foreach (var fragment in fragments)
        {
            for (int i = 0; i < fragment.Length; i++)
            {
                var key = EdgeKey(Snap(fragment[i], unit), Snap(fragment[(i + 1) % fragment.Length], unit));
                edgeCounts[key] = edgeCounts.TryGetValue(key, out int count) ? count + 1 : 1;
            }
        }
        direction = Vector2.zero;
        double longest = 0d;
        foreach (var (key, count) in edgeCounts)
        {
            if (count != 1) continue;
            double dx = (double)key.Item2.X - key.Item1.X, dy = (double)key.Item2.Y - key.Item1.Y;
            double length = dx * dx + dy * dy;
            if (length <= longest) continue;
            longest = length;
            direction = new Vector2((float)dx, (float)dy);
        }
        return longest > 0d;
    }

    static (IntPoint, IntPoint) EdgeKey(IntPoint a, IntPoint b) =>
        a.X < b.X || (a.X == b.X && a.Y < b.Y) ? (a, b) : (b, a);

    static IntPoint Snap(Vector2 p, double unit) =>
        new IntPoint((long)Math.Round(p.x / unit), (long)Math.Round(p.y / unit));

    static void AddTriangles(List<int> indices, int first, bool flip, List<int> tris)
    {
        for (int i = 0; i < indices.Count; i += 3)
        {
            tris.Add(first + indices[i]);
            tris.Add(first + indices[i + (flip ? 2 : 1)]);
            tris.Add(first + indices[i + (flip ? 1 : 2)]);
        }
    }

    static Vector3 Centroid(List<Vector3> verts)
    {
        Vector3 sum = Vector3.zero;
        foreach (var v in verts) sum += v;
        return sum / verts.Count;
    }

    bool TryGetFaceFrame(int tag, out FaceFrame frame)
    {
        Vector3[] corners = null;
        int face = 0;
        // Compound parts are split along their position diagonal (see AddCompoundPolygons).
        bool part = false;
        if (tag >= 0 && tag < 6) { corners = _subjLocal; face = tag; }
        else if (tag >= k_OperatorFaceBase && tag < k_OperatorFaceBase + 6) { corners = _opLocal; face = tag - k_OperatorFaceBase; }
        else if (tag >= k_SubjectPartFaceBase && tag < k_SubjectPartFaceBase + k_PartFaceRange)
        { corners = PartCorners(_subjPartLocal, tag - k_SubjectPartFaceBase, out face); part = true; }
        else if (tag >= k_OperatorPartFaceBase && tag < k_OperatorPartFaceBase + k_PartFaceRange)
        { corners = PartCorners(_opPartLocal, tag - k_OperatorPartFaceBase, out face); part = true; }
        if (corners == null) { frame = default; return false; }
        return FaceFrame.TryCreate(corners, face, part, out frame);
    }

    static Vector3[] PartCorners(Vector3[][] parts, int partFace, out int face)
    {
        face = partFace % 6;
        int part = partFace / 6;
        return parts != null && part < parts.Length ? parts[part] : null;
    }

    /// <summary>Solves p = origin + a * uDir + b * vDir in the least-squares sense (the off-plane component is dropped).</summary>
    static Vector2 ProjectAB(Vector3 p, Vector3 origin, Vector3 uDir, Vector3 vDir)
    {
        Vector3 d = p - origin;
        double uu = Dot(uDir, uDir), vv = Dot(vDir, vDir), uv = Dot(uDir, vDir);
        double du = Dot(d, uDir), dv = Dot(d, vDir);
        double denominator = uu * vv - uv * uv;
        return new Vector2((float)((du * vv - dv * uv) / denominator), (float)((dv * uu - du * uv) / denominator));
    }

    static double Dot(Vector3 a, Vector3 b) => (double)a.x * b.x + (double)a.y * b.y + (double)a.z * b.z;

    /// <summary>
    /// One source box face as a bilinear patch over (a, b): q0 at (0, 0), q1 at (1, 0), q2 at (1, 1), q3 at (0, 1),
    /// matching the (s, t) grid <see cref="Greybox"/> renders. The CSG sees the face as two triangles split along
    /// q0-q2 ((q0, q1, q2) and (q0, q2, q3)), or along q1-q3 for a compound part whose position diagonal is that
    /// one (see <see cref="UsesOtherDiagonal"/>); each half maps affinely onto its parameter triangle, and both
    /// maps agree on the diagonal. 2D outline coordinates are (a * lengthA, b * lengthB) so they are metric.
    /// </summary>
    readonly struct FaceFrame
    {
        public readonly Vector3 q0, q1, q2, q3;
        public readonly float lengthA, lengthB; // mean edge lengths along a and b (local units)
        readonly bool _otherDiagonal;           // split along q1-q3: the first half is (q1, q2, q3)
        readonly Vector3 _diagonalSide;         // normal of the plane through the diagonal that separates the two halves
        readonly float _sideOfFirst;            // side of q1 (q0-q2 split) or q2 (q1-q3 split)

        FaceFrame(Vector3 q0, Vector3 q1, Vector3 q2, Vector3 q3, float lengthA, float lengthB, bool otherDiagonal,
            Vector3 diagonalSide, float sideOfFirst)
        {
            this.q0 = q0; this.q1 = q1; this.q2 = q2; this.q3 = q3;
            this.lengthA = lengthA; this.lengthB = lengthB;
            _otherDiagonal = otherDiagonal;
            _diagonalSide = diagonalSide;
            _sideOfFirst = sideOfFirst;
        }

        /// <summary>
        /// False for a collapsed face (a zero-length edge, or a corner folded past the diagonal or over the face).
        /// <paramref name="positionDiagonal"/>: the face was split as <see cref="AddBoxPolygons"/> splits compound parts.
        /// </summary>
        public static bool TryCreate(Vector3[] corners, int face, bool positionDiagonal, out FaceFrame frame)
        {
            Vector3 q0 = corners[s_faceCorners[face, 0]], q1 = corners[s_faceCorners[face, 1]];
            Vector3 q2 = corners[s_faceCorners[face, 2]], q3 = corners[s_faceCorners[face, 3]];
            return TryCreate(q0, q1, q2, q3, positionDiagonal && UsesOtherDiagonal(q0, q1, q2, q3), out frame);
        }

        /// <summary>A frame over any bilinear quad split along q0-q2; false for a collapsed one, as for a box face.</summary>
        public static bool TryCreate(Vector3 q0, Vector3 q1, Vector3 q2, Vector3 q3, out FaceFrame frame) =>
            TryCreate(q0, q1, q2, q3, false, out frame);

        static bool TryCreate(Vector3 q0, Vector3 q1, Vector3 q2, Vector3 q3, bool otherDiagonal, out FaceFrame frame)
        {
            float lengthA = ((q1 - q0).magnitude + (q2 - q3).magnitude) * 0.5f;
            float lengthB = ((q3 - q0).magnitude + (q2 - q1).magnitude) * 0.5f;
            Vector3 raw = Vector3.Cross(q1 - q0, q3 - q0);
            float minArea = 1e-6f * lengthA * lengthB;
            // The diagonal runs from d0 to d1; the halves hold the other two corners, e0 (first half) and e1.
            Vector3 d0 = otherDiagonal ? q1 : q0, d1 = otherDiagonal ? q3 : q2;
            Vector3 e0 = otherDiagonal ? q2 : q1, e1 = otherDiagonal ? q0 : q3;
            Vector3 diagonalSide = Vector3.Cross(d1 - d0, raw);
            float sideOfFirst = Vector3.Dot(e0 - d0, diagonalSide), sideOfSecond = Vector3.Dot(e1 - d0, diagonalSide);
            frame = new FaceFrame(q0, q1, q2, q3, lengthA, lengthB, otherDiagonal, diagonalSide, sideOfFirst);
            // Both CSG halves must face the way the whole face does, or a grid triangle spanning the diagonal could fold.
            return lengthA > 1e-6f && lengthB > 1e-6f
                && Vector3.Dot(Vector3.Cross(e0 - d0, d1 - d0), raw) > minArea * raw.magnitude
                && Vector3.Dot(Vector3.Cross(d1 - d0, e1 - d0), raw) > minArea * raw.magnitude
                && sideOfFirst * sideOfSecond < 0f;
        }

        public Vector3 Normal => Vector3.Cross(q1 - q0, q3 - q0).normalized; // the Greybox face normal, unoriented

        public float WorldLengthA(Matrix4x4 localToWorld) =>
            (localToWorld.MultiplyVector(q1 - q0).magnitude + localToWorld.MultiplyVector(q2 - q3).magnitude) * 0.5f;

        public float WorldLengthB(Matrix4x4 localToWorld) =>
            (localToWorld.MultiplyVector(q3 - q0).magnitude + localToWorld.MultiplyVector(q2 - q1).magnitude) * 0.5f;

        /// <summary>True when <paramref name="p"/> lies on the first half's side of the diagonal.</summary>
        public bool InFirstHalf(Vector3 p) =>
            Vector3.Dot(p - (_otherDiagonal ? q1 : q0), _diagonalSide) * _sideOfFirst >= 0f;

        public Vector2 Project(Vector3 p, bool firstHalf)
        {
            Vector2 ab;
            if (_otherDiagonal)
                ab = firstHalf ? ProjectAB(p, q1 + q3 - q2, q2 - q3, q2 - q1) : ProjectAB(p, q0, q1 - q0, q3 - q0);
            else
                ab = firstHalf ? ProjectAB(p, q0, q1 - q0, q2 - q1) : ProjectAB(p, q0, q2 - q3, q3 - q0);
            return new Vector2(ab.x * lengthA, ab.y * lengthB);
        }

        /// <summary>The point on the CSG's two-triangle surface; exact for anything on a straight fragment edge.</summary>
        public Vector3 OnCsgSurface(Vector2 uv)
        {
            float a = uv.x / lengthA, b = uv.y / lengthB;
            if (_otherDiagonal)
                return a + b >= 1f ? q1 + q3 - q2 + a * (q2 - q3) + b * (q2 - q1) : q0 + a * (q1 - q0) + b * (q3 - q0);
            return a >= b ? q0 + a * (q1 - q0) + b * (q2 - q1) : q0 + a * (q2 - q3) + b * (q3 - q0);
        }
    }

    List<List<int>> GroupSurfaces(List<CsgPolygon> polygons)
    {
        var groups = new List<List<int>>(16);
        for (int i = 0; i < polygons.Count; i++)
        {
            List<int> match = null;
            foreach (var group in groups)
            {
                if (!SameSurface(polygons[group[0]], polygons[i])) continue;
                match = group;
                break;
            }
            if (match == null) { match = new List<int>(8); groups.Add(match); }
            match.Add(i);
        }
        return groups;
    }

    // Fragments of one source box face form one surface whatever their planes (a distorted face is two
    // CSG triangles); anything else is grouped per tag and plane.
    bool SameSurface(CsgPolygon a, CsgPolygon b)
    {
        if (a.tag != b.tag) return false;
        if (TryGetFaceFrame(a.tag, out _)) return true;
        if (Vector3.Dot(a.plane.normal, b.plane.normal) < 0.999999f) return false;
        Vector3 origin = a.verts[0];
        foreach (var p in b.verts)
            if (Mathf.Abs(Vector3.Dot(a.plane.normal, p - origin)) > CsgPlane.Epsilon) return false;
        return true;
    }

    static int AddVert(Vector3 p, Vector3 normal, float uvScale,
        List<Vector3> verts, List<Vector3> normals, List<Vector2> uvs)
    {
        int index = verts.Count;
        verts.Add(p);
        normals.Add(normal);
        uvs.Add(BoxProjectUv(p, normal, uvScale));
        return index;
    }

    static Vector2 BoxProjectUv(Vector3 p, Vector3 n, float scale)
    {
        float ax = Mathf.Abs(n.x), ay = Mathf.Abs(n.y), az = Mathf.Abs(n.z);
        Vector2 uv;
        if (ax >= ay && ax >= az)      uv = new Vector2(p.z, p.y);
        else if (ay >= ax && ay >= az) uv = new Vector2(p.x, p.z);
        else                           uv = new Vector2(p.x, p.y);
        return uv * scale;
    }

}
#endif

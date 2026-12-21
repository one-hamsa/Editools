#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Pool;
using Editools.Geometry;

sealed partial class GreyBooleanBake
{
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
            if (HasForm(innermost, GreyPrimitive.SolidForm.Box))
            {
                innermost.GetBoxSolid(out Vector3[] corners, out activeFaces, out uvScale, out _);
                _subjLocal = ToLocal(innermost.transform, corners);
            }
            else if (HasForm(innermost, GreyPrimitive.SolidForm.Parts))
                _subjPartLocal = PartFrames(innermost);
        }
        else if (HasForm(subject, GreyPrimitive.SolidForm.Box))
        {
            subject.GetBoxSolid(out Vector3[] corners, out activeFaces, out uvScale, out var multipliers);
            _subjLocal = ToLocal(subject.transform, corners);
            AddBoxPolygons(subjectPolys, _subjLocal, multipliers, faceTagBase: 0);
        }
        else if (HasForm(subject, GreyPrimitive.SolidForm.Parts))
        {
            _subjPartLocal = new Vector3[subject.SolidParts.Count][];
            AddCompoundPolygons(subjectPolys, subject, k_SubjectBodyTag, 0, _subjPartLocal);
        }
        else if (subject == _host)
            AddHostShapePolygons(subjectPolys);
        else
            AddMeshPolygons(subjectPolys, subject, k_SubjectBodyTag);

        var levels = new List<Level>(4);
        _host.CollectBooleanLevels(levels);
        // The cut levels the Subject already carries come before the host's own.
        int innerLevels = CutCount(_host) - levels.Count;

        if (UseReferenceSubtraction) return ReferenceSolid(subjectPolys, subject, levels, innerLevels);

        // Every cutting level's Operator as closed cells, and the cut level its faces are frozen to (0: not frozen).
        var operators = new List<List<CsgCell>>(levels.Count);
        var frozenTags = new List<int>(levels.Count);
        for (int i = 0; i < levels.Count; i++)
        {
            if (!levels[i].cuts) continue;
            GreyPrimitive op = levels[i].op;
            bool last = i == levels.Count - 1;
            // A pipe gives its solid in cells, and so does a compound with a curved part; any other Operator is one cell.
            bool inCells = !op.IsBooleanSolid && op.HasSolidPatches;
            var opPolys = new List<CsgPolygon>();
            var compoundCells = new List<CsgCell>();
            // The last Operator keeps its box faces, which the mesh pass rebuilds in their own frames. The
            // faces of an Operator before it are frozen to its cut level.
            if (last) AddOperatorPolygons(opPolys, op, subject, inCells, compoundCells);
            else if (inCells) AddCurvedPolygons(opPolys, op, k_OperatorBodyTag, RegionAround(subject), null, true);
            else AddMeshPolygons(opPolys, op, k_OperatorBodyTag, compoundCells: compoundCells);
            if (opPolys.Count == 0) continue;

            operators.Add(inCells ? CurvedCells(opPolys)
                : compoundCells.Count > 0 ? compoundCells
                : new List<CsgCell>(1) { new CsgCell(opPolys, opPolys) });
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
    /// Test switch. While set, a Subject that is not curved is cut by one <see cref="CsgSolid.Subtract"/>
    /// per cut level instead of <see cref="CsgCellSubtraction"/>: slow, and the solid the cell subtraction
    /// is compared against (same volume and surface, other polygons).
    /// </summary>
    internal static bool UseReferenceSubtraction;

    CsgSolid ReferenceSolid(List<CsgPolygon> subjectPolys, GreyPrimitive subject, List<Level> levels, int innerLevels)
    {
        var baked = new CsgSolid(subjectPolys);
        for (int i = 0; i < levels.Count; i++)
        {
            if (!levels[i].cuts) continue;
            GreyPrimitive op = levels[i].op;
            bool last = i == levels.Count - 1;
            var opPolys = new List<CsgPolygon>();
            if (last) AddOperatorPolygons(opPolys, op, subject, false);
            else if (!op.IsBooleanSolid && op.HasSolidPatches)
                AddCurvedPolygons(opPolys, op, k_OperatorBodyTag, RegionAround(subject), null, false);
            else AddMeshPolygons(opPolys, op, k_OperatorBodyTag);

            if (opPolys.Count > 0) baked = CsgSolid.Subtract(baked, new CsgSolid(opPolys));
            if (!last) baked = FreezeOperatorFaces(baked, k_CutLevelBase + innerLevels + i + 1);
        }
        return baked;
    }

    /// <summary>
    /// The closed cells of a curved input whose polygons were added with the faces between its cells
    /// (see <see cref="AddCurvedPolygons"/>): one per <see cref="CsgSourcePatch.cell"/>. The faces between
    /// cells only close a cell; every other polygon is a surface of the input.
    /// </summary>
    List<CsgCell> CurvedCells(List<CsgPolygon> polygons)
    {
        using var closedScope = DictionaryPool<int, List<CsgPolygon>>.Get(out var closedOfCell);
        using var surfaceScope = DictionaryPool<int, List<CsgPolygon>>.Get(out var surfaceOfCell);
        using var orderScope = ListPool<int>.Get(out var order);
        foreach (var polygon in polygons)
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
    /// cell (see <see cref="AddCurvedPolygons"/>). <paramref name="compoundCells"/>, when given, receives the
    /// cells of a compound Operator that is joined cell by cell (see <see cref="AddCompoundPolygons"/>).
    /// </summary>
    void AddOperatorPolygons(List<CsgPolygon> opPolys, GreyPrimitive op, GreyPrimitive subjectForBounds, bool perCell,
        List<CsgCell> compoundCells = null)
    {
        if (op.IsBooleanSolid)
            AddResultPolygons(opPolys, op, keepSubjectFaceTags: false, bodyTag: k_OperatorBodyTag);
        else if (HasForm(op, GreyPrimitive.SolidForm.Box))
        {
            _opLocal = BoxCornersInHost(op, out var multipliers);
            AddBoxPolygons(opPolys, _opLocal, multipliers, faceTagBase: k_OperatorFaceBase);
        }
        else if (HasForm(op, GreyPrimitive.SolidForm.Parts))
        {
            _opPartLocal = new Vector3[op.SolidParts.Count][];
            AddCompoundPolygons(opPolys, op, k_OperatorBodyTag, 0, _opPartLocal, compoundCells);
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
    /// <see cref="SplitIntoPieces"/>), so the planes of one cell never split the surface of another. A
    /// curved Operator is subtracted from each piece cell by cell, for the same reason. An inner
    /// Operator's faces are frozen to its cut level, exactly as <see cref="AddResultPolygons"/> freezes them.
    /// </summary>
    CsgSolid ComputeCurvedChainSolid(GreyPrimitive input, List<Level> chain)
    {
        var regions = new List<Bounds>(chain.Count);
        foreach (var level in chain)
            if (level.cuts && TryGetInputBounds(level.op, out Bounds bounds)) regions.Add(bounds);

        var untouched = new List<CsgPolygon>();
        var subjectPolys = new List<CsgPolygon>();
        AddCurvedPolygons(subjectPolys, input, k_SubjectBodyTag, regions, untouched, true);

        // The polygons of every level's Operator, in chain order; empty for a level without one. A curved
        // Operator also comes as its cells (null for any other Operator), and its surface leaves out the
        // faces that only close a cell.
        var operators = new List<List<CsgPolygon>>(chain.Count);
        var operatorCells = new List<List<CsgCell>>(chain.Count);
        var operatorSurfaces = new List<List<CsgPolygon>>(chain.Count);
        for (int i = 0; i < chain.Count; i++)
        {
            var level = chain[i];
            var opPolys = new List<CsgPolygon>();
            operators.Add(opPolys);
            operatorCells.Add(null);
            operatorSurfaces.Add(opPolys);
            if (!level.cuts) continue;
            bool inCells = !level.op.IsBooleanSolid && level.op.HasSolidPatches;
            var compoundCells = new List<CsgCell>();
            if (i == chain.Count - 1) AddOperatorPolygons(opPolys, level.op, input, inCells, compoundCells);
            else if (inCells) AddCurvedPolygons(opPolys, level.op, k_OperatorBodyTag, RegionAround(input), null, true);
            else AddMeshPolygons(opPolys, level.op, k_OperatorBodyTag, compoundCells: compoundCells);
            // A compound's polygons are already its surface.
            if (compoundCells.Count > 0) operatorCells[i] = compoundCells;
            if (!inCells || opPolys.Count == 0) continue;

            var cells = CurvedCells(opPolys);
            var surface = new List<CsgPolygon>(opPolys.Count);
            foreach (var cell in cells) surface.AddRange(cell.surface);
            operatorCells[i] = cells;
            operatorSurfaces[i] = surface;
        }

        var pieces = SplitIntoPieces(subjectPolys, operatorSurfaces);

        for (int i = 0; i < chain.Count; i++)
        {
            var level = chain[i];
            if (!level.cuts) continue;
            bool own = i == chain.Count - 1;
            var opPolys = operators[i];

            if (opPolys.Count > 0)
            {
                // Every piece is cut by the same Operator, so it is prepared once for all of them.
                var cells = operatorCells[i];
                var cutter = cells == null ? new CsgCutter(opPolys) : null;
                Bounds operatorBounds = PolygonBounds(opPolys);
                for (int p = 0; p < pieces.Count; p++)
                {
                    if (pieces[p].Count == 0) continue;
                    Bounds pieceBounds = PolygonBounds(pieces[p]);
                    // A piece the Operator's bounds do not reach stays as it is.
                    if (!pieceBounds.Intersects(operatorBounds)) continue;
                    pieces[p] = cells != null
                        ? SubtractCells(pieces[p], pieceBounds, cells)
                        : cutter.SubtractFrom(pieces[p], pieceBounds);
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

    /// <summary>
    /// A closed piece minus the cells of a curved Operator that reach it (see <see cref="CsgCellSubtraction"/>),
    /// with the Operator's faces it leaves on the piece. The piece itself comes back when no cell reaches it.
    /// </summary>
    static List<CsgPolygon> SubtractCells(List<CsgPolygon> piece, Bounds pieceBounds, List<CsgCell> cells)
    {
        Vector3 low = pieceBounds.min, high = pieceBounds.max;
        var near = new List<CsgCell>();
        foreach (var cell in cells)
            if (cell.Reaches(low, high)) near.Add(cell);
        if (near.Count == 0) return piece;

        var result = new List<CsgPolygon>(piece.Count);
        var operatorFaces = new List<List<CsgPolygon>>(1);
        CsgCellSubtraction.Subtract(piece, new List<List<CsgCell>>(1) { near }, result, operatorFaces);
        result.AddRange(operatorFaces[0]);
        return result;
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
            else frozen.Add(IsOperatorTag(polygon.tag)
                ? new CsgPolygon(polygon.verts, levelTag, polygon.plane, polygon.subdivisionMultiplier) : polygon);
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
        if (HasForm(input, GreyPrimitive.SolidForm.Box))
        {
            input.GetBoxSolid(out Vector3[] corners, out _, out _, out _);
            foreach (var corner in corners) Grow(ref bounds, ref any, toLocal.MultiplyPoint3x4(corner));
        }
        // An input cut from another primitive (a Boolean Result) has no shape of its own: its baked solid.
        else if (input.BooleanBase != input)
        {
            foreach (var polygon in input.BooleanBake.GetOrComputeSolid().polygons)
                foreach (var vertex in polygon.verts) Grow(ref bounds, ref any, toLocal.MultiplyPoint3x4(vertex));
        }
        else if (HasForm(input, GreyPrimitive.SolidForm.Parts))
        {
            foreach (var part in input.SolidParts)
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

    Vector3[][] PartFrames(GreyPrimitive compound)
    {
        var parts = compound.SolidParts;
        var frames = new Vector3[parts.Count][];
        using var weldedScope = ListPool<Vector3[]>.Get(out var welded);
        for (int i = 0; i < frames.Length && i * 6 < k_PartFaceRange; i++)
            if (HasForm(parts[i], GreyPrimitive.SolidForm.Box))
            {
                frames[i] = BoxCornersInHost(parts[i], out _);
                // The same corners AddCompoundPolygons welds.
                if (!parts[i].IsBooleanSolid) WeldSeamCorners(frames[i], welded);
            }
        return frames;
    }

    // Corners of two box parts of a compound closer than this are one seam corner. In host units, plus a
    // share of the corner's coordinate magnitude; several times the tolerance CsgPlane classifies a vertex with.
    const float k_SeamWeldDistance = 2e-4f;
    const float k_SeamWeldRelativeDistance = 1e-5f;

    /// <summary>
    /// Moves each of <paramref name="corners"/> onto the nearest corner of the box parts before it
    /// (<paramref name="welded"/>) when one lies within the weld distance, then adds the array to
    /// <paramref name="welded"/>. Linked boxes hold a seam corner together in world space, each through its
    /// own transform, so its two copies differ by float error in the host's space; past the CSG tolerance
    /// the union keeps both seam faces, a thin wall inside the solid.
    /// </summary>
    static void WeldSeamCorners(Vector3[] corners, List<Vector3[]> welded)
    {
        for (int i = 0; i < corners.Length; i++)
        {
            Vector3 corner = corners[i];
            float reach = k_SeamWeldDistance + k_SeamWeldRelativeDistance
                * Mathf.Max(Mathf.Abs(corner.x), Mathf.Max(Mathf.Abs(corner.y), Mathf.Abs(corner.z)));
            float nearest = reach * reach;
            foreach (var other in welded)
                foreach (Vector3 candidate in other)
                {
                    float distance = (candidate - corner).sqrMagnitude;
                    if (distance > nearest) continue;
                    nearest = distance;
                    corners[i] = candidate;
                }
        }
        welded.Add(corners);
    }

    void AddBoxPolygons(List<CsgPolygon> dst, Vector3[] corners, float[] multipliers, int faceTagBase,
        bool uniformTag = false, bool[] visibility = null, bool positionDiagonal = false)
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
            AddTriangle(dst, q0, reverse ? q2 : q1, reverse ? q1 : q2, tag, multipliers[face]);
            AddTriangle(dst, q0, reverse ? q3 : q2, reverse ? q2 : q3, tag, multipliers[face]);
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

    /// <param name="compoundCells">When given, receives the cells of a compound joined cell by cell (see <see cref="AddCompoundPolygons"/>).</param>
    void AddMeshPolygons(List<CsgPolygon> dst, GreyPrimitive src, int tag, int levelOffset = 0, List<CsgCell> compoundCells = null)
    {
        // An input that is itself cut is read from its bake, whatever its type.
        if (src.IsBooleanSolid)
        {
            AddResultPolygons(dst, src, tag == k_SubjectBodyTag, tag, levelOffset, keepBoxFaceTags: false);
            return;
        }
        if (HasForm(src, GreyPrimitive.SolidForm.Box))
        {
            src.GetBoxSolid(out Vector3[] corners, out bool[] visibleFaces, out _, out var multipliers);
            AddBoxPolygons(dst, ToLocal(src.transform, corners), multipliers, tag, uniformTag: true,
                visibility: tag == k_SubjectBodyTag ? visibleFaces : null);
            return;
        }
        if (HasForm(src, GreyPrimitive.SolidForm.Parts))
        {
            AddCompoundPolygons(dst, src, tag, levelOffset, partFrames: null, compoundCells);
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
    /// the body <paramref name="tag"/>. Box parts share their seam corners exactly (<see cref="WeldSeamCorners"/>),
    /// so the union drops the seam faces. A compound with a curved part (a pipe or a road) is joined cell by
    /// cell (<see cref="CsgCellSubtraction.Union"/>): one BSP over a bent part splits every wall polygon by
    /// the planes of the others. Its cells, each with the surface the join keeps, then go to
    /// <paramref name="cells"/> when given, so the compound can be cut by or from cell by cell too.
    /// </summary>
    void AddCompoundPolygons(List<CsgPolygon> dst, GreyPrimitive compound, int tag, int levelOffset, Vector3[][] partFrames,
        List<CsgCell> cells = null)
    {
        var parts = compound.SolidParts;
        bool inCells = false;
        foreach (var part in parts)
            // Legitimate filter: deleted pieces no longer contribute to the input.
            if (part != null && !part.IsBooleanSolid && part.HasSolidPatches) inCells = true;

        var solid = new CsgSolid(new List<CsgPolygon>());
        var partCells = inCells ? new List<List<CsgCell>>(parts.Count) : null;
        int partFaceBase = tag == k_SubjectBodyTag ? k_SubjectPartFaceBase : k_OperatorPartFaceBase;
        using var weldedScope = ListPool<Vector3[]>.Get(out var welded);
        for (int i = 0; i < parts.Count; i++)
        {
            var part = parts[i];
            if (part == null) continue; // Deleted pieces no longer contribute to the input.
            var polygons = new List<CsgPolygon>();
            if (inCells && !part.IsBooleanSolid && part.HasSolidPatches)
            {
                AddCurvedPolygons(polygons, part, tag, null, null, true);
                if (polygons.Count > 0) partCells.Add(CurvedCells(polygons));
                if (tag == k_SubjectBodyTag) levelOffset += CutCount(part);
                continue;
            }
            if (HasForm(part, GreyPrimitive.SolidForm.Box) && !part.IsBooleanSolid)
            {
                part.GetBoxSolid(out Vector3[] partCorners, out bool[] partVisibleFaces, out _, out var multipliers);
                var corners = ToLocal(part.transform, partCorners);
                WeldSeamCorners(corners, welded);
                bool[] visibility = tag == k_SubjectBodyTag ? partVisibleFaces : null;
                // A box part of a direct input keeps per-face tags and its frame, while the tag range lasts.
                if (partFrames != null && i * 6 < k_PartFaceRange)
                {
                    partFrames[i] = corners;
                    AddBoxPolygons(polygons, corners, multipliers, partFaceBase + i * 6, visibility: visibility, positionDiagonal: true);
                }
                else
                    AddBoxPolygons(polygons, corners, multipliers, tag, uniformTag: true, visibility: visibility, positionDiagonal: true);
            }
            else
                AddMeshPolygons(polygons, part, tag, levelOffset);
            if (tag == k_SubjectBodyTag) levelOffset += CutCount(part);
            if (!inCells) solid = CsgSolid.Union(solid, new CsgSolid(polygons));
            else if (polygons.Count > 0) partCells.Add(new List<CsgCell>(1) { new CsgCell(polygons, polygons) });
        }
        if (!inCells)
        {
            dst.AddRange(solid.polygons);
            return;
        }

        var kept = new List<List<List<CsgPolygon>>>(partCells.Count);
        CsgCellSubtraction.Union(partCells, kept);
        for (int p = 0; p < partCells.Count; p++)
            for (int c = 0; c < partCells[p].Count; c++)
            {
                dst.AddRange(kept[p][c]);
                cells?.Add(partCells[p][c].WithSurface(kept[p][c]));
            }
    }

    bool ReversesWinding(Transform source)
    {
        Vector3 x = _host.transform.InverseTransformVector(source.TransformVector(Vector3.right));
        Vector3 y = _host.transform.InverseTransformVector(source.TransformVector(Vector3.up));
        Vector3 z = _host.transform.InverseTransformVector(source.TransformVector(Vector3.forward));
        return Vector3.Dot(x, Vector3.Cross(y, z)) < 0f;
    }

    static void AddTriangle(List<CsgPolygon> dst, Vector3 a, Vector3 b, Vector3 c, int tag, float subdivisionMultiplier = 1f)
    {
        if (CsgPlane.TryFromPoints(a, b, c, out var plane))
            dst.Add(new CsgPolygon(new List<Vector3>(3) { a, b, c }, tag, plane, subdivisionMultiplier));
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

            dst.Add(new CsgPolygon(verts, tag, plane, p.subdivisionMultiplier));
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
        else if (node.OwnSolidForm == GreyPrimitive.SolidForm.Parts)
            foreach (var part in node.SolidParts) if (part != null) count += CutCount(part);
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
        else if (node.OwnSolidForm == GreyPrimitive.SolidForm.Parts)
            foreach (var part in node.SolidParts) if (part != null) CollectCutMaterials(part, materials);
        node.CollectOwnCutMaterials(materials);
    }

    // The input at the bottom of a Subject chain (Result -> Result -> ... -> input).
    static GreyPrimitive InnermostSubject(GreyPrimitive node)
    {
        while (node != null && node.BooleanBase != node) node = node.BooleanBase;
        return node;
    }
}
#endif

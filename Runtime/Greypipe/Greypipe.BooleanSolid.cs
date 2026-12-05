using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Pool;
using UnityEngine.Rendering;

public partial class Greypipe
{
#if UNITY_EDITOR
    // ─── Boolean solid (editor bake) ────────────────────────────

    // Longest strip of quads handed to the Boolean as one piece to rebuild; a longer stretch is split.
    const int k_MaxStripQuads = 32;

    internal override SolidForm OwnSolidForm => SolidForm.Patches;

    /// <summary>
    /// The pipe's closed solid: the outer wall and, with a shell, the inner wall and the faces between
    /// them. A pipe without a shell is solid to its path, closed by faces it does not render (its open ends,
    /// the edges of an open arc). The rings stay the pipe's own; <paramref name="ringSpacing"/> is not used.
    /// The solid comes in cells, one per ring step and side (<see cref="CsgSourcePatch.cell"/>): on a bent
    /// pipe every triangle of a wall has a plane of its own, and a CSG over all of them at once splits each
    /// wall by the planes of the others. A pipe with gaps gives one such solid per stretch between them.
    /// </summary>
    internal override void AddSolidPatches(Matrix4x4 toRegion, List<Bounds> regions, bool draft, float ringSpacing,
        List<CsgSourcePatch> inside, List<CsgSourcePatch> outside)
    {
        // Legitimate filter: a pipe without a path has no solid.
        if (_vertices == null || _vertices.Count < 2) return;

        using var piecesScope = ListPool<Shape>.Get(out var pieces);
        BuildPieces(draft ? 0f : ComputeEffectiveDensity(), pieces);
        using var vertsScope = ListPool<Vector3>.Get(out var verts);
        using var normalsScope = ListPool<Vector3>.Get(out var normals);
        using var uvsScope = ListPool<Vector2>.Get(out var uvs);
        using var gridsScope = ListPool<Grid>.Get(out var grids);
        using var fansScope = ListPool<Fan>.Get(out var fans);
        int strips = 0;
        foreach (var shape in pieces)
        {
            verts.Clear();
            normals.Clear();
            uvs.Clear();
            grids.Clear();
            fans.Clear();
            BuildSurfaces(shape, true, verts, normals, uvs, grids, fans);

            bool[] near = regions != null ? StepsNearRegions(shape, toRegion, regions) : null;
            foreach (var grid in grids)
            {
                if (grid.alongPath) AddPathStrips(shape, grid, near, verts, normals, uvs, ref strips, inside, outside);
                else if (near == null || near[grid.step]) AddRingStrip(shape, grid, verts, normals, uvs, ref strips, inside);
                else if (outside != null) AddGridTrianglePatches(grid, true, verts, normals, uvs, outside);
            }
            foreach (var fan in fans)
            {
                // A cut reaches a face only through a ring step next to it, and both are then near. A face
                // between a near step and one that is not stays out of the cut: an internal cap closes the
                // near part there.
                bool cut = near == null || (near[fan.stepA] && near[fan.stepB]);
                if (cut) AddFanPatches(shape, fan, verts, normals, uvs, inside);
                else if (outside != null) AddFanPatches(shape, fan, verts, normals, uvs, outside);
            }

            // The faces that close each cell where no surface of the pipe does.
            for (int step = 0; step + 1 < shape.rings.Length; step++)
            {
                if (near != null && !near[step]) continue;
                AddCellRingFaces(shape, step, step, near, inside);
                AddCellRingFaces(shape, step, step + 1, near, inside);
                AddCellSideFaces(shape, step, inside);
            }
        }
    }

    /// <summary>Id of the cell of the solid at a ring step and a side; never 0.</summary>
    static int CellId(in Shape shape, int step, int side) => 1 + shape.firstCell + step * shape.sides + side;

    internal override bool TryGetSolidBounds(Matrix4x4 toSpace, out Bounds bounds)
    {
        bounds = default;
        // Legitimate filter: a pipe without a path has no solid.
        if (_vertices == null || _vertices.Count < 2) return false;
        using var piecesScope = ListPool<Shape>.Get(out var pieces);
        BuildPieces(ComputeEffectiveDensity(), pieces);
        bool any = false;
        foreach (var shape in pieces)
            foreach (Ring ring in shape.rings)
            {
                if (any) bounds.Encapsulate(RingBounds(ring, toSpace));
                else bounds = RingBounds(ring, toSpace);
                any = true;
            }
        // A pipe hidden over its whole length has no solid.
        return any;
    }

    bool[] StepsNearRegions(in Shape shape, Matrix4x4 toRegion, List<Bounds> regions)
    {
        var ringBounds = new Bounds[shape.rings.Length];
        for (int i = 0; i < ringBounds.Length; i++) ringBounds[i] = RingBounds(shape.rings[i], toRegion);
        return StepsNearRegions(ringBounds, regions);
    }

    /// <summary>
    /// Bounds of a ring's outer wall in the space <paramref name="toSpace"/> maps local points into: those
    /// of the square around its circle.
    /// </summary>
    static Bounds RingBounds(in Ring ring, Matrix4x4 toSpace)
    {
        Vector3 right = ring.right * ring.radius, up = ring.up * ring.radius;
        var bounds = new Bounds(toSpace.MultiplyPoint3x4(ring.position + right + up), Vector3.zero);
        bounds.Encapsulate(toSpace.MultiplyPoint3x4(ring.position + right - up));
        bounds.Encapsulate(toSpace.MultiplyPoint3x4(ring.position - right + up));
        bounds.Encapsulate(toSpace.MultiplyPoint3x4(ring.position - right - up));
        return bounds;
    }

    /// <summary>
    /// A grid along the path, as one strip of quads per column of cells for the ring steps near the regions
    /// and as the render mesh's own triangles for the others.
    /// </summary>
    static void AddPathStrips(in Shape shape, in Grid grid, bool[] near, List<Vector3> verts, List<Vector3> normals,
        List<Vector2> uvs, ref int strips, List<CsgSourcePatch> inside, List<CsgSourcePatch> outside)
    {
        for (int column = 0; column + 1 < grid.columns; column++)
        {
            int stripIndex = 0;
            for (int row = 0; row + 1 < grid.rows; row++)
            {
                if (near != null && !near[grid.step + row])
                {
                    stripIndex = 0;
                    if (outside != null) AddCellTrianglePatches(grid, row, column, false, verts, normals, uvs, outside);
                    continue;
                }
                if (stripIndex == 0 || stripIndex == k_MaxStripQuads) { strips++; stripIndex = 0; }
                GridCell(grid, row, column, out int a, out int b, out int c, out int d);
                int cell = CellId(shape, grid.step + row, grid.singleSide ? grid.side : column);
                // The quad's first axis runs along the path, and its two triangles face the way the grid does.
                inside.Add(grid.flip
                    ? QuadPatch(verts, normals, uvs, a, c, d, b, strips, stripIndex++, grid.surface, grid.kind, cell)
                    : QuadPatch(verts, normals, uvs, b, d, c, a, strips, stripIndex++, grid.surface, grid.kind, cell));
            }
        }
    }

    /// <summary>A flat face at one ring (the end of the wall), as a strip of quads around the pipe.</summary>
    static void AddRingStrip(in Shape shape, in Grid grid, List<Vector3> verts, List<Vector3> normals, List<Vector2> uvs,
        ref int strips, List<CsgSourcePatch> inside)
    {
        int stripIndex = 0;
        for (int column = 0; column + 1 < grid.columns; column++)
        {
            if (stripIndex == 0 || stripIndex == k_MaxStripQuads) { strips++; stripIndex = 0; }
            GridCell(grid, 0, column, out int a, out int b, out int c, out int d);
            int cell = CellId(shape, grid.step, column);
            inside.Add(grid.flip
                ? QuadPatch(verts, normals, uvs, c, d, b, a, strips, stripIndex++, grid.surface, grid.kind, cell)
                : QuadPatch(verts, normals, uvs, a, b, d, c, strips, stripIndex++, grid.surface, grid.kind, cell));
        }
    }

    /// <summary>The render mesh's own triangles of a grid. <paramref name="flat"/> marks them as one flat face.</summary>
    static void AddGridTrianglePatches(in Grid grid, bool flat, List<Vector3> verts, List<Vector3> normals, List<Vector2> uvs,
        List<CsgSourcePatch> target)
    {
        for (int row = 0; row + 1 < grid.rows; row++)
            for (int column = 0; column + 1 < grid.columns; column++)
                AddCellTrianglePatches(grid, row, column, flat, verts, normals, uvs, target);
    }

    static void AddCellTrianglePatches(in Grid grid, int row, int column, bool flat, List<Vector3> verts, List<Vector3> normals,
        List<Vector2> uvs, List<CsgSourcePatch> target)
    {
        GridCell(grid, row, column, out int a, out int b, out int c, out int d);
        target.Add(TrianglePatch(verts, normals, uvs, a, grid.flip ? c : d, grid.flip ? d : c, grid.surface, grid.kind, flat, 0));
        target.Add(TrianglePatch(verts, normals, uvs, a, grid.flip ? d : b, grid.flip ? b : d, grid.surface, grid.kind, flat, 0));
    }

    static void AddFanPatches(in Shape shape, in Fan fan, List<Vector3> verts, List<Vector3> normals, List<Vector2> uvs,
        List<CsgSourcePatch> target)
    {
        int center = fan.first + fan.rimCount;
        for (int side = 0; side + 1 < fan.rimCount; side++)
        {
            int a = fan.first + side, b = a + 1;
            target.Add(TrianglePatch(verts, normals, uvs, center, fan.reverse ? b : a, fan.reverse ? a : b, fan.surface, fan.kind, true,
                CellId(shape, fan.solidStep, side)));
        }
    }

    /// <summary>
    /// Closes the cells of one ring step at one of its two rings, where the pipe has no face of its own:
    /// between two steps that are both cut (a face between cells), and where the part of the pipe that
    /// takes part in the CSG begins or ends (an internal cap). On a closed pipe the last step and the first
    /// are next to each other.
    /// </summary>
    static void AddCellRingFaces(in Shape shape, int step, int ringIndex, bool[] near, List<CsgSourcePatch> inside)
    {
        int steps = shape.rings.Length - 1;
        // The pipe's own end face closes the cells there.
        if (!shape.loop && (ringIndex == 0 || ringIndex == steps)) return;

        bool atStepStart = ringIndex == step;
        int neighbour = ((atStepStart ? step - 1 : step + 1) + steps) % steps;
        bool neighbourCut = near == null || near[neighbour];
        var kind = neighbourCut ? CsgSourceKind.CellFace : CsgSourceKind.InternalCap;
        bool hollow = shape.StepIsHollow(step);
        // Where the cavity ends at this ring and the face that ends it takes part in the cut, that face
        // closes the cells up to the inner wall.
        bool cavityEndsHere = !hollow && neighbourCut && shape.StepIsHollow(neighbour);

        Ring ring = shape.rings[ringIndex];
        Vector3 facing = atStepStart ? -ring.forward : ring.forward;
        for (int side = 0; side < shape.sides; side++)
        {
            Vector3 radial0 = ring.right * shape.directions[side].x + ring.up * shape.directions[side].y;
            Vector3 radial1 = ring.right * shape.directions[side + 1].x + ring.up * shape.directions[side + 1].y;
            Vector3 outer0 = ring.position + radial0 * ring.radius, outer1 = ring.position + radial1 * ring.radius;
            Vector3 inner0 = ring.position + radial0 * ring.innerRadius, inner1 = ring.position + radial1 * ring.innerRadius;
            int cell = CellId(shape, step, side), other = neighbourCut ? CellId(shape, neighbour, side) : 0;
            // A pipe with a cavity has a vertex at the inner wall's radius on every ring.
            if (shape.HasCavity) AddClosingQuad(inside, inner0, inner1, outer1, outer0, facing, kind, cell, other);
            if (hollow || cavityEndsHere) continue;
            if (shape.HasCavity) AddClosingTriangle(inside, ring.position, inner0, inner1, facing, kind, cell, other);
            else AddClosingTriangle(inside, ring.position, outer0, outer1, facing, kind, cell, other);
        }
    }

    /// <summary>
    /// Closes the cells of one ring step toward the sides next to them: a face from the outer wall to the
    /// inner wall where the step is hollow, and to the path where it is not.
    /// </summary>
    static void AddCellSideFaces(in Shape shape, int step, List<CsgSourcePatch> inside)
    {
        Ring a = shape.rings[step], b = shape.rings[step + 1];
        bool hollow = shape.StepIsHollow(step);
        for (int side = 0; side < shape.sides; side++)
            for (int end = 0; end < 2; end++)
            {
                int edge = side + end;
                // The arc's own edge face closes the first and the last side of an open arc.
                if (!shape.closedArc && (edge == 0 || edge == shape.sides)) continue;

                Vector2 direction = shape.directions[edge];
                Vector3 radialA = a.right * direction.x + a.up * direction.y, radialB = b.right * direction.x + b.up * direction.y;
                // The way the arc sweeps at this edge; the face on the side's first edge looks against it.
                Vector3 sweep = a.up * direction.x - a.right * direction.y;
                Vector3 facing = end == 0 ? -sweep : sweep;
                Vector3 outerA = a.position + radialA * a.radius, outerB = b.position + radialB * b.radius;
                Vector3 innerA = a.position + radialA * a.innerRadius, innerB = b.position + radialB * b.innerRadius;
                int cell = CellId(shape, step, side);
                // The side across the edge; a closed arc's last side meets its first.
                int other = CellId(shape, step, (side + (end == 0 ? shape.sides - 1 : 1)) % shape.sides);
                if (shape.HasCavity) AddClosingQuad(inside, innerA, innerB, outerB, outerA, facing, CsgSourceKind.CellFace, cell, other);
                if (hollow) continue;
                if (shape.HasCavity) AddClosingQuad(inside, a.position, b.position, innerB, innerA, facing, CsgSourceKind.CellFace, cell, other);
                else AddClosingQuad(inside, a.position, b.position, outerB, outerA, facing, CsgSourceKind.CellFace, cell, other);
            }
    }

    static void AddClosingQuad(List<CsgSourcePatch> target, Vector3 a, Vector3 b, Vector3 c, Vector3 d, Vector3 facing,
        CsgSourceKind kind, int cell, int otherCell)
    {
        AddClosingTriangle(target, a, b, c, facing, kind, cell, otherCell);
        AddClosingTriangle(target, a, c, d, facing, kind, cell, otherCell);
    }

    /// <summary>
    /// A triangle of a face that only closes a cell, wound to face <paramref name="facing"/>.
    /// <paramref name="otherCell"/> is the cell across a face between two cells.
    /// </summary>
    static void AddClosingTriangle(List<CsgSourcePatch> target, Vector3 a, Vector3 b, Vector3 c, Vector3 facing,
        CsgSourceKind kind, int cell, int otherCell)
    {
        if (Vector3.Dot(Vector3.Cross(b - a, c - a), facing) < 0f) (b, c) = (c, b);
        target.Add(new CsgSourcePatch
        {
            p0 = a, p1 = b, p2 = c, p3 = c,
            n0 = facing, n1 = facing, n2 = facing, n3 = facing,
            kind = kind,
            cell = cell,
            otherCell = otherCell,
        });
    }

    static CsgSourcePatch QuadPatch(List<Vector3> verts, List<Vector3> normals, List<Vector2> uvs, int i0, int i1, int i2, int i3,
        int strip, int stripIndex, int surface, CsgSourceKind kind, int cell)
    {
        return new CsgSourcePatch
        {
            p0 = verts[i0], p1 = verts[i1], p2 = verts[i2], p3 = verts[i3],
            n0 = normals[i0], n1 = normals[i1], n2 = normals[i2], n3 = normals[i3],
            uv0 = uvs[i0], uv1 = uvs[i1], uv2 = uvs[i2], uv3 = uvs[i3],
            hasUv = true,
            quad = true,
            strip = strip,
            stripIndex = stripIndex,
            cellsA = 1,
            cellsB = 1,
            surface = surface,
            kind = kind,
            cell = cell,
        };
    }

    static CsgSourcePatch TrianglePatch(List<Vector3> verts, List<Vector3> normals, List<Vector2> uvs, int a, int b, int c,
        int surface, CsgSourceKind kind, bool flat, int cell)
    {
        return new CsgSourcePatch
        {
            p0 = verts[a], p1 = verts[b], p2 = verts[c], p3 = verts[c],
            n0 = normals[a], n1 = normals[b], n2 = normals[c], n3 = normals[c],
            uv0 = uvs[a], uv1 = uvs[b], uv2 = uvs[c], uv3 = uvs[c],
            hasUv = true,
            flat = flat,
            surface = surface,
            kind = kind,
            cell = cell,
        };
    }
#endif
}

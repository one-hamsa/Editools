using System;
using System.Collections.Generic;
using UnityEngine;

public partial class Greyroad
{
#if UNITY_EDITOR
    // ─── Boolean solid (editor bake) ────────────────────────────

    // Longest strip of quads handed to the Boolean as one piece to rebuild; a longer stretch is split at a ring.
    const int k_MaxStripSteps = 32;

    internal override SolidForm OwnSolidForm => SolidForm.Patches;

    /// <summary>
    /// Adds the road's closed solid in local space, for a Boolean bake: every face of every stretch
    /// between gaps, whatever <see cref="ActiveFaces"/> says (a hidden face is marked, not left out).
    /// The ring steps near one of the <paramref name="regions"/> (bounds in the space
    /// <paramref name="toRegion"/> maps local points into; null = the whole road) go to
    /// <paramref name="inside"/> as strips of quads, one quad per face and ring step, closed off by
    /// internal caps: the Boolean cuts those and rebuilds each strip's surface. The other steps go to
    /// <paramref name="outside"/> as the render mesh's own triangles when given, else are left out.
    /// A <paramref name="draft"/> keeps only the rings the bends need and no subdivision across the
    /// faces, for a bake repeated on every event of an edit drag. With a <paramref name="ringSpacing"/>
    /// (world units; 0 = the road's own rings) the rings are spaced evenly at about that distance
    /// instead, with more where the road bends: for a road used as a cutter, whose own rings nobody
    /// sees, so the cut it leaves is divided evenly.
    /// </summary>
    internal override void AddSolidPatches(Matrix4x4 toRegion, List<Bounds> regions, bool draft, float ringSpacing,
        List<CsgSourcePatch> inside, List<CsgSourcePatch> outside)
    {
        float density = ComputeEffectiveDensity();
        RingFrame[] whole = BuildMeshFrames(density, draft, ringSpacing);
        // Legitimate filter: a road without a path (a ledge whose source has none) has no solid.
        if (whole.Length < 2) return;
        // Vertices across the top / bottom faces and across the side faces, as in the render mesh.
        int wN = 2, sN = 2;
        if (!draft)
        {
            ComputeCrossCells(density, whole, out int widthCells, out int sideCells);
            wN = widthCells + 1;
            sN = sideCells + 1;
        }

        var pieces = new List<Piece>(HasGaps ? _gaps.Count + 1 : 1);
        CollectPieces(whole, density, pieces, draft, ringSpacing);
        var verts = new List<Vector3>(whole.Length * 8);
        var normals = new List<Vector3>(whole.Length * 8);
        var uvs = new List<Vector2>(whole.Length * 8);
        var tris = new List<int>(whole.Length * 24);
        int strips = 0;
        foreach (var piece in pieces)
        {
            RingFrame[] frames = piece.frames;
            int steps = frames.Length - 1;
            bool[] near = regions != null ? StepsNearRegions(frames, toRegion, regions) : null;
            bool anyInside = near == null, anyOutside = false;
            if (near != null)
                foreach (bool stepNear in near)
                {
                    anyInside |= stepNear;
                    anyOutside |= !stepNear;
                }

            for (int face = FaceTop; face <= FaceRightSide; face++)
            {
                int slices = face == FaceTop || face == FaceBottom ? wN : sN;
                var kind = _activeFaces[face] ? CsgSourceKind.Visible : CsgSourceKind.Hidden;
                if (anyInside)
                {
                    // One quad per ring step. Normals come from the whole strip, so a cut stretch shades like its neighbours.
                    verts.Clear(); uvs.Clear(); tris.Clear();
                    EmitFaceStrip(frames, frames.Length, 2, face, verts, normals, uvs, tris);
                    SmoothNormals(verts, tris, normals);
                    int stripIndex = 0;
                    for (int step = 0; step < steps; step++)
                    {
                        if (near != null && !near[step]) { stripIndex = 0; continue; }
                        if (stripIndex == 0 || stripIndex == k_MaxStripSteps) { strips++; stripIndex = 0; }
                        // EmitFaceStrip's two triangles of the step are (v00, v10, v11) and (v00, v11, v01).
                        int v00 = step * 2, v01 = v00 + 1, v10 = v00 + 2, v11 = v00 + 3;
                        inside.Add(Quad(verts, normals, uvs, v00, v10, v11, v01, strips, stripIndex++, 1, slices - 1, face, kind));
                    }
                }
                if (anyOutside && outside != null)
                {
                    verts.Clear(); uvs.Clear(); tris.Clear();
                    EmitFaceStrip(frames, frames.Length, slices, face, verts, normals, uvs, tris);
                    SmoothNormals(verts, tris, normals);
                    int perStep = (slices - 1) * 6;
                    for (int step = 0; step < steps; step++)
                        if (!near[step]) AddTriangles(verts, normals, uvs, tris, step * perStep, perStep, face, kind, outside);
                }
            }

            if (piece.loop)
            {
                // A loop has no ends. Where the part near the regions begins or ends on its first ring, an internal cap closes it.
                if (near != null && near[0] != near[steps - 1])
                    AddSolidCap(near[0] ? frames[0] : frames[steps], wN, sN, near[0], CsgSourceKind.InternalCap, true, ref strips, inside, outside, verts, normals, uvs, tris);
            }
            else
            {
                // The stretch's own two ends; a cap that faces a gap always shows.
                var startKind = piece.startsAtGap || _activeFaces[FaceStartCap] ? CsgSourceKind.Visible : CsgSourceKind.Hidden;
                var endKind = piece.endsAtGap || _activeFaces[FaceEndCap] ? CsgSourceKind.Visible : CsgSourceKind.Hidden;
                bool startInside = near == null || near[0], endInside = near == null || near[steps - 1];
                AddSolidCap(frames[0], wN, sN, true, startKind, startInside, ref strips, inside, outside, verts, normals, uvs, tris);
                AddSolidCap(frames[steps], wN, sN, false, endKind, endInside, ref strips, inside, outside, verts, normals, uvs, tris);
            }
            if (near == null) continue;
            // Where the part near the regions begins or ends inside the stretch, an internal cap closes it.
            for (int ring = 1; ring < steps; ring++)
                if (near[ring - 1] != near[ring])
                    AddSolidCap(frames[ring], wN, sN, near[ring], CsgSourceKind.InternalCap, true, ref strips, inside, outside, verts, normals, uvs, tris);
        }
    }

    /// <summary>The ring steps of a stretch near one of the regions (see the base overload).</summary>
    bool[] StepsNearRegions(RingFrame[] frames, Matrix4x4 toRegion, List<Bounds> regions)
    {
        var ringBounds = new Bounds[frames.Length];
        for (int i = 0; i < frames.Length; i++)
        {
            RingCorners(frames[i], out Vector3 leftBottom, out Vector3 rightBottom, out Vector3 leftTop, out Vector3 rightTop);
            var bounds = new Bounds(toRegion.MultiplyPoint3x4(leftBottom), Vector3.zero);
            bounds.Encapsulate(toRegion.MultiplyPoint3x4(rightBottom));
            bounds.Encapsulate(toRegion.MultiplyPoint3x4(leftTop));
            bounds.Encapsulate(toRegion.MultiplyPoint3x4(rightTop));
            ringBounds[i] = bounds;
        }
        return StepsNearRegions(ringBounds, regions);
    }

    /// <summary>Bounds of the road's solid in the space <paramref name="toSpace"/> maps local points into. False when the road has no path.</summary>
    internal override bool TryGetSolidBounds(Matrix4x4 toSpace, out Bounds bounds)
    {
        bounds = default;
        RingFrame[] frames = BuildMeshFrames(ComputeEffectiveDensity());
        if (frames.Length < 2) return false;
        for (int i = 0; i < frames.Length; i++)
        {
            RingCorners(frames[i], out Vector3 leftBottom, out Vector3 rightBottom, out Vector3 leftTop, out Vector3 rightTop);
            if (i == 0) bounds = new Bounds(toSpace.MultiplyPoint3x4(leftBottom), Vector3.zero);
            else bounds.Encapsulate(toSpace.MultiplyPoint3x4(leftBottom));
            bounds.Encapsulate(toSpace.MultiplyPoint3x4(rightBottom));
            bounds.Encapsulate(toSpace.MultiplyPoint3x4(leftTop));
            bounds.Encapsulate(toSpace.MultiplyPoint3x4(rightTop));
        }
        return true;
    }

    /// <summary>A cap as one quad (its own strip) for the part the Boolean cuts, else as the render mesh's triangles.</summary>
    void AddSolidCap(in RingFrame frame, int wN, int sN, bool isStart, CsgSourceKind kind, bool toInside, ref int strips,
        List<CsgSourcePatch> inside, List<CsgSourcePatch> outside,
        List<Vector3> verts, List<Vector3> normals, List<Vector2> uvs, List<int> tris)
    {
        if (!toInside && outside == null) return;
        int face = isStart ? FaceStartCap : FaceEndCap;
        verts.Clear(); uvs.Clear(); tris.Clear();
        if (!toInside)
        {
            EmitCapQuad(frame, wN, sN, isStart, verts, normals, uvs, tris);
            SmoothNormals(verts, tris, normals);
            AddTriangles(verts, normals, uvs, tris, 0, tris.Count, face, kind, outside);
            return;
        }
        // Corners: 0 = top left, 1 = top right, 2 = bottom left, 3 = bottom right. EmitCapQuad winds the end
        // cap (0, 2, 3), (0, 3, 1) and the start cap the other way round, (0, 3, 2), (0, 1, 3).
        EmitCapQuad(frame, 2, 2, isStart, verts, normals, uvs, tris);
        SmoothNormals(verts, tris, normals);
        strips++;
        inside.Add(isStart
            ? Quad(verts, normals, uvs, 0, 1, 3, 2, strips, 0, wN - 1, sN - 1, face, kind)
            : Quad(verts, normals, uvs, 0, 2, 3, 1, strips, 0, sN - 1, wN - 1, face, kind));
    }

    static CsgSourcePatch Quad(List<Vector3> verts, List<Vector3> normals, List<Vector2> uvs, int i0, int i1, int i2, int i3,
        int strip, int stripIndex, int cellsA, int cellsB, int face, CsgSourceKind kind)
    {
        return new CsgSourcePatch
        {
            p0 = verts[i0], p1 = verts[i1], p2 = verts[i2], p3 = verts[i3],
            n0 = normals[i0], n1 = normals[i1], n2 = normals[i2], n3 = normals[i3],
            uv0 = uvs[i0], uv1 = uvs[i1], uv2 = uvs[i2], uv3 = uvs[i3],
            // An internal cap is not a surface of the road.
            hasUv = kind != CsgSourceKind.InternalCap,
            quad = true,
            strip = strip,
            stripIndex = stripIndex,
            cellsA = cellsA,
            cellsB = cellsB,
            surface = face,
            kind = kind,
        };
    }

    static void AddTriangles(List<Vector3> verts, List<Vector3> normals, List<Vector2> uvs, List<int> tris,
        int first, int count, int face, CsgSourceKind kind, List<CsgSourcePatch> target)
    {
        for (int i = first; i < first + count; i += 3)
        {
            int a = tris[i], b = tris[i + 1], c = tris[i + 2];
            target.Add(new CsgSourcePatch
            {
                p0 = verts[a], p1 = verts[b], p2 = verts[c], p3 = verts[c],
                n0 = normals[a], n1 = normals[b], n2 = normals[c], n3 = normals[c],
                uv0 = uvs[a], uv1 = uvs[b], uv2 = uvs[c], uv3 = uvs[c],
                hasUv = kind != CsgSourceKind.InternalCap,
                surface = face,
                kind = kind,
            });
        }
    }

    /// <summary>Replaces <paramref name="normals"/> with each vertex's area-weighted average of its triangles' normals.</summary>
    static void SmoothNormals(List<Vector3> verts, List<int> tris, List<Vector3> normals)
    {
        normals.Clear();
        for (int i = 0; i < verts.Count; i++) normals.Add(Vector3.zero);
        for (int i = 0; i < tris.Count; i += 3)
        {
            int a = tris[i], b = tris[i + 1], c = tris[i + 2];
            Vector3 normal = Vector3.Cross(verts[b] - verts[a], verts[c] - verts[a]);
            normals[a] += normal;
            normals[b] += normal;
            normals[c] += normal;
        }
        for (int i = 0; i < normals.Count; i++) normals[i] = normals[i].normalized;
    }
#endif
}

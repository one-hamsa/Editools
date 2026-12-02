using System;
using System.Collections.Generic;
using UnityEngine;

public partial class Greyroad
{
    // ─── Mesh generation ────────────────────────────────────────

    struct SplineSample
    {
        public Vector3 position;
        public Vector3 tangent;
        public float widthMul;
        public float heightMul;
        public float bankingAngle;
        public float arcLen; // cumulative distance along the spline, in local units
        public float param;  // segment index + fraction of that segment's length
    }

    /// <summary>
    /// Compact per-ring frame: position, tangent + rotated (right, up) basis already
    /// adjusted for the vertex's Banking angle. Cross-section is built in this basis.
    /// </summary>
    struct RingFrame
    {
        public Vector3 position;
        public Vector3 tangent;
        public Vector3 right; // along +width
        public Vector3 up;    // along +height
        public float halfWidth;
        public float halfHeight;
        public float arcLen;  // cumulative distance along the spline, in local units
        public float param;   // segment index + fraction of that segment's length
        public float lengthFraction; // 0 at the first ring, 1 at the last, by length: the blend of the corner offsets
        // Local-space offsets of the cross-section's corners from the box shape; zero without corner offsets.
        public Vector3 leftBottomOffset, rightBottomOffset, leftTopOffset, rightTopOffset;
    }

    protected override void GenerateMesh(Mesh mesh)
    {
        int vertCount = _vertices.Count;
        if (vertCount < 2) { mesh.Clear(); return; }

        float density = ComputeEffectiveDensity();

        RingFrame[] frames = BuildMeshFrames(density);
        int ringCount = frames.Length;
        if (ringCount < 2) { mesh.Clear(); return; }
        if (IsLedge) SyncLedgeVertices(frames);

        ComputeCrossCells(density, frames, out int widthCells, out int sideCells);

        // Vertices across the top / bottom faces and across the side faces.
        int wN = widthCells + 1;
        int sN = sideCells  + 1;

        // Accumulators
        var verts = new List<Vector3>(ringCount * 8);
        var norms = new List<Vector3>(ringCount * 8);
        var uvs   = new List<Vector2>(ringCount * 8);
        var tris  = new List<int>(ringCount * 24);

        // Helper: corner positions of one ring's cross-section (CCW looking down the tangent).
        // TR = +w +h, TL = -w +h, BL = -w -h, BR = +w -h
        // Local-2D coords (w, h) of the four corners:
        // For each side strip we emit a quad strip between ring i and ring i+1, with
        // wN or sN slices across the cross-section edge and (ringCount-1) slices along length.

        var pieces = new List<Piece>(HasGaps ? _gaps.Count + 1 : 1);
        CollectPieces(frames, density, pieces);
        // The caps facing a gap are always shown.
        foreach (var piece in pieces)
            EmitPiece(piece.frames, wN, sN, piece.startsAtGap || _activeFaces[FaceStartCap],
                piece.endsAtGap || _activeFaces[FaceEndCap], verts, norms, uvs, tris);

        mesh.Clear();
        mesh.SetVertices(verts);
        mesh.SetNormals(norms);
        mesh.SetUVs(0, uvs);
        mesh.SetTriangles(tris, 0);
        mesh.RecalculateNormals();
    }

    /// <summary>One unbroken stretch of the road: the whole road, or the part between two gaps.</summary>
    struct Piece
    {
        public RingFrame[] frames;
        public bool startsAtGap, endsAtGap;
    }

    /// <summary>
    /// The stretches the mesh is made of. Each stretch between gaps is built from the same rings as
    /// the whole road would be, so nothing outside a gap moves.
    /// </summary>
    void CollectPieces(RingFrame[] whole, float density, List<Piece> pieces, bool draft = false, float ringSpacing = 0f)
    {
        if (!HasGaps)
        {
            pieces.Add(new Piece { frames = whole });
            return;
        }
        float pieceStart = 0f, max = SegmentCount;
        float fromArc = whole[0].arcLen, length = whole[whole.Length - 1].arcLen - fromArc;
        for (int i = 0; i <= _gaps.Count; i++)
        {
            float pieceEnd = i < _gaps.Count ? _gaps[i].x : max;
            if (pieceEnd - pieceStart >= MinGapSpan)
            {
                RingFrame[] frames = BuildFrames(density, pieceStart, pieceEnd, draft, ringSpacing);
                if (frames.Length >= 2)
                {
                    ApplyCornerOffsets(frames, fromArc, length);
                    pieces.Add(new Piece { frames = frames, startsAtGap = pieceStart > 0f, endsAtGap = pieceEnd < max });
                }
            }
            if (i < _gaps.Count) pieceStart = _gaps[i].y;
        }
    }

    /// <summary>The four corners of a ring's cross-section in local space, with the corner offsets.</summary>
    void RingCorners(in RingFrame f, out Vector3 leftBottom, out Vector3 rightBottom, out Vector3 leftTop, out Vector3 rightTop)
    {
        Vector3 halfRight = f.right * (_baseWidth * f.halfWidth);
        Vector3 drop = f.up * -(_baseHeight * f.halfHeight * 2f);
        leftBottom  = f.position - halfRight + drop + f.leftBottomOffset;
        rightBottom = f.position + halfRight + drop + f.rightBottomOffset;
        leftTop     = f.position - halfRight + f.leftTopOffset;
        rightTop    = f.position + halfRight + f.rightTopOffset;
    }

    /// <summary>The faces of one unbroken stretch of the road, with its caps when asked for.</summary>
    void EmitPiece(RingFrame[] frames, int wN, int sN, bool startCap, bool endCap,
        List<Vector3> verts, List<Vector3> norms, List<Vector2> uvs, List<int> tris)
    {
        int ringCount = frames.Length;
        if (_activeFaces[FaceTop])      EmitFaceStrip(frames, ringCount, wN, FaceTop,      verts, norms, uvs, tris);
        if (_activeFaces[FaceBottom])   EmitFaceStrip(frames, ringCount, wN, FaceBottom,   verts, norms, uvs, tris);
        if (_activeFaces[FaceLeftSide]) EmitFaceStrip(frames, ringCount, sN, FaceLeftSide, verts, norms, uvs, tris);
        if (_activeFaces[FaceRightSide])EmitFaceStrip(frames, ringCount, sN, FaceRightSide,verts, norms, uvs, tris);
        if (startCap) EmitCapQuad(frames[0],             wN, sN, isStart: true,  verts, norms, uvs, tris);
        if (endCap)   EmitCapQuad(frames[ringCount - 1], wN, sN, isStart: false, verts, norms, uvs, tris);
    }

    /// <summary>Ring frames the mesh is built from (a ledge's derived path, else the road's own spline), with the corner offsets.</summary>
    RingFrame[] BuildMeshFrames(float density, bool draft = false, float ringSpacing = 0f)
    {
        RingFrame[] frames = IsLedge ? BuildLedgeFrames(draft, ringSpacing)
            : BuildFrames(density, 0f, SegmentCount, draft, ringSpacing);
        int last = frames.Length - 1;
        // Legitimate filter: a degenerate path has no rings to offset.
        if (last < 1) return frames;
        ApplyCornerOffsets(frames, frames[0].arcLen, frames[last].arcLen - frames[0].arcLen);
        return frames;
    }

    /// <summary>
    /// Sets the rings' length fractions over the whole road (from arc length <paramref name="fromArc"/>,
    /// <paramref name="length"/> long) and the corner offsets blended by them.
    /// </summary>
    void ApplyCornerOffsets(RingFrame[] frames, float fromArc, float length)
    {
        int last = frames.Length - 1;
        for (int i = 0; i <= last; i++)
        {
            ref RingFrame f = ref frames[i];
            f.lengthFraction = length > 1e-6f ? Mathf.Clamp01((f.arcLen - fromArc) / length) : (float)i / Mathf.Max(1, last);
            if (!HasCornerOffsets) continue;
            f.leftBottomOffset  = SectionOffset(f, Vector3.Lerp(_cornerOffsets[0], _cornerOffsets[4], f.lengthFraction));
            f.rightBottomOffset = SectionOffset(f, Vector3.Lerp(_cornerOffsets[1], _cornerOffsets[5], f.lengthFraction));
            f.leftTopOffset     = SectionOffset(f, Vector3.Lerp(_cornerOffsets[2], _cornerOffsets[6], f.lengthFraction));
            f.rightTopOffset    = SectionOffset(f, Vector3.Lerp(_cornerOffsets[3], _cornerOffsets[7], f.lengthFraction));
        }
    }

    /// <summary>Local-space vector of a corner offset given along a ring's right, up and path direction.</summary>
    static Vector3 SectionOffset(in RingFrame f, Vector3 offset) => f.right * offset.x + f.up * offset.y + f.tangent * offset.z;

    /// <summary>
    /// Ring frames of this road's own spline between two path parameters, in local space. A draft keeps
    /// only the rings the bends need; a <paramref name="ringSpacing"/> (world units) spaces them evenly.
    /// </summary>
    RingFrame[] BuildFrames(float density, float from, float to, bool draft = false, float ringSpacing = 0f,
        float lengthSubdivScale = 1f)
    {
        var samples = SampleSpline(density, from, to, draft, ringSpacing, lengthSubdivScale);
        var frames = new RingFrame[samples.Count];
        Vector3 refUp = transform.InverseTransformDirection(Vector3.up).normalized;
        ComputeRingFrames(samples, frames, refUp);
        return frames;
    }

    /// <summary>
    /// Ring frames of a ledge in its own local space: the source's rings over the ledge range,
    /// moved onto the followed edge. Using the source's rings keeps the two meshes aligned. The
    /// cross-section stands vertical whatever the source's banking, leaned by the tilt around
    /// the ledge's inner top edge, which sits on the source edge (moved by inset and rise).
    /// </summary>
    RingFrame[] BuildLedgeFrames(bool draft = false, float ringSpacing = 0f)
    {
        var source = _ledgeSource;
        var frames = source.BuildFrames(source.ComputeEffectiveDensity(), _ledgeStart, _ledgeEnd, draft, ringSpacing,
            Mathf.Max(0.1f, _lengthSubdivMultiplier));
        Transform from = source.transform, to = transform;
        Vector3 refUp = from.InverseTransformDirection(Vector3.up).normalized;
        for (int i = 0; i < frames.Length; i++)
        {
            RingFrame f = frames[i];
            Vector3 edge = f.position + f.right * (_ledgeSide * source._baseWidth * f.halfWidth);
            ReferenceFrame(f.tangent, refUp, out Vector3 flatRight, out Vector3 flatUp);
            Vector3 innerTop = edge - flatRight * (_ledgeSide * _ledgeInset) + flatUp * _ledgeRise;
            // A positive tilt turns the up axis toward the outward side.
            Quaternion tilt = Quaternion.AngleAxis(-_ledgeSide * _ledgeTilt, f.tangent);
            Vector3 right = tilt * flatRight;
            Vector3 up = tilt * flatUp;
            Vector3 position = innerTop + right * (_ledgeSide * _baseWidth * 0.5f);
            f.position = to.InverseTransformPoint(from.TransformPoint(position));
            f.tangent = to.InverseTransformDirection(from.TransformDirection(f.tangent));
            f.right = to.InverseTransformDirection(from.TransformDirection(right));
            f.up = to.InverseTransformDirection(from.TransformDirection(up));
            f.halfWidth = 0.5f;
            f.halfHeight = 0.5f;
            frames[i] = f;
        }
        return frames;
    }

    static readonly List<int> s_ledgeVertexRings = new List<int>(32);

    /// <summary>
    /// Overwrites a ledge's stored vertices with points on its derived path (both ends plus one per
    /// source vertex crossed), so code that reads the vertices sees the real path.
    /// </summary>
    void SyncLedgeVertices(RingFrame[] frames)
    {
        PickLedgeVertexRings(frames, s_ledgeVertexRings);
        WriteLedgeVertices(frames, s_ledgeVertexRings);
    }

    /// <summary>Rings of a ledge's derived path that become its vertices: both ends plus one per source vertex crossed.</summary>
    static void PickLedgeVertexRings(RingFrame[] frames, List<int> rings)
    {
        rings.Clear();
        int last = frames.Length - 1;
        for (int i = 0; i <= last; i++)
        {
            RingFrame f = frames[i];
            bool end = i == 0 || i == last;
            bool onSourceVertex = Mathf.Abs(f.param - Mathf.Round(f.param)) < 1e-4f;
            if (!end && !onSourceVertex) continue;
            if (!end && (f.position - frames[rings[rings.Count - 1]].position).sqrMagnitude < 1e-4f) continue;
            rings.Add(i);
        }
    }

    /// <summary>
    /// Overwrites the stored vertices with one vertex per listed ring: on the ring, handle along its
    /// tangent, a third of the shorter neighbouring span long, banked like the ring.
    /// </summary>
    void WriteLedgeVertices(RingFrame[] frames, List<int> rings)
    {
        _vertices.Clear();
        Vector3 refUp = transform.InverseTransformDirection(Vector3.up).normalized;
        for (int i = 0; i < rings.Count; i++)
        {
            RingFrame f = frames[rings[i]];
            ReferenceFrame(f.tangent, refUp, out _, out Vector3 unbankedUp);
            _vertices.Add(new RoadVertex
            {
                position         = f.position,
                handleRotation   = Quaternion.LookRotation(f.tangent, Vector3.up),
                widthMultiplier  = 1f,
                heightMultiplier = 1f,
                bankingAngle     = Vector3.SignedAngle(unbankedUp, f.up, f.tangent) * Mathf.Deg2Rad,
            });
        }

        for (int i = 0; i < _vertices.Count; i++)
        {
            var v = _vertices[i];
            float span = float.MaxValue;
            if (i > 0) span = Mathf.Min(span, Vector3.Distance(v.position, _vertices[i - 1].position));
            if (i < _vertices.Count - 1) span = Mathf.Min(span, Vector3.Distance(v.position, _vertices[i + 1].position));
            v.handleLength = Mathf.Max(0.01f, span / 3f);
            _vertices[i] = v;
        }
    }

    /// <summary>Most vertices a ledge's path is baked into when it is unlinked.</summary>
    const int k_MaxBakedLedgeVertices = 64;

    /// <summary>
    /// Writes a ledge's derived path into its own data, so the road keeps its path and texture mapping
    /// once the link is gone: vertices are added on the derived path until the road's own spline follows
    /// it, the stored handles and banking are used as written, and the V texture coordinate keeps
    /// following the source's path length.
    /// </summary>
    void BakeLedgePath()
    {
        RingFrame[] frames = BuildLedgeFrames();
        int last = frames.Length - 1;
        // Legitimate filter: a degenerate path has nothing to keep.
        if (last < 1) return;

        _splineSmoothing = 0f;
        _bankingRelaxation = 0f;

        var rings = s_ledgeVertexRings;
        PickLedgeVertexRings(frames, rings);
        float tolerance = Mathf.Max(0.001f, _baseWidth * 0.005f);
        while (true)
        {
            WriteLedgeVertices(frames, rings);
            if (rings.Count >= k_MaxBakedLedgeVertices) break;

            // The ring the road's own spline strays furthest from, sideways, becomes the next vertex.
            int worstRing = -1, insertAt = -1;
            float worst = tolerance;
            for (int seg = 0; seg < rings.Count - 1; seg++)
            {
                int from = rings[seg], to = rings[seg + 1];
                float span = frames[to].arcLen - frames[from].arcLen;
                if (to - from < 2 || span < 1e-6f) continue;
                GetSegmentControlPoints(seg, out Vector3 p0, out Vector3 p1, out Vector3 p2, out Vector3 p3);
                for (int ring = from + 1; ring < to; ring++)
                {
                    RingFrame f = frames[ring];
                    float t = (f.arcLen - frames[from].arcLen) / span;
                    Vector3 offset = GreySplineMath.Bezier(p0, p1, p2, p3, t) - f.position;
                    offset -= f.tangent * Vector3.Dot(offset, f.tangent);
                    float deviation = offset.magnitude;
                    if (deviation <= worst) continue;
                    worst = deviation;
                    worstRing = ring;
                    insertAt = seg + 1;
                }
            }
            if (worstRing < 0) break;
            rings.Insert(insertAt, worstRing);
        }

        // A ledge's V runs on the source's path length from the range start; the road's own path
        // starts at 0 and has another length.
        RingFrame[] ownFrames = BuildFrames(ComputeEffectiveDensity(), 0f, SegmentCount);
        float ownLength = ownFrames.Length > 1 ? ownFrames[ownFrames.Length - 1].arcLen - ownFrames[0].arcLen : 0f;
        _perFaceUv = true;
        _uvPathLengthScale = ownLength > 1e-6f ? (frames[last].arcLen - frames[0].arcLen) / ownLength : 1f;
        _uvPathLengthOffset = frames[0].arcLen;
    }

    /// <summary>Path length the V texture coordinate is computed from, for a ring at <paramref name="arcLen"/>.</summary>
    float UvPathLength(float arcLen) => IsLedge ? arcLen : arcLen * _uvPathLengthScale + _uvPathLengthOffset;

    /// <summary>One cross-section of the path the mesh is built from, in world space.</summary>
    public struct PathFrame
    {
        public Vector3 position;  // top centre of the box shape
        public Vector3 tangent;   // unit, toward higher path parameters
        public Vector3 halfRight; // top centre to the right top edge of the box shape
        public Vector3 drop;      // top to bottom of the box shape
        public float param;       // segment index + length fraction; a ledge reports its source's parameter
        public float lengthFraction; // 0 at the first frame, 1 at the last, by length: the blend of the corner offsets
        // The cross-section's corners with the corner offsets.
        public Vector3 leftBottom, rightBottom, leftTop, rightTop;
    }

    /// <summary>
    /// World-space cross-sections along the path the mesh is built from, in path order. For a
    /// ledge this is its derived path, with <see cref="PathFrame.param"/> on the source road.
    /// </summary>
    public void GetPathFramesWorld(List<PathFrame> result)
    {
        result.Clear();
        RingFrame[] frames = BuildMeshFrames(ComputeEffectiveDensity());
        foreach (var f in frames)
        {
            Vector3 halfRight = f.right * (_baseWidth * f.halfWidth);
            Vector3 drop = f.up * -(_baseHeight * f.halfHeight * 2f);
            result.Add(new PathFrame
            {
                position       = transform.TransformPoint(f.position),
                tangent        = transform.TransformDirection(f.tangent),
                halfRight      = transform.TransformVector(halfRight),
                drop           = transform.TransformVector(drop),
                param          = f.param,
                lengthFraction = f.lengthFraction,
                leftBottom     = transform.TransformPoint(f.position - halfRight + drop + f.leftBottomOffset),
                rightBottom    = transform.TransformPoint(f.position + halfRight + drop + f.rightBottomOffset),
                leftTop        = transform.TransformPoint(f.position - halfRight + f.leftTopOffset),
                rightTop       = transform.TransformPoint(f.position + halfRight + f.rightTopOffset),
            });
        }
    }

    static void ComputeRingFrames(List<SplineSample> samples, RingFrame[] frames, Vector3 refUp)
    {
        for (int ring = 0; ring < samples.Count; ring++)
        {
            var s = samples[ring];
            Vector3 forward = s.tangent.normalized;
            if (forward.sqrMagnitude < 0.0001f) forward = Vector3.forward;

            // Cross-sections stay perpendicular to the path; orientation cannot narrow the road.
            ReferenceFrame(forward, refUp, out Vector3 right, out Vector3 up);

            float bank = s.bankingAngle;
            if (Mathf.Abs(bank) > 0.00001f)
            {
                Quaternion q = Quaternion.AngleAxis(bank * Mathf.Rad2Deg, forward);
                right = q * right;
                up    = q * up;
            }

            frames[ring].position   = s.position;
            frames[ring].tangent    = forward;
            frames[ring].right      = right;
            frames[ring].up         = up;
            frames[ring].halfWidth  = 0.5f * Mathf.Max(0f, s.widthMul);
            frames[ring].halfHeight = 0.5f * Mathf.Max(0f, s.heightMul);
            frames[ring].arcLen     = s.arcLen;
            frames[ring].param      = s.param;
        }
    }

    // Inset from the 0/1 ends of the U span. Faces sitting at exactly U=0 or U=1 (the side
    // walls) would otherwise sample a repeating texture right on its wrap seam — at exactly
    // 1.0 the sampler wraps to the opposite edge of the texture.
    const float k_UvEdgeInset = 0.01f;

    /// <summary>
    /// Position of a point on the cross-section edge of one face, parameterized by u in [0,1].
    /// u directions are chosen so that — with rings progressing along +tangent — the cross product
    /// (tangent × u_dir) equals the face's outward normal, allowing a unified winding for all four
    /// side faces in EmitFaceStrip.
    /// uvU is the texture U coordinate as a top-down projection: 0 at the left edge (-width),
    /// 1 at the right edge (+width), regardless of the actual width. Side faces sit at a constant
    /// width position, so they get a constant uvU (the texture's edge column stretches down them).
    /// With <paramref name="faceUv"/> every face spans U 0-1 across itself instead (uvU = u), so the
    /// texture lies on each face the way it lies on the top.
    /// </summary>
    void SampleFaceEdge(in RingFrame f, int face, float u, float baseWidth, float baseHeight, bool faceUv,
        out Vector3 pos, out Vector3 normal, out float uvU)
    {
        // Spline runs along the TOP of the road. Top h = 0, bottom h = -fullH.
        // Increasing baseHeight extends the body DOWNWARD; the top stays at the spline.
        float halfW = baseWidth * f.halfWidth;
        float fullH = baseHeight * (f.halfHeight * 2f);
        float w, h;
        Vector3 offset;
        switch (face)
        {
            case FaceTop:    // u: -w → +w at h=0 → u_dir = +right, tangent×right = up ✓
                w = Mathf.Lerp(-halfW, +halfW, u); h = 0f;
                offset = Vector3.Lerp(f.leftTopOffset, f.rightTopOffset, u);
                normal = f.up;
                break;
            case FaceBottom: // u: +w → -w at h=-fullH → u_dir = -right, tangent×(-right) = -up ✓
                w = Mathf.Lerp(+halfW, -halfW, u); h = -fullH;
                offset = Vector3.Lerp(f.rightBottomOffset, f.leftBottomOffset, u);
                normal = -f.up;
                break;
            case FaceLeftSide:  // u: -fullH → 0 at -w → u_dir = +up, tangent×up = -right ✓
                w = -halfW; h = Mathf.Lerp(-fullH, 0f, u);
                offset = Vector3.Lerp(f.leftBottomOffset, f.leftTopOffset, u);
                normal = -f.right;
                break;
            case FaceRightSide: // u: 0 → -fullH at +w → u_dir = -up, tangent×(-up) = +right ✓
                w = +halfW; h = Mathf.Lerp(0f, -fullH, u);
                offset = Vector3.Lerp(f.rightTopOffset, f.rightBottomOffset, u);
                normal = f.right;
                break;
            default:
                w = 0f; h = 0f; offset = Vector3.zero; normal = f.tangent;
                break;
        }
        pos = f.position + f.right * w + f.up * h + offset;
        uvU = faceUv ? u : halfW > 1e-5f ? (w + halfW) / (2f * halfW) : 0.5f;
        uvU = Mathf.Clamp(uvU, k_UvEdgeInset, 1f - k_UvEdgeInset);
    }

    void EmitFaceStrip(RingFrame[] frames, int ringCount, int edgeVerts, int face,
        List<Vector3> verts, List<Vector3> norms, List<Vector2> uvs, List<int> tris)
    {
        int baseIndex = verts.Count;
        int slices = Mathf.Max(2, edgeVerts);
        bool faceUv = IsLedge || _perFaceUv;

        for (int ring = 0; ring < ringCount; ring++)
        {
            for (int i = 0; i < slices; i++)
            {
                float u = i / (float)(slices - 1);
                SampleFaceEdge(frames[ring], face, u, _baseWidth, _baseHeight, faceUv, out Vector3 p, out Vector3 n, out float uvU);
                verts.Add(p);
                norms.Add(n);
                // U spans 0-1 across the width (a road: top-down projection; a ledge: each face), V repeats by arc length.
                uvs.Add(new Vector2(uvU * _uvUMultiplier + _uvUOffset, UvPathLength(frames[ring].arcLen) * _uvVMultiplier + _uvVOffset));
            }
        }

        for (int ring = 0; ring < ringCount - 1; ring++)
        {
            for (int i = 0; i < slices - 1; i++)
            {
                int v00 = baseIndex + ring       * slices + i;
                int v01 = baseIndex + ring       * slices + i + 1;
                int v10 = baseIndex + (ring + 1) * slices + i;
                int v11 = baseIndex + (ring + 1) * slices + i + 1;

                // Unified winding: (ring_dir, u_dir) chosen per face so this CCW order
                // produces the desired outward normal. See SampleFaceEdge for u-direction logic.
                tris.Add(v00); tris.Add(v10); tris.Add(v11);
                tris.Add(v00); tris.Add(v11); tris.Add(v01);
            }
        }
    }

    void EmitCapQuad(in RingFrame f, int wN, int sN, bool isStart,
        List<Vector3> verts, List<Vector3> norms, List<Vector2> uvs, List<int> tris)
    {
        float halfW = _baseWidth  * f.halfWidth;
        float fullH = _baseHeight * (f.halfHeight * 2f);
        // Cap normal points away from the spline interior.
        Vector3 normal = isStart ? -f.tangent : f.tangent;

        int baseIndex = verts.Count;
        int rows = Mathf.Max(2, sN);
        int cols = Mathf.Max(2, wN);
        bool faceUv = IsLedge || _perFaceUv;

        for (int j = 0; j < rows; j++)
        {
            float sv = j / (float)(rows - 1);            // 0 → top, 1 → bottom (along height)
            float h  = Mathf.Lerp(0f, -fullH, sv);       // top at spline, bottom hangs below
            for (int i = 0; i < cols; i++)
            {
                float su = i / (float)(cols - 1);        // 0 → left, 1 → right (along width)
                float w  = Mathf.Lerp(-halfW, +halfW, su);
                Vector3 offset = Vector3.Lerp(Vector3.Lerp(f.leftTopOffset, f.rightTopOffset, su),
                    Vector3.Lerp(f.leftBottomOffset, f.rightBottomOffset, su), sv);
                verts.Add(f.position + f.right * w + f.up * h + offset);
                norms.Add(normal);
                // A road's caps are vertical, so the top-down projection collapses their height axis:
                // U spans the width, V is the cap's constant arc-length position. A ledge's cap spans U 0-1
                // across itself, left to right seen from outside, and V repeats by height above its bottom.
                float capU = Mathf.Clamp(faceUv && !isStart ? 1f - su : su, k_UvEdgeInset, 1f - k_UvEdgeInset);
                float capV = faceUv ? fullH * (1f - sv) : UvPathLength(f.arcLen);
                uvs.Add(new Vector2(capU * _uvUMultiplier + _uvUOffset, capV * _uvVMultiplier + _uvVOffset));
            }
        }

        for (int j = 0; j < rows - 1; j++)
        {
            for (int i = 0; i < cols - 1; i++)
            {
                int v00 = baseIndex + j       * cols + i;
                int v01 = baseIndex + j       * cols + i + 1;
                int v10 = baseIndex + (j + 1) * cols + i;
                int v11 = baseIndex + (j + 1) * cols + i + 1;

                // Winding chosen so the visible face matches `normal`. With our cap loop
                // (j down → -height, i right → +width) the natural (v00,v10,v11)+(v00,v11,v01)
                // winding produces +tangent (end-cap outward). Start cap reverses for -tangent.
                if (isStart)
                {
                    tris.Add(v00); tris.Add(v11); tris.Add(v10);
                    tris.Add(v00); tris.Add(v01); tris.Add(v11);
                }
                else
                {
                    tris.Add(v00); tris.Add(v10); tris.Add(v11);
                    tris.Add(v00); tris.Add(v11); tris.Add(v01);
                }
            }
        }
    }

    // ─── Editor warning gizmo ───────────────────────────────────

    // Flags corners too tight for the road's width. A constant-width ribbon physically can't turn
    // sharper than its own half-width without the inner wall folding through itself — even spacing
    // can't fix that, it's geometry. We mark those spots in red so the turn can be widened or the
    // road narrowed. Only drawn while selected, so there's no cost otherwise.
    void OnDrawGizmosSelected()
    {
        if (_vertices == null || _vertices.Count < 2) return;
        int segCount = _vertices.Count - 1;
        Gizmos.color = new Color(1f, 0.18f, 0.1f, 1f);
        float worldScale = Mathf.Abs(transform.lossyScale.x);
        float markerSize = Mathf.Max(0.25f, _baseWidth * 0.12f) * (worldScale > 0.0001f ? worldScale : 1f);

        for (int seg = 0; seg < segCount; seg++)
        {
            GetSegmentControlPoints(seg, out Vector3 p0, out Vector3 p1, out Vector3 p2, out Vector3 p3);
            const int N = 32;
            for (int k = 0; k <= N; k++)
            {
                float t = k / (float)N;
                float u = 1f - t;
                Vector3 d1 = 3f * u * u * (p1 - p0) + 6f * u * t * (p2 - p1) + 3f * t * t * (p3 - p2);
                Vector3 d2 = 6f * u * (p2 - 2f * p1 + p0) + 6f * t * (p3 - 2f * p2 + p1);
                float speed = d1.magnitude;
                if (speed < 1e-4f) continue;
                float curvature = Vector3.Cross(d1, d2).magnitude / (speed * speed * speed);
                if (curvature < 1e-6f) continue;

                float radius = 1f / curvature;
                float wMul = Mathf.Lerp(_vertices[seg].widthMultiplier, _vertices[seg + 1].widthMultiplier, t);
                float halfW = _baseWidth * 0.5f * Mathf.Max(0.001f, wMul);
                if (radius < halfW)
                {
                    Vector3 world = transform.TransformPoint(GreySplineMath.Bezier(p0, p1, p2, p3, t));
                    Gizmos.DrawSphere(world, markerSize);
                }
            }
        }
    }
}

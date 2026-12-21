#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Pool;
using Editools.Geometry;

sealed partial class GreyBooleanBake
{
    // ─── Mesh output: group fragments per source face, mesh each as a grid in its own frame ──

    void BuildMesh(Mesh mesh, CsgSolid solid, bool[] activeFaces, float uvScale)
    {
        float density = ComputeEffectiveDensity(); // vertices per world meter; 0 = outline vertices only

        var polys = new List<CsgPolygon>();
        // Fragments of curved inputs go by their source patches (see the curved pass below), not by box face.
        var curvedPolys = new List<CsgPolygon>();
        // True when a cut face takes UVs from its Operator: the result then has UVs whatever the Subject's tile scale.
        bool cutFaceUvs = false;
        foreach (var p in solid.polygons)
        {
            if (p.tag >= k_SourceBase)
            {
                var source = _sources[p.tag - k_SourceBase];
                if (source.role == k_HiddenSubjectFace) continue;
                curvedPolys.Add(p);
                cutFaceUvs |= source.role != k_SubjectBodyTag && source.patch.hasUv;
                continue;
            }
            if (p.tag == k_HiddenSubjectFace || (p.tag >= 0 && p.tag < 6 && activeFaces != null && !activeFaces[p.tag])) continue;
            polys.Add(p);
        }

        var groups = GroupSurfaces(polys, density > 0f);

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
            float faceDensity = density * polys[group[0]].subdivisionMultiplier;
            EmitSurface(group, polys, localToWorld, faceDensity, uvScale, verts, normals, uvs, slotTris[slot]);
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
        // A 0 UV tile scale on the subject Greybox means no UVs (a Planar UV projection still adds them),
        // unless a cut face carries its Operator's UVs; the projected faces then have UV (0, 0).
        if (uvScale != 0f || cutFaceUvs) mesh.SetUVs(0, uvs);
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
    /// vertex takes its normal from the source triangle by position, and its UV too on a Subject surface
    /// and on a cut surface whose Operator has UVs (<see cref="CsgSourcePatch.hasUv"/>). Any other cut
    /// surface is box-projected like every other cut. Vertices are shared within one surface of the input
    /// (see <see cref="TryGetSharedVertex"/>).
    /// </summary>
    static void EmitCurvedTriangle(CsgPolygon polygon, in Source source, float uvScale, Dictionary<(Vector3, int), int> sharedVertices,
        List<Vector3> verts, List<Vector3> normals, List<Vector2> uvs, List<int> tris)
    {
        CsgSourcePatch t = source.patch;
        Vector3 planeNormal = polygon.plane.normal;
        Vector3 edgeB = t.p1 - t.p0, edgeC = t.p2 - t.p0;
        // A cutter's faces end up inside-out on the result.
        bool insideOut = Vector3.Dot(Vector3.Cross(edgeB, edgeC), planeNormal) < 0f;
        bool sourceUv = source.role == k_SubjectBodyTag || t.hasUv;
        int shareKey = ShareKey(t.surface, sourceUv, planeNormal, insideOut);

        double bb = Dot(edgeB, edgeB), bc = Dot(edgeB, edgeC), cc = Dot(edgeC, edgeC);
        double denominator = bb * cc - bc * bc;

        int count = polygon.verts.Count;
        Span<int> indices = count <= 32 ? stackalloc int[count] : new int[count];
        for (int i = 0; i < count; i++)
        {
            Vector3 position = polygon.verts[i];
            // Barycentric weights of the position in the source triangle.
            Vector3 offset = position - t.p0;
            double ob = Dot(offset, edgeB), oc = Dot(offset, edgeC);
            float weightB = (float)((cc * ob - bc * oc) / denominator);
            float weightC = (float)((bb * oc - bc * ob) / denominator);
            float weightA = 1f - weightB - weightC;
            Vector2 uv = sourceUv ? weightA * t.uv0 + weightB * t.uv1 + weightC * t.uv2 : BoxProjectUv(position, planeNormal, uvScale);
            int vertexKey = shareKey;
            if (!TryGetSharedVertex(sharedVertices, uvs, position, uv, ref vertexKey, out int index))
            {
                Vector3 normal = (weightA * t.n0 + weightB * t.n1 + weightC * t.n2).normalized;
                index = verts.Count;
                verts.Add(position);
                normals.Add(insideOut ? -normal : normal);
                uvs.Add(uv);
                sharedVertices.Add((position, vertexKey), index);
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
    static int ShareKey(int surface, bool sourceUv, Vector3 facing, bool insideOut)
    {
        float ax = Mathf.Abs(facing.x), ay = Mathf.Abs(facing.y), az = Mathf.Abs(facing.z);
        int projection = sourceUv ? 3 : ax >= ay && ax >= az ? 0 : ay >= az ? 1 : 2;
        return ((surface * 4 + projection) << 1) | (insideOut ? 1 : 0);
    }

    // Added to a share key for each further vertex at one position of one surface; every share key is below it.
    const int k_ShareKeyUvStep = 1 << 28;
    // Two vertices at one position of one surface share when their UVs are this close (squared distance).
    const float k_SharedUvToleranceSqr = 1e-6f;

    /// <summary>
    /// Finds the vertex already emitted at a position under a share key, with this UV. One position of one
    /// surface can have two UVs (the seam of a closed pipe's wall, the first and last ring of a closed
    /// path); those vertices stay apart. Without a match <paramref name="shareKey"/> is the key to add the
    /// new vertex under.
    /// </summary>
    static bool TryGetSharedVertex(Dictionary<(Vector3, int), int> sharedVertices, List<Vector2> uvs, Vector3 position,
        Vector2 uv, ref int shareKey, out int index)
    {
        while (sharedVertices.TryGetValue((position, shareKey), out index))
        {
            // Written so that a UV that is not a number shares too, instead of adding a key on every call.
            if (!((uvs[index] - uv).sqrMagnitude > k_SharedUvToleranceSqr)) return true;
            shareKey += k_ShareKeyUvStep;
        }
        return false;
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
    /// point goes back onto the CSG surface of its quad and takes its normal from that quad's corners, and
    /// its UV too on a Subject surface and on a cut surface whose Operator has UVs
    /// (<see cref="CsgSourcePatch.hasUv"/>); any other cut surface is box-projected.
    /// </summary>
    bool TryMeshStrip(List<CsgPolygon> fragments, FaceFrame[] frames, CsgSourcePatch[] patches, bool[] present,
        bool subjectSurface, Matrix4x4 localToWorld, float density, float uvScale, Dictionary<(Vector3, int), int> sharedVertices,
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

        int cellsAlong = subjectSurface ? Mathf.Max(1, patches[reference].cellsA)
            : Segments(frames[reference].WorldLengthA(localToWorld), density);
        int cellsAcross = subjectSurface ? Mathf.Max(1, patches[reference].cellsB)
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
            bool sourceUv = subjectSurface || patch.hasUv;
            int shareKey = ShareKey(patch.surface, sourceUv, faceNormal, insideOut);
            float w0 = (1f - a) * (1f - b), w1 = a * (1f - b), w2 = a * b, w3 = (1f - a) * b;
            Vector2 uv = sourceUv ? w0 * patch.uv0 + w1 * patch.uv1 + w2 * patch.uv2 + w3 * patch.uv3
                : BoxProjectUv(position, faceNormal, uvScale);
            if (!TryGetSharedVertex(sharedVertices, uvs, position, uv, ref shareKey, out int vertex))
            {
                Vector3 normal = (w0 * patch.n0 + w1 * patch.n1 + w2 * patch.n2 + w3 * patch.n3).normalized;
                vertex = verts.Count;
                verts.Add(position);
                normals.Add(insideOut ? -normal : normal);
                uvs.Add(uv);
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

    List<List<int>> GroupSurfaces(List<CsgPolygon> polygons, bool subdivide)
    {
        var groups = new List<List<int>>(16);
        for (int i = 0; i < polygons.Count; i++)
        {
            List<int> match = null;
            foreach (var group in groups)
            {
                var first = polygons[group[0]];
                if (subdivide && first.subdivisionMultiplier != polygons[i].subdivisionMultiplier) continue;
                if (!SameSurface(first, polygons[i])) continue;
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

using System.Collections.Generic;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Pool;
using UnityEngine.Rendering;

/// <summary>
/// Builds the generated half of a <see cref="GreySymmetryPlane"/>. Each visible grey primitive under
/// the plane is handled as its own object. One on the kept side gets a mirrored copy that references
/// the same meshes and materials. One on the other side is hidden. One that crosses the plane is
/// hidden and replaced by its kept half and that half's mirrored copy. Only a mesh that crosses the
/// plane is recomputed.
/// </summary>
static class GreySymmetryBake
{
    const string k_UpdateLabel = "Update Symmetry";
    const string k_ClearLabel = "Clear Symmetry";
    const string k_CreateHandleLabel = "Create Plane Handle";
    const string k_HandleName = "Plane Handle";
    const string k_CutMeshName = "GreySymmetry Cut Mesh";
    const string k_CutColliderName = "GreySymmetry Cut Collider";
    const int k_ProgressInterval = 256;

    enum Side { Kept, Removed, Crossing }

    struct Source
    {
        public GreyPrimitive primitive;
        public Mesh mesh;
        public Side side;
        // Signed distance to the plane of a mesh-space position p: dot(planeCoefficients, p) + planeOffset.
        public Vector3 planeCoefficients;
        public float planeOffset;
    }

    internal static void Update(GreySymmetryPlane plane)
    {
        // A prefab keeps its meshes as sub-assets of the prefab file; the generated meshes are scene-embedded.
        if (EditorUtility.IsPersistent(plane) || PrefabStageUtility.GetPrefabStage(plane.gameObject) != null)
        {
            Debug.LogError($"[GreySymmetry] '{plane.name}' is inside a prefab. Update a symmetry plane in a scene.", plane);
            return;
        }
        if (plane.Handle == null)
        {
            Debug.LogError($"[GreySymmetry] '{plane.name}' has no Plane Handle. Create one in its inspector.", plane);
            return;
        }
        if (!CanReplaceOutput(plane)) return;

        Undo.SetCurrentGroupName(k_UpdateLabel);
        int undoGroup = Undo.GetCurrentGroup();
        Undo.RecordObject(plane, k_UpdateLabel);
        ShowHidden(plane, k_UpdateLabel);
        DestroyOutput(plane);

        using var sourcesScope = ListPool<Source>.Get(out var sources);
        CollectSources(plane, sources);
        try
        {
            Build(plane, sources);
        }
        finally
        {
            EditorUtility.ClearProgressBar();
        }

        EditorUtility.SetDirty(plane);
        PrefabUtility.RecordPrefabInstancePropertyModifications(plane);
        Undo.CollapseUndoOperations(undoGroup);
    }

    /// <summary>Removes the generated objects and shows everything the last update hid.</summary>
    internal static void Clear(GreySymmetryPlane plane)
    {
        if (!CanReplaceOutput(plane)) return;

        Undo.SetCurrentGroupName(k_ClearLabel);
        int undoGroup = Undo.GetCurrentGroup();
        Undo.RecordObject(plane, k_ClearLabel);
        ShowHidden(plane, k_ClearLabel);
        DestroyOutput(plane);

        EditorUtility.SetDirty(plane);
        PrefabUtility.RecordPrefabInstancePropertyModifications(plane);
        Undo.CollapseUndoOperations(undoGroup);
    }

    /// <summary>Creates the object that positions the mirror plane, on the symmetry object's own position.</summary>
    internal static void CreateHandle(GreySymmetryPlane plane)
    {
        var handleObject = new GameObject(k_HandleName);
        handleObject.transform.SetParent(plane.transform, false);
        var handle = handleObject.AddComponent<GreySymmetryPlaneHandle>();
        handle.Owner = plane;
        Undo.RegisterCreatedObjectUndo(handleObject, k_CreateHandleLabel);

        Undo.RecordObject(plane, k_CreateHandleLabel);
        plane.Handle = handle;
        EditorUtility.SetDirty(plane);
        PrefabUtility.RecordPrefabInstancePropertyModifications(plane);
    }

    // Unity refuses to destroy an object that a prefab instance gets from its prefab.
    static bool CanReplaceOutput(GreySymmetryPlane plane)
    {
        var output = plane.Output;
        if (output == null) return true; // Never updated, or the generated objects were deleted.
        if (!PrefabUtility.IsPartOfPrefabInstance(output) || PrefabUtility.IsAddedGameObjectOverride(output.gameObject))
            return true;
        Debug.LogError($"[GreySymmetry] '{plane.name}': '{output.name}' comes from the prefab of this instance and " +
                       "cannot be replaced here. Unpack the instance first.", plane);
        return false;
    }

    static void ShowHidden(GreySymmetryPlane plane, string undoLabel)
    {
        foreach (var hidden in plane.Hidden)
        {
            if (hidden == null) continue; // Deleted since the last update.
            Undo.RecordObject(hidden, undoLabel);
            switch (hidden)
            {
                case GameObject gameObject: gameObject.SetActive(true); break;
                case Renderer renderer: renderer.enabled = true; break;
                case Collider collider: collider.enabled = true; break;
            }
            PrefabUtility.RecordPrefabInstancePropertyModifications(hidden);
        }
        plane.Hidden.Clear();
    }

    static void DestroyOutput(GreySymmetryPlane plane)
    {
        if (plane.Output == null) return; // Never updated, or the generated objects were deleted.
        Undo.DestroyObjectImmediate(plane.Output.gameObject);
        plane.Output = null;
    }

    static void CollectSources(GreySymmetryPlane plane, List<Source> sources)
    {
        var rootTransform = plane.transform;
        var handleTransform = plane.Handle.transform;
        Vector3 normal = handleTransform.forward * plane.KeptSideSign;
        Vector3 origin = handleTransform.position;
        float tolerance = plane.PlaneTolerance;

        using var primitivesScope = ListPool<GreyPrimitive>.Get(out var primitives);
        using var positionsScope = ListPool<Vector3>.Get(out var positions);
        plane.GetComponentsInChildren(true, primitives);
        foreach (var primitive in primitives)
        {
            // The symmetry mirrors what is under it, not a primitive on its own object.
            if (primitive.transform == rootTransform) continue;
            // An object the user hid, and an input shown through another primitive (a Boolean
            // Operator, a compound part), is not visible geometry.
            if (!primitive.gameObject.activeInHierarchy || !primitive.GetComponent<MeshRenderer>().enabled) continue;
            var mesh = primitive.GetComponent<MeshFilter>().sharedMesh;
            if (mesh == null || mesh.vertexCount == 0) continue; // Nothing is baked on this primitive.

            Matrix4x4 toWorld = primitive.transform.localToWorldMatrix;
            var source = new Source
            {
                primitive = primitive,
                mesh = mesh,
                planeCoefficients = new Vector3(
                    Vector3.Dot(normal, toWorld.GetColumn(0)),
                    Vector3.Dot(normal, toWorld.GetColumn(1)),
                    Vector3.Dot(normal, toWorld.GetColumn(2))),
                planeOffset = Vector3.Dot(normal, (Vector3)toWorld.GetColumn(3) - origin),
            };
            source.side = Classify(mesh, source.planeCoefficients, source.planeOffset, tolerance, positions);
            sources.Add(source);
        }
    }

    static Side Classify(Mesh mesh, Vector3 coefficients, float offset, float tolerance, List<Vector3> positions)
    {
        // The mesh bounds settle every object clear of the plane without a read of its vertices.
        var bounds = mesh.bounds;
        var extents = bounds.extents;
        float center = Vector3.Dot(coefficients, bounds.center) + offset;
        float radius = Mathf.Abs(coefficients.x) * extents.x + Mathf.Abs(coefficients.y) * extents.y
                       + Mathf.Abs(coefficients.z) * extents.z;
        if (center - radius >= -tolerance) return Side.Kept;
        if (center + radius <= tolerance) return Side.Removed;

        mesh.GetVertices(positions);
        float min = float.MaxValue, max = float.MinValue;
        foreach (var position in positions)
        {
            float distance = Vector3.Dot(coefficients, position) + offset;
            if (distance < min) min = distance;
            if (distance > max) max = distance;
        }
        if (min >= -tolerance) return Side.Kept;
        if (max <= tolerance) return Side.Removed;
        return Side.Crossing;
    }

    static void Build(GreySymmetryPlane plane, List<Source> sources)
    {
        var rootTransform = plane.transform;
        var handleTransform = plane.Handle.transform;
        // The output takes the pose the handle has now, so a later move of the handle leaves it in place.
        var output = NewChild("Symmetry Output", rootTransform);
        output.SetPositionAndRotation(handleTransform.position, handleTransform.rotation);
        var cutRoot = NewChild("Cut", output);
        var mirroredRoot = NewChild("Mirrored", output);
        // The plane is the local XY plane of the output, so a negative Z scale is the reflection.
        mirroredRoot.localScale = new Vector3(1f, 1f, -1f);

        // An ancestor of a kept primitive, and of the handle, must stay active. A hidden primitive
        // among them loses its renderer and collider instead of its active state.
        using var ancestorsScope = HashSetPool<EntityId>.Get(out var keptAncestors);
        foreach (var source in sources)
            if (source.side == Side.Kept) AddAncestors(source.primitive.transform, rootTransform, keptAncestors);
        AddAncestors(handleTransform, rootTransform, keptAncestors);

        Matrix4x4 toPlane = output.worldToLocalMatrix;
        float tolerance = plane.PlaneTolerance;
        int mirroredCount = 0, cutCount = 0, hiddenCount = 0;
        for (int i = 0; i < sources.Count; i++)
        {
            if (i % k_ProgressInterval == 0)
                EditorUtility.DisplayProgressBar(k_UpdateLabel, plane.name, (float)i / sources.Count);

            var source = sources[i];
            var primitive = source.primitive;
            Matrix4x4 local = toPlane * primitive.transform.localToWorldMatrix;
            bool keepActive = keptAncestors.Contains(primitive.transform.GetEntityId());
            switch (source.side)
            {
                case Side.Kept:
                    var collider = EnabledCollider(primitive);
                    CreateCopy(primitive, mirroredRoot, local, source.mesh, collider,
                        collider != null ? collider.sharedMesh : null);
                    mirroredCount++;
                    break;
                case Side.Removed:
                    Hide(plane, primitive, keepActive);
                    hiddenCount++;
                    break;
                case Side.Crossing:
                    CreateCutHalves(source, cutRoot, mirroredRoot, local, tolerance);
                    Hide(plane, primitive, keepActive);
                    cutCount++;
                    break;
            }
        }

        Undo.RegisterCreatedObjectUndo(output.gameObject, k_UpdateLabel);
        plane.Output = output;
        // A click on generated geometry must not select an object that the next update replaces.
        SceneVisibilityManager.instance.DisablePicking(output.gameObject, true);
        Debug.Log($"[GreySymmetry] '{plane.name}': mirrored {mirroredCount}, cut {cutCount}, hid {hiddenCount}.", plane);
    }

    // Adds the ancestors of a transform below the root. The walk also ends at the top of the
    // hierarchy, for a handle that was moved out of the symmetry object.
    static void AddAncestors(Transform transform, Transform root, HashSet<EntityId> ancestors)
    {
        for (var ancestor = transform.parent;
             ancestor != null && ancestor != root && ancestors.Add(ancestor.GetEntityId());
             ancestor = ancestor.parent) { }
    }

    static Transform NewChild(string name, Transform parent)
    {
        var child = new GameObject(name).transform;
        child.SetParent(parent, false);
        return child;
    }

    static void CreateCutHalves(Source source, Transform cutRoot, Transform mirroredRoot, Matrix4x4 local, float tolerance)
    {
        Mesh half = ClipMesh(source.mesh, source.planeCoefficients, source.planeOffset, tolerance, k_CutMeshName);
        if (half == null) return; // No triangle of the mesh reaches the kept side.

        // A primitive's MeshCollider reads either the render mesh or a separate low-poly twin.
        Mesh colliderHalf = null;
        var sourceCollider = EnabledCollider(source.primitive);
        if (sourceCollider != null && sourceCollider.sharedMesh != null)
            colliderHalf = sourceCollider.sharedMesh == source.mesh
                ? half
                : ClipMesh(sourceCollider.sharedMesh, source.planeCoefficients, source.planeOffset, tolerance, k_CutColliderName);

        CreateCopy(source.primitive, cutRoot, local, half, sourceCollider, colliderHalf);
        CreateCopy(source.primitive, mirroredRoot, local, half, sourceCollider, colliderHalf);
    }

    // The collider is optional on a grey primitive, and a disabled one blocks nothing: null for both.
    static MeshCollider EnabledCollider(GreyPrimitive primitive)
    {
        var collider = primitive.GetComponent<MeshCollider>();
        return collider != null && collider.enabled ? collider : null;
    }

    /// <summary>
    /// Creates a plain object under <paramref name="parent"/> that shows <paramref name="mesh"/> with
    /// the source's materials, renderer settings and collider settings. It is not a grey primitive.
    /// A copy given the source's own Mesh objects changes with every rebuild of the source.
    /// </summary>
    static void CreateCopy(GreyPrimitive source, Transform parent, Matrix4x4 local, Mesh mesh,
        MeshCollider sourceCollider, Mesh colliderMesh)
    {
        var sourceObject = source.gameObject;
        var copy = new GameObject(sourceObject.name, typeof(MeshFilter), typeof(MeshRenderer));
        copy.layer = sourceObject.layer;
        copy.tag = sourceObject.tag;
        GameObjectUtility.SetStaticEditorFlags(copy, GameObjectUtility.GetStaticEditorFlags(sourceObject));
        copy.transform.SetParent(parent, false);
        SetLocalTransform(copy.transform, local);

        copy.GetComponent<MeshFilter>().sharedMesh = mesh;
        CopyRendererSettings(source.GetComponent<MeshRenderer>(), copy.GetComponent<MeshRenderer>());
        if (sourceCollider != null) CopyCollider(sourceCollider, copy.AddComponent<MeshCollider>(), colliderMesh);
    }

    static void CopyRendererSettings(MeshRenderer source, MeshRenderer copy)
    {
        using var materialsScope = ListPool<Material>.Get(out var materials);
        source.GetSharedMaterials(materials);
        copy.SetSharedMaterials(materials);

        copy.shadowCastingMode = source.shadowCastingMode;
        copy.receiveShadows = source.receiveShadows;
        copy.staticShadowCaster = source.staticShadowCaster;
        copy.lightProbeUsage = source.lightProbeUsage;
        copy.reflectionProbeUsage = source.reflectionProbeUsage;
        copy.probeAnchor = source.probeAnchor;
        copy.lightProbeProxyVolumeOverride = source.lightProbeProxyVolumeOverride;
        copy.renderingLayerMask = source.renderingLayerMask;
        copy.rendererPriority = source.rendererPriority;
        copy.motionVectorGenerationMode = source.motionVectorGenerationMode;
        copy.allowOcclusionWhenDynamic = source.allowOcclusionWhenDynamic;
        copy.sortingLayerID = source.sortingLayerID;
        copy.sortingOrder = source.sortingOrder;
        copy.receiveGI = source.receiveGI;
        copy.scaleInLightmap = source.scaleInLightmap;
        copy.stitchLightmapSeams = source.stitchLightmapSeams;
    }

    static void CopyCollider(MeshCollider source, MeshCollider copy, Mesh mesh)
    {
        // Convex goes first: a trigger must be convex, and the mesh is then cooked once, in its final form.
        copy.cookingOptions = source.cookingOptions;
        copy.convex = source.convex;
        copy.isTrigger = source.isTrigger;
        copy.sharedMaterial = source.sharedMaterial;
        copy.includeLayers = source.includeLayers;
        copy.excludeLayers = source.excludeLayers;
        copy.layerOverridePriority = source.layerOverridePriority;
        copy.providesContacts = source.providesContacts;
        copy.sharedMesh = mesh;
    }

    // Splits a matrix into position, rotation and scale. A matrix that reverses handedness gets a
    // negative X scale. Shear, which a Transform cannot hold, is dropped.
    static void SetLocalTransform(Transform transform, Matrix4x4 matrix)
    {
        Vector3 x = matrix.GetColumn(0), y = matrix.GetColumn(1), z = matrix.GetColumn(2);
        var scale = new Vector3(x.magnitude, y.magnitude, z.magnitude);
        if (Vector3.Dot(Vector3.Cross(x, y), z) < 0f) scale.x = -scale.x;

        transform.localPosition = matrix.GetColumn(3);
        // A zero-length axis gives no direction to build the rotation from.
        if (scale.y > 0f && scale.z > 0f) transform.localRotation = Quaternion.LookRotation(z, y);
        transform.localScale = scale;
    }

    static void Hide(GreySymmetryPlane plane, GreyPrimitive primitive, bool keepActive)
    {
        if (!keepActive)
        {
            var gameObject = primitive.gameObject;
            Undo.RecordObject(gameObject, k_UpdateLabel);
            gameObject.SetActive(false);
            MarkHidden(plane, gameObject);
            return;
        }

        var renderer = primitive.GetComponent<MeshRenderer>();
        Undo.RecordObject(renderer, k_UpdateLabel);
        renderer.enabled = false;
        MarkHidden(plane, renderer);

        // A collider that is already disabled is not listed, so Clear leaves it disabled.
        var collider = EnabledCollider(primitive);
        if (collider == null) return;
        Undo.RecordObject(collider, k_UpdateLabel);
        collider.enabled = false;
        MarkHidden(plane, collider);
    }

    static void MarkHidden(GreySymmetryPlane plane, Object target)
    {
        PrefabUtility.RecordPrefabInstancePropertyModifications(target);
        plane.Hidden.Add(target);
    }

    /// <summary>
    /// Returns the part of <paramref name="source"/> where dot(coefficients, position) + offset is
    /// at least -tolerance, or null when no triangle reaches it. A triangle fully inside keeps its
    /// vertices, their order and its submesh. A triangle that crosses the boundary is cut along it:
    /// the new vertices take interpolated normals and UVs, and two triangles that share the cut
    /// edge share the new vertex. The cut stays open (no cap).
    /// </summary>
    static Mesh ClipMesh(Mesh source, Vector3 coefficients, float offset, float tolerance, string name)
    {
        using var positionsScope = ListPool<Vector3>.Get(out var positions);
        using var normalsScope = ListPool<Vector3>.Get(out var normals);
        using var uvsScope = ListPool<Vector2>.Get(out var uvs);
        using var keptPositionsScope = ListPool<Vector3>.Get(out var keptPositions);
        using var keptNormalsScope = ListPool<Vector3>.Get(out var keptNormals);
        using var keptUvsScope = ListPool<Vector2>.Get(out var keptUvs);
        using var trianglesScope = ListPool<int>.Get(out var triangles);
        using var keptTrianglesScope = ListPool<int>.Get(out var keptTriangles);
        using var cutVerticesScope = DictionaryPool<long, int>.Get(out var cutVertices);

        source.GetVertices(positions);
        source.GetNormals(normals);
        source.GetUVs(0, uvs);
        int vertexCount = positions.Count;
        // A collider mesh carries positions only.
        bool hasNormals = normals.Count == vertexCount;
        bool hasUvs = uvs.Count == vertexCount;

        var distances = new float[vertexCount];
        var keptIndex = new int[vertexCount];
        for (int i = 0; i < vertexCount; i++)
        {
            distances[i] = Vector3.Dot(coefficients, positions[i]) + offset;
            if (distances[i] < -tolerance) { keptIndex[i] = -1; continue; }
            keptIndex[i] = keptPositions.Count;
            keptPositions.Add(positions[i]);
            if (hasNormals) keptNormals.Add(normals[i]);
            if (hasUvs) keptUvs.Add(uvs[i]);
        }

        // The vertex where the edge from a kept vertex to a removed one meets the boundary.
        int CutVertex(int kept, int removed)
        {
            long edge = ((long)kept << 32) | (uint)removed;
            if (cutVertices.TryGetValue(edge, out int index)) return index;
            float t = Mathf.Clamp01(distances[kept] / (distances[kept] - distances[removed]));
            index = keptPositions.Count;
            keptPositions.Add(Vector3.LerpUnclamped(positions[kept], positions[removed], t));
            if (hasNormals) keptNormals.Add(Vector3.LerpUnclamped(normals[kept], normals[removed], t).normalized);
            if (hasUvs) keptUvs.Add(Vector2.LerpUnclamped(uvs[kept], uvs[removed], t));
            cutVertices.Add(edge, index);
            return index;
        }

        int subMeshCount = source.subMeshCount;
        var subMeshStart = new int[subMeshCount + 1];
        for (int subMesh = 0; subMesh < subMeshCount; subMesh++)
        {
            subMeshStart[subMesh] = keptTriangles.Count;
            source.GetTriangles(triangles, subMesh);
            for (int i = 0; i < triangles.Count; i += 3)
            {
                int a = triangles[i], b = triangles[i + 1], c = triangles[i + 2];
                bool keepA = keptIndex[a] >= 0, keepB = keptIndex[b] >= 0, keepC = keptIndex[c] >= 0;
                int keptCount = (keepA ? 1 : 0) + (keepB ? 1 : 0) + (keepC ? 1 : 0);
                if (keptCount == 0) continue;
                if (keptCount == 3)
                {
                    keptTriangles.Add(keptIndex[a]);
                    keptTriangles.Add(keptIndex[b]);
                    keptTriangles.Add(keptIndex[c]);
                }
                else if (keptCount == 1)
                {
                    // Rotated so that a is the kept vertex; the winding is the same.
                    if (keepB) (a, b, c) = (b, c, a);
                    else if (keepC) (a, b, c) = (c, a, b);
                    keptTriangles.Add(keptIndex[a]);
                    keptTriangles.Add(CutVertex(a, b));
                    keptTriangles.Add(CutVertex(a, c));
                }
                else
                {
                    // Rotated so that a is the removed vertex; the winding is the same.
                    if (!keepB) (a, b, c) = (b, c, a);
                    else if (!keepC) (a, b, c) = (c, a, b);
                    int onAB = CutVertex(b, a), onCA = CutVertex(c, a);
                    keptTriangles.Add(onAB);
                    keptTriangles.Add(keptIndex[b]);
                    keptTriangles.Add(keptIndex[c]);
                    keptTriangles.Add(onAB);
                    keptTriangles.Add(keptIndex[c]);
                    keptTriangles.Add(onCA);
                }
            }
        }
        subMeshStart[subMeshCount] = keptTriangles.Count;
        if (keptTriangles.Count == 0) return null;

        var result = new Mesh { name = name };
        result.indexFormat = keptPositions.Count > 65535 ? IndexFormat.UInt32 : IndexFormat.UInt16;
        result.SetVertices(keptPositions);
        if (hasNormals) result.SetNormals(keptNormals);
        if (hasUvs) result.SetUVs(0, keptUvs);
        result.subMeshCount = subMeshCount;
        for (int subMesh = 0; subMesh < subMeshCount; subMesh++)
            result.SetTriangles(keptTriangles, subMeshStart[subMesh],
                subMeshStart[subMesh + 1] - subMeshStart[subMesh], subMesh, false);
        result.RecalculateBounds();
        return result;
    }
}

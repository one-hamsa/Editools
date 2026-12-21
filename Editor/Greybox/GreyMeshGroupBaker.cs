using System.Collections.Generic;
using Unity.Collections;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Pool;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

/// <summary>Combines current MeshFilter output, including cuts, seams and per-face density.</summary>
public static class GreyMeshGroupBaker
{
    public static void Rebuild(GreyMeshGroup group)
    {
        if (EditorApplication.isPlaying || EditorUtility.IsPersistent(group)) return;

        var filter = group.GetComponent<MeshFilter>();
        var output = group.GetComponent<MeshRenderer>();
        using var scope = GenericPool<Buffer>.Get(out var buffer);
        try
        {
            buffer.Collect(group, output);
            Mesh mesh = GetOutputMesh(group, filter);
            buffer.Write(mesh, output);
            EditorUtility.SetDirty(mesh);
            output.ResetLocalBounds();
        }
        finally
        {
            buffer.Clear();
        }
    }

    internal static void Record(Object obj)
    {
        EditorUtility.SetDirty(obj);
        if (PrefabUtility.IsPartOfPrefabInstance(obj))
            PrefabUtility.RecordPrefabInstancePropertyModifications(obj);
    }

    // A duplicated filter can still point at another group's mesh. Detach on the first write.
    static Mesh GetOutputMesh(GreyMeshGroup group, MeshFilter filter)
    {
        var old = filter.sharedMesh;
        var stage = PrefabStageUtility.GetPrefabStage(filter.gameObject);
        if (old != null && group.OwnedMesh == old &&
            (stage == null ? !EditorUtility.IsPersistent(old) : AssetDatabase.GetAssetPath(old) == stage.assetPath))
            return old;

        if (stage != null && old != null && AssetDatabase.GetAssetPath(old) == stage.assetPath &&
            HasSingleOwner(stage.prefabContentsRoot, old))
            return group.OwnedMesh = old;

        var mesh = new Mesh { name = old != null ? old.name : "Grey Mesh Group Mesh" };
        if (stage != null) AssetDatabase.AddObjectToAsset(mesh, stage.assetPath);
        filter.sharedMesh = mesh;
        Record(filter);
        return group.OwnedMesh = mesh;
    }

    static bool HasSingleOwner(GameObject root, Mesh mesh)
    {
        using var scope = ListPool<MeshFilter>.Get(out var filters);
        root.GetComponentsInChildren(true, filters);
        int count = 0;
        foreach (var filter in filters)
            if (filter.sharedMesh == mesh && ++count > 1) return false;
        return count == 1;
    }

    // Compose local transforms to keep distant geometry stable and ignore moves of the whole group.
    internal static Matrix4x4 RelativeTo(Transform parent, Transform child)
    {
        var result = Matrix4x4.identity;
        for (var t = child; t != parent; t = t.parent)
        {
            if (t == null) return parent.worldToLocalMatrix * child.localToWorldMatrix;
            result = Matrix4x4.TRS(t.localPosition, t.localRotation, t.localScale) * result;
        }
        return result;
    }

    sealed class Buffer
    {
        readonly List<Vector3> _vertices = new();
        readonly List<Vector3> _normals = new();
        readonly List<Vector4> _tangents = new();
        readonly List<Color> _colors = new();
        readonly List<Vector2> _uv = new();
        readonly List<Vector2> _uv2 = new();
        readonly List<List<int>> _indices = new();
        readonly List<Material> _materials = new();
        readonly List<Material> _slots = new();
        readonly HashSet<MeshRenderer> _seen = new();
        bool _hasColors, _hasTangents, _hasUv, _hasUv2;

        internal void Clear()
        {
            _vertices.Clear();
            _normals.Clear();
            _tangents.Clear();
            _colors.Clear();
            _uv.Clear();
            _uv2.Clear();
            _materials.Clear();
            _slots.Clear();
            _seen.Clear();
            foreach (var indices in _indices) indices.Clear();
            _hasColors = _hasTangents = _hasUv = _hasUv2 = false;
        }

        int Slot(Material material, int requested)
        {
            if (requested < 0)
            {
                int found = _materials.IndexOf(material);
                if (found >= 0) return found;
                requested = _materials.Count;
            }
            while (_materials.Count <= requested)
            {
                if (_indices.Count == _materials.Count) _indices.Add(new List<int>());
                _materials.Add(null);
            }
            if (_materials[requested] != null && _materials[requested] != material)
                return Slot(material, -1);
            _materials[requested] = material;
            return requested;
        }

        public void Collect(GreyMeshGroup group, MeshRenderer output)
        {
            foreach (var part in group.Sources)
            {
                var source = part.renderer;
                // Deleted members no longer contribute geometry. Undo can restore the reference.
                if (source == null || source == output || !_seen.Add(source)) continue;
                if (!source.TryGetComponent<MeshFilter>(out var filter) || filter.sharedMesh == null) continue;
                var mesh = filter.sharedMesh;
                if (mesh.subMeshCount == 0 || mesh.vertexCount == 0) continue;
                source.GetSharedMaterials(_slots);
                if (SceneMaterialOverride.TryGetOriginalMaterials(source, out var original))
                {
                    _slots.Clear();
                    _slots.AddRange(original);
                }
                if (_slots.Count == 0) continue;
                int offset = _vertices.Count;
                var matrix = RelativeTo(group.transform, source.transform);
                bool visible = source.gameObject.activeInHierarchy;
                using var read = MeshUtility.AcquireReadOnlyMeshData(mesh);
                var data = read[0];
                if (visible) AppendVertices(data, matrix);
                for (int i = 0; i < _slots.Count; i++)
                {
                    int slot = Slot(_slots[i], i == 0 ? part.slot : -1);
                    if (!visible) continue;
                    int sub = Mathf.Min(i, data.subMeshCount - 1);
                    var desc = data.GetSubMesh(sub);
                    if (desc.topology != MeshTopology.Triangles)
                    {
                        Debug.LogError($"Grey Mesh Group requires triangles on '{source.name}'.", source);
                        continue;
                    }
                    using var triangles = new NativeArray<int>(desc.indexCount, Allocator.Temp);
                    data.GetIndices(triangles, sub);
                    var dest = _indices[slot];
                    bool flip = matrix.determinant < 0;
                    for (int t = 0; t < triangles.Length; t += 3)
                    {
                        dest.Add(offset + triangles[t]);
                        dest.Add(offset + triangles[t + (flip ? 2 : 1)]);
                        dest.Add(offset + triangles[t + (flip ? 1 : 2)]);
                    }
                }
            }
        }

        void AppendVertices(Mesh.MeshData data, Matrix4x4 matrix)
        {
            int count = data.vertexCount;
            using var vectors = new NativeArray<Vector3>(count, Allocator.Temp);
            data.GetVertices(vectors);
            for (int i = 0; i < count; i++) _vertices.Add(matrix.MultiplyPoint3x4(vectors[i]));
            bool normals = data.HasVertexAttribute(VertexAttribute.Normal);
            if (normals) data.GetNormals(vectors);
            var normalMatrix = matrix.inverse.transpose;
            for (int i = 0; i < count; i++)
                _normals.Add(normals ? normalMatrix.MultiplyVector(vectors[i]).normalized : Vector3.up);
            _hasUv |= AppendUv(data, 0, _uv);
            _hasUv2 |= AppendUv(data, 1, _uv2);

            bool hasColor = data.HasVertexAttribute(VertexAttribute.Color);
            if (hasColor)
            {
                _hasColors = true;
                using var colors = new NativeArray<Color>(count, Allocator.Temp);
                data.GetColors(colors);
                _colors.AddRange(colors);
            }
            else for (int i = 0; i < count; i++) _colors.Add(Color.white);

            if (data.HasVertexAttribute(VertexAttribute.Tangent))
            {
                _hasTangents = true;
                using var tangents = new NativeArray<Vector4>(count, Allocator.Temp);
                data.GetTangents(tangents);
                float sign = matrix.determinant < 0 ? -1 : 1;
                foreach (var tangent in tangents)
                {
                    var t = matrix.MultiplyVector(tangent).normalized;
                    _tangents.Add(new Vector4(t.x, t.y, t.z, tangent.w * sign));
                }
            }
            else for (int i = 0; i < count; i++) _tangents.Add(new Vector4(1, 0, 0, 1));
        }

        static bool AppendUv(Mesh.MeshData data, int channel, List<Vector2> target)
        {
            if (data.HasVertexAttribute(VertexAttribute.TexCoord0 + channel))
            {
                using var values = new NativeArray<Vector2>(data.vertexCount, Allocator.Temp);
                data.GetUVs(channel, values);
                target.AddRange(values);
                return true;
            }
            for (int i = 0; i < data.vertexCount; i++) target.Add(Vector2.zero);
            return false;
        }

        public void Write(Mesh mesh, MeshRenderer output)
        {
            mesh.Clear(false);
            mesh.indexFormat = _vertices.Count > 65535 ? IndexFormat.UInt32 : IndexFormat.UInt16;
            mesh.SetVertices(_vertices);
            mesh.SetNormals(_normals);
            if (_hasUv) mesh.SetUVs(0, _uv);
            if (_hasUv2) mesh.SetUVs(1, _uv2);
            if (_hasColors) mesh.SetColors(_colors);
            if (_hasTangents) mesh.SetTangents(_tangents);
            mesh.subMeshCount = _materials.Count;
            for (int i = 0; i < _materials.Count; i++) mesh.SetTriangles(_indices[i], i, false);
            mesh.RecalculateBounds();

            if (SceneMaterialOverride.IsActive) return;
            output.GetSharedMaterials(_slots);
            for (int i = 0; i < _materials.Count && i < _slots.Count; i++)
                if (_materials[i] == null) _materials[i] = _slots[i];
            if (_materials.Count == _slots.Count)
            {
                int i = 0;
                while (i < _slots.Count && _slots[i] == _materials[i]) i++;
                if (i == _slots.Count) return;
            }
            output.SetSharedMaterials(_materials);
            Record(output);
        }
    }
}

using System.Collections.Generic;
using Unity.Collections;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Pool;
using UnityEngine.Rendering;
using GroupSlot = IGreyMeshMaterialOverrides.ISlot;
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
            buffer.Write(group, mesh, output);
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

    internal static Component RemoveOverrides(GreyMeshGroup group)
    {
        if (!group.TryGetComponent<IGreyMeshMaterialOverrides>(out var parent)) return null;
        bool generated = group.GeneratedOverrides == (Object)parent;
        for (int i = 0; generated && i < parent.SlotCount; i++)
            if (!group.GeneratedSlots.Contains(i) && parent.GetActiveSlot(i) != null) generated = false;
        if (generated)
        {
            var helper = parent.TransientHelper;
            Undo.DestroyObjectImmediate(group.GeneratedOverrides);
            return helper;
        }
        if (group.GeneratedSlots.Count > 0)
        {
            Undo.RecordObject((Object)parent, "Ungroup Grey Mesh Group");
            parent.ClearAppliedOverrides();
            foreach (int index in group.GeneratedSlots) parent.SetSlot(index, null);
            parent.ApplyGroupOverrides();
            Record((Object)parent);
        }
        return null;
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
        readonly List<GroupSlot> _overrides = new();
        readonly HashSet<int> _pinned = new();
        readonly HashSet<int> _assigned = new();
        readonly HashSet<MeshRenderer> _seen = new();
        IGreyMeshMaterialOverrides _parent;
        System.Type _overrideType;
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
            _overrides.Clear();
            _pinned.Clear();
            _assigned.Clear();
            _parent = null;
            _overrideType = null;
            _seen.Clear();
            foreach (var indices in _indices) indices.Clear();
            _hasColors = _hasTangents = _hasUv = _hasUv2 = false;
        }

        bool Authored(GreyMeshGroup group, int index) =>
            _parent?.GetActiveSlot(index) != null && !group.GeneratedSlots.Contains(index);

        static bool Same(GroupSlot a, GroupSlot b) => a == b || (a != null && a.Matches(b));

        int Slot(GreyMeshGroup group, Material material, int requested, GroupSlot overrides)
        {
            if (requested >= 0)
            {
                if (Authored(group, requested)) overrides = null;
                if (_assigned.Contains(requested) &&
                    (_materials[requested] != material || !Same(_overrides[requested], overrides)))
                    requested = -1;
            }
            if (requested < 0)
            {
                for (int i = 0; i < _materials.Count; i++)
                    if (!_pinned.Contains(i) && _assigned.Contains(i) && _materials[i] == material &&
                        Same(_overrides[i], overrides)) return i;
                requested = 0;
                while (_assigned.Contains(requested) || _pinned.Contains(requested) ||
                       (overrides != null && Authored(group, requested))) requested++;
            }
            while (_materials.Count <= requested)
            {
                if (_indices.Count == _materials.Count) _indices.Add(new List<int>());
                _materials.Add(null);
                _overrides.Add(null);
            }
            _assigned.Add(requested);
            _materials[requested] = material;
            _overrides[requested] = overrides;
            return requested;
        }

        public void Collect(GreyMeshGroup group, MeshRenderer output)
        {
            _parent = output.GetComponent<IGreyMeshMaterialOverrides>();
            foreach (var part in group.Sources)
                if (part.slot >= 0 && part.renderer != null) _pinned.Add(part.slot);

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
                var local = source.GetComponent<IGreyMeshMaterialOverrides>();
                if (local is Behaviour { enabled: false }) local = null;
                int offset = _vertices.Count;
                var matrix = RelativeTo(group.transform, source.transform);
                bool visible = source.gameObject.activeInHierarchy;
                using var read = MeshUtility.AcquireReadOnlyMeshData(mesh);
                var data = read[0];
                if (visible) AppendVertices(data, matrix);
                for (int i = 0; i < _slots.Count; i++)
                {
                    var overrides = local?.GetActiveSlot(i);
                    if (overrides != null) _overrideType = local.GetType();
                    int slot = Slot(group, _slots[i], i == 0 ? part.slot : -1, overrides);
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

        public void Write(GreyMeshGroup group, Mesh mesh, MeshRenderer output)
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
            bool materialsChanged = _materials.Count != _slots.Count;
            for (int i = 0; !materialsChanged && i < _slots.Count; i++)
                materialsChanged = _slots[i] != _materials[i];

            bool overridesChanged = OverridesChanged(group);
            if (!materialsChanged && !overridesChanged) return;
            _parent?.ClearAppliedOverrides();
            if (materialsChanged)
            {
                output.SetSharedMaterials(_materials);
                Record(output);
            }
            if (overridesChanged) WriteOverrides(group);
            _parent?.ApplyGroupOverrides();
        }

        bool OverridesChanged(GreyMeshGroup group)
        {
            int count = 0;
            for (int i = 0; i < _overrides.Count; i++)
            {
                if (_overrides[i] == null) continue;
                if (!group.GeneratedSlots.Contains(i) || !Same(_overrides[i], _parent?.GetActiveSlot(i)))
                    return true;
                count++;
            }
            return count != group.GeneratedSlots.Count;
        }

        void WriteOverrides(GreyMeshGroup group)
        {
            if (_parent == null && _overrideType != null)
            {
                group.GeneratedOverrides = (MonoBehaviour)Undo.AddComponent(group.gameObject, _overrideType);
                _parent = (IGreyMeshMaterialOverrides)group.GeneratedOverrides;
            }
            foreach (int index in group.GeneratedSlots)
                _parent?.SetSlot(index, null);
            group.GeneratedSlots.Clear();
            for (int i = 0; i < _overrides.Count; i++)
            {
                if (_overrides[i] == null) continue;
                _parent.SetSlot(i, _overrides[i]);
                group.GeneratedSlots.Add(i);
            }
            if (_parent != null) Record((Object)_parent);
            Record(group);
        }
    }
}

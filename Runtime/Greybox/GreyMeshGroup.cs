using System;
using System.Collections.Generic;
using UnityEngine;

#if UNITY_EDITOR
/// <summary>Per-slot renderer overrides that can be baked into a Grey Mesh Group.</summary>
public interface IGreyMeshMaterialOverrides
{
    public interface ISlot
    {
        bool Matches(ISlot other);
    }

    int SlotCount { get; }
    Component TransientHelper { get; }
    ISlot GetActiveSlot(int index);
    void ClearAppliedOverrides();
    void SetSlot(int index, ISlot source);
    void ApplyGroupOverrides();
}
#endif

/// <summary>Draws the computed meshes of editable sources together. The source colliders stay in place.</summary>
#if UNITY_EDITOR
[ExecuteAlways]
#endif
[DisallowMultipleComponent]
[RequireComponent(typeof(MeshFilter), typeof(MeshRenderer))]
[AddComponentMenu("")]
public sealed class GreyMeshGroup : MonoBehaviour
{
#if UNITY_EDITOR
    public static event Action ChildrenChanged;
    void OnTransformChildrenChanged() => ChildrenChanged?.Invoke();

    [Serializable]
    public struct Source
    {
        public MeshRenderer renderer;
        // Preserve distinct material override slots even when they share a material asset.
        public int slot;
        public bool restoreTag;

        public Source(MeshRenderer renderer, int slot = -1, bool restoreTag = false)
        {
            this.renderer = renderer;
            this.slot = slot;
            this.restoreTag = restoreTag;
        }
    }

    [SerializeField, HideInInspector] bool _useChildren;
    [SerializeField, HideInInspector] bool _drawSeparately;
    [SerializeField, HideInInspector] int _parentLayer, _parentFlags;
    public bool UsesChildren => _useChildren;
    public bool DrawSeparately { get => _drawSeparately; set => _drawSeparately = value; }
    public int ParentLayer => _parentLayer;
    public int ParentFlags => _parentFlags;

    public void UseChildren(int layer, int flags)
    {
        _useChildren = true;
        _parentLayer = layer;
        _parentFlags = flags;
    }

    [SerializeField, HideInInspector] List<Source> _sources = new();
    public List<Source> Sources => _sources;

    [SerializeField, HideInInspector, Tooltip("Material override component added by the group.")]
    MonoBehaviour _generatedOverrides;
    [SerializeField, HideInInspector, Tooltip("Output slots copied from source renderers.")]
    List<int> _generatedSlots = new();
    public MonoBehaviour GeneratedOverrides { get => _generatedOverrides; set => _generatedOverrides = value; }
    public List<int> GeneratedSlots => _generatedSlots;

    [field: NonSerialized] public Mesh OwnedMesh { get; set; }
#endif
}

using System.Collections.Generic;
using UnityEngine;

/// <summary>An explicit union of editable geometry inputs, independent of their welds.</summary>
public class GreyboxCompound : GreyPrimitive
{
    [SerializeField, HideInInspector]
    [Tooltip("The primitives, linked boxes, or Boolean results making up this geometry input.")]
    List<GreyPrimitive> _parts = new List<GreyPrimitive>();

    public List<GreyPrimitive> Parts => _parts;
    protected override bool AlwaysBakesColliderMesh => true;

    protected override void ResetToDefaults() => _parts.Clear();

#if UNITY_EDITOR
    protected override void CollectGeometryInputs(List<GreyPrimitive> inputs) => inputs.AddRange(_parts);

    internal override SolidForm OwnSolidForm => SolidForm.Parts;

    internal override List<GreyPrimitive> SolidParts => _parts;
#endif

    protected override void GenerateMesh(Mesh mesh)
    {
        var pieces = new List<CombineInstance>();
#if UNITY_EDITOR
        // Compound inputs can have disabled renderers and no LOD group of their own.
        if (BakingLod is { } level)
        {
            try
            {
                foreach (var part in _parts)
                {
                    if (part == null) continue;
                    if (GreyGeometry.Contains(part, this))
                    {
                        Debug.LogError($"[Greybox] Cannot bake Auto LOD on '{name}'. Its parts contain a cycle.", this);
                        mesh.Clear();
                        return;
                    }
                    var lower = new Mesh();
                    pieces.Add(new CombineInstance { mesh = lower,
                        transform = transform.worldToLocalMatrix * part.transform.localToWorldMatrix });
                    part.GenerateLodMesh(lower, level);
                }
                Combine(mesh, pieces);
            }
            finally
            {
                foreach (var piece in pieces) DestroyImmediate(piece.mesh);
            }
            return;
        }
#endif
        foreach (var part in _parts)
        {
            // Deleted pieces no longer contribute to the input.
            if (part == null) continue;
            var source = SubdivisionSuppressed && part.UsesColliderMesh
                ? part.ColliderMesh : part.GetComponent<MeshFilter>().sharedMesh;
            if (source == null) continue;
            pieces.Add(new CombineInstance { mesh = source,
                transform = transform.worldToLocalMatrix * part.transform.localToWorldMatrix });
        }
        Combine(mesh, pieces);
    }

    static void Combine(Mesh mesh, List<CombineInstance> pieces)
    {
        mesh.Clear();
        mesh.indexFormat = UnityEngine.Rendering.IndexFormat.UInt32;
        mesh.CombineMeshes(pieces.ToArray(), true, true);
    }
}

/// <summary>Geometry ownership follows explicit input references, never an arbitrary ancestor.</summary>
public static class GreyGeometry
{
    public static bool Owns(GreyPrimitive owner, GreyPrimitive input)
    {
        // Any primitive owns the Operators of its own cuts.
        if (owner.HasBooleanOperator(input)) return true;
        return owner is GreyBooleanResult result ? result.Subject == input || result.Operator == input
            : owner is GreyboxCompound compound && compound.Parts.Contains(input);
    }

    public static GreyPrimitive Owner(GreyPrimitive input)
    {
        if (input == null) return null; // Deleted inputs have no owner.
        if (input.GeometryOwner != null && Owns(input.GeometryOwner, input)) return input.GeometryOwner;
        // Existing scenes predate serialized ownership. Resolve only verified input relationships.
        for (var parent = input.transform.parent; parent != null; parent = parent.parent)
            if (parent.TryGetComponent<GreyPrimitive>(out var candidate) && Owns(candidate, input)) return candidate;
        return null;
    }

    public static GreyPrimitive Root(GreyPrimitive input)
    {
        using var scope = UnityEngine.Pool.HashSetPool<int>.Get(out var visited);
        while (input != null && visited.Add(input.GetInstanceID()))
        {
            var owner = Owner(input);
            if (owner == null) return input;
            input = owner;
        }
        Debug.LogError("[GreyBoolean] Geometry ownership contains a cycle.");
        return null;
    }

    public static bool Contains(GreyPrimitive root, GreyPrimitive input)
    {
        using var visitedScope = UnityEngine.Pool.HashSetPool<int>.Get(out var visited);
        using var scope = UnityEngine.Pool.ListPool<GreyPrimitive>.Get(out var pending);
        pending.Add(root);
        for (int i = 0; i < pending.Count; i++)
        {
            var node = pending[i];
            if (node == null || !visited.Add(node.GetInstanceID())) continue;
            if (node == input) return true;
            node.GetBooleanOperators(pending);
            if (node is GreyBooleanResult result) { pending.Add(result.Subject); pending.Add(result.Operator); }
            else if (node is GreyboxCompound compound) pending.AddRange(compound.Parts);
        }
        return false;
    }
}

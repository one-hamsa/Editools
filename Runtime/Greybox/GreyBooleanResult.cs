using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// Owns the baked mesh for a Boolean (Subject − Operator) and is the PARENT of both: the Subject and
/// Operator live under it as movable inputs, so the result has its own free transform (the "final
/// object") while editing/moving either input just re-bakes. The Subject may itself be a
/// <see cref="GreyBooleanResult"/>, so booleans can be chained.
///
/// Booleans made before primitives were cut in place (<see cref="GreyPrimitive.BooleanCuts"/>) are of
/// this type; new ones do not create it. The bake is the same for both: see <see cref="GreyBooleanBake"/>.
/// The boolean is computed only in the editor (the result is serialized), so no CSG runs in a player build.
/// </summary>
public class GreyBooleanResult : GreyPrimitive
{
    [SerializeField, HideInInspector]
    [Tooltip("The Subject this result is carved from. Set by the orchestrator; not user-edited.")]
    GreyPrimitive _subject;

    [SerializeField, HideInInspector]
    [Tooltip("The Operator subtracted from the Subject. Set by the orchestrator; not user-edited.")]
    GreyPrimitive _operator;

    public GreyPrimitive Subject  => _subject;
    public GreyPrimitive Operator => _operator;

    protected override bool AlwaysBakesColliderMesh => true; // bakes a low-poly collider twin
#if UNITY_EDITOR
    protected override bool UsesDraftDensity => true;

    protected override void CollectGeometryInputs(List<GreyPrimitive> inputs)
    {
        inputs.Add(_subject);
        inputs.Add(_operator);
    }

    // The cut of the Subject by the Operator is the first cut level; Operators added to the result
    // itself follow it.
    internal override GreyPrimitive BooleanBase => _subject;

    internal override int BooleanLevelCount => base.BooleanLevelCount + 1;

    internal override void CollectBooleanLevels(List<GreyBooleanBake.Level> levels)
    {
        levels.Add(new GreyBooleanBake.Level { op = _operator, cuts = _operator != null && _operator != _subject });
        base.CollectBooleanLevels(levels);
    }

    internal override void CollectOwnCutMaterials(List<Material> materials)
    {
        // Legitimate filter: a deleted Subject leaves its cut without a material.
        materials.Add(_subject != null ? _subject.BooleanCutMaterial : null);
        base.CollectOwnCutMaterials(materials);
    }
#endif

    public void Configure(GreyPrimitive subject, GreyPrimitive op)
    {
        _subject  = subject;
        _operator = op;
#if UNITY_EDITOR
        BooleanBake.Invalidate();
#endif
    }

    protected override void ResetToDefaults()
    {
        _subject  = null;
        _operator = null;
    }

    protected override void GenerateMesh(Mesh mesh)
    {
#if UNITY_EDITOR
        BooleanBake.GenerateMesh(mesh);
#endif
    }
}

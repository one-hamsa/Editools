#if UNITY_EDITOR
using System.Collections.Generic;
using UnityEngine;
using UnityEditor;
using UnityEditor.SceneManagement;

public abstract partial class GreyPrimitive
{
    // ─── Boolean bake (editor) ───────────────────────────────────

    [System.NonSerialized] GreyBooleanBake _booleanBake;

    /// <summary>Lower levels use separate cut solids so they preserve the primary bake for the collider and other cuts.</summary>
    internal GreyBooleanBake BooleanBake => BakingLod.HasValue
        ? new GreyBooleanBake(this)
        : (_booleanBake ??= new GreyBooleanBake(this));

    /// <summary>
    /// True when this primitive's solid is a baked cut (a primitive cut by Operators, a Boolean Result):
    /// another Boolean that takes it as an input reads the bake, not the primitive's uncut shape.
    /// </summary>
    internal bool IsBooleanSolid => BooleanLevelCount > 0;

    /// <summary>The primitive whose shape this one's cut levels are subtracted from: itself, or a Boolean Result's Subject.</summary>
    internal virtual GreyPrimitive BooleanBase => this;

    /// <summary>Number of cut levels <see cref="CollectBooleanLevels"/> adds.</summary>
    internal virtual int BooleanLevelCount => _booleanCuts.Count;

    /// <summary>Adds this primitive's own cut levels, in the order they are subtracted.</summary>
    internal virtual void CollectBooleanLevels(List<GreyBooleanBake.Level> levels)
    {
        foreach (var cut in _booleanCuts)
            levels.Add(new GreyBooleanBake.Level { op = cut.Operator, cuts = cut.Operator != null && cut.Operator != this });
    }

    /// <summary>Adds the cut material of each of this primitive's own cut levels, in the same order.</summary>
    internal virtual void CollectOwnCutMaterials(List<Material> materials)
    {
        foreach (var cut in _booleanCuts) materials.Add(cut.CutMaterial);
    }

    /// <summary>The cut material of every cut level in this primitive's solid, innermost first.</summary>
    public List<Material> CollectCutMaterials() => BooleanBake.CollectCutMaterials();

    /// <summary>Writes this primitive's own uncut shape, for a bake that cuts it in place.</summary>
    internal void GenerateOwnShape(Mesh mesh) => GenerateMesh(mesh);

    /// <summary>
    /// Decides whether the mesh of a primitive cut by Operators waits when it is rebuilt during an edit
    /// (persistence deferred). Returns true when it takes the request: the caller skips the mesh, and the
    /// scheduler rebuilds the primitive later. Set by the editor code that coalesces Boolean rebuilds.
    /// </summary>
    public static System.Func<GreyPrimitive, bool> CutBakeScheduler { get; set; }

    // ─── Boolean input (editor bake) ─────────────────────────────

    /// <summary>How a type gives its own uncut shape to a Boolean bake as a closed solid.</summary>
    internal enum SolidForm
    {
        /// <summary>The triangles of its render mesh.</summary>
        RenderMesh,
        /// <summary>Eight corners and six faces, each rebuilt in its own frame (<see cref="GetBoxSolid"/>).</summary>
        Box,
        /// <summary>The union of other primitives (<see cref="SolidParts"/>).</summary>
        Parts,
        /// <summary>
        /// Rings (<see cref="AddSolidPatches"/>, <see cref="TryGetSolidBounds"/>): a curved type, whose
        /// render mesh may be open.
        /// </summary>
        Patches,
    }

    /// <summary>The form a Boolean bake reads this type's uncut shape in.</summary>
    internal virtual SolidForm OwnSolidForm => SolidForm.RenderMesh;

    /// <summary>True for a type whose solid a Boolean builds from its rings (<see cref="SolidForm.Patches"/>).</summary>
    internal bool HasSolidPatches => OwnSolidForm == SolidForm.Patches;

    /// <summary>
    /// For <see cref="SolidForm.Box"/>: the corners in local space, in Greybox corner order, the faces that
    /// are rendered, their UV tile scale and the six face subdivision multipliers.
    /// </summary>
    internal virtual void GetBoxSolid(out Vector3[] corners, out bool[] visibleFaces, out float uvTileScale,
        out float[] faceSubdivisionMultipliers)
    {
        corners = null;
        visibleFaces = null;
        uvTileScale = 1f;
        faceSubdivisionMultipliers = null;
    }

    /// <summary>For <see cref="SolidForm.Parts"/>: the primitives whose union is the solid. A deleted part is null.</summary>
    internal virtual List<GreyPrimitive> SolidParts => null;

    /// <summary>
    /// False for a type without a volume (a quad): it cannot become the Subject or an Operator of a new Boolean.
    /// </summary>
    public virtual bool CanBeBooleanInput => true;

    /// <summary>The <see cref="CsgSourcePatch.surface"/> ids of one input are below this.</summary>
    internal const int MaxSolidSurfaces = 8;

    /// <summary>
    /// Adds the primitive's closed solid in local space, for a Boolean bake: every face, whether it is
    /// rendered or not (a hidden face is marked, not left out). The ring steps near one of the
    /// <paramref name="regions"/> (bounds in the space <paramref name="toRegion"/> maps local points into;
    /// null = the whole primitive) go to <paramref name="inside"/> as strips of quads, closed off by
    /// internal caps: the Boolean cuts those and rebuilds each strip's surface. The other steps go to
    /// <paramref name="outside"/> as the render mesh's own triangles when given, else are left out.
    /// A <paramref name="draft"/> keeps only the rings and sides the shape needs, for a bake repeated on
    /// every event of an edit drag. A <paramref name="ringSpacing"/> (world units; 0 = the primitive's own
    /// rings) asks for rings spaced evenly at about that distance, for a cutter whose own rings nobody sees.
    /// </summary>
    internal virtual void AddSolidPatches(Matrix4x4 toRegion, List<Bounds> regions, bool draft, float ringSpacing,
        List<CsgSourcePatch> inside, List<CsgSourcePatch> outside) { }

    /// <summary>
    /// Bounds of the primitive's solid in the space <paramref name="toSpace"/> maps local points into.
    /// False when it has no solid.
    /// </summary>
    internal virtual bool TryGetSolidBounds(Matrix4x4 toSpace, out Bounds bounds)
    {
        bounds = default;
        return false;
    }

    /// <summary>
    /// The ring steps whose bounds touch one of the regions, plus one step on each side so the internal
    /// caps stay clear of whatever fills the regions. <paramref name="ringBounds"/> holds the bounds of
    /// every ring, in the regions' space.
    /// </summary>
    protected static bool[] StepsNearRegions(Bounds[] ringBounds, List<Bounds> regions)
    {
        int steps = ringBounds.Length - 1;
        var touching = new bool[steps];
        foreach (Bounds given in regions)
        {
            Bounds region = given;
            region.Expand(region.size.magnitude * 0.002f + 0.0004f);
            for (int step = 0; step < steps; step++)
            {
                if (touching[step]) continue;
                Bounds bounds = ringBounds[step];
                bounds.Encapsulate(ringBounds[step + 1]);
                touching[step] = bounds.Intersects(region);
            }
        }
        var near = new bool[steps];
        for (int step = 0; step < steps; step++)
            near[step] = touching[step] || (step > 0 && touching[step - 1]) || (step < steps - 1 && touching[step + 1]);
        return near;
    }
}
#endif

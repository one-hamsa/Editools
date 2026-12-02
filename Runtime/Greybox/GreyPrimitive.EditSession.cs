#if UNITY_EDITOR
using System.Collections.Generic;
using UnityEngine;
using UnityEditor;
using UnityEditor.SceneManagement;

public abstract partial class GreyPrimitive
{
    // ─── Interactive-drag persistence deferral (editor) ──────────
    // While an editor tool is mid-drag, RebuildMesh regenerates the live mesh but skips every
    // AssetDatabase / prefab write — otherwise each tick of the drag fires a synchronous prefab
    // reimport ("Importing…" bar) that interrupts the drag. Touched primitives queue here and bake
    // + persist once when the tool ends the scope.
    static bool s_deferPersist;
    public static bool IsPersistenceDeferred => s_deferPersist;

    /// <summary>
    /// Raised at the end of every <see cref="RebuildMesh"/>, after <see cref="OnAfterRebuild"/>. Editor
    /// code subscribes to follow rebuilds it does not start itself (a ledge rebuilt by its source road).
    /// </summary>
    public static event System.Action<GreyPrimitive> Rebuilt;

    static bool s_flushingDeferredPersist;

    /// <summary>
    /// True while <see cref="EndDeferredPersist"/> rebuilds the primitives touched during the scope. It
    /// rebuilds each of them once, inputs first, so a <see cref="Rebuilt"/> handler must not start more rebuilds.
    /// </summary>
    public static bool IsFlushingDeferredPersist => s_flushingDeferredPersist;

    /// <summary>
    /// When set, types that opt in (<see cref="UsesDraftDensity"/>) are meshed without subdivision
    /// while persistence is deferred, i.e. during an edit drag. Set from Editools Settings.
    /// </summary>
    public static bool DraftWhileDeferred { get; set; } = true;

    /// <summary>True for types too heavy to mesh at full subdivision on every drag event (Boolean Results).</summary>
    protected virtual bool UsesDraftDensity => false;

    /// <summary>
    /// True while this primitive is meshed as a draft: a type that opts in (<see cref="UsesDraftDensity"/>)
    /// or a primitive cut by Operators, during an edit (persistence deferred), with
    /// <see cref="DraftWhileDeferred"/> on.
    /// </summary>
    protected internal bool IsDraftBake => s_deferPersist && (UsesDraftDensity || HasBooleanCuts) && DraftWhileDeferred;

    /// <summary>
    /// Adds the primitives this type is built from (a Boolean Result's inputs, a compound's parts). The
    /// Operators of the primitive's own cuts are not part of it; see <see cref="GetBooleanOperators"/>.
    /// </summary>
    protected virtual void CollectGeometryInputs(List<GreyPrimitive> inputs) { }

    static readonly System.Collections.Generic.HashSet<GreyPrimitive> s_deferredPersist =
        new System.Collections.Generic.HashSet<GreyPrimitive>();

    /// <summary>Opens a deferral scope: until <see cref="EndDeferredPersist"/>, RebuildMesh updates
    /// only the live mesh and skips persistence. Call from an editor tool when an interactive
    /// geometry drag begins.</summary>
    public static void BeginDeferredPersist()
    {
        if (s_deferPersist) return;
        s_deferPersist = true;
        s_updatesWithoutControl = 0;
        EditorApplication.update += CloseAbandonedDeferral;
    }

    static int s_updatesWithoutControl;

    // A scope that stays open past one call belongs to a drag, and a drag holds GUIUtility.hotControl.
    // A tool that drops its drag without closing the scope (its target was deleted mid-drag) would leave
    // every later rebuild live-only and unpersisted, so the scope closes once no control is held.
    static void CloseAbandonedDeferral()
    {
        if (GUIUtility.hotControl != 0)
        {
            s_updatesWithoutControl = 0;
            return;
        }
        // The tool that opened the scope closes it on the first update after the release.
        if (++s_updatesWithoutControl < 2) return;
        EndDeferredPersist();
    }

    /// <summary>
    /// Raised at the start of <see cref="EndDeferredPersist"/>, before it rebuilds anything. A handler
    /// can still add primitives to that pass with <see cref="QueueDeferredRebuild"/>.
    /// </summary>
    public static event System.Action DeferredPersistEnding;

    /// <summary>Adds a primitive to the ones the current deferral scope rebuilds when it closes.</summary>
    public static void QueueDeferredRebuild(GreyPrimitive primitive) => s_deferredPersist.Add(primitive);

    /// <summary>Closes the deferral scope and bakes + persists every primitive touched during it,
    /// once each. Call when the drag finishes.</summary>
    public static void EndDeferredPersist()
    {
        EditorApplication.update -= CloseAbandonedDeferral;
        DeferredPersistEnding?.Invoke();
        s_deferPersist = false;
        var done = new HashSet<GreyPrimitive>();
        s_flushingDeferredPersist = true;
        try
        {
            foreach (var gp in s_deferredPersist) RebuildDeferred(gp, done);
        }
        finally
        {
            s_flushingDeferredPersist = false;
            s_deferredPersist.Clear();
        }
    }

    // Inputs first: a compound combines its parts' finished meshes and a Boolean Result reads its
    // inputs' finished solids, so either one rebuilt before an input keeps that input's drag-time state.
    static void RebuildDeferred(GreyPrimitive gp, HashSet<GreyPrimitive> done)
    {
        // Deleted during the drag, or already rebuilt (which also ends a reference cycle).
        if (gp == null || !done.Add(gp)) return;
        var inputs = new List<GreyPrimitive>();
        gp.CollectGeometryInputs(inputs);
        gp.GetBooleanOperators(inputs);
        foreach (var input in inputs)
            if (input != null && s_deferredPersist.Contains(input)) RebuildDeferred(input, done);
        gp.RebuildMesh();
    }
}
#endif

#if UNITY_EDITOR
using System.Collections.Generic;
using UnityEditor;
using UnityEditor.Overlays;
using UnityEngine;
using UnityEngine.Pool;
using UnityEngine.UIElements;

/// <summary>
/// Floating, minimizable Scene View panel that appears only while every selected object is a Grey
/// Primitive of the same type (e.g. only Greyboxes). Hosts the Edit Mode toggle, the primitive's key properties, its functions, and the
/// Edit Mode settings — so the common edits don't need the Inspector. Content is drawn with IMGUI
/// (matching the rest of Editools) and adapts to the selected GP type. Property edits and Unlink buttons
/// apply to every selected primitive they fit; Link and the Operator pick act on the active one.
///
/// Each SceneView gets its own instance. The instances collectively own the Edit Mode scene hook
/// via <see cref="GPEdit.Subscribe"/> / <see cref="GPEdit.Unsubscribe"/> (ref-counted), held only while
/// Grey Primitives are enabled in Editools Settings, which is why GPEdit needs no InitializeOnLoad.
/// </summary>
[Overlay(typeof(SceneView), k_Id, "Grey Primitive")]
class GPWindowOverlay : Overlay
{
    public const string k_Id = "gp-window";

    static GUIStyle s_header;

    static readonly GUIContent k_Subdiv = new GUIContent("Subdiv Mult",
        "Per-primitive coefficient on the Grey Primitive Manager's vertex density. 1 = use as-is, 0 = no subdivision.");
    static readonly GUIContent k_Girth = new GUIContent("Base Girth",
        "Base radius of the pipe's circular cross-section, in local units.");
    static readonly GUIContent k_ShellWidth = new GUIContent("Shell Width",
        "Thickness of the pipe's wall, in local units. 0 = one surface with no thickness; above 0 the pipe gets an inner wall.");
    static readonly GUIContent k_Width = new GUIContent("Base Width",
        "Base width of the road's box cross-section, in local units.");
    static readonly GUIContent k_Height = new GUIContent("Base Height",
        "Base height (thickness) of the road's box cross-section, in local units.");
    static readonly GUIContent k_UnlinkLedge = new GUIContent("Unlink",
        "Turn the selected ledges into normal roads on their current paths. They stop following the source road.");
    static readonly GUIContent k_LinkEnd = new GUIContent("Link",
        "Link the selected first or last vertex (Edit Mode) to another road: click Link, then click that road. " +
        "The vertex moves to the nearest point on the road's top and follows it.");
    static readonly GUIContent k_CancelLink = new GUIContent("Cancel", "Stop picking a road to link to (Esc).");
    static readonly GUIContent k_UnlinkStart = new GUIContent("Unlink Start",
        "Free the first vertex from the road it is linked to. The road keeps its shape.");
    static readonly GUIContent k_UnlinkEnd = new GUIContent("Unlink End",
        "Free the last vertex from the road it is linked to. The road keeps its shape.");
    static readonly GUIContent k_LinkPipeEnd = new GUIContent("Link",
        "Link the selected first or last vertex (Edit Mode) to another pipe: click Link, then click that pipe. " +
        "The vertex moves to the nearest point on the pipe's spline and follows it.");
    static readonly GUIContent k_CancelPipeLink = new GUIContent("Cancel", "Stop picking a pipe to link to (Esc).");
    static readonly GUIContent k_UnlinkPipeStart = new GUIContent("Unlink Start",
        "Free the first vertex from the pipe it is linked to. The pipe keeps its shape.");
    static readonly GUIContent k_UnlinkPipeEnd = new GUIContent("Unlink End",
        "Free the last vertex from the pipe it is linked to. The pipe keeps its shape.");
    static readonly GUIContent k_Operator = new GUIContent("Operator",
        "Pick a Grey object to subtract from this one. The Operators it already has, their cut materials and " +
        "Explode are in the Inspector.");
    static readonly GUIContent k_Edit = new GUIContent("Edit",
        "Toggle Grey Primitive Edit Mode for all Grey Primitives this session (Alt+~).");

    static readonly GUIContent[] k_RoadFaces =
    {
        new GUIContent("Top",    "Include the road's top face."),
        new GUIContent("Bottom", "Include the road's bottom face."),
        new GUIContent("Left",   "Include the road's left side face."),
        new GUIContent("Right",  "Include the road's right side face."),
        new GUIContent("Cap A",  "Include the start cap face."),
        new GUIContent("Cap B",  "Include the end cap face."),
    };

    // ─── Lifecycle ──────────────────────────────────────────────

    public override VisualElement CreatePanelContent()
    {
        var root = new VisualElement { style = { minWidth = 174 } };
        root.Add(new IMGUIContainer(DrawGUI));
        return root;
    }

    bool _hooked;

    public override void OnCreated()
    {
        EditoolsSettings.Changed += SyncGate;
        floatingPositionChanged += SavePosition;
        displayedChanged += OnDisplayedChanged;
        SyncGate();
        OnDisplayedChanged(displayed);
    }

    public override void OnWillBeDestroyed()
    {
        EditoolsSettings.Changed -= SyncGate;
        floatingPositionChanged -= SavePosition;
        displayedChanged -= OnDisplayedChanged;
        EditorApplication.update -= RestorePosition;
        SetHooked(false);
    }

    // ─── Floating position ──────────────────────────────────────
    //
    // Unity shows the panel at its default top-left spot when it reappears, so the last position the
    // user dragged it to is saved and put back on the editor update after each show.

    const string k_PositionXPref = "Editools_GPWindow_FloatingX";
    const string k_PositionYPref = "Editools_GPWindow_FloatingY";

    // True from a show until the saved position is put back; position changes Unity makes in between are not saved.
    bool _restorePending;

    void OnDisplayedChanged(bool shown)
    {
        if (!shown || !floating || !EditorPrefs.HasKey(k_PositionXPref)) return;
        _restorePending = true;
        EditorApplication.update -= RestorePosition;
        EditorApplication.update += RestorePosition;
    }

    void RestorePosition()
    {
        EditorApplication.update -= RestorePosition;
        _restorePending = false;
        // Legitimate filter: the user docked or hid the panel before the update ran.
        if (!floating || !displayed) return;
        floatingPosition = new Vector2(EditorPrefs.GetFloat(k_PositionXPref), EditorPrefs.GetFloat(k_PositionYPref));
    }

    void SavePosition(Vector3 position)
    {
        if (_restorePending || !displayed || !floating) return;
        EditorPrefs.SetFloat(k_PositionXPref, position.x);
        EditorPrefs.SetFloat(k_PositionYPref, position.y);
    }

    // The Edit Mode scene hook and the selection watch are held only while Grey Primitives are enabled.
    void SyncGate()
    {
        SetHooked(GreyPrimitiveSettings.Enabled);
        UpdateVisibility();
    }

    void SetHooked(bool on)
    {
        if (on == _hooked) return;
        _hooked = on;
        if (on)
        {
            GPEdit.Subscribe();
            Selection.selectionChanged += UpdateVisibility;
        }
        else
        {
            Selection.selectionChanged -= UpdateVisibility;
            GPEdit.Unsubscribe();
        }
    }

    void UpdateVisibility() => displayed = _hooked && IsSingleTypeSelection();

    static bool IsSingleTypeSelection()
    {
        var selected = Selection.gameObjects;
        if (selected.Length == 0) return false;

        System.Type type = null;
        foreach (var go in selected)
        {
            if (!go.TryGetComponent<GreyPrimitive>(out var gp)) return false;
            if (type == null) type = gp.GetType();
            else if (gp.GetType() != type) return false;
        }
        return true;
    }

    // ─── GUI ────────────────────────────────────────────────────

    static void DrawGUI()
    {
        var gp = GPEdit.SelectedPrimitive;
        if (gp == null) return;

        if (s_header == null)
            s_header = new GUIStyle(EditorStyles.boldLabel) { margin = new RectOffset(0, 0, 6, 2) };

        using var selectedScope = ListPool<GreyPrimitive>.Get(out var selected);
        foreach (var go in Selection.gameObjects)
            if (go.TryGetComponent<GreyPrimitive>(out var p)) selected.Add(p);

        float previousLabelWidth = EditorGUIUtility.labelWidth;
        try
        {
            EditorGUIUtility.labelWidth = 72f;

            DrawEditToggle();

            EditorGUILayout.LabelField(selected.Count > 1 ? "Selection Properties" : "Object Properties", s_header);
            DrawProperties(gp, selected);

            if (gp is Greybox || gp is Greyroad || gp is Greypipe || gp is GreyBooleanResult || gp is GreyboxCompound)
            {
                EditorGUILayout.LabelField("Boolean", s_header);
                DrawBooleanFunctions(gp);
            }
        }
        finally
        {
            EditorGUIUtility.labelWidth = previousLabelWidth;
        }
    }

    static void DrawEditToggle()
    {
        bool on = GPEdit.Enabled;
        var bg = GUI.backgroundColor;
        if (on) GUI.backgroundColor = new Color(0.35f, 0.6f, 0.9f, 1f);
        bool next = GUILayout.Toggle(on, k_Edit, "Button", GUILayout.Height(24));
        GUI.backgroundColor = bg;
        if (next != on) GPEdit.Enabled = next;
        EditorGUILayout.Space(2);
    }

    static void DrawProperties(GreyPrimitive gp, List<GreyPrimitive> selected)
    {
        DrawFloatField(k_Subdiv, gp, selected, "Greybox Subdiv",
            p => p.SubdivisionMultiplier, (p, v) => p.SubdivisionMultiplier = Mathf.Max(0f, v));

        switch (gp)
        {
            case Greypipe pipe:
                DrawFloatField(k_Girth, pipe, selected, "Greypipe Girth", p => p.BaseGirth, (p, v) => p.BaseGirth = v);
                DrawFloatField(k_ShellWidth, pipe, selected, "Greypipe Shell Width", p => p.ShellWidth, (p, v) => p.ShellWidth = v);
                DrawPipeLinkFunctions(pipe, selected);
                break;

            case Greyroad road:
                DrawFloatField(k_Width, road, selected, "Greyroad Width", p => p.BaseWidth, (p, v) => p.BaseWidth = v);
                DrawFloatField(k_Height, road, selected, "Greyroad Height", p => p.BaseHeight, (p, v) => p.BaseHeight = v);

                // A ledge hides and shows faces with MMB on its face handles, and follows its source instead of linking.
                if (road.IsLedge) DrawLedgeFunctions(selected);
                else
                {
                    DrawRoadFaces(road, selected);
                    DrawRoadLinkFunctions(road, selected);
                }
                break;
        }
    }

    /// <summary>
    /// Float field showing the active primitive's value, or a dash when the selected <typeparamref name="T"/>s
    /// differ. An edit is set on every selected <typeparamref name="T"/>.
    /// </summary>
    static void DrawFloatField<T>(GUIContent label, T active, List<GreyPrimitive> selected, string undoName,
        System.Func<T, float> get, System.Action<T, float> set) where T : GreyPrimitive
    {
        float value = get(active);
        bool mixed = false;
        foreach (var p in selected)
            if (p is T t && get(t) != value) { mixed = true; break; }

        EditorGUI.BeginChangeCheck();
        EditorGUI.showMixedValue = mixed;
        float next = EditorGUILayout.FloatField(label, value);
        EditorGUI.showMixedValue = false;
        if (EditorGUI.EndChangeCheck())
            ApplyToSelection<T>(selected, undoName, null, p => set(p, next));
    }

    static bool HasRoadFaces(Greyroad road) => !road.IsLedge && road.ActiveFaces != null && road.ActiveFaces.Length == 6;

    static void DrawRoadFaces(Greyroad road, List<GreyPrimitive> selected)
    {
        EditorGUILayout.LabelField("Faces", EditorStyles.miniBoldLabel);
        var faces = road.ActiveFaces;
        if (faces == null || faces.Length != 6) return;

        for (int row = 0; row < 3; row++)
        {
            using (new EditorGUILayout.HorizontalScope())
            {
                for (int col = 0; col < 2; col++)
                {
                    int idx = row * 2 + col;
                    bool mixed = false;
                    foreach (var p in selected)
                        if (p is Greyroad r && HasRoadFaces(r) && r.ActiveFaces[idx] != faces[idx]) { mixed = true; break; }

                    EditorGUI.BeginChangeCheck();
                    EditorGUI.showMixedValue = mixed;
                    bool v;
                    // A closed road has no ends, so its two caps are not built.
                    using (new EditorGUI.DisabledScope(road.IsClosed && idx >= Greyroad.FaceStartCap))
                        v = EditorGUILayout.ToggleLeft(k_RoadFaces[idx], faces[idx], GUILayout.Width(80f));
                    EditorGUI.showMixedValue = false;
                    if (EditorGUI.EndChangeCheck())
                        ApplyToSelection<Greyroad>(selected, "Greyroad Face", HasRoadFaces, r => r.ActiveFaces[idx] = v);
                }
            }
        }
    }

    static void DrawLedgeFunctions(List<GreyPrimitive> selected)
    {
        EditorGUILayout.LabelField("Ledge", EditorStyles.miniBoldLabel);
        if (GUILayout.Button(k_UnlinkLedge))
            RunOnSelection<Greyroad>(selected, "Unlink Ledge", r => r.IsLedge, GPEdit.UnlinkLedge);
    }

    /// <summary>Link a selected end vertex of the active road to another road; unlink linked ends of the selection.</summary>
    static void DrawRoadLinkFunctions(Greyroad road, List<GreyPrimitive> selected)
    {
        EditorGUILayout.LabelField("Link", EditorStyles.miniBoldLabel);
        if (GPEdit.LinkPickActive)
        {
            EditorGUILayout.LabelField("Click the road to link to", EditorStyles.wordWrappedMiniLabel);
            if (GUILayout.Button(k_CancelLink)) GPEdit.CancelRoadLink();
            return;
        }

        bool atEnd = false;
        bool linkable = GPEdit.Enabled && GPEdit.GetLinkableRoadEnd(road, out atEnd);
        using (new EditorGUI.DisabledScope(!linkable))
            if (GUILayout.Button(k_LinkEnd)) GPEdit.BeginRoadLink(road, atEnd);

        bool startLinked = false, endLinked = false;
        foreach (var p in selected)
            if (p is Greyroad r && !r.IsLedge)
            {
                startLinked |= r.IsBranch;
                endLinked |= r.IsEndBranch;
            }
        if (!startLinked && !endLinked) return;
        using (new EditorGUILayout.HorizontalScope())
        {
            if (startLinked && GUILayout.Button(k_UnlinkStart))
                RunOnSelection<Greyroad>(selected, "Unlink Road", r => !r.IsLedge && r.IsBranch, r => GPEdit.UnlinkBranch(r, false));
            if (endLinked && GUILayout.Button(k_UnlinkEnd))
                RunOnSelection<Greyroad>(selected, "Unlink Road", r => !r.IsLedge && r.IsEndBranch, r => GPEdit.UnlinkBranch(r, true));
        }
    }

    /// <summary>Link a selected end vertex of the active pipe to another pipe; unlink linked ends of the selection.</summary>
    static void DrawPipeLinkFunctions(Greypipe pipe, List<GreyPrimitive> selected)
    {
        EditorGUILayout.LabelField("Link", EditorStyles.miniBoldLabel);
        if (GPEdit.PipeLinkPickActive)
        {
            EditorGUILayout.LabelField("Click the pipe to link to", EditorStyles.wordWrappedMiniLabel);
            if (GUILayout.Button(k_CancelPipeLink)) GPEdit.CancelPipeLink();
            return;
        }

        bool atEnd = false;
        bool linkable = GPEdit.Enabled && GPEdit.GetLinkablePipeEnd(pipe, out atEnd);
        using (new EditorGUI.DisabledScope(!linkable))
            if (GUILayout.Button(k_LinkPipeEnd)) GPEdit.BeginPipeLink(pipe, atEnd);

        bool startLinked = false, endLinked = false;
        foreach (var p in selected)
            if (p is Greypipe other)
            {
                startLinked |= other.IsAnchored(false);
                endLinked |= other.IsAnchored(true);
            }
        if (!startLinked && !endLinked) return;
        using (new EditorGUILayout.HorizontalScope())
        {
            if (startLinked && GUILayout.Button(k_UnlinkPipeStart))
                RunOnSelection<Greypipe>(selected, "Unlink Pipe", p => p.IsAnchored(false), p => GPEdit.UnlinkPipeEnd(p, false));
            if (endLinked && GUILayout.Button(k_UnlinkPipeEnd))
                RunOnSelection<Greypipe>(selected, "Unlink Pipe", p => p.IsAnchored(true), p => GPEdit.UnlinkPipeEnd(p, true));
        }
    }

    static void DrawBooleanFunctions(GreyPrimitive gp)
    {
        // The panel only starts a pick; the Operators and Explode are in the Inspector.
        using (new EditorGUILayout.HorizontalScope())
        {
            EditorGUILayout.PrefixLabel(k_Operator);
            GreyPrimitiveEditor.DrawPickButton(gp);
        }
    }

    /// <summary>
    /// For every selected <typeparamref name="T"/> that passes <paramref name="include"/> (null = all): register
    /// undo, mutate, then rebuild it and everything derived from it. The changes join the current undo group,
    /// which the editor starts on mouse down and key down, so a whole field drag is one undo step.
    /// </summary>
    static void ApplyToSelection<T>(List<GreyPrimitive> selected, string undoName, System.Func<T, bool> include,
        System.Action<T> mutate) where T : GreyPrimitive
    {
        int group = Undo.GetCurrentGroup();
        Undo.SetCurrentGroupName(undoName);
        foreach (var p in selected)
        {
            if (!(p is T t) || (include != null && !include(t))) continue;
            Undo.RegisterCompleteObjectUndo(t, undoName);
            mutate(t);
            GreyPrimitiveEditor.RebuildPrimitiveAndDependents(t);
            EditorUtility.SetDirty(t);
        }
        Undo.CollapseUndoOperations(group);
    }

    /// <summary>
    /// Runs a function that records its own undo (an Unlink) on every selected <typeparamref name="T"/> that
    /// passes <paramref name="include"/>, merged into one undo step, then ends the GUI pass.
    /// </summary>
    static void RunOnSelection<T>(List<GreyPrimitive> selected, string undoName, System.Func<T, bool> include,
        System.Action<T> action) where T : GreyPrimitive
    {
        Undo.IncrementCurrentGroup();
        int group = Undo.GetCurrentGroup();
        foreach (var p in selected)
            if (p is T t && include(t)) action(t);
        Undo.SetCurrentGroupName(undoName);
        Undo.CollapseUndoOperations(group);
        GUIUtility.ExitGUI();
    }
}
#endif

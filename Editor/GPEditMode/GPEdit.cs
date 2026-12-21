#if UNITY_EDITOR
using System;
using UnityEditor;
using UnityEditor.ShortcutManagement;
using UnityEngine;

/// <summary>
/// Grey Primitive Edit Mode — a continuous, always-on editing layer for the selected Grey
/// Primitive (Greybox / Greypipe / Greyroad). When enabled, it draws the type-specific gizmos
/// (Greybox outline + face handles, spline vertices + bezier/banking handles) and routes mouse
/// input straight to the primitive's substructure, with no mode-key hold required.
///
/// This is the home for everything QuickTransform used to special-case for Grey Primitives.
/// QuickTransform knows no primitive type: it works on the selection's transforms, and while
/// faces, edges, corners or spline vertices are sub-selected it transforms their points through
/// GPEditSubSelectionTransform.cs. The two coexist because Edit Mode only consumes events when
/// the cursor is over one of its sub-elements, letting everything else fall through to QT.
///
/// Control grammar (shared across all three types):
///   LMB = manipulate · Ctrl = alternative coordinates · MMB = remove/reset · RMB = add/create · Shift = axis lock; Alt = special action
///   Alt pressed during a drag = symmetry: the drag also acts on the opposite element
///   LMB click = select a sub-object, Ctrl + click = add / remove; an action on a selected one runs on all
///   (GPEditSubSelection.cs)
///
/// The mode toggle is SessionState-backed, so it persists across selection changes for the whole
/// editor session and resets on restart; the tooltip flag lives in EditoolsSettings. The hook into
/// SceneView.duringSceneGui is owned by <see cref="GPWindowOverlay"/> (Subscribe/Unsubscribe),
/// so there is no InitializeOnLoad side effect.
/// </summary>
static partial class GPEdit
{
    // ─── Session state ──────────────────────────────────────────

    const string k_EnabledKey  = "GPEdit_Enabled";

    /// <summary>Session-wide Edit Mode toggle. Persists across GP selections, resets on editor restart.</summary>
    internal static bool Enabled
    {
        get => SessionState.GetBool(k_EnabledKey, false);
        set
        {
            if (value == Enabled) return;
            SessionState.SetBool(k_EnabledKey, value);
            CancelPrimitiveClick();
            CancelSubPress();
            ClearSubSelection();
            if (value)
            {
                Tools.current = Tool.None;
                GreyboxSeamSolver.RequestLinkedSelectionExpansion();
            }
            onStateChanged?.Invoke();
            SceneView.RepaintAll();
        }
    }

    /// <summary>Show the simplified Scene View tooltip while in Edit Mode.</summary>
    internal static bool ShowTooltips
    {
        get => EditoolsSettings.Current.greyEditModeTooltips;
        set
        {
            if (value == ShowTooltips) return;
            var settings = EditoolsSettings.Current;
            Undo.RecordObject(settings, "Grey Primitive Edit Mode Tooltips");
            settings.greyEditModeTooltips = value;
            settings.SaveAndNotify();
            onStateChanged?.Invoke();
            SceneView.RepaintAll();
        }
    }

    /// <summary>Fired when Enabled / ShowTooltips change, so UI (the overlay) can resync. Consumers own the wiring.</summary>
    internal static event Action onStateChanged;

    // ─── Hotkey ─────────────────────────────────────────────────

    /// <summary>
    /// Alt+~ toggles Edit Mode while the Scene View is focused and at least one Grey Primitive is
    /// selected. Routed through ShortcutManager (not IMGUI/UI Toolkit key events) so it fires once
    /// at the editor level — IMGUIContainers swallow raw key events, and Tab fought the focus ring.
    /// Rebindable in Edit ▸ Shortcuts. With no Grey Primitive selected, the press goes to methods
    /// marked <see cref="ToggleEditModeShortcutHandlerAttribute"/>.
    /// </summary>
    [Shortcut("Editools/Grey Primitive/Toggle Edit Mode", typeof(SceneView), KeyCode.BackQuote, ShortcutModifiers.Alt)]
    static void ToggleEditModeShortcut()
    {
        if (SelectedPrimitive != null)
        {
            Enabled = !Enabled;
            return;
        }

        foreach (var method in TypeCache.GetMethodsWithAttribute<ToggleEditModeShortcutHandlerAttribute>())
        {
            if (!method.IsStatic || method.ReturnType != typeof(bool) || method.GetParameters().Length != 0)
            {
                Debug.LogError($"[GPEdit] {method.DeclaringType}.{method.Name} has [ToggleEditModeShortcutHandler] but is not 'static bool Method()' - skipped.");
                continue;
            }
            if ((bool)method.Invoke(null, null))
                return;
        }
    }

    // ─── Hook lifecycle (owned by GPWindowOverlay) ──────────────

    static int s_subscribers;

    /// <summary>Called by each GP overlay instance on creation. Hooks duringSceneGui once.</summary>
    internal static void Subscribe()
    {
        if (s_subscribers++ == 0)
        {
            SceneView.duringSceneGui += OnSceneGUI;
            Selection.selectionChanged += CancelPrimitiveClick;
            Undo.undoRedoPerformed += CancelPrimitiveClick;
            GreyBooleanOrchestrator.FollowSplineRebuilds(true);
            // Quick Transform's gizmos are drawn over Edit Mode's.
            QuickTransform.DrawOverEarlierHooks();
        }
    }

    /// <summary>Called by each GP overlay instance on destruction. Unhooks when the last one goes.</summary>
    internal static void Unsubscribe()
    {
        if (s_subscribers > 0 && --s_subscribers == 0)
        {
            SceneView.duringSceneGui -= OnSceneGUI;
            Selection.selectionChanged -= CancelPrimitiveClick;
            Undo.undoRedoPerformed -= CancelPrimitiveClick;
            GreyBooleanOrchestrator.FollowSplineRebuilds(false);
            CancelPrimitiveClick();
        }
    }

    // ─── Drag modifiers ─────────────────────────────────────────

    static EventModifiers s_dragModifiers;

    /// <summary>
    /// True when Ctrl, Shift or Alt differ from the last call, which also records them. A drag is
    /// re-applied on a key event only then: a held key repeats its KeyDown many times a second, and
    /// rebuilding for each repeat stalls the editor. Call it on every drag event too, so it stays current.
    /// </summary>
    static bool DragModifiersChanged(Event e)
    {
        const EventModifiers mask = EventModifiers.Shift | EventModifiers.Control | EventModifiers.Alt | EventModifiers.Command;
        EventModifiers modifiers = e.modifiers & mask;
        if (modifiers == s_dragModifiers) return false;
        s_dragModifiers = modifiers;
        return true;
    }

    /// <summary>What a drag in progress does with a Scene View event.</summary>
    enum DragStep
    {
        /// <summary>Not an event of the drag.</summary>
        None,
        /// <summary>Re-apply the drag at the cursor: the mouse moved, or Ctrl / Shift / Alt changed.</summary>
        Apply,
        /// <summary>Use the event and change nothing: a key event that leaves Ctrl / Shift / Alt as they were.</summary>
        Swallow,
        /// <summary>End the drag: its button was released, or Edit Mode was turned off.</summary>
        Finish,
    }

    /// <summary>
    /// Sorts an event for a drag held with <paramref name="button"/>, for every element drag of Edit Mode.
    /// Events outside the window arrive as Ignore with the real type in rawType; honoring it keeps the
    /// drag updating off-window and lets the release register wherever it happens. With
    /// <paramref name="keysReapply"/> a key event that changes Ctrl / Shift / Alt re-applies the drag and
    /// any other key event is swallowed; without it key events are not the drag's.
    /// </summary>
    static DragStep ClassifyDragEvent(Event e, int button, bool keysReapply)
    {
        EventType type = e.type == EventType.Ignore ? e.rawType : e.type;
        bool mouseDrag = type == EventType.MouseDrag && e.button == button;
        bool key = type == EventType.KeyDown || type == EventType.KeyUp;
        if (mouseDrag || (key && keysReapply))
            return DragModifiersChanged(e) || mouseDrag ? DragStep.Apply : DragStep.Swallow;
        if ((type == EventType.MouseUp && e.button == button) || !Enabled) return DragStep.Finish;
        return DragStep.None;
    }

    // ─── Selection helpers ──────────────────────────────────────

    /// <summary>The active selected primitive, falling back to another selected primitive.</summary>
    internal static GreyPrimitive SelectedPrimitive
    {
        get
        {
            var go = Selection.activeGameObject;
            if (go != null && go.TryGetComponent<GreyPrimitive>(out var active)) return active;
            foreach (var selected in Selection.gameObjects)
                if (selected.TryGetComponent<GreyPrimitive>(out var primitive)) return primitive;
            return null;
        }
    }

    // Click actions commit on release; drag actions own their input separately.

    enum ClickAction
    {
        SplitEdge, ToggleFace, FaceSubdivision, InsertVertex, DeleteVertex, ResetHandle,
        ResetBanking, ResetWidth, SplitLedge, ToggleLedgeFace
    }

    struct PrimitiveClick
    {
        public GreyPrimitive target;
        public SceneView view;
        public ClickAction action;
        public int button;
        public int element;
        public float fraction;
        public int vertexCount;
        public Vector2 mouse;
        public Matrix4x4 cameraMatrix;
        public Matrix4x4 projectionMatrix;
        public int control; // 0 when the click leaves camera navigation active
    }

    static PrimitiveClick s_click;

    /// <summary>
    /// Records a click on an element, committed on release. MMB and the face subdivision shortcut
    /// take the mouse so the Scene View camera stays still.
    /// </summary>
    static void BeginPrimitiveClick(SceneView view, Event e, GreyPrimitive target, ClickAction action, int element,
        float fraction = 0f, int vertexCount = 0)
    {
        CancelPrimitiveClick();
        int control = 0;
        if (e.button == 2 || action == ClickAction.FaceSubdivision)
        {
            control = GUIUtility.GetControlID(FocusType.Passive);
            GUIUtility.hotControl = control;
            e.Use();
        }
        s_click = new PrimitiveClick
        {
            target = target,
            view = view,
            action = action,
            button = e.button,
            element = element,
            fraction = fraction,
            vertexCount = vertexCount,
            mouse = e.mousePosition,
            cameraMatrix = view.camera.worldToCameraMatrix,
            projectionMatrix = view.camera.projectionMatrix,
            control = control,
        };
    }

    static void CancelPrimitiveClick()
    {
        if (s_click.control != 0 && GUIUtility.hotControl == s_click.control) GUIUtility.hotControl = 0;
        s_click = default;
    }

    static bool HandlePrimitiveClick(SceneView view, Event e)
    {
        var click = s_click;
        // A pending target may have been deleted or its Scene View closed.
        if (click.target == null || click.view == null || EditorWindow.focusedWindow != click.view)
        {
            CancelPrimitiveClick();
            return false;
        }
        if (view != click.view) return false;

        // Camera controls can consume an event before this callback sees it.
        EventType type = e.rawType;
        // A captured click keeps the mouse while it moves. The release decides whether it was a click.
        if (click.control != 0 && type == EventType.MouseDrag && e.button == click.button)
        {
            if (e.type != EventType.Used) e.Use();
            return true;
        }
        if (type == EventType.MouseDrag || type == EventType.MouseMove || type == EventType.MouseLeaveWindow
            || type == EventType.MouseDown || type == EventType.KeyDown || type == EventType.ScrollWheel
            || type == EventType.Ignore || e.alt
            || view.camera.worldToCameraMatrix != click.cameraMatrix
            || view.camera.projectionMatrix != click.projectionMatrix)
        {
            CancelPrimitiveClick();
            return false;
        }
        if (type != EventType.MouseUp) return false;

        CancelPrimitiveClick();
        if (e.button != click.button || e.type == EventType.Ignore || EditorWindow.mouseOverWindow != view
            || (e.mousePosition - click.mouse).sqrMagnitude > 9f) return false;

        switch (click.action)
        {
            case ClickAction.SplitEdge: SplitGreyboxEdges((Greybox)click.target, click.element, click.fraction); break;
            case ClickAction.ToggleFace: ToggleGreyboxFace((Greybox)click.target, click.element); break;
            case ClickAction.FaceSubdivision:
                if (e.type != EventType.Used) e.Use();
                UnityEditor.PopupWindow.Show(new Rect(click.mouse, Vector2.zero),
                    new FaceSubdivisionPopup((Greybox)click.target, click.element));
                return true;
            case ClickAction.SplitLedge: SplitLedge((Greyroad)click.target, click.fraction); break;
            case ClickAction.ToggleLedgeFace: ToggleLedgeFace((Greyroad)click.target, click.element); break;
            default: if (!CommitSplineClick(click)) return false; break;
        }
        if (e.type != EventType.Used) e.Use();
        return true;
    }

    // ─── Main loop ──────────────────────────────────────────────

    static void OnSceneGUI(SceneView sv)
    {
        Event e = Event.current;
        var gp = SelectedPrimitive;

        // While a Boolean Operator is being picked, the Scene View only picks: no handles, no clicks.
        if (!Enabled || gp == null || GreyBooleanPicker.IsPicking)
        {
            CancelPrimitiveClick();
            return;
        }

        // While an object is being placed (post-create snap or Snap To Surface), stand down — otherwise
        // a face/edge under the cursor would swallow the LMB that confirms the placement.
        if (SnapToSurface.IsSnapping)
        {
            CancelPrimitiveClick();
            return;
        }

        if (HandlePrimitiveClick(sv, e)) return;

        OnSelectionSceneGUI(sv, e);

        if (ShowTooltips && e.type == EventType.Repaint)
            DrawTooltip(sv, s_tooltipPrimitive != null ? s_tooltipPrimitive : gp);
    }

    // ─── Per-type entry points ──────────────────────────────────
    // Implemented in GPEditGreybox.cs and GPEditSpline.cs (ledges: GPEditLedge.cs). Unimplemented partials are no-ops,
    // so the scaffolding compiles and runs before the type behaviors land.

    static partial void OnGreyboxSceneGUI(SceneView sv, Event e, Greybox gb);
    static partial void OnGreypipeSceneGUI(SceneView sv, Event e, Greypipe pipe);
    static partial void OnGreyroadSceneGUI(SceneView sv, Event e, Greyroad road);

    // Implemented in GPEditTooltip.cs.
    static partial void DrawTooltip(SceneView sv, GreyPrimitive gp);
}
#endif

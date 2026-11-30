#if UNITY_EDITOR
using UnityEditor;
using UnityEngine;

/// <summary>
/// Pick mode of the Boolean "Pick" button. From Pick until an Operator is picked or Esc is pressed, a
/// left click in the Scene View only picks: it takes a Grey object that can cut the Subject (see
/// <see cref="GreyBooleanOrchestrator.CanAddCut"/>) and adds it as an Operator, and is ignored on anything
/// else. No other tool sees the click, and Edit Mode is off for the duration (GPEdit checks
/// <see cref="IsPicking"/>). Selecting such an object in the Hierarchy picks it too. View navigation
/// (Alt, right and middle button) is not affected. This complements the drag-and-drop reference field.
/// </summary>
static class GreyBooleanPicker
{
    static readonly Color s_hoverColor = new Color(1f, 0.75f, 0.3f);

    static GreyPrimitive s_subject;
    // The Grey object under the cursor that a click would pick; null when a click there is ignored.
    static GreyPrimitive s_hovered;

    public static bool IsPicking => s_subject != null;
    public static GreyPrimitive PickingSubject => s_subject;

    public static void Begin(GreyPrimitive subject)
    {
        s_subject = subject;
        s_hovered = null;
        // The click is taken before the Scene View and every duringSceneGui tool handle it.
        SceneView.beforeSceneGui -= OnBeforeSceneGui;
        SceneView.beforeSceneGui += OnBeforeSceneGui;
        SceneView.duringSceneGui -= OnSceneGui;
        SceneView.duringSceneGui += OnSceneGui;
        Selection.selectionChanged -= OnSelectionChanged;
        Selection.selectionChanged += OnSelectionChanged;
        SceneView.RepaintAll();
    }

    static void Cancel()
    {
        SceneView.beforeSceneGui -= OnBeforeSceneGui;
        SceneView.duringSceneGui -= OnSceneGui;
        Selection.selectionChanged -= OnSelectionChanged;
        s_subject = null;
        s_hovered = null;
        SceneView.RepaintAll();
    }

    // Hierarchy path: a Scene View click cannot change the selection while picking, so a selection change
    // came from the Hierarchy. An object that can cut the Subject is the pick, and the Subject is selected
    // again; anything else is ignored, so the artist can keep clicking until they land on a valid Operator.
    static void OnSelectionChanged()
    {
        if (s_subject == null) { Cancel(); return; }

        var subject = s_subject;
        var picked = GreyBooleanOrchestrator.ResolveObject(Selection.activeGameObject);
        if (!GreyBooleanOrchestrator.CanAddCut(subject, picked)) return;

        Cancel();
        GreyBooleanOrchestrator.AddCut(subject, picked);
        Selection.activeGameObject = subject.gameObject;
    }

    static GreyPrimitive Candidate(Vector2 mouse)
    {
        var picked = GreyBooleanOrchestrator.ResolveObject(HandleUtility.PickGameObject(mouse, false));
        return GreyBooleanOrchestrator.CanAddCut(s_subject, picked) ? picked : null;
    }

    static void OnBeforeSceneGui(SceneView sv)
    {
        if (s_subject == null) { Cancel(); return; }

        Event e = Event.current;
        if (e.type == EventType.KeyDown && e.keyCode == KeyCode.Escape)
        {
            Cancel();
            e.Use();
            return;
        }

        if (e.type == EventType.MouseMove)
        {
            var hovered = Candidate(e.mousePosition);
            if (hovered != s_hovered)
            {
                s_hovered = hovered;
                sv.Repaint();
            }
            return;
        }

        // Alt and the other buttons navigate the view.
        if (e.type != EventType.MouseDown || e.button != 0 || e.alt) return;

        var subject = s_subject;
        var picked = Candidate(e.mousePosition);
        e.Use();
        // A click on anything else is swallowed and pick mode goes on.
        if (picked == null) return;

        Cancel();
        GreyBooleanOrchestrator.AddCut(subject, picked);
    }

    static void OnSceneGui(SceneView sv)
    {
        if (s_subject == null) { Cancel(); return; }
        if (Event.current.type != EventType.Repaint) return;

        if (s_hovered != null && s_hovered.TryGetComponent<MeshFilter>(out var filter) && filter.sharedMesh != null)
        {
            Bounds bounds = filter.sharedMesh.bounds;
            using (new Handles.DrawingScope(s_hoverColor, s_hovered.transform.localToWorldMatrix))
                Handles.DrawWireCube(bounds.center, bounds.size);
        }

        Handles.BeginGUI();
        string hint = s_hovered != null
            ? $"Click to use '{s_hovered.name}' as an Operator of '{s_subject.name}'  —  Esc to cancel"
            : $"Pick an Operator for '{s_subject.name}'  —  click a Grey object, Esc to cancel";
        GUI.Label(new Rect(8, 8, 620, 20), hint, EditorStyles.whiteLargeLabel);
        Handles.EndGUI();
    }
}
#endif

#if UNITY_EDITOR
using UnityEditor;
using UnityEngine;

/// <summary>
/// The simplified Edit Mode tooltip: a small bottom-left list of input → output hints for the
/// selected Grey Primitive type only. Shown while Edit Mode is on and the Tooltips setting is
/// enabled (gated by the caller in <see cref="GPEdit.OnSceneGUI"/>).
/// </summary>
static partial class GPEdit
{
    static GUIStyle s_ttStyle;

    static readonly (string input, string output)[] k_GreyboxHints =
    {
        ("LMB", "click to select / drag to move"),
        ("Ctrl + LMB click", "add to / remove from the selection (drag a selected one to edit all)"),
        ("Ctrl", "alternative coordinates"),
        ("Shift", "axis lock"),
        ("MMB", "click face to hide / show"),
        ("RMB", "drag face to extrude linked / click edge to split"),
        ("Shift + RMB", "click a face to set its subdivision multiplier"),
        ("RMB + Alt", "drag face to extrude unlinked"),
        ("Alt while dragging", "symmetrical: opposite face / edge / corner follows"),
    };

    static readonly (string input, string output)[] k_PipeHints =
    {
        ("LMB", "click to select / drag to move"),
        ("Ctrl + LMB click", "add to / remove from the selection (drag a selected one to edit all)"),
        ("Ctrl", "alternative coordinates"),
        ("Shift", "axis lock"),
        ("LMB + Alt", "reshape spline from endpoint"),
        ("MMB", "click to delete vertex / reset handle / drag along spline to cut a gap / click a gap or its handle to fill it"),
        ("LMB on gap handle", "slide that end of the gap along the pipe"),
        ("RMB", "drag endpoint to extend / drag inner vertex to chamfer / click spline to insert"),
        ("LMB on linked end", "slide it along the source pipe / Ctrl = across its cross-section"),
        ("Alt while dragging", "symmetrical: mirrored vertex follows"),
    };

    static readonly (string input, string output)[] k_RoadHints =
    {
        ("LMB", "click to select / drag to move"),
        ("Ctrl + LMB click", "add to / remove from the selection (drag a selected one to edit all)"),
        ("Ctrl", "alternative coordinates"),
        ("Shift", "axis lock"),
        ("LMB + Alt", "reshape spline from endpoint"),
        ("MMB", "click to delete vertex / reset handle / drag along spline to cut a gap / click a gap or its handle to fill it"),
        ("LMB on gap handle", "slide that end of the gap along the road"),
        ("RMB", "drag endpoint to extend / drag inner vertex to chamfer / click spline to insert / drag spline to branch a road"),
        ("RMB on edge", "drag along the edge to create a ledge"),
        ("Ctrl + LMB drag on banking handle", "change the road width at that vertex"),
        ("Ctrl + MMB on banking handle", "reset the width at that vertex"),
        ("LMB on branch start", "slide it along the source road / Ctrl = toward its edges"),
        ("Alt while dragging", "symmetrical: mirrored vertex follows"),
    };

    static readonly (string input, string output)[] k_LedgeHints =
    {
        ("LMB", "click a face, edge or corner to select / drag a face to resize / drag an edge or corner to move it / drag an end along the road"),
        ("Ctrl + LMB click", "add to / remove from the selection (drag a selected one to edit all)"),
        ("Ctrl + LMB on top / bottom", "tilt the ledge around the opposite face"),
        ("Ctrl / Shift on edge or corner drag", "alternative coordinates / axis lock"),
        ("MMB", "click a face or end to hide / show"),
        ("RMB", "drag a face or end to extrude a new ledge / click the top line or a long edge to split the ledge"),
        ("Alt while dragging an edge or corner", "symmetrical: opposite edge / corner follows"),
    };

    static partial void DrawTooltip(SceneView sv, GreyPrimitive gp)
    {
        (string, string)[] hints = gp switch
        {
            Greybox  => k_GreyboxHints,
            GreyBooleanResult => k_GreyboxHints,
            GreyboxCompound => k_GreyboxHints,
            Greypipe => k_PipeHints,
            Greyroad road when road.IsLedge => k_LedgeHints,
            Greyroad => k_RoadHints,
            _        => null,
        };
        if (hints == null) return;

        if (s_ttStyle == null)
            s_ttStyle = new GUIStyle(EditorStyles.label)
            {
                fontSize = 11,
                normal = { textColor = new Color(0.85f, 0.85f, 0.85f, 0.9f) },
                padding = new RectOffset(0, 0, 0, 0),
                margin = new RectOffset(0, 0, 0, 0),
            };

        Handles.BeginGUI();

        const float lineH = 14f;
        const float x = 10f;
        float totalH = hints.Length * lineH;
        float startY = sv.position.height - 30f - totalH;

        float width = 260f;
        foreach (var hint in hints)
            width = Mathf.Max(width, s_ttStyle.CalcSize(new GUIContent(hint.Item1 + " - " + hint.Item2)).x + 8f);
        EditorGUI.DrawRect(new Rect(x - 4f, startY - 3f, width, totalH + 6f), new Color(0f, 0f, 0f, 0.55f));

        for (int i = 0; i < hints.Length; i++)
        {
            var r = new Rect(x, startY + i * lineH, width - 8f, lineH);
            GUI.Label(r, $"{hints[i].Item1}  —  {hints[i].Item2}", s_ttStyle);
        }

        Handles.EndGUI();
    }
}
#endif

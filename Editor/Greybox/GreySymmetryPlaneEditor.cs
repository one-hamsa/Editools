using UnityEditor;
using UnityEngine;

/// <summary>Inspector of a <see cref="GreySymmetryPlane"/>: its settings and the symmetry actions.</summary>
[CustomEditor(typeof(GreySymmetryPlane))]
[CanEditMultipleObjects]
public class GreySymmetryPlaneEditor : Editor
{
    const string k_ObjectName = "Grey Symmetry Plane";

    static readonly GUIContent s_createHandleLabel = new GUIContent(
        "Create Plane Handle",
        "Create the object that positions the mirror plane, as a child on this object's position. " +
        "Move and rotate it freely, then update.");

    static readonly GUIContent s_updateLabel = new GUIContent(
        "Update Symmetry",
        "Mirror the grey primitives under the symmetry object across the plane of its handle. Geometry on " +
        "the kept side gets a mirrored copy with the same meshes and materials, geometry on the other " +
        "side is hidden, and an object that crosses the plane is cut at it. Replaces the result of the " +
        "last update.");

    static readonly GUIContent s_clearLabel = new GUIContent(
        "Clear",
        "Remove the generated objects and show everything the last update hid.");

    public override void OnInspectorGUI()
    {
        DrawDefaultInspector();
        EditorGUILayout.Space();
        DrawActions(targets);
    }

    /// <summary>The action buttons of the given <see cref="GreySymmetryPlane"/> objects.</summary>
    internal static void DrawActions(Object[] planes)
    {
        bool handleMissing = false;
        foreach (var item in planes) handleMissing |= ((GreySymmetryPlane)item).Handle == null;

        if (handleMissing)
        {
            if (!GUILayout.Button(s_createHandleLabel)) return;
            foreach (var item in planes)
            {
                var plane = (GreySymmetryPlane)item;
                if (plane.Handle == null) GreySymmetryBake.CreateHandle(plane);
            }
            GUIUtility.ExitGUI();
        }

        if (GUILayout.Button(s_updateLabel))
        {
            foreach (var item in planes) GreySymmetryBake.Update((GreySymmetryPlane)item);
            // The update changed the hierarchy and showed a progress bar inside this GUI pass.
            GUIUtility.ExitGUI();
        }
        if (GUILayout.Button(s_clearLabel))
        {
            foreach (var item in planes) GreySymmetryBake.Clear((GreySymmetryPlane)item);
            GUIUtility.ExitGUI();
        }
    }

    [MenuItem("GameObject/3D Object/" + k_ObjectName, false, 10)]
    static void CreateSymmetryPlane(MenuCommand command)
    {
        var parent = command.context as GameObject;
        var go = new GameObject(k_ObjectName);
        GameObjectUtility.SetParentAndAlign(go, parent);
        var plane = go.AddComponent<GreySymmetryPlane>();
        Undo.RegisterCreatedObjectUndo(go, "Create " + k_ObjectName);
        // Without a parent to align to, the object goes where the Scene View looks.
        if (parent == null && SceneView.lastActiveSceneView != null)
            SceneView.lastActiveSceneView.MoveToView(go.transform);
        GreySymmetryBake.CreateHandle(plane);
        Selection.activeObject = go;
    }

    [MenuItem("GameObject/3D Object/" + k_ObjectName, isValidateFunction: true)]
    static bool CreateSymmetryPlaneValidate() => GreyPrimitiveSettings.Enabled;
}

/// <summary>
/// Inspector of a <see cref="GreySymmetryPlaneHandle"/>: the actions of the symmetry plane it
/// positions, so an update is one click away after a move of the handle.
/// </summary>
[CustomEditor(typeof(GreySymmetryPlaneHandle))]
public class GreySymmetryPlaneHandleEditor : Editor
{
    readonly Object[] _owner = new Object[1];

    public override void OnInspectorGUI()
    {
        var handle = (GreySymmetryPlaneHandle)target;
        if (handle.Owner == null)
        {
            EditorGUILayout.HelpBox("The symmetry plane of this handle was deleted. The handle positions nothing.",
                MessageType.Warning);
            return;
        }
        EditorGUILayout.HelpBox("Positions the mirror plane of '" + handle.Owner.name + "'. Move and rotate " +
                                "this object, then update.", MessageType.None);
        _owner[0] = handle.Owner;
        GreySymmetryPlaneEditor.DrawActions(_owner);
    }
}

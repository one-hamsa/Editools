using UnityEngine;
#if UNITY_EDITOR
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine.Rendering;
#endif

/// <summary>
/// Positions the mirror plane of a <see cref="GreySymmetryPlane"/>: the plane passes through this
/// object and faces its Z axis. It is its own object so the plane moves without the geometry. The
/// plane is drawn in the Scene View whether Gizmos are on or off, with an arrow toward the kept
/// side; a click on the square at its center selects this object.
/// </summary>
[ExecuteAlways]
public class GreySymmetryPlaneHandle : MonoBehaviour
{
    [SerializeField, HideInInspector]
    [Tooltip("The symmetry plane that this object positions.")]
    GreySymmetryPlane _owner;

    public GreySymmetryPlane Owner
    {
        get => _owner;
        set => _owner = value;
    }

#if UNITY_EDITOR
    static readonly Color s_color = new Color(0.2f, 0.8f, 1f, 1f);
    static readonly Vector3[] s_corners = new Vector3[4];
    // The part in front of the geometry, then the whole plane seen through the geometry.
    const float k_VisibleFillAlpha = 0.14f;
    const float k_OccludedFillAlpha = 0.04f;
    const float k_OccludedOutlineAlpha = 0.35f;
    // Fractions of the handle size on screen.
    const float k_ArrowSize = 0.9f;
    const float k_SelectButtonSize = 0.09f;

    // Drawn from the Scene View event, not OnDrawGizmos, so the plane shows with Gizmos off. The
    // subscription lasts while the object is enabled; nothing runs between Scene View repaints.
    void OnEnable() => SceneView.duringSceneGui += DrawInSceneView;
    void OnDisable() => SceneView.duringSceneGui -= DrawInSceneView;

    void DrawInSceneView(SceneView sceneView)
    {
        if (_owner == null) return; // The symmetry plane was deleted; a handle alone positions nothing.
        // Another stage (Prefab Mode) or the Scene visibility toggle hides this object.
        if (!StageUtility.IsGameObjectRenderedByCamera(gameObject, sceneView.camera)
            || SceneVisibilityManager.instance.IsHidden(gameObject)) return;

        var planeSpace = Matrix4x4.TRS(transform.position, transform.rotation, Vector3.one);
        using (new Handles.DrawingScope(s_color, planeSpace))
        {
            if (Event.current.type == EventType.Repaint) DrawPlane();

            // The transform tool sits on the same point once this object is selected.
            if (Selection.activeGameObject == gameObject) return;
            float buttonSize = HandleUtility.GetHandleSize(Vector3.zero) * k_SelectButtonSize;
            if (Handles.Button(Vector3.zero, Quaternion.identity, buttonSize, buttonSize, Handles.DotHandleCap))
                Selection.activeGameObject = gameObject;
        }
    }

    void DrawPlane()
    {
        float half = _owner.DisplaySize * 0.5f;
        s_corners[0] = new Vector3(-half, -half, 0f);
        s_corners[1] = new Vector3(-half, half, 0f);
        s_corners[2] = new Vector3(half, half, 0f);
        s_corners[3] = new Vector3(half, -half, 0f);

        var previousZTest = Handles.zTest;
        Handles.zTest = CompareFunction.LessEqual;
        Handles.DrawSolidRectangleWithOutline(s_corners, WithAlpha(k_VisibleFillAlpha), s_color);
        Handles.zTest = CompareFunction.Always;
        Handles.DrawSolidRectangleWithOutline(s_corners, WithAlpha(k_OccludedFillAlpha), WithAlpha(k_OccludedOutlineAlpha));

        var towardKeptSide = Quaternion.LookRotation(Vector3.forward * _owner.KeptSideSign);
        Handles.ArrowHandleCap(0, Vector3.zero, towardKeptSide,
            HandleUtility.GetHandleSize(Vector3.zero) * k_ArrowSize, EventType.Repaint);
        Handles.zTest = previousZTest;
    }

    static Color WithAlpha(float alpha)
    {
        var color = s_color;
        color.a = alpha;
        return color;
    }
#endif
}

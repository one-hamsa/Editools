#if UNITY_EDITOR
using UnityEditor;
using UnityEditor.ShortcutManagement;
using UnityEngine;

static class GreyquadSettings
{
    internal static Vector2 DefaultSize => EditoolsSettings.Current.greyquadDefaultSize;

    // ─── Menu item ───────────────────────────────────────────────

    [MenuItem("GameObject/3D Object/Greyquad", false, 10)]
    static void CreateGreyquad(MenuCommand cmd)
    {
        var go = PlaceGreyquad(Vector3.zero, Quaternion.identity,
            GreyPrimitiveSettings.OutsideGroups(cmd.context as GameObject != null ? (cmd.context as GameObject).transform : null));
        SceneView.lastActiveSceneView?.MoveToView(go.transform);
    }

    [MenuItem("GameObject/3D Object/Greyquad", true)]
    static bool CreateGreyquadValidate() => GreyPrimitiveSettings.Enabled;

    // A Greyquad never gets a collider; the shared DefaultMeshCollider pref doesn't apply to it.
    internal static GameObject PlaceGreyquad(Vector3 worldPos, Quaternion worldRot, Transform parent)
    {
        var go = GreyPrimitiveSettings.PlacePrimitive<Greyquad>("Greyquad", worldPos, worldRot, parent,
            meshCollider: false);
        var size = DefaultSize;
        go.transform.localScale = new Vector3(size.x, 1f, size.y);
        return go;
    }
}
static class GreyquadCreationShortcut
{
    [Shortcut("Editools/Create Greyquad", typeof(SceneView), KeyCode.Q, ShortcutModifiers.Control)]
    static void Execute()
    {
        if (!GreyPrimitiveSettings.CanCreate) return;
        var sv = SceneView.lastActiveSceneView;
        Vector3 spawnPos = sv != null ? sv.pivot : Vector3.zero;

        Transform selectedParent = GreyPrimitiveSettings.OutsideGroups(Selection.activeTransform?.parent);
        var go = GreyquadSettings.PlaceGreyquad(spawnPos, Quaternion.identity, selectedParent);
        SnapToSurface.BeginSnap(go);
    }
}
#endif

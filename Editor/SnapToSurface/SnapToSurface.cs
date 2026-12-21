using UnityEngine;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEditor.ShortcutManagement;
using System.Collections.Generic;
using UnityEngine.Pool;

public class SnapToSurface : EditorWindow
{
    private static bool isSnapping = false;
    private static GameObject selectedObject;
    private static Vector3 s_localCenterOffset;
    private static HashSet<GameObject> ignoredObjects = new HashSet<GameObject>();
    private static GameObject lastHitSurfaceObject;
    private const float RotationDegreesPerPoint = 0.5f;
    private static int s_rotationControl;
    private static Vector2 s_rotationMouseStart;
    private static Quaternion s_rotationStart;
    private static Vector3 s_rotationAxis;
    private static float s_rotationAngle;

    // Other selected objects, carried with the snapped object at their pose relative to it.
    struct SnapFollower
    {
        public Transform  transform;
        public Vector3    localPosition;
        public Quaternion localRotation;
    }
    private static readonly List<SnapFollower> s_followers = new();

    /// <summary>True while an object is being placed (Snap To Surface, or the snap that follows a
    /// Ctrl+G create). Grey Primitive Edit Mode reads this to stop intercepting the scene LMB, so the
    /// confirm-click lands on the placement instead of grabbing a face/edge under the cursor.</summary>
    internal static bool IsSnapping => isSnapping;

    /// <summary>The object being placed, or null outside snap mode.</summary>
    internal static GameObject SnappingObject => selectedObject;

    // Placement frozen: the object holds its transform and only the confirm/cancel clicks stay live.
    private static bool s_placementFrozen;
    // Set by a scene chord that acts on snap mode while its own modifier is still held, so the
    // modifier cancel in OnSceneGUI doesn't read that press as the user leaving.
    private static bool s_suppressModifierCancel;

    /// <summary>True while the cursor is not driving the placement (see <see cref="SetPlacementFrozen"/>).</summary>
    internal static bool PlacementFrozen => s_placementFrozen;

    /// <summary>
    /// Stop or resume the cursor driving the placement. Used by Ctrl+G's fit-to-selection, where the
    /// box has to hold the transform it was fitted to until the confirming click. Resuming puts the
    /// object back under the cursor without waiting for a mouse move.
    /// </summary>
    internal static void SetPlacementFrozen(bool frozen)
    {
        s_placementFrozen = frozen;
        if (!frozen)
            UpdateSnapOffset();
        SceneView.RepaintAll();
    }

    /// <summary>
    /// Ignore the placement-cancelling modifier until it is released. A chord that starts or acts on
    /// snap mode (the Ctrl+G/Q/T/R creates, Ctrl+G's fit-to-selection) still holds its modifier down
    /// when it runs.
    /// </summary>
    internal static void SuppressModifierCancelUntilRelease() => s_suppressModifierCancel = true;

    // Per-session scene snapshot built on snap entry so MouseMove doesn't have to
    // FindObjectsOfType<MeshFilter>() and re-fetch mesh.vertices/triangles every frame
    // (mesh.vertices returns a fresh array each call — that was the GC hotspot).
    struct SnapMeshEntry
    {
        public Transform     transform;
        public List<Vector3> vertices;
        public List<int>     triangles;
        public List<Vector3> normals;
        // Cached on build — snap targets don't move during a session, so the transform
        // matrices are computed once instead of per-vertex per-frame, and worldBounds
        // (the renderer's world-space AABB) drives the broad-phase ray cull.
        public Matrix4x4     localToWorld;
        public Matrix4x4     worldToLocal;
        public Bounds        worldBounds;
    }
    private static readonly List<SnapMeshEntry> s_snapMeshes = new();

    // Gate and placement settings live in EditoolsSettings (per user).
    internal static bool Enabled => EditoolsSettings.Current.snapToSurfaceEnabled;

    static void SetSetting<T>(ref T field, T value) where T : System.IEquatable<T>
    {
        if (field.Equals(value)) return;
        var settings = EditoolsSettings.Current;
        Undo.RecordObject(settings, "Snap To Surface Setting");
        field = value;
        settings.SaveAndNotify();
    }

    // Per-mask filters deciding which surface types are eligible snap targets.
    // Exposed as checkboxes in the Snap To Surface settings submenu.
    internal static bool SnapSkinnedMeshes {
        get => EditoolsSettings.Current.snapSkinnedMeshes;
        set => SetSetting(ref EditoolsSettings.Current.snapSkinnedMeshes, value);
    }
    // Static-flag filter, orthogonal to renderer type: only objects flagged Static
    // (GameObject.isStatic) are snap targets by default. When on, non-static objects
    // are also eligible.
    internal static bool SnapNonStatic {
        get => EditoolsSettings.Current.snapNonStatic;
        set => SetSetting(ref EditoolsSettings.Current.snapNonStatic, value);
    }
    // ZWrite-off surfaces (glow/additive/transparent) are skipped unless this is on.
    internal static bool SnapTransparentMeshes {
        get => EditoolsSettings.Current.snapTransparentMeshes;
        set => SetSetting(ref EditoolsSettings.Current.snapTransparentMeshes, value);
    }
    // When on, the object's Z+ (forward) axis is aligned to the surface normal instead
    // of the default Y+ (up) axis. Useful for objects authored facing down their Z axis.
    internal static bool AlignZToSurface {
        get => EditoolsSettings.Current.snapAlignZToSurface;
        set => SetSetting(ref EditoolsSettings.Current.snapAlignZToSurface, value);
    }
    // Distance to push the snapped object off the surface along its normal. 0 sits flush
    // on the surface; positive lifts it away from the surface, negative sinks it in.
    internal static float SurfaceOffset {
        get => EditoolsSettings.Current.snapSurfaceOffset;
        set => SetSetting(ref EditoolsSettings.Current.snapSurfaceOffset, value);
    }
    // When on, the aligned axis points the opposite way along the surface normal
    // (flipped 180° about the surface tangent) — e.g. the object faces into the
    // surface instead of out of it. The off-surface offset still follows the true
    // outward normal.
    internal static bool FlipAxis {
        get => EditoolsSettings.Current.snapFlipAxis;
        set => SetSetting(ref EditoolsSettings.Current.snapFlipAxis, value);
    }

    // Raised whenever snap mode starts or ends so the Snap To Surface scene-view
    // overlay can show/hide itself without polling (see "Subscribe, Don't Look Up").
    internal static event System.Action SnapModeChanged;

    [Shortcut("Editools/Snap To Surface", KeyCode.A, ShortcutModifiers.Alt)]
    private static void ActivateSnapMode() {
        if (!EditoolsOverlay.IsActive || !Enabled)
            return;

        // Alt+A is a sub-combo of other chords — Ctrl+Alt+A (toggle-active) and
        // Alt+Shift+A (activate/deactivate selection). On those the modifier state can
        // momentarily read as just Alt, firing this shortcut by accident — so ignore
        // the press whenever Ctrl/Cmd or Shift is also held.
        const EventModifiers blockingMods = EventModifiers.Control | EventModifiers.Command | EventModifiers.Shift;
        if (Event.current != null && (Event.current.modifiers & blockingMods) != 0)
            return;

        if (Selection.activeGameObject == null)
            return;

        if (!isSnapping) {
            selectedObject = Selection.activeGameObject;
            CollectFollowers();

            // Record undo so the snap can be reverted with Ctrl+Z
            var undoTargets = new Object[s_followers.Count + 1];
            undoTargets[0] = selectedObject.transform;
            for (int i = 0; i < s_followers.Count; i++)
                undoTargets[i + 1] = s_followers[i].transform;
            Undo.RegisterCompleteObjectUndo(undoTargets, "Snap To Surface");

            StartSnapMode();
        }
    }

    /// <summary>
    /// Fill <see cref="s_followers"/> with the other top-level selected objects and their pose in the
    /// snapped object's space. Ancestors of the snapped object are skipped: they would move it too.
    /// </summary>
    private static void CollectFollowers() {
        s_followers.Clear();
        Transform primary = selectedObject.transform;
        Quaternion inverseRotation = Quaternion.Inverse(primary.rotation);
        foreach (Transform t in Selection.GetTransforms(SelectionMode.TopLevel | SelectionMode.Editable)) {
            if (t == primary || primary.IsChildOf(t))
                continue;
            s_followers.Add(new SnapFollower {
                transform     = t,
                localPosition = inverseRotation * (t.position - primary.position),
                localRotation = inverseRotation * t.rotation,
            });
        }
    }

    /// <summary>Move every follower to keep its pose relative to the snapped object.</summary>
    private static void ApplyFollowers() {
        Transform primary = selectedObject.transform;
        foreach (var follower in s_followers) {
            if (follower.transform == null) continue;
            follower.transform.SetPositionAndRotation(
                primary.position + primary.rotation * follower.localPosition,
                primary.rotation * follower.localRotation);
            EditorUtility.SetDirty(follower.transform);
        }
    }

    private static void AddIgnoredHierarchy(Transform root) {
        foreach (Transform child in root.GetComponentsInChildren<Transform>(true))
            ignoredObjects.Add(child.gameObject);
    }

    /// <summary>
    /// Programmatically begin snap mode for a given target without registering a
    /// transform undo. Used by Ctrl+G greybox creation: the caller's
    /// RegisterCreatedObjectUndo covers the cancel/delete path via PerformUndo.
    /// </summary>
    internal static void BeginSnap(GameObject target) {
        if (isSnapping || target == null)
            return;

        // Every caller is a Ctrl-based create shortcut, so the cancelling modifier is still held as
        // snap mode starts - without this the first scene event reads it as the user leaving and
        // undoes the object that was just created.
        SuppressModifierCancelUntilRelease();

        selectedObject = target;
        StartSnapMode();
    }

    private static void StartSnapMode() {
        ignoredObjects.Clear();
        AddIgnoredHierarchy(selectedObject.transform);
        foreach (var follower in s_followers)
            AddIgnoredHierarchy(follower.transform);

        BuildSnapMeshCache();

        isSnapping = true;
        UpdateSnapOffset();
        Tools.pivotModeChanged += UpdateSnapOffset;
        SceneView.duringSceneGui += OnSceneGUI;
        SnapModeChanged?.Invoke();
        SceneView.RepaintAll();
    }

    private static void UpdateSnapOffset() {
        if (selectedObject == null || s_placementFrozen || s_rotationControl != 0)
            return;

        // Keep the handle fixed relative to the selection as it rotates, like the followers.
        Transform primary = selectedObject.transform;
        s_localCenterOffset = Tools.pivotMode == PivotMode.Center && Selection.activeGameObject == selectedObject
            ? Quaternion.Inverse(primary.rotation) * (Tools.handlePosition - primary.position)
            : Vector3.zero;
        ApplyPlacement();
    }

    /// <summary>
    /// Build a per-session snapshot of all eligible meshes in the scene. This is done
    /// once on snap entry instead of on every MouseMove. Vertex/triangle/normal lists
    /// are taken from UnityEngine.Pool.ListPool — they get returned on cleanup so
    /// repeated snap sessions reuse the same buffers.
    /// </summary>
    private static void BuildSnapMeshCache() {
        ReleaseSnapMeshCache();

        // When editing a prefab in isolation, Unity loads it into a separate preview
        // scene that FindObjectsByType doesn't see — without this branch the cache
        // would contain the (hidden) main-scene meshes instead of the prefab contents.
        var prefabStage = PrefabStageUtility.GetCurrentPrefabStage();
        Transform stageRoot = prefabStage != null ? prefabStage.prefabContentsRoot.transform : null;

        MeshFilter[] meshFilters = stageRoot != null
            ? stageRoot.GetComponentsInChildren<MeshFilter>(true)
            : GameObject.FindObjectsByType<MeshFilter>(FindObjectsSortMode.None);
        foreach (var mf in meshFilters) {
            if (GreyPrimitive.IsGeneratedLodChild(mf.transform)) continue;
            MeshRenderer mr = mf.GetComponent<MeshRenderer>();
            // mr.enabled is the component toggle only; an inactive GameObject (or one
            // under an inactive parent) keeps enabled == true, so activeInHierarchy is
            // what actually excludes hidden objects from being snap targets.
            if (mr == null || !mr.enabled || !mr.gameObject.activeInHierarchy)
                continue;
            AddSnapMesh(mf.gameObject, mf.transform, mr, mf.sharedMesh);
        }

        if (SnapSkinnedMeshes) {
            SkinnedMeshRenderer[] skinned = stageRoot != null
                ? stageRoot.GetComponentsInChildren<SkinnedMeshRenderer>(true)
                : GameObject.FindObjectsByType<SkinnedMeshRenderer>(FindObjectsSortMode.None);
            foreach (var smr in skinned) {
                if (!smr.enabled || !smr.gameObject.activeInHierarchy || smr.sharedMesh == null)
                    continue;

                // Bake the current posed mesh so the raycast hits the deformed surface
                // the artist actually sees. Baked verts are in the renderer's local
                // space, so AddSnapMesh's TransformPoint maps them to world correctly.
                Mesh baked = new Mesh();
                smr.BakeMesh(baked);
                AddSnapMesh(smr.gameObject, smr.transform, smr, baked);
                // AddSnapMesh copies the data into pooled lists, so the temporary
                // baked mesh is no longer needed.
                Object.DestroyImmediate(baked);
            }
        }
    }

    /// <summary>
    /// Extract a renderer's mesh into pooled vertex/triangle/normal lists and add it
    /// to the snap cache. Skips ignored objects, null meshes, and — unless transparent
    /// surfaces are enabled — meshes whose materials don't write depth.
    /// </summary>
    private static void AddSnapMesh(GameObject obj, Transform tf, Renderer renderer, Mesh mesh) {
        if (mesh == null || ignoredObjects.Contains(obj))
            return;

        // Shadows Only renderers draw no visible surface (they exist purely to cast
        // shadows), so there's nothing to snap to — always exclude them.
        if (renderer.shadowCastingMode == UnityEngine.Rendering.ShadowCastingMode.ShadowsOnly)
            return;

        // Static-flag filter, orthogonal to renderer type: non-static objects are only
        // eligible snap targets when the Non Static mask is on.
        if (!SnapNonStatic && !obj.isStatic)
            return;

        // ZWrite Off is the universal signal for "I'm a glow/additive/transparent
        // surface" — those are skipped unless the Transparent Meshes mask is on, even
        // when their RenderType tag lies (e.g. Toon 2.0 Glow Sphere Lighten claims
        // Opaque/Geometry but uses BlendOp Max + ZWrite Off).
        if (!SnapTransparentMeshes && !AnyMaterialWritesDepth(renderer))
            return;

        var verts = ListPool<Vector3>.Get();
        var tris  = ListPool<int>.Get();
        var norms = ListPool<Vector3>.Get();

        mesh.GetVertices(verts);
        mesh.GetNormals(norms);

        // Aggregate all submeshes' triangles to preserve the original
        // mesh.triangles-flattened behaviour.
        for (int sm = 0; sm < mesh.subMeshCount; sm++) {
            var smTris = ListPool<int>.Get();
            mesh.GetTriangles(smTris, sm);
            tris.AddRange(smTris);
            ListPool<int>.Release(smTris);
        }

        s_snapMeshes.Add(new SnapMeshEntry {
            transform = tf,
            vertices  = verts,
            triangles = tris,
            normals   = norms,
            localToWorld = tf.localToWorldMatrix,
            worldToLocal = tf.worldToLocalMatrix,
            worldBounds  = renderer.bounds,
        });
    }

    /// <summary>
    /// Returns true if at least one of the renderer's shared materials writes to the
    /// depth buffer. Reads the shader's first SubShader pass via ShaderUtil since
    /// ZWrite is a render-state token, not a uniform property (so `_ZWrite` isn't
    /// always exposed as a material property). Falls back to allowing the snap if
    /// the state can't be read — better to over-snap than to silently skip everything.
    /// </summary>
    private static bool AnyMaterialWritesDepth(Renderer renderer) {
        var mats = renderer.sharedMaterials;
        if (mats == null || mats.Length == 0)
            return true;

        for (int i = 0; i < mats.Length; i++) {
            var mat = mats[i];
            if (mat == null || mat.shader == null) continue;
            if (ShaderWritesDepth(mat))
                return true;
        }
        return false;
    }

    private static readonly Dictionary<Shader, bool> s_shaderZWriteCache = new();

    private static bool ShaderWritesDepth(Material mat) {
        var shader = mat.shader;
        if (s_shaderZWriteCache.TryGetValue(shader, out bool cached))
            return cached;

        bool writes = true; // default to "writes" so unknown shaders still snap

        // First try the material property — many shaders expose _ZWrite as a float
        // toggle (URP Lit, ASE-generated, etc.). 0 = Off, 1 = On.
        if (mat.HasProperty("_ZWrite")) {
            writes = mat.GetFloat("_ZWrite") > 0.5f;
            s_shaderZWriteCache[shader] = writes;
            return writes;
        }

        // Fallback: parse the shader source for a top-level `ZWrite Off`. This
        // catches hand-written shaders (like Toon 2.0 Glow Sphere variants) that
        // hardcode ZWrite Off without exposing it as a property.
        string path = AssetDatabase.GetAssetPath(shader);
        if (!string.IsNullOrEmpty(path) && path.EndsWith(".shader")) {
            try {
                string src = System.IO.File.ReadAllText(path);
                // Strip block + line comments before scanning so commented-out
                // `// ZWrite Off` doesn't trigger a false positive.
                src = System.Text.RegularExpressions.Regex.Replace(src, @"/\*.*?\*/", "", System.Text.RegularExpressions.RegexOptions.Singleline);
                src = System.Text.RegularExpressions.Regex.Replace(src, @"//.*?$", "", System.Text.RegularExpressions.RegexOptions.Multiline);
                if (System.Text.RegularExpressions.Regex.IsMatch(src, @"\bZWrite\s+Off\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                    writes = false;
            } catch {
                // Read failure — leave writes = true.
            }
        }

        s_shaderZWriteCache[shader] = writes;
        return writes;
    }

    private static void ReleaseSnapMeshCache() {
        foreach (var entry in s_snapMeshes) {
            ListPool<Vector3>.Release(entry.vertices);
            ListPool<int>.Release(entry.triangles);
            ListPool<Vector3>.Release(entry.normals);
        }
        s_snapMeshes.Clear();
    }

    private static void OnSceneGUI(SceneView sceneView) {
        if (!isSnapping || selectedObject == null) {
            CleanupSnapMode();
            return;
        }

        Event e = Event.current;
        if (e == null)
            return;

        // Ctrl cancels placement before the click and snaps angles during rotation.
        if (s_suppressModifierCancel) {
            if (!e.shift && !e.control && !e.command)
                s_suppressModifierCancel = false;
        } else if (e.shift || (e.control && s_rotationControl == 0) || e.command) {
            ExitSnapMode(false);
            return;
        }

        int controlId = GUIUtility.GetControlID("SnapToSurface".GetHashCode(), FocusType.Passive);
        if (e.type == EventType.Layout)
            HandleUtility.AddDefaultControl(controlId);

        if (s_rotationControl != 0) {
            bool rotationDrag = e.type == EventType.MouseDrag && e.button == 0;
            bool controlChanged = (e.type == EventType.KeyDown || e.type == EventType.KeyUp)
                && (e.keyCode == KeyCode.LeftControl || e.keyCode == KeyCode.RightControl);
            if (rotationDrag || controlChanged) {
                if (rotationDrag)
                    s_rotationAngle = (e.mousePosition.x - s_rotationMouseStart.x) * RotationDegreesPerPoint;
                bool snapAngle = controlChanged ? e.type == EventType.KeyDown : e.control;
                ApplyDragRotation(snapAngle);
                e.Use();
                sceneView.Repaint();
                return;
            }

            if (e.rawType == EventType.MouseUp && e.button == 0) {
                ApplyDragRotation(e.control);
                e.Use();
                ExitSnapMode(true);
                return;
            }
        }

        if (e.type == EventType.MouseDown) {
            if (e.button == 0 && s_rotationControl == 0)
            {
                if (!s_placementFrozen)
                    UpdateObjectPosition(e.mousePosition);
                s_rotationMouseStart = e.mousePosition;
                s_rotationStart = selectedObject.transform.rotation;
                s_rotationAngle = 0f;
                s_rotationAxis = AlignZToSurface ? selectedObject.transform.forward : selectedObject.transform.up;
                s_rotationControl = controlId;
                GUIUtility.hotControl = controlId;
                e.Use();
                return;
            } else if (e.button == 1) // Right click - cancel
              {
                e.Use();
                ExitSnapMode(false);
                return;
            }
        }

        // Update position on mouse move
        if (e.type == EventType.MouseMove && !s_placementFrozen && s_rotationControl == 0) {
            UpdateObjectPosition(e.mousePosition);
            e.Use();
            sceneView.Repaint();
        }
    }

    private static void ApplyDragRotation(bool snapAngle) {
        float angle = snapAngle ? Mathf.Round(s_rotationAngle / 15f) * 15f : s_rotationAngle;
        ApplyPose(Quaternion.AngleAxis(angle, s_rotationAxis) * s_rotationStart);
    }

    private static void ApplyPose(Quaternion rotation) {
        Transform primary = selectedObject.transform;
        if (s_hasLastHit && !s_placementFrozen) {
            Vector3 position = s_lastHitPoint + s_lastHitNormal * SurfaceOffset;
            if (EditoolsSettings.Current.snapUsePivotMode)
                position -= rotation * s_localCenterOffset;
            primary.SetPositionAndRotation(position, rotation);
        } else {
            primary.rotation = rotation;
        }
        EditorUtility.SetDirty(selectedObject);
        ApplyFollowers();
    }

    private static void UpdateObjectPosition(Vector2 mousePosition) {
        if (!isSnapping || selectedObject == null)
            return;

        Ray ray = HandleUtility.GUIPointToWorldRay(mousePosition);

        float closestDistance = float.MaxValue;
        Vector3 closestHitPoint = Vector3.zero;
        Vector3 closestHitNormal = Vector3.up;
        bool foundHit = false;

        for (int i = 0; i < s_snapMeshes.Count; i++) {
            var entry = s_snapMeshes[i];
            if (entry.transform == null) continue;

            if (RaycastMesh(ray, entry, out Vector3 hitPoint, out Vector3 hitNormal, out float hitDistance)) {
                if (hitDistance < closestDistance) {
                    closestDistance = hitDistance;
                    closestHitPoint = hitPoint;
                    closestHitNormal = hitNormal;
                    foundHit = true;
                    lastHitSurfaceObject = entry.transform.gameObject;
                }
            }
        }

        if (foundHit) {
            s_hasLastHit    = true;
            s_lastHitPoint  = closestHitPoint;
            s_lastHitNormal = closestHitNormal;
            ApplyPlacement();
        }
    }

    // Last surface hit from the most recent cursor move, cached so the overlay can
    // re-apply the placement when Align Z / Surface Offset / Flip Axis change without
    // waiting for the next mouse move.
    private static bool    s_hasLastHit;
    private static Vector3 s_lastHitPoint;
    private static Vector3 s_lastHitNormal;

    /// <summary>
    /// Position and orient the snapped object on the last hit surface using the current
    /// Align Z / Surface Offset / Flip Axis settings. Position is pushed off the surface
    /// along the true outward normal; Flip Axis only inverts which way the aligned axis
    /// points, never the offset direction.
    /// </summary>
    private static void ApplyPlacement() {
        if (!isSnapping || selectedObject == null || !s_hasLastHit || s_placementFrozen || s_rotationControl != 0)
            return;

        Vector3 normal = s_lastHitNormal;

        // Align one axis to the surface normal; the other in-plane axis takes a stable
        // tangent so the object doesn't spin as the cursor moves. Near-level surfaces have
        // no usable uphill direction, so world forward/back is the reference there.
        float upDot = Vector3.Dot(normal, Vector3.up);
        Vector3 tangentReference;
        if (upDot > 0.99f)
            tangentReference = Vector3.forward;     // nearly horizontal, facing up
        else if (upDot < -0.99f)
            tangentReference = Vector3.back;        // nearly horizontal, facing down
        else
            tangentReference = Vector3.up;

        // LookRotation keeps its forward argument exact, so the tangent has to be
        // perpendicular to the normal or the aligned axis tilts away from it.
        Vector3 tangent = Vector3.ProjectOnPlane(tangentReference, normal).normalized;

        // Flip Axis points the aligned axis into the surface instead of out of it.
        Vector3 alignNormal = FlipAxis ? -normal : normal;

        // AlignZToSurface points Z+ (forward) at the aligned normal; otherwise the
        // default points Y+ (up) at it. LookRotation's args are (forward, up).
        Quaternion rotation = AlignZToSurface
            ? Quaternion.LookRotation(alignNormal, tangent)
            : Quaternion.LookRotation(tangent, alignNormal);
        ApplyPose(rotation);
    }

    /// <summary>
    /// Re-apply the current placement and repaint. Called by the scene-view overlay
    /// after the user changes a setting mid-snap so the object updates immediately
    /// without needing a mouse move.
    /// </summary>
    internal static void ReapplyPlacement() {
        ApplyPlacement();
        SceneView.RepaintAll();
    }

    private static void ExitSnapMode(bool confirm) {
        if (confirm && !s_placementFrozen && lastHitSurfaceObject != null)
            Debug.Log($"[SnapToSurface] Aligned to surface: {lastHitSurfaceObject.name}");

        if (!confirm && selectedObject != null) {
            // Revert through Unity's undo stack rather than restoring the transform
            // by hand. The snap entry (or, on the BeginSnap/greybox path, the caller's
            // RegisterCreatedObjectUndo) is the top group, so PerformUndo rolls back
            // exactly the snap and removes only that record — the object's earlier
            // undo history is left intact, and a no-op snap reverts cleanly.
            Undo.PerformUndo();
        }

        CleanupSnapMode();
    }

    private static void CleanupSnapMode() {
        if (s_rotationControl != 0 && GUIUtility.hotControl == s_rotationControl)
            GUIUtility.hotControl = 0;
        s_rotationControl = 0;
        isSnapping = false;
        s_placementFrozen = false;
        s_suppressModifierCancel = false;
        Tools.pivotModeChanged -= UpdateSnapOffset;
        SceneView.duringSceneGui -= OnSceneGUI;
        ignoredObjects.Clear();
        s_followers.Clear();
        ReleaseSnapMeshCache();
        selectedObject = null;
        lastHitSurfaceObject = null;
        s_hasLastHit = false;
        SnapModeChanged?.Invoke();
        SceneView.RepaintAll();
    }

    private static bool RaycastMesh(Ray ray, SnapMeshEntry entry, out Vector3 hitPoint, out Vector3 hitNormal, out float hitDistance) {
        hitPoint = Vector3.zero;
        hitNormal = Vector3.up;
        hitDistance = float.MaxValue;

        // Broad phase: skip the whole mesh if the ray never crosses its world-space
        // bounding box. The cursor ray only touches a handful of objects' boxes, so this
        // turns an all-triangles-in-scene test into just the meshes under the cursor.
        if (!entry.worldBounds.IntersectRay(ray))
            return false;

        var vertices  = entry.vertices;
        var triangles = entry.triangles;

        // Intersect in the mesh's local space: transform the ray once with the cached
        // inverse matrix instead of transforming every vertex to world space each frame.
        // Ray's constructor normalizes the direction, so closestT and the hit point below
        // are taken from localRay's own origin/direction to stay self-consistent.
        Vector3 localOrigin = entry.worldToLocal.MultiplyPoint3x4(ray.origin);
        Vector3 localDir     = entry.worldToLocal.MultiplyVector(ray.direction);
        Ray localRay = new Ray(localOrigin, localDir);

        // Backface culling happens in authored local space, which always matches what's
        // rendered: Unity reverses cull mode for negative-determinant (mirrored)
        // renderers, so the visible side of a triangle is its authored front face
        // regardless of the transform.
        float closestT = float.MaxValue;
        bool hitFound = false;
        int closestTriIndex = 0;

        int triCount = triangles.Count;
        for (int i = 0; i < triCount; i += 3) {
            Vector3 v0 = vertices[triangles[i]];
            Vector3 v1 = vertices[triangles[i + 1]];
            Vector3 v2 = vertices[triangles[i + 2]];

            if (RayIntersectsTriangle(localRay, v0, v1, v2, out float t)) {
                if (t < closestT) {
                    closestT = t;
                    hitFound = true;
                    closestTriIndex = i;
                }
            }
        }

        if (hitFound) {
            // Only the winning triangle is mapped to world space — three points, not
            // the whole mesh.
            Vector3 v0 = entry.localToWorld.MultiplyPoint3x4(vertices[triangles[closestTriIndex]]);
            Vector3 v1 = entry.localToWorld.MultiplyPoint3x4(vertices[triangles[closestTriIndex + 1]]);
            Vector3 v2 = entry.localToWorld.MultiplyPoint3x4(vertices[triangles[closestTriIndex + 2]]);

            hitPoint = entry.localToWorld.MultiplyPoint3x4(localRay.origin + localRay.direction * closestT);
            // World-space distance so the caller can compare hits across meshes on the
            // same scale — local t is in scaled-ray units and isn't comparable between
            // objects with different transforms.
            hitDistance = Vector3.Distance(ray.origin, hitPoint);

            // Use the hit triangle's true geometric normal rather than interpolating
            // stored vertex normals. Vertex normals reflect shading intent (smooth/flat)
            // and on deformed meshes — e.g. greybox faces with moved edges — they don't
            // match the actual surface orientation. For snapping we always want the real
            // angle of the triangle we hit.
            hitNormal = Vector3.Cross(v1 - v0, v2 - v0).normalized;

            // Mirrored transforms reverse world-space winding, so the raw cross product
            // points into the surface the artist sees — flip it back outward.
            if (entry.localToWorld.determinant < 0f)
                hitNormal = -hitNormal;
        }

        return hitFound;
    }

    private static bool RayIntersectsTriangle(Ray ray, Vector3 v0, Vector3 v1, Vector3 v2, out float t) {
        t = 0;

        // Möller–Trumbore intersection algorithm
        Vector3 edge1 = v1 - v0;
        Vector3 edge2 = v2 - v0;
        Vector3 h = Vector3.Cross(ray.direction, edge2);
        float a = Vector3.Dot(edge1, h);

        // Reject backfaces (a < 0) and parallel rays (a ≈ 0)
        if (a < 0.00001f)
            return false;

        float f = 1.0f / a;
        Vector3 s = ray.origin - v0;
        float u = f * Vector3.Dot(s, h);

        if (u < 0.0f || u > 1.0f)
            return false;

        Vector3 q = Vector3.Cross(s, edge1);
        float v = f * Vector3.Dot(ray.direction, q);

        if (v < 0.0f || u + v > 1.0f)
            return false;

        t = f * Vector3.Dot(edge2, q);

        if (t > 0.00001f) {
            return true;
        }

        return false;
    }

    private static Vector3 GetBarycentricCoordinates(Vector3 p, Vector3 a, Vector3 b, Vector3 c) {
        Vector3 v0 = b - a;
        Vector3 v1 = c - a;
        Vector3 v2 = p - a;

        float d00 = Vector3.Dot(v0, v0);
        float d01 = Vector3.Dot(v0, v1);
        float d11 = Vector3.Dot(v1, v1);
        float d20 = Vector3.Dot(v2, v0);
        float d21 = Vector3.Dot(v2, v1);

        float denom = d00 * d11 - d01 * d01;
        float v = (d11 * d20 - d01 * d21) / denom;
        float w = (d00 * d21 - d01 * d20) / denom;
        float u = 1.0f - v - w;

        return new Vector3(u, v, w);
    }
}

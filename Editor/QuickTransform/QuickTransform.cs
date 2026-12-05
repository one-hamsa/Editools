using System.Collections.Generic;
using UnityEditor;
using UnityEditor.EditorTools;
using UnityEngine;

/// <summary>
/// Quick Transform: hold W/E/R + drag anywhere in the Scene View to
/// move/rotate/scale selected objects without grabbing a gizmo handle.
/// Standard tool switching (tap W/E/R) still works normally.
/// When the tool before the key press was not Move, Rotate or Scale (View, Rect, Transform,
/// Grey Primitive Edit Mode, a custom tool), releasing the key after a quick transform
/// returns to that tool.
///
/// While any mode key is held, a wireframe bounding box wraps the selection
/// (including all child MeshRenderers and SkinnedMeshRenderers).
/// The box follows the tool handle rotation toggle (Local / Global): in Local it is fitted to
/// the objects' own axes, in Global it is the smallest box on the world axes, and the face and
/// edge axes the controls work on are then the world axes.
/// Hover state and mouse button determine behavior:
///
/// W = Move
///   LMB outside box  → world XZ plane movement (gizmo preview)
///   LMB face         → movement locked to that face's plane
///   RMB face         → movement locked along face normal (push/pull)
///
/// E = Rotate
///   LMB outside box  → rotate around world Y axis, pivot = bounds center (gizmo preview)
///   LMB face         → rotate around face normal, pivot = face center
///   LMB edge         → rotate around edge direction, pivot = grab point on edge
///   Ctrl held        → snap to 15° increments
///
/// R = Scale
///   LMB anywhere     → single-axis scale along the hovered face's normal
///                       (quadrant picks nearest side face when outside box)
///                       Anchor = opposite face, stays fixed
///   RMB face         → uniform scale from opposite face center (all axes)
///   RMB outside box  → uniform scale from selection pivot (all axes)
///   Alt held         → symmetrical: scale around the bounds center, so the opposite
///                       face moves the same distance the other way
///   Alt + Shift      → symmetrical on both horizontal axes: an X or Z face drag scales
///                       X and Z by the same factor
///
/// Modifiers:
///   Shift + W/E      → duplicate selection, then transform the copies
///                       (not in Scale, where Shift belongs to Alt + Shift)
///   Leaving the Scene View window during a drag commits the operation
///
/// Quick Transform's controls come before Grey Primitive Edit Mode's: while a mode key is held or an
/// operation runs, Edit Mode hovers and starts nothing, and Quick Transform's gizmos are drawn over its.
/// While Edit Mode has faces, edges, corners or spline vertices selected, the box wraps those
/// sub-objects and the controls act on them instead of the objects (QuickTransformSubObjects.cs).
///
/// Toggle on/off via the Editools toolbar button.
/// Configure per-project via a QuickTransformConfig ScriptableObject asset.
/// </summary>
static partial class QuickTransform
{
    // ─── Enums ──────────────────────────────────────────────────

    enum Mode { None, Move, Rotate, Scale }
    enum Phase { Idle, Ready, Dragging }
    enum HoverKind { None, AllSideFaces, Face, Edge }

    // ─── Public API / Settings (EditoolsSettings-backed) ──────────

    internal static bool Enabled => EditoolsSettings.Current.quickTransformEnabled;
    internal static float EdgeHoverPx => EditoolsSettings.Current.quickTransformEdgeHoverPx;
    internal static float CircleRadius => EditoolsSettings.Current.quickTransformCircleRadius;
    internal static bool LinearRotation => EditoolsSettings.Current.quickTransformLinearRotation;
    internal static float LinearRotSensitivity => EditoolsSettings.Current.quickTransformLinearRotSensitivity;
    internal static float RotSnapAngle => EditoolsSettings.Current.quickTransformRotSnapAngle;
    internal static bool ShowTooltips => EditoolsSettings.Current.quickTransformShowTooltips;

    static bool s_subscribed;

    /// <summary>Hooks the Scene View while enabled and the overlay is active; unhooks and resets otherwise.</summary>
    internal static void Sync()
    {
        bool wanted = EditoolsOverlay.IsActive && Enabled;
        if (wanted == s_subscribed) return;
        s_subscribed = wanted;

        if (wanted)
        {
            SceneView.duringSceneGui += OnSceneGUI;
            Undo.undoRedoPerformed += OnUndoRedo;
        }
        else
        {
            SceneView.duringSceneGui -= OnSceneGUI;
            Undo.undoRedoPerformed -= OnUndoRedo;
            wHeld = eHeld = rHeld = rmbHeld = false;
            restoreToolOnRelease = false;
            if (phase != Phase.Idle) { GUIUtility.hotControl = 0; ResetState(); }
            Tools.hidden = false;
        }
    }

    // ─── Config (legacy ScriptableObject, still used for UpAxis) ─

    static QuickTransformConfig config;
    static double configRetryTime;

    static QuickTransformConfig GetConfig()
    {
        if (config != null) return config;
        if (EditorApplication.timeSinceStartup < configRetryTime) return null;
        configRetryTime = EditorApplication.timeSinceStartup + 1.0;

        string[] guids = AssetDatabase.FindAssets("t:QuickTransformConfig");
        if (guids.Length > 0)
        {
            string path = AssetDatabase.GUIDToAssetPath(guids[0]);
            config = AssetDatabase.LoadAssetAtPath<QuickTransformConfig>(path);
        }
        return config;
    }

    static Vector3 UpAxis
    {
        get
        {
            var cfg = GetConfig();
            return cfg != null ? cfg.upAxis.normalized : Vector3.up;
        }
    }

    // ─── State ──────────────────────────────────────────────────

    static Mode  activeMode;
    static Phase phase;

    // Key tracking
    static bool wHeld, eHeld, rHeld;

    /// <summary>True while W, E or R is held, i.e. Scene View clicks belong to Quick Transform.</summary>
    internal static bool ModeKeyHeld => wHeld || eHeld || rHeld;

    /// <summary>
    /// True while Quick Transform's controls take the Scene View cursor: a mode key is held or an
    /// operation is under way. Other Scene View tools (Grey Primitive Edit Mode) hover and start nothing then.
    /// </summary>
    internal static bool OwnsInput => ModeKeyHeld || phase != Phase.Idle;

    /// <summary>
    /// Moves Quick Transform's Scene View hook behind every hook added so far, so its gizmos are drawn
    /// over theirs. A tool whose gizmos Quick Transform's must cover calls this after adding its own hook.
    /// </summary>
    internal static void DrawOverEarlierHooks()
    {
        if (!s_subscribed) return;
        SceneView.duringSceneGui -= OnSceneGUI;
        SceneView.duringSceneGui += OnSceneGUI;
    }
    static bool rmbHeld;
    static double modeKeyDownTime;   // EditorApplication.timeSinceStartup when mode key first pressed
    static Mode suppressKeyUpFor;

    // Tool to return to after a quick transform. Unity's W/E/R shortcut switches the tool
    // before Quick Transform sees the key, so it is recorded while no mode key is held.
    static Tool       toolBeforeModeKey = Tool.Move;
    static System.Type customToolBeforeModeKey;
    static bool       restoreToolOnRelease;

    // Drag data
    static Vector2      mousePressPos;
    static Transform[]  dragTargets;
    static Vector3[]    startPositions;
    static Quaternion[] startRotations;
    static Vector3[]    startScales;
    static Vector3      selectionPivot;
    static int          dragButton;         // 0=LMB, 1=RMB

    // ─── Shared Bounding Box ────────────────────────────────────
    //
    // Tool handle rotation Local:
    //   OBB for single object (axes = object's right/up/forward).
    //   OBB for multi-select (axes = whichever target rotation, or world,
    //   yields the smallest box around the selection).
    // Tool handle rotation Global: box on the world axes.
    // Face index: axisIdx = face/2, sign = (face%2==0) ? +1 : -1
    //   0:+axes[0]  1:-axes[0]  2:+axes[1]  3:-axes[1]  4:+axes[2]  5:-axes[2]

    static Vector3   boundsCenter;
    static Vector3[] boundsAxes;        // [3] world-space axes
    static float[]   boundsExtents;     // [3] half-extents
    static bool      worldAlignedBounds; // tool handle rotation was Global when the preview or operation began

    // Hover result — updated in Idle, locked on click
    static HoverKind hoveredKind, lockedKind;
    static int       hoveredIndex, lockedIndex;   // face 0-5 or edge 0-11

    // ─── Move State ─────────────────────────────────────────────

    static Vector3 moveHitStart;        // plane hit at start
    static Vector3 movePlaneNormal;     // plane normal (face normal for face hover, UpAxis for outside)
    static Vector3 movePlanePoint;      // point on the plane (face center for face hover, pivot for outside)
    static bool    moveAlongNormal;     // true when RMB drag = move along face normal
    static float   moveNormalStartDist; // starting projection distance for normal-locked move

    // ─── Rotate State ───────────────────────────────────────────

    static Vector3 rotateAxis;              // world-space rotation axis
    static Vector3 rotatePivot;             // world-space pivot point
    static float   rotateAccumAngle;        // accumulated rotation (screen-space deg)
    static float   rotatePrevScreenAngle;   // previous frame's screen angle (for incremental delta)
    static Vector3 rotateStartDir;          // initial direction on rotation plane (for gizmo line)
    static Vector2 rotateLinearStartPos;    // screen pos when dragging started (for linear mode)
    static float   rotateLinearSign;        // precomputed sign for linear mode (mouse-right → rotation direction)

    // ─── Scale State ────────────────────────────────────────────

    static Vector3 scaleAnchorWorld;
    static Vector3 scaleNormalWorld;
    static float   scaleStartFaceDist;
    static float   scaleStartMouseDist;
    static bool    scaleUniform;                // RMB = uniform scale
    static float   scaleUniformStartScreenDist; // starting screen-space distance from anchor to mouse
    static Vector2 scaleUniformStartMouse;      // mouse position scaleUniformStartScreenDist was measured from
    static Vector3 scaleCenterWorld;            // bounds center at press; anchor of a symmetrical (Alt) scale
    static Vector3 scaleSecondNormalWorld;      // other horizontal bounds axis of an X/Z face drag; zero for a Y face
    static bool    scaleBothHorizontal;         // the last scale event also scaled along scaleSecondNormalWorld

    // ─── Undo ─────────────────────────────────────────────────

    static int undoGroup;

    // ─── Duplicate ──────────────────────────────────────────────

    static bool shiftHeldOnPress;
    static bool didDuplicate;

    // ─── Constants ──────────────────────────────────────────────

    const float DragThresholdPx  = 3f;
    const float MinBoundsExtent  = 0.05f;
    const double ModeKeyDelaySec = 0.1;   // delay before showing bounding box preview

    // ─── Cursor Warp (Windows) ──────────────────────────────────

#if UNITY_EDITOR_WIN
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    struct POINT { public int X, Y; }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern bool GetCursorPos(out POINT lpPoint);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern bool SetCursorPos(int X, int Y);

    /// <summary>
    /// Warps the OS cursor by the delta between two GUI-space points.
    /// Using a delta avoids DPI-scaling and window-offset conversion issues.
    /// </summary>
    static void WarpCursorDelta(Vector2 fromGUI, Vector2 toGUI)
    {
        GetCursorPos(out POINT pt);
        Vector2 delta = toGUI - fromGUI;
        SetCursorPos(pt.X + Mathf.RoundToInt(delta.x), pt.Y + Mathf.RoundToInt(delta.y));
    }
#endif

    static void OnUndoRedo()
    {
        // When undo/redo fires mid-operation, our cached state (startPositions,
        // startRotations, etc.) becomes stale.  Reset to Idle so we don't apply
        // transforms from an invalidated snapshot.
        if (phase != Phase.Idle)
        {
            GUIUtility.hotControl = 0;
            ResetState();
        }
    }

    // ─── Main Loop ──────────────────────────────────────────────

    static void OnSceneGUI(SceneView sv)
    {
        Event e = Event.current;
        Transform[] selected = Selection.transforms;
        if (HasDrivenTransform(selected) || HasDrivenTransform(dragTargets))
        {
            wHeld = eHeld = rHeld = rmbHeld = false;
            suppressKeyUpFor = Mode.None;
            if (phase != Phase.Idle) GUIUtility.hotControl = 0;
            ResetState();
            return;
        }

        if (e.type == EventType.MouseLeaveWindow)
        {
            wHeld = eHeld = rHeld = false;
            rmbHeld = false;
            if (phase == Phase.Dragging)
            {
                // Commit the drag — treat leaving the window as a normal release
                CaptureDragForUndo();
                if (s_subObjects) GPEdit.FinishSubSelectionTransform();
                Undo.FlushUndoRecordObjects();
                Undo.CollapseUndoOperations(undoGroup);
                GUIUtility.hotControl = 0;
                suppressKeyUpFor = activeMode;
                ResetState();
            }
            else if (phase != Phase.Idle)
            {
                GUIUtility.hotControl = 0;
                ResetState();
            }
            return;
        }

        UpdateKeyTracking(e);

        // Early-out if disabled via toolbar toggle or overlay hidden
        if (!EditoolsOverlay.IsActive || !Enabled)
        {
            wHeld = eHeld = rHeld = false;
            if (phase != Phase.Idle) { GUIUtility.hotControl = 0; ResetState(); }
            Tools.hidden = false;
            return;
        }

        UpdateToolBeforeModeKey(e);

        if (suppressKeyUpFor != Mode.None && e.type == EventType.KeyUp)
        {
            bool suppress = (suppressKeyUpFor == Mode.Move    && e.keyCode == KeyCode.W)
                         || (suppressKeyUpFor == Mode.Rotate  && e.keyCode == KeyCode.E)
                         || (suppressKeyUpFor == Mode.Scale   && e.keyCode == KeyCode.R);
            // Clear our flag, but do NOT consume the KeyUp — Unity needs it to update its
            // own internal keystate (otherwise scene-view RMB nav thinks the key is still
            // held and the camera flies in that direction next time RMB is pressed).
            if (suppress) { suppressKeyUpFor = Mode.None; return; }
        }

        if (selected == null || selected.Length == 0)
        {
            if (phase != Phase.Idle) { GUIUtility.hotControl = 0; ResetState(); }
            Tools.hidden = false;
            return;
        }

        Mode heldMode = GetHeldMode();

        // Decided while idle; an operation keeps the targets and the box alignment it started with.
        if (phase == Phase.Idle)
        {
            s_subObjects = heldMode != Mode.None && GPEdit.HasSubSelectionPoints();
            worldAlignedBounds = Tools.pivotRotation == PivotRotation.Global;
        }

        // Hide Unity's built-in gizmo when QuickTransform is active
        Tools.hidden = heldMode != Mode.None || phase != Phase.Idle;

        // While any QT mode key is held, claim default mouse-event handling so the scene-view's
        // RMB camera fly-through doesn't activate underneath us. Modes that don't act on RMB
        // still need to swallow it so the user doesn't lose the camera.
        if (heldMode != Mode.None || phase != Phase.Idle)
        {
            int blockerId = GUIUtility.GetControlID(FocusType.Passive);
            HandleUtility.AddDefaultControl(blockerId);
        }

        switch (phase)
        {
            case Phase.Idle:    HandleIdle(e, sv, selected, heldMode); break;
            case Phase.Ready:   HandleReady(e, sv);                    break;
            case Phase.Dragging: HandleDragging(e, sv);                break;
        }

        // ── Bounding box preview while any mode key is held in Idle ──
        bool showPreview = heldMode != Mode.None && phase == Phase.Idle
            && (EditorApplication.timeSinceStartup - modeKeyDownTime) >= ModeKeyDelaySec;
        if (showPreview)
        {
            ComputeBounds(selected);
            DetectHover(sv, e.mousePosition, heldMode);
            if (e.type == EventType.Repaint)
            {
                DrawBoundsBox(hoveredKind, hoveredIndex, heldMode);

                if (hoveredKind == HoverKind.AllSideFaces)
                {
                    if (heldMode == Mode.Move)        DrawWorldMoveGizmo(boundsCenter);
                    else if (heldMode == Mode.Rotate)  DrawWorldRotateGizmo(boundsCenter);
                }
            }
            if (e.type == EventType.MouseMove)
                sv.Repaint();
        }

        // ── Tooltip overlay ──
        Mode tooltipMode = heldMode != Mode.None ? heldMode : activeMode;
        if (tooltipMode != Mode.None && e.type == EventType.Repaint)
            DrawTooltipOverlay(sv, tooltipMode);

        if (heldMode != Mode.None || phase != Phase.Idle)
        {
            EditorGUIUtility.AddCursorRect(
                new Rect(0, 0, sv.position.width, sv.position.height),
                MouseCursor.Pan);
        }
    }

    // ─── Key Tracking ───────────────────────────────────────────

    static void UpdateKeyTracking(Event e)
    {
        // Track RMB state. Mode keys pressed BEFORE RMB stay held so
        // W+RMB on a face can trigger normal-axis movement.  New mode keys
        // pressed WHILE RMB is held are still suppressed by the !rmbHeld
        // check in the KeyDown handler below (WASD navigation case).
        if (e.type == EventType.MouseDown && e.button == 1)
            rmbHeld = true;
        if (e.type == EventType.MouseUp && e.button == 1)
            rmbHeld = false;
        // Recovery: Unity only fires MouseMove when NO mouse buttons are held.
        // If we ever miss a MouseUp (RMB released over another window, focus loss, etc.)
        // the next MouseMove proves RMB is physically up — clear the stuck flag.
        if (e.type == EventType.MouseMove)
            rmbHeld = false;

        if (e.type == EventType.KeyDown && !e.alt && !e.control && !rmbHeld)
        {
            bool anyPrev = wHeld || eHeld || rHeld;
            if (e.keyCode == KeyCode.W) wHeld = true;
            if (e.keyCode == KeyCode.E) eHeld = true;
            if (e.keyCode == KeyCode.R) rHeld = true;
            // Record timestamp when we first enter a mode key hold
            if (!anyPrev && (wHeld || eHeld || rHeld))
                modeKeyDownTime = EditorApplication.timeSinceStartup;
        }
        if (e.type == EventType.KeyUp)
        {
            if (e.keyCode == KeyCode.W) wHeld = false;
            if (e.keyCode == KeyCode.E) eHeld = false;
            if (e.keyCode == KeyCode.R) rHeld = false;
        }
    }

    /// <summary>
    /// Records the active tool while no mode key is held, and switches back to it once the
    /// key is released after a quick transform started from a tool other than Move, Rotate or Scale.
    /// </summary>
    static void UpdateToolBeforeModeKey(Event e)
    {
        if (ModeKeyHeld || phase != Phase.Idle) return;

        if (restoreToolOnRelease)
        {
            restoreToolOnRelease = false;
            if (toolBeforeModeKey == Tool.Custom) ToolManager.SetActiveTool(customToolBeforeModeKey);
            else Tools.current = toolBeforeModeKey;
            return;
        }

        // Layout also runs for the mode-key KeyDown itself, after Unity has already switched the tool.
        if (e.type != EventType.Repaint && e.type != EventType.MouseMove) return;
        toolBeforeModeKey = Tools.current;
        customToolBeforeModeKey = toolBeforeModeKey == Tool.Custom ? ToolManager.activeToolType : null;
    }

    static bool IsMoveRotateScaleTool(Tool tool) => tool == Tool.Move || tool == Tool.Rotate || tool == Tool.Scale;

    static Mode GetHeldMode()
    {
        if (wHeld) return Mode.Move;
        if (eHeld) return Mode.Rotate;
        if (rHeld) return Mode.Scale;
        return Mode.None;
    }

    // ─── Phase: Idle ────────────────────────────────────────────

    static void HandleIdle(Event e, SceneView sv, Transform[] selected, Mode heldMode)
    {
        if (heldMode == Mode.None) return;

        if (e.type != EventType.MouseDown) return;
        if (e.button != 0 && e.button != 1 && e.button != 2) return;

        // MMB: consume to block scene-nav, but take no action.
        if (e.button == 2) { e.Use(); return; }

        // RMB is used for face-normal movement (Move) and uniform scaling (Scale).
        // For other modes (Rotate), consume the RMB MouseDown so Unity's scene-view
        // camera fly-through doesn't engage while a QT key is held.
        if (e.button == 1 && heldMode != Mode.Move && heldMode != Mode.Scale)
        {
            e.Use();
            return;
        }

        activeMode = heldMode;
        if (s_subObjects) BeginSubObjectDrag();
        else
        {
            dragTargets = selected;
            SnapshotTransforms();
            selectionPivot = ComputePivot();
        }

        // Lock hover result
        ComputeBounds(dragTargets);
        DetectHover(sv, e.mousePosition, activeMode);
        lockedKind  = hoveredKind;
        lockedIndex = hoveredIndex;

        // RMB drag requires a face to lock onto — except Scale which allows outside-box
        if (e.button == 1 && lockedKind != HoverKind.Face)
        {
            if (heldMode != Mode.Scale)
            {
                activeMode = Mode.None;
                dragTargets = null;
                startPositions = null;
                startRotations = null;
                startScales = null;
                GPEdit.EndSubSelectionTransform();
                return;
            }
        }

        // For Scale RMB, determine if mouse is actually on a face or outside the box
        if (e.button == 1 && heldMode == Mode.Scale && lockedKind == HoverKind.Face)
        {
            // DetectScaleHover always returns Face via quadrant — check if truly inside a face
            if (CheckYFaceHover(sv, e.mousePosition) < 0
                && CheckYFaceProximity(sv, e.mousePosition) < 0
                && CheckSideFaceHover(sv, e.mousePosition) < 0)
            {
                lockedKind = HoverKind.AllSideFaces; // outside box
            }
        }

        restoreToolOnRelease = !IsMoveRotateScaleTool(toolBeforeModeKey);
        dragButton = e.button;
        moveAlongNormal = e.button == 0 && lockedKind == HoverKind.Face && heldMode == Mode.Move;
        scaleUniform    = e.button == 1 && heldMode == Mode.Scale;
        phase = Phase.Ready;
        mousePressPos = e.mousePosition;
        shiftHeldOnPress = e.shift;
        didDuplicate = false;

        // Mode-specific init
        switch (activeMode)
        {
            case Mode.Move:   InitMove(sv, e.mousePosition);   break;
            case Mode.Rotate: InitRotate(sv, e.mousePosition); break;
            case Mode.Scale:  InitScale(sv, e.mousePosition);  break;
        }

        int id = GUIUtility.GetControlID(FocusType.Passive);
        HandleUtility.AddDefaultControl(id);
        GUIUtility.hotControl = id;
        e.Use();
    }

    // ─── Mode Init ──────────────────────────────────────────────

    static void InitMove(SceneView sv, Vector2 mousePos)
    {
        if (lockedKind == HoverKind.Face)
        {
            movePlaneNormal = GetFaceNormal(lockedIndex);
            movePlanePoint  = GetFaceCenter(lockedIndex);
        }
        else
        {
            movePlaneNormal = UpAxis;
            movePlanePoint  = selectionPivot;
        }

        if (moveAlongNormal)
        {
            // RMB face drag → movement locked along face normal (ray-to-line projection)
            Ray mouseRay = HandleUtility.GUIPointToWorldRay(mousePos);
            moveNormalStartDist = ProjectRayOntoLine(mouseRay, movePlanePoint, movePlaneNormal);
        }
        else
        {
            RaycastPlane(mousePos, movePlanePoint, movePlaneNormal, out moveHitStart);
        }
    }

    static void InitRotate(SceneView sv, Vector2 mousePos)
    {
        if (lockedKind == HoverKind.Face)
        {
            rotateAxis  = GetFaceNormal(lockedIndex);
            rotatePivot = GetFaceCenter(lockedIndex);
        }
        else if (lockedKind == HoverKind.Edge)
        {
            rotateAxis = GetEdgeDirection(lockedIndex);
            Vector3[] corners = GetBoxCorners();
            int[] ec = EdgeCornerIndices[lockedIndex];
            rotatePivot = ClosestPointOnSegmentToScreenPos(corners[ec[0]], corners[ec[1]], mousePos);

            // Warp cursor to the rotation circle edge, pointing outward from object center.
            // This replaces sensitivity-based slowdown — the cursor starts at the circle
            // perimeter so full 1:1 rotation feels natural from any edge.
            float worldRadius = HandleUtility.GetHandleSize(rotatePivot) * CircleRadius;
            Vector3 outward = rotatePivot - boundsCenter;
            outward -= Vector3.Dot(outward, rotateAxis) * rotateAxis; // project onto rotation plane
            if (outward.sqrMagnitude < 0.0001f)
                outward = Vector3.Cross(rotateAxis, sv.camera.transform.right);
            outward.Normalize();

            Vector3 warpWorld = rotatePivot + outward * worldRadius;
            Vector2 warpGUI = HandleUtility.WorldToGUIPoint(warpWorld);
#if UNITY_EDITOR_WIN
            WarpCursorDelta(mousePos, warpGUI);
            mousePos = warpGUI;
            mousePressPos = warpGUI;
#endif
        }
        else // AllSideFaces or None → world Y
        {
            rotateAxis  = UpAxis;
            rotatePivot = selectionPivot;
        }
        rotateAccumAngle = 0f;
        rotatePrevScreenAngle = ScreenAngleFrom(mousePos, rotatePivot);

        // Initial direction on the rotation plane (for gizmo line)
        Ray initRay = HandleUtility.GUIPointToWorldRay(mousePos);
        Plane initPlane = new Plane(rotateAxis, rotatePivot);
        if (initPlane.Raycast(initRay, out float initEnter))
            rotateStartDir = (initRay.GetPoint(initEnter) - rotatePivot).normalized;
        else
            rotateStartDir = Vector3.Cross(rotateAxis, Vector3.up).normalized;

        // Precompute linear-mode sign: determine which screen-X direction
        // corresponds to a positive rotation so mouse-right always maps to
        // a visually consistent rotation regardless of axis orientation.
        {
            Vector3 testOffset = rotateStartDir * 0.001f;
            Quaternion testRot = Quaternion.AngleAxis(1f, rotateAxis);
            Vector2 sBefore = HandleUtility.WorldToGUIPoint(rotatePivot + testOffset);
            Vector2 sAfter  = HandleUtility.WorldToGUIPoint(rotatePivot + testRot * testOffset);
            rotateLinearSign = (sAfter.x - sBefore.x) >= 0f ? 1f : -1f;
        }
    }

    static void InitScale(SceneView sv, Vector2 mousePos)
    {
        scaleCenterWorld = boundsCenter;
        scaleUniformStartMouse = mousePos;
        if (scaleUniform)
        {
            // RMB uniform scale — anchor is opposite face center (on face) or selection pivot (outside)
            if (lockedKind == HoverKind.Face)
                scaleAnchorWorld = GetFaceCenter(lockedIndex ^ 1); // opposite face
            else
                scaleAnchorWorld = selectionPivot;

            Vector2 anchorScreen = HandleUtility.WorldToGUIPoint(scaleAnchorWorld);
            scaleUniformStartScreenDist = Mathf.Max(Vector2.Distance(mousePos, anchorScreen), 1f);
            return;
        }

        // LMB single-axis scale — lockedIndex is the face index (always Face kind)
        int face = lockedIndex;
        int axisIdx = face / 2;
        float sign = (face % 2 == 0) ? 1f : -1f;

        // Sub-objects are measured from the points themselves, so points that share a plane across the
        // axis stay on it at any factor.
        float extent = s_subObjects ? s_subObjectExtents[axisIdx] : boundsExtents[axisIdx];

        scaleNormalWorld = boundsAxes[axisIdx] * sign;
        scaleSecondNormalWorld = axisIdx == 1 ? Vector3.zero : boundsAxes[2 - axisIdx];
        Vector3 faceCenter = boundsCenter + scaleNormalWorld * extent;
        scaleAnchorWorld   = boundsCenter - scaleNormalWorld * extent;

        scaleStartFaceDist = Vector3.Dot(faceCenter - scaleAnchorWorld, scaleNormalWorld);

        Ray mouseRay = HandleUtility.GUIPointToWorldRay(mousePos);
        scaleStartMouseDist = ProjectRayOntoLine(mouseRay, scaleAnchorWorld, scaleNormalWorld);
    }

    // ─── Phase: Ready ───────────────────────────────────────────

    static void HandleReady(Event e, SceneView sv)
    {
        if (ModeKeyReleased())
        {
            GUIUtility.hotControl = 0;
            ResetState();
            return;
        }

        if (e.type == EventType.MouseUp && e.button == dragButton)
        {
            GUIUtility.hotControl = 0;
            ResetState();
            e.Use();
            return;
        }

        if (e.type == EventType.MouseDrag && e.button == dragButton)
        {
            if (Vector2.Distance(e.mousePosition, mousePressPos) >= DragThresholdPx)
            {
                Undo.IncrementCurrentGroup();
                undoGroup = Undo.GetCurrentGroup();

                // Scale never duplicates: Shift is its second-axis modifier (Alt + Shift).
                // Sub-objects are never duplicated.
                if (shiftHeldOnPress && !didDuplicate && activeMode != Mode.Scale && !s_subObjects)
                    DuplicateAndSwapTargets();

                // The snapshot is taken at drag release via CaptureDragForUndo so Unity records
                // the entire drag as a single pre→post diff. Registering here would only capture
                // the first frame's delta.
                Undo.SetCurrentGroupName(GetUndoName());

                phase = Phase.Dragging;

                // Re-sync references to current cursor position.
                // Prevents a jump from cursor-warp latency or drag-threshold offset.
                if (activeMode == Mode.Rotate)
                {
                    rotatePrevScreenAngle = ScreenAngleFrom(e.mousePosition, rotatePivot);
                    rotateAccumAngle = 0f;
                    rotateLinearStartPos = e.mousePosition;
                }
                if (scaleUniform)
                {
                    Vector2 anchorScreen = HandleUtility.WorldToGUIPoint(scaleAnchorWorld);
                    scaleUniformStartScreenDist = Mathf.Max(Vector2.Distance(e.mousePosition, anchorScreen), 1f);
                    scaleUniformStartMouse = e.mousePosition;
                }

                ApplyDrag(e, sv);
            }
            e.Use();
            return;
        }

        // Draw the locked bounding box (+ rotation gizmo) while waiting for drag threshold
        if (e.type == EventType.Repaint)
        {
            ComputeBounds(dragTargets);
            DrawBoundsBox(lockedKind, lockedIndex, activeMode);
            if (activeMode == Mode.Rotate && (lockedKind == HoverKind.Face || lockedKind == HoverKind.Edge))
                DrawRotationGizmo(sv);
        }

        if (IsMouseEvent(e)) e.Use();
    }

    // ─── Phase: Dragging ────────────────────────────────────────

    static void HandleDragging(Event e, SceneView sv)
    {
        if (e.type == EventType.MouseDrag && e.button == dragButton)
        { ApplyDrag(e, sv); e.Use(); return; }

        // Alt and Shift switch symmetrical scaling; re-apply so the switch shows without mouse movement.
        // The event is left unused so the Scene View keeps its own Alt key state.
        if (activeMode == Mode.Scale && (e.type == EventType.KeyDown || e.type == EventType.KeyUp)
            && (e.keyCode == KeyCode.LeftAlt || e.keyCode == KeyCode.RightAlt || e.keyCode == KeyCode.AltGr
                || e.keyCode == KeyCode.LeftShift || e.keyCode == KeyCode.RightShift))
        { ApplyDrag(e, sv); return; }

        if ((e.type == EventType.MouseUp && e.button == dragButton) || ModeKeyReleased())
        {
            CaptureDragForUndo();
            if (s_subObjects) GPEdit.FinishSubSelectionTransform();
            Undo.FlushUndoRecordObjects();
            Undo.CollapseUndoOperations(undoGroup);
            GUIUtility.hotControl = 0;
            suppressKeyUpFor = activeMode;
            ResetState();
            e.Use();
            return;
        }

        if (e.type == EventType.Repaint) DrawFeedback(sv);
        if (IsMouseEvent(e)) e.Use();
    }

    // ─── Transform Operations ───────────────────────────────────

    static void ApplyDrag(Event e, SceneView sv)
    {
        switch (activeMode)
        {
            case Mode.Move:   ApplyMove(sv, e.mousePosition);   break;
            case Mode.Rotate: ApplyRotate(sv, e.mousePosition); break;
            case Mode.Scale:  ApplyScale(sv, e.mousePosition);  break;
        }
        sv.Repaint();
    }

    static void ApplyMove(SceneView sv, Vector2 mousePos)
    {
        if (moveAlongNormal)
        {
            // RMB face drag: movement locked along face normal
            Ray mouseRay = HandleUtility.GUIPointToWorldRay(mousePos);
            float currentDist = ProjectRayOntoLine(mouseRay, movePlanePoint, movePlaneNormal);
            float delta = currentDist - moveNormalStartDist;
            for (int i = 0; i < dragTargets.Length; i++)
                dragTargets[i].position = startPositions[i] + movePlaneNormal * delta;
            if (s_subObjects) MoveSubObjects(movePlaneNormal * delta);
        }
        else
        {
            if (!RaycastPlane(mousePos, movePlanePoint, movePlaneNormal, out Vector3 hit)) return;
            Vector3 delta = hit - moveHitStart;
            for (int i = 0; i < dragTargets.Length; i++)
                dragTargets[i].position = startPositions[i] + delta;
            if (s_subObjects) MoveSubObjects(delta);
        }
    }

    static void ApplyRotate(SceneView sv, Vector2 mousePos)
    {
        if (LinearRotation)
        {
            // Linear mode: horizontal screen-space delta → degrees, ignoring pivot/object size.
            float dx = mousePos.x - rotateLinearStartPos.x;
            rotateAccumAngle = dx * LinearRotSensitivity;
        }
        else
        {
            // Radial mode: frame-by-frame angular delta avoids wraparound glitches.
            float currentScreenAngle = ScreenAngleFrom(mousePos, rotatePivot);
            float frameDelta = currentScreenAngle - rotatePrevScreenAngle;

            if (frameDelta > 180f)  frameDelta -= 360f;
            if (frameDelta < -180f) frameDelta += 360f;

            rotateAccumAngle += frameDelta;
            rotatePrevScreenAngle = currentScreenAngle;
        }

        // Ctrl held: snap to configured increment
        float snapAngle = RotSnapAngle;
        if (Event.current.control)
            rotateAccumAngle = Mathf.Round(rotateAccumAngle / snapAngle) * snapAngle;

        // Sign: for linear mode use precomputed sign that maps mouse-right to
        // consistent visual rotation; for radial mode derive from camera/axis.
        float sign = LinearRotation
            ? rotateLinearSign
            : (Vector3.Dot(sv.camera.transform.forward, rotateAxis) > 0f ? -1f : 1f);

        Quaternion rot = Quaternion.AngleAxis(sign * rotateAccumAngle, rotateAxis);

        for (int i = 0; i < dragTargets.Length; i++)
        {
            Vector3 offset = startPositions[i] - rotatePivot;
            dragTargets[i].position = rotatePivot + rot * offset;
            // Normalize to prevent denormalized quaternions that cause
            // "Quaternion To Matrix conversion failed" errors on undo.
            dragTargets[i].rotation = Quaternion.Normalize(rot * startRotations[i]);
        }
        if (s_subObjects) RotateSubObjects(rot, rotatePivot);
    }

    static void ApplyScale(SceneView sv, Vector2 mousePos)
    {
        if (scaleUniform)
        {
            ApplyUniformScale(sv, mousePos);
            return;
        }

        Ray mouseRay = HandleUtility.GUIPointToWorldRay(mousePos);
        float mouseDist  = ProjectRayOntoLine(mouseRay, scaleAnchorWorld, scaleNormalWorld);
        float mouseDelta = mouseDist - scaleStartMouseDist;

        // Symmetrical: anchored at the bounds center, so the dragged face still follows the
        // mouse and the opposite face moves the same distance the other way.
        bool symmetric = IsSymmetricScale;
        Vector3 anchor = symmetric ? scaleCenterWorld : scaleAnchorWorld;
        float faceDist = symmetric ? scaleStartFaceDist * 0.5f : scaleStartFaceDist;

        // Alt + Shift on an X or Z face: the other horizontal axis scales by the same factor.
        scaleBothHorizontal = symmetric && Event.current.shift && scaleSecondNormalWorld != Vector3.zero;

        // Sub-objects scale down to zero: the points end on the anchor plane.
        float minFactor = s_subObjects ? 0f : 0.01f;
        float factor;
        if (Mathf.Abs(faceDist) < 0.001f)
            factor = Mathf.Max(1f + mouseDelta, minFactor);
        else
            factor = Mathf.Max((faceDist + mouseDelta) / faceDist, minFactor);

        for (int i = 0; i < dragTargets.Length; i++)
        {
            int localAxis = GetBestLocalAxis(startRotations[i], scaleNormalWorld);
            Vector3 s = startScales[i];
            s[localAxis] = startScales[i][localAxis] * factor;

            // Reposition: scale axial distance from anchor, preserve lateral offset
            Vector3 offset   = startPositions[i] - anchor;
            float   axialDist = Vector3.Dot(offset, scaleNormalWorld);
            Vector3 position = anchor
                + scaleNormalWorld * (axialDist * factor)
                + (offset - scaleNormalWorld * axialDist);

            if (scaleBothHorizontal)
            {
                int secondLocalAxis = GetBestLocalAxis(startRotations[i], scaleSecondNormalWorld);
                if (secondLocalAxis != localAxis)
                    s[secondLocalAxis] = startScales[i][secondLocalAxis] * factor;
                float secondDist = Vector3.Dot(offset, scaleSecondNormalWorld);
                position += scaleSecondNormalWorld * (secondDist * (factor - 1f));
            }

            dragTargets[i].localScale = s;
            dragTargets[i].position = position;
        }

        if (s_subObjects)
        {
            // The points are set exactly, so the anchor needs no correction.
            ScaleSubObjects(anchor, scaleNormalWorld, scaleBothHorizontal ? scaleSecondNormalWorld : Vector3.zero, factor);
            return;
        }

        // ── Verify and correct: guarantee the anchor stays pixel-perfect ──
        ComputeBounds(dragTargets);
        int axisIdx = lockedIndex / 2;
        float signF = (lockedIndex % 2 == 0) ? 1f : -1f;
        // The anchor is the face OPPOSITE to the locked face, or the bounds center when symmetrical
        Vector3 actualAnchor = symmetric
            ? boundsCenter
            : boundsCenter - boundsAxes[axisIdx] * (signF * boundsExtents[axisIdx]);
        Vector3 correction   = anchor - actualAnchor;
        if (correction.sqrMagnitude > 0.00001f)
        {
            for (int i = 0; i < dragTargets.Length; i++)
                dragTargets[i].position += correction;
        }
    }

    static void ApplyUniformScale(SceneView sv, Vector2 mousePos)
    {
        // Symmetrical: anchored at the bounds center, measured from the same start mouse position.
        bool symmetric = IsSymmetricScale;
        Vector3 anchor = symmetric ? scaleCenterWorld : scaleAnchorWorld;
        Vector2 anchorScreen = HandleUtility.WorldToGUIPoint(anchor);
        float startDist = symmetric
            ? Mathf.Max(Vector2.Distance(scaleUniformStartMouse, anchorScreen), 1f)
            : scaleUniformStartScreenDist;
        float currentDist = Vector2.Distance(mousePos, anchorScreen);
        float factor = Mathf.Max(currentDist / startDist, 0.01f);

        for (int i = 0; i < dragTargets.Length; i++)
        {
            dragTargets[i].localScale = startScales[i] * factor;

            // Reposition: scale distance from anchor uniformly
            Vector3 offset = startPositions[i] - anchor;
            dragTargets[i].position = anchor + offset * factor;
        }
        if (s_subObjects) ScaleSubObjectsUniform(anchor, factor);
    }

    /// <summary>True while Alt asks a scale drag to act around the bounds center instead of its anchor.</summary>
    static bool IsSymmetricScale => Event.current.alt;

    // ─── Helpers: Plane & Ray ───────────────────────────────────

    static bool RaycastPlane(Vector2 mousePos, Vector3 planePoint, Vector3 planeNormal, out Vector3 hit)
    {
        hit = Vector3.zero;
        Ray ray = HandleUtility.GUIPointToWorldRay(mousePos);
        // Two-sided plane intersection: Unity's Plane.Raycast rejects negative t,
        // which silently kills drags when the camera is on the "back" side of the
        // plane (common when zoomed in close to an edge/face).
        float denom = Vector3.Dot(ray.direction, planeNormal);
        if (Mathf.Abs(denom) < 1e-6f) return false;
        float enter = Vector3.Dot(planePoint - ray.origin, planeNormal) / denom;
        hit = ray.origin + ray.direction * enter;
        return true;
    }

    /// <summary>Screen angle (degrees) from a world-space pivot to a screen point.</summary>
    static float ScreenAngleFrom(Vector2 mousePos, Vector3 worldPivot)
    {
        Vector2 pivotScreen = HandleUtility.WorldToGUIPoint(worldPivot);
        Vector2 dir = mousePos - pivotScreen;
        return Mathf.Atan2(dir.y, dir.x) * Mathf.Rad2Deg;
    }

    /// <summary>
    /// Closest-point parameter t along a unit-length line from lineOrigin,
    /// for the point on the line nearest to the given ray.
    /// </summary>
    static float ProjectRayOntoLine(Ray ray, Vector3 lineOrigin, Vector3 lineDir)
    {
        Vector3 w = ray.origin - lineOrigin;
        float a = Vector3.Dot(ray.direction, ray.direction);
        float b = Vector3.Dot(ray.direction, lineDir);
        float d = Vector3.Dot(ray.direction, w);
        float e = Vector3.Dot(lineDir, w);

        float denom = a - b * b;
        if (denom < 0.0001f) return e;
        return (e * a - b * d) / denom;
    }

    /// <summary>
    /// Closest point on a world-space line segment to a screen position.
    /// Projects the screen position onto the segment in screen space, then lerps in world space.
    /// </summary>
    static Vector3 ClosestPointOnSegmentToScreenPos(Vector3 segA, Vector3 segB, Vector2 screenPos)
    {
        Vector2 sa = HandleUtility.WorldToGUIPoint(segA);
        Vector2 sb = HandleUtility.WorldToGUIPoint(segB);
        Vector2 ab = sb - sa;
        float lenSq = ab.sqrMagnitude;
        if (lenSq < 0.0001f) return (segA + segB) * 0.5f;
        float t = Mathf.Clamp01(Vector2.Dot(screenPos - sa, ab) / lenSq);
        return Vector3.Lerp(segA, segB, t);
    }

    // ─── Bounds Computation ─────────────────────────────────────

    static void ComputeBounds(Transform[] targets)
    {
        if (s_subObjects)
            ComputeSubObjectBounds();
        else
        {
            // Inactive objects shouldn't contribute to the transform bounds. If the whole
            // selection is inactive, fall back to the full set so the gizmo stays usable.
            Transform[] bounded = FilterActive(targets);
            if (bounded.Length == 0)
                bounded = targets;

            if (worldAlignedBounds)
                ComputeWorldAlignedBounds(bounded);
            else if (bounded.Length == 1)
                ComputeOBB(bounded[0]);
            else
                ComputeMultiOBB(bounded);
        }

        for (int i = 0; i < 3; i++)
            boundsExtents[i] = Mathf.Max(boundsExtents[i], MinBoundsExtent);
    }

    /// <summary>
    /// Returns only the active-in-hierarchy targets. Returns the input array
    /// unchanged (no allocation) when nothing is filtered.
    /// </summary>
    static Transform[] FilterActive(Transform[] targets)
    {
        int count = 0;
        for (int i = 0; i < targets.Length; i++)
            if (targets[i] != null && targets[i].gameObject.activeInHierarchy) count++;

        if (count == targets.Length) return targets;

        Transform[] result = new Transform[count];
        int w = 0;
        for (int i = 0; i < targets.Length; i++)
            if (targets[i] != null && targets[i].gameObject.activeInHierarchy) result[w++] = targets[i];
        return result;
    }

    /// <summary>
    /// OBB aligned to the object's local axes, encompassing all child
    /// MeshRenderers and SkinnedMeshRenderers using mesh-local bounds
    /// (not renderer.bounds which inflates for rotated objects).
    /// </summary>
    static void ComputeOBB(Transform t)
    {
        // Guard against denormalized quaternion (can happen mid-undo).
        Quaternion q = t.rotation;
        float sqrLen = q.x * q.x + q.y * q.y + q.z * q.z + q.w * q.w;
        if (sqrLen < 0.1f || sqrLen > 2f)
            q = Quaternion.identity;
        else if (sqrLen < 0.95f || sqrLen > 1.05f)
            q = Quaternion.Normalize(q);

        Vector3 axR = q * Vector3.right;
        Vector3 axU = q * Vector3.up;
        Vector3 axF = q * Vector3.forward;
        boundsAxes = new[] { axR, axU, axF };

        Vector3 pos = t.position;

        Bounds localBounds = default;
        bool first = true;

        // Collect mesh-local corners from MeshRenderers
        foreach (var mf in t.GetComponentsInChildren<MeshFilter>())
        {
            var mr = mf.GetComponent<MeshRenderer>();
            if (mr == null || mf.sharedMesh == null) continue;

            Bounds mb = mf.sharedMesh.bounds;
            EncapsulateLocalBoundsCorners(mf.transform, mb, pos, axR, axU, axF, ref localBounds, ref first);
        }

        // Collect mesh-local corners from SkinnedMeshRenderers
        foreach (var smr in t.GetComponentsInChildren<SkinnedMeshRenderer>())
        {
            Bounds lb = smr.localBounds;
            EncapsulateLocalBoundsCorners(smr.transform, lb, pos, axR, axU, axF, ref localBounds, ref first);
        }

        if (first)
        {
            // No mesh renderers found — fall back to a point at the transform
            boundsCenter = pos;
            boundsExtents = new[] { 0f, 0f, 0f };
            return;
        }

        boundsCenter = pos + axR * localBounds.center.x
                           + axU * localBounds.center.y
                           + axF * localBounds.center.z;
        boundsExtents = new[] { localBounds.extents.x, localBounds.extents.y, localBounds.extents.z };
    }

    /// <summary>
    /// Transform 8 corners of a local-space bounds through a child transform
    /// into world space, then project onto root axes to build an enclosing OBB.
    /// </summary>
    static void EncapsulateLocalBoundsCorners(
        Transform child, Bounds localBounds,
        Vector3 rootPos, Vector3 axR, Vector3 axU, Vector3 axF,
        ref Bounds projBounds, ref bool first)
    {
        Vector3 center = localBounds.center;
        Vector3 ext    = localBounds.extents;

        for (int ci = 0; ci < 8; ci++)
        {
            float sx = (ci & 1) != 0 ? 1f : -1f;
            float sy = (ci & 2) != 0 ? 1f : -1f;
            float sz = (ci & 4) != 0 ? 1f : -1f;

            // Local-space corner → world-space via the child's transform
            Vector3 localCorner = center + new Vector3(ext.x * sx, ext.y * sy, ext.z * sz);
            Vector3 worldCorner = child.TransformPoint(localCorner);

            // Project onto root axes (OBB-local space relative to root position)
            Vector3 off = worldCorner - rootPos;
            Vector3 lp = new Vector3(
                Vector3.Dot(off, axR),
                Vector3.Dot(off, axU),
                Vector3.Dot(off, axF));

            if (first) { projBounds = new Bounds(lp, Vector3.zero); first = false; }
            else projBounds.Encapsulate(lp);
        }
    }

    static readonly List<Vector3> s_cornerCloud = new List<Vector3>(256);

    /// <summary>
    /// OBB for multi-selection. Tries each target's rotation (plus world axes)
    /// as the box orientation and keeps whichever produces the smallest box,
    /// so the box aligns with the object frame that fits the selection best.
    /// Encompasses all targets and their child mesh renderers.
    /// </summary>
    static void ComputeMultiOBB(Transform[] targets)
    {
        FillCornerCloud(targets);

        // World axes are the baseline; a target rotation must beat them by 1%
        // so mostly-unrotated selections keep a predictable world-aligned box.
        Quaternion best = Quaternion.identity;
        float bestVolume = ProjectCloud(Quaternion.identity, s_cornerCloud,
            out Vector3 bestMin, out Vector3 bestMax) * 0.99f;

        foreach (var t in targets)
        {
            Quaternion q = t.rotation;
            // Skip denormalized quaternions (can happen mid-undo).
            float sqrLen = q.x * q.x + q.y * q.y + q.z * q.z + q.w * q.w;
            if (sqrLen < 0.1f || sqrLen > 2f) continue;
            q = Quaternion.Normalize(q);

            float volume = ProjectCloud(q, s_cornerCloud, out Vector3 min, out Vector3 max);
            if (volume < bestVolume)
            {
                best = q;
                bestVolume = volume;
                bestMin = min;
                bestMax = max;
            }
        }

        SetBoundsFromProjection(best, bestMin, bestMax);
    }

    /// <summary>
    /// Box on the world axes around all targets and their child mesh renderers: the smallest
    /// world-aligned box around the corners of their mesh bounds.
    /// </summary>
    static void ComputeWorldAlignedBounds(Transform[] targets)
    {
        FillCornerCloud(targets);
        ProjectCloud(Quaternion.identity, s_cornerCloud, out Vector3 min, out Vector3 max);
        SetBoundsFromProjection(Quaternion.identity, min, max);
    }

    /// <summary>
    /// Fills s_cornerCloud with the world-space corners of every renderer's local bounds
    /// (bare transform positions for renderer-less targets).
    /// </summary>
    static void FillCornerCloud(Transform[] targets)
    {
        s_cornerCloud.Clear();
        foreach (var t in targets)
        {
            bool any = false;

            foreach (var mf in t.GetComponentsInChildren<MeshFilter>())
            {
                var mr = mf.GetComponent<MeshRenderer>();
                if (mr == null || mf.sharedMesh == null) continue;
                AddWorldCorners(mf.transform, mf.sharedMesh.bounds, s_cornerCloud);
                any = true;
            }

            foreach (var smr in t.GetComponentsInChildren<SkinnedMeshRenderer>())
            {
                AddWorldCorners(smr.transform, smr.localBounds, s_cornerCloud);
                any = true;
            }

            if (!any)
                s_cornerCloud.Add(t.position);
        }
    }

    /// <summary>Sets the box from a <see cref="ProjectCloud"/> result: the rotation and the min / max along its axes.</summary>
    static void SetBoundsFromProjection(Quaternion rotation, Vector3 min, Vector3 max)
    {
        Vector3 axR = rotation * Vector3.right;
        Vector3 axU = rotation * Vector3.up;
        Vector3 axF = rotation * Vector3.forward;
        boundsAxes = new[] { axR, axU, axF };

        Vector3 mid = (min + max) * 0.5f;
        Vector3 ext = (max - min) * 0.5f;
        boundsCenter  = axR * mid.x + axU * mid.y + axF * mid.z;
        boundsExtents = new[] { ext.x, ext.y, ext.z };
    }

    /// <summary>Transform the 8 corners of a local-space bounds to world space and append them.</summary>
    static void AddWorldCorners(Transform child, Bounds localBounds, List<Vector3> cloud)
    {
        Vector3 center = localBounds.center;
        Vector3 ext    = localBounds.extents;

        for (int ci = 0; ci < 8; ci++)
        {
            float sx = (ci & 1) != 0 ? 1f : -1f;
            float sy = (ci & 2) != 0 ? 1f : -1f;
            float sz = (ci & 4) != 0 ? 1f : -1f;

            cloud.Add(child.TransformPoint(center + new Vector3(ext.x * sx, ext.y * sy, ext.z * sz)));
        }
    }

    /// <summary>
    /// Min/max of the cloud projected onto the rotation's axes. Returns the box
    /// volume, with each side clamped so flat selections still compare meaningfully.
    /// </summary>
    static float ProjectCloud(Quaternion q, List<Vector3> cloud, out Vector3 min, out Vector3 max)
    {
        Vector3 axR = q * Vector3.right;
        Vector3 axU = q * Vector3.up;
        Vector3 axF = q * Vector3.forward;

        min = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue);
        max = new Vector3(float.MinValue, float.MinValue, float.MinValue);

        for (int i = 0; i < cloud.Count; i++)
        {
            Vector3 p = cloud[i];
            Vector3 lp = new Vector3(
                Vector3.Dot(p, axR),
                Vector3.Dot(p, axU),
                Vector3.Dot(p, axF));
            min = Vector3.Min(min, lp);
            max = Vector3.Max(max, lp);
        }

        Vector3 size = max - min;
        return Mathf.Max(size.x, 2f * MinBoundsExtent)
             * Mathf.Max(size.y, 2f * MinBoundsExtent)
             * Mathf.Max(size.z, 2f * MinBoundsExtent);
    }

    // ─── Hover Detection ────────────────────────────────────────

    static void DetectHover(SceneView sv, Vector2 mousePos, Mode mode)
    {
        switch (mode)
        {
            case Mode.Move:    DetectMoveHover(sv, mousePos);    break;
            case Mode.Rotate:  DetectRotateHover(sv, mousePos);  break;
            case Mode.Scale:   DetectScaleHover(sv, mousePos);   break;
        }
    }

    static void DetectMoveHover(SceneView sv, Vector2 mousePos)
    {
        // Face handles
        int handle = CheckFaceHandleHover(sv, mousePos);
        if (handle >= 0) { hoveredKind = HoverKind.Face; hoveredIndex = handle; return; }

        // Y face hover → axis-locked Y movement
        int yFace = CheckYFaceHover(sv, mousePos);
        if (yFace >= 0) { hoveredKind = HoverKind.Face; hoveredIndex = yFace; return; }

        // Side face hover → lock movement to that face's plane
        int sideFace = CheckSideFaceHover(sv, mousePos);
        if (sideFace >= 0) { hoveredKind = HoverKind.Face; hoveredIndex = sideFace; return; }

        // Outside box → world XZ plane (no face highlights)
        hoveredKind  = HoverKind.AllSideFaces;
        hoveredIndex = 0;
    }

    static void DetectRotateHover(SceneView sv, Vector2 mousePos)
    {
        // Edges take priority in rotation mode
        int edge = DetectNearestEdge(mousePos);
        if (edge >= 0) { hoveredKind = HoverKind.Edge; hoveredIndex = edge; return; }

        // Face handles
        int handle = CheckFaceHandleHover(sv, mousePos);
        if (handle >= 0) { hoveredKind = HoverKind.Face; hoveredIndex = handle; return; }

        // Y face hover
        int yFace = CheckYFaceHover(sv, mousePos);
        if (yFace >= 0) { hoveredKind = HoverKind.Face; hoveredIndex = yFace; return; }

        // Side face hover
        int sideFace = CheckSideFaceHover(sv, mousePos);
        if (sideFace >= 0) { hoveredKind = HoverKind.Face; hoveredIndex = sideFace; return; }

        // Outside → world Y-axis rotation (no face highlights)
        hoveredKind  = HoverKind.AllSideFaces;
        hoveredIndex = 0;
    }

    static void DetectScaleHover(SceneView sv, Vector2 mousePos)
    {
        // Face handles override everything
        int handle = CheckFaceHandleHover(sv, mousePos);
        if (handle >= 0) { hoveredKind = HoverKind.Face; hoveredIndex = handle; return; }

        // Y face hover (exact polygon hit)
        int yFace = CheckYFaceHover(sv, mousePos);
        if (yFace >= 0) { hoveredKind = HoverKind.Face; hoveredIndex = yFace; return; }

        // Y face proximity — if mouse is within EdgeHoverPx of a Y face edge,
        // give it to Y face. This provides precedence over quadrant-based side faces,
        // since side faces can always be selected from outside the box.
        int yProx = CheckYFaceProximity(sv, mousePos);
        if (yProx >= 0) { hoveredKind = HoverKind.Face; hoveredIndex = yProx; return; }

        // Y face expanded — inflated screen-space quad gives Y faces generous priority
        // since side faces are always reachable via quadrant from outside the box.
        int yExpanded = CheckYFaceExpandedHover(sv, mousePos);
        if (yExpanded >= 0) { hoveredKind = HoverKind.Face; hoveredIndex = yExpanded; return; }

        // Quadrant for side faces (always picks one)
        hoveredKind  = HoverKind.Face;
        hoveredIndex = GetQuadrantFace(sv, mousePos);
    }

    /// <summary>
    /// Returns the face index (0-5) if the mouse is within 2× EdgeHoverPx of any
    /// front-facing face handle (face center dot), or -1 otherwise.
    /// Takes priority over all other face-selection methods.
    /// </summary>
    static int CheckFaceHandleHover(SceneView sv, Vector2 mousePos)
    {
        float threshold = EdgeHoverPx * 2f;
        int   bestFace  = -1;
        float bestDist  = threshold;

        for (int face = 0; face < 6; face++)
        {
            Vector2 s = HandleUtility.WorldToGUIPoint(GetFaceCenter(face));
            float dist = Vector2.Distance(mousePos, s);
            if (dist < bestDist) { bestDist = dist; bestFace = face; }
        }
        return bestFace;
    }

    /// <summary>Check if mouse is within EdgeHoverPx of a front-facing Y face's edges.</summary>
    static int CheckYFaceProximity(SceneView sv, Vector2 mousePos)
    {
        Vector3 camFwd = sv.camera.transform.forward;
        float threshold = EdgeHoverPx;
        for (int face = 2; face <= 3; face++)
        {
            Vector3 normal = GetFaceNormal(face);
            if (Vector3.Dot(normal, camFwd) > 0f) continue;

            Vector3[] corners = GetFaceWorldCorners(face);
            for (int i = 0; i < 4; i++)
                s_screenQuad[i] = HandleUtility.WorldToGUIPoint(corners[i]);

            // Check distance to each edge of the face quad
            for (int i = 0; i < 4; i++)
            {
                float dist = DistPointToSegment2D(mousePos, s_screenQuad[i], s_screenQuad[(i + 1) % 4]);
                if (dist < threshold) return face;
            }
        }
        return -1;
    }

    /// <summary>
    /// Check if mouse falls within an expanded screen-space projection of a Y face.
    /// Each corner of the screen quad is pushed outward from the polygon center,
    /// effectively inflating the selectable area by ~30% of the face diagonal.
    /// </summary>
    static int CheckYFaceExpandedHover(SceneView sv, Vector2 mousePos)
    {
        Vector3 camFwd = sv.camera.transform.forward;
        for (int face = 2; face <= 3; face++)
        {
            Vector3 normal = GetFaceNormal(face);
            if (Vector3.Dot(normal, camFwd) > 0f) continue;

            Vector3[] corners = GetFaceWorldCorners(face);
            Vector2 center = Vector2.zero;
            for (int i = 0; i < 4; i++)
            {
                s_screenQuad[i] = HandleUtility.WorldToGUIPoint(corners[i]);
                center += s_screenQuad[i];
            }
            center *= 0.25f;

            // Expand proportional to face size on screen (~30% of half-diagonal)
            float halfDiag = 0f;
            for (int i = 0; i < 4; i++)
                halfDiag = Mathf.Max(halfDiag, Vector2.Distance(s_screenQuad[i], center));
            float expand = halfDiag * 0.3f;

            for (int i = 0; i < 4; i++)
            {
                Vector2 dir = s_screenQuad[i] - center;
                float len = dir.magnitude;
                s_expandedQuad[i] = len > 0.001f ? s_screenQuad[i] + dir * (expand / len) : s_screenQuad[i];
            }

            if (IsPointInScreenQuad(mousePos, s_expandedQuad))
                return face;
        }
        return -1;
    }

    // ─── Hover Helpers ──────────────────────────────────────────

    /// <summary>Check if mouse is over top (+Y=2) or bottom (-Y=3) face polygon. Skips back-facing.</summary>
    static int CheckYFaceHover(SceneView sv, Vector2 mousePos)
    {
        Vector3 camFwd = sv.camera.transform.forward;
        for (int face = 2; face <= 3; face++)
        {
            // Skip back-facing Y faces
            Vector3 normal = GetFaceNormal(face);
            if (Vector3.Dot(normal, camFwd) > 0f) continue;

            Vector3[] corners = GetFaceWorldCorners(face);
            for (int i = 0; i < 4; i++)
                s_screenQuad[i] = HandleUtility.WorldToGUIPoint(corners[i]);
            if (IsPointInScreenQuad(mousePos, s_screenQuad))
                return face;
        }
        return -1;
    }

    /// <summary>Check if mouse is over any front-facing side face (0,1,4,5).</summary>
    static int CheckSideFaceHover(SceneView sv, Vector2 mousePos)
    {
        Vector3 camFwd = sv.camera.transform.forward;
        int[] sideFaces = { 0, 1, 4, 5 };
        foreach (int face in sideFaces)
        {
            Vector3 normal = GetFaceNormal(face);
            // Skip back-facing faces
            if (Vector3.Dot(normal, camFwd) > 0f) continue;

            Vector3[] corners = GetFaceWorldCorners(face);
            for (int i = 0; i < 4; i++)
                s_screenQuad[i] = HandleUtility.WorldToGUIPoint(corners[i]);
            if (IsPointInScreenQuad(mousePos, s_screenQuad))
                return face;
        }
        return -1;
    }

    /// <summary>Quadrant method: pick the side face whose screen-space center is most aligned with mouse direction.</summary>
    static int GetQuadrantFace(SceneView sv, Vector2 mousePos)
    {
        Vector2 centerScreen = HandleUtility.WorldToGUIPoint(boundsCenter);
        Vector2 mouseDir = mousePos - centerScreen;
        if (mouseDir.sqrMagnitude < 0.001f) return 0;
        mouseDir.Normalize();

        int bestFace = 0;
        float bestDot = float.NegativeInfinity;

        int[] sideFaces = { 0, 1, 4, 5 };
        foreach (int face in sideFaces)
        {
            Vector3 fc = GetFaceCenter(face);
            Vector2 fcScreen = HandleUtility.WorldToGUIPoint(fc);
            Vector2 fDir = fcScreen - centerScreen;
            if (fDir.sqrMagnitude < 0.001f) continue;
            float dot = Vector2.Dot(mouseDir, fDir.normalized);
            if (dot > bestDot) { bestDot = dot; bestFace = face; }
        }
        return bestFace;
    }

    /// <summary>Find the nearest edge within threshold pixels, or -1.</summary>
    static int DetectNearestEdge(Vector2 mousePos)
    {
        Vector3[] corners = GetBoxCorners();
        float threshold = EdgeHoverPx;
        int bestEdge = -1;
        float bestDist = threshold;

        for (int ei = 0; ei < 12; ei++)
        {
            int[] ec = EdgeCornerIndices[ei];
            Vector2 a = HandleUtility.WorldToGUIPoint(corners[ec[0]]);
            Vector2 b = HandleUtility.WorldToGUIPoint(corners[ec[1]]);
            float dist = DistPointToSegment2D(mousePos, a, b);
            if (dist < bestDist) { bestDist = dist; bestEdge = ei; }
        }
        return bestEdge;
    }

    /// <summary>
    /// Returns true if at least one of the edge's two adjacent faces is front-facing.
    /// An edge along axis A is bordered by faces on the two other axes (B and C).
    /// The specific +/- face depends on which side of center the edge sits.
    /// </summary>
    static bool IsEdgeVisible(int edgeIdx, Vector3 camFwd)
    {
        int mainAxis = edgeIdx / 4;

        // The two perpendicular axis indices
        int perpA, perpB;
        switch (mainAxis)
        {
            case 0: perpA = 1; perpB = 2; break;
            case 1: perpA = 0; perpB = 2; break;
            default: perpA = 0; perpB = 1; break;
        }

        // Use the first corner's bit pattern to determine which face on each perp axis.
        // Corner bit N = axis N sign (0 = negative, 1 = positive).
        int[] ec = EdgeCornerIndices[edgeIdx];
        int cornerSample = ec[0]; // either corner gives same perp-axis signs

        // Check face on perpA axis
        bool perpAPositive = ((cornerSample >> perpA) & 1) != 0;
        int faceA = perpA * 2 + (perpAPositive ? 0 : 1);
        Vector3 normalA = GetFaceNormal(faceA);

        // Check face on perpB axis
        bool perpBPositive = ((cornerSample >> perpB) & 1) != 0;
        int faceB = perpB * 2 + (perpBPositive ? 0 : 1);
        Vector3 normalB = GetFaceNormal(faceB);

        // At least one adjacent face must be front-facing (normal opposes camera forward)
        return Vector3.Dot(normalA, camFwd) < 0f || Vector3.Dot(normalB, camFwd) < 0f;
    }

    static bool IsPointInScreenQuad(Vector2 point, Vector2[] quad)
    {
        bool allPos = true, allNeg = true;
        for (int i = 0; i < 4; i++)
        {
            Vector2 a = quad[i], b = quad[(i + 1) % 4];
            float cross = (b.x - a.x) * (point.y - a.y) - (b.y - a.y) * (point.x - a.x);
            if (cross > 0f) allNeg = false;
            if (cross < 0f) allPos = false;
        }
        return allPos || allNeg;
    }

    static float DistPointToSegment2D(Vector2 p, Vector2 a, Vector2 b)
    {
        Vector2 ab = b - a;
        float lenSq = ab.sqrMagnitude;
        if (lenSq < 0.0001f) return Vector2.Distance(p, a);
        float t = Mathf.Clamp01(Vector2.Dot(p - a, ab) / lenSq);
        Vector2 proj = a + ab * t;
        return Vector2.Distance(p, proj);
    }

    // ─── Box Geometry ───────────────────────────────────────────

    /// <summary>Face normal (unit vector) for a face index 0-5.</summary>
    static Vector3 GetFaceNormal(int face)
    {
        int axisIdx = face / 2;
        float sign = (face % 2 == 0) ? 1f : -1f;
        return boundsAxes[axisIdx] * sign;
    }

    /// <summary>World-space center of a face.</summary>
    static Vector3 GetFaceCenter(int face)
    {
        return boundsCenter + GetFaceNormal(face) * boundsExtents[face / 2];
    }

    /// <summary>Find which local axis (0=X,1=Y,2=Z) best matches a world direction.</summary>
    static int GetBestLocalAxis(Quaternion rotation, Vector3 worldDir)
    {
        float bestDot = 0f;
        int best = 0;
        for (int i = 0; i < 3; i++)
        {
            Vector3 ax = rotation * (i == 0 ? Vector3.right : i == 1 ? Vector3.up : Vector3.forward);
            float dot = Mathf.Abs(Vector3.Dot(ax, worldDir));
            if (dot > bestDot) { bestDot = dot; best = i; }
        }
        return best;
    }

    // Reusable buffers for per-frame hot paths (GetBoxCorners / GetFaceWorldCorners
    // / hover screen-quad checks). All callers are single-threaded on the editor
    // main thread, sequential — safe to share.
    static readonly Vector3[] s_boxCorners = new Vector3[8];
    static readonly Vector3[] s_faceCorners = new Vector3[4];
    static readonly Vector2[] s_screenQuad = new Vector2[4];
    static readonly Vector2[] s_expandedQuad = new Vector2[4];

    /// <summary>
    /// 8 corners of the bounding box. Returns a shared static buffer — do not retain
    /// across other calls into this class. Corner index bits: bit0=X, bit1=Y, bit2=Z.
    /// </summary>
    static Vector3[] GetBoxCorners()
    {
        for (int i = 0; i < 8; i++)
        {
            float sx = (i & 1) != 0 ? 1f : -1f;
            float sy = (i & 2) != 0 ? 1f : -1f;
            float sz = (i & 4) != 0 ? 1f : -1f;
            s_boxCorners[i] = boundsCenter
                + boundsAxes[0] * (boundsExtents[0] * sx)
                + boundsAxes[1] * (boundsExtents[1] * sy)
                + boundsAxes[2] * (boundsExtents[2] * sz);
        }
        return s_boxCorners;
    }

    /// <summary>Corner indices for each face (winding order).</summary>
    static readonly int[][] FaceCornerIndices =
    {
        new[] { 1, 3, 7, 5 }, // face 0: +X
        new[] { 0, 4, 6, 2 }, // face 1: -X
        new[] { 2, 6, 7, 3 }, // face 2: +Y
        new[] { 0, 1, 5, 4 }, // face 3: -Y
        new[] { 4, 5, 7, 6 }, // face 4: +Z
        new[] { 0, 2, 3, 1 }, // face 5: -Z
    };

    /// <summary>Corner pairs for each of 12 edges. Edges 0-3 along axis 0, 4-7 axis 1, 8-11 axis 2.</summary>
    static readonly int[][] EdgeCornerIndices =
    {
        new[] {0,1}, new[] {2,3}, new[] {4,5}, new[] {6,7}, // along axis 0
        new[] {0,2}, new[] {1,3}, new[] {4,6}, new[] {5,7}, // along axis 1
        new[] {0,4}, new[] {1,5}, new[] {2,6}, new[] {3,7}, // along axis 2
    };

    /// <summary>
    /// The two face indices adjacent to each edge (index matches EdgeCornerIndices).
    /// Derived from FaceCornerIndices — both corners of the edge must appear in the face.
    /// </summary>
    static readonly int[][] EdgeFaceAdjacency =
    {
        new[] {3, 5}, // edge  0: {0,1} → -Y, -Z
        new[] {2, 5}, // edge  1: {2,3} → +Y, -Z
        new[] {3, 4}, // edge  2: {4,5} → -Y, +Z
        new[] {2, 4}, // edge  3: {6,7} → +Y, +Z
        new[] {1, 5}, // edge  4: {0,2} → -X, -Z
        new[] {0, 5}, // edge  5: {1,3} → +X, -Z
        new[] {1, 4}, // edge  6: {4,6} → -X, +Z
        new[] {0, 4}, // edge  7: {5,7} → +X, +Z
        new[] {1, 3}, // edge  8: {0,4} → -X, -Y
        new[] {0, 3}, // edge  9: {1,5} → +X, -Y
        new[] {1, 2}, // edge 10: {2,6} → -X, +Y
        new[] {0, 2}, // edge 11: {3,7} → +X, +Y
    };

    /// <summary>
    /// World-space corners of a face. Returns a shared static buffer (4 entries).
    /// Do not call other QuickTransform geometry helpers between fill and consume.
    /// </summary>
    static Vector3[] GetFaceWorldCorners(int face)
    {
        Vector3[] all = GetBoxCorners();
        int[] ci = FaceCornerIndices[face];
        s_faceCorners[0] = all[ci[0]];
        s_faceCorners[1] = all[ci[1]];
        s_faceCorners[2] = all[ci[2]];
        s_faceCorners[3] = all[ci[3]];
        return s_faceCorners;
    }

    /// <summary>World-space direction of an edge (unit vector along the edge's axis).</summary>
    static Vector3 GetEdgeDirection(int edgeIdx)
    {
        return boundsAxes[edgeIdx / 4];
    }

    /// <summary>World-space midpoint of an edge.</summary>
    static Vector3 GetEdgeMidpoint(int edgeIdx)
    {
        Vector3[] corners = GetBoxCorners();
        int[] ec = EdgeCornerIndices[edgeIdx];
        return (corners[ec[0]] + corners[ec[1]]) * 0.5f;
    }

    // ─── Common Helpers ─────────────────────────────────────────

    static void SnapshotTransforms()
    {
        int n = dragTargets.Length;
        startPositions = new Vector3[n];
        startRotations = new Quaternion[n];
        startScales    = new Vector3[n];
        for (int i = 0; i < n; i++)
        {
            startPositions[i] = dragTargets[i].position;
            startRotations[i] = dragTargets[i].rotation;
            startScales[i]    = dragTargets[i].localScale;
        }
    }

    static Vector3 ComputePivot()
    {
        Vector3 sum = Vector3.zero;
        foreach (var t in dragTargets) sum += t.position;
        return sum / dragTargets.Length;
    }

    static void RevertToSnapshot()
    {
        if (dragTargets == null || startPositions == null) return;
        for (int i = 0; i < dragTargets.Length; i++)
        {
            if (dragTargets[i] == null) continue;
            dragTargets[i].position   = startPositions[i];
            dragTargets[i].rotation   = startRotations[i];
            dragTargets[i].localScale = startScales[i];
        }
    }

    /// <summary>
    /// Records the full pre→post drag as a single undo step. Bounces the transforms
    /// back to their pre-drag snapshot, calls RecordObjects so Unity captures that as
    /// the "before" state, then reapplies the post-drag values — the next undo flush
    /// diffs the two and stores one clean step.
    /// </summary>
    static void CaptureDragForUndo()
    {
        if (dragTargets == null || dragTargets.Length == 0) return;
        if (startPositions == null) return;

        int n = dragTargets.Length;
        var endPos   = new Vector3[n];
        var endRot   = new Quaternion[n];
        var endScale = new Vector3[n];
        for (int i = 0; i < n; i++)
        {
            if (dragTargets[i] == null) continue;
            endPos[i]   = dragTargets[i].position;
            endRot[i]   = dragTargets[i].rotation;
            endScale[i] = dragTargets[i].localScale;
        }

        RevertToSnapshot();
        Undo.RecordObjects(dragTargets, GetUndoName());

        for (int i = 0; i < n; i++)
        {
            if (dragTargets[i] == null) continue;
            dragTargets[i].position   = endPos[i];
            dragTargets[i].rotation   = endRot[i];
            dragTargets[i].localScale = endScale[i];
        }
    }

    static void DuplicateAndSwapTargets()
    {
        didDuplicate = true;

        var originals = new GameObject[dragTargets.Length];
        for (int i = 0; i < dragTargets.Length; i++)
            originals[i] = dragTargets[i].gameObject;

        Selection.objects = originals;
        Undo.SetCurrentGroupName("QuickTransform Duplicate " + activeMode);
        EditorApplication.ExecuteMenuItem("Edit/Duplicate");

        Transform[] duplicates = Selection.transforms;
        if (duplicates == null || duplicates.Length == 0) return;

        dragTargets = duplicates;
        SnapshotTransforms();
        selectionPivot = ComputePivot();
    }

    static void ResetState()
    {
        GPEdit.EndSubSelectionTransform();
        phase = Phase.Idle;
        activeMode = Mode.None;
        dragTargets = null;
        startPositions = null;
        startRotations = null;
        startScales = null;
        hoveredKind = HoverKind.None;
        lockedKind  = HoverKind.None;
        hoveredIndex = 0;
        lockedIndex  = 0;
        movePlaneNormal = Vector3.up;
        moveAlongNormal = false;
        scaleUniform = false;
        scaleBothHorizontal = false;
        dragButton = 0;
        shiftHeldOnPress    = false;
        didDuplicate        = false;
    }

    static bool HasDrivenTransform(Transform[] targets)
    {
        if (targets == null) return false;
        foreach (var target in targets)
            if (target is RectTransform rect && rect != null && rect.drivenByObject != null) return true;
        return false;
    }

    static bool ModeKeyReleased()
    {
        return activeMode switch
        {
            Mode.Move    => !wHeld,
            Mode.Rotate  => !eHeld,
            Mode.Scale   => !rHeld,
            _            => true
        };
    }

    static string GetUndoName()
    {
        return activeMode switch
        {
            Mode.Move    => "QuickTransform Move",
            Mode.Rotate  => "QuickTransform Rotate",
            Mode.Scale   => "QuickTransform Scale",
            _            => "QuickTransform"
        };
    }

    static bool IsMouseEvent(Event e)
    {
        return e.type == EventType.MouseDown || e.type == EventType.MouseDrag
            || e.type == EventType.MouseUp   || e.type == EventType.MouseMove;
    }

    // ─── Visual Feedback ────────────────────────────────────────

    static void DrawFeedback(SceneView sv)
    {
        if (dragTargets == null) return;

        ComputeBounds(dragTargets);
        DrawBoundsBox(lockedKind, lockedIndex, activeMode);

        // Rotation gizmo: circle + line from pivot to mouse
        if (activeMode == Mode.Rotate && (lockedKind == HoverKind.Face || lockedKind == HoverKind.Edge))
        {
            DrawRotationGizmo(sv);
        }

        // World-space gizmo while dragging outside bounds
        if (lockedKind == HoverKind.AllSideFaces)
        {
            if (activeMode == Mode.Move)        DrawWorldMoveGizmo(boundsCenter);
            else if (activeMode == Mode.Rotate) DrawWorldRotateGizmo(boundsCenter);
        }
    }

    /// <summary>
    /// Draws a circle on the rotation plane at the pivot, a faint reference line at the
    /// original orientation, and a dynamic line showing the accumulated rotation.
    /// When Ctrl is held (snapping), shows the degree value outside the circle.
    /// </summary>
    static void DrawRotationGizmo(SceneView sv)
    {
        Color gizmoColor = GetModeColor(Mode.Rotate, 0.8f);

        // Fixed screen-space radius: HandleUtility.GetHandleSize ≈ 64px at that world point
        float worldRadius = HandleUtility.GetHandleSize(rotatePivot) * CircleRadius;

        // Circle
        Handles.color = gizmoColor;
        Handles.DrawWireDisc(rotatePivot, rotateAxis, worldRadius);

        // Faint reference line at original orientation (stays fixed)
        if (rotateStartDir.sqrMagnitude > 0.0001f)
        {
            Handles.color = GetModeColor(Mode.Rotate, 0.2f);
            Handles.DrawLine(rotatePivot, rotatePivot + rotateStartDir * worldRadius, 1f);
        }

        // Dynamic line showing accumulated rotation direction
        float sign = LinearRotation
            ? rotateLinearSign
            : (Vector3.Dot(sv.camera.transform.forward, rotateAxis) > 0f ? -1f : 1f);
        Quaternion vizRot = Quaternion.AngleAxis(sign * rotateAccumAngle, rotateAxis);
        Vector3 lineDir = vizRot * rotateStartDir;
        if (lineDir.sqrMagnitude > 0.0001f)
        {
            Handles.color = gizmoColor;
            Handles.DrawLine(rotatePivot, rotatePivot + lineDir.normalized * worldRadius, 2f);
        }

        // Degree label outside the circle when Ctrl-snapping
        if (Event.current.control && lineDir.sqrMagnitude > 0.0001f)
        {
            Vector3 labelPos = rotatePivot + lineDir.normalized * worldRadius * 1.25f;
            GUIStyle style = new GUIStyle(GUI.skin.label)
            {
                fontSize = 12,
                fontStyle = FontStyle.Bold,
                normal = { textColor = Color.white },
                alignment = TextAnchor.MiddleCenter,
            };
            Handles.Label(labelPos, $"{rotateAccumAngle:F0}°", style);
        }
    }

    // ─── Box Drawing ────────────────────────────────────────────

    static void DrawBoundsBox(HoverKind kind, int index, Mode mode)
    {
        Vector3[] corners = GetBoxCorners();

        // ── Wireframe ──
        Handles.color = new Color(1f, 1f, 1f, 0.25f);
        int[][] edges =
        {
            new[] {0,1}, new[] {2,3}, new[] {4,5}, new[] {6,7},
            new[] {0,2}, new[] {1,3}, new[] {4,6}, new[] {5,7},
            new[] {0,4}, new[] {1,5}, new[] {2,6}, new[] {3,7},
        };
        foreach (var edge in edges)
            Handles.DrawLine(corners[edge[0]], corners[edge[1]]);

        // ── Highlights ──
        switch (kind)
        {
            case HoverKind.AllSideFaces:
                // Outside box: wireframe only, no face highlights (world-space operation)
                break;

            case HoverKind.Face:
                DrawFaceHighlight(corners, index, mode);
                // A symmetrical single-axis scale also moves the opposite face.
                if (mode == Mode.Scale && phase == Phase.Dragging && !scaleUniform && IsSymmetricScale)
                {
                    DrawFaceHighlight(corners, index ^ 1, mode);
                    if (scaleBothHorizontal)
                    {
                        int secondFace = (2 - index / 2) * 2;
                        DrawFaceHighlight(corners, secondFace, mode);
                        DrawFaceHighlight(corners, secondFace + 1, mode);
                    }
                }
                break;

            case HoverKind.Edge:
                DrawEdgeHighlight(corners, index, mode);
                break;
        }

        // ── Face handles (always on top) ──
        DrawFaceHandles(kind, index, mode);
    }

    static void DrawFaceHighlight(Vector3[] corners, int face, Mode mode)
    {
        if (face < 0 || face >= 6) return;
        int[] ci = FaceCornerIndices[face];
        Vector3[] verts = { corners[ci[0]], corners[ci[1]], corners[ci[2]], corners[ci[3]] };

        Color fill, outline;
        if (mode == Mode.Scale)
        {
            int axisIdx = face / 2;
            fill = axisIdx == 0 ? new Color(1f, 0.3f, 0.3f, 0.25f)
                 : axisIdx == 1 ? new Color(0.3f, 1f, 0.3f, 0.25f)
                 : new Color(0.3f, 0.3f, 1f, 0.25f);
        }
        else
        {
            fill = GetModeColor(mode, 0.2f);
        }
        outline = fill; outline.a = 0.9f;
        Handles.DrawSolidRectangleWithOutline(verts, fill, outline);
    }

    static void DrawEdgeHighlight(Vector3[] corners, int edgeIdx, Mode mode)
    {
        if (edgeIdx < 0 || edgeIdx >= 12) return;
        int[] ec = EdgeCornerIndices[edgeIdx];
        Color c = GetModeColor(mode, 0.9f);
        Handles.color = c;
        Handles.DrawLine(corners[ec[0]], corners[ec[1]], 4f);
    }

    /// <summary>
    /// Draws a small always-on-top dot handle at each bounding-box face center.
    /// Front-facing handles are noticeably brighter; back-facing are very faint.
    /// Hovered face uses the mode color.
    /// </summary>
    static void DrawFaceHandles(HoverKind kind, int index, Mode mode)
    {
        if (Camera.current == null) return;

        var prevZ = Handles.zTest;
        Handles.zTest = UnityEngine.Rendering.CompareFunction.Always;

        Vector3 camFwd = Camera.current.transform.forward;

        for (int face = 0; face < 6; face++)
        {
            Vector3 center      = GetFaceCenter(face);
            bool    frontFacing = Vector3.Dot(GetFaceNormal(face), camFwd) < 0f;
            bool    hovered     = kind == HoverKind.Face && index == face;

            float sz = HandleUtility.GetHandleSize(center) * 0.045f * (frontFacing ? 1.1f : 0.85f);

            Color col;
            if (hovered)
                col = GetModeColor(mode, frontFacing ? 1f : 0.5f);
            else
                col = new Color(1f, 1f, 1f, frontFacing ? 0.75f : 0.1f);

            Handles.color = col;
            Handles.DotHandleCap(0, center, Quaternion.identity, sz, EventType.Repaint);
        }

        Handles.zTest = prevZ;
    }

    static Color GetModeColor(Mode mode, float alpha)
    {
        return mode switch
        {
            Mode.Move    => new Color(1f, 0.8f, 0.2f, alpha),   // yellow-orange
            Mode.Rotate  => new Color(0.2f, 0.9f, 0.2f, alpha), // green
            Mode.Scale   => new Color(0.5f, 0.5f, 1f, alpha),   // blue-ish
            _            => new Color(1f, 1f, 1f, alpha),
        };
    }

    // ─── World-Space Gizmo Preview (outside bounding box) ────

    /// <summary>
    /// Move gizmo showing world XZ plane: X and Z arrows active (yellow),
    /// Y arrow grayed out, small XZ plane square.
    /// </summary>
    static void DrawWorldMoveGizmo(Vector3 center)
    {
        float sz = HandleUtility.GetHandleSize(center) * 0.9f;
        Color active   = new Color(1f, 1f, 0.2f, 0.8f);
        Color dimGreen = new Color(0.4f, 0.7f, 0.4f, 0.2f);

        // Active X axis
        Handles.color = active;
        Handles.DrawLine(center, center + Vector3.right * sz, 2f);
        Handles.ConeHandleCap(0, center + Vector3.right * sz,
            Quaternion.LookRotation(Vector3.right), sz * 0.1f, EventType.Repaint);

        // Active Z axis
        Handles.DrawLine(center, center + Vector3.forward * sz, 2f);
        Handles.ConeHandleCap(0, center + Vector3.forward * sz,
            Quaternion.LookRotation(Vector3.forward), sz * 0.1f, EventType.Repaint);

        // Inactive Y axis
        Handles.color = dimGreen;
        Handles.DrawLine(center, center + Vector3.up * sz);

        // XZ plane square
        float q = sz * 0.2f;
        Vector3[] quad =
        {
            center,
            center + Vector3.right * q,
            center + Vector3.right * q + Vector3.forward * q,
            center + Vector3.forward * q,
        };
        Handles.DrawSolidRectangleWithOutline(quad,
            new Color(1f, 1f, 0.2f, 0.12f), active);
    }

    /// <summary>
    /// Rotate gizmo showing world Y axis: Y disc active (yellow),
    /// X and Z discs grayed out.
    /// </summary>
    static void DrawWorldRotateGizmo(Vector3 center)
    {
        float sz = HandleUtility.GetHandleSize(center) * 0.9f;
        Color active = new Color(1f, 1f, 0.2f, 0.8f);

        // Active Y rotation disc
        Handles.color = active;
        Handles.DrawWireDisc(center, Vector3.up, sz);

        // Inactive X disc
        Handles.color = new Color(0.8f, 0.3f, 0.3f, 0.15f);
        Handles.DrawWireDisc(center, Vector3.right, sz);

        // Inactive Z disc
        Handles.color = new Color(0.3f, 0.3f, 0.8f, 0.15f);
        Handles.DrawWireDisc(center, Vector3.forward, sz);
    }

    // ─── Scene View Tooltips ────────────────────────────────────

    static GUIStyle s_tooltipStyle;
    static GUIStyle s_tooltipActiveStyle;
    static GUIStyle s_tooltipSubheaderStyle;
    static GUIStyle s_tooltipActionStyle;

    const float kSubIndent = 14f;
    const float kActIndent = 30f;

    static void EnsureTooltipStyles()
    {
        if (s_tooltipStyle != null) return;

        s_tooltipStyle = new GUIStyle(EditorStyles.label)
        {
            fontSize  = 11,
            normal    = { textColor = new Color(0.7f, 0.7f, 0.7f, 0.8f) },
            padding   = new RectOffset(0, 0, 0, 0),
            margin    = new RectOffset(0, 0, 0, 0),
        };

        s_tooltipActiveStyle = new GUIStyle(s_tooltipStyle)
        {
            fontStyle = FontStyle.Bold,
            normal    = { textColor = new Color(1f, 1f, 0.4f, 1f) },
        };

        s_tooltipSubheaderStyle = new GUIStyle(s_tooltipStyle)
        {
            fontSize  = 10,
            fontStyle = FontStyle.Bold,
            normal    = { textColor = new Color(0.95f, 0.95f, 0.95f, 0.85f) },
        };

        s_tooltipActionStyle = new GUIStyle(s_tooltipStyle)
        {
            fontSize = 10,
            normal   = { textColor = new Color(0.85f, 0.85f, 0.85f, 0.7f) },
        };
    }

    static void DrawTooltipOverlay(SceneView sv, Mode heldMode)
    {
        if (!ShowTooltips) return;
        if (heldMode == Mode.None) return;

        EnsureTooltipStyles();
        Handles.BeginGUI();

        var lines = new System.Collections.Generic.List<(string text, GUIStyle style, float indent)>();

        // Single merged WER list — the currently held mode is expanded inline,
        // grouped by hovered region (Plane / Edge / Outside / Any).
        AddModeBlock(lines, "W", "Move",   Mode.Move,   heldMode);
        AddModeBlock(lines, "E", "Rotate", Mode.Rotate, heldMode);
        AddModeBlock(lines, "R", "Scale",  Mode.Scale,  heldMode);

        float x       = 10f;
        float bottomY = sv.position.height - 46f;
        float lineH   = 14f;
        float totalH  = lines.Count * lineH;
        float startY  = bottomY - totalH;

        float bgW = 340f;
        Rect bgRect = new Rect(x - 4f, startY - 2f, bgW, totalH + 6f);
        EditorGUI.DrawRect(bgRect, new Color(0f, 0f, 0f, 0.55f));

        for (int i = 0; i < lines.Count; i++)
        {
            float ind = lines[i].indent;
            Rect r = new Rect(x + ind, startY + i * lineH, bgW - 8f - ind, lineH);
            GUI.Label(r, lines[i].text, lines[i].style);
        }

        Handles.EndGUI();
    }

    static void AddModeBlock(
        System.Collections.Generic.List<(string text, GUIStyle style, float indent)> lines,
        string key, string label, Mode mode, Mode heldMode)
    {
        bool active = mode == heldMode;
        lines.Add(($"{key} — {label}", active ? s_tooltipActiveStyle : s_tooltipStyle, 0f));
        if (!active) return;

        switch (mode)
        {
            case Mode.Move:    AddMoveActions(lines); break;
            case Mode.Rotate:  AddRotateActions(lines); break;
            case Mode.Scale:   AddScaleActions(lines); break;
        }
    }

    static void AddSub(System.Collections.Generic.List<(string text, GUIStyle style, float indent)> lines, string text)
        => lines.Add((text, s_tooltipSubheaderStyle, kSubIndent));

    static void AddAct(System.Collections.Generic.List<(string text, GUIStyle style, float indent)> lines, string text)
        => lines.Add((text, s_tooltipActionStyle, kActIndent));

    static void AddMoveActions(
        System.Collections.Generic.List<(string text, GUIStyle style, float indent)> lines)
    {
        AddSub(lines, "Plane");
        AddAct(lines, "LMB — slide on face plane");
        AddAct(lines, "RMB — push/pull along face normal");

        AddSub(lines, "Outside");
        AddAct(lines, "LMB — drag on world XZ plane");

        if (s_subObjects) return;
        AddSub(lines, "Any");
        AddAct(lines, "Shift + drag — duplicate then transform");
    }

    static void AddRotateActions(
        System.Collections.Generic.List<(string text, GUIStyle style, float indent)> lines)
    {
        AddSub(lines, "Plane");
        AddAct(lines, "LMB — rotate around face normal (pivot = face center)");
        AddSub(lines, "Edge");
        AddAct(lines, "LMB — rotate around edge axis (pivot = grab point)");
        AddSub(lines, "Outside");
        AddAct(lines, "LMB — rotate around world Y (pivot = selection)");
        AddSub(lines, "Any");
        AddAct(lines, "Ctrl — snap to " + RotSnapAngle + "°");
        if (!s_subObjects) AddAct(lines, "Shift + drag — duplicate then transform");
    }

    static void AddScaleActions(
        System.Collections.Generic.List<(string text, GUIStyle style, float indent)> lines)
    {
        AddSub(lines, "Plane");
        AddAct(lines, "LMB — single-axis scale (anchor = opposite face)");
        AddAct(lines, "RMB — uniform scale (anchor = opposite face)");

        AddSub(lines, "Outside");
        AddAct(lines, "RMB — uniform scale (anchor = selection pivot)");
        AddSub(lines, "Any");
        AddAct(lines, "Alt — symmetrical (anchor = bounds center)");
        AddAct(lines, "Alt + Shift — symmetrical on X and Z");
    }
}

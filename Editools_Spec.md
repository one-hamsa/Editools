# Editools — System Spec

## Overview

A git submodule (`Assets/Standard Assets/Editools/`) providing a collection of
Unity editor productivity tools. Core infrastructure includes a centralized material
override system used by multiple debug modes across the project, a toolbar overlay
with screenshot capture, and a set of scene editing accelerators.

---

## File Map

### Runtime
- `Runtime/MaterialOverride/SceneMaterialOverride.cs` — centralized scene material swapping
- `Runtime/Greybox/GreyPrimitive.cs` — abstract base for the Grey Primitive family: shared parameters, the cut list, the bake pipeline. Its editor-only parts are partial-class files beside it: `GreyPrimitive.EditSession.cs` (deferred persistence during a drag), `GreyPrimitive.BooleanInput.cs` (how a type hands its solid to a Boolean bake: `OwnSolidForm`, `GetBoxSolid`, `SolidParts`, `AddSolidPatches`), `GreyPrimitive.Persistence.cs` (where baked meshes live and how they are saved)
- `Runtime/Greybox/GreyBooleanBake.cs` — editor bake of a Boolean, in three partial-class files: state and entry point, `GreyBooleanBake.Solid.cs` (solid construction), `GreyBooleanBake.Mesh.cs` (mesh output). It reads inputs only through the `GreyPrimitive` Boolean input members and names no primitive type
- `Runtime/GreyGeometry/` — geometry core in its own assembly (`Editools.GreyGeometry`), which knows only engine math types: `CsgPolygon.cs` (planes, polygons), `CsgNode.cs` (BSP), `CsgSolid.cs`, `CsgCutter.cs`, `CsgCellSubtraction.cs` (cells), `CsgSourcePatch.cs`, `GreyFaceOutline.cs`, `GreyboxClipper.cs`, `GreySplineMath.cs`
- `Runtime/Greybox/Greybox.cs` — deformable box primitive; stores 8 local-space corners, rebuilds procedural mesh on change
- `Runtime/Greypipe/Greypipe.cs` — spline-based tube/pipe grey primitive: serialized fields, accessors and overrides. Partial-class files beside it: `Greypipe.Spline.cs`, `Greypipe.Links.cs` (gaps, branch anchors, shared splines), `Greypipe.Mesh.cs`, `Greypipe.BooleanSolid.cs`
- `Runtime/Greyroad/Greyroad.cs` — spline-based road grey primitive (with banking): serialized fields, accessors and overrides. Partial-class files beside it: `Greyroad.Spline.cs`, `Greyroad.Links.cs` (gaps, ledges, branch anchors), `Greyroad.Mesh.cs`, `Greyroad.BooleanSolid.cs`
- `Runtime/Greybox/GreyPathGaps.cs` — gaps of a spline primitive: the `IGreyGapPath` interface (Greyroad and Greypipe implement it) and the gap list rules (add, merge, resize, shift with vertex changes, the stretches between gaps)
- `Runtime/Greyquad/Greyquad.cs` — flat quad grey primitive (center pivot, +Y normal, no collider)
- `Runtime/Greybox/GreySymmetryPlane.cs` — mirror plane for the grey primitives under it (settings, handle and generated-object references)
- `Runtime/Greybox/GreySymmetryPlaneHandle.cs` — the object that positions the mirror plane; draws it in the Scene View with Gizmos on or off
- `Runtime/Editools.asmdef` — runtime assembly, all platforms; references `Editools.GreyGeometry`
- Grey primitive rules added 2026-12-02 (details in `GreyPrimitive_Refactor_Plan.md`, section 0): (1) after any rebuild of a primitive, the Booleans and compounds built from it are rebuilt once, inputs first (`GreyBooleanOrchestrator.FollowRebuild`; at once when the caller re-bakes itself, coalesced during a drag, else on the next editor update; bulk paths opt out with `OwnRebuilds`); (2) a primitive the user creates never lands inside a Boolean, a linked group or a road-and-ledges folder, but beside the outermost one (`GreyPrimitiveSettings.OutsideGroups`); (3) a deferred-persist scope left open with no control held closes itself (`GreyPrimitive.BeginDeferredPersist`); (4) a prefab created from baked scene objects gets its own embedded bake (`GreyPrefabCreationHook`); (5) a Greyquad cannot become a Boolean input (`GreyPrimitive.CanBeBooleanInput`); (6) `One Hamsa/Editools/Greybox/Log Grey Bakes` logs every bake (`GreyBakeLog`)
- `Tests~/` — not imported by Unity. `Geometry/run.sh` (offline tests of the geometry core against stored output), `EditMode/` (scripts run in the editor through the Unity bridge: `GreyMeshReference.cs` compares what every loaded primitive rebuilds to between two versions of the code, `GreyPipeTests.cs` is the pipe battery), `CompileCheck/compile_check.py` (compiles the Editools assemblies outside Unity)

### Editor
- `Editor/Overlay/EditoolsOverlay.cs` — toolbar overlay (buttons chosen in settings), screenshot capture, settings menu, Material Check
- `Editor/Settings/EditoolsSettings.cs` — per-user `ScriptableSingleton` (`UserSettings/EditoolsSettings.asset`): function gates, overlay membership, every function's parameters; one-shot EditorPrefs migration
- `Editor/Settings/EditoolsFunctions.cs` — the function registry (`EditoolsFunction` entries: category, gate, settings drawer, overlay button) + `SyncAll`
- `Editor/Settings/EditoolsSettingsEditor.cs` — the settings inspector (categories, gate checkbox, foldout, Overlay checkbox)
- `Editor/Settings/EditoolsIcons.cs` — built-in and `Editor/Icons/*.png` toolbar icons (black glyphs recolored for the dark skin)
- `Editor/Settings/SelectShadowOnly.cs` — selects every Shadows Only renderer
- `Editor/Greybox/GreyPrimitiveSettings.cs` — Grey Primitives gate + shared creation defaults (read from `EditoolsSettings`) + `PlacePrimitive`
- `Editor/Greybox/GreyboxSettings.cs` — Greybox default scale + GameObject/3D Object/Greybox menu item + Ctrl+G shortcut
- `Editor/Greyquad/GreyquadSettings.cs` — Greyquad default size pref + menu item + Ctrl+Q creation shortcut
- `Editor/Greybox/GreySymmetryPlaneEditor.cs` — Grey Symmetry Plane and Plane Handle inspectors (Create Plane Handle, Update Symmetry, Clear) + GameObject/3D Object/Grey Symmetry Plane menu item
- `Editor/Greybox/GreySymmetryBake.cs` — Grey Symmetry Plane update: classifies primitives against the plane, creates mirrored copies, cuts meshes that cross it
- `Editor/HierarchyHeatmap/HierarchyHeatmap.cs` — recent-selection heatmap in Hierarchy
- `Editor/QuickTransform/QuickTransform.cs` — hold W/E/R + drag transform tool (objects, or Grey Primitive sub-objects)
- `Editor/QuickTransform/QuickTransformSubObjects.cs` — QuickTransform on the Grey Primitive sub-object selection (box from the points, one world-space transform per drag event)
- `Editor/QuickTransform/QuickTransformConfig.cs` — per-project config SO for QuickTransform
- `Editor/GPEditMode/GPEdit.cs` — Grey Primitive Edit Mode: toggle (Alt+~; with no Grey Primitive selected the press goes to `[ToggleEditModeShortcutHandler]` methods, see `Runtime/ToggleEditModeShortcutHandlerAttribute.cs`) + per-frame dispatch by primitive type
- `Editor/GPEditMode/GPEditGreybox.cs` — Greybox sub-element editing (faces, edges, extrude)
- `Editor/GPEditMode/GPEditSpline.cs` — Greypipe/Greyroad spline editing (vertices, handles, banking, extend)
- `Editor/GPEditMode/GPEditLedge.cs` — Greyroad ledges (create from an edge, end/face handles, split, unlink, folder)
- `Editor/GPEditMode/GPEditSubSelection.cs` — sub-object selection (click-select, Ctrl add, press-to-drag threshold, Frame Selected bounds)
- `Editor/GPEditMode/GPEditSubSelectionTransform.cs` — the sub-object selection as a set of points another tool (QuickTransform) moves, rotates and scales
- `Editor/GPEditMode/GPEditBranch.cs` — Greyroad branch roads (RMB drag out of a road's spline) and Link (anchor a road end onto another road)
- `Editor/GPEditMode/GPEditPipeLink.cs` — Greypipe Link (anchor a pipe end onto another pipe's spline; slide it, Ctrl = move it across the cross-section)
- `Editor/GPEditMode/GPEditPipeClone.cs` — Greypipe Clone (a second pipe that shares the source's spline) and its Unlink
- `Editor/GPEditMode/GPEditRoadClone.cs` — Greyroad Clone (a second road that shares the source's spline) and its Unlink
- `Editor/GPEditMode/GPEditLoop.cs` — closed loops of roads and pipes (the merge of two end vertices after a drag, Closed Loop in the Inspector)
- `Editor/GPEditMode/GPEditGap.cs` — gaps of roads and pipes (MMB drag along the spline hides that stretch); works on `IGreyGapPath`
- `Editor/GPEditMode/GPEditShared.cs` — shared hover math/colors (independent of QuickTransform)
- `Editor/GPEditMode/GPEditTooltip.cs` — Scene View tooltip for the selected primitive type
- `Editor/GPEditMode/GPWindowOverlay.cs` — floating Scene View panel + `duringSceneGui` hook lifecycle
- `Editor/SnapToSurface/SnapToSurface.cs` — Alt+A snap-to-surface mode
- `Editor/SceneCameraUndo/SceneCameraUndo.cs` — Shift+Z/Y scene camera undo/redo
- `Editor/CopyPasteTransform/CopyPasteTransformComponent.cs` — Alt+Ctrl+C/V/X transform clipboard
- `Editor/MassRename/MassRename.cs` — F2 batch rename for multiple selected objects/assets
- `Editor/SelectMaterial/SelectMaterial.cs` — I+click to select material under cursor
- `Editor/SceneViewFpsCounter/SceneViewFpsCounter.cs` — per-SceneView FPS overlay
- `Editor/SceneViewVertexCounter/SceneViewVertexCounter.cs` — per-SceneView GPU vertex count overlay (total / view / selected)
- `Editor/DistanceSelect/DistanceSelect.cs` — Ctrl+= grow selection by distance + settings panel overlay
- `Editor/SelectCousins/SelectCousins.cs` — Alt+S adds the cousins of the selection: one counterpart per uncle, by exact name then by position among similar names; climbs when a level finds nothing new
- `Editor/AltDeselection/AltDeselection.cs` — Ctrl+click add-only / Alt+click remove-only Scene View selection
- `Editor/ObjectDisplayToggle/ObjectDisplayToggle.cs` — Y cycles selected objects between Normal / Bounding Box / Greybox / Outline display (session-only, draws with Gizmos off, lines are click-selectable)
- `Editor/SelectionUndo/SelectionUndo.cs` - Alt+Z/Y object selection undo/redo (scene objects and project assets)
- `Editor/FbxExport/FbxExport.cs` - FBX Export function: options popup (triangles / quads, quad max angle) + toolbar dropdown
- `Editor/FbxExport/FbxMeshExporter.cs` - hand-written binary FBX 7.4 writer: bakes selected renderers to world space, welds vertices, optional quad merge
- `Editor/QuickPlay/QuickPlay.cs` - Quick Play toggle: entering Play mode skips the script domain reload while on
- `Editor/Editools.Editor.asmdef` — editor assembly, references Editools runtime

### Integration (outside submodule)
- `Assets/Scripts/Rendering/Editor/EditoolsDefineSync.cs` — auto-syncs `HAS_EDITOOLS` define

---

## Components

### 1. SceneMaterialOverride (Static Class, Runtime)

Centralized system for swapping all scene materials to a debug shader. Used by
LocalGlobals Edit Mode, AO Debug Mode, and the Editools toolbar "Material Check" button.

**API:**
- `Enter(Material mat, string modeName, Action exitCallback)` — activates override
- `Exit()` — self-exit (no callback invoked)
- `SwapMaterial(Material newMat)` — hot-swap the override material while staying in the same mode

**Mutual Exclusivity:** Only one override mode can be active at a time. Calling `Enter`
while another mode is active will force-exit the previous mode (invoking its callback),
then enter the new one. This prevents debug mode conflicts.

**Material Backup:**
- On enter: iterates all `MeshRenderer` and `SkinnedMeshRenderer` in the scene
- Stores each renderer's `sharedMaterials` array in a dictionary keyed by renderer instance
- Skips renderers with `shadowCastingMode == ShadowsOnly` or `renderQueue >= 3000` (transparent)
- Replaces all material slots with the debug material

**Safety Events:**
- `playModeStateChanged` → restores materials before entering/exiting play mode
- `beforeAssemblyReload` → restores before domain reload
- `sceneSaving` → restores before save, `sceneSaved` → re-applies after save
- These ensure scene files are never saved with debug materials baked in

**Consumers (via `HAS_EDITOOLS` guard):**
- `LocalGlobalsEditMode` → enters with `Hidden/LocalGlobals/Debug`
- `AODebugMode` → enters with `Hidden/AO/Debug`
- `EditoolsMaterialCheckButton` → enters with user-dragged material ("MaterialCheck" mode)

### 2. EditoolsOverlay (Editor, `Overlay` + `ICreateHorizontalToolbar`)

A toolbar overlay docked in the SceneView (id `editools-toolbar`). Its content is built from
`EditoolsFunctions.All`: every function that is enabled and selected for the overlay gets its own
button, in registry order, with the Scene Capture strip always first and the settings menu last.
The toolbar is rebuilt in place on `EditoolsSettings.Changed`.

**`IsActive`** - cached bool, true while at least one instance is displayed. Recomputed on create /
destroy / `displayedChanged`, and every change runs `EditoolsFunctions.SyncAll()` so tools are
subscribed to editor events only while the overlay is displayed and the function is enabled.

**EditoolsLayoutCleaner** (`[InitializeOnLoad]`): removes stale overlay entries from `.dwlt`
layout files on startup and keeps the overlay in horizontal toolbar mode.

**Scene Capture** (gated, default on): captures Scene View screenshots (up to 10, persisted across
domain reloads via `Library/` PNGs + `SessionState`), numbered strip, click to overlay the capture
on the view, right-click for comment / delete.

**Material Check** (`MaterialCheck` static + `EditoolsMaterialCheckButton` dropdown): previews one
material on every opaque renderer through `SceneMaterialOverride`. The material is
`EditoolsSettings.materialCheckMaterial`; the on/off state is `SessionState`.

**Settings menu** (`EditoolsSettingsButton` -> `EditoolsSettingsMenuPopup`): one row per enabled
function that supports a toolbar button but is not selected for the overlay (clicking runs it; toggle
functions show a checkbox with their on/off state), then a bold **Settings** row that selects
`EditoolsSettings` in the Inspector.

**Right-click** on any toolbar button opens the settings in the Inspector (panel-root trickle-down
watcher, since the Scene View consumes right mouse before toolbar elements see it). Elements with
their own context menu opt out with the `editools-own-context-menu` USS class (the screenshot strip,
the Gamma Corrector swatch).

### 2a. EditoolsSettings (Editor, `ScriptableSingleton`)

Per-user settings file `UserSettings/EditoolsSettings.asset` (git-ignored). Holds:

- a bool gate per function (`*Enabled`), the overlay membership list (`overlayFunctionIds`), and
  every function's parameters (QuickTransform, Snap To Surface, Grey Primitives, Heatmap, Material
  Check material, Trigger Debug whitelist).
- `version` - a fresh file (0) migrates the old `EditorPrefs` keys once (`EditoolsSettingsMigration`).
- `Current` - cached accessor for hot paths; `Changed` - raised after `SaveAndNotify()`.
- `OpenInInspector()` - selects the object; `hideFlags` are reset to `DontSave` in `OnEnable` so the
  inspector is editable.

**Inspector** (`EditoolsSettingsEditor`): four categories - Scene Tools, Helpers, Controls, Editor
Tools. Each row: gate checkbox, name (a foldout when the function has settings, default closed,
`SessionState`-persisted), and an **Overlay** checkbox for functions with a toolbar button. Settings
are drawn through `SerializedObject` (undo, tooltips, drag handles); gate and overlay changes go
through `EditoolsFunction.SetEnabled` / `EditoolsSettings.SetInOverlay` (undoable, then `SyncAll`).

**Registry** (`EditoolsFunctions`): one `EditoolsFunction` per function - `Id`, `Category`,
`GetEnabled` / `SetEnabled`, optional `GetActive` / `SetActive`, optional `DrawSettings`,
`ShortcutIds` / `ShortcutText` (shown in grey brackets after the name), `OverlayKind` (`None` /
`Element` / `Toggle`), `Icon`, `CreateOverlayElement`, `Activate`. The gate says whether the function
exists for the editor; a `Toggle` function (FPS Counter, Vertex Counter, Change Orientation, Trigger
Debug, Select And Replace Material) additionally has an active / shown state flipped by its toolbar
toggle or menu row (`*Shown` fields for the first three). `SyncAll()` calls every tool's `Sync()`.

**Zero cost when off**: a tool with a gate exposes `static void Sync()` that subscribes its editor
events only while `EditoolsOverlay.IsActive && Enabled` and unsubscribes otherwise (no
`[InitializeOnLoad]` subscriptions, no `EditorPrefs` reads per event). Shortcut-only tools check the
cached gate at the top of the shortcut.

### 3. HierarchyHeatmap (Editor)

Color-codes Hierarchy and Project window items based on recency of selection.

**Heat Tiers:** 5 tiers with configurable colors (orange → red gradient by default).
Most recently selected items are brightest.

**Mark System:**
- `Alt+D` — toggle mark on selected item (persistent highlight)
- `Alt+Shift+D` — clear all marks
- Marks persist via `EditorPrefs` (keyed by object instance ID or asset GUID)

**Parent Propagation:**
- Uses reflection into Unity's internal `TreeViewController` to access collapsed state
- When a child item has heat/marks but its parent is collapsed, the heat color
  propagates up to the parent row so hot items remain visible

**Settings:** colors, alphas and limits are `EditoolsSettings.heatmap*`, drawn in the Hierarchy
Heatmap foldout of the settings inspector (with a Reset Recent History button). The Hierarchy /
Project window hooks are subscribed only while enabled (`Sync`).

### 4. QuickTransform (Editor)

Hold W/E/R + drag anywhere in Scene View to move/rotate/scale without gizmo handles.
Standard tool switching (tap W/E/R) still works normally — the hold-and-drag only
activates after a configurable delay (`ModeKeyDelaySec = 0.1s`).
When the tool before the key press was not Move, Rotate or Scale (View, Rect, Transform, Grey
Primitive Edit Mode's `Tool.None`, a custom tool), releasing the key after a quick transform (a
drag or a click) switches back to that tool. A tap without a click keeps Unity's tool switch.

**Scope:** QuickTransform operates on whole-object transforms and knows no Grey Primitive type.
Per-element editing of Grey Primitives (Greybox faces/edges, Greypipe/Greyroad spline vertices and
handles) lives in the separate Grey Primitive Edit Mode (§13); the two coexist in the Scene View.
On a Greybox/Greypipe/Greyroad with nothing sub-selected, QuickTransform behaves exactly as it
does on any other object.

**Sub-objects (`QuickTransformSubObjects.cs`):** while Edit Mode has box faces, edges or corners,
spline vertices, or ledge faces, edges or corners selected, QuickTransform acts on them instead of
the selected objects. Edit Mode supplies the selection as points
(`GPEditSubSelectionTransform.cs`: box corners, spline vertex positions, ledge corners; a point
shared by several selected elements counts once) and each drag event applies one world-space
transform to their positions at the press.
- The bounding box wraps the points. Global: the box is on the world axes. Local, one owning
  primitive: the box is on that primitive's axes. Local, several: the tightest of the world axes
  and the primitives' axes. In Local the orientation is fixed at the press and turns with a rotate.
- W, E and R, their hover regions and their modifiers are the object ones. Shift does not
  duplicate.
- A single-axis scale goes down to zero (objects stop at 0.01): dragging the face to the opposite
  face, or past it, puts every point on the anchor plane, which removes their spread along that
  axis. With Alt the plane is through the box center. The scale is measured from the points, not
  from the 0.05 minimum box, so points already on one plane across the axis stay there.
- A rotate or scale also turns and resizes the Bezier handles of the selected spline vertices, so
  one selected vertex can be turned in place. Banking and width are not changed.
- Linked (anchored) spline vertices do not move. Selected Bezier or banking handles are not
  points: with only those selected, QuickTransform acts on the objects.
- A ledge moves through its eight corner offsets; its body between the ends follows the source
  road, so a long face or edge does not turn rigidly.
- Welded Greybox corners follow, Booleans are re-cut in draft during the drag, and pivots are
  recentered at the release, as in the Edit Mode drags. One undo step per drag.

**Priority over Edit Mode:** Quick Transform's controls come before Grey Primitive Edit Mode's.
While a mode key is held or an operation runs (`QuickTransform.OwnsInput`), Edit Mode hovers
nothing, starts no press, drag or click action, and drops a pending click action; an Edit Mode drag
already under way runs on. Edit Mode still draws its handles, without hover, and Quick Transform's
gizmos are drawn over them: its Scene View hook is kept after Edit Mode's
(`QuickTransform.DrawOverEarlierHooks`, called from `GPEdit.Subscribe`).

**Bounding Box:** follows Unity's tool handle rotation toggle (Local / Global,
`Tools.pivotRotation`), read while no operation runs; an operation keeps the alignment it
started with.
- **Global:** the smallest box on the world axes around the selection (the corners of every
  child renderer's mesh-local bounds, or the sub-object points). Face normals and edge
  directions, and so the move planes, rotation axes and scale axes, are the world axes. The box
  is refitted on the world axes during a drag; it does not turn with a rotate. An object's
  scale is still applied to its best-matching local axis (see R = Scale).
- **Local**, single selection: OBB aligned to object's local axes (encompasses all child
  MeshRenderers and SkinnedMeshRenderers via mesh-local bounds, not inflated renderer.bounds)
- **Local**, multi-selection: OBB using whichever target's rotation (or world axes) yields the
  smallest box around the selection; world axes win unless a rotation is ≥1% tighter
- Sub-object selection: see **Sub-objects** above
- Minimum extent clamped to 0.05 to prevent degenerate boxes

**W = Move:**

| Hover | LMB | RMB |
|---|---|---|
| Outside box | World XZ plane movement | — |
| Face | Movement locked to face plane | Movement locked along face normal |

**E = Rotate:**

| Hover | Behavior |
|---|---|
| Outside box | Rotate around world Y, center pivot |
| Face | Rotate around face normal, pivot = face center |
| Edge | Rotate around edge direction, pivot = grab point on edge |

- Ctrl held → snap to configurable increment (default 15°)
- Two rotation modes: **Radial** (default, angle follows mouse around pivot) and
  **Linear** (horizontal screen-space delta maps to degrees)
- Edge rotation warps cursor to circle perimeter (Windows only, via Win32 `SetCursorPos`)

**R = Scale:**

| Hover | Behavior |
|---|---|
| Side face (by screen quadrant) | Scale along face normal, anchor = opposite face |
| Y face (top/bottom) | Scale along Y, anchor = opposite Y face |

- Opposite face stays pinned via post-scale position correction
- Scale mapped to best-matching local axis via `GetBestLocalAxis`
- **Alt held during the drag = symmetrical scale.** The anchor becomes the bounds center
  captured at press: in single-axis scale the dragged face still follows the mouse and the
  opposite face moves the same distance the other way; uniform scale (RMB) grows around the
  center. Alt can be pressed or released mid-drag; the result is recomputed from the
  drag-start state each time, and both moving faces are highlighted
- **Alt + Shift = symmetrical on both horizontal axes.** While Alt is held, Shift on an X or
  Z face drag also scales the other horizontal bounds axis by the same factor around the
  center (footprint proportions are kept; Y is unchanged), and all four side faces are
  highlighted. A Y face drag has no second axis. Shift can be held from the press or pressed
  mid-drag

**Shift + W/E:** Duplicate selection first, then transform the duplicates. Scale (R) never
duplicates; Shift is its second-axis modifier. Sub-objects are never duplicated.

**Settings (`EditoolsSettings.quickTransform*`, QuickTransform foldout):**

| Setting | Key | Default |
|---|---|---|
| Enabled | `QuickTransform_Enabled` | true |
| Edge hover threshold | `QuickTransform_EdgeHoverPx` | 10px |
| Circle radius (rotation gizmo) | `QuickTransform_CircleRadius` | 1.2 |
| Linear rotation mode | `QuickTransform_LinearRot` | false |
| Linear rotation sensitivity | `QuickTransform_LinearRotSens` | 0.5 |
| Rotation snap angle | `QuickTransform_RotSnapAngle` | 15° |

**QuickTransformConfig (ScriptableObject):**
- `CreateAssetMenu`: "BlockBuster/Quick Transform Config"
- Only holds `upAxis` (Vector3, default `Vector3.up`)
- Looked up via `AssetDatabase.FindAssets("t:QuickTransformConfig")` with 1s retry cooldown

**State Machine:** `Phase.Idle` → `Phase.Ready` (mouse down, waiting for drag threshold of 3px) → `Phase.Dragging` (actively transforming)

**Undo:** Full undo support via `Undo.RegisterCompleteObjectUndo` + `CollapseUndoOperations`.
Mid-operation undo/redo resets to `Phase.Idle` to prevent stale snapshot application.

**Visual Feedback:**
- Wireframe box with semi-transparent face highlights (color-coded by mode)
- Scale faces colored by axis (R/G/B for X/Y/Z)
- Rotation: circle gizmo + reference line + dynamic angle line, degree label when Ctrl-snapping
- World-space gizmo preview when hovering outside the box (shows XZ plane for move, Y disc for rotate)

### 5. SnapToSurface (Editor, `Alt+A`)

Enters a modal snap mode for placing objects on surfaces.

**Workflow:**
1. Select object(s), press `Alt+A`
2. Mouse tracking begins — cursor raycasts against all scene `MeshFilter` geometry
3. Uses Möller–Trumbore triangle intersection (not Physics raycasts) for precision
4. The preview follows the mouse and aligns the active object to the surface normal. Unity's Center mode snaps the selection center. Pivot mode snaps the active object's pivot. Disable **Use Center/Pivot** in the Snap To Surface settings to always snap the pivot. Other selected objects keep their poses relative to the active object (one undo step for all).
5. Press LMB to place. Drag left/right to rotate around the Y axis through the snap point (Z with Align Z enabled). Hold Ctrl to snap to 15-degree increments. Release LMB to finish.
6. Right-click cancels (performs `Undo.PerformUndo` to revert)

### 6. SelectMaterial (Editor, `I+Click`)

Hold I and left-click in the Scene View to select the material of the renderer
under the cursor (first material slot). The material is pinged in the Project window.

- `I + LMB` — select material (replaces selection)
- `I + Shift + LMB` — add material to current selection
- Custom white eyedropper cursor with black outline shown while I is held
- Uses `HandleUtility.PickGameObject` (GPU picking, no mesh raycasting)
- Gate: `EditoolsSettings.selectMaterialEnabled` (default true); the Scene View hook is held only while enabled

### 7. SceneCameraUndo (Editor, `Shift+Z` / `Shift+Y`)

Undo/redo for Scene View camera position.

- `Shift+Z` — undo camera move
- `Shift+Y` — redo camera move
- Per-SceneView history stacks (max 32 entries)
- Settle delay of 0.15s before committing camera state (avoids recording every frame during orbit)
- Stores: pivot, rotation, size, orthographic mode

### 8. CopyPasteTransformComponent (Editor)

Transform clipboard operations:
- `Alt+Ctrl+C` — copy local position, rotation, scale
- `Alt+Ctrl+V` — paste (with undo support)
- `Alt+Ctrl+X` — reset transform to identity (with undo support)

### 9. MassRename (Editor, `F2`)

Batch-rename multiple selected objects (Hierarchy) or assets (Project view).
Triggered by `F2` when two or more items are selected. Single-item F2 falls
through to Unity's default inline rename.

**Workflow:**
1. Select multiple items in Hierarchy or Project view
2. Press F2 → Mass Rename window opens
3. Configure rename settings → live preview updates
4. Click Rename → changes applied with full Undo support

**Settings (applied in order on original alphabetical sort):**

| Setting | Description | Default |
|---|---|---|
| Replace A with B | Find/replace with glob wildcard support (`*` = any chars) | Auto-detected shared prefix |
| Remove Prefix | Trim N characters from start | 0 |
| Remove Suffix | Trim N characters from end | 0 |
| Add Numbering | Append zero-padded index (by count of items) | Off |

**Order of operations:**
1. Sort items alphabetically (original names)
2. Apply find/replace (step 1)
3. Apply prefix removal (step 2)
4. Apply suffix removal (step 3)
5. Re-sort alphabetically by new names
6. Apply numbering (step 4) — zero-padded to fit item count (e.g. 001 for 453 items)

**Auto-prefix detection:** On open, scans selected names for the longest shared
prefix, trimmed to the last word boundary (space, underscore, dash). Pre-fills
both find and replace fields. If no shared prefix exists, both fields start empty.

**Undo:** All renames (both hierarchy and asset) are grouped into a single undo
operation via `Undo.CollapseUndoOperations`. Asset renames use
`AssetDatabase.RenameAsset` wrapped in `StartAssetEditing/StopAssetEditing`.

**Gate:** `EditoolsSettings.massRenameEnabled` (default true).

### 10. QuickAccess (EditorWindow)

Gate: `EditoolsSettings.quickAccessEnabled` (default false). On keeps the window open and the
shortcuts live; off closes it. The window opens and closes on the next editor update, never inside
the overlay, undo or settings callback that changed the gate. Closing the window by hand turns the
gate off: `OnDestroy` checks on the next editor update and turns it off only when no instance is
left and no window is maximized, so layout loads, maximize and editor quit keep it on.

User-curated quick-access panel for frequently used scene objects and project assets.
Opens via `Tools > Editools > Quick Access`.

**Two sections:**
- **Scene** — references to GameObjects in the active scene. Saved per-scene, local.
- **Project** — references to files, folders, and assets. Saved per-project, local.

**Interactions:**
- Drag from Hierarchy/Project → drops anywhere in the window, auto-classified into the
  appropriate section (bottom of list). Root-level handler catches external drops;
  section handlers only handle internal reorder (with `StopPropagation`).
  Multiple objects dragged together → single multi-object item ("N Objects").
- Click → selects and pings the object. Multi-object items: selects all objects.
  Folders: navigates the Project window (selects folder in left tree with yellow ping,
  shows contents in right column) via reflection into
  `ProjectBrowser.ShowFolderContents` + `m_FolderTree.Frame(id, true, ping: true)`.
  `PingObject` is avoided — it navigates to the parent folder instead.
- Double-click → opens the asset (`AssetDatabase.OpenAsset`)
- Right-click → removes from list (undoable). Also removes associated selection group.
- Drag within section → swaps position with hovered item (two-item swap, not list shift)
- Drag outside window → standard Unity `DragAndDrop` (like dragging from Hierarchy/Project)
- Ctrl/Cmd+click → additive selection (multi items: toggle all objects in/out)

**Multi-Object Items:**
- ID format: `multi:subid1|subid2|subid3` where each sub-id uses standard encoding
- Display: italic "N Objects" label with first object's icon; tooltip lists first 5 names
- Created when: dragging multiple objects to QuickAccess, or saving a selection group (Ctrl+N)

**Selection Groups (0-9):**
QuickAccess owns its own selection groups — no interaction with Unity's built-in
Save/Load Selection. Groups are stored directly in EditorPrefs (no probing, no undo pollution).
- **Ctrl+1..0** → save current `Selection.objects` to group slot 1-10
  - Creates multi-object item if multiple objects selected
  - Mixed selections (scene + project) split into two items, both get same badge
  - Automatically adds item(s) to QuickAccess lists
  - Clearing an empty selection on a slot removes the group
- **1..0** → recall group (sets `Selection.objects`). Suppressed when editing text fields.
- Both shortcuts work globally via `[Shortcut]` attributes, even when QuickAccess is closed.
- Badge display: slot 0→"1", slot 8→"9", slot 9→"0" (matches keyboard layout).
- Deleting a QuickAccess item also removes its selection group.

**Persistence:**
- JSON files under `UserSettings/QuickAccess/` (per-project, per-machine, git-ignored), written
  atomically by `QuickAccessStore`. Older EditorPrefs data is migrated once on load.
- `<sceneGuid>.json`: scene item list, selection groups, view anchors.
- `_project.json`: project item list.
- Scene objects stored via `GlobalObjectId` (survives renames — uses scene GUID + local file ID).
  Falls back to path-based `gameObject:` format for unserialized objects. Project assets use
  `guid:` prefix (same as LRUAssets). Legacy `gameObject:` entries still resolve for backward compat.

**Scene lifecycle:** Scene list reloads on `EditorSceneManager.activeSceneChangedInEditMode`.
On scene change, old scene data is defensively saved under its explicit key before clearing,
and `Undo.ClearUndo(this)` is called to prevent stale undo records from writing old-scene
items to the new scene's prefs key.

**Design constraints:**
- `IsSceneObject` must reject prefab stage objects (same guard as `ObjectToID`) —
  otherwise they get `instance:` IDs that die on domain reload.
- Static code paths (e.g. `SaveSelectionGroupWithoutWindow`) must capture `PrefKeyScene`
  once at entry — the computed property depends on the active scene at call time, which
  can change mid-frame in edge cases.

**Files:**
- `Editor/QuickAccess/QuickAccess.cs`
- `Editor/QuickAccess/Resources/QuickAccess.uss`

### 11. SceneViewFpsCounter (Editor)

Live FPS overlay in the top-left corner of each Scene View.

- Hooks into `SceneView.duringSceneGui`, samples delta time on `EventType.Repaint` only
- Per-SceneView state via `Dictionary<int, FrameData>` keyed by `sceneView.GetInstanceID()`
- Rolling average over 60 samples, displays average FPS and frame time (ms)
- Rendered as IMGUI label inside `Handles.BeginGUI()` with semi-transparent black background
- Gate: `EditoolsSettings.fpsCounterEnabled` (default true); drawn while `fpsCounterShown` (toolbar toggle / menu row)
- Continuously calls `sceneView.Repaint()` to keep the counter updating

### 11a. SceneViewVertexCounter (Editor)

GPU vertex count readout under the FPS counter in each Scene View: whole scene, Scene View frustum, and selection (with children, frustum ignored).

- Counts one draw per material slot using the submesh's vertex range (`SubMeshDescriptor.vertexCount`); slots beyond the submesh count redraw the last submesh. Mesh vertex counts already include hard-edge / UV-seam splits; unused attributes (tangents, UVs) don't change the count.
- Only Mesh / Skinned Mesh Renderers that draw: enabled, active, not `forceRenderingOff`, not Shadows Only, and in the LODGroup level the Scene View camera selects (screen relative height, `QualitySettings.lodBias` / `maximumLODLevel`). Disabled LODGroups don't filter.
- View count also skips objects hidden by Scene Visibility. In a Prefab Stage only the prefab contents are counted.
- Driven from `EditoolsOverlay`'s scene GUI while the overlay is displayed. Recounts lazily: hierarchy / object changes, undo, selection, prefab stage and play mode changes mark it dirty; camera changes are detected on repaint and throttled to 10 Hz.
- `EditoolsOverlay.CaptureSceneView` calls `DrawToCapture` to burn the readout into captured screenshots.
- Gate: `EditoolsSettings.vertexCounterEnabled` (default true); drawn while `vertexCounterShown` (toolbar toggle / menu row)

### 11b. DistanceSelect (Editor)

Adds GameObjects near the selection to the selection. Activated by `[Shortcut("Editools/Distance Select")]` (Ctrl+=) or the Editools toolbar button / settings menu row; activation also shows the `DistanceSelectOverlay` panel (From / To / Interval / Aggregate, Select, Close).

- Distance modes for From (selected objects) and To (candidates): Pivot, Bounding Box (own `Renderer.bounds`), Mesh (own MeshFilter / SkinnedMeshRenderer surface, skinned meshes baked). Objects missing the needed data are skipped.
- Candidates: every active GameObject in the loaded scenes (or the open Prefab Stage) not hidden from the Hierarchy and not already selected.
- Aggregate on: each activation searches one interval from the current selection. Off: the search runs from the original selection at `interval * step`; the step grows while the selection is still the one the last step produced, otherwise a new search starts from the current selection.
- Mesh distance: each mesh's vertices against the other's triangles, both ways, through a per-mesh uniform triangle grid (cell size >= search distance). Surfaces crossing without a vertex near the other surface are missed. Broad phase rejects by world AABB gap first.
- Entire Prefabs: each found object is replaced by its outermost enclosing prefab instance root that contains none of the search's source objects (origins, or the selection in aggregate mode). Model prefabs are skipped as roots. Objects with no such root are selected as they are.
- Reset Selection (panel button): selects only the search's origin objects (the selection when the search started, in either mode) and ends the search. Enabled while a search has origins on record.
- Settings in `EditorPrefs` (`Editools_DistanceSelect_*`); interval defaults to 0.5.

### 11c. AltDeselection (Editor)

Separates Scene View click selection into an add modifier and a remove modifier. Off by default (`EditoolsSettings.altDeselectionEnabled`); Scene View hooks held only while enabled.

- `Ctrl + LMB` (no drag) — adds the first *unselected* object under the cursor (selection base, i.e. prefab root). Selected hierarchies are passed to `PickGameObject` as `ignore`, so a selected object in front does not block the click. Unity's own Ctrl+click toggle is suppressed.
- `Alt + LMB` (no drag) — removes the first *selected* object under the cursor: picks front to back with a growing `ignore` list until a selected hierarchy is hit, then removes that object and every selected ancestor. Alt+drag orbit, box selection and Shift+click are untouched.
- Mechanism: the click is recorded (and picked) on `MouseDown` in `duringSceneGui`; the release is handled in `beforeSceneGui`, which runs before `RectSelection`. In Unity 6 modifier+click picking is a mouse `[Shortcut]` that fires on release and sends the `SceneViewPickingEventCommand` command event to the view; the Add path `Use()`s that command, which is what stops Unity's toggle. The Remove path acts on `rawType == MouseUp` (the orbit clutch consumes the real event).
- Click validity: cursor moved <= 6 px (Unity's click/box threshold). Camera movement is not checked — the orbit tool rotates on any Alt+drag, so a few-pixel nudge is still a click. Only Escape cancels on `KeyDown`; a held modifier auto-repeats `KeyDown`.
- `HandleUtility.PickGameObject(..., ignore, filter)` with a `filter` is not positional (returned the last selected object regardless of cursor) — do not use it for picking among the selection.

### 11d. ObjectDisplayToggle (Editor)

`Y` cycles the selected objects through display states: Normal → Bounding Box → Greybox (Greybox objects only) → Outline → Normal. On by default (`EditoolsSettings.objectDisplayToggleEnabled`). Turning it off returns every object to Normal. The overlay button cycles the selection like `Y`.

- Bounding Box: geometry hidden; the enclosing box of every child `MeshFilter` / `SkinnedMeshRenderer` (mesh-local bounds, in root-local space) drawn as 12 lines that follow the root transform.
- Greybox: only offered when the object has a `Greybox` component; geometry hidden; the Greybox's 12 corner edges drawn (`GetWorldCorners` read each Layout, so edits show live).
- Outline: geometry hidden; the mesh silhouette drawn as lines: open boundary edges plus edges whose two faces differ in facing toward the Scene View camera (perspective or orthographic). Vertices are merged by position so split vertices (hard normals, UV seams) share one edge. Skinned meshes draw in bind pose. Adjacency is built once when the state is entered; facing is evaluated per Layout.
- Lines are `Handles` drawn on `Repaint` in `duringSceneGui` in two passes: `zTest = LessEqual` at full opacity, then `zTest = Greater` at 50% opacity, so they show with Gizmos off and remain visible through other geometry. World-space lines are refreshed once per `Layout` and shared by the Repaint and the picking distance.
- Click selection: each object's lines are a Scene View control (`HandleUtility.AddControl` with the pixel distance to the nearest line). A left click within pick distance captures `hotControl` on MouseDown, which also stops Unity's own picking for that click; the release selects the object (plain click sets, Shift adds, Ctrl/Cmd toggles; Alt is left to orbit). Unity's picking does not hit `forceRenderingOff` renderers, so this is the only way to click-select a toggled object in the Scene View.
- Inactive objects: an object (or, in Outline, a child mesh) that is not `activeInHierarchy` draws nothing and cannot be click-selected, matching its hidden geometry. The Bounding Box is computed when the state is entered and still includes inactive children.
- Selection display: lines of an object that is selected, or under a selected ancestor, draw in the selection color (orange) and, for box edges, one pixel wider.
- Hiding uses `Renderer.forceRenderingOff` (not serialized, no scene dirtying, no prefab overrides). Renderers already hidden by another system are left alone and not restored. The state lasts until the scene is reloaded; it is dropped on domain reload and when entering Play mode (`forceRenderingOff` would otherwise carry into Play).
- A mixed selection moves to the state after the active object's state, so one press lands every selected object on the same state; an object the state does not apply to (non-Greybox asked for Greybox) takes the next applicable state.
- `[Shortcut("Editools/Object Display Toggle", KeyCode.Y)]` is global (a Scene View context only fired while the Scene View had focus / the cursor; elsewhere Unity's `Y` switched to the Transform tool). `ClaimShortcutBinding` unbinds every other shortcut that shares the tool's binding (Unity's `Tools/Transform`) in the active shortcut profile; the default profile is read-only, so an `Editools` profile is created and activated when needed. It runs from `EditoolsOverlay.OnCreated` (one-shot `EditorApplication.update`) and when the settings row is turned on; each unbind is logged. Disabling the tool does not restore the unbound shortcuts (Edit ▸ Shortcuts).
- No `[InitializeOnLoad]`: the shortcut and the overlay are the entry points; the `duringSceneGui` hook, `beforeAssemblyReload` and `playModeStateChanged` are subscribed only while at least one object is in a non-Normal state.

### 11e. SelectionUndo (Editor, `Alt+Z` / `Alt+Y`)

Undo/redo for object selection only, separate from Unity's action undo stack. On by default (`EditoolsSettings.selectionUndoEnabled`); `Selection.selectionChanged` is subscribed only while enabled and the overlay is displayed.

- `Alt+Z` - restore the previous selection; `Alt+Y` - restore the next one. Global `[Shortcut]`s (`Editools/Selection Undo`, `Editools/Selection Redo`) so they fire with the Project window focused as well.
- Every `Selection.selectionChanged` is recorded as a snapshot of `Selection.objects` (scene objects or assets; an empty selection counts, so Alt+Z restores after deselect-all). Max 64 entries; a new change clears the redo list.
- A restore is detected by comparing the reported selection with the history top (set equality), not by a timing flag, so it is never recorded and never clears redo.
- Objects deleted since the snapshot are dropped on restore; the history top is replaced with what was actually applied.
- History is static memory: lost on domain reload. Unity's own Ctrl+Z restoring a selection is recorded as a new entry.

### 11f. FBX Export (Editor)

Bakes every `MeshFilter`+`MeshRenderer` and `SkinnedMeshRenderer` under the selection (inactive included, skinned in their current pose) to one **binary FBX 7.4** file chosen in a save dialog. Gate `EditoolsSettings.fbxExportEnabled`; toolbar dropdown / settings-menu row open `FbxExportPopup` (topology, quad max angle, Export button). Options `fbxExportQuads` / `fbxExportQuadMaxAngle` are also in the settings inspector foldout.

- Pure C# writer (`FbxMeshExporter`), no SDK or native DLL. Geometry is baked to world space with X mirrored and winding flipped (Unity's own exporter convention); every Model node sits at identity, no hierarchy, no skinning, no materials. Units are meters (`UnitScaleFactor` 100).
- Vertices are welded by local position so the mesh imports as one connected object; normals, tangents, vertex colors and every populated UV channel are written per polygon corner, which keeps the seams.
- Quads: adjacent triangle pairs are merged when the shared diagonal is not a UV / normal seam and the quad is convex with face normals within the max angle; the rest stay triangles. Non-triangle submeshes and non-readable meshes are skipped with an error.
- Document layout matches the Autodesk SDK so 3ds Max / Maya accept the file: `FBXHeaderExtension` with `SceneInfo`, top-level `FileId` / `CreationTime` / `Creator` (the fixed, mutually consistent set Blender's exporter uses), `GlobalSettings`, `Documents`, `References`, `Definitions` with `FbxNode` / `FbxMesh` property templates, `Objects`, `Connections`, `Takes`, and the SDK footer (footer code, pad to 16, version, magic). Empty nodes get a null record like nested lists do.
- A file saved inside `Assets/` is imported and revealed afterwards.

### 11g. SelectCousins (Editor, `Alt+S`)

Adds the cousins of the selected scene objects to the selection: for each selected object, its one counterpart under each of its parent's siblings. For a row of houses each with a Door child, Alt+S on one Door selects the Door of every other house. On by default (`EditoolsSettings.selectCousinsEnabled`); global `[Shortcut("Editools/Select Cousins")]` plus an optional toolbar button / settings menu row that runs the same thing.

- Per selected object: the path from an ancestor down to the object is followed from each of that ancestor's siblings, never the ancestor itself, so the object's own siblings are not cousins and an uncle contributes at most one object per selected object. Level 1 is the parent; when a level finds no object outside the current selection the search climbs one ancestor and tries the longer path. It stops after the level whose uncles are the other scene roots. A root object has no parent and so no cousins.
- One step of the path: the child with the exact name is taken (the n-th of them when the original is the n-th among its exact-name siblings); otherwise the child at the same position among the similarly named ones. No match at any step means no counterpart under that uncle.
- Similar name: the name with its duplicate suffix stripped, compared case-insensitively. Stripped: any number of trailing ` (n)` groups, or a trailing number with its separator (`Door (1)`, `Door_02`, `Door.003`, `Door2` are all `door`). A name that is only a number keeps itself.
- Inactive objects are matched; objects hidden from the Hierarchy are skipped and not counted. The search stays in the object's own scene (prefab stage included). Project assets in the selection are ignored.
- Additive: the current selection stays, counterparts are appended; nothing is replaced. No state between presses: a second press, with the first level now entirely selected, climbs naturally. Logs the number of objects added.

### 11h. QuickPlay (Editor)

Toolbar toggle / settings menu row. While on, entering Play mode skips the script domain reload, so Play starts faster. Gate `EditoolsSettings.quickPlayEnabled` (default true); on/off state `quickPlayActive` (default off, per user).

- Static state is not reset between Play sessions while it is on. Turn it off for one Play to get a full reload.
- The project's Enter Play Mode settings (`ProjectSettings/EditorSettings.asset`, shared) are changed on `ExitingEditMode` (Domain Reload disabled, other flags kept) and put back on `EnteredPlayMode`, so the committed values are unchanged. The original values are held in `SessionState` until restored.
- `EditorApplication.playModeStateChanged` is subscribed only while enabled, on and the overlay is displayed; hiding the overlay turns the behaviour off.
- A tool outside Editools that writes `EditorSettings.enterPlayModeOptions` during the same transition can override it.

### 12. Greybox (Runtime + Editor)

Deformable box primitive for level blockout. Created via `GameObject > 3D Object > Greybox`.

All new Grey Primitives are placed below a Grey Primitive Manager. Creation keeps a designated
parent already below a manager; otherwise it uses the scene's Primary manager, falling back to
the nearest manager by hierarchy distance in the same scene or prefab stage. Checking Primary
clears the previous Primary in that scene. If no manager exists, creation adds `Geometry` at world origin with a
manager. The manager and primitive share the creation Undo step.

**Runtime component (`Greybox.cs`):**
- Stores `Vector3[8] _corners` in local space — the 8 deformable corners of the box
- Corner encoding: `bit0=+X, bit1=+Y, bit2=+Z` (matches QuickTransform's box convention)
- **Pivot at center-bottom**: default Y range `[0, 1]`, XZ range `[-0.5, 0.5]`
- Auto-requires `MeshFilter`, `MeshRenderer`, `MeshCollider`
- `RebuildMesh()` — 6 quads × 2 triangles = 12 tris; per-face vertices for flat normals; updates both `MeshFilter.sharedMesh` and `MeshCollider.sharedMesh`
- UVs: per-face, scaled by `_uvTileScale` (default 0). At 0 the render mesh has no UVs, unless a Planar UV projection is set (then 0 acts as 1). A boolean result follows its subject Greybox's scale; cut faces made by an Operator that has UVs (a road, a ledge or a pipe) keep that Operator's UVs instead, and give the result UVs even at scale 0
- Collider twin (Greybox, boolean result, compound): positions and one triangle list only — no normals, UVs or submeshes, vertices welded by position. A scene save drops the twin of a plain scene object that has no MeshCollider and is not a part of a compound (`GreyPrimitive.ClearStaleColliderMesh`); the next rebuild, or Set Collider, bakes it again. Prefab bakes always keep it
- **Auto Convex** (`GreyPrimitive.RebuildMesh`): each rebuild sets `MeshCollider.convex` from the shape. Convex is enabled only for a Greybox with at least 2 visible faces (`IsFaceVisible`; one face has only coplanar corners), Flip Faces off, no Boolean (not a Subject, not owned by a Boolean Result or compound), and corners forming a convex shape with volume. Hidden faces are allowed: the hull is cooked from the visible faces' corners, so it stays inside the box, behind every visible face (`Greybox.ConvexHullStaysInsideShape`: the corners of the other faces are on or behind every face, tested on both diagonals of the face, tolerance 1e-4 of the corner bounds diagonal; a non-planar face is accepted while its fourth corner is within 0.1 of that diagonal from the plane of the other three, and the hull then covers the fold along the face's diagonal; a collapsed face is allowed). Every other shape and type gets it disabled. During an edit drag it is disabled and decided by the drag-end rebuild. Switch: `EditoolsSettings.greyAutoConvex` (Grey Primitives > Auto Convex, default on), overridden per primitive by `_autoConvex` (Use Editools Setting / On / Off). Off never writes the flag. Trigger colliders are never changed. Nothing rebuilds on load, so an existing primitive gets the flag on its next rebuild
- `GetWorldCorners()` — returns 8 corners transformed to world space (used by QuickTransform)
- **Mesh persistence** (`GreyPrimitive.PrepareBakeTargets` / `PersistBakedMeshes`, all push-based at bake time — nothing rebuilds on load or domain reload):
  - Scene-owned (plain scene object, prefab instance in a scene, unpacked instance) → meshes serialized scene-embedded and rewritten in place on rebake; a duplicated or pasted object splits off its own meshes when it is created (`GreyPrimitive.SplitSharedSceneEmbeddedMeshes`, from the `CreateGameObjectHierarchy` change event), and any primitive whose mesh another primitive still references splits off on its next rebake
  - Prefab-owned (prefab stage, or the asset itself) → meshes embedded inside the prefab file itself as sub-assets (render mesh + collider twin) — no external mesh files; `_meshOwnerGuid` (prefab GUID) marks ownership; instances reference the embedded bake through the prefab
  - **Prefab Mode relink**: Prefab Mode loads the prefab's Mesh sub-assets as stage-owned copies (on open and on the reload after a save), and a stage save writes references to those copies as `{fileID: 0}`. `GreyPrimitiveSaveHook` hooks `PrefabStage.prefabStageOpened` (plus the stage already open after a domain reload) and points each stage primitive's `_mesh` / `_colliderMesh` / `MeshFilter` / `MeshCollider` back at the asset's meshes (`GreyPrimitive.RelinkStageMeshes`, primitives paired with the asset's by hierarchy order). No serialized change and no dirtying; in-place rebakes then write into the embedded meshes. Relinking at save time would be too late: other `prefabSaving` hooks (Kanbass's legacy mesh sweep) compare the stage's meshes with the file's first
  - **Rebaking a prefab instance never touches the prefab**: the bake forks off the prefab's embedded mesh to a fresh scene-embedded one, and the changed references (`_mesh`, `MeshFilter`/`MeshCollider`) serialize as regular prefab instance overrides — revert restores the prefab's bake, other instances are unaffected. The same fork rule holds mid-drag (`EnsureLiveMeshTargets`), so a drag on an instance can't deform the shared bake in memory
  - **Applying instance overrides re-bakes the prefab** (`GreyPrimitiveApplyGuard`): an applied local bake leaves the prefab's mesh references null (a prefab file can't reference scene meshes), so the guard records primitives whose prefab bake is invalid (`PrefabAssetBakeIsValid`, on `PrefabUtility.prefabInstanceUpdated`) and re-bakes them on the asset once the operation has finished (`prefabInstanceApplied` for Apply All and component/property applies, `Undo.undoRedoPerformed` for undo/redo of an apply), then sweeps grey bake meshes orphaned in the file (name-gated to `Grey*` and unreferenced under the root — foreign mesh sub-assets are never touched). Re-baking while Unity is still updating instances would make it record the other instances' nulled references as `{fileID: 0}` overrides. After Apply All, the applied instance reverts its remaining mesh-reference overrides (`GreyPrimitive.RevertLocalBakeIfUnmodified`, only when no other property of the primitive is overridden) and shows the prefab's new bake; other instances end with no overrides
  - **Remove Unreferenced Grey Meshes** (`GreyMeshOrphanSweep`, `One Hamsa/Editools/Greybox/` and the Assets context menu): removes grey bake meshes no object under the root references from the selected prefabs (or every prefab under selected folders) - leftovers of older bakes. Same name gate and keep-set as the apply guard's sweep, which calls the same code; the command also keeps meshes another scene, prefab or asset references by `fileID` + prefab guid (text scan of `Assets/`), lists what it would remove and asks before removing. Skips a prefab open in Prefab Mode.
  - Duplicates split off automatically: a duplicated object inside the same prefab root is detected by reference-sharing scan, a duplicated prefab file by GUID mismatch; a superseded mesh embedded in the same prefab is removed on split so sub-assets don't accumulate
  - Dirty embedded meshes are written to disk only on scene/prefab save (`GreyPrimitiveSaveHook`, hooks both `sceneSaved` and `PrefabStage.prefabSaved`; a prefab stage save carries them with the file; its `sceneSaving` / `prefabSaving` hooks drop unused collider twins first) — inspector drags never hit the disk per tick

**Editor (`GreyboxSettings.cs`):**
- `GreyPrimitiveSettings.DefaultMaterial` — `EditoolsSettings.greyDefaultMaterial` (Grey Primitives foldout)
- `GreyboxSettingsPopup` — single material field, accessible from Editools Settings ▸ Greybox
- `GreyboxSettings.PlaceGreybox(pos, rot, parent)` — shared creation helper used by both menu item and shortcut
- Menu item (`GameObject > 3D Object > Greybox`) — creates at origin with identity rotation
- **Ctrl+G shortcut** (`GreyboxCreationShortcut`, context = `SceneView`, gated by `GreyPrimitiveSettings.CanCreate`):
  - Creates a Greybox at the Scene View pivot and starts Snap To Surface (§5).
  - Full undo via `Undo.RegisterCreatedObjectUndo`

**Editing — Grey Primitive Edit Mode (not QuickTransform):**
- Per-element Greybox editing — face toggle, edge deform, face extrude — lives in Grey Primitive
  Edit Mode (§13). QuickTransform has no Greybox-specific path: it treats a Greybox like any other
  object (whole-object move/rotate/scale on its renderer-derived OBB), and moves sub-selected
  faces, edges and corners as points Edit Mode hands it (§4 Sub-objects).
- Edit Mode uses `GetWorldCorners()` for edge/face hover math. Corners are local-space, so a
  world-space drag delta is converted via `InverseTransformVector` before being written back.
- After heavy corner deformation the OBB QuickTransform uses for rotate/scale may not perfectly
  hug the geometry — acceptable for blockout.

**Greyquad (Runtime `Greyquad.cs` + Editor `GreyquadSettings.cs`):**
- Flat quad sibling of Greybox: unit 1×1 quad in the local XZ plane, **pivot at center**, surface
  normal = local +Y; size comes from the transform scale (creation default in Editools Settings ▸
  Greyquad, `Editools_Greyquad_DefaultSize[XZ]`)
- Subdivides by the same rules as Greybox: `GreyPrimitiveManager.VertexDensity × SubdivisionMultiplier`
  applied to the world-space edge lengths per axis
- **Never gets a MeshCollider** — hardcoded at creation via a `PlacePrimitive` override,
  regardless of the shared pref; material, static flag, and layer follow the shared
  grey-primitive defaults
- **Cast Shadows per type:** Editools Settings has a Cast Shadows default in each type's
  section (Greybox, Greypipe, Greyroad on; Greyquad off), read by `PlacePrimitive<T>`
  (`GreyPrimitiveSettings.DefaultShadowCasting<T>()`). Extrusions and splits use the Greybox
  value; ledges and branch roads copy their source road's renderer (a new ledge keeps the
  default material; a split ledge's new piece copies the ledge's)
- Created via `GameObject > 3D Object > Greyquad` or **Ctrl+Q** (spawns at scene-view pivot and
  enters the SnapToSurface flow, like the other creation shortcuts)
- No Grey Primitive Edit Mode sub-elements — whole-object transforms only

**Cell size (all Grey Primitives).** Every surface is divided by one rule,
`GreyPrimitive.Segments(worldLength, density)`: cells = max(1, round(world length x density)),
with density = `VertexDensity x SubdivisionMultiplier` (times the type's own multiplier). At
density 1 a cell is about one world unit on every primitive; at density 0 a surface is one cell.
Lengths are world lengths, so the object's scale counts.

- **Greyroad, along the path:** each spline segment gets Segments(world length of the segment,
  density x Length multiplier) ring steps, and one per 5 degrees it turns (bend plus banking
  change) at least, times the Length multiplier, so a density of 0 leaves only the rings the
  bends need.
- **Greyroad, across:** the top / bottom faces and the side faces each get Segments(mean world
  length of that face's cross-section edges over the rings, density x Width or Side multiplier).
  The mean includes the per-vertex width / height multipliers and the corner offsets. Roads and
  ledges use the same rule.
- **Ledges, along the path:** a ledge takes its rings from its source road (see Ledges), so its
  ring spacing is the source's, not its own. Rings of its own would not line up with the
  source's on a bend and would open gaps between the two meshes.
- **Greypipe, along the path:** as a road, with one ring step per 15 degrees of turning at
  least, times the Length multiplier. The rings of a segment are evenly spaced by world distance.
- **Greypipe, the covered arc:** `Arc Start Degrees` to `Arc End Degrees` (0 to 360; angles run
  from the cross-section's local right toward its local up). 0 to 360 is a closed tube, anything
  less is an open slice. The slice runs up from the start to the end and wraps through 360 when the
  end is lower than the start (300 to 60 covers 120 degrees across the 0/360 boundary). Equal
  angles give the thinnest slice (1 degree). Old pipes saved with a single `Arc Degrees` load as
  start 0, end = that value.
- **Greypipe, around:** Segments(world circumference over the covered arc, density x Girth
  multiplier) sides, from the mean girth over the vertices and the object's mean scale, and never
  fewer than the pipe needs to look round (`Greypipe.RoundnessSides`: 4 sides at girth 0.3, 8
  at 1, 12 at 5, 2 more per doubling; scaled by the arc and the Girth multiplier, not by density).

**Greypipe shell.** `Shell Width` (Inspector and Scene View panel; local units, default 0) is the
thickness of the pipe's wall. At 0 the pipe is one surface with no thickness. Above 0
it is a hollow tube, and its render mesh is a closed solid:
- an **inner wall** `Shell Width` inside the outer one, on the same rings and sides, facing the
  path. Where the width reaches the ring's radius (a taper, a large value) the inner wall keeps a
  hole of 5% of that radius instead of closing;
- the **end of the wall** at an open end: a flat ring of quads between the two walls;
- with an **open arc** (Arc Start Degrees to Arc End Degrees covering less than 360), a flat face
  along each long edge of the arc,
  between the two walls;
- a **Start / End Cap** is a wall as thick as the shell: the outer disc at the end, and an inner
  disc where the cavity ends. A ring is added at that distance along the path, so a capped end of
  a shelled pipe has one more ring step than its density gives. Caps that leave no room for a
  cavity (shorter pipe than twice the width) make the pipe solid. On an open arc the outer disc is
  built in two parts, split at the inner wall's radius (`Shape.SplitsDiscs`): the arc's edge faces
  have a vertex there on every ring, and the disc meets them vertex to vertex.
New pipes take `Default Shell Width` from Editools Settings > Greypipe (0 unless changed).
`Double Sided` is not used with a shell (the inner wall is real geometry). Each surface (outer
wall, inner wall, each end, each arc edge) has its own vertices, so the edges between them stay
hard. One builder (`Greypipe.BuildSurfaces`) lists the surfaces as grids of quads and triangle
fans for both the render mesh and the Boolean solid.

**Greypipe UVs.** A pipe has the road's four controls, with the same meaning: `UV U Multiplier`,
`UV V Multiplier` (both 1), `UV U Offset`, `UV V Offset` (both 0), applied to every surface
(`Greypipe.Shape.WallUv` / `FlatFaceUv` / `ArcEdgeUv`). A Planar UV projection replaces them.
- **Walls:** U spans 0-1 round the covered arc, with no inset at the ends (a closed tube wraps
  without a jump); V repeats once per local unit of path length (`Ring.arcLen`, from the
  segments' length tables, so it does not change with the density). The texture is not mirrored
  on the side a wall is seen from: U runs against the side order on the outer wall and with it on
  the inner wall.
- **Closed pipe:** V is scaled to a whole number of repeats round the loop
  (`GreySplineMath.UvLoopFit`, shared with the road), so the texture has no seam; with gaps the
  stretch that crosses the first vertex runs on across it.
- **Flat faces at a ring** (end discs, the end of the wall, the inner discs of caps): a flat
  projection across the cross-section. U spans 0-1 across the outer wall's diameter, left to
  right seen from outside; V is the height above the outer wall's lowest point, in local units.
- **Arc edges:** U spans 0-1 from the path to the outer wall, V repeats by path length.
- `Double Sided` copies the UVs to the inward copy.

### 12a. Grey Symmetry Plane (Runtime + Editor)

`GreySymmetryPlane` makes the grey primitives under it in the hierarchy symmetric across a plane.
The plane is positioned by a separate child object, the **Plane Handle**
(`GreySymmetryPlaneHandle`): it passes through the handle and faces the handle's Z axis, so the
plane moves and rotates without the geometry. `Keep Back Side` selects which side is kept. It is
not related to the symmetric (Alt-drag) editing of Edit Mode.

**Use.** Create it with GameObject > 3D Object > Grey Symmetry Plane (or add the component to the
parent of existing geometry and press **Create Plane Handle**), parent the primitives under it,
place the handle, press **Update Symmetry**. The buttons are in the inspector of both objects.
Nothing updates on its own. **Clear** removes the generated objects and shows everything the last
update hid.

**Plane display.** The handle draws the plane (`Display Size`), an arrow toward the kept side and
a square at its center that selects the handle on click. It draws from `SceneView.duringSceneGui`,
subscribed in `OnEnable` / `OnDisable` (`[ExecuteAlways]`), so it shows with Gizmos off and does no
per-frame work. The fill is not pickable.

**What an update does.** Each visible primitive under the plane (active, renderer enabled) is
handled as its own object; nothing is merged.
- **Kept side:** a mirrored copy is created. The copy references the source's Mesh objects and
  materials, so no mesh is computed, and a rebuild of the source also changes the copy. A move of
  the source needs a new update.
- **Other side:** the primitive is hidden. Its GameObject is deactivated; when it is an ancestor
  of a kept primitive, its MeshRenderer and MeshCollider are disabled instead.
- **Crossing the plane:** the primitive is hidden and replaced by its kept half and that half's
  mirrored copy. The half keeps the vertices, triangle order, submeshes and materials of the
  source on the kept side. Triangles that cross the plane are cut along it, with interpolated
  normals and UVs. The cut is not capped. A collider mesh is cut the same way.
- `Plane Tolerance` is the distance within which geometry counts as lying on the plane.

**Generated objects.** They are under the child `Symmetry Output`, which takes the pose the handle
had at the update: `Cut` holds the kept halves,
`Mirrored` (Z scale -1) holds the mirrored copies. They are plain MeshFilter / MeshRenderer /
MeshCollider objects, not grey primitives, with the source's layer, tag, static flags and
renderer and collider settings. Scene View picking is disabled on them. Every update replaces
them, so an edit to them is lost: edit the sources.

**Limits.** An update runs in a scene only, not in Prefab Mode or on a prefab asset. Objects that
are not grey primitives are not mirrored and not hidden. A Transform cannot hold shear, so a
source under rotated, non-uniformly scaled parents is mirrored without it.

### 13. Grey Primitive Edit Mode (Editor, `Editor/GPEditMode/`)

A continuous, always-on editing layer for the **selected** Grey Primitive (Greybox / Greypipe /
Greyroad). When enabled it draws the type-specific gizmos and routes mouse input straight to the
primitive's sub-structure — no mode-key hold required. This is the home for all per-element Grey
Primitive editing; **QuickTransform handles whole-object transforms and, through
`GPEditSubSelectionTransform.cs`, moves, rotates and scales the sub-object selection** (§4
Sub-objects). The two coexist: Edit Mode consumes an event only when the cursor is over one of its
sub-elements, otherwise the event falls through to QuickTransform.

**Toggle:** `Alt+~` while the Scene View is focused and one or more Grey Primitives are selected
(`ShortcutManager`, rebindable in Edit ▸ Shortcuts). State is `SessionState`-backed — it persists
across selection changes for the editor session and resets on restart.

**Control grammar (shared across all three types):**
`LMB` = move; `Ctrl` = alternative coordinates; `Shift` = dominant-axis lock;
`MMB` = remove/reset; `RMB` = add/create; `Alt` = special action.

**Sub-object selection (`GPEditSubSelection.cs`).** Box faces, edges and corners, pipe / road
vertices with their Bezier and banking handles, and ledge faces, edges and corners are selectable. Ledge end
handles and a road's anchored (linked) first or last vertex are not.

- **Click:** LMB click selects one element (replacing the selection). Ctrl + LMB click adds or
  removes an element of the same kind; a different kind is ignored. A plain LMB click on no
  control clears the selection and is consumed (it does not pick another object); with an
  empty selection clicks reach Unity as before. Clicks while a Quick Transform key is held are
  left alone: with W, E or R held the selection is what Quick Transform transforms (§4
  Sub-objects).
- **Press vs drag:** an LMB press on a selectable element holds the Scene View control. Released
  within 3 px it is the click; past 3 px it starts that element's drag (same drag as before,
  measured from the press position). Ctrl held during a drag keeps its alternative-coordinates
  meaning.
- **One kind at a time**, across every selected primitive. Entries of deselected or deleted
  primitives are dropped. Cuts, extrudes and vertex inserts / deletes / prepends clear the
  selection. It is not part of undo.
- **Look:** selected elements are strong red and larger (`GPEditShared.Selected`); a selected
  box face is also filled red (`SelectedFace`).
- **Frame Selected:** F (and Shift+F) frames the selected elements instead of the whole objects
  (at least 1 m across; a selected Bezier or banking handle frames both handles of its vertex).
  With nothing sub-selected, F is Unity's own. Hooked through the primitive inspectors
  (`GreyPrimitiveEditor.HasFrameBounds`), so a selection mixing primitive types with no shared
  inspector gets Unity's framing.
- **Actions on a selection:** an action started on a selected element runs on every selected
  element of that kind; started on an unselected element it runs on that one alone and the
  selection is unchanged.

| Action on a selected element | Effect on the selection |
|---|---|
| Box face / edge / corner LMB drag | Local: each moves along its own axes by the lead's distances, and offsets add up on shared corners. Global: all move by the lead's world offset. Shift lock, Ctrl and Alt symmetry apply per element |
| Box face RMB drag (extrude) | Each face extrudes the lead's distance along its own forward axis. Linked extrusions of flush neighbours (same axis, shared edge) are welded side to side; faces at an angle stay separate |
| Box face MMB | Every selected face gets the clicked face's new visibility |
| Box face Shift+RMB click | Edit the subdivision multiplier for the clicked face only |
| Box edge RMB click (split) | Every selected edge's loop is cut at the same fraction; a loop already cut by this click is skipped |
| Spline vertex LMB drag | Same Local / Global rule as boxes; other splines are rebuilt and recentered too |
| Spline vertex MMB | All selected vertices are deleted |
| Bezier / banking LMB drag | Handles follow by the same rule / get the same angle change |
| Banking Ctrl + LMB drag (width) | Every selected vertex's road edge on the dragged side moves in or out by the same world distance |
| Bezier / banking MMB | All selected are reset (Ctrl + MMB on a banking handle resets their width) |
| Ledge face LMB drag | Every selected ledge face moves by the same distance (tilt and end drags stay single) |
| Ledge face MMB | Every selected face gets the clicked face's new visibility |
| Ledge edge / corner LMB drag | Same Local / Global rule as box edges and corners, across any number of ledges |

**Corners (boxes and ledges).** Every corner of a box (8) and of a ledge (4 at each end) has a small
handle (`GPEditShared.CornerPx` = 5 px hover, the size of the drawn dot; face handles win over corners, corners over edges).
LMB click selects it (Ctrl adds / removes), LMB drag moves that one corner: a box corner directly
(welded partners follow through the seam solver), a ledge corner through its corner offset. The
coordinates come from the three axes that meet at the corner (`VertexCoordinates`): in Local the
three edges at the corner, each continued out of the shape; in Global the object's own axes (the
box's local axes; a ledge's cross-section right / up / along the path at that end). The two more
horizontal axes (by world up) are the plane the corner moves in; Ctrl is the most vertical one.
Shift locks to one axis. Alt pressed during the drag also moves the corner across the shape along
the dominant movement axis, the opposite way. RMB and MMB do nothing on a corner.

Across all Grey Primitives, RMB/MMB click actions run only on release of the pressed button.
This includes box edge splitting and face hide/show, road/pipe vertex insertion and deletion,
Bezier resets, and road banking resets. An MMB press on any Edit Mode element takes the mouse:
the Scene View does not pan while it is held, and a release more than 3 px from the press does
nothing. An RMB click only observes the press: any drag cancels it and leaves Scene View camera
navigation available. Changing selection, leaving Edit Mode, losing focus, or using Undo
also cancels it. Actions that require dragging, including face extrusion and spline endpoint
extension, retain their drag behavior. Future RMB/MMB click actions must use this same handling.
The click stays bound to the pressed primitive and control, even when other selected objects
are drawn or hovered before release.

Hovering a movable control shows small blue coordinate arrows for its current LMB directions.
Greybox edge arrows sit at the cursor's projected point on the edge. Arrows replace the old
spline movement rectangles and up-axis gizmos. During a planar drag, Shift emphasizes the
chosen axis and strongly fades the other. Axis choice follows screen-space movement with
hysteresis, including non-perpendicular coordinate axes. Ctrl and Local/Global changes rebase
the drag without moving the geometry at the moment of switching.

The Scene View Local/Global setting chooses the coordinate frame:

| Control | Global | Local | Ctrl |
|---|---|---|---|
| Box face | Original signed object axis for that face | Current face normal | Move in the corresponding face plane |
| Box edge | Original two object axes across the edge | Current adjacent face normals | Move along the third axis |
| Road vertex/handle | World XZ plane | Vertex Bezier tangent and banking axis | Move along the plane normal |
| Road banking handle | World up | Vertex cross-section up | Held at drag start: road width (in / out along the handle). Pressed during a banking drag: move in the horizontal plane (Global: world XZ; Local: banking axis and tangent) |
| Pipe vertex/handle | World XZ plane | Existing pipe main plane | Move along the plane normal |

Spline endpoints move independently by default. Alt+LMB on an endpoint reshapes the interior
vertices with it. Banking handles follow the chosen coordinates and derive the banking angle
from the dragged position. MMB resets handles; inner vertices are smaller cubes than endpoints.
**Road width.** Ctrl held when an LMB drag on a road banking handle starts changes the road's
width at that vertex instead of its banking: only the dragged edge moves in or out along the
cross-section; the other edge and the spline stay in place. The vertex stores the result as
`widthMultiplier` plus `sideOffset` (the cross-section centre's shift from the spline along its
width axis, in base-width units; 0 = centred). The two edges are interpolated separately between
vertices, so an edge left in place stays in place along the road. Banking still rotates the
cross-section around the spline. Ledges, branch anchors, gaps and path frames use the shifted
centre. With Ctrl held, hovering a banking handle shows in / out arrows. A Ctrl click without a
drag is still the selection toggle. Ctrl + MMB on a banking handle resets the width to 1 and the
side offset to 0. This works on anchored (linked) vertices too.
**Vertex chamfer.** RMB-drag on an inner pipe / road vertex (not an end, which extends)
splits it into two vertices that slide apart along the original curve toward the neighbouring
vertices, by the distance the cursor has moved from the press (up to 90% of each segment). Both
vertices' handles are refit to their neighbours on every drag event and their banking is
blended toward the neighbour each one approaches. A press without a 3 px drag changes nothing.

**Face subdivision.** Shift+RMB on a box face handle opens a float field. Press Enter or
click outside to apply. Press Esc to cancel. The value multiplies the box density on both
axes of that face. Use 1 for the base density or 0 for no subdivisions.

RMB on a box face creates a linked extrusion; Alt+RMB creates an independent unlinked box.
Extrusion follows the face's forward axis in the selected Local/Global frame, preserving all
four base corners even on non-planar faces. Unlinked extrusions sit outside the linked/Boolean
group. After an unlinked extrusion only the new boxes are selected (the pressed face's box is
active); the source and any other selected objects are deselected. Alt retains Scene View
navigation away from these specific special-action controls.

**Symmetry (Alt pressed during a drag).** Pressing Alt after a drag has started makes the drag
also act on the opposite element; releasing Alt returns that element to its start state. Alt
that was already held at mouse-down keeps its special action (unlinked extrude, endpoint
reshape) and only means symmetry after being released and pressed again. Deltas are mirrored,
not positions, so an asymmetrical shape keeps its existing offset. The mirrored element is
highlighted in the action color of the drag.

| Drag | Symmetric result |
|---|---|
| Box face | Opposite face moves by the reversed delta (grow/shrink or skew around the box centre) |
| Box edge | One partner edge mirrors the drag: across the box along the dominant movement axis, or the diagonally opposite edge (reversed delta) when the edge slides along itself. Picked when Alt is pressed, kept until it is released |
| Box face extrude | A second extrusion of the same length grows from the opposite face (not from a welded face); removed again if Alt is released before mouse-up |
| Spline vertex | The vertex at the mirrored index (`count - 1 - index`) moves by the delta reflected across the plane perpendicular to the main axis; the middle vertex of an odd count moves alone |
| Bezier handle | The mirrored vertex gets the reflected handle direction and the same length |
| Road banking | The mirrored vertex gets the same angle change |
| Road width | The mirrored vertex's edge on the same side moves in or out by the same distance |
| Spline endpoint extend | The other end is extended by the reflected delta; the extra vertex is removed if Alt is released before mouse-up |

Road **Spline Smoothing** (0-1, default 0) blends the authored Bezier path toward a
smooth natural cubic through every vertex. It is set in the Inspector. At 0 the authored curve is exact; at 1 the
path has continuous first and second derivatives. Intermediate values retain a shared
tangent direction at each join. Stored Bezier handles remain symmetric and unchanged;
only the evaluated path changes. Preview, picking, insertion, banking axes and mesh
sampling use this same path. Insertion changes only the new vertex's authored data.
Cross-sections stay perpendicular to the evaluated tangent and bank around it, keeping
`Base Width * widthMultiplier` across the road, centred `Base Width * sideOffset` from the spline. Smoothing never narrows a turn to hide
overlap. Explicit per-vertex width/height changes retain overshoot-free interpolation;
Edge Smoothing now applies only to those values and banking, except at the first and last
vertex: there the width keeps its full slope toward the neighbour, so a wider (or narrower) end
runs straight out to a sharp corner at the end cap instead of rounding off. A turn tighter than the
road's half-width can still overlap its inside edge; move the vertices or change the path.

**Action colors (required for future controls):** LMB manipulation highlights are blue.
RMB creation highlights and previews are green. Use `GPEditShared.Manipulate` and
`GPEditShared.Create`, with their translucent preview variants. A control offering both
actions uses a blue handle or edge plus a separate green creation preview. Base object
tints, inactive-face red, and unhovered Bezier/banking colors retain their own meanings.
Face hover previews extrusion with a very transparent green surface; edge hover previews
the RMB split loop with a faint green wire. Active RMB drags stay green.

All selected primitives expose their controls concurrently, including recursive Boolean
operands. Only the nearest eligible control handles input, and an active drag remains bound
to its original object. The properties panel shows the active primitive's values (a dash where the
selection differs); a property edit and the Unlink buttons apply to every selected primitive they fit,
as one undo step. Link and the Operator pick act on the active primitive only.
The Grey Primitive window opens only while every selected object is a Grey Primitive of the
same type (one or more Greyboxes, Greypipes, Greyroads, ...). It stays closed when the
selection mixes primitive types or includes any non-primitive object, and re-evaluates on
every selection change.
While floating, the window keeps the position the user last dragged it to (EditorPrefs
`Editools_GPWindow_FloatingX/Y`, shared by every Scene View): Unity shows it at its default
top-left spot when it reappears, so the saved position is put back on the next editor update.
**Ledges (Greyroad).** A ledge is a Greyroad that follows one edge of a source Greyroad over a
range of the source's length. It is built from the source's own rings (so the two meshes line
up), moved onto the edge, and is rebuilt every time the source is rebuilt (`GreyPrimitive.
OnAfterRebuild`). Its stored vertices are overwritten with points on the derived path on each
rebuild; its spline controls are not offered.

| Value | Meaning | Default |
|---|---|---|
| Side | Source edge followed: left or right | edge dragged |
| Start / End | Range on the source path, as segment index + fraction of that segment's length | dragged stretch |
| Base Width | Ledge width, measured outward from its inner side | 1 |
| Base Height | Ledge height, measured down from its top | 3 |
| Side subdivision | Same rule as a road's and as its top face: see "Cell size (all Grey Primitives)" | - |
| UVs | Every face has its own UV, laid out like a road's top: U spans 0-1 across the face, V repeats by path length; the texture is not mirrored on any face. An end cap spans U 0-1 across and V by height above its bottom. The road's UV multipliers and offsets apply to every face. A normal road keeps the top-down projection (sides and caps take the texture's edge column) | - |
| Inset | How far the inner side sits inside the source edge (0 = flush); inner face drag only | 0 |
| Rise | Top above the source edge (0 = level); top face drag only | 0 |
| Tilt | Lean of the cross-section, degrees, +/-85 (0 = vertical, + = top away from the road); Ctrl + top / bottom face drag only | 0 |
| Corner offsets | Offsets of the 8 cross-section corners (4 at each end) from the box shape, along the cross-section's right, up and path direction; rings between the ends blend them by length; edge drag only | none |
| Faces | Visible faces | all |

The cross-section stands vertical (world up) whatever the source road's banking; tilt leans it
from there. Inset, Rise, Tilt and the corner offsets have no fields; they are set by dragging.
Corner offsets are a Greyroad value, so an unlinked ledge keeps its shape; Edit Mode only offers
them on ledges, and a road's own ledges follow its edges without them.

- **Create:** both top edges of a selected normal road show a very faint green line in Edit Mode.
  The new ledge is selected after creation (drag or Inspector button).
  RMB-drag along a top edge of a normal road in Edit Mode (green dot on hover); the
  dragged stretch becomes the ledge. A press without a drag creates nothing. The Inspector's
  **Add Ledge > Left / Right** makes one along the whole edge. A ledge cannot have ledges.
- **Ledge controls (selected ledge):** two end handles slide along the source edge (LMB). A
  handle per face: LMB drag moves that face (top: Rise + height, bottom: height, inner side:
  Inset + width, outer side: width); Ctrl + LMB on the top handle tilts the ledge around its
  bottom centre line, on the bottom handle around its top centre line (Tilt changes, and Inset
  and Rise move so that line stays put; mode chosen at the press); MMB on a face or end handle
  hides / shows that face. The panel has no face toggles for a ledge.
- **Corners (selected ledge):** see "Corners (boxes and ledges)" under Sub-object selection. A
  corner drag changes one of the 8 corner offsets, so an end corner can be pulled away on its own.
- **Edges (selected ledge):** the ledge's 12 edges (4 along its length, 4 across and 4 up its two
  ends) work like box edges: hover highlights the edge and shows its coordinates, LMB click
  selects it (Ctrl adds / removes), LMB drag moves its two corners so the faces next to it slope.
  Local = the normals of the two faces at the edge, Global = the cross-section axes (right, up,
  along the path) across it, Ctrl = along the edge, Shift = axis lock, Alt pressed during the
  drag = the partner edge follows (picked as for box edges). An edge along the length moves the
  same at both ends; an edge at one end moves that end only. Face dots win over edges; edges win
  over the top centre line.
- **Split:** RMB click on the ledge's top centre line or on an edge along its length cuts it there
  into two ledges with the same size, offsets, tilt, faces and renderer settings; both pieces keep
  the cross-section the ledge had at the cut. Both stay linked.
- **Extrude:** RMB-drag on a face or end handle makes a new ledge of the same source road (it
  follows the road, not the ledge it came from), copying the ledge's faces, tilt and renderer
  settings, and selects it. Top / bottom / side face: the new ledge covers the same stretch and
  sits against that face, as thick as the drag along the face's normal (corner offsets are not
  carried over, so it is a plain box against the unsloped face). End handle: the new ledge
  continues along the road from that end to the cursor with the same cross-section (that end's
  corner offsets). A press without a drag, or an end already at the end of the road, makes nothing.
- **Unlink:** panel button, or the Inspector's "Ledge of <source>" row. The ledge becomes a normal road (pivot
  recentered) and leaves the folder; its shape and texture mapping stay. `Greyroad.UnlinkLedge` bakes the derived
  path into the road's own data first: vertices are added on the path until the road's own spline follows it
  (within 0.5% of the ledge width, 64 vertices at most), Spline Smoothing and Banking Relaxation are set to 0 so
  the stored handles and banking are used as written, the per-face UV layout is kept (`_perFaceUv`), and V keeps
  following the source's path length (`_uvPathLengthScale` / `_uvPathLengthOffset`). Ring positions come from the
  road's own density afterwards, so the mesh is near-identical, not vertex-for-vertex. There is no relink.
- **Hierarchy:** the source and its ledges are siblings in a component-less folder
  `Linked Greyroads`, created in the source's place with the first ledge. A folder that holds
  only that source and its ledges is reused; it is removed when the last ledge is unlinked. A
  source inside a prefab instance is not reparented.
- **Source edits:** inserting, deleting or prepending a source vertex shifts the ledges' ranges
  so they stay on the same stretch (ledges are part of that undo step). Deleting the source
  leaves each ledge as a normal road on its last path. A duplicated ledge follows the same
  source.
- **Transform moves** (`Editor/Greybox/GreySplineLinkWatcher.cs`, driven by the seam solver's
  Scene View hook, any tool, live during the drag): when a selected object moves, the ledges and
  branch roads of every Greyroad in it are rebuilt from the new pose, and a moved ledge or branch
  road is rebuilt back onto its source. Linked pipes (below) follow the same way. An object moved
  while not selected (or by script) follows on the next rebuild of its source.

**Branch roads (Greyroad).** On a road (not a pipe), RMB on the spline still inserts a vertex
when released without moving; dragging past 3 px instead pulls a new road out of that point and
drags its end vertex (green), then selects it. While the button is held the press does not
reach Scene View camera navigation. The new road copies the source's size, smoothing, face visibility and
renderer settings. Its first vertex is anchored: it stays on the source spline at the same
place along it (segment index + length fraction, shifted with source vertex inserts and
deletes) and is moved there whenever the source is rebuilt. By default it also follows the
source's surface there so the meshes meet flush: its banking follows the source's up, its
Bezier handle is kept in the source's surface plane (only its horizontal direction and length
are free) and Spline Smoothing does not bend it. Dragging its Bezier handle or its banking
handle like any other vertex's overrides that part: it keeps the value set by hand and stops
following the source (`_branchHandleOverridden` / `_branchBankingOverridden` and the `_endBranch*`
twins; the banking still follows the source's up rolled around an overridden handle unless it is
overridden too). MMB on that handle resets it and makes it follow the source again. Linking a
vertex starts with both following. The anchored vertex is drawn as a yellow
sphere in a ring; LMB-drag slides it along the source spline only. Ctrl+LMB-drag (or Ctrl
pressed mid-drag) moves it sideways instead, along the source's cross-section at that point,
toward either edge (stored as an offset in source local units, kept when sliding; a blue arrow
shows the axis while Ctrl is held). Its position is never moved by a vertex drag, a mirror or an
extend; everything else on the branch is a normal road. The
Inspector shows "Start on <source>" / "End on <source>" (or "Ledge of <source>") with an
**Unlink** button that frees that vertex and keeps the road's shape. Deleting the source also
frees the branch.

**Gaps (Greyroad, Greypipe).** In Edit Mode, MMB-drag along a road's spline (not a ledge) or a
pipe's spline marks the dragged stretch; on release the mesh is hidden there. The spline, its
vertices and everything outside the gap stay exactly as they were: each stretch between gaps is
built from the same rings the whole road or pipe would use. On a road both sides of a gap always
get a full cap (whatever the Start / End cap toggles say; those still apply to the road's real
ends). On a pipe each side of a gap is an open end of the pipe: with a Shell Width the wall is
closed there by its flat end face, without one the tube is open, as at an end without a cap;
Start Cap / End Cap apply to the pipe's real ends only. A pipe's gaps are per pipe: pipes that
share a spline each have their own, and **Clone** copies them. A gap is stored as a path
parameter range (`_gaps`, shifted with vertex inserts / deletes like ledge ranges); overlapping
gaps merge. Gaps are drawn red over the path while the road is selected in Edit Mode, with a
handle at the centre of each of the gap's two caps: LMB drag slides that end along the road
(kept between the neighbouring gaps; one undo step; an arrow into the gap shows on hover), MMB
click removes the gap. Gap handles win over the spline's controls. An MMB click on the spline
inside a gap also removes it. Ledges and branch links still follow the whole path,
across gaps. A press without a drag outside a gap changes nothing. MMB on a vertex or handle keeps
its delete / reset meaning. Both types share the gap code: the list rules are in `GreyPathGaps`,
and the Scene view code (`GPEditGap.cs`) reads a road or a pipe only through `IGreyGapPath`
(for a pipe the gap is drawn along the path and at the pipe's radius on each side of it).

**Link (Greyroad).** Either end of a road can be anchored like a branch start, and both ends at
once (a road between two roads, or a loop back onto one road). In Edit Mode, select a road's
first or last vertex alone (LMB click), press **Link** in the Grey Primitive panel, then LMB-click
another road: the vertex moves to the point of that road's top nearest to it (kept between its
edges, so it can sit off-centre as a sideways offset) and stays anchored there exactly as a
branch start does. While picking, the vertex and a dotted line to the target point are drawn
green; Esc, the panel's **Cancel**, or a click on anything that is not a valid road cancels.
Ledges, the road itself and roads already linked to it are not valid targets. The panel shows
**Unlink Start** / **Unlink End** for linked ends. Data: `_endBranchSource` / `_endBranchParam` /
`_endBranchOffset` beside the start's branch fields; both ends share the source's `_branches`
reverse index.

**Link (Greypipe, `GPEditPipeLink.cs`).** Either end of a pipe can be anchored to another pipe, and
both ends at once. In Edit Mode, select a pipe's first or last vertex alone (LMB click), press
**Link** in the Grey Primitive panel, then LMB-click another pipe (or the Boolean Result that draws
it): the vertex moves to the point of that pipe's spline nearest to it and stays there, at the
same place along it (segment index + length fraction, shifted with source vertex inserts and
deletes), whenever the source is rebuilt or either object's Transform moves. Picking is drawn and
cancelled as for a road; the pipe itself and pipes already linked to it are not valid targets.
The anchored vertex is drawn as a yellow sphere in a ring. LMB-drag slides it along the source
spline only. Ctrl+LMB-drag (or Ctrl pressed mid-drag) moves it across the source's cross-section
at that point instead, on two axes (the cross-section's right and up; Shift keeps the drag on the
one it mostly follows; two blue arrows show the axes while Ctrl is held). That offset is stored in
source local units and kept when sliding. The cross-section is the one the source's mesh rings
use, carried along the path from its first vertex, so an offset turns with it when the source's
path changes before the anchor. Only the vertex position is owned by the link: handle, girth and
every other vertex stay free. The linked vertex is never mirrored, extended or deleted. The panel
shows **Unlink Start** / **Unlink End**; the Inspector shows "Start on <source>" / "End on
<source>" with **Unlink**. Deleting the source also frees the end. Data on `Greypipe`:
`_branchSource` / `_branchParam` / `_branchOffset` (a `Vector2`), the `_endBranch*` twins, and the
source's `_branches` reverse index.

**Closed loops (Greyroad and Greypipe, `GPEditLoop.cs`).** A road or a pipe can be a loop: a last
segment runs from the last vertex back to the first, and it has no ends.
- **Close by dragging:** in Edit Mode, release a dragged end vertex (an LMB move, or the new vertex
  of an RMB extend) within **Loop Merge Distance** of the other end (Editools Settings > Grey
  Primitives > Edit Mode; world units, default 0.3, 0 = never ask). While a release would ask, the
  other end shows a dot. A dialog asks to merge. On **Merge** the dragged vertex is removed and the
  vertex it was dropped on keeps its position, handle and other values. The merge is one undo step,
  separate from the drag. A loop has at least 3 vertices: with fewer left after the merge, a Scene
  View note says so and nothing changes. A linked end is unlinked; the dialog says so.
- **Inspector:** **Closed Loop** (one selected road or pipe, not a ledge). On adds the closing
  segment and keeps every vertex; it merges the two ends when they are in one place. Off opens the
  loop at its first vertex: a new last vertex lies on top of the first, and the shape stays.
- **Not on a loop:** end caps (a road's Cap A / Cap B and a pipe's Start Cap / End Cap are disabled,
  and a pipe with a Shell Width has no end walls), linked ends and **Link**, RMB extend, Alt reshape
  from an endpoint. RMB-drag on any vertex chamfers it. Delete is refused at 3 vertices.
- **Kept:** inserting a vertex on the closing segment; roads and pipes linked onto the loop, and
  new links anywhere on it; ledges and gaps (closing and opening do not change path parameters). A
  gap cuts the loop open, with a cap on each side. A ledge over the whole loop is a loop as well.
  A ledge and a gap can run across the first vertex: their end drags, ledge creation, ledge end
  extrusion and gap creation carry on over it, and a ledge end stops where the ledge covers the
  whole loop. Such a range is stored with its end past the path's end (`SegmentCount` higher).
  Opening the loop cuts it there: the ledge keeps the part before the path's end, the gap becomes two.
  Clones (shared spline) close and open together.
- **Shape:** the path, Spline Smoothing, width, height and banking run on through the first vertex.
  A road's texture is stretched or squeezed along the path, by less than half a repeat in total, so
  it repeats a whole number of times round the loop. A pipe's cross-section is turned evenly along
  the path so it meets itself, which shows on an open arc.
- **Symmetry:** mirrors around the first vertex: vertex `i` pairs with vertex `Count - i`.
- **Booleans:** a closed road or pipe is a Subject and an Operator like an open one; its solid is a
  ring without end faces.
- **Data:** `_closed` on `Greyroad` and `Greypipe`. API: `IsClosed`, `SegmentCount` (the vertex
  count on a loop), `CloseLoop(keepLast)`, `CloseLoopWithSegment()`, `OpenLoop()`.
- **Limits:** a road's corner offsets can show a step at the first vertex. An unlinked ledge
  cannot be closed by dragging its ends together; a ledge of a closed road becomes a loop when an
  end is dragged all the way round.

**Clone (Greypipe, `GPEditPipeClone.cs`).** **Clone** in the Greypipe Inspector creates a second
pipe in the same place, with the source's settings, that shares the source's spline. Pipes that
share a spline have the same vertices (position, handle, per-vertex girth multiplier), each in its
own local space: a spline edit to any of them, with any tool, reaches the others, and each can be
moved, rotated and scaled on its own. Everything else is per pipe: girth, shell, subdivisions,
texture mapping, arc, caps, gaps, renderer settings, linked ends and Booleans, so one of them can be a Subject or an
Operator while the others are not. A clone of a clone joins the same set. The Inspector shows
"Shares spline with <pipe>" with **Unlink**, which takes that pipe out of the set with its
current shape; deleting a pipe does the same for the rest. A duplicated or pasted clone joins the
set of its original; two clones duplicated together form a new set of their own.
- **Data:** `_sharedSplinePipes` on every pipe of the set lists all the others.
- **Sync:** push-based, on rebuild. A rebuilt pipe copies its vertices to the pipes of the set
  whose vertices differ and rebuilds those (`Greypipe.CopySplineToSharedPipes`, from
  `OnAfterRebuild`); a pipe rebuilt that way does not copy back. A pipe that lists pipes that do
  not list it (a duplicate, a restored delete) joins them and takes their vertices instead
  (`RejoinSharedSpline`, on its creation event in `GreyboxSeamVisibility` and before its rebuild).
- **Pivot:** `RecenterPivot` moves the pivots of the other pipes by the same local change, so
  their geometry stays put when they take the remapped vertices.
- **Undo:** a spline edit records the edited pipe and the Transforms of the others, not the
  others' vertices; undo restores the edited pipe and its rebuild copies the vertices back.
- **Links:** a vertex insert, delete or extend shifts the anchors of the pipes linked to any pipe
  of the set.
- **Booleans:** outside Edit Mode, `GreyPrimitiveEditor.RebuildMeshWithSharedSplines` re-bakes
  the Booleans fed by the pipes a rebuild changed.

**Clone (Greyroad, `GPEditRoadClone.cs`).** **Clone** in the Greyroad Inspector (not on a ledge)
works as the Greypipe Clone above: the new road takes the source's settings once and shares its
spline, so every vertex value (position, handle, width, height and banking multipliers) is shared,
and the Inspector shows "Shares spline with <road>" with **Unlink**. Per road: Transform, width,
height, subdivisions, Spline / Edge Smoothing, Banking Relaxation, texture mapping, faces, corner
offsets, gaps, renderer settings, ledges, branch links and Booleans. A different Spline Smoothing
gives the clones different paths through the same vertices. The clone is placed beside the
source, outside its ledge folder and any Boolean.
- **Data:** `_sharedSplineRoads` on every road of the set lists all the others.
- **Sync, pivot, undo and Booleans:** as for pipes (`Greyroad.CopySplineToSharedRoads`,
  `RejoinSharedSpline`, `RecenterPivot`).
- **Links:** a vertex insert, delete or extend shifts the gaps, ledge ranges and branch anchors of
  every road of the set.
- **Anchored ends:** a vertex anchored on one road of the set (a branch end) is anchored on every
  road of the set: each rebuild applies that road's anchor to it (`AnchorSharedSplineVertices`),
  and it shows and edits as linked on all of them. A handle or banking override set on any of
  them is stored on the anchoring road.

In Edit Mode, selecting a seam-linked greybox expands the selection to its entire connected
group. Entering Edit Mode also expands the current selection. Outside Edit Mode, selection
does not expand automatically.
Linking, linked extrusion and subdivision consolidate the connected greyboxes under one
exclusive parent. Reuse a folder containing only that group; merging groups removes empty
redundant folders, including nested folders. Group recognition follows nested organizational
folders; members are flattened into an existing suitable parent and emptied folders are removed
from the inside out. Linked extrusion uses that parent immediately. Parents with components or
unrelated children are retained. Linking an
already linked box adds a weld without replacing its existing connections. Unlinking separates
the remaining connected groups unless they belong to an explicit Boolean input. Hierarchy changes share the action's Undo step and preserve
world-space geometry, including under rotated nonuniform scales.
Scene/prefab-stage boundaries, prefab instance internals, different Grey Primitive Managers and
separate Boolean inputs cannot be merged. Reparenting that would shear attached content is
also rejected. The action reports the constraint before linking.
Existing Boolean compounds remain semantic owners of their parts.
Back-facing edges use the same 35% alpha multiplier as back-facing face handles; silhouette
edges remain full strength.
An RMB click released on a greybox edge creates two welded boxes at the pressed edge fraction.
The cut continues across crossed seam faces, preserving the neighbouring welds; internal split
faces are hidden.
All 12 edges are drawn and editable, including edges between two hidden faces and fully
internal welded edges (an edge drag propagates to the welded partners through the seam solver).
Edges of only-hidden faces are dimmed; an edge between two seam faces skips the backface dim.
On undo/redo, each selected Greybox whose mesh no longer matches its corners / face visibility
(`Greybox.MeshIsStale`, a non-serialized signature stamped at generation) is rebuilt with its
dependents; unselected boxes are left to `GreyboxUndoRebuilder`.
Deleting a linked neighbour reveals the surviving shared face automatically. Undo restores
the hidden seam. A face stays hidden while another live neighbour still shares it.
The original parent/child seam format remains supported alongside multiple face welds,
which allow a subdivided group to stay connected around loops.

**Cuts in place.** A Boolean lives on the object it cuts. Every `GreyPrimitive` has a list of cuts
(`BooleanCuts`: an Operator and a cut material each). While the list is not empty the object shows
its own shape minus every Operator, in list order, and has " Boolean" appended to its name. No
object is created.
- **Adding:** the Add Operator field or Pick in the Inspector, or Pick in the Scene View panel (the
  panel has no other Boolean control; the Operators, cut materials and Explode are in the Inspector).
  While picking, a left click in the Scene View only picks: it is taken in `SceneView.beforeSceneGui`,
  accepts a Grey object that can cut the target (`CanAddCut`) and is ignored on anything else, and
  Edit Mode draws and handles nothing (`GreyBooleanPicker`). Either one
  `GreyBooleanOrchestrator.AddCut`. The Operator moves under the object as a child, keeps its world
  shape and stops rendering. One that another Boolean or group already uses stays where it is and
  is shared. A box of a linked group is cut as its group (`GreyboxCompound`), which then shows the
  cut mesh in place of its parts.
- **Removing:** the X of a row, or None in its field, calls `RemoveCut`: the Operator moves out
  next to the object and renders again. Without cuts left the object has its own mesh, its name
  and one material slot back. Choosing another object in a row replaces the Operator (removed,
  then added last).
- **Bake:** `GreyBooleanBake` (one per primitive, editor only) computes the solid and the mesh for
  both kinds of Boolean. `GreyPrimitive.RebuildMesh` writes the cut mesh instead of the type's own
  whenever the primitive has cuts, and bakes a collider mesh for it (`UsesColliderMesh` is true for
  a cut pipe or road). In a player build a cut primitive keeps its serialized mesh.
- **Levels:** each cut is one cut level with its own material slot, as with nested results. A box is
  cut by one Operator after the other; the faces of every Operator but the last are frozen to its
  level before the next cut. A road or a pipe is cut by all of them in one pass
  (`ComputeCurvedChainSolid`).
- **As an input:** a cut primitive used as an Operator, as a part of a group or as the Subject of a
  Boolean Result is read from its bake (`IsBooleanSolid`), not from its uncut shape.
- **Ownership:** a primitive owns the Operators of its cuts (`GreyGeometry.Owns`,
  `HasBooleanOperator`), so consumers, visibility, re-bakes and the live watcher treat it as they
  treat a Boolean Result.
- **Edit drags:** a cut primitive re-cuts on every rebuild. While persistence is deferred its mesh
  waits (`GreyPrimitive.CutBakeScheduler`, set by the orchestrator) and is rebuilt by the coalesced
  pass as a draft; the closing pass rebuilds it in full. Its `OnAfterRebuild` and `Rebuilt` still run
  on every rebuild, so ledges, links and shared splines follow at once.
- **Operators move with the object,** because they are its children.
- **Booleans made before this** are a `GreyBooleanResult` parent holding a Subject and an Operator,
  possibly nested. They are not converted and are not re-baked on load; they re-bake through the same
  `GreyBooleanBake` when edited. The Subject inside one shows a Result Operator field for that
  Boolean. A new Operator for such a Boolean is added as a cut of its outermost result
  (`CutTarget`), so nothing new is nested. Nothing creates a `GreyBooleanResult` for an object that
  has none.

Boolean geometry has explicit ownership: a primitive with its own cuts, a `GreyboxCompound` union
of inputs, or a `GreyBooleanResult` subtraction. Weld connectivity and organizational folders do not
replace input membership. Creating either Boolean input from a linked box includes the whole
connected group and reuses its existing exclusive folder. Picking or dragging that folder
also resolves its linked group. A consumed input is hidden recursively, including colliders;
a standalone compound displays its editable members, without a duplicate combined surface.

Linked extrusion, splitting and linking an outside box/group add geometry to the existing
input. When that input is a single box, the new group takes its place in its owner: as the
Subject or Operator of a Boolean Result, as a part of a group, or as the Operator of the cuts of a
primitive cut in place (`ReplaceInput`, `GreyPrimitive.ReplaceBooleanOperator`). Unlinking removes welds but retains Boolean membership. Connecting opposite inputs,
sharing geometry between both sides, or creating a dependency cycle is rejected before any
hierarchy change. Nested operations replace their input's membership entry; clearing one
restores that entry without discarding outer operations. Released cutters leave the consuming
tree. Empty redundant folders are removed, while unrelated children are preserved.

**Face fallback.** A face whose outline cannot be rebuilt from its CSG fragments is drawn from
the raw fragments, unsubdivided, with a `[GreyBoolean]` warning and a dump in
`Library/GreyBooleanFailures/` (fragments, snap unit, grid targets: the inputs of
`GreyFaceOutline.TryBuild` / `TryTriangulate`, replayable offline). Sliver removal keeps a
hairline hole node that has faces nested in it (it only loses its contour): the union can
report pieces that touch the main face along a seam as children of such a hole, and removing
the node dropped them and failed the area check.

**Simplify while dragging.** While an edit drag is in progress (any tool that defers
persistence: moving inputs with any transform tool, Edit Mode drags), a Boolean Result is
meshed with no subdivision (density 0: outline vertices only, the collider bake's path), when
Editools Settings > Boolean Result > Simplify While Dragging is on (default). It must be zero,
not a small density: the mesher merges outline corners closer than half a grid cell, so a very
coarse grid bends cuts. The drag-end rebuild (`GreyPrimitive.EndDeferredPersist`) meshes at
full subdivision and runs inputs before the compounds and Boolean Results built from them
(`CollectGeometryInputs`), because a compound combines its parts' finished meshes. Other
primitive types are not reduced on their own, but a road that is an input of a Boolean is: in a
draft bake its solid keeps only the rings its bends need (one per 10 degrees of turning, two per
segment at least) and no subdivision across its faces, both in the cut part and in the untouched
part the result shows. Every edit of an input is a draft: Scene View drags (boxes, splines,
ledges, gaps, transform moves) defer persistence themselves, and a change made while an Inspector
or panel control is held (a slider, a dragged label) opens the same scope through
`GreyBooleanOrchestrator.DeferWhileControlHeld`, which closes it on the first editor update after
the control is released.

**Re-cuts are coalesced during an edit.** A drag raises far more events than a Boolean can be
re-cut for, and rebuilding on each one lets them pile up: the drag falls further behind the longer
it lasts and the release waits for the backlog. So while persistence is deferred,
`GreyBooleanOrchestrator.ReBakeFrom` and the live watcher only record what changed
(`RebuildChangedCoalesced`); everything recorded is rebuilt together on an editor update, never
sooner after a rebuild than that rebuild took (capped at 0.5 s), so input is handled in between.
What is still waiting when the scope closes joins the scope's own closing pass
(`GreyPrimitive.DeferredPersistEnding`, `QueueDeferredRebuild`) and is rebuilt once, in full.
Outside an edit a re-cut is immediate, as before. Edit Mode drags re-apply on a key event only when
it changes Ctrl, Shift or Alt (`GPEdit.DragModifiersChanged`): a held key repeats its KeyDown many
times a second, and each repeat used to rebuild the dragged primitive and re-cut its Booleans.

Explode Boolean (Inspector, on a cut object, a Boolean Result or one of their inputs)
dissolves the whole tree containing the selection in one Undo step. Every input returns to the
parent of the outermost Boolean with its renderer and collider enabled and its operator cleared.
A primitive cut in place stays, loses its cuts and gets its own mesh and name back. Results and
compounds are deleted, linked boxes keep their welds and are regrouped into a link folder, and
operators also consumed by other Booleans stay with those Booleans.

Groups accept primitives and nested Boolean results. CSG uses exact source solids, including
closed box faces even when their rendered seam is hidden, and retains nested subject cut
materials. The box parts of a group share their seam corners exactly in the bake
(`GreyBooleanBake.WeldSeamCorners`: a corner within 2e-4 host units, plus 1e-5 of its coordinate
magnitude, of a corner of an earlier part moves onto it) and split a shared face along the same
diagonal (`UsesOtherDiagonal`), so the union drops both seam faces. Linked boxes hold a seam
corner together in world space, each through its own transform; a seam left apart by that float
error stays in the union as a thin wall, which a cut leaves standing. Edits rebuild dependent geometry from the inside out. Deletion and Undo refresh
membership-dependent geometry without requiring selection; an empty input produces no mesh.
Result meshes rebuild every source box face (Subject, Operator, or a Greybox part of a compound)
as one grid in that face's own parameter space; surfaces without a source face get a planar
grid aligned to their longest edge. A face's CSG fragments are first unioned into one outline:
seam vertices that disagree by float error are welded and hairline slits and slivers (CSG split
noise) are dropped, so internal seams never show in the grid. The grid is then fitted to that
outline: a grid line passes through every cut corner (lines closer than half a cell merge), the
gaps are filled at the Greybox's cell size, and grid points within a quarter cell of a cut edge
are pulled onto it, so cuts leave no slivers. An uncut face keeps the source box grid exactly;
a cut face's grid no longer matches its neighbours along the box edges.
The Inspector and Scene View Boolean field on a group member edit the group's operation.
Existing box-only compound references and legacy hierarchy ownership remain readable.

**Roads and ledges in Booleans.** A Greyroad (a road or a ledge) can be the Operator of any
Boolean and can be a Subject itself; the Operator field shows on Greyroads in the Inspector and the
panel. Road with road, ledge with ledge and road with box all work, as do chains.
- **Solid:** a road's solid is built from its rings (`Greyroad.AddSolidPatches`), never from its
  render mesh: all six faces of every stretch between gaps, so hidden faces and gaps still give a
  closed shape. A Subject road's hidden faces stay unrendered in the result; a gap's caps always
  show.
- **Only the overlap is cut:** only the ring steps whose bounds touch the other input's bounds (plus
  one step each side) go through the CSG, closed off by internal caps. They are handed over as
  strips of quads: one quad per face and ring step (the CSG sees two triangles), up to 32 ring steps
  per strip, each cap a strip of one quad. The rest of a Subject road is added to the result
  untouched, as the render mesh's own triangles, and the internal caps are dropped; the rest of an
  Operator road is left out. So the cost follows the size of the overlap, not the length of the
  road. A road inside a compound goes through whole.
- **A cutter is resampled:** an Operator road's own rings are never seen, so its solid is not built
  on them. Its rings are spaced evenly at the result's cell size (1 / density, `ringSpacing` of
  `Greyroad.AddSolidPatches`), with one per 10 degrees of turning at least. The cut it leaves on a
  box face then has about one vertex per grid cell. Measured offline on a box face with a curved
  cut: a cutter with five vertices per cell gave 12 to 24 triangles under 10 degrees, a cutter at
  cell size gave none. The face grid keeps its rule of a line through every cut corner; limiting it
  to sharp corners was tried and gave more thin triangles, because the cells the curve clips are
  then left to ear clipping.
- **Several cuts on one road** (road − A − B ..., each cut a Boolean Result whose Subject is the
  previous result): the outer result does not read the inner result's solid. It rebuilds the chain
  from the road (`GreyBooleanResult.ComputeCurvedChainSolid`): the ring steps near any Operator of the
  chain are cut by each Operator in turn, inner Operators' faces are frozen to their cut level as in
  any chain (so each cut keeps its own material slot), and the rest of the road joins untouched.
- **Look:** every CSG fragment of a road is traced to its source patch (tag `k_SourceBase` + index
  into the result's source table, which also holds the patch's role: Subject, hidden, Operator or a
  frozen cut level). The cut part is not emitted as fragments: each strip is rebuilt as one surface,
  the way a box face is (`GreyBooleanResult.TryMeshStrip`). Its fragments are mapped into the strip's
  2D frame (X along the strip, one nominal quad length per quad; Y across it) through their own
  quad's parameter space, unioned into one outline, and clipped by a grid fitted to that outline.
  The grid has a fixed line at every joint between quads (`GreyFaceOutline.TryTriangulate`'s
  `fixedColumns`: always present, and their points only slide along them), because the surface bends
  there and no triangle may span a bend; between the joints it has the cells an uncut quad is
  rendered with (the road's subdivision across the face; a cut face made by a road Operator is
  divided at the result's cell size in both directions instead) plus lines through the cut corners. Grid
  points go back onto the quads' CSG surface and take their normal and, on Subject faces, their UV
  from the quad's corners, so a cut road shades and textures like the uncut one. An uncut strip
  comes out as the road's own grid. Cut faces made by a road Operator are rebuilt the same way, with
  the road's smooth normals (inverted), the road's own UVs and the cut material. A cut face takes
  its Operator's UVs when the Operator's source patches carry them (`CsgSourcePatch.hasUv`: roads,
  ledges and pipes); an Operator without them (a box, a mesh) leaves box-projected UVs. Vertices at
  one position of one surface share only when their UVs agree
  (`GreyBooleanBake.TryGetSharedVertex`), so the seam of a closed pipe's wall and the first ring of
  a closed path keep both UVs. A strip that
  cannot be rebuilt (a collapsed quad, an outline failure) keeps its exact fragments and logs a
  warning. Source patches are copied into an outer result's table when results are chained.
- **Live re-cut:** every `GreyPrimitive.RebuildMesh` raises `GreyPrimitive.Rebuilt`; while the Edit
  Mode hook is live (`GreyBooleanOrchestrator.FollowSplineRebuilds`, switched by `GPEdit.Subscribe`)
  a rebuilt road re-bakes the Booleans it feeds. This covers spline, ledge, gap and Link edits and a
  ledge rebuilt because its source road changed or moved. The drag-end pass of a deferred-persist
  scope is skipped (it rebuilds the results itself). Spline drags now open a deferred-persist scope
  like ledge drags, so results are cut in draft during the drag and at full density on release.
- **Hierarchy:** a Boolean Result made from a ledge takes the ledge's place in `Linked Greyroads`;
  the folder still counts as that road's ledge folder. A ledge used as an Operator moves under the
  result and keeps following its source road. Link accepts a click on a Boolean Result as its
  Subject road.
- **Limits:** a road that overlaps the other input along most of its length is cut whole and can be
  slow or exceed the BSP depth limit (logged; the uncut Subject is kept). Along a joint, grid lines
  through a cut corner in one strip have no counterpart in the neighbouring strip or in the untouched
  part, so vertices on that straight edge do not all pair up (as between two box faces).

**Pipes in Booleans.** A Greypipe can be the Subject of a Boolean (the Operator field shows on
Greypipes in the Inspector and the panel) and is cut by boxes, compounds and chains like a road.
It goes through the road's path: both types report the solid form `GreyPrimitive.SolidForm.Patches` and build their
solid in `AddSolidPatches`, and `GreyBooleanResult` reads only that (`AddCurvedPolygons`,
`ComputeCurvedChainSolid`), so everything under "Roads and ledges in Booleans" holds for a pipe:
only the ring steps near the Operator are cut, the rest joins untouched, chains are rebuilt from
the pipe, drafts keep only the rings and sides the shape needs, and a rebuilt pipe re-bakes its
Booleans while the Edit Mode hook is live.
- **Solid:** with a shell the solid is the hollow tube the pipe renders. Without a shell the pipe
  is solid to its path: the outer wall, a disc at each end and, on an open arc, a face from each
  long edge to the path. The faces the pipe does not render (ends without a cap, the arc faces)
  close the solid and stay unrendered in the result, so a cut through a pipe without a shell
  shows a filled cross-section. Double Sided has no effect on the result.
- **Strips:** each side of a wall is one strip of quads along the path (one quad per ring step),
  so a pipe has as many strips per wall as it has sides. The end of the wall is one strip around
  the pipe. An arc edge is a strip along the path.
- **Gaps:** a pipe with gaps gives one solid per stretch between them, each closed at a gap like
  the pipe's own open end, with cell ids of its own. A pipe hidden over its whole length has no solid.
- **Cells:** the part of a pipe that takes part in the CSG is given in cells, one per ring step
  and side (`CsgSourcePatch.cell`). Each cell is a closed solid: its piece of the walls and of
  the pipe's flat faces, plus faces that only close it (`CsgSourceKind.CellFace` between two
  cells, `InternalCap` where the cut part ends). `ComputeCurvedChainSolid` cuts every cell on
  its own and skips the cells an Operator's bounds do not reach. Reason: on a bent pipe every
  wall triangle has a plane of its own, and one BSP over all of them splits each wall by the
  planes of the others (measured: about 6 times the fragments, which the strip and face
  rebuild then pays for). A road is one solid (cell 0). A pipe used as an Operator is also cut in
  cells, of any Subject: a curved Subject's pieces are each cut by the pipe's cells that reach
  them (`CsgCellSubtraction.Subtract` per piece), a Subject that is not curved as described in
  "Operators in cells" below. Dropping the faces between cells after the cut is
  right only while the cut reaches the cells on both sides of a face alike. Where an Operator's
  face lies in the plane of such a face (a box face on a ring of a straight pipe, or through its
  path) it does not, so `GreyBooleanResult.SplitIntoPieces` joins the two cells into one piece
  before the cut (`CsgSourcePatch.otherCell`). That test looks only at an Operator's surface,
  not at the faces between its own cells.
- **Operator prepared once:** all the pieces of one level are cut by the same Operator, so
  `ComputeCurvedChainSolid` prepares it once: the cells of a curved Operator, else one BSP tree
  (`CsgCutter`, `CsgCutter.cs`) that every piece only reads. Per piece, only the Operator's faces
  whose bounds meet the piece's are clipped against it. A piece that no such face reaches lies
  whole inside or outside the Operator: one of its polygons is clipped to tell which, and the
  piece is dropped or kept without being split. `CsgCutter.SubtractFrom` gives the solid
  `CsgSolid.Subtract` gives.
- **Operators in cells:** a Subject that is not curved (a box, a compound, a mesh, another
  bake's solid) is cut by all its levels in one pass, `CsgCellSubtraction.Subtract`
  (`CsgCellSubtraction.cs`), which gives the solid one `CsgSolid.Subtract` per level gives. Every
  Operator is a list of closed cells (`CsgCell`): a pipe's own cells, one cell for any other
  Operator. A Subject polygon keeps what lies outside every cell; an Operator's face keeps what
  lies inside the Subject and outside the other Operators. A polygon is clipped only by the
  cells whose bounds it reaches and whose solid crosses its plane, and a polygon that loses
  nothing stays in one piece. No BSP is built over fragments, so the cost does not grow with
  the number of levels. A cell takes nothing outside its own bounds, so a cell that folds
  through itself (a bend tighter than the pipe's radius) only damages the result next to it.
  Measured offline on a box minus 5 bent pipes (12k Operator polygons): 10.1 s and 230k
  fragments before, 0.13 s and 10.7k fragments with cells.
- **Compounds with a curved part:** a `GreyboxCompound` that holds a pipe or a road joins its parts
  cell by cell (`CsgCellSubtraction.Union`) instead of one BSP union per part: each part is a list of
  cells (the curved part's own cells, one cell for any other part) and a cell's surface keeps what
  lies outside every other part; where two parts have a face in one plane facing the same way, the
  earlier part keeps it. As an Operator such a compound is cut with those cells, each with the surface
  the join kept (`CsgCell.WithSurface`), in both the Subject paths above. A compound of boxes only is
  still joined with `CsgSolid.Union`. Measured offline on a box and 3 bent pipes: join 1.8 s and 119k
  polygons before, 0.1 s and 9.7k with cells; as an Operator 1.1 s before, 0.05 s with cells.
- **Remesh cost:** `GreyFaceOutline.WeldSeams` looks up nearby points in buckets instead of
  comparing every point with every other, and `MeshFaces` clips a grid cell with Clipper only
  when an outline edge runs through it; a cell no edge runs through is whole inside or outside
  the face, which its centre tells.
- **Flat faces of triangles:** a cap's disc is a fan of triangles, not quads. Its triangles are
  marked `CsgSourcePatch.flat` and grouped by surface (`GreyBooleanResult.EmitFlatFace`): a disc
  the cut did not reach keeps the pipe's own fan; a disc the cut reached is rebuilt as one planar
  grid, like a surface without a source box face.
- **Pipe as Operator:** the Pick button accepts a pipe as an Operator, and it then cuts with the
  solid described above and its own rings (`ringSpacing` is not applied).
- **Cost:** a pipe hands 2 triangles per side and ring step, per wall, to the CSG, far more than a
  road's four faces. A cut along most of a large pipe is slow.

**Files:**
- `GPEdit.cs` — toggle state, hotkey, and the `duringSceneGui` dispatch by primitive type
- `GPEditGreybox.cs` — Greybox sub-element editing: face toggle, edge deform, face normal/skew, extrude
- `GPEditSpline.cs` — Greypipe/Greyroad spline editing via a shared `GPSpline` adapter: vertex move, bezier handles, banking, extend-from-end, insert/delete vertex
- `GPEditLedge.cs` — Greyroad ledges: creation from a road edge, end and face handles, split, unlink, `Linked Greyroads` folder
- `GPEditPipeLink.cs` — Greypipe Link: the link pick, the slide of a linked end along its source pipe and its Ctrl cross-section offset
- `GPEditPipeClone.cs` — Greypipe Clone: creates a pipe that shares the source's spline; Unlink takes a pipe out of the set
- `GPEditRoadClone.cs` — Greyroad Clone: creates a road that shares the source's spline; Unlink takes a road out of the set
- `GPEditLoop.cs` — closed loops: the offer to merge a road's or a pipe's two end vertices after a drag, Closed Loop in the Inspector, the mirror pairing on a loop
- `GPEditCoordinates.cs` - coordinate frames, common drag/axis-lock behavior and hover arrows
- `GPEditShared.cs` — shared hover math, colors, and lookup tables; deliberately independent of QuickTransform
- `GPEditTooltip.cs` — Scene View tooltip listing the actions for the selected primitive type
- `GPWindowOverlay.cs` — floating Scene View panel, shown only for a single-type Grey Primitive selection; owns the `SceneView.duringSceneGui` subscription (Subscribe/Unsubscribe, held only while Grey Primitives are enabled in Editools Settings), so there is no `[InitializeOnLoad]` side effect

**Migration note:** This system replaced QuickTransform's former Special (Q-held) mode and its
Greybox edge/extrude special-casing. The Greypipe girth and Greyroad width quick-adjust drags
that lived in the old Special mode were dropped and not carried over. QuickTransform's later
sub-object support (§4 Sub-objects) holds no primitive-specific code: it transforms points that
`GPEditSubSelectionTransform.cs` reads and writes.

---

## Integration: HAS_EDITOOLS Define

`Assets/Scripts/Rendering/Editor/EditoolsDefineSync.cs` (`[InitializeOnLoad]`):
- Checks if the "Editools" assembly exists via `CompilationPipeline.GetAssemblies()`
- If found and `HAS_EDITOOLS` is not in scripting defines → adds it
- If not found and `HAS_EDITOOLS` is present → removes it
- This allows project code to use `#if HAS_EDITOOLS` guards for Editools-dependent
  features (like `SceneMaterialOverride` calls in `LocalGlobalsEditMode` and `AODebugMode`)
  without hard assembly references that would break if the submodule is absent

---

## Key Implementation Details

**Submodule boundaries:** The Editools assemblies (`Editools` runtime + `Editools.Editor`)
are self-contained. Project code never directly references Editools types — instead it
uses `#if HAS_EDITOOLS` conditional compilation. This means the submodule can be
removed without breaking the build.

**SceneMaterialOverride is the critical shared system.** Both LocalGlobals and AO debug
modes depend on it for safe material swapping. Its mutual-exclusivity guarantee prevents
two debug modes from fighting over scene materials.

**Scene save safety:** `SceneMaterialOverride` hooks into `sceneSaving`/`sceneSaved` to
temporarily restore original materials during save. Without this, debug materials would
be serialized into the scene file.

**QuickTransform key handling:** The tool subscribes `SceneView.duringSceneGui` while enabled (`Sync`)
to intercept W/E/R key events. It distinguishes between tap (tool switch, let through)
and hold+drag (QuickTransform operation, consumed). The `ModeKeyDelaySec` of 0.1s prevents
accidental activation during normal tool switching. The `suppressKeyUpFor` field prevents
the key-up event from switching Unity's active tool after a QuickTransform operation.

**Heatmap reflection:** `HierarchyHeatmap` accesses Unity's internal `TreeViewController`
via reflection to determine collapsed state. This is fragile across Unity versions but
necessary for parent-row heat propagation.

**QuickAccess folder navigation:** Uses reflection into `ProjectBrowser.ShowFolderContents`
to navigate the two-column Project window (select in tree + show contents). The yellow ping
is triggered via `m_FolderTree.Frame(id, true, true)` directly on the tree controller.
`EditorGUIUtility.PingObject` cannot be used for folders — it navigates to the parent
folder, overriding the contents view.

**Cursor warp (Windows only):** QuickTransform's edge rotation mode warps the OS cursor
to the rotation circle perimeter via Win32 P/Invoke (`SetCursorPos`). This provides
natural 1:1 rotation feel regardless of where the user clicked the edge. Uses delta-based
warping to avoid DPI/window-offset conversion issues.

---

## What This System Does NOT Do

- Does not modify gameplay code — purely editor tooling
- Does not persist any state in scene files (settings in `UserSettings/EditoolsSettings.asset`, tool state in EditorPrefs/SessionState)
- SceneMaterialOverride does not handle particles, UI, or terrain — only MeshRenderer
  and SkinnedMeshRenderer
- QuickTransform does not support custom pivot points — uses selection center (single)
  or average position (multi; for sub-objects, the average of their points)
- SnapToSurface does not use Physics colliders — uses direct mesh triangle intersection
- No runtime assembly or runtime behavior beyond the SceneMaterialOverride backup system

---

## Code Style & Patterns

Conventions observed across Editools tools. Follow these when adding new features.

### EditorWindows

- **UIElements over IMGUI.** New windows use `rootVisualElement` + UIToolkit, not `OnGUI()`.
  (See `QuickAccess`, and `LRUAssets` in One Humus for the established pattern.)
- USS stylesheets live in a `Resources/` subfolder next to the script, loaded via
  `Resources.Load<StyleSheet>("SheetName")` in `OnEnable()`.
- Open windows via `[MenuItem("Tools/Editools/...")]` + `GetWindow<T>()`.
- Set `titleContent` with icon: `new GUIContent("Name", EditorGUIUtility.IconContent("d_Icon").image)`.

### Static Tools (non-window)

- Add an `EditoolsFunction` to `EditoolsFunctions` (gate field on `EditoolsSettings`, category, tooltip, optional settings drawer and overlay button).
- Expose `static void Sync()` that hooks `SceneView.duringSceneGui` (or other editor events) only while `EditoolsOverlay.IsActive && Enabled`, and call it from `EditoolsFunctions.SyncAll`. No `[InitializeOnLoad]`.
- Keyboard shortcuts via `[Shortcut("Editools/Tool Name", KeyCode.X, ShortcutModifiers.Y)]`.

### Local Persistence

- **EditoolsSettings** for user-facing settings (gates, overlay membership, tool parameters).
- **EditorPrefs** for tool state (marks, panel lists, last colors). Key with `Application.dataPath` prefix for per-project
  isolation: `Application.dataPath + "ToolName_Setting"`.
- Complex lists stored as comma-separated (or semicolon-separated) ID strings.
- **SessionState** for transient state that should survive domain reloads but not editor restarts.

### Object ID Encoding

Shared pattern (originated in LRUAssets, extended in QuickAccess) for serializing references
to both project assets and scene objects as strings:

| Prefix | Format | Survives |
|---|---|---|
| `guid:` | `guid:{assetGUID}` | Renames, domain reloads, editor restarts |
| `globalid:` | `globalid:{GlobalObjectId}` | Renames, domain reloads (scene GUID + local file ID) |
| `gameObject:` | `gameObject:{sceneName}:{hierarchy/path}` | Domain reloads (if scene loaded, breaks on rename) |
| `instance:` | `instance:{instanceID}` | Current session only (fallback) |

QuickAccess uses `globalid:` for scene objects (rename-proof). LRUAssets still uses
`gameObject:` (auto-populated list, so stale entries naturally cycle out).

Classification: `AssetDatabase.Contains(obj)` → project asset. `GameObject` with valid
loaded scene → scene object. Components unwrap to their GameObject.

### Row-Based List UI

- Each row is a `VisualElement` with class `.row`, containing `.title` (`.icon` Image + Label).
- `row.userData` stores the string ID for persistence and lookup.
- Alternating row colors via `.variant1` / `.variant2` classes, updated on list mutation.
- Icon via `EditorGUIUtility.ObjectContent(obj, obj.GetType()).image`.

### Drag and Drop

**Drag initiation (from custom UI):**
1. `PointerDownEvent` → store drag candidate
2. `PointerMoveEvent` → `DragAndDrop.PrepareStartDrag()`, set `objectReferences` + `paths`,
   call `DragAndDrop.StartDrag(label)`
3. `PointerUpEvent` → clear candidate

**Drop acceptance (onto custom UI):**
1. `DragEnterEvent` / `DragUpdatedEvent` → validate, set `DragAndDrop.visualMode`
2. `DragPerformEvent` → `DragAndDrop.AcceptDrag()`, process dropped objects
3. `DragLeaveEvent` → remove visual feedback

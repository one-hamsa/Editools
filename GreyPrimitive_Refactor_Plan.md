# Grey Primitive Refactor Plan

Status: draft, written 2026-12-02 against Editools `3467356` plus the uncommitted Boolean speed
change of the same day (section 1.1). Nothing of this plan is implemented.
Paths are relative to this folder (`R/` = `Runtime/`, `Ed/` = `Editor/`) unless they start with `Assets/`.

## 0. Progress

Kept current while the plan is executed. Work is done in defer session `grey-refactor` and flushed
at each checkpoint; nothing is committed.

| Step | State | Evidence |
|---|---|---|
| 3.0 Speed change verified in editor (Editools `e53b11e`) | done 2026-12-02 | pipe battery 63/63; two captures of BoD Arena identical except four `Linked Greyroads[19]/Linked Greyroads[1]/Greyroad Branch...` roads, which vary by float noise between any two rebuilds |
| 3.1 Reference tool | done | `Tests~/EditMode/GreyMeshReference.cs` (capture / drift / compare, plus `capture <label> reference` for the pre-speed-change cut); data in `Library/GreyReference/`; baseline label `base-e53b11e` |
| 3.4 Offline geometry tests | done | `Tests~/Geometry/run.sh`: 9 outputs compared with `Expected/`; 27 s |
| Compile check outside Unity | done | `Tests~/CompileCheck/compile_check.py` |
| 3.5 Manual checklist | written | `Tests~/EditModeChecklist.md` |
| 3.3 Bake counter | not started | |
| Phase 1 | done, verified in editor 2026-12-02 | `Runtime/GreyGeometry/` + `Editools.GreyGeometry.asmdef`; Unity compiles clean; `compare base-e53b11e phase1`: all 453 primitives identical (the four noisy roads equivalent); pipe battery 63/63 (`Tests~/EditMode/GreyPipeTests.cs`, which finds `CsgSourcePatch` in the new assembly); `GreyTolerance` not done |
| Speed change against the old cut, in editor | done | `compare phase1 phase1-ref`: every Boolean render mesh identical or equivalent; two collider meshes differ in area at equal volume: `Old Map/Greybox Boolean[0]` 131.40 against 129.33, `Old Map/Greybox Boolean[64]` 33.29 against 33.36 |
| Phase 4 step A | done, verified in editor | bake names no primitive type (`GreyPrimitive.SolidForm`, `GetBoxSolid`, `SolidParts`); bake split into `GreyBooleanBake.cs`, `.Solid.cs`, `.Mesh.cs`; Greyquad refused as a Boolean input (`CanBeBooleanInput`); `compare phase1 phase4a` identical on all 453; pipe battery 63/63 |
| Phase 5 (reduced) | done, verified in editor (`compare phase4a phase5` identical on all 453, pipe battery 63/63, no missing scripts) | Greyroad and Greypipe each split into `.cs`, `.Links.cs`, `.Spline.cs`, `.Mesh.cs`, `.BooleanSolid.cs` (all serialized fields stay in the main file); the two Bezier functions both defined are now `GreySplineMath.Bezier` / `BezierTangent`. No shared spline class: of the 36 same-named methods 12 are identical and the rest differ in behaviour (pipe: main-axis frame, length-fraction parameters, shared-spline clones; road: smoothing, banking), so one generic class would need a switch per difference |
| Phase 2 step: abandoned scope (D4) | done, verified in editor (a scope opened with no control held closes itself within 2 s; a synchronous Begin/End still works) | `BeginDeferredPersist` now watches `GUIUtility.hotControl` and closes a scope left open with no control held for two editor updates |
| `GreyPrimitive.cs` split | done, verified in editor (`compare phase5 phase2a` identical on all 453) | `GreyPrimitive.cs` (656 lines) + `.EditSession.cs`, `.BooleanInput.cs`, `.Persistence.cs`; no line lost (sorted line diff) |
| Spec | file map and file references updated | `Editools_Spec.md` |
| Phase 2: rebuilds are followed | on disk since 2026-12-02, compiles in Unity; follow test on temporary boxes passed (an Operator rebuilt alone: its Boolean was rebuilt exactly once on the next update, queue empty after); Davudh's checklist parts A and D still to run | `GreyBooleanOrchestrator.FollowRebuild` is subscribed to `GreyPrimitive.Rebuilt` for good: after any rebuild of a primitive, whatever is built from it is rebuilt once, inputs first - at once when the caller already re-bakes (`ReBakeFrom`, `RebuildChanged`, `RebuildTree`), coalesced inside a drag, else on the next editor update. Bulk paths that rebuild their Booleans themselves are exempt (`OwnRebuilds`: density change, duplicate split). Waits for checklist parts A and D |
| Phase 2: undo rebuilds once | on disk | `GPEdit.RebuildStaleSelectedGreyboxes` removed and the manager Inspector's undo handler only refreshes its baseline: `GreyboxUndoRebuilder` is the one undo rebuild. Checklist 27, 28 |
| Bake log (3.3) | on disk, verified in editor | `GreyBakeLog` + menu `One Hamsa/Editools/Greybox/Log Grey Bakes`: one Console line per editor update that baked, with counts |
| New primitives land outside groups (Davudh, 2026-12-02) | on disk, verified in editor on a Boolean | `GreyPrimitiveSettings.OutsideGroups`, used by the four create shortcuts and menu items. Checklist 25, 26 |
| Prefab made from a baked scene object (D4) | on disk, verified in editor (a prefab saved from a baked box held 2 mesh sub-assets 2 s later, the instance had no mesh overrides) | `GreyPrefabCreationHook` (`AssetModificationProcessor.OnWillCreateAsset`) -> `GreyPrimitiveApplyGuard.NotePrefabCreated`. The object-change stream does not report prefab creation (`CreateAssetObject` never fired; tried first). Checklist 29 |
| Phase 6 (reduced): one drag event classification | on disk, compiles in Unity, `compare phase2d phase6` identical; drags not exercised by a script | `GPEdit.ClassifyDragEvent` / `DragStep`, used by the box, spline and ledge drags. The drags keep their own state and Apply / Finish code. Checklist 30 |
| Not done, by choice | | one merged change listener (the remaining subscribers do different jobs; merging them is code motion only); removing the explicit `ReBakeFrom` calls (harmless: a consumer rebuilt at once leaves the follow queue); `GreySurfaceId`; per-bake context object; "Convert to in-place cut"; a mesh store class in the editor assembly; drag operation objects. Each either needs hands-on testing of every tool, or moves working code without changing what it does |
| Phase 3 (mesh store) | not started beyond the file split | needs a persistence battery first; ends in checklist part B |
| Rest of Phase 4 (surface ids in one place, per-bake context, convert command) | not started | |
| Commit | nothing committed | all changes are in the Editools working tree |

Order of execution was changed to 1, 4, 5, 2, 3, 6: Phases 4 and 5 are gated by reference meshes,
which run without a person; Phases 2, 3 and 6 end in checks Davudh does by hand.

Findings so far:

- The cell subtraction leaves a few open edges under 1 mm on the 5-pipe offline case
  (`CellTest 5 100 12 5 --noold --open`); the 3-pipe case has none.
- One offline face dump of 97 fails to remesh (a known failing dump, kept as a fixture).
- Two extra undo handlers repeat the global one: `GPEdit.RebuildStaleSelectedGreyboxes` (Edit Mode on) and
  `GreyPrimitiveManagerEditor.OnUndoRedo` (manager Inspector open) rebuild what `GreyboxUndoRebuilder` rebuilds
  again one tick later. Not removed yet: it needs an undo test on real objects.
- Collider meshes of `Old Map/Greybox Boolean[0]` and `[64]`: the new cut gives a different surface area than the
  old cut at the same volume (131.40 against 129.33; 33.29 against 33.36). No duplicate triangles; 2 and 1
  degenerate triangles; cause not found. Render meshes agree.
- `Gameplay/MP Elevator/MP Elevator/Boolean Result` in BoD Arena rebuilds to a mesh that differs
  from its saved one (area 2463 -> 2373). Its saved render and collider meshes are the same mesh,
  so the saved bake predates collider twins. The old and the new cut give the same rebuild, and the
  instance has no shape overrides: the bake in `MP Elevator.prefab` is stale, not a regression.
- D1: the Result Operator field is drawn only for a Subject that already has a legacy Operator, so
  the Inspector cannot create a new wrapper today. What remains of D1 is the convert command.

## 1. Goal

Restructure the code around the geometry (rebuild triggers, mesh saving, Boolean inputs, splines,
Edit Mode, tests) without changing what a user sees, what is saved, or how the tools respond.
The geometry code itself (CSG, fitted-grid face remesh, per-cell cuts) is moved, not rewritten.

The seven changes, by the numbers used in the review:

| # | Change | Phase |
|---|---|---|
| 7 | Tests in the repo, geometry core in its own assembly | 0, 1 |
| 1 | One rebuild queue with one dependency graph | 2 |
| 3 | An explicit edit session instead of the global deferred-persist flag | 2 |
| 2 | One owner for mesh saving | 3 |
| 4 | One Boolean input contract for all primitive types | 4 |
| 5 | One spline implementation; Greyroad and Greypipe split into parts | 5 |
| 6 | One drag loop in Edit Mode | 6 |

### 1.1 Open work the plan starts from

Two pieces of work are open in the submodule and must be committed before the phases they touch.

- **Boolean speed change** (uncommitted in the working tree: `GreyboxCsg.cs`, `GreyBooleanBake.cs`,
  `GreyFaceOutline.cs`, `Editools_Spec.md`). A Subject that is not a road or a pipe is cut by all
  its Operators in one call, `CsgCellSubtraction.Subtract`, each Operator given as closed cells
  (`CsgCell`). The face remesh looks points up in buckets and skips Clipper for grid cells that no
  outline edge runs through. It was compile-checked and tested offline only: not run in the
  editor, pipe battery not run, whole-bake time not measured. Blocks Phases 0, 1 and 4.
- **Defer session "boolean-operand"** (pending edits to `GreyPrimitiveEditor.cs` and
  `GreyBooleanOrchestrator.cs`). Blocks Phase 2 steps 2 and 5.

## 2. Compatibility contract

Every phase must hold all of these. A phase that cannot is stopped and discussed.

### 2.1 Saved data

- C1. Script GUIDs, class names, global namespace and the `Editools` asmdef stay for every
  MonoBehaviour: `GreyPrimitive`, `Greybox`, `GreyboxCompound`, `Greyroad`, `Greypipe`, `Greyquad`,
  `GreyBooleanResult`, `GreyPrimitiveManager`, `GreySymmetryPlane`, `GreySymmetryPlaneHandle`.
- C2. No serialized field is renamed, retyped, moved into a nested struct or removed. New fields are
  additive and their default must reproduce today's behaviour. The nested serialized types keep
  their names and field names: `GreyBooleanCut`, `Greybox.FaceLink`, `Greybox.Seam`,
  `Greyroad.RoadVertex`, `Greypipe.SplineVertex`.
- C3. Nothing runs on load. Opening a scene or prefab does not rebuild, does not convert data and
  does not dirty the file (the existing `Greybox.RememberSeamFaces` dirtying is the one known
  exception and stays as it is).
- C4. Baked mesh names stay `"{TypeName} Mesh"` and `"{TypeName} Collider"`.
- C5. Old data keeps loading the way it does today: missing or short arrays defaulted on rebuild,
  `_geometryOwner` unset (hierarchy fallback, used by most scenes), legacy `_booleanOperator` +
  `GreyBooleanResult` wrappers (145 components in 16 assets), `_mesh` null, `_mesh` pointing into
  another asset, stale collider twins on roads and pipes.
- C6. Any conversion of old data to a newer form is an explicit user command, never automatic.

### 2.2 Tools

- C7. Shortcuts: `Editools/Create Greybox` Ctrl+G, `Create Greypipe` Ctrl+T, `Create Greyroad`
  Ctrl+R, `Create Greyquad` Ctrl+Q, `Editools/Grey Primitive/Toggle Edit Mode` Alt+`.
- C8. Menus: `GameObject/3D Object/` Greybox, Greypipe, Greyroad, Greyquad, Grey Symmetry Plane;
  `One Hamsa/Editools/Greybox/Remove Unreferenced Grey Meshes`;
  `Assets/One Hamsa/Editools/Remove Unreferenced Grey Meshes`.
- C9. Overlay id `gp-window`, EditorPrefs `Editools_GPWindow_FloatingX/Y`, SessionState
  `GPEdit_Enabled`, every `grey*` field of `UserSettings/EditoolsSettings.asset`.
- C10. Inspector and panel buttons, their labels, and the `[CustomEditor(typeof(GreyPrimitive), true)]`
  inheritance (IrisDiaphragm uses it).
- C11. Edit Mode input grammar as written in `Editools_Spec.md` (Edit Mode section): LMB move, Ctrl
  alternative coordinates, Shift axis lock, MMB remove/reset, RMB add/create, Alt special action,
  3 px click threshold, hit priority, multi-select rules, road gaps, chamfer.
- C12. Undo: one undo step per user action, with the same label as today ("Edit Boolean",
  "Explode Boolean", "Add Boolean Operator", "Remove Boolean Operator", "Set Boolean Cut Material",
  "Create Ledge", "Extrude Ledge", "Extend Spline", "Insert Vertex", "Delete Vertex",
  "Delete Vertices", "Reset Handle", "Reset Banking", "Split Linked Greyboxes", "Recenter").
- C13. Object naming: the `" Boolean"` suffix on cut objects and the "Boolean Result" object name.
- C14. Hidden Operators stay stored as `MeshRenderer.enabled` / `MeshCollider.enabled` = false.

### 2.3 Code used from outside the Grey folders

- C15. `GreyPrimitive`: `RebuildMesh()` (public, synchronous), protected `GenerateMesh`,
  `ResetToDefaults`, `OnBeforeRebuild`, `ComputeEffectiveDensity()`; statics `DraftWhileDeferred`,
  `AutoConvexDefault`. Used by `IrisDiaphragmMesh`, `IrisDiaphragmBladeMesh`, `EditoolsSettings`.
- C16. `Greybox.GetWorldCorners(Vector3[])` (used by `ObjectDisplayToggle`).
- C17. `[ToggleEditModeShortcutHandler]` dispatch from `GPEdit` (used by `RenderingDebugModeShortcut`).
- C18. Player builds: no primitive gets `Awake`/`OnEnable`/`Start`/`Update`. `RebuildMesh` in a
  player stays a no-op for a primitive with cuts.

### 2.4 Output

- C19. For every primitive in the regression corpus, a rebuild after the phase gives the same mesh
  as a rebuild before it (section 3.1).
- C20. The number of bakes per user action does not go up (section 3.3).

## 3. Phase 0 - Regression checks

Built first. The reference data is captured only after the Boolean speed change is verified in the
editor and committed, because that change gives a different mesh for every Boolean whose Subject is
not a road or a pipe (fewer polygons in the solid, a different polygon order, whole polygons beside
split neighbours).

### 3.0 Verify the Boolean speed change in the editor

The change was never run in Unity, and the baseline of every later phase rests on it.

- Run the pipe battery (`GreyPipeTests`) through the bridge.
- Rebuild every Boolean of the corpus (section 3.1) and compare with the saved mesh: same bounds,
  same surface area and volume within tolerance, same submesh and material count, no open edges on
  the collider mesh. Vertex and triangle counts are expected to differ.
- Look at each corpus Boolean in the Scene view for missing or extra faces (Davudh).
- Record the whole-bake time (cut + remesh + collider) for the five heaviest Booleans; these are
  the numbers the Phase 4 gate compares against.

### 3.1 Reference meshes

- An editor command (`Ed/Greybox/Tests/GreyMeshReference.cs`, menu under
  `One Hamsa/Editools/Greybox/`) that takes a list of scenes and prefabs, and for each grey
  primitive writes one record: object path, type, vertex count, triangle count per submesh, bounds,
  a hash of positions quantized to 1e-4, a hash of UV0, a hash of normals, and the same for the
  collider mesh.
- Two record sets per asset: **as saved** (read the serialized mesh, no rebuild) and **rebuilt**
  (rebuild every primitive inputs-first in a scratch copy that is never saved).
- The difference between the two sets on today's code is the baseline of meshes that already
  change on rebuild. That list is reviewed once and stored; later phases compare **rebuilt** to
  **rebuilt**.
- Output goes to `Tests~/Reference/<asset name>.json` (tracked in the submodule; `~` folders are
  not imported by Unity).
- Corpus (repo paths):
  1. `Assets/__Multiplayer/_Updates/Ball Of Duty/BoD Arena/BoD Arena.unity` - most types, the only
     in-place cuts, 52 primitives with a null `_mesh`.
  2. `Assets/__Multiplayer/_Levels/Cages/LVL Cage Twins/Cage Twins.unity` - most legacy Booleans.
  3. `Assets/__Multiplayer/_Levels/Joint/Joint.unity` - 1530 embedded meshes.
  4. `Assets/__Multiplayer/_Levels/Cages/LVL Red Cage/Red Cage.unity` - 415 boxes, meshes that
     point into another asset.
  5. `Assets/__Multiplayer/_Levels/Block/Block.unity` - compounds, chained results.
  6. `Assets/__Multiplayer/_Content/Mechs/NPCs/NPC Mech Area.prefab`,
     `Assets/__Multiplayer/_Content/Props/IrisDiaphragm/Iris Diaphragm.prefab` - prefab sub-assets,
     the outside subclass.

### 3.2 Serialization round trip

- For each corpus asset: open, check it is not dirty, save a copy, compare the copy to the original
  with the `yaml-diff` tool (semantic diff). Expected: empty. Run before Phase 1 to record what
  today's code changes, then after every phase.

### 3.3 Bake counter

- An editor-only counter (off by default, a debug toggle in Editools Settings) that records, per
  user action, how many times each primitive was baked, at draft or full density, and whether a
  persist ran.
- A fixed list of about 15 actions is recorded on today's code and stored in `Tests~/BakeCounts.md`:
  box face drag with and without a Boolean consumer, spline vertex drag on a road with ledges and
  on a road cut by a box, transform-gizmo move of an Operator, inspector slider drag on a cut
  primitive, undo and redo of each, duplicate, density change on the manager, Rebuild All,
  replacing an Operator in its inspector row (bakes twice today: remove, then add).

### 3.4 Geometry tests

- `Tests~/Geometry/` - a net8 console project that compiles the geometry core sources directly
  (the pattern used by the earlier `Library/boolean-topology-debug` harnesses, which are not in the
  repo and are lost on some machines). Contents: CSG fuzz and chain replay, face-outline replay of
  dumps, the watertight and volume checks, and the cell-subtraction comparison from
  `Library/boolean-topology-debug/celltests` (pipes x ring steps x sides x seed, `--fuzz`, `--open`,
  folded cells).
- `CsgSolid.Subtract` has no caller left in the bake. It stays in the core as the reference the
  cell subtraction is compared against (same volume, same area, no open edges); it is not removed
  in Phase 7.
- The rules of the cell subtraction (section 7.1) each get a case.
- Fixtures: a reviewed subset of `Library/GreyBooleanFailures/*.json` copied to
  `Tests~/Geometry/Fixtures/`.
- `Tests~/EditMode/` - the pipe battery pattern (`GreyPipeTests`): scripts compiled and run in the
  editor through the Unity bridge, covering solid closedness, mesh-on-solid, Boolean volume by ray
  parity, draft, explode. Extended with a road and a box battery.
- A persistence battery is added in Phase 3 (section 6.4).

### 3.5 Manual checklist

- `Tests~/EditModeChecklist.md`: the grammar of C11 and the labels of C12 as a tick list, for
  Davudh to run after Phases 2 and 6. Input response during a drag cannot be asserted by a script.

## 4. Phase 1 - Geometry core assembly

Small. No behaviour change.

- New asmdef `Editools.GreyGeometry` (all platforms, references nothing but the engine). Files keep
  their `#if UNITY_EDITOR` wrapping, so the player build holds what it holds today.
- Moves (GUIDs kept; none of these types is serialized): `GreyboxCsg.cs`, `GreyFaceOutline.cs`,
  `GreyboxClipper.cs`, `GreySplineMath.cs`, and the plain data types the primitives hand to a bake
  (`CsgSourcePatch`, `CsgSourceKind`).
- `GreyboxCsg.cs` holds eight types in about 950 lines after the speed change. It is split by type
  as it moves, with no edit to the code: `CsgPlane` + `CsgPolygon` + `CsgSourcePatch`, `CsgNode`,
  `CsgSolid`, `CsgCutter`, `CsgCell` + `CsgCellSubtraction` (with its `CellGrid`).
- `Editools` references the new assembly. Types that are `internal` today get
  `InternalsVisibleTo("Editools")` and `("Editools.Editor")`.
- Rule enforced by the assembly boundary: the core does not know `GreyPrimitive`, `Transform`,
  `Mesh` or `UnityEditor`. `GreyBooleanBake` stays in `Editools` for now (Phase 4 splits it).
- One home for tolerances: a static `GreyTolerance` with named constants; the literal values in the
  CSG, bake and outline code move there unchanged, `CsgCutter.ReachTolerance` and
  `ReachRelativeTolerance` included. The 41 literals in `Greyroad` and 18 in
  `Greypipe` are named as they are touched in Phase 5, not before.
- `Tests~/Geometry` now compiles the asmdef's file list instead of a hand-kept list.
- Gate: reference meshes identical, geometry tests pass.

## 5. Phase 2 - Rebuild queue and edit session

Large. This is the phase that removes the recurring undo, drag-speed and "why did this not update"
problems.

### 5.1 What exists today

Eleven trigger paths call `RebuildMesh` directly, and propagation to dependents is split over
`OnAfterRebuild` recursion (road, pipe), the static `Rebuilt` event, explicit `ReBakeFrom` calls,
`GreyPrimitiveEditor.RebuildPrimitiveAndDependents`, the orchestrator registry (`s_nodes`,
`s_structure`) and `GreyGeometry.Owner`. Five classes subscribe to `Undo.undoRedoPerformed`. Three
watchers poll transforms from `duringSceneGui`. "An edit is in progress" is `s_deferPersist`, a
bool with 14 Begin/End call sites and four owners; the box and ledge abort paths never close it.

### 5.2 Target

**`GreyDependencyGraph`** (`Ed/Greybox/Rebuild/`). The single answer to "what must be rebuilt when
X changes". Edges, all read from serialized data that exists today:

| Input | Consumer | Read from |
|---|---|---|
| Operator | cut primitive | `_booleanCuts` |
| Subject, Operator | legacy result | `GreyBooleanResult._subject`, `_operator` |
| part | compound | `GreyboxCompound._parts` |
| geometry input | owner | `_geometryOwner`, else the hierarchy fallback of `GreyGeometry.Owner` |
| road | ledge, branch | `_ledgeSource`, `_branchSource`, `_endBranchSource` |
| pipe | branch, shared-spline pipe | `_branchSource`, `_endBranchSource`, `_sharedSplinePipes` |
| manager | descendants | hierarchy (density) |

Linked boxes (face links, seams) are a constraint between peers, not an input: `GreyboxSeamSolver`
stays a solver and marks every box whose corners it moved.

Each type reports its inputs through the existing `CollectGeometryInputs` virtual (extended to road
and pipe). The graph is built once per scene or prefab stage and updated from change events
(structure, create, destroy, property change on a grey component). It is not polled.

**`GreyRebuildQueue`**. `MarkChanged(primitive, reason)` with reasons Shape, Scale, RelativePose,
Structure, Density, Undo. `Flush` expands the marked set through the graph, orders it inputs first,
and rebuilds each primitive once.

- Outside a session a flush runs at the end of the editor operation that marked (inspector change,
  button, undo, duplicate), synchronously, as today.
- Inside a session the primitive under the cursor is rebuilt on each event; a consumer that is a
  Boolean (cut primitive or legacy result) is rebuilt on an editor update, throttled by the
  duration of its last bake. This is today's rule (`CutBakeScheduler`, `RebuildChangedCoalesced`),
  written once.

**`GreyEditSession`**. Counted and owned: `using (GreyEditSession.Open(owner))`. While one is open,
bakes write live meshes only, use draft density where the type or the cut asks for it, and skip
the convex decision. Closing the last owner runs the closing pass: every touched primitive and its
consumers, inputs first, full density, persisted, convex decided. Closers that do not depend on the
owner behaving: `hotControl` returning to 0, selection change, before a scene or prefab save,
before an assembly reload, on a Play-mode change.

**`GreyChangeListener`**. One `[InitializeOnLoad]` class holds the only subscriptions to
`ObjectChangeEvents.changesPublished`, `Undo.undoRedoPerformed`, scene open/close and prefab stage
open. It classifies and calls `MarkChanged`. The classification rules are moved, not redesigned:

| From | Rule kept |
|---|---|
| `GreyboxUndoRebuilder` | after undo: primitives whose own properties changed; everything under a transform whose scale changed; descendants of a manager whose density signature changed; position and rotation undos ignored |
| `GreyboxSeamVisibility` | a box whose visible-face mask changed; created hierarchies split off shared meshes and rejoin shared pipe splines |
| `GreyBooleanLiveWatcher` | an input whose pose relative to its consumer changed marks the consumer; a changed world scale marks the primitive |
| `GreySplineLinkWatcher`, `GreyboxSeamSolver` polling | pose change of a linked object marks its link partner |
| `GPEdit.RebuildStaleSelectedGreyboxes`, `GreyPrimitiveManagerEditor` undo handlers | removed; covered by the first row |

### 5.3 Runtime side

`GreyPrimitive` is in the runtime assembly and cannot see the editor classes.

- `RebuildMesh()` stays public and synchronous (C15). In the editor it bakes this primitive now and
  marks it, so consumers follow through the queue.
- The bake reads its mode from a `GreyBakeOptions` value (draft, persist, decide convex) passed in,
  not from statics. `IsDraftBake` and `ShouldColliderBeConvex` read the options.
- The members other Editools code calls today - `BeginDeferredPersist`, `EndDeferredPersist`,
  `IsPersistenceDeferred`, `IsFlushingDeferredPersist`, `QueueDeferredRebuild`, `Rebuilt`,
  `DeferredPersistEnding`, `CutBakeScheduler` - stay as members that forward to the session and
  queue until step 5.4.5, then are deleted. Nothing outside Editools uses them.
- `OnAfterRebuild` stays as a protected virtual (a subclass may override it); the road and pipe
  overrides that rebuild dependents, and their `_rebuildingDependents` guards, are removed.

### 5.4 Steps

Each step is one commit and passes the gate on its own.

1. Add graph, queue, session and listener beside the old code. Old entry points forward to them.
   The bake counter must show identical counts.
2. Move the inspector, GP panel, manager and Rebuild buttons to `MarkChanged`. Delete
   `RebuildPrimitiveAndDependents` and the `Sync`-on-every-change call for primitives with no
   legacy Operator. Replacing an Operator in its inspector row becomes two marks and one bake
   (the one action whose bake count is expected to drop).
3. Move undo. Delete four of the five undo subscribers (the apply guard's stays until Phase 3).
4. Move the three drag handlers and the two session owners outside GPEdit (live watcher, the
   control-held scope) to `GreyEditSession.Open`. No drag-loop restructuring yet (Phase 6).
5. Move the orchestrator's scheduler, `s_pending`, `s_nodes`, `s_structure`, `RefreshStructure`
   and spline following into the queue and graph. The orchestrator keeps only graph edits (add or
   remove a cut, explode, naming, Operator visibility). Delete the forwarding members.
6. Replace the polled watchers with change events where the event arrives during the drag.
   **To verify first:** whether `changesPublished` reports Transform changes on every frame of a
   move-gizmo drag or only on release. If only on release, one selection-scoped polled watcher
   stays, merged from the three.

### 5.5 Gate

Reference meshes identical. Bake counts equal or lower for every recorded action. Manual checklist
passed by Davudh. Round trip clean.

## 6. Phase 3 - Mesh store

Medium to large. Removes the recurring mesh-loss and prefab problems as a class.

### 6.1 What exists today

About 450 lines of `GreyPrimitive.cs` (`:839-1228`) decide where a mesh lives, plus
`GreyPrimitiveSaveHook`, `GreyPrimitiveApplyGuard`, `GreyMeshOrphanSweep`,
`SplitSharedSceneEmbeddedMeshes` and `ClearStaleColliderMesh`. Ownership of a scene-embedded mesh
is decided from an instance id that is stale after every load, a per-primitive cache and a scan of
all loaded primitives. The runtime file has 14 `#if UNITY_EDITOR` blocks.

### 6.2 Target

**`GreyMeshStore`** (`Ed/Greybox/Persistence/`), the only code that creates, forks, embeds, removes
or saves a grey mesh.

- The component keeps its five binding fields exactly (`_mesh`, `_colliderMesh`, `_meshOwnerId`,
  `_colliderMeshOwnerId`, `_meshOwnerGuid`) and exposes them to the store through one internal
  accessor. Values written are the values written today, so a file saved by the new code is
  readable by the old code.
- One resolved location per bake, `GreyMeshHome`: SceneObject, PrefabInstance, PrefabStage,
  PrefabAsset. One table states, per home, what today's code does:

| Home | Mesh lives in | Rebuild writes | Recorded | File written |
|---|---|---|---|---|
| SceneObject | scene | in place when owned, else a new mesh | component dirtied | scene save |
| PrefabInstance | scene | forks from the prefab's bake on first rebuild | overrides on the five fields | scene save |
| PrefabStage | prefab sub-asset | in place when this component owns it, else new sub-assets | mesh dirtied | stage save |
| PrefabAsset | prefab sub-asset | same | mesh dirtied | immediately |

- Session bakes use the same resolution with persistence off (today's `EnsureLiveMeshTargets`).
- Ownership index: `mesh -> primitives that reference it`, built in one pass when a scene or stage
  loads and kept current by the store. It replaces the per-bake scan and the per-primitive cache.
  It must give today's answers: a mesh referenced by two primitives is owned by neither, so the one
  that rebuilds forks.
- Moved into the store unchanged in behaviour: stage relink on open and after a domain reload
  (pairing by order, type and name is a Unity limitation and stays), stale collider twin removal
  before save, save-after-scene-save, apply guard (record during the apply, re-bake the asset
  after it, sweep, revert the instance's local bake when nothing else is overridden), the orphan
  sweep and its two menu commands (C8), duplicate split.
- The orphan sweep keeps its name rule (`StartsWith("Grey")` and unreferenced by any MeshFilter or
  MeshCollider). A mesh sub-asset carries no other marker, and IrisDiaphragm meshes must stay
  outside it.

### 6.3 How the runtime bake reaches the store

- The bake becomes three calls: `store.Acquire(primitive, options)` returns the two target meshes;
  `primitive.GenerateInto(targets, options)` (runtime: shape or cut shape, planar UV, flip,
  collider twin, assignment to MeshFilter and MeshCollider); `store.Commit(primitive, targets)`.
- `GreyPrimitive.RebuildMesh()` calls a static delegate set by the store's `[InitializeOnLoad]`
  (the pattern `CutBakeScheduler` uses today). With no delegate it runs the player path
  (`EnsureMesh`), unchanged.
- Result: `GreyPrimitive.cs` holds shared parameters, the cut list, generation and the binding
  fields; two `#if UNITY_EDITOR` blocks remain.

### 6.4 Persistence battery

An edit-mode test (bridge-run, on temporary copies) over homes x actions. Actions: rebuild,
duplicate, paste, undo/redo of each, drag session then save, Apply All, apply one component, revert,
stage open - edit - save - reopen, domain reload with a stage open, scene save and reload, delete
and undo. After each: every primitive's mesh references are valid after save and reload, no two
primitives share a mesh unless they are instances of one prefab, the prefab holds no unreferenced
grey sub-assets, and the file diff holds only the expected fields.

### 6.5 To check before implementing

- What the 52 primitives with `_mesh: {fileID: 0}` in BoD Arena are (Operators, or lost bakes).
- What asset the `_mesh` references by GUID in Gym (29), Red Cage (12), Red Arena (12) and Photo
  Booth (11) point to: a prefab's bake, or old external mesh assets.
- Both become rows in the battery.

### 6.6 Gate

Reference meshes identical, round trip clean, persistence battery passes, bake counts unchanged.

## 7. Phase 4 - Boolean input contract

Large. Planned against the Boolean speed change (section 1.1). This phase restructures how inputs
reach the cut; it does not change either cut algorithm.

### 7.1 What exists after the speed change

Two cut paths, chosen in `GreyBooleanBake.ComputeSolid` by the Subject's type:

| | Subject is a box, compound, mesh or another bake | Subject is a road or a pipe |
|---|---|---|
| Entry | `ComputeSolid` | `ComputeCurvedChainSolid` |
| Cut | `CsgCellSubtraction.Subtract`, all cut levels in one call | `CsgCutter`, piece by piece, per level |
| Operator given as | a list of `CsgCell` per level: a pipe in cells (`CurvedOperatorCells`), anything else as one cell | polygons (`perCell: false`) |
| BSPs built | the Subject once, each cell once; none over fragments | per piece |

Rules of the cell subtraction. They are behaviour, and stay true through this phase:

1. A Subject polygon keeps what lies outside every cell. Coplanar with a cell face: removed when
   it faces the same way, kept when it faces the other way.
2. An Operator face keeps what lies inside the Subject and outside every other Operator. Coplanar
   with a Subject face: removed. Coplanar with a face of another Operator: removed, except that
   the earlier Operator keeps a face both have facing the same way.
3. A face is not clipped by the other cells of its own Operator.
4. A polygon is clipped by a cell only when its bounds reach the cell's bounds and the cell does
   not lie off one side of the polygon's plane.
5. A cell takes nothing outside its own bounds.
6. Every cell handed in is a closed solid; `surface` is the subset of its polygons that is a real
   surface of the Operator.
7. A polygon that loses nothing comes back as the same object. Polygons are therefore never
   modified after creation, by the cut or by anything that reads a cached solid.
8. Result polygons may have T-junctions; every consumer of a baked solid (the remesh, the next
   bake) is plane-based. Nothing depends on the order of polygons in a solid.

The type switch this phase removes is still there, in three places: Subject polygons in
`ComputeSolid`, `AddOperatorPolygons` (box / compound / curved / mesh / another bake, plus the
`perCell` flag), and `ComputeCurvedChainSolid`.

### 7.2 Target contract

Every type states its solid through virtuals on the base class. The bake asks the same questions
of every input and holds no `is Greybox` test.

- **As an Operator: cells.** `AddSolidCells(request, cells)` adds closed cells, each polygon
  carrying its surface id and whether it is surface or only closes the cell.
  - Greybox: one cell, six faces with their frames.
  - Greypipe: one cell per ring step and side, as `AddSolidPatches` with `CsgSourcePatch.cell >= 1`
    gives today (wall quad, ring faces, side faces, end fans).
  - Greyroad: one cell (cell 0), as today.
  - `GreyboxCompound`: one cell, the union of its parts (`CsgSolid.Union`, as
    `AddCompoundPolygons` does today). Parts as separate cells is not equivalent: rule 3 would
    keep the walls between overlapping parts.
  - A cut primitive or a legacy `GreyBooleanResult`: its baked solid as one cell.
  - Any other type (an outside subclass): its render mesh as one cell, as today.
  - `CurvedOperatorCells` and the `perCell` parameter go; grouping polygons into cells is the
    type's own job.
- **As a Subject: a solid, or regions.** A type either gives its whole closed solid (box,
  compound, mesh, another bake), or declares that it is cut by region and gives strips near the
  Operators plus its untouched remainder (road, pipe: today's `AddSolidPatches` with `regions`,
  `inside`, `outside`). `TryGetCurvedChain` becomes a property of the type, not a type test.
- **Bounds.** `TryGetSolidBounds` for every type.
- **Request.** One value replaces the loose parameters: target space matrix, regions, draft,
  ring spacing.

### 7.3 Surface identity

- The integer ranges (0-5, 20+f, 100/101, 200+level, 1000/2000+part*6+f, `k_SourceBase`) are
  replaced by one `GreySurfaceId` value (source index, role and cut level, part, face, kind)
  packed into the int the CSG carries, with pack and unpack in one place.
- The limit where a compound part beyond the range falls back to the body tag goes.
- `FreezeOperatorFaces` per Operator and the `_sources` roles keep their meaning; they read the
  id through the same accessor.

### 7.4 Split of GreyBooleanBake

- Geometry core (no `GreyPrimitive`, no `Mesh`): the solid builder (Subject polygons + Operator
  cells -> `CsgCellSubtraction`, or the region path -> `CsgCutter`) and the surface mesher (face
  remesh, strip remesh, failure dump).
- `Editools`: an adapter that asks the primitives for their solids, runs the builder and mesher,
  and writes the `Mesh` and the material slots.
- Per-bake fields (`_subjLocal`, `_opLocal`, `_subjPartLocal`, `_opPartLocal`, `_sources`) become
  a context object created per bake. The cached solid (`_bakedSolid`) stays on the bake.
- The two emit paths (`EmitSurface` for framed box faces, `EmitCurvedStrip` / `EmitFlatFace` for
  the rest) are merged only if the reference meshes stay identical; otherwise both stay behind
  the contract.

### 7.5 Legacy model

`GreyBooleanResult` stays as a class and keeps loading, re-baking, exploding and being cut (C5).
Its inputs are graph edges since Phase 2, so the legacy reconcile shrinks to the wrapper's own
setup. See decision D1 for creating new wrappers.

### 7.6 Made possible, not planned

Each is an algorithm or behaviour change and needs its own decision.

- One cut path: a road or pipe Subject through the cell subtraction too (decision D6).
- A road Operator in cells per ring step, like a pipe. A long road is one BSP today.
- One outline pass shared by the render mesh and the collider mesh (the bake runs twice per
  rebuild today; the context object of 7.4 is where the shared result would live).
- Progress, cancel and a timing log for long bakes, driven by the rebuild queue.

### 7.7 Gate

- Reference meshes identical on every Boolean in the corpus (this phase changes structure only, so
  the solids and the remesh input are the same).
- Geometry tests pass, including the cases for rules 1-8 and the cell-versus-reference comparison.
- Pipe, road and box batteries pass.
- Whole-bake time per Boolean not higher than the numbers recorded in 3.0.

## 8. Phase 5 - Splines and class split

Medium. No serialized change is possible here (C1, C2), which fixes the shape of the solution.

- `Greyroad.RoadVertex` and `Greypipe.SplineVertex` stay two structs with their current field
  names. A shared base struct or a nested common part would change the serialized property paths.
- The shared code becomes `GreySpline<TVertex> where TVertex : struct, IGreySplineVertex` in the
  geometry core: a plain class that works on the owner's own `List<TVertex>` and needs only
  position, handle rotation and handle length. It takes the 37 methods the two classes both have
  (`EvaluateBezier`, `SegmentLengthTable`, `InsertVertex`, `AnchorVertex`, `AddBranch`,
  `RecenterPivot`, sampling) and the two `SplineSample` structs become one.
- Branch attachment differs (`_branchOffset` is a float on a road, a Vector2 on a pipe): the
  parameter math is shared, the offset stays with the owner.
- The editor adapters `GPSpline`, `GPSplinePipe`, `GPSplineRoad` (`GPEditSpline.cs:1137-1314`)
  reduce to the owner-specific parts.
- A ledge is a `Greyroad` with `_ledgeSource` set, a branch is one with `_branchSource` set. They
  cannot become separate components. `Greyroad` stays one component and delegates to plain
  classes: cross-section and rings, UVs, ledge following, branch attachment, gaps and corner
  offsets, solid patches. `Greypipe` the same: surfaces and shell, links, shared-spline clones,
  solid patches.
- The solid-patch code of both types is moved under a fixed contract: every pipe cell is a closed
  solid with `CsgSourcePatch.cell >= 1`, a road is cell 0 (rule 6 of section 7.1). The per-cell
  closedness check of the pipe battery covers it.
- Optional, only with identical reference meshes: the road builds its render mesh and its solid
  from one surface list, as the pipe does since Shell Width.
- Gate: reference meshes identical for every road and pipe; pipe battery and the new road battery
  pass; round trip clean.

## 9. Phase 6 - Edit Mode drag loop

Medium to large, and the one phase whose result is judged by hand.

- `GPDragLoop` owns what the three handlers each repeat: `hotControl`, the 3 px click threshold,
  re-apply only when Ctrl/Shift/Alt changed, key-event swallowing, the undo group (open, label,
  collapse), the edit session (always closed, including on abort), repaint.
- `GPDragOperation` (Begin, Apply, Finish, Abort) per kind of drag. What an operation declares,
  taken from how the three handlers differ today:

| Aspect | Box | Spline | Ledge |
|---|---|---|---|
| Undo opens | at press | at press | at press, or past the threshold for Create and Extrude |
| Registered for undo | box, followers, seam solver scope | transform + object, dependents | each ledge |
| Per event | rebuild box, sync seam corners | rebuild spline and extra splines | rebuild ledge and followers |
| Reacts to key events | on modifier change | on modifier change | Edge drags only |
| Finish | recenter if the setting is on, finish extrusions, select created boxes | recenter (own undo record), press-only Branch and Chamfer act as clicks | select the created ledge |
| Special | mirror extrude uses `Undo.RevertAllDownToGroup` | | |

- Booleans no longer need a per-handler call: the queue follows the rebuilt primitive (Phase 2).
- State: the 135 static fields of `static partial class GPEdit` move to instance fields of the
  operation that uses them (they end with the drag) and to one `GPEditState` object (mode,
  selection kind, hover). `GPEdit` keeps its name, its static entry points, the shortcut dispatch
  (C17) and `GPEdit_Enabled`.
- Hit-testing and drawing code is moved with its fields, not rewritten.
- Behaviour fixes that come with it (see D4): the box and ledge abort paths leave the deferred
  scope open today.
- Gate: manual checklist passed by Davudh, bake counts unchanged, undo labels and step counts
  unchanged.

## 10. Phase 7 - Close

- Delete what the phases left only for forwarding.
- Update `Editools_Spec.md` (Grey Primitive, Boolean and Edit Mode sections) to the new structure.
- Record the final bake counts and reference meshes as the new baseline.

## 11. Order and size

| Phase | Size | Depends on | Open work that must be committed first (section 1.1) |
|---|---|---|---|
| 0 Regression checks | medium | | Boolean speed change (3.0 verifies it) |
| 1 Geometry core assembly | small | 0 | Boolean speed change (`GreyboxCsg`, `GreyFaceOutline` move) |
| 2 Rebuild queue, edit session | large | 0 | "boolean-operand" session (inspector, orchestrator) |
| 3 Mesh store | medium-large | 2 | none |
| 4 Boolean contract | large | 1, 2 | Boolean speed change |
| 5 Splines, class split | medium | 1, 4 (solid cells) | none |
| 6 Edit Mode drag loop | medium-large | 2 | none |
| 7 Close | small | all | |

Phases 3, 5 and 6 are independent of each other after 2 and can be done in any order. Every phase
is a set of commits in the Editools submodule that leaves the tools fully working.

## 12. Risks

- R1. Baked meshes may not be bit-stable between two rebuilds on the same code (float order).
  Phase 0 measures this first; the comparison then uses quantized hashes plus counts, and the
  baseline list of unstable primitives.
- R2. Whether change events arrive during a transform-gizmo drag (step 5.4.6). Fallback stated.
- R3. The prefab stage loads sub-asset meshes as stage copies and nulls them on save; the relink
  that handles it depends on Unity behaviour. It is moved without edits and covered by the battery.
- R4. Order of `[InitializeOnLoad]` versus the first `RebuildMesh` after a domain reload (the
  static delegate of 6.3). `RebuildMesh` before the store registered must log an error, not run the
  player path silently.
- R5. Graph build time on the largest scenes (Red Cage 415 boxes, Joint 1530 meshes). Built once
  per load in one pass; measured in Phase 2 step 1.
- R6. A file saved by new code must still open in old code (teammates on an older submodule ref).
  Held by C2 and by writing today's field values.
- R7. The Boolean speed change is the baseline and has not run in the editor. A fault found in it
  after the reference meshes are captured means capturing them again. Step 3.0 comes first for
  this reason.
- R8. Scenes hold Boolean meshes baked by the old cut. They stay valid and are replaced one by one
  as each Boolean is next rebuilt, so scene diffs after the speed change show mesh data changing
  on Booleans nobody reshaped. This is expected and is not a contract break (C3 holds: nothing
  rebuilds on load).
- R9. Cached solids share polygon objects with their inputs (rule 7 of section 7.1). Code moved in
  Phase 4 that edits a polygon in place would corrupt another bake's cache. `CsgPolygon` gets
  read-only members where the compiler can enforce it.

## 13. Decisions for Davudh

Answered 2026-12-02:

- D1: (b). Existing wrappers load, re-bake, explode and can be cut. The Result Operator field stops
  creating wrappers; new cuts use the in-place model. "Convert to in-place cut" is an opt-in command.
- D2: both. Edit-mode scripts run inside the open editor on whatever scene is open, plus the
  offline geometry project.
- D3: yes. A `Greyquad` is refused as a Boolean input.
- D4: yes. Both gaps are fixed.
- D5: generated per machine into `Library/GreyReference/`, from the scene open in the editor.
  This replaces the `Tests~/Reference` location and the fixed corpus of section 3.1.
- D6: not answered; stays out.

- D7: approved 2026-12-02. Two new `[InitializeOnLoad]` classes (`GreyChangeListener` in Phase 2,
  `GreyMeshStore` in Phase 3) replace the six existing ones. The debug agent may trigger a Unity
  refresh and compile at each checkpoint (also approved).

The questions as asked:

- D1. Legacy "Boolean Result" wrappers. The inspector's Result Operator field can still create new
  wrappers. Options: (a) keep creating them, (b) keep loading and editing existing ones but route
  new cuts to the in-place model, plus an opt-in "Convert to in-place cut" command. (b) removes a
  whole model from new content; it changes what that one field does.
- D2. Test location: `Tests~` (net8 project plus bridge-run scripts, no Unity Test Framework) as
  planned above, or Unity Test Framework edit-mode tests.
- D3. Whether a type with no solid (`Greyquad`) should be refused as a Boolean input with a clear
  message, or keep whatever today's mesh path does with it.
- D4. Known gaps that the new structure would fix as a side effect, each a small behaviour change:
  the deferred scope left open after an aborted box or ledge drag; a prefab created by dragging a
  baked scene object having no embedded bake until it is rebaked.
- D5. Where the reference mesh data lives: tracked in the submodule (`Tests~/Reference`, several
  MB of JSON) or generated per machine into `Library/`.
- D6. One cut path. After Phase 4 a road or pipe Subject could go through the cell subtraction
  like every other Subject, which would remove `CsgCutter` and the region path. It changes the
  meshes of every cut road and pipe, so it is judged by volume, area and open edges, not by
  identical reference meshes. Not part of this plan unless chosen.

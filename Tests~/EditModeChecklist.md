# Grey Primitive manual checklist

Checks a script cannot do: input response during a drag, undo steps, what gets saved. Run the part
that matches what changed. Each line is one action and what must be true after it.

## A. After any change to rebuild or drag code

1. Drag a Greybox face in Edit Mode. The box follows the cursor; on release the mesh is final (the
   Inspector shows "Mesh: Serialized" after a save).
2. Same on a box that is cut by an Operator. The cut updates during the drag (coarser), and is full
   quality right after release.
3. Drag a spline vertex of a road that has a ledge. The ledge follows.
4. Drag a spline vertex of a road or pipe cut by a box. The cut follows.
5. Move an Operator with the move gizmo. The cut follows; full quality on release.
6. Drag a slider in the Inspector of a cut primitive. Draft during the drag, full on release.
7. Hold Shift during a long face drag on a big Boolean. The drag does not get slower over time and
   the release is immediate.
8. Ctrl+Z after each of 1-6: one step back restores the shape, the mesh and every dependent
   (ledge, Boolean). Ctrl+Y restores it again.
9. Edit > Undo shows the labels: "Edit Boolean", "Explode Boolean", "Add Boolean Operator",
   "Remove Boolean Operator", "Set Boolean Cut Material", "Create Ledge", "Extrude Ledge",
   "Extend Spline", "Insert Vertex", "Delete Vertex", "Delete Vertices", "Reset Handle",
   "Reset Banking", "Split Linked Greyboxes", "Recenter".

### Greybox face subdivision

1. Use a 4 m cube with manager density 1 and Subdiv Mult 2.
   Select two faces. Shift+RMB on one face handle. Enter 0.5 and press Enter.
   Only that face changes from an 8x8 grid to 4x4. The render mesh has 672 triangles.
   The collider keeps 12 triangles. Undo and redo each take one step.
2. Reopen the field. Change the value and press Esc. The value stays at 0.5.
   Set Subdiv Mult to 1. The face uses a 2x2 grid. Save and reopen the scene.
   Set the face to 0 for one quad, then 1 for the same grid as the other faces.
3. Check the same shortcut on a cut box. RMB drag still extrudes a linked box.
   Alt+RMB drag extrudes an independent box. RMB click on an edge still splits the box.

## B. After a change to how meshes are saved

10. Rebuild a scene object, save, reload the scene: mesh still there.
11. Duplicate a primitive, edit the copy: the original does not change.
12. Rebuild a prefab instance in a scene, save, reload: the instance keeps its own mesh; Revert
    brings the prefab's mesh back.
13. Apply All on that instance: the prefab shows the new shape in every other instance, and the
    instance no longer overrides its mesh.
14. Open the prefab in Prefab Mode, rebuild, save, reopen: mesh still there, no extra "Grey" meshes
    under the prefab asset in the Project window.
15. Leave Prefab Mode open, trigger a script recompile, save the prefab: mesh still there.

## C. Changes made on 2026-12-02

16. Abandoned drag: start a Greybox face drag and delete the box mid-drag with a shortcut. Then
    press Rebuild Mesh on a primitive that is cut by an Operator: the cut comes out at full
    subdivision. Before the change every Boolean stayed at draft quality (no subdivision) and no
    rebuild was saved until the next completed drag.
17. Greyquad as Operator: on a Greybox press Pick and click a Greyquad. Nothing is added and the
    Console shows "A Grey object without a volume (a Greyquad) cannot be cut or used as an
    Operator."
18. A Boolean that already has a Greyquad Operator (old data) still shows and rebuilds as before.

## D. Rebuilds are followed (in the defer shadow until tested)

After any rebuild of a primitive, the Booleans and linked groups built from it rebuild by themselves.

19. Select a Greybox that is an Operator of a Boolean and run Fit to Selection (or any tool that
    reshapes the box outside Edit Mode), with the Inspector closed. The cut follows within a
    moment.
20. With Edit Mode off, change a road or pipe that is cut by a box through the Inspector. The cut
    follows.
21. Drag a face of a box that is welded to a second box, where the second box is an Operator. The
    cut follows the second box.
22. Change the Vertex Density on a Grey Primitive Manager with Booleans under it. It takes as long
    as before (each Boolean is cut once, not twice).
23. Duplicate a Boolean with Ctrl+D. It takes as long as before.
24. Part A, lines 1-8: no drag is slower than before, and one Ctrl+Z still undoes one action.

## E. Later changes of 2026-12-02

25. Creation parent: select an Operator inside a Boolean and press Ctrl+G. The new box is a
    sibling of the Boolean, not a child of it. Same with a box selected inside "Linked Greyboxes"
    and a ledge selected inside "Linked Greyroads": the new object lands beside the group.
    Same for Ctrl+T, Ctrl+R, Ctrl+Q and GameObject > 3D Object > Grey...
26. Select a plain box that is in no group and press Ctrl+G: the new box is its sibling, as
    before.
27. Undo with Edit Mode on: undo a face drag on a box that feeds a Boolean. The box and the cut
    return to the earlier shape, and the Boolean is cut once (turn on One Hamsa > Editools >
    Greybox > Log Grey Bakes and read the Console line).
28. Undo a Vertex Density change with the manager's Inspector open: everything under the manager
    returns to the earlier density, each primitive baked once.
29. Prefab from a scene object: drag a baked Greybox from the Hierarchy into the Project window.
    Drag the new prefab into another scene: it shows its mesh. Before, the prefab had no mesh
    until it was rebuilt in Prefab Mode.
30. Drags (part A, lines 1-7) once more: box face, edge, corner and extrude, spline vertex and
    handle, ledge edge, create ledge. Hold and release Shift, Ctrl and Alt during each. The
    event handling of these three drags now runs through one function.

## F. Auto LOD

Run `GreyLodTests` with [RunScript.cs](EditMode/RunScript.cs) and empty arguments in Edit Mode.
For the manual checks, use a test scene with a static Greybox, a Greypipe and a Greyroad.
Set Auto LOD to Override on their manager. Set the minimum triangle count to zero.
Add two levels with subdivision multipliers of 0.5 and 0.25. Use dense enough source meshes
for both levels to reduce the triangle count.

31. Move the Scene camera through both transitions. Each primitive switches independently.
    The last level stays visible. Collision stays fixed.
32. Drag a face or a spline handle. Release it and save immediately. Reopen the scene.
    All levels match the edited shape. Save again and check for duplicate meshes.
33. Add a nested manager. Select Override and clear its levels. Only that branch loses its
    generated LODs. Undo and redo. Switch to Inherit and back to Override. The list stays empty.
    Copy from Parent restores the levels. Edit the parent and check the difference indicator.
34. Duplicate an eligible object. Edit its copy and recenter its pivot. All levels align and
    the original stays unchanged. Move the copy outside the manager and check for stale LODs.
35. Cut a primitive with another primitive. The Operator stays hidden at every distance.
    Explode the Boolean. No extra geometry remains at the old position.
36. Create a prefab from the manager hierarchy. Edit a primitive on one instance.
    The second instance keeps its meshes. Apply All and reopen the prefab.
    Both instances now use the prefab meshes at every level.
37. On a prefab instance, clear an overriding manager's list. Check that only LOD0
    renders. Restore inheritance and check that the lower levels return.

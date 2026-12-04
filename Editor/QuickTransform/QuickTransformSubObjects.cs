using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// Quick Transform on Grey Primitive sub-objects. While Grey Primitive Edit Mode has faces, edges,
/// corners or spline vertices selected, the bounding box wraps their points and W/E/R move, rotate and
/// scale those points instead of the selected objects. Grey Primitive Edit Mode owns the points
/// (GPEditSubSelectionTransform.cs); this file turns each drag event into one world-space transform of them.
///
/// Differences from the object controls: Shift does not duplicate, and a single-axis scale goes down
/// to zero, which puts every point on the anchor plane.
/// </summary>
static partial class QuickTransform
{
    // The preview or the operation in progress acts on the sub-object selection, not on Selection.transforms.
    static bool s_subObjects;

    static Quaternion s_subObjectBoxRotation = Quaternion.identity;  // box orientation fitted before the press
    static Quaternion s_subObjectDragRotation = Quaternion.identity; // rotation the drag has applied to the points
    static readonly float[] s_subObjectExtents = new float[3];       // box half-extents before the minimum-extent clamp
    static readonly List<Quaternion> s_subObjectOwnerRotations = new List<Quaternion>(8);
    static readonly Transform[] s_noTransforms = new Transform[0];

    /// <summary>
    /// Bounding box of the sub-object selection's points. Before a press it is oriented like the object
    /// box: on the owning primitive's axes for one primitive, on the tightest of the world axes and the
    /// primitives' axes for several. From the press on it keeps that orientation and turns with a rotate.
    /// </summary>
    static void ComputeSubObjectBounds()
    {
        s_cornerCloud.Clear();
        s_subObjectOwnerRotations.Clear();
        GPEdit.CollectSubSelectionPoints(s_cornerCloud, s_subObjectOwnerRotations);
        // Legitimate filter: the primitives were deleted under the drag; the box keeps its last shape.
        if (s_cornerCloud.Count == 0) return;

        if (phase == Phase.Idle) s_subObjectBoxRotation = FitSubObjectBoxRotation();
        Quaternion rotation = phase == Phase.Idle
            ? s_subObjectBoxRotation
            : Quaternion.Normalize(s_subObjectDragRotation * s_subObjectBoxRotation);

        ProjectCloud(rotation, s_cornerCloud, out Vector3 min, out Vector3 max);
        Vector3 axR = rotation * Vector3.right;
        Vector3 axU = rotation * Vector3.up;
        Vector3 axF = rotation * Vector3.forward;
        boundsAxes = new[] { axR, axU, axF };

        Vector3 mid = (min + max) * 0.5f;
        Vector3 ext = (max - min) * 0.5f;
        boundsCenter  = axR * mid.x + axU * mid.y + axF * mid.z;
        boundsExtents = new[] { ext.x, ext.y, ext.z };
        for (int i = 0; i < 3; i++) s_subObjectExtents[i] = ext[i];
    }

    static Quaternion FitSubObjectBoxRotation()
    {
        if (s_subObjectOwnerRotations.Count == 1) return Quaternion.Normalize(s_subObjectOwnerRotations[0]);

        // World axes are the baseline; a primitive's rotation must beat them by 1%, as for a multi-selection.
        Quaternion best = Quaternion.identity;
        float bestVolume = ProjectCloud(Quaternion.identity, s_cornerCloud, out _, out _) * 0.99f;
        foreach (var ownerRotation in s_subObjectOwnerRotations)
        {
            Quaternion q = Quaternion.Normalize(ownerRotation);
            float volume = ProjectCloud(q, s_cornerCloud, out _, out _);
            if (volume < bestVolume)
            {
                best = q;
                bestVolume = volume;
            }
        }
        return best;
    }

    /// <summary>Starts an operation on the sub-object selection: no transform is a drag target, and the pivot is the points' average.</summary>
    static void BeginSubObjectDrag()
    {
        dragTargets = s_noTransforms;
        SnapshotTransforms();
        GPEdit.BeginSubSelectionTransform(out selectionPivot);
        s_subObjectDragRotation = Quaternion.identity;
    }

    static void MoveSubObjects(Vector3 delta)
        => GPEdit.ApplySubSelectionTransform(Matrix4x4.identity, Vector3.zero, delta, GetUndoName());

    static void RotateSubObjects(Quaternion rotation, Vector3 pivot)
    {
        s_subObjectDragRotation = rotation;
        GPEdit.ApplySubSelectionTransform(Matrix4x4.Rotate(rotation), pivot, Vector3.zero, GetUndoName());
    }

    /// <summary>
    /// Scales the points by <paramref name="factor"/> along <paramref name="axis"/> and, when it is not
    /// zero, along <paramref name="secondAxis"/>, around <paramref name="anchor"/>. Both axes are unit vectors.
    /// </summary>
    static void ScaleSubObjects(Vector3 anchor, Vector3 axis, Vector3 secondAxis, float factor)
    {
        var linear = Matrix4x4.identity;
        for (int column = 0; column < 3; column++)
        {
            Vector3 basis = Vector3.zero;
            basis[column] = 1f;
            Vector3 scaled = basis
                + axis * (Vector3.Dot(basis, axis) * (factor - 1f))
                + secondAxis * (Vector3.Dot(basis, secondAxis) * (factor - 1f));
            linear.SetColumn(column, scaled);
        }
        GPEdit.ApplySubSelectionTransform(linear, anchor, Vector3.zero, GetUndoName());
    }

    static void ScaleSubObjectsUniform(Vector3 anchor, float factor)
        => GPEdit.ApplySubSelectionTransform(Matrix4x4.Scale(Vector3.one * factor), anchor, Vector3.zero, GetUndoName());
}

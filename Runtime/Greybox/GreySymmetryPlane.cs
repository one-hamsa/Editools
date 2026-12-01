using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// Makes the grey primitives under it in the hierarchy symmetric across a mirror plane. The plane
/// is positioned by a separate object, the <see cref="Handle"/>: it passes through the handle and
/// faces the handle's Z axis, so the plane moves without the geometry. An update (the inspector
/// button) keeps the geometry on one side, hides the geometry on the other side and generates the
/// mirrored half under <see cref="Output"/>. Nothing updates on its own: after an edit to the kept
/// half or a move of the handle, update again. The generated objects are replaced on every update,
/// so edits to them are lost.
/// </summary>
[DisallowMultipleComponent]
public class GreySymmetryPlane : MonoBehaviour
{
    [SerializeField]
    [Tooltip("The object that positions the mirror plane. The plane passes through it and faces its " +
             "Z axis. Move and rotate it freely, then update.")]
    GreySymmetryPlaneHandle _handle;

    [SerializeField]
    [Tooltip("Off: keep the geometry in front of the plane (the handle's +Z side, where the arrow " +
             "points) and mirror it to the back. On: keep the back and mirror it to the front.")]
    bool _keepBackSide;

    [SerializeField, Min(0f)]
    [Tooltip("Distance in meters within which geometry counts as lying on the plane. An object that " +
             "crosses the plane by less than this is mirrored whole instead of cut.")]
    float _planeTolerance = 0.001f;

    [SerializeField, Min(0f)]
    [Tooltip("Side length in meters of the plane drawn in the Scene View. Display only: the mirror " +
             "plane has no edges.")]
    float _displaySize = 20f;

    [SerializeField, HideInInspector]
    [Tooltip("Root of the generated objects: the kept halves of objects that cross the plane, and " +
             "the mirrored copies. Replaced on every update.")]
    Transform _output;

    [SerializeField, HideInInspector]
    [Tooltip("What the last update hid: the GameObjects it deactivated and the renderers and " +
             "colliders it disabled. The next update or Clear shows them again.")]
    List<Object> _hidden = new List<Object>();

    public GreySymmetryPlaneHandle Handle
    {
        get => _handle;
        set => _handle = value;
    }

    /// <summary>1 when the handle's +Z side is kept, -1 when its -Z side is kept.</summary>
    public float KeptSideSign => _keepBackSide ? -1f : 1f;

    public float PlaneTolerance => _planeTolerance;
    public float DisplaySize => _displaySize;

    public Transform Output
    {
        get => _output;
        set => _output = value;
    }

    public List<Object> Hidden => _hidden;
}

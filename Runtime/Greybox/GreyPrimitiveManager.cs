using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// The nearest manager controls subdivision density. Auto LOD settings come from
/// the nearest manager with Override selected, including an empty list to disable LODs.
/// </summary>
[UnityEngine.Scripting.APIUpdating.MovedFrom(true, sourceNamespace: "", sourceAssembly: null, sourceClassName: "GreyboxManager")]
public class GreyPrimitiveManager : MonoBehaviour
{
    [SerializeField]
    [Tooltip("Default parent for new Grey Primitives outside a manager. Only one manager per scene can be Primary.")]
    bool _primary;

    public bool Primary => _primary;

    [SerializeField]
    [Tooltip("Enable or disable adaptive subdivision for all grey primitives in this hierarchy.")]
    bool _subdivisionEnabled = true;

    [SerializeField]
    [Tooltip("Target vertex density in vertices per meter. Applied to all grey primitives " +
             "in this hierarchy when subdivision is enabled.")]
    float _vertexDensity = 1f;

    [SerializeField]
    [Tooltip("Global multiplier for length-axis subdivisions on Greypipes (rings along the spline). " +
             "Stacks with each pipe's local Length Subdiv Multiplier. 1 = no extra change.")]
    float _greypipeLengthSubdivMultiplier = 1f;

    [SerializeField]
    [Tooltip("Global multiplier for circumference subdivisions on Greypipes (sides of the tube). " +
             "Stacks with each pipe's local Girth Subdiv Multiplier. 1 = no extra change.")]
    float _greypipeGirthSubdivMultiplier = 1f;

    [SerializeField]
    [Tooltip("Global multiplier for length-axis subdivisions on Greyroads (rings along the spline). " +
             "Stacks with each road's local Length Subdiv Multiplier. 1 = no extra change.")]
    float _greyroadLengthSubdivMultiplier = 1f;

    [SerializeField]
    [Tooltip("Global multiplier for top/bottom-edge subdivisions on Greyroads. " +
             "Stacks with each road's local Width Subdiv Multiplier. 1 = no extra change.")]
    float _greyroadWidthSubdivMultiplier = 1f;

    [SerializeField]
    [Tooltip("Global multiplier for left/right side-edge subdivisions on Greyroads. " +
             "Stacks with each road's local Side Subdiv Multiplier. 1 = no extra change.")]
    float _greyroadSideSubdivMultiplier = 1f;

    [SerializeField]
    [Range(0f, 1f)]
    [Tooltip("Global edge smoothing for Greyroads — relaxes how banking, width and height " +
             "transition between handles. 0 = stiff (each transition eases to a flat stop at " +
             "every handle), 1 = fully relaxed flow through handles. Never overshoots, and the " +
             "value is always exact at each handle. Stacks (multiplies) with each road's local " +
             "Edge Smoothing. Cross-sections remain perpendicular to the path; use the road's " +
             "Spline Smoothing to change the curve itself.")]
    float _greyroadEdgeSmoothing = 1f;

    public float VertexDensity => _subdivisionEnabled ? Mathf.Max(0f, _vertexDensity) : 0f;

    public float GreypipeLengthSubdivMultiplier => Mathf.Max(0.01f, _greypipeLengthSubdivMultiplier);
    public float GreypipeGirthSubdivMultiplier  => Mathf.Max(0.01f, _greypipeGirthSubdivMultiplier);

    public float GreyroadLengthSubdivMultiplier => Mathf.Max(0.01f, _greyroadLengthSubdivMultiplier);
    public float GreyroadWidthSubdivMultiplier  => Mathf.Max(0.01f, _greyroadWidthSubdivMultiplier);
    public float GreyroadSideSubdivMultiplier   => Mathf.Max(0.01f, _greyroadSideSubdivMultiplier);

    public float GreyroadEdgeSmoothing => Mathf.Clamp01(_greyroadEdgeSmoothing);

#if UNITY_EDITOR
    [SerializeField, Tooltip("Save generated Grey meshes under this manager, including nested managers, in a separate asset beside the scene. Prefab assets keep their own meshes.")]
    bool _saveMeshesAsSeparateAsset;

    public bool SaveMeshesAsSeparateAsset
    {
        get => _saveMeshesAsSeparateAsset;
        set => _saveMeshesAsSeparateAsset = value;
    }

    public const int DefaultMinLodTriangles = 256;
    public const int MaxLodLevels = 7; // Unity allows eight levels including the original mesh.

    [System.Serializable]
    public struct LodLevel
    {
        [SerializeField, Tooltip("Enter this level below this fraction of screen height, after LOD bias.")]
        float _screenHeight;
        [SerializeField, Range(0f, 1f), Tooltip("Scale the primitive's original subdivision density. 1 keeps full density.")]
        float _subdivisionMultiplier;
        [SerializeField, Tooltip("Replace the subdivision multiplier for each pipe and road axis. Other primitives keep the common multiplier.")]
        bool _overrideAxisMultipliers;
        [SerializeField, Range(0f, 1f), Tooltip("Scale the number of rings along the pipe, including bends.")]
        float _pipeLength;
        [SerializeField, Range(0f, 1f), Tooltip("Scale the number of sides around the pipe.")]
        float _pipeGirth;
        [SerializeField, Range(0f, 1f), Tooltip("Scale the number of rings along the road, including bends.")]
        float _roadLength;
        [SerializeField, Range(0f, 1f), Tooltip("Scale subdivisions across the top and bottom of the road.")]
        float _roadWidth;
        [SerializeField, Range(0f, 1f), Tooltip("Scale subdivisions on the sides of the road.")]
        float _roadSide;

        public float ScreenHeight => Fraction(_screenHeight);
        public float SubdivisionMultiplier => Fraction(_subdivisionMultiplier);
        public float PipeLength => AxisScale(_pipeLength);
        public float PipeGirth => AxisScale(_pipeGirth);
        public float RoadLength => AxisScale(_roadLength);
        public float RoadWidth => AxisScale(_roadWidth);
        public float RoadSide => AxisScale(_roadSide);

        static float Fraction(float value) => value > 0f ? Mathf.Min(1f, value) : 0f;
        float AxisScale(float value) => _overrideAxisMultipliers ? Fraction(value) : SubdivisionMultiplier;

        public LodLevel(float screenHeight, float subdivisionMultiplier)
        {
            _screenHeight = screenHeight;
            _subdivisionMultiplier = subdivisionMultiplier;
            _overrideAxisMultipliers = false;
            _pipeLength = _pipeGirth = _roadLength = _roadWidth = _roadSide = subdivisionMultiplier;
        }

        public LodLevel(float screenHeight, float subdivisionMultiplier, float pipeLength, float pipeGirth,
            float roadLength, float roadWidth, float roadSide) : this(screenHeight, subdivisionMultiplier)
        {
            _overrideAxisMultipliers = true;
            _pipeLength = pipeLength;
            _pipeGirth = pipeGirth;
            _roadLength = roadLength;
            _roadWidth = roadWidth;
            _roadSide = roadSide;
        }
    }

    [SerializeField, HideInInspector, Tooltip("Override the parent manager's Auto LOD settings for this hierarchy.")]
    bool _overrideLod;
    [SerializeField, HideInInspector, Tooltip("Keep local settings, including an empty list, when switching back to Override.")]
    bool _hasLocalLodSettings;
    [SerializeField, HideInInspector, Min(0), Tooltip("Skip primitives with fewer LOD0 triangles. Set to 0 to include all primitives.")]
    int _minLodTriangles = DefaultMinLodTriangles;
    [SerializeField, HideInInspector, Tooltip("Additional levels after LOD0. An empty override disables Auto LOD.")]
    List<LodLevel> _lodLevels = new List<LodLevel>(2);

    public bool OverrideLod
    {
        get => _overrideLod;
        set
        {
            if (value && !_hasLocalLodSettings)
            {
                if (_lodLevels.Count == 0 && _minLodTriangles == DefaultMinLodTriangles) CopyLodFromParent();
                else _hasLocalLodSettings = true;
            }
            _overrideLod = value;
        }
    }

    public int MinLodTriangles { get => _minLodTriangles; set => _minLodTriangles = Mathf.Max(0, value); }
    public List<LodLevel> LodLevels => _lodLevels;

    public static GreyPrimitiveManager ResolveLodSettings(Transform start)
    {
        for (var t = start; t != null; t = t.parent)
            if (t.TryGetComponent<GreyPrimitiveManager>(out var manager) && manager.OverrideLod)
                return manager;
        return null;
    }

    public void CopyLodFromParent()
    {
        var parent = ResolveLodSettings(transform.parent);
        _minLodTriangles = parent != null ? parent.MinLodTriangles : DefaultMinLodTriangles;
        _lodLevels.Clear();
        if (parent != null) _lodLevels.AddRange(parent.LodLevels);
        _hasLocalLodSettings = true;
    }

    public int ComputeLodSignature()
    {
        if (!_overrideLod) return 0;
        var hash = new Hash128();
        hash.Append(_minLodTriangles);
        foreach (var level in _lodLevels)
        {
            hash.Append(level.ScreenHeight);
            hash.Append(level.SubdivisionMultiplier);
            hash.Append(level.PipeLength);
            hash.Append(level.PipeGirth);
            hash.Append(level.RoadLength);
            hash.Append(level.RoadWidth);
            hash.Append(level.RoadSide);
        }
        return hash.GetHashCode();
    }

    public void PushRebuildToChildren()
    {
        foreach (var prim in GetComponentsInChildren<GreyPrimitive>(includeInactive: true))
            prim.RebuildMesh();
    }

    /// <summary>
    /// Hash of the serialized values that drive descendant subdivision. The manager's editor caches
    /// this and, on undo/redo, only re-pushes a rebuild to children when it changed — so an undo
    /// unrelated to the manager costs one hash instead of rebuilding every descendant.
    /// </summary>
    public int ComputeDensitySignature()
    {
        unchecked
        {
            int h = 17;
            h = h * 31 + _subdivisionEnabled.GetHashCode();
            h = h * 31 + _vertexDensity.GetHashCode();
            h = h * 31 + _greypipeLengthSubdivMultiplier.GetHashCode();
            h = h * 31 + _greypipeGirthSubdivMultiplier.GetHashCode();
            h = h * 31 + _greyroadLengthSubdivMultiplier.GetHashCode();
            h = h * 31 + _greyroadWidthSubdivMultiplier.GetHashCode();
            h = h * 31 + _greyroadSideSubdivMultiplier.GetHashCode();
            h = h * 31 + _greyroadEdgeSmoothing.GetHashCode();
            return h;
        }
    }
#endif
}

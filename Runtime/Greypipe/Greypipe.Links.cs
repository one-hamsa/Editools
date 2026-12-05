using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Pool;
using UnityEngine.Rendering;

public partial class Greypipe
{
    // ─── Gaps API ───────────────────────────────────────────────
    // What each member does: IGreyGapPath. The gap list logic: GreyPathGaps.

    bool HasGaps => _gaps != null && _gaps.Count > 0;

    public int GapCount => _gaps.Count;

    public Vector2 GetGap(int index) => _gaps[index];

    public void AddGap(float from, float to) => GreyPathGaps.Add(_gaps, from, to, SegmentCount, IsClosed);

    public int GapIndexAt(float param) => GreyPathGaps.IndexAt(_gaps, param, SegmentCount, IsClosed);

    public void RemoveGap(int index) => _gaps.RemoveAt(index);

    public int SetGapEnd(int index, bool atEnd, float param)
        => GreyPathGaps.SetEnd(_gaps, index, atEnd, param, SegmentCount, IsClosed);

    /// <summary>Gives this pipe the gaps of <paramref name="source"/>. Rebuild afterwards.</summary>
    public void CopyGapsFrom(Greypipe source)
    {
        _gaps.Clear();
        _gaps.AddRange(source._gaps);
    }

    // ─── Branch anchor API ──────────────────────────────────────
    // atEnd: false = the first vertex, true = the last vertex.

    /// <summary>True while the first (<paramref name="atEnd"/> false) or last vertex is kept on another pipe's spline.</summary>
    public bool IsAnchored(bool atEnd)
    {
        var source = AnchorSource(atEnd);
        return source != null && source != this;
    }

    public Greypipe AnchorSource(bool atEnd) => atEnd ? _endBranchSource : _branchSource;

    /// <summary>Moves an anchored vertex along its source pipe. Rebuild afterwards.</summary>
    public void SetAnchorParam(bool atEnd, float param)
    {
        if (atEnd) _endBranchParam = Mathf.Clamp(param, 0f, _endBranchSource.SegmentCount);
        else _branchParam = Mathf.Clamp(param, 0f, _branchSource.SegmentCount);
    }

    /// <summary>
    /// Offset of an anchored vertex from its source spline, across the source's cross-section there,
    /// in source local units: x along the cross-section's right, y along its up.
    /// </summary>
    public Vector2 GetAnchorOffset(bool atEnd) => atEnd ? _endBranchOffset : _branchOffset;

    /// <summary>Sets an anchored vertex's offset (see <see cref="GetAnchorOffset"/>). Rebuild afterwards.</summary>
    public void SetAnchorOffset(bool atEnd, Vector2 offset)
    {
        if (atEnd) _endBranchOffset = offset;
        else _branchOffset = offset;
    }

    /// <summary>
    /// World position of an anchored vertex and the right and up of its source's cross-section there,
    /// each as the world vector of one source local unit. False when that vertex is not anchored or
    /// the source has no path.
    /// </summary>
    public bool GetAnchorWorld(bool atEnd, out Vector3 point, out Vector3 right, out Vector3 up)
    {
        point = right = up = default;
        if (!IsAnchored(atEnd)) return false;
        var source = AnchorSource(atEnd);
        float param = atEnd ? _endBranchParam : _branchParam;
        if (!source.GetPathFrameLocal(param, out Vector3 position, out _, out Vector3 localRight, out Vector3 localUp))
            return false;
        Vector2 offset = GetAnchorOffset(atEnd);
        Transform from = source.transform;
        point = from.TransformPoint(position + localRight * offset.x + localUp * offset.y);
        right = from.TransformVector(localRight);
        up = from.TransformVector(localUp);
        return true;
    }

    /// <summary>Keeps the first or last vertex on <paramref name="source"/>'s spline at a path parameter and cross-section offset. Rebuild afterwards.</summary>
    public void LinkAnchor(bool atEnd, Greypipe source, float param, Vector2 offset)
    {
        if (IsClosed)
        {
            Debug.LogError($"[Greypipe] LinkAnchor on '{name}': a closed pipe has no end to link.", this);
            return;
        }
        UnlinkAnchor(atEnd);
        if (atEnd)
        {
            _endBranchSource = source;
            _endBranchParam = Mathf.Clamp(param, 0f, source.SegmentCount);
            _endBranchOffset = offset;
        }
        else
        {
            _branchSource = source;
            _branchParam = Mathf.Clamp(param, 0f, source.SegmentCount);
            _branchOffset = offset;
        }
        source.AddBranch(this);
    }

    /// <summary>Frees the first or last vertex. The pipe keeps its current shape.</summary>
    public void UnlinkAnchor(bool atEnd)
    {
        var source = AnchorSource(atEnd);
        if (atEnd) _endBranchSource = null;
        else _branchSource = null;
        // Legitimate filter: the source may have been deleted already, or still holds the other end.
        if (source != null && source != AnchorSource(!atEnd)) source._branches.Remove(this);
    }

    /// <summary>The live pipes with a vertex linked to this pipe (first or last).</summary>
    public void GetBranches(List<Greypipe> branches)
    {
        branches.Clear();
        foreach (var branch in _branches)
            if (branch != null && (branch._branchSource == this || branch._endBranchSource == this)) branches.Add(branch);
    }

    void AddBranch(Greypipe branch)
    {
        if (!_branches.Contains(branch)) _branches.Add(branch);
    }

    /// <summary>Puts the first or last vertex at its link position on the source pipe. Every handle keeps its direction.</summary>
    void AnchorVertex(bool atEnd)
    {
        // Legitimate filter: a source without a path gives no position to follow; the vertex stays where it is.
        if (!GetAnchorWorld(atEnd, out Vector3 point, out _, out _)) return;
        int index = atEnd ? _vertices.Count - 1 : 0;
        Vector3 local = transform.InverseTransformPoint(point);
        // A vertex already in place leaves the stored handle rotations untouched.
        if (_vertices[index].position != local) SetVertexPosition(index, local);
    }

    // ─── Shared spline API ──────────────────────────────────────

    /// <summary>True while at least one other pipe shares this pipe's spline.</summary>
    public bool SharesSpline
    {
        get
        {
            foreach (var pipe in _sharedSplinePipes)
                if (pipe != null && pipe != this) return true;
            return false;
        }
    }

    /// <summary>The live pipes that share this pipe's spline.</summary>
    public void GetSharedSplinePipes(List<Greypipe> pipes)
    {
        pipes.Clear();
        foreach (var pipe in _sharedSplinePipes)
            if (pipe != null && pipe != this) pipes.Add(pipe);
    }

    /// <summary>
    /// Makes this pipe share <paramref name="source"/>'s spline, together with every pipe that already
    /// shares it. This pipe takes the source's vertices; from then on a spline edit to any of them is
    /// copied to the others when the edited pipe is rebuilt. Rebuild afterwards.
    /// </summary>
    public void ShareSplineWith(Greypipe source)
    {
        UnshareSpline();
        source.GetSharedSplinePipes(_sharedSplinePipes);
        _sharedSplinePipes.Remove(this);
        _sharedSplinePipes.Add(source);
        foreach (var pipe in _sharedSplinePipes)
            if (!pipe._sharedSplinePipes.Contains(this)) pipe._sharedSplinePipes.Add(this);
        CopyVerticesFrom(source);
    }

    /// <summary>Stops sharing the spline. Every pipe keeps its current shape.</summary>
    public void UnshareSpline()
    {
        foreach (var pipe in _sharedSplinePipes)
        {
            // Legitimate filter: a deleted pipe has no list to leave.
            if (pipe != null && pipe != this) pipe._sharedSplinePipes.Remove(this);
        }
        _sharedSplinePipes.Clear();
    }

    /// <summary>
    /// A duplicated or restored pipe lists the pipes it shares a spline with while they do not list it.
    /// It joins them again and takes their vertices. True when that changed its vertices; it then needs a rebuild.
    /// </summary>
    public bool RejoinSharedSpline()
    {
        Greypipe unjoined = null;
        foreach (var pipe in _sharedSplinePipes)
        {
            // Legitimate filter: deleted pipes are dropped when the vertices are next copied.
            if (pipe == null || pipe == this || pipe._sharedSplinePipes.Contains(this)) continue;
            unjoined = pipe;
            break;
        }
        if (unjoined == null) return false;
        bool sameVertices = HasSameVertices(unjoined);
        ShareSplineWith(unjoined);
        return !sameVertices;
    }

    void CopyVerticesFrom(Greypipe source)
    {
        bool wasClosed = IsClosed;
        int loop = SegmentCount;
        _vertices.Clear();
        _vertices.AddRange(source._vertices);
        _closed = source._closed;
        // A closed pipe has no end to keep on another pipe.
        if (IsClosed)
        {
            UnlinkAnchor(false);
            UnlinkAnchor(true);
        }
        else if (wasClosed) GreyPathGaps.SplitAtOpenedLoop(_gaps, loop);
    }

    bool HasSameVertices(Greypipe other)
    {
        if (_vertices.Count != other._vertices.Count || _closed != other._closed) return false;
        for (int i = 0; i < _vertices.Count; i++)
        {
            SplineVertex a = _vertices[i], b = other._vertices[i];
            // Exact comparison: == on vectors and quaternions is approximate and would leave small differences uncopied.
            if (!a.position.Equals(b.position) || !a.handleRotation.Equals(b.handleRotation)
                || a.handleLength != b.handleLength || a.girthMultiplier != b.girthMultiplier) return false;
        }
        return true;
    }

    // Set while a pipe copies its vertices to the pipes sharing its spline; a pipe rebuilt by that copy does not copy back.
    static bool s_copyingSharedSpline;

    /// <summary>Gives this pipe's vertices to every pipe sharing its spline and rebuilds the ones that changed.</summary>
    void CopySplineToSharedPipes()
    {
        if (s_copyingSharedSpline) return;
        s_copyingSharedSpline = true;
        try
        {
            for (int i = _sharedSplinePipes.Count - 1; i >= 0; i--)
            {
                var pipe = _sharedSplinePipes[i];
                // Deleted pipes are dropped.
                if (pipe == null || pipe == this)
                {
                    _sharedSplinePipes.RemoveAt(i);
                    continue;
                }
                if (pipe.HasSameVertices(this)) continue;
                pipe.CopyVerticesFrom(this);
                pipe.RebuildMesh();
#if UNITY_EDITOR
                UnityEditor.EditorUtility.SetDirty(pipe);
#endif
            }
        }
        finally
        {
            s_copyingSharedSpline = false;
        }
    }
}

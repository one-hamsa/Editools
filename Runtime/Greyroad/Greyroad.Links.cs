using System;
using System.Collections.Generic;
using UnityEngine;

public partial class Greyroad
{
    // ─── Gaps API ───────────────────────────────────────────────

    /// <summary>Shortest gap, in path parameter units (segment index + length fraction).</summary>
    public const float MinGapSpan = 0.001f;

    bool HasGaps => !IsLedge && _gaps != null && _gaps.Count > 0;

    public int GapCount => _gaps.Count;

    /// <summary>A gap as a path parameter range: x = start, y = end.</summary>
    public Vector2 GetGap(int index) => _gaps[index];

    /// <summary>Hides the mesh between two path parameters; overlapping or touching gaps merge. Rebuild afterwards.</summary>
    public void AddGap(float from, float to)
    {
        float max = SegmentCount;
        float start = Mathf.Clamp(Mathf.Min(from, to), 0f, max);
        float end = Mathf.Clamp(Mathf.Max(from, to), 0f, max);
        if (end - start < MinGapSpan) return;
        for (int i = _gaps.Count - 1; i >= 0; i--)
        {
            var gap = _gaps[i];
            if (gap.y < start || gap.x > end) continue;
            start = Mathf.Min(start, gap.x);
            end = Mathf.Max(end, gap.y);
            _gaps.RemoveAt(i);
        }
        int index = 0;
        while (index < _gaps.Count && _gaps[index].x < start) index++;
        _gaps.Insert(index, new Vector2(start, end));
    }

    /// <summary>Index of the gap that covers a path parameter, or -1.</summary>
    public int GapIndexAt(float param)
    {
        for (int i = 0; i < _gaps.Count; i++)
            if (param >= _gaps[i].x && param <= _gaps[i].y) return i;
        return -1;
    }

    /// <summary>Shows the mesh of a gap again. Rebuild afterwards.</summary>
    public void RemoveGap(int index) => _gaps.RemoveAt(index);

    /// <summary>
    /// Moves the start (or, with <paramref name="atEnd"/>, the end) of a gap to a path parameter,
    /// kept between the neighbouring gaps and at least <see cref="MinGapSpan"/> long. Rebuild afterwards.
    /// </summary>
    public void SetGapEnd(int index, bool atEnd, float param)
    {
        var gap = _gaps[index];
        if (atEnd)
        {
            float max = index + 1 < _gaps.Count ? _gaps[index + 1].x : SegmentCount;
            gap.y = Mathf.Clamp(param, gap.x + MinGapSpan, max);
        }
        else
        {
            float min = index > 0 ? _gaps[index - 1].y : 0f;
            gap.x = Mathf.Clamp(param, min, gap.y - MinGapSpan);
        }
        _gaps[index] = gap;
    }

    // ─── Ledge link API ─────────────────────────────────────────

    /// <summary>Shortest ledge range, in path parameter units (segment index + length fraction).</summary>
    public const float MinLedgeSpan = 0.01f;

    /// <summary>True while this road follows an edge of a source road.</summary>
    public bool IsLedge => _ledgeSource != null && _ledgeSource != this;

    public Greyroad LedgeSource => _ledgeSource;

    /// <summary>+1 = the ledge follows the source's right edge, -1 = its left edge.</summary>
    public int LedgeSide => _ledgeSide;

    public float LedgeStart => _ledgeStart;
    public float LedgeEnd => _ledgeEnd;

    public float LedgeInset
    {
        get => _ledgeInset;
        set => _ledgeInset = value;
    }

    public float LedgeRise
    {
        get => _ledgeRise;
        set => _ledgeRise = value;
    }

    /// <summary>Largest ledge lean either way, in degrees.</summary>
    public const float MaxLedgeTilt = 85f;

    /// <summary>Lean around the inner top edge in degrees: 0 = vertical, positive = top away from the road.</summary>
    public float LedgeTilt
    {
        get => _ledgeTilt;
        set => _ledgeTilt = Mathf.Clamp(value, -MaxLedgeTilt, MaxLedgeTilt);
    }

    /// <summary>Makes this road a ledge of <paramref name="source"/>. Rebuild afterwards.</summary>
    public void LinkAsLedge(Greyroad source, int side, float start, float end)
    {
        _ledgeSource = source;
        _ledgeSide = side >= 0 ? 1 : -1;
        SetLedgeRange(start, end);
        source.AddLedge(this);
        ResetUnlinkedLedgeUv();
    }

    void ResetUnlinkedLedgeUv()
    {
        _perFaceUv = false;
        _uvPathLengthScale = 1f;
        _uvPathLengthOffset = 0f;
    }

    /// <summary>Sets the range of the source's length the ledge covers, clamped to the source's path.</summary>
    public void SetLedgeRange(float start, float end)
    {
        float max = Mathf.Max(MinLedgeSpan, _ledgeSource.SegmentCount);
        _ledgeStart = Mathf.Clamp(start, 0f, max - MinLedgeSpan);
        _ledgeEnd = Mathf.Clamp(end, _ledgeStart + MinLedgeSpan, max);
    }

    /// <summary>
    /// Severs the ledge link. The road becomes a normal road that keeps the ledge's path and texture
    /// mapping in its own data. Rebuild afterwards.
    /// </summary>
    public void UnlinkLedge()
    {
        // Legitimate filter: without a live source there is no derived path to keep; the road
        // stays on its last synced vertices.
        if (IsLedge) BakeLedgePath();
        // Legitimate filter: the source may have been deleted already.
        if (_ledgeSource != null) _ledgeSource._ledges.Remove(this);
        _ledgeSource = null;
    }

    /// <summary>The live ledges that follow this road.</summary>
    public void GetLedges(List<Greyroad> ledges)
    {
        ledges.Clear();
        foreach (var ledge in _ledges)
            if (ledge != null && ledge._ledgeSource == this) ledges.Add(ledge);
    }

    void AddLedge(Greyroad ledge)
    {
        if (!_ledges.Contains(ledge)) _ledges.Add(ledge);
    }

    // ─── Branch anchor API ──────────────────────────────────────

    /// <summary>True while this road's first vertex is kept on another road's spline.</summary>
    public bool IsBranch => _branchSource != null && _branchSource != this;

    /// <summary>True while this road's last vertex is kept on another road's spline.</summary>
    public bool IsEndBranch => _endBranchSource != null && _endBranchSource != this;

    public Greyroad BranchSource => _branchSource;

    /// <summary>Moves the anchored first vertex along the source road. Rebuild afterwards.</summary>
    public void SetBranchParam(float param) => SetAnchorParam(false, param);

    /// <summary>Sideways offset of the anchored first vertex from the source spline, in source local units (+ = right). Rebuild afterwards.</summary>
    public float BranchOffset
    {
        get => _branchOffset;
        set => _branchOffset = value;
    }

    /// <summary>
    /// World position of the anchored first vertex and the source's sideways axis there, as the
    /// world vector of one source local unit. False when this is not a branch or the source has no path.
    /// </summary>
    public bool GetBranchAnchorWorld(out Vector3 point, out Vector3 sideways) => GetAnchorWorld(false, out point, out sideways);

    /// <summary>Frees the first vertex. The road keeps its current shape and becomes a normal road.</summary>
    public void UnlinkBranch() => UnlinkAnchor(false);

    /// <summary>Anchors this road's first vertex to <paramref name="source"/>'s spline at a path parameter. Rebuild afterwards.</summary>
    public void LinkAsBranch(Greyroad source, float param) => LinkAnchor(false, source, param, _branchOffset);

    // The anchor API below takes atEnd: false = the first vertex (the branch start), true = the last vertex.

    /// <summary>True while the first (<paramref name="atEnd"/> false) or last vertex is kept on another road's spline.</summary>
    public bool IsAnchored(bool atEnd) => atEnd ? IsEndBranch : IsBranch;

    public Greyroad AnchorSource(bool atEnd) => atEnd ? _endBranchSource : _branchSource;

    /// <summary>Moves an anchored vertex along its source road. Rebuild afterwards.</summary>
    public void SetAnchorParam(bool atEnd, float param)
    {
        if (atEnd) _endBranchParam = Mathf.Clamp(param, 0f, _endBranchSource.SegmentCount);
        else _branchParam = Mathf.Clamp(param, 0f, _branchSource.SegmentCount);
    }

    /// <summary>Sideways offset of an anchored vertex from its source spline, in source local units (+ = right).</summary>
    public float GetAnchorOffset(bool atEnd) => atEnd ? _endBranchOffset : _branchOffset;

    /// <summary>Sets an anchored vertex's sideways offset (see <see cref="GetAnchorOffset"/>). Rebuild afterwards.</summary>
    public void SetAnchorOffset(bool atEnd, float offset)
    {
        if (atEnd) _endBranchOffset = offset;
        else _branchOffset = offset;
    }

    /// <summary>
    /// World position of an anchored vertex and its source's sideways axis there, as the world
    /// vector of one source local unit. False when that vertex is not anchored or the source has no path.
    /// </summary>
    public bool GetAnchorWorld(bool atEnd, out Vector3 point, out Vector3 sideways)
    {
        point = sideways = default;
        var source = AnchorSource(atEnd);
        float param = atEnd ? _endBranchParam : _branchParam;
        if (!IsAnchored(atEnd) || !source.GetPathFrameLocal(param, out Vector3 position, out _, out _, out Vector3 right))
            return false;
        Transform from = source.transform;
        point = from.TransformPoint(position + right * GetAnchorOffset(atEnd));
        sideways = from.TransformVector(right);
        return true;
    }

    /// <summary>Keeps the first or last vertex on <paramref name="source"/>'s spline at a path parameter and sideways offset. Rebuild afterwards.</summary>
    public void LinkAnchor(bool atEnd, Greyroad source, float param, float offset)
    {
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

    /// <summary>Frees the first or last vertex. The road keeps its current shape.</summary>
    public void UnlinkAnchor(bool atEnd)
    {
        var source = AnchorSource(atEnd);
        if (atEnd) _endBranchSource = null;
        else _branchSource = null;
        // Legitimate filter: the source may have been deleted already, or still holds the other end.
        if (source != null && source != AnchorSource(!atEnd)) source._branches.Remove(this);
    }

    /// <summary>The live roads with a vertex linked to this road (first or last).</summary>
    public void GetBranches(List<Greyroad> branches)
    {
        branches.Clear();
        foreach (var branch in _branches)
            if (branch != null && (branch._branchSource == this || branch._endBranchSource == this)) branches.Add(branch);
    }

    void AddBranch(Greyroad branch)
    {
        if (!_branches.Contains(branch)) _branches.Add(branch);
    }
}

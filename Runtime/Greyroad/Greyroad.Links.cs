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

    /// <summary>
    /// A gap as a path parameter range: x = start, y = end. On a closed road a gap can run across the first
    /// vertex: its end then lies past the path's end, by up to one loop (<see cref="SegmentCount"/>).
    /// </summary>
    public Vector2 GetGap(int index) => _gaps[index];

    /// <summary>
    /// Hides the mesh between two path parameters; overlapping or touching gaps merge. On a closed road the
    /// two parameters can lie outside the path (below 0 or past its end): the gap then runs across the first
    /// vertex. Rebuild afterwards.
    /// </summary>
    public void AddGap(float from, float to)
    {
        float max = SegmentCount;
        bool closed = IsClosed;
        float start = Mathf.Min(from, to), end = Mathf.Max(from, to);
        if (closed) end = start + Mathf.Min(end - start, max);
        else
        {
            start = Mathf.Clamp(start, 0f, max);
            end = Mathf.Clamp(end, 0f, max);
        }
        if (end - start < MinGapSpan) return;
        // On a loop a stored gap also lies one loop before and one loop after where it is stored.
        int turns = closed ? 1 : 0;
        bool merged = true;
        while (merged)
        {
            merged = false;
            for (int i = _gaps.Count - 1; i >= 0; i--)
            {
                var gap = _gaps[i];
                for (int turn = -turns; turn <= turns; turn++)
                {
                    float x = gap.x + turn * max, y = gap.y + turn * max;
                    if (y < start || x > end) continue;
                    start = Mathf.Min(start, x);
                    end = Mathf.Max(end, y);
                    _gaps.RemoveAt(i);
                    merged = true;
                    break;
                }
            }
        }
        InsertGap(start, end, closed ? max : 0f);
    }

    /// <summary>
    /// Stores a gap in path order and returns its index. <paramref name="loop"/> is the segment count of a
    /// closed road (0 = an open road): the gap's start is brought onto the path and the gap is at most one loop long.
    /// </summary>
    int InsertGap(float start, float end, float loop)
    {
        if (loop > 0f)
        {
            float span = Mathf.Min(end - start, loop);
            start = Mathf.Repeat(start, loop);
            if (start >= loop) start = 0f;
            end = start + span;
        }
        int index = 0;
        while (index < _gaps.Count && _gaps[index].x < start) index++;
        _gaps.Insert(index, new Vector2(start, end));
        return index;
    }

    /// <summary>Index of the gap that covers a path parameter, or -1.</summary>
    public int GapIndexAt(float param)
    {
        float loop = IsClosed ? SegmentCount : 0f;
        for (int i = 0; i < _gaps.Count; i++)
        {
            if (param >= _gaps[i].x && param <= _gaps[i].y) return i;
            if (loop > 0f && param + loop >= _gaps[i].x && param + loop <= _gaps[i].y) return i;
        }
        return -1;
    }

    /// <summary>Shows the mesh of a gap again. Rebuild afterwards.</summary>
    public void RemoveGap(int index) => _gaps.RemoveAt(index);

    /// <summary>
    /// Moves the start (or, with <paramref name="atEnd"/>, the end) of a gap to a path parameter,
    /// kept between the neighbouring gaps and at least <see cref="MinGapSpan"/> long. On a closed road the
    /// end can move across the first vertex, which can change the gap's index. Returns the gap's index
    /// afterwards. Rebuild afterwards.
    /// </summary>
    public int SetGapEnd(int index, bool atEnd, float param)
    {
        var gap = _gaps[index];
        if (IsClosed)
        {
            float loop = SegmentCount, span = gap.y - gap.x;
            int count = _gaps.Count;
            if (atEnd)
            {
                // Room up to the next gap round the loop; the whole loop when this is the only gap.
                float room = count > 1 ? Mathf.Repeat(_gaps[(index + 1) % count].x - gap.x, loop) : loop;
                gap.y = gap.x + LoopSpanTo(Mathf.Repeat(param - gap.x, loop), span, loop, MinGapSpan, room);
            }
            else
            {
                float room = count > 1 ? Mathf.Repeat(gap.y - _gaps[(index + count - 1) % count].y, loop) : loop;
                gap.x = gap.y - LoopSpanTo(Mathf.Repeat(gap.y - param, loop), span, loop, MinGapSpan, room);
            }
            _gaps.RemoveAt(index);
            return InsertGap(gap.x, gap.y, loop);
        }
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
        return index;
    }

    /// <summary>
    /// New length of a range on a loop when one of its ends moves to a path parameter. <paramref name="target"/>
    /// is the length that puts the end there, measured round the loop from the end that stays;
    /// <paramref name="previous"/> is the length before. An end moved past the end that stays would jump
    /// between the shortest and the longest range; it stops at that limit instead.
    /// </summary>
    static float LoopSpanTo(float target, float previous, float loop, float min, float max)
    {
        if (Mathf.Abs(target - previous) > loop * 0.5f) target = previous > loop * 0.5f ? max : min;
        return Mathf.Clamp(target, min, max);
    }

    /// <summary>
    /// The road stopped being a loop of <paramref name="loop"/> segments. A gap across its first vertex becomes
    /// two gaps, one on each side of it, and a ledge across it keeps the part before the path's end.
    /// </summary>
    void ClampRangesToOpenPath(int loop)
    {
        int last = _gaps.Count - 1;
        // The gap across the first vertex is the last one stored.
        if (last >= 0 && _gaps[last].y > loop)
        {
            Vector2 gap = _gaps[last];
            _gaps[last] = new Vector2(gap.x, loop);
            float end = Mathf.Min(gap.y - loop, _gaps[0].x);
            if (end >= MinGapSpan) _gaps.Insert(0, new Vector2(0f, end));
        }
        foreach (var ledge in _ledges)
        {
            // Legitimate filter: a deleted ledge stays in the list until the next rebuild drops it.
            if (ledge == null || ledge._ledgeSource != this) continue;
            ledge.SetLedgeRange(ledge._ledgeStart, ledge._ledgeEnd, loop, false);
        }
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

    /// <summary>
    /// Sets the range of the source's length the ledge covers, clamped to the source's path. On a closed
    /// source the range can run across the first vertex: the start is brought onto the path, and the end
    /// lies up to one loop (the source's <see cref="SegmentCount"/>) after it, past the path's end.
    /// </summary>
    public void SetLedgeRange(float start, float end) => SetLedgeRange(start, end, _ledgeSource.SegmentCount, _ledgeSource.IsClosed);

    /// <summary>Sets the ledge range for a source path of <paramref name="sourceSegmentCount"/> segments, closed or not.</summary>
    void SetLedgeRange(float start, float end, int sourceSegmentCount, bool sourceClosed)
    {
        float max = Mathf.Max(MinLedgeSpan, sourceSegmentCount);
        if (sourceClosed)
        {
            float span = Mathf.Clamp(end - start, MinLedgeSpan, max);
            _ledgeStart = Mathf.Repeat(start, max);
            if (_ledgeStart >= max) _ledgeStart = 0f;
            _ledgeEnd = _ledgeStart + span;
            return;
        }
        _ledgeStart = Mathf.Clamp(start, 0f, max - MinLedgeSpan);
        _ledgeEnd = Mathf.Clamp(end, _ledgeStart + MinLedgeSpan, max);
    }

    /// <summary>
    /// Moves the start (or, with <paramref name="atEnd"/>, the end) of the ledge range to a path parameter
    /// on the source; the other end stays. On a closed source the moved end can cross the first vertex, and
    /// stops where the ledge covers the whole loop. Rebuild afterwards.
    /// </summary>
    public void SetLedgeRangeEnd(bool atEnd, float param)
    {
        if (!_ledgeSource.IsClosed)
        {
            if (atEnd) SetLedgeRange(_ledgeStart, Mathf.Max(param, _ledgeStart + MinLedgeSpan));
            else SetLedgeRange(Mathf.Min(param, _ledgeEnd - MinLedgeSpan), _ledgeEnd);
            return;
        }
        float loop = _ledgeSource.SegmentCount, span = _ledgeEnd - _ledgeStart;
        if (atEnd)
            SetLedgeRange(_ledgeStart, _ledgeStart + LoopSpanTo(Mathf.Repeat(param - _ledgeStart, loop), span, loop, MinLedgeSpan, loop));
        else
            SetLedgeRange(_ledgeEnd - LoopSpanTo(Mathf.Repeat(_ledgeEnd - param, loop), span, loop, MinLedgeSpan, loop), _ledgeEnd);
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
    /// True while the Bezier handle of the anchored first (<paramref name="atEnd"/> false) or last vertex
    /// is set by hand and keeps its direction, instead of following its source's surface.
    /// </summary>
    public bool IsAnchorHandleOverridden(bool atEnd) => atEnd ? _endBranchHandleOverridden : _branchHandleOverridden;

    /// <summary>Sets whether an anchored vertex's handle keeps its own direction (see <see cref="IsAnchorHandleOverridden"/>). Rebuild afterwards.</summary>
    public void SetAnchorHandleOverridden(bool atEnd, bool overridden)
    {
        if (atEnd) _endBranchHandleOverridden = overridden;
        else _branchHandleOverridden = overridden;
    }

    /// <summary>
    /// True while the banking of the anchored first (<paramref name="atEnd"/> false) or last vertex is set
    /// by hand and keeps its angle, instead of following its source's up.
    /// </summary>
    public bool IsAnchorBankingOverridden(bool atEnd) => atEnd ? _endBranchBankingOverridden : _branchBankingOverridden;

    /// <summary>Sets whether an anchored vertex's banking keeps its own angle (see <see cref="IsAnchorBankingOverridden"/>). Rebuild afterwards.</summary>
    public void SetAnchorBankingOverridden(bool atEnd, bool overridden)
    {
        if (atEnd) _endBranchBankingOverridden = overridden;
        else _branchBankingOverridden = overridden;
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
        if (!IsAnchored(atEnd) || !source.GetSurfaceFrameLocal(param, GetAnchorOffset(atEnd), out Vector3 position, out _, out _, out Vector3 right))
            return false;
        Transform from = source.transform;
        point = from.TransformPoint(position);
        sideways = from.TransformVector(right);
        return true;
    }

    /// <summary>
    /// Keeps the first or last vertex on <paramref name="source"/>'s spline at a path parameter and sideways
    /// offset; its handle and banking follow the source's surface. Rebuild afterwards.
    /// </summary>
    public void LinkAnchor(bool atEnd, Greyroad source, float param, float offset)
    {
        if (IsClosed)
        {
            Debug.LogError($"[Greyroad] LinkAnchor on '{name}': a closed road has no end to link.", this);
            return;
        }
        UnlinkAnchor(atEnd);
        SetAnchorHandleOverridden(atEnd, false);
        SetAnchorBankingOverridden(atEnd, false);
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

    // ─── Shared spline API ──────────────────────────────────────

    /// <summary>True while at least one other road shares this road's spline.</summary>
    public bool SharesSpline
    {
        get
        {
            foreach (var road in _sharedSplineRoads)
                if (road != null && road != this) return true;
            return false;
        }
    }

    /// <summary>The live roads that share this road's spline.</summary>
    public void GetSharedSplineRoads(List<Greyroad> roads)
    {
        roads.Clear();
        foreach (var road in _sharedSplineRoads)
            if (road != null && road != this) roads.Add(road);
    }

    /// <summary>True when the first (<paramref name="atEnd"/> false) or last vertex is anchored on this road or on a road sharing its spline.</summary>
    public bool IsAnchoredInSharedSpline(bool atEnd)
    {
        if (IsAnchored(atEnd)) return true;
        foreach (var road in _sharedSplineRoads)
            if (road != null && road != this && road.IsAnchored(atEnd)) return true;
        return false;
    }

    /// <summary>
    /// Makes this road share <paramref name="source"/>'s spline, together with every road that already
    /// shares it. This road takes the source's vertices; from then on a spline edit to any of them is
    /// copied to the others when the edited road is rebuilt. Rebuild afterwards.
    /// </summary>
    public void ShareSplineWith(Greyroad source)
    {
        UnshareSpline();
        source.GetSharedSplineRoads(_sharedSplineRoads);
        _sharedSplineRoads.Remove(this);
        _sharedSplineRoads.Add(source);
        foreach (var road in _sharedSplineRoads)
            if (!road._sharedSplineRoads.Contains(this)) road._sharedSplineRoads.Add(this);
        CopyVerticesFrom(source);
    }

    /// <summary>Stops sharing the spline. Every road keeps its current shape.</summary>
    public void UnshareSpline()
    {
        foreach (var road in _sharedSplineRoads)
        {
            // Legitimate filter: a deleted road has no list to leave.
            if (road != null && road != this) road._sharedSplineRoads.Remove(this);
        }
        _sharedSplineRoads.Clear();
    }

    /// <summary>
    /// A duplicated or restored road lists the roads it shares a spline with while they do not list it.
    /// It joins them again and takes their vertices. True when that changed its vertices; it then needs a rebuild.
    /// </summary>
    public bool RejoinSharedSpline()
    {
        Greyroad unjoined = null;
        foreach (var road in _sharedSplineRoads)
        {
            // Legitimate filter: deleted roads are dropped when the vertices are next copied.
            if (road == null || road == this || road._sharedSplineRoads.Contains(this)) continue;
            unjoined = road;
            break;
        }
        if (unjoined == null) return false;
        bool sameVertices = HasSameVertices(unjoined);
        ShareSplineWith(unjoined);
        return !sameVertices;
    }

    /// <summary>
    /// Gives this road the cross-section, subdivision, smoothing, texture mapping, face, corner offset and
    /// gap settings of <paramref name="source"/>. Rebuild afterwards.
    /// </summary>
    public void CopyRoadSettingsFrom(Greyroad source)
    {
        _baseWidth = source._baseWidth;
        _baseHeight = source._baseHeight;
        _lengthSubdivMultiplier = source._lengthSubdivMultiplier;
        _widthSubdivMultiplier = source._widthSubdivMultiplier;
        _sideSubdivMultiplier = source._sideSubdivMultiplier;
        _splineSmoothing = source._splineSmoothing;
        _edgeSmoothing = source._edgeSmoothing;
        _bankingRelaxation = source._bankingRelaxation;
        _uvUMultiplier = source._uvUMultiplier;
        _uvVMultiplier = source._uvVMultiplier;
        _uvUOffset = source._uvUOffset;
        _uvVOffset = source._uvVOffset;
        _perFaceUv = source._perFaceUv;
        _uvPathLengthScale = source._uvPathLengthScale;
        _uvPathLengthOffset = source._uvPathLengthOffset;
        _activeFaces = (bool[])source._activeFaces.Clone();
        _cornerOffsets = (Vector3[])source._cornerOffsets.Clone();
        _gaps.Clear();
        _gaps.AddRange(source._gaps);
    }

    void CopyVerticesFrom(Greyroad source)
    {
        bool wasClosed = IsClosed;
        int loop = SegmentCount;
        _vertices.Clear();
        _vertices.AddRange(source._vertices);
        _closed = source._closed;
        // A closed road has no end to keep on another road.
        if (IsClosed)
        {
            UnlinkAnchor(false);
            UnlinkAnchor(true);
        }
        else if (wasClosed) ClampRangesToOpenPath(loop);
    }

    bool HasSameVertices(Greyroad other)
    {
        if (_vertices.Count != other._vertices.Count || _closed != other._closed) return false;
        for (int i = 0; i < _vertices.Count; i++)
        {
            RoadVertex a = _vertices[i], b = other._vertices[i];
            // Exact comparison: == on vectors and quaternions is approximate and would leave small differences uncopied.
            if (!a.position.Equals(b.position) || !a.handleRotation.Equals(b.handleRotation)
                || a.handleLength != b.handleLength || a.widthMultiplier != b.widthMultiplier || a.sideOffset != b.sideOffset
                || a.heightMultiplier != b.heightMultiplier || a.bankingAngle != b.bankingAngle) return false;
        }
        return true;
    }

    // Set while a road copies its vertices to the roads sharing its spline; a road rebuilt by that copy does not copy back.
    static bool s_copyingSharedSpline;

    /// <summary>Gives this road's vertices to every road sharing its spline and rebuilds the ones that changed.</summary>
    void CopySplineToSharedRoads()
    {
        if (s_copyingSharedSpline) return;
        s_copyingSharedSpline = true;
        try
        {
            for (int i = _sharedSplineRoads.Count - 1; i >= 0; i--)
            {
                var road = _sharedSplineRoads[i];
                // Deleted roads are dropped.
                if (road == null || road == this)
                {
                    _sharedSplineRoads.RemoveAt(i);
                    continue;
                }
                if (road.HasSameVertices(this)) continue;
                road.CopyVerticesFrom(this);
                road.RebuildMesh();
#if UNITY_EDITOR
                UnityEditor.EditorUtility.SetDirty(road);
#endif
            }
        }
        finally
        {
            s_copyingSharedSpline = false;
        }
    }
}

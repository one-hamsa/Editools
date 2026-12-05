using System;
using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// A Grey Primitive built along a spline path whose mesh can be hidden over stretches of that path (gaps).
/// A gap is a path parameter range (segment index + fraction of that segment's length): x = start,
/// y = end. Gaps are sorted and do not overlap. On a closed path a gap can run across the first vertex:
/// its end then lies past the path's end, by up to one loop (<see cref="SegmentCount"/>).
/// </summary>
public interface IGreyGapPath
{
    bool IsClosed { get; }
    int SegmentCount { get; }
    int GapCount { get; }
    Vector2 GetGap(int index);

    /// <summary>
    /// Hides the mesh between two path parameters; overlapping or touching gaps merge. On a closed path the
    /// two parameters can lie outside the path (below 0 or past its end): the gap then runs across the first
    /// vertex. Rebuild afterwards.
    /// </summary>
    void AddGap(float from, float to);

    /// <summary>Index of the gap that covers a path parameter, or -1.</summary>
    int GapIndexAt(float param);

    /// <summary>Shows the mesh of a gap again. Rebuild afterwards.</summary>
    void RemoveGap(int index);

    /// <summary>
    /// Moves the start (or, with <paramref name="atEnd"/>, the end) of a gap to a path parameter, kept
    /// between the neighbouring gaps and at least <see cref="GreyPathGaps.MinSpan"/> long. On a closed path
    /// the end can move across the first vertex, which can change the gap's index. Returns the gap's index
    /// afterwards. Rebuild afterwards.
    /// </summary>
    int SetGapEnd(int index, bool atEnd, float param);

    /// <summary>World-space points along the path the mesh is built from, in path order: where gaps are picked and drawn.</summary>
    void GetGapPathWorld(List<GreyPathGaps.PathPoint> result);
}

/// <summary>
/// The gap list of an <see cref="IGreyGapPath"/>: adding, merging, resizing and shifting gaps, and the
/// stretches of the path left between them. The owner keeps the list (serialized) and passes its
/// segment count and whether its path is closed.
/// </summary>
public static class GreyPathGaps
{
    /// <summary>Shortest gap, and shortest stretch between gaps, in path parameter units.</summary>
    public const float MinSpan = 0.001f;

    /// <summary>A range on a closed path this close to one loop long covers the whole loop.</summary>
    internal const float LoopRangeTolerance = 1e-4f;

    /// <summary>One point of a gap path, in world space.</summary>
    public struct PathPoint
    {
        public float param;        // segment index + length fraction
        public Vector3 position;   // on the line gaps are picked on and drawn along
        public Vector3 halfAcross; // from position to the right edge of the shape there; the left edge is the same distance the other way
        public Vector3 center;     // centre of the cross-section: where a gap's handle sits
        public Vector3 tangent;    // unit, toward higher path parameters
    }

    /// <summary>One unbroken stretch of a path between two gaps, or between a gap and an end of the path.</summary>
    public struct Stretch
    {
        public float start, end;
        public bool startsAtGap, endsAtGap;
    }

    public static void Add(List<Vector2> gaps, float from, float to, int segmentCount, bool closed)
    {
        float max = segmentCount;
        float start = Mathf.Min(from, to), end = Mathf.Max(from, to);
        if (closed) end = start + Mathf.Min(end - start, max);
        else
        {
            start = Mathf.Clamp(start, 0f, max);
            end = Mathf.Clamp(end, 0f, max);
        }
        if (end - start < MinSpan) return;
        // On a loop a stored gap also lies one loop before and one loop after where it is stored.
        int turns = closed ? 1 : 0;
        bool merged = true;
        while (merged)
        {
            merged = false;
            for (int i = gaps.Count - 1; i >= 0; i--)
            {
                var gap = gaps[i];
                for (int turn = -turns; turn <= turns; turn++)
                {
                    float x = gap.x + turn * max, y = gap.y + turn * max;
                    if (y < start || x > end) continue;
                    start = Mathf.Min(start, x);
                    end = Mathf.Max(end, y);
                    gaps.RemoveAt(i);
                    merged = true;
                    break;
                }
            }
        }
        Insert(gaps, start, end, closed ? max : 0f);
    }

    /// <summary>
    /// Stores a gap in path order and returns its index. <paramref name="loop"/> is the segment count of a
    /// closed path (0 = an open path): the gap's start is brought onto the path and the gap is at most one loop long.
    /// </summary>
    static int Insert(List<Vector2> gaps, float start, float end, float loop)
    {
        if (loop > 0f)
        {
            float span = Mathf.Min(end - start, loop);
            start = Mathf.Repeat(start, loop);
            if (start >= loop) start = 0f;
            end = start + span;
        }
        int index = 0;
        while (index < gaps.Count && gaps[index].x < start) index++;
        gaps.Insert(index, new Vector2(start, end));
        return index;
    }

    public static int IndexAt(List<Vector2> gaps, float param, int segmentCount, bool closed)
    {
        float loop = closed ? segmentCount : 0f;
        for (int i = 0; i < gaps.Count; i++)
        {
            if (param >= gaps[i].x && param <= gaps[i].y) return i;
            if (loop > 0f && param + loop >= gaps[i].x && param + loop <= gaps[i].y) return i;
        }
        return -1;
    }

    public static int SetEnd(List<Vector2> gaps, int index, bool atEnd, float param, int segmentCount, bool closed)
    {
        var gap = gaps[index];
        if (closed)
        {
            float loop = segmentCount, span = gap.y - gap.x;
            int count = gaps.Count;
            if (atEnd)
            {
                // Room up to the next gap round the loop; the whole loop when this is the only gap.
                float room = count > 1 ? Mathf.Repeat(gaps[(index + 1) % count].x - gap.x, loop) : loop;
                gap.y = gap.x + LoopSpanTo(Mathf.Repeat(param - gap.x, loop), span, loop, MinSpan, room);
            }
            else
            {
                float room = count > 1 ? Mathf.Repeat(gap.y - gaps[(index + count - 1) % count].y, loop) : loop;
                gap.x = gap.y - LoopSpanTo(Mathf.Repeat(gap.y - param, loop), span, loop, MinSpan, room);
            }
            gaps.RemoveAt(index);
            return Insert(gaps, gap.x, gap.y, loop);
        }
        if (atEnd)
        {
            float max = index + 1 < gaps.Count ? gaps[index + 1].x : segmentCount;
            gap.y = Mathf.Clamp(param, gap.x + MinSpan, max);
        }
        else
        {
            float min = index > 0 ? gaps[index - 1].y : 0f;
            gap.x = Mathf.Clamp(param, min, gap.y - MinSpan);
        }
        gaps[index] = gap;
        return index;
    }

    /// <summary>
    /// New length of a range on a loop when one of its ends moves to a path parameter. <paramref name="target"/>
    /// is the length that puts the end there, measured round the loop from the end that stays;
    /// <paramref name="previous"/> is the length before. An end moved past the end that stays would jump
    /// between the shortest and the longest range; it stops at that limit instead.
    /// </summary>
    internal static float LoopSpanTo(float target, float previous, float loop, float min, float max)
    {
        if (Mathf.Abs(target - previous) > loop * 0.5f) target = previous > loop * 0.5f ? max : min;
        return Mathf.Clamp(target, min, max);
    }

    /// <summary>
    /// The path stopped being a loop of <paramref name="loop"/> segments: a gap across its first vertex
    /// becomes two gaps, one on each side of it.
    /// </summary>
    public static void SplitAtOpenedLoop(List<Vector2> gaps, int loop)
    {
        int last = gaps.Count - 1;
        // The gap across the first vertex is the last one stored.
        if (last < 0 || gaps[last].y <= loop) return;
        Vector2 gap = gaps[last];
        gaps[last] = new Vector2(gap.x, loop);
        float end = Mathf.Min(gap.y - loop, gaps[0].x);
        if (end >= MinSpan) gaps.Insert(0, new Vector2(0f, end));
    }

    static readonly List<Vector2> s_shifted = new List<Vector2>(8);

    /// <summary>
    /// Keeps every gap on the same stretch of the path after a vertex was added or removed.
    /// <paramref name="shift"/> maps a path parameter from before the change to after it;
    /// <paramref name="segmentCount"/> and <paramref name="previousSegmentCount"/> are the path's segment
    /// counts after and before.
    /// </summary>
    public static void Shift(List<Vector2> gaps, Func<float, float> shift, int segmentCount, int previousSegmentCount, bool closed)
    {
        if (closed)
        {
            // A gap's index can change: one that ran across the first vertex may not do so any more, and the other way round.
            s_shifted.Clear();
            s_shifted.AddRange(gaps);
            gaps.Clear();
            foreach (Vector2 gap in s_shifted)
            {
                ShiftLoopRange(shift, gap.x, gap.y, segmentCount, previousSegmentCount, out float start, out float end);
                if (end - start >= MinSpan) Insert(gaps, start, end, segmentCount);
            }
            return;
        }
        for (int i = gaps.Count - 1; i >= 0; i--)
        {
            var gap = new Vector2(Mathf.Clamp(shift(gaps[i].x), 0f, segmentCount), Mathf.Clamp(shift(gaps[i].y), 0f, segmentCount));
            if (gap.y - gap.x < MinSpan) gaps.RemoveAt(i);
            else gaps[i] = gap;
        }
    }

    /// <summary>
    /// A range on a closed path after a vertex change. The range's end can lie past the path's end (it then
    /// runs across the first vertex). <paramref name="count"/> and <paramref name="previousCount"/> are the
    /// segment counts after and before the change. A range one loop long stays one loop long.
    /// </summary>
    internal static void ShiftLoopRange(Func<float, float> shift, float start, float end, int count, int previousCount,
        out float newStart, out float newEnd)
    {
        bool whole = end - start >= previousCount - LoopRangeTolerance;
        newStart = shift(Mathf.Min(start, previousCount));
        newEnd = shift(end > previousCount ? end - previousCount : end);
        if (whole) newEnd = newStart + count;
        else if (newEnd < newStart) newEnd += count;
    }

    /// <summary>
    /// Lists the stretches of a path that has at least one gap, in path order: the parts between its gaps
    /// that are at least <see cref="MinSpan"/> long. True when the path is closed and no gap lies on its
    /// first vertex: the last stretch (which ends there) and the first (which starts there) are then two
    /// halves of one stretch.
    /// </summary>
    public static bool CollectStretches(List<Vector2> gaps, int segmentCount, bool closed, List<Stretch> stretches)
    {
        stretches.Clear();
        float max = segmentCount;
        Vector2 lastGap = gaps[gaps.Count - 1];
        // A gap across a closed path's first vertex is the last one stored and ends past the path's end: the first stretch starts where it ends.
        float start = closed && lastGap.y > max ? lastGap.y - max : 0f;
        // On a closed path the first vertex is an end of a stretch only where a gap lies on it.
        bool gapAtStart = closed && (start > 0f || gaps[0].x < MinSpan), gapAtEnd = closed && lastGap.y > max - MinSpan;
        for (int i = 0; i <= gaps.Count; i++)
        {
            float end = i < gaps.Count ? gaps[i].x : max;
            if (end - start >= MinSpan)
                stretches.Add(new Stretch { start = start, end = end, startsAtGap = start > 0f || gapAtEnd, endsAtGap = end < max || gapAtStart });
            if (i < gaps.Count) start = gaps[i].y;
        }
        return closed && !gapAtStart && !gapAtEnd;
    }
}

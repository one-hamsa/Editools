#if UNITY_EDITOR
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;
using UnityEngine.Pool;
using UnityEngine.SceneManagement;

/// <summary>
/// Ledges: Greyroads that follow one edge of a source Greyroad (see the ledge link on
/// <see cref="Greyroad"/>). RMB-drag along a road's edge creates a ledge over the dragged stretch.
/// A selected ledge shows two end handles that slide along the source edge, a handle per face
/// (LMB drag = resize, Ctrl + LMB on top / bottom = tilt, MMB = hide / show), its 12 edges and 8
/// corners (LMB drag = move the edge or corner like a box's, which slopes the faces next to it) and splits in two on an RMB
/// click on its top line or on an edge along its length. RMB-drag on a face handle extrudes a new
/// ledge of the same road from that face.
///
/// Ledge corners and edges use the box numbering of <see cref="GPEditShared.EdgeCornerIndices"/>:
/// corner bits 1 = right side, 2 = top, 4 = end; edges 0-3 run across the ledge, 4-7 up its ends,
/// 8-11 along its length.
/// </summary>
static partial class GPEdit
{
    enum LdDrag { None, Create, End, Face, Edge, Extrude }
    enum LdHoverKind { None, End, Face, Vertex, Edge, Body }

    struct LedgeHover
    {
        public LdHoverKind kind;
        public int face;       // Greyroad face index of the hovered handle (End and Face)
        public int edge;       // Edge: ledge edge index
        public int corner;     // Vertex: ledge corner index
        public int frame;      // Edge: path frame nearest the cursor
        public float param;    // Body and Edge: source path parameter under the cursor
        public Vector3 point;  // Body and Edge: world point under the cursor
        public float distance; // screen px from the cursor
    }

    const float k_MinLedgeSize = 0.01f;

    static LdDrag   s_ldDrag;
    static Greyroad s_ldTarget;      // dragged ledge; unset while a Create or Extrude drag has not passed its drag threshold
    static Greyroad s_ldSource;
    static Greyroad s_ldExtrudeFrom; // Extrude: ledge whose face is dragged
    static int      s_ldButton;
    static int      s_ldControl;
    static int      s_ldUndoGroup;
    static int      s_ldSide;        // Create: followed edge of the source
    static float    s_ldAnchorParam; // Create: source path parameter under the press
    static float    s_ldLoopParam;   // Create and end Extrude: the cursor's source path parameter, followed across a closed source's first vertex
    static Vector2  s_ldPress;
    static int      s_ldFace;        // End, Face and Extrude: Greyroad face index of the dragged handle
    static Vector3  s_ldFacePoint;
    static Vector3  s_ldFaceNormal;
    static float    s_ldFaceStartDist;
    static float    s_ldStartWidth, s_ldStartHeight, s_ldStartInset, s_ldStartRise;

    // Ctrl + top / bottom face drag: the ledge turns around the centre line of the opposite face.
    static bool     s_ldTilting;
    static bool     s_ldTiltPivotTop;  // pivot is the top centre line (bottom face dragged)
    static Vector3  s_ldHinge;
    static Vector3  s_ldHingeAxis;
    static Vector3  s_ldTiltFrom;      // hinge to the pressed point, in the plane across the ledge
    static Vector2  s_ldTiltPivot;     // pivot in the cross-section, from the source edge (x = outward, y = up)
    static float    s_ldStartTilt;

    /// <summary>One more selected ledge face moved by a face drag, with its ledge's values at drag start.</summary>
    struct LdFollower
    {
        public Greyroad ledge;
        public int face;
        public float width, height, inset, rise;
    }

    static readonly List<LdFollower> s_ldFollowers = new List<LdFollower>(8);

    /// <summary>One ledge taking part in an edge move; the offsets are its corner offsets.</summary>
    sealed class LdDragLedge : CornerDrag
    {
        public Greyroad ledge;
    }

    /// <summary>One ledge edge or corner taking part in a move. Element 0 of the list is the lead: the pressed one.</summary>
    struct LdDragEdge
    {
        public LdDragLedge ledge;
        public int edge;                                  // edge index, or the corner index of a corner move
        public CoordinateFollower follower;               // movement of a non-lead edge
        public Vector3 right, up, along;                  // cross-section axes at the edge, world unit vectors
        public Vector3 rightLocal, upLocal, alongLocal;   // the same in ledge local space
        public Vector3 section;      // this event's movement along right, up and along, in ledge local units
        public Vector3 sectionWorld; // the same in world units
        public int mirrorAxes;       // symmetry: corner bits of the partner edge; 0 = not picked
    }

    static int s_ldEdge; // lead edge of an edge drag, or lead corner of a corner drag
    static bool s_ldVertexDrag; // the Edge drag moves corners (s_ldEdge and every element's edge are corner indices)
    static CoordinateDrag s_ldCoordinates;
    static readonly List<LdDragLedge> s_ldDragLedges = new List<LdDragLedge>(4);
    static readonly List<LdDragEdge> s_ldDragEdges = new List<LdDragEdge>(8);
    static readonly Vector3[] s_ldCornerValues = new Vector3[Greyroad.CornerCount];

    static readonly List<Greyroad.PathFrame> s_ldFrames = new List<Greyroad.PathFrame>(128);
    static readonly List<Greyroad.PathFrame> s_ldSourceFrames = new List<Greyroad.PathFrame>(128);
    static Vector3[] s_ldLine = new Vector3[128];

    // ─── Geometry ───────────────────────────────────────────────

    /// <summary>World point of a path frame's top line: 0 = centre, +1 / -1 = right / left edge.</summary>
    static Vector3 PathPoint(in Greyroad.PathFrame frame, int side) => frame.position + frame.halfRight * side;

    /// <summary>
    /// Screen distance from the cursor to the polyline along the frames' top line, with the source
    /// path parameter and world point of the nearest spot.
    /// </summary>
    static float NearestOnPath(List<Greyroad.PathFrame> frames, int side, Vector2 mouse, out float param, out Vector3 point)
    {
        EnsureLineCapacity(frames.Count);
        for (int i = 0; i < frames.Count; i++) s_ldLine[i] = PathPoint(frames[i], side);
        return NearestOnLine(frames, mouse, out param, out point, out _);
    }

    /// <summary>
    /// Like <see cref="NearestOnPath"/>, along a line of a ledge's cross-section: a corner (bits
    /// 1 = right side, 2 = top) or, for -1, the top centre. Also gives the frame nearest that spot.
    /// </summary>
    static float NearestOnLedgeLine(List<Greyroad.PathFrame> frames, int corner, Vector2 mouse, out float param, out Vector3 point, out int frame)
    {
        EnsureLineCapacity(frames.Count);
        for (int i = 0; i < frames.Count; i++)
            s_ldLine[i] = corner < 0 ? (frames[i].leftTop + frames[i].rightTop) * 0.5f : SectionCorner(frames[i], corner);
        return NearestOnLine(frames, mouse, out param, out point, out frame);
    }

    /// <summary>
    /// Screen distance from the cursor to the polyline in s_ldLine (one point per frame), with the
    /// source path parameter, world point and nearest frame of the nearest spot.
    /// </summary>
    static float NearestOnLine(List<Greyroad.PathFrame> frames, Vector2 mouse, out float param, out Vector3 point, out int frame)
    {
        float best = NearestOnPolyline(frames.Count, mouse, out int segment, out float t, out point);
        param = 0f;
        frame = 0;
        // Legitimate filter: no part of the line is in front of the camera.
        if (best == float.MaxValue) return best;
        param = Mathf.Lerp(frames[segment].param, frames[segment + 1].param, t);
        frame = t < 0.5f ? segment : segment + 1;
        return best;
    }

    /// <summary>
    /// Screen distance from the cursor to the polyline of the first <paramref name="count"/> points of
    /// s_ldLine, with the nearest spot as a segment (the index of its first point), the fraction along the
    /// part of it in front of the camera, and the world point. float.MaxValue when no segment is in front
    /// of the camera.
    /// </summary>
    static float NearestOnPolyline(int count, Vector2 mouse, out int segment, out float fraction, out Vector3 point)
    {
        float best = float.MaxValue;
        segment = 0;
        fraction = 0f;
        point = default;
        for (int i = 0; i < count - 1; i++)
        {
            Vector3 a = s_ldLine[i], b = s_ldLine[i + 1];
            if (!GPEditShared.ClipSegmentToCameraFront(ref a, ref b)) continue;
            Vector2 sa = HandleUtility.WorldToGUIPoint(a), sb = HandleUtility.WorldToGUIPoint(b);
            Vector2 ab = sb - sa;
            float lenSq = ab.sqrMagnitude;
            float t = lenSq < 0.0001f ? 0f : Mathf.Clamp01(Vector2.Dot(mouse - sa, ab) / lenSq);
            float distance = Vector2.Distance(mouse, sa + ab * t);
            if (distance >= best) continue;
            best = distance;
            point = Vector3.Lerp(a, b, t);
            segment = i;
            fraction = t;
        }
        return best;
    }

    static void EnsureLineCapacity(int count)
    {
        if (s_ldLine.Length < count) s_ldLine = new Vector3[count * 2];
    }

    /// <summary>World position of a cross-section corner of one frame. Corner bits: 1 = right side, 2 = top.</summary>
    static Vector3 SectionCorner(in Greyroad.PathFrame frame, int corner)
    {
        switch (corner & 3)
        {
            case 0:  return frame.leftBottom;
            case 1:  return frame.rightBottom;
            case 2:  return frame.leftTop;
            default: return frame.rightTop;
        }
    }

    static Vector3 SectionCenter(in Greyroad.PathFrame frame)
        => (frame.leftBottom + frame.rightBottom + frame.leftTop + frame.rightTop) * 0.25f;

    /// <summary>
    /// The ledge's cross-section at half its length, blended from the two frames next to that place, so it
    /// lies on the mesh between them. A short ledge has no frame of its own there. Expects at least two frames.
    /// </summary>
    static Greyroad.PathFrame LedgeMidFrame(List<Greyroad.PathFrame> frames)
    {
        int next = 1;
        while (next < frames.Count - 1 && frames[next].lengthFraction < 0.5f) next++;
        var a = frames[next - 1];
        var b = frames[next];
        float span = b.lengthFraction - a.lengthFraction;
        float t = span > 1e-6f ? Mathf.Clamp01((0.5f - a.lengthFraction) / span) : 0.5f;
        return new Greyroad.PathFrame
        {
            position       = Vector3.Lerp(a.position, b.position, t),
            tangent        = Vector3.Slerp(a.tangent, b.tangent, t).normalized,
            halfRight      = Vector3.Lerp(a.halfRight, b.halfRight, t),
            drop           = Vector3.Lerp(a.drop, b.drop, t),
            param          = Mathf.Lerp(a.param, b.param, t),
            lengthFraction = Mathf.Lerp(a.lengthFraction, b.lengthFraction, t),
            leftBottom     = Vector3.Lerp(a.leftBottom, b.leftBottom, t),
            rightBottom    = Vector3.Lerp(a.rightBottom, b.rightBottom, t),
            leftTop        = Vector3.Lerp(a.leftTop, b.leftTop, t),
            rightTop       = Vector3.Lerp(a.rightTop, b.rightTop, t),
        };
    }

    /// <summary>World position of a ledge corner. Corner bits: 1 = right side, 2 = top, 4 = end.</summary>
    static Vector3 LedgeCorner(List<Greyroad.PathFrame> frames, int corner)
        => SectionCorner(frames[(corner & 4) != 0 ? frames.Count - 1 : 0], corner);

    /// <summary>True for an edge along the ledge's length; the others run across or up one of its ends.</summary>
    static bool IsLongLedgeEdge(int edge) => edge >= 8;

    /// <summary>Frame an edge's handles and coordinates are taken from when no cursor position picks one.</summary>
    static int LedgeEdgeFrame(List<Greyroad.PathFrame> frames, int edge)
    {
        if (IsLongLedgeEdge(edge)) return frames.Count / 2;
        return (GPEditShared.EdgeCornerIndices[edge][0] & 4) != 0 ? frames.Count - 1 : 0;
    }

    /// <summary>
    /// Screen distance from the cursor to a ledge edge, with the nearest world point, the frame
    /// nearest it and the source path parameter there.
    /// </summary>
    static float DistanceToLedgeEdge(List<Greyroad.PathFrame> frames, int edge, Vector2 mouse, out Vector3 point, out float param, out int frame)
    {
        int[] corners = GPEditShared.EdgeCornerIndices[edge];
        if (IsLongLedgeEdge(edge)) return NearestOnLedgeLine(frames, corners[0], mouse, out param, out point, out frame);
        frame = LedgeEdgeFrame(frames, edge);
        param = frames[frame].param;
        Vector3 a = LedgeCorner(frames, corners[0]), b = LedgeCorner(frames, corners[1]);
        point = GPEditShared.ClosestPointOnSegmentToScreenPos(a, b, mouse);
        return GPEditShared.DistToSegment(a, b, mouse);
    }

    /// <summary>World unit cross-section axis of a frame: 0 = right, 1 = up, 2 = along the path.</summary>
    static Vector3 LedgeSectionAxis(in Greyroad.PathFrame frame, int axis)
    {
        switch (axis)
        {
            case 0:  return frame.halfRight.normalized;
            case 1:  return -frame.drop.normalized;
            default: return frame.tangent.normalized;
        }
    }

    /// <summary>
    /// Outward normal of a ledge face at a frame, from its corners. Box face numbering:
    /// 0 / 1 = right / left side, 2 / 3 = top / bottom, 4 / 5 = end / start cap.
    /// </summary>
    static Vector3 LedgeSurfaceNormal(List<Greyroad.PathFrame> frames, int boxFace, int frameIndex)
    {
        var f = frames[frameIndex];
        switch (boxFace)
        {
            case 0: return Vector3.Cross(f.rightTop - f.rightBottom, f.tangent).normalized;
            case 1: return -Vector3.Cross(f.leftTop - f.leftBottom, f.tangent).normalized;
            case 2: return Vector3.Cross(f.tangent, f.rightTop - f.leftTop).normalized;
            case 3: return -Vector3.Cross(f.tangent, f.rightBottom - f.leftBottom).normalized;
            default:
                var cap = frames[boxFace == 4 ? frames.Count - 1 : 0];
                Vector3 across = cap.rightTop - cap.leftTop + cap.rightBottom - cap.leftBottom;
                Vector3 up = cap.leftTop - cap.leftBottom + cap.rightTop - cap.rightBottom;
                Vector3 normal = Vector3.Cross(across, up).normalized;
                return boxFace == 4 ? normal : -normal;
        }
    }

    /// <summary>
    /// Coordinates of a ledge corner, as for a box corner: Local = along the three edges that meet there,
    /// continuing each one out of the ledge; Global = the ledge's cross-section axes at that end (right, up,
    /// along the path). The two more horizontal axes are the plane the corner moves in; Ctrl = the most vertical one.
    /// </summary>
    static EditCoordinates LedgeVertexCoordinates(List<Greyroad.PathFrame> frames, int corner, bool local)
    {
        bool atEnd = (corner & 4) != 0;
        var frame = frames[atEnd ? frames.Count - 1 : 0];
        Vector3 right = LedgeSectionAxis(frame, 0), up = LedgeSectionAxis(frame, 1), along = LedgeSectionAxis(frame, 2);
        if (local)
        {
            Vector3 position = LedgeCorner(frames, corner);
            Vector3 across = position - LedgeCorner(frames, corner ^ 1);
            Vector3 vertical = position - LedgeCorner(frames, corner ^ 2);
            // The edge along the length continues past the end in the direction of the ledge's last ring step.
            Vector3 length = position - SectionCorner(frames[atEnd ? frames.Count - 2 : 1], corner);
            // A collapsed edge has no direction; the cross-section axis stands in for it.
            if (across.sqrMagnitude > 1e-12f) right = across.normalized;
            if (vertical.sqrMagnitude > 1e-12f) up = vertical.normalized;
            if (length.sqrMagnitude > 1e-12f) along = length.normalized;
        }
        return VertexCoordinates(right, up, along);
    }

    /// <summary>
    /// Coordinates of a ledge edge at one of its frames, as for a box edge: Local = the normals of
    /// the two faces at the edge; Global = the ledge's cross-section axes across the edge (right,
    /// up, along the path); Ctrl = along the edge.
    /// </summary>
    static EditCoordinates LedgeEdgeCoordinates(List<Greyroad.PathFrame> frames, int edge, int frameIndex, bool local)
    {
        var frame = frames[frameIndex];
        int axis = edge / 4;
        Vector3 a = LedgeSectionAxis(frame, (axis + 1) % 3);
        Vector3 b = LedgeSectionAxis(frame, (axis + 2) % 3);
        Vector3 along = LedgeSectionAxis(frame, axis);
        if (local)
        {
            var faces = GPEditShared.EdgeFaceAdjacency[edge];
            Vector3 first = LedgeSurfaceNormal(frames, faces[0], frameIndex);
            Vector3 second = LedgeSurfaceNormal(frames, faces[1], frameIndex);
            if (Vector3.Cross(first, second).sqrMagnitude > 0.000001f)
            {
                var corners = GPEditShared.EdgeCornerIndices[edge];
                Vector3 direction = IsLongLedgeEdge(edge) ? frame.tangent : LedgeCorner(frames, corners[1]) - LedgeCorner(frames, corners[0]);
                a = first;
                b = second;
                along = Vector3.Cross(a, b).normalized;
                if (Vector3.Dot(along, direction) < 0f) along = -along;
            }
        }
        return EditCoordinates.Surface(a, b, along);
    }

    /// <summary>World position and outward normal of a ledge face's handle. Expects at least two frames.</summary>
    static Vector3 LedgeFacePoint(List<Greyroad.PathFrame> frames, int face, out Vector3 normal)
    {
        var first = frames[0];
        var last = frames[frames.Count - 1];
        var mid = LedgeMidFrame(frames);
        switch (face)
        {
            case Greyroad.FaceTop:
                normal = -mid.drop.normalized;
                return (mid.leftTop + mid.rightTop) * 0.5f;
            case Greyroad.FaceBottom:
                normal = mid.drop.normalized;
                return (mid.leftBottom + mid.rightBottom) * 0.5f;
            case Greyroad.FaceLeftSide:
                normal = -mid.halfRight.normalized;
                return (mid.leftTop + mid.leftBottom) * 0.5f;
            case Greyroad.FaceRightSide:
                normal = mid.halfRight.normalized;
                return (mid.rightTop + mid.rightBottom) * 0.5f;
            case Greyroad.FaceStartCap:
                normal = -first.tangent;
                return SectionCenter(first);
            default:
                normal = last.tangent;
                return SectionCenter(last);
        }
    }

    /// <summary>Face of the ledge that touches its source road.</summary>
    static int LedgeInnerFace(Greyroad ledge) => ledge.LedgeSide > 0 ? Greyroad.FaceLeftSide : Greyroad.FaceRightSide;

    // ─── Hover ──────────────────────────────────────────────────

    /// <summary>Nearest ledge control under the cursor. Leaves the ledge's world frames in s_ldFrames.</summary>
    static LedgeHover HitLedge(Greyroad ledge, Vector2 mouse)
    {
        var hover = new LedgeHover { distance = float.MaxValue };
        ledge.GetPathFramesWorld(s_ldFrames);
        if (s_ldFrames.Count < 2) return hover; // source has no path to follow

        for (int face = 0; face < 6; face++)
        {
            float distance = Vector2.Distance(mouse, HandleUtility.WorldToGUIPoint(LedgeFacePoint(s_ldFrames, face, out _)));
            if (distance >= GPEditShared.HandlePx || distance >= hover.distance) continue;
            hover.kind = face >= Greyroad.FaceStartCap ? LdHoverKind.End : LdHoverKind.Face;
            hover.face = face;
            hover.distance = distance;
        }
        if (hover.kind != LdHoverKind.None) return hover;

        for (int corner = 0; corner < Greyroad.CornerCount; corner++)
        {
            Vector3 position = LedgeCorner(s_ldFrames, corner);
            float distance = Vector2.Distance(mouse, HandleUtility.WorldToGUIPoint(position));
            if (distance >= GPEditShared.CornerPx || distance >= hover.distance) continue;
            hover.kind = LdHoverKind.Vertex;
            hover.corner = corner;
            hover.point = position;
            hover.distance = distance;
        }
        if (hover.kind != LdHoverKind.None) return hover;

        for (int edge = 0; edge < 12; edge++)
        {
            float distance = DistanceToLedgeEdge(s_ldFrames, edge, mouse, out Vector3 edgePoint, out float edgeParam, out int frame);
            if (distance >= GPEditShared.HoverPx || distance >= hover.distance) continue;
            hover.kind = LdHoverKind.Edge;
            hover.edge = edge;
            hover.frame = frame;
            hover.param = edgeParam;
            hover.point = edgePoint;
            hover.distance = distance;
        }
        if (hover.kind != LdHoverKind.None) return hover;

        float body = NearestOnLedgeLine(s_ldFrames, -1, mouse, out float param, out Vector3 point, out _);
        if (body >= GPEditShared.HandlePx) return hover;
        hover.kind = LdHoverKind.Body;
        hover.param = param;
        hover.point = point;
        hover.distance = body;
        return hover;
    }

    /// <summary>True when the cursor is on one of the road's two top edges. Leaves the road's world frames in s_ldSourceFrames.</summary>
    static bool HitRoadEdge(Greyroad road, Vector2 mouse, out int side, out float param, out Vector3 point, out float distance)
    {
        side = 0;
        param = 0f;
        point = default;
        distance = GPEditShared.HoverPx;
        road.GetPathFramesWorld(s_ldSourceFrames);
        for (int s = -1; s <= 1; s += 2)
        {
            float d = NearestOnPath(s_ldSourceFrames, s, mouse, out float p, out Vector3 w);
            if (d >= distance) continue;
            distance = d;
            side = s;
            param = p;
            point = w;
        }
        return side != 0;
    }

    static float LedgeHoverScore(Greyroad ledge, Vector2 mouse)
    {
        var hover = HitLedge(ledge, mouse);
        if (hover.kind == LdHoverKind.None) return float.MaxValue;
        // Handles (faces, ends, corners) score by their distance; lines rank behind every handle.
        return hover.kind == LdHoverKind.Body || hover.kind == LdHoverKind.Edge ? GPEditShared.HandlePx + hover.distance : hover.distance;
    }

    static float RoadEdgeHoverScore(Greyroad road, Vector2 mouse)
        => HitRoadEdge(road, mouse, out _, out _, out _, out float distance) ? GPEditShared.HandlePx + distance : float.MaxValue;

    // ─── Scene GUI ──────────────────────────────────────────────

    /// <summary>Controls of a selected ledge. Its spline vertices are derived, so the spline controls are not offered.</summary>
    static void OnLedgeSceneGUI(SceneView sv, Event e, Greyroad ledge)
    {
        var hover = HitLedge(ledge, e.mousePosition);

        if (e.type == EventType.MouseDown && !e.alt)
            BeginLedge(sv, e, ledge, hover);

        if (e.type == EventType.Repaint)
            DrawLedge(ledge, hover);

        if (e.type == EventType.MouseMove || e.type == EventType.KeyDown || e.type == EventType.KeyUp)
            sv.Repaint();
    }

    /// <summary>Ledge creation from the edges of a normal road. Runs after the road's spline controls, on events they left unused.</summary>
    static void OnRoadEdgeSceneGUI(SceneView sv, Event e, Greyroad road)
    {
        if (s_spDrag != SpDrag.None) return;
        if (e.type != EventType.MouseDown && e.type != EventType.Repaint) return;
        bool hit = HitRoadEdge(road, e.mousePosition, out int side, out float param, out Vector3 point, out _);

        if (e.type == EventType.Repaint)
        {
            DrawRoadEdgeHints(s_ldSourceFrames);
            if (hit) GPEditShared.DrawDot(point, GPEditShared.NewVertex, 0.06f);
            return;
        }
        if (!hit) return;

        if (e.button != 1 || e.alt) return;
        s_ldDrag = LdDrag.Create;
        s_ldSource = road;
        s_ldTarget = null;
        s_ldSide = side;
        s_ldAnchorParam = s_ldLoopParam = param;
        s_ldPress = e.mousePosition;
        GrabLedgeControl(e);
    }

    static void BeginLedge(SceneView sv, Event e, Greyroad ledge, LedgeHover hover)
    {
        switch (hover.kind)
        {
            case LdHoverKind.End:
            case LdHoverKind.Face:
                if (e.button == 2) BeginPrimitiveClick(sv, e, ledge, ClickAction.ToggleLedgeFace, hover.face);
                else if (e.button == 1)
                {
                    BeginLedgeExtrude(ledge, hover.face, e.mousePosition);
                    GrabLedgeControl(e);
                }
                else if (e.button != 0) break;
                // LMB on a face: a click selects it, a drag moves it (GPEditSubSelection.cs). Ends drag at once.
                else if (hover.kind == LdHoverKind.Face) BeginSubPress(e, ledge, SubKind.LedgeFace, hover.face);
                else
                {
                    BeginLedgeDrag(ledge, true, hover.face, e.mousePosition, e.control);
                    GrabLedgeControl(e);
                }
                break;
            case LdHoverKind.Vertex:
                // LMB: a click selects the corner, a drag moves it (GPEditSubSelection.cs).
                if (e.button == 0) BeginSubPress(e, ledge, SubKind.LedgeVertex, hover.corner);
                break;
            case LdHoverKind.Edge:
                // LMB: a click selects the edge, a drag moves it (GPEditSubSelection.cs).
                if (e.button == 0) BeginSubPress(e, ledge, SubKind.LedgeEdge, hover.edge);
                else if (e.button == 1 && IsLongLedgeEdge(hover.edge))
                    BeginPrimitiveClick(sv, e, ledge, ClickAction.SplitLedge, 0, hover.param);
                break;
            case LdHoverKind.Body:
                if (e.button == 1) BeginPrimitiveClick(sv, e, ledge, ClickAction.SplitLedge, 0, hover.param);
                break;
        }
    }

    /// <summary>
    /// Starts an edge or corner move from the ledge frames in s_ldFrames; the caller binds the control.
    /// The corners move like a box's. When the pressed edge (corner) is selected, every selected ledge
    /// edge (corner) moves with it. <paramref name="edge"/> is the corner index for a corner move.
    /// </summary>
    static void BeginLedgeEdgeDrag(Greyroad ledge, int edge, Vector2 mouse, bool vertex = false)
    {
        string name = vertex ? "Move Ledge Corner" : "Move Ledge Edge";
        Undo.IncrementCurrentGroup();
        s_ldUndoGroup = Undo.GetCurrentGroup();
        Undo.SetCurrentGroupName(name);
        GreyPrimitive.BeginDeferredPersist();

        s_ldDrag = LdDrag.Edge;
        s_ldTarget = ledge;
        s_ldSource = ledge.LedgeSource;
        s_ldEdge = edge;
        s_ldVertexDrag = vertex;
        Vector3 anchor;
        int frame;
        if (vertex)
        {
            anchor = LedgeCorner(s_ldFrames, edge);
            frame = (edge & 4) != 0 ? s_ldFrames.Count - 1 : 0;
            s_ldCoordinates.Begin(anchor, mouse,
                LedgeVertexCoordinates(s_ldFrames, edge, false), LedgeVertexCoordinates(s_ldFrames, edge, true));
        }
        else
        {
            DistanceToLedgeEdge(s_ldFrames, edge, mouse, out anchor, out _, out frame);
            s_ldCoordinates.Begin(anchor, mouse,
                LedgeEdgeCoordinates(s_ldFrames, edge, frame, false), LedgeEdgeCoordinates(s_ldFrames, edge, frame, true));
        }

        s_ldDragLedges.Clear();
        s_ldDragEdges.Clear();
        AddLedgeDragEdge(ledge, edge, s_ldFrames[frame], default, name, true);
        SubKind kind = vertex ? SubKind.LedgeVertex : SubKind.LedgeEdge;
        if (!IsSubSelected(ledge, kind, edge)) return;
        using var framesScope = ListPool<Greyroad.PathFrame>.Get(out var frames);
        foreach (var element in s_subSelection)
        {
            if (element.Matches(ledge, kind, edge)) continue;
            var other = (Greyroad)element.target;
            if (!other.IsLedge) continue; // unlinked since it was selected
            other.GetPathFramesWorld(frames);
            if (frames.Count < 2) continue; // source has no path to follow
            int otherFrame = vertex ? ((element.index & 4) != 0 ? frames.Count - 1 : 0) : LedgeEdgeFrame(frames, element.index);
            EditCoordinates local = vertex ? LedgeVertexCoordinates(frames, element.index, true)
                : LedgeEdgeCoordinates(frames, element.index, otherFrame, true);
            AddLedgeDragEdge(other, element.index, frames[otherFrame], local, name, false);
        }
    }

    static void AddLedgeDragEdge(Greyroad ledge, int edge, in Greyroad.PathFrame frame, EditCoordinates localCoordinates,
        string undoName, bool lead)
    {
        LdDragLedge dragLedge = null;
        foreach (var known in s_ldDragLedges)
            if (ReferenceEquals(known.ledge, ledge)) { dragLedge = known; break; }
        if (dragLedge == null)
        {
            Undo.RegisterCompleteObjectUndo(ledge, undoName);
            dragLedge = new LdDragLedge { ledge = ledge, start = new Vector3[Greyroad.CornerCount] };
            for (int corner = 0; corner < Greyroad.CornerCount; corner++) dragLedge.start[corner] = ledge.GetCornerOffset(corner);
            s_ldDragLedges.Add(dragLedge);
        }

        Transform t = ledge.transform;
        var element = new LdDragEdge
        {
            ledge = dragLedge,
            edge = edge,
            right = LedgeSectionAxis(frame, 0),
            up = LedgeSectionAxis(frame, 1),
            along = LedgeSectionAxis(frame, 2),
            // Ledge local units along the cross-section axes; the inverse of how the frame was built.
            rightLocal = t.InverseTransformVector(frame.halfRight).normalized,
            upLocal = -t.InverseTransformVector(frame.drop).normalized,
            alongLocal = t.InverseTransformDirection(frame.tangent).normalized,
        };
        if (!lead) element.follower.Begin(localCoordinates, ref s_ldCoordinates);
        s_ldDragEdges.Add(element);
    }

    /// <summary>
    /// Starts an end or face drag from the ledge frames in s_ldFrames; the caller binds the
    /// control. A plain face drag on a selected face also moves every other selected ledge face.
    /// </summary>
    static void BeginLedgeDrag(Greyroad ledge, bool end, int face, Vector2 mouse, bool control)
    {
        string name = end ? "Move Ledge End" : "Resize Ledge";
        Undo.IncrementCurrentGroup();
        s_ldUndoGroup = Undo.GetCurrentGroup();
        Undo.RegisterCompleteObjectUndo(ledge, name);
        Undo.SetCurrentGroupName(name);
        GreyPrimitive.BeginDeferredPersist();

        s_ldDrag = end ? LdDrag.End : LdDrag.Face;
        s_ldTarget = ledge;
        s_ldSource = ledge.LedgeSource;
        s_ldFace = face;
        s_ldFacePoint = LedgeFacePoint(s_ldFrames, face, out s_ldFaceNormal);
        s_ldFaceStartDist = GPEditShared.ProjectRayOntoLine(HandleUtility.GUIPointToWorldRay(mouse), s_ldFacePoint, s_ldFaceNormal);
        s_ldStartWidth = ledge.BaseWidth;
        s_ldStartHeight = ledge.BaseHeight;
        s_ldStartInset = ledge.LedgeInset;
        s_ldStartRise = ledge.LedgeRise;
        s_ldTilting = !end && (face == Greyroad.FaceTop || face == Greyroad.FaceBottom) && control;
        if (s_ldTilting) CaptureLedgeTilt(ledge, mouse);

        s_ldFollowers.Clear();
        if (end || s_ldTilting || !IsSubSelected(ledge, SubKind.LedgeFace, face)) return;
        foreach (var element in s_subSelection)
        {
            if (element.Matches(ledge, SubKind.LedgeFace, face)) continue;
            var other = (Greyroad)element.target;
            if (!other.IsLedge) continue; // unlinked since it was selected
            Undo.RegisterCompleteObjectUndo(other, name);
            s_ldFollowers.Add(new LdFollower
            {
                ledge = other, face = element.index,
                width = other.BaseWidth, height = other.BaseHeight, inset = other.LedgeInset, rise = other.LedgeRise,
            });
        }
    }

    /// <summary>
    /// Pivot line and pressed direction of a tilt drag, from the ledge frames in s_ldFrames.
    /// Dragging the top turns the ledge around its bottom centre line; dragging the bottom, around its top centre line.
    /// </summary>
    static void CaptureLedgeTilt(Greyroad ledge, Vector2 mouse)
    {
        var mid = LedgeMidFrame(s_ldFrames);
        s_ldTiltPivotTop = s_ldFace == Greyroad.FaceBottom;
        Vector3 pressed = s_ldTiltPivotTop ? mid.position + mid.drop : mid.position;
        s_ldHinge = s_ldTiltPivotTop ? mid.position : mid.position + mid.drop;
        s_ldHingeAxis = mid.tangent;
        s_ldStartTilt = ledge.LedgeTilt;
        s_ldTiltPivot = new Vector2(-ledge.LedgeInset, ledge.LedgeRise) + LedgeTiltPivotOffset(ledge, s_ldStartTilt);
        s_ldTiltFrom = GPEditShared.RaycastPlane(mouse, s_ldHinge, s_ldHingeAxis, out Vector3 hit) ? hit - s_ldHinge : pressed - s_ldHinge;
    }

    /// <summary>
    /// Offset of the tilt pivot line from the ledge's inner top edge in its cross-section
    /// (x = outward, y = up) at a tilt in degrees: the top centre or the bottom centre.
    /// </summary>
    static Vector2 LedgeTiltPivotOffset(Greyroad ledge, float tilt)
    {
        float radians = tilt * Mathf.Deg2Rad, sin = Mathf.Sin(radians), cos = Mathf.Cos(radians);
        var topCenter = new Vector2(ledge.BaseWidth * 0.5f * cos, -ledge.BaseWidth * 0.5f * sin);
        return s_ldTiltPivotTop ? topCenter : topCenter - new Vector2(ledge.BaseHeight * sin, ledge.BaseHeight * cos);
    }

    static void GrabLedgeControl(Event e)
    {
        s_ldButton = e.button;
        s_ldControl = GUIUtility.GetControlID(FocusType.Passive);
        HandleUtility.AddDefaultControl(s_ldControl);
        GUIUtility.hotControl = s_ldControl;
        e.Use();
    }

    // ─── Drag ───────────────────────────────────────────────────

    static void HandleLedgeDrag(Event e, SceneView sv)
    {
        // The source, the extruded ledge, or the dragged ledge once it exists, can be deleted under the drag.
        bool creating = s_ldDrag == LdDrag.Create || s_ldDrag == LdDrag.Extrude;
        bool created = !creating || s_ldTarget != null;
        if (s_ldSource == null || (created && s_ldTarget == null) || (s_ldDrag == LdDrag.Extrude && s_ldExtrudeFrom == null))
        {
            GUIUtility.hotControl = 0;
            ResetLedgeDrag();
            return;
        }

        // Only edge drags re-apply on Ctrl / Shift / Alt changes, like box edge drags.
        DragStep step = ClassifyDragEvent(e, s_ldButton, keysReapply: s_ldDrag == LdDrag.Edge);
        if (step == DragStep.Apply)
        {
            ApplyLedgeDrag(e.mousePosition);
            sv.Repaint();
        }
        else if (step == DragStep.Finish) FinishLedgeDrag();
        if (step != DragStep.None)
        {
            e.Use();
            return;
        }

        if (e.type == EventType.Repaint && s_ldTarget != null)
        {
            s_ldTarget.GetPathFramesWorld(s_ldFrames);
            var dragged = new LedgeHover { kind = LdHoverKind.None };
            if (s_ldDrag == LdDrag.Edge)
            {
                dragged.kind = s_ldVertexDrag ? LdHoverKind.Vertex : LdHoverKind.Edge;
                dragged.edge = s_ldEdge;
                dragged.corner = s_ldEdge;
            }
            else if (!creating)
            {
                dragged.kind = s_ldDrag == LdDrag.End ? LdHoverKind.End : LdHoverKind.Face;
                dragged.face = s_ldFace;
            }
            DrawLedge(s_ldTarget, dragged, creating);
            if (s_ldDrag == LdDrag.Edge) DrawLedgeSymmetryHighlight();
        }
    }

    static void ApplyLedgeDrag(Vector2 mouse)
    {
        switch (s_ldDrag)
        {
            case LdDrag.Create: ApplyLedgeCreate(mouse); break;
            case LdDrag.End:    ApplyLedgeEnd(mouse);    break;
            case LdDrag.Face:   ApplyLedgeFace(mouse);   break;
            case LdDrag.Edge:    ApplyLedgeEdges(mouse);   break;
            case LdDrag.Extrude: ApplyLedgeExtrude(mouse); break;
        }
    }

    /// <summary>
    /// Starts an RMB face drag that extrudes a new ledge of the same road from the face, from the
    /// ledge frames in s_ldFrames; the caller binds the control. The new ledge is made once the
    /// drag passes its threshold.
    /// </summary>
    static void BeginLedgeExtrude(Greyroad ledge, int face, Vector2 mouse)
    {
        s_ldDrag = LdDrag.Extrude;
        s_ldTarget = null;
        s_ldExtrudeFrom = ledge;
        s_ldSource = ledge.LedgeSource;
        s_ldFace = face;
        s_ldLoopParam = face == Greyroad.FaceEndCap ? ledge.LedgeEnd : ledge.LedgeStart;
        s_ldPress = mouse;
        s_ldFacePoint = LedgeFacePoint(s_ldFrames, face, out s_ldFaceNormal);
        s_ldFaceStartDist = GPEditShared.ProjectRayOntoLine(HandleUtility.GUIPointToWorldRay(mouse), s_ldFacePoint, s_ldFaceNormal);
        s_ldStartWidth = ledge.BaseWidth;
        s_ldStartHeight = ledge.BaseHeight;
        s_ldStartInset = ledge.LedgeInset;
        s_ldStartRise = ledge.LedgeRise;
        s_ldStartTilt = ledge.LedgeTilt;
    }

    /// <summary>
    /// Extrude drag: a side, top or bottom face makes a ledge over the same stretch that sits against
    /// that face, as thick as the drag; an end makes a ledge with the same cross-section that
    /// continues along the road to the cursor.
    /// </summary>
    static void ApplyLedgeExtrude(Vector2 mouse)
    {
        var from = s_ldExtrudeFrom;
        bool end = s_ldFace >= Greyroad.FaceStartCap;
        float start = from.LedgeStart, stop = from.LedgeEnd, thickness = 0f;
        if (end)
        {
            s_ldSource.GetPathFramesWorld(s_ldSourceFrames);
            NearestOnPath(s_ldSourceFrames, from.LedgeSide, mouse, out float param, out _);
            if (s_ldFace == Greyroad.FaceEndCap)
            {
                start = from.LedgeEnd;
                param = s_ldLoopParam = TrackRoadParam(s_ldSource, s_ldLoopParam, param, start);
                stop = Mathf.Max(param, start + Greyroad.MinLedgeSpan);
            }
            else
            {
                stop = from.LedgeStart;
                param = s_ldLoopParam = TrackRoadParam(s_ldSource, s_ldLoopParam, param, stop);
                start = Mathf.Min(param, stop - Greyroad.MinLedgeSpan);
            }
        }
        else
        {
            float distance = GPEditShared.ProjectRayOntoLine(HandleUtility.GUIPointToWorldRay(mouse), s_ldFacePoint, s_ldFaceNormal);
            thickness = Mathf.Max(k_MinLedgeSize, distance - s_ldFaceStartDist);
        }

        if (s_ldTarget == null)
        {
            // A press that never becomes a drag creates nothing.
            if ((mouse - s_ldPress).magnitude < GPEditShared.DragStartPx) return;
            // Legitimate filter: an end at the end of an open source road has no road left to extend along.
            if (end && !s_ldSource.IsClosed && (s_ldFace == Greyroad.FaceEndCap
                    ? from.LedgeEnd > s_ldSource.SegmentCount - Greyroad.MinLedgeSpan
                    : from.LedgeStart < Greyroad.MinLedgeSpan))
                return;
            Undo.IncrementCurrentGroup();
            s_ldUndoGroup = Undo.GetCurrentGroup();
            Undo.SetCurrentGroupName("Extrude Ledge");
            GreyPrimitive.BeginDeferredPersist();
            s_ldTarget = CreateLedge(s_ldSource, from.LedgeSide, start, stop, from);
            // An end extrusion continues the cross-section of that end; a face extrusion starts as a plain box.
            for (int corner = 0; corner < 4; corner++)
            {
                Vector3 offset = end ? from.GetCornerOffset(s_ldFace == Greyroad.FaceEndCap ? corner | 4 : corner) : Vector3.zero;
                offset.z = 0f;
                s_ldTarget.SetCornerOffset(corner, offset);
                s_ldTarget.SetCornerOffset(corner | 4, offset);
            }
        }
        if (end) s_ldTarget.SetLedgeRange(start, stop);
        else PlaceExtrudedLedge(s_ldTarget, s_ldFace, thickness);
        s_ldTarget.RebuildMesh();
    }

    /// <summary>
    /// Sizes a ledge extruded from a side, top or bottom face of the drag-start ledge so it sits
    /// against that face, <paramref name="thickness"/> deep, with the same tilt.
    /// </summary>
    static void PlaceExtrudedLedge(Greyroad ledge, int face, float thickness)
    {
        // Cross-section axes of the drag-start ledge in the source's (outward, up) plane, from its tilt.
        float radians = s_ldStartTilt * Mathf.Deg2Rad, sin = Mathf.Sin(radians), cos = Mathf.Cos(radians);
        var outward = new Vector2(cos, -sin);
        var up = new Vector2(sin, cos);
        var innerTop = new Vector2(-s_ldStartInset, s_ldStartRise);
        float width = s_ldStartWidth, height = s_ldStartHeight;
        if (face == Greyroad.FaceTop)
        {
            innerTop += up * thickness;
            height = thickness;
        }
        else if (face == Greyroad.FaceBottom)
        {
            innerTop -= up * s_ldStartHeight;
            height = thickness;
        }
        else if (face == LedgeInnerFace(ledge))
        {
            innerTop -= outward * thickness;
            width = thickness;
        }
        else
        {
            innerTop += outward * s_ldStartWidth;
            width = thickness;
        }
        ledge.LedgeInset = -innerTop.x;
        ledge.LedgeRise = innerTop.y;
        ledge.BaseWidth = width;
        ledge.BaseHeight = height;
    }

    /// <summary>
    /// Moves every dragged ledge edge or corner by changing its ledge's corner offsets, as a box
    /// drag moves box corners: the lead follows the cursor; in Local the others move along their own
    /// axes by the same distances and offsets add up on shared corners, in Global they all move by
    /// the lead's world offset. A symmetric drag (Alt) also moves each edge's or corner's partner.
    /// </summary>
    static void ApplyLedgeEdges(Vector2 mouse)
    {
        Vector3 leadWorld = s_ldCoordinates.Update(mouse);
        bool sum = s_ldCoordinates.LocalMode;
        foreach (var dragLedge in s_ldDragLedges)
        {
            dragLedge.direct = 0;
            dragLedge.mirrored = 0;
        }

        for (int i = 0; i < s_ldDragEdges.Count; i++)
        {
            var element = s_ldDragEdges[i];
            Vector3 world = i == 0 ? leadWorld : element.follower.Update(ref s_ldCoordinates);
            Vector3 local = element.ledge.ledge.transform.InverseTransformVector(world);
            element.section = new Vector3(Vector3.Dot(local, element.rightLocal), Vector3.Dot(local, element.upLocal),
                Vector3.Dot(local, element.alongLocal));
            element.sectionWorld = new Vector3(Vector3.Dot(world, element.right), Vector3.Dot(world, element.up),
                Vector3.Dot(world, element.along));
            if (s_ldVertexDrag) AddCornerDragOffset(element.ledge, element.edge, element.section, true, sum);
            else
                foreach (int corner in GPEditShared.EdgeCornerIndices[element.edge])
                    AddCornerDragOffset(element.ledge, corner, element.section, true, sum);
            s_ldDragEdges[i] = element;
        }

        // Symmetry runs after every direct move, so it never overrides a corner a dragged edge moves.
        for (int i = 0; i < s_ldDragEdges.Count; i++)
        {
            var element = s_ldDragEdges[i];
            if (!s_ldCoordinates.symmetric) element.mirrorAxes = 0;
            else if (s_ldVertexDrag)
            {
                if (element.mirrorAxes == 0) element.mirrorAxes = PickVertexMirrorAxis(element.sectionWorld, s_ldCoordinates.anchor);
                if (element.mirrorAxes != 0)
                    AddCornerDragOffset(element.ledge, element.edge ^ element.mirrorAxes,
                        MirrorEdgeDelta(element.section, element.mirrorAxes), false, sum);
            }
            else
            {
                if (element.mirrorAxes == 0) element.mirrorAxes = PickEdgeMirrorAxes(element.edge, element.sectionWorld, s_ldCoordinates.anchor);
                if (element.mirrorAxes != 0)
                {
                    Vector3 mirrored = MirrorEdgeDelta(element.section, element.mirrorAxes);
                    foreach (int corner in GPEditShared.EdgeCornerIndices[element.edge])
                        AddCornerDragOffset(element.ledge, corner ^ element.mirrorAxes, mirrored, false, sum);
                }
            }
            s_ldDragEdges[i] = element;
        }

        foreach (var dragLedge in s_ldDragLedges)
        {
            int touched = dragLedge.ResolveCorners(s_ldCornerValues);
            for (int corner = 0; corner < Greyroad.CornerCount; corner++)
                if ((touched & (1 << corner)) != 0) dragLedge.ledge.SetCornerOffset(corner, s_ldCornerValues[corner]);
            dragLedge.ledge.RebuildMesh();
        }
    }

    static void ApplyLedgeCreate(Vector2 mouse)
    {
        s_ldSource.GetPathFramesWorld(s_ldSourceFrames);
        NearestOnPath(s_ldSourceFrames, s_ldSide, mouse, out float param, out _);
        param = s_ldLoopParam = TrackRoadParam(s_ldSource, s_ldLoopParam, param, s_ldAnchorParam);
        float start = Mathf.Min(s_ldAnchorParam, param), end = Mathf.Max(s_ldAnchorParam, param);

        if (s_ldTarget == null)
        {
            // A press that never becomes a drag creates nothing.
            if ((mouse - s_ldPress).magnitude < GPEditShared.DragStartPx) return;
            Undo.IncrementCurrentGroup();
            s_ldUndoGroup = Undo.GetCurrentGroup();
            Undo.SetCurrentGroupName("Create Ledge");
            GreyPrimitive.BeginDeferredPersist();
            s_ldTarget = CreateLedge(s_ldSource, s_ldSide, start, end, null);
            return;
        }
        s_ldTarget.SetLedgeRange(start, end);
        s_ldTarget.RebuildMesh();
    }

    static void ApplyLedgeEnd(Vector2 mouse)
    {
        s_ldSource.GetPathFramesWorld(s_ldSourceFrames);
        NearestOnPath(s_ldSourceFrames, s_ldTarget.LedgeSide, mouse, out float param, out _);
        s_ldTarget.SetLedgeRangeEnd(s_ldFace != Greyroad.FaceStartCap, param);
        s_ldTarget.RebuildMesh();
    }

    static void ApplyLedgeFace(Vector2 mouse)
    {
        float distance = GPEditShared.ProjectRayOntoLine(HandleUtility.GUIPointToWorldRay(mouse), s_ldFacePoint, s_ldFaceNormal);
        float delta = distance - s_ldFaceStartDist;
        var ledge = s_ldTarget;
        if (s_ldTilting)
        {
            // Legitimate filter: the cursor ray runs parallel to the plane across the ledge.
            if (!GPEditShared.RaycastPlane(mouse, s_ldHinge, s_ldHingeAxis, out Vector3 hit)) return;
            float angle = Vector3.SignedAngle(s_ldTiltFrom, hit - s_ldHinge, s_ldHingeAxis);
            ledge.LedgeTilt = s_ldStartTilt - ledge.LedgeSide * angle;
            // The tilt turns the ledge around its inner top edge; inset and rise move that edge so the pivot line stays put.
            Vector2 innerTop = s_ldTiltPivot - LedgeTiltPivotOffset(ledge, ledge.LedgeTilt);
            ledge.LedgeInset = -innerTop.x;
            ledge.LedgeRise = innerTop.y;
        }
        else
        {
            MoveLedgeFace(ledge, s_ldFace, delta, s_ldStartWidth, s_ldStartHeight, s_ldStartInset, s_ldStartRise);
            foreach (var follower in s_ldFollowers)
            {
                MoveLedgeFace(follower.ledge, follower.face, delta, follower.width, follower.height, follower.inset, follower.rise);
                follower.ledge.RebuildMesh();
            }
        }
        ledge.RebuildMesh();
    }

    /// <summary>Moves one face of a ledge outward by <paramref name="delta"/> from the given drag-start values.</summary>
    static void MoveLedgeFace(Greyroad ledge, int face, float delta, float width, float height, float inset, float rise)
    {
        if (face == Greyroad.FaceTop)
        {
            delta = Mathf.Max(delta, k_MinLedgeSize - height);
            ledge.LedgeRise = rise + delta;
            ledge.BaseHeight = height + delta;
        }
        else if (face == Greyroad.FaceBottom)
            ledge.BaseHeight = Mathf.Max(k_MinLedgeSize, height + delta);
        else if (face == LedgeInnerFace(ledge))
        {
            // The inner side moves; the outer side stays where it is.
            delta = Mathf.Max(delta, k_MinLedgeSize - width);
            ledge.LedgeInset = inset + delta;
            ledge.BaseWidth = width + delta;
        }
        else if (face == Greyroad.FaceLeftSide || face == Greyroad.FaceRightSide)
            ledge.BaseWidth = Mathf.Max(k_MinLedgeSize, width + delta);
    }

    static void FinishLedgeDrag()
    {
        bool creating = s_ldDrag == LdDrag.Create || s_ldDrag == LdDrag.Extrude;
        GameObject created = creating && s_ldTarget != null ? s_ldTarget.gameObject : null;
        // Unset only for a Create or Extrude press that never passed its drag threshold: nothing was made.
        if (s_ldTarget != null)
        {
            GreyPrimitive.EndDeferredPersist();
            EditorUtility.SetDirty(s_ldTarget);
            foreach (var follower in s_ldFollowers) EditorUtility.SetDirty(follower.ledge);
            foreach (var dragLedge in s_ldDragLedges) EditorUtility.SetDirty(dragLedge.ledge);
            Undo.CollapseUndoOperations(s_ldUndoGroup);
        }
        GUIUtility.hotControl = 0;
        ResetLedgeDrag();
        if (created != null) Selection.activeGameObject = created;
    }

    static void ResetLedgeDrag()
    {
        s_ldDrag = LdDrag.None;
        s_ldTarget = null;
        s_ldSource = null;
        s_ldExtrudeFrom = null;
        s_ldFollowers.Clear();
        s_ldDragLedges.Clear();
        s_ldDragEdges.Clear();
    }

    // ─── Create / split / unlink ────────────────────────────────

    /// <summary>
    /// Creates a ledge on one edge of <paramref name="source"/> over a range of its path and puts
    /// both in the roads' shared folder. Size, faces and renderer settings come from
    /// <paramref name="template"/> (another ledge) when given, else the ledge defaults and the
    /// source's renderer settings with the default grey primitive material. The caller owns the undo group.
    /// </summary>
    static Greyroad CreateLedge(Greyroad source, int side, float start, float end, Greyroad template)
    {
        const string label = "Create Ledge";
        Transform parent = LedgeGroupParent(source, label);
        GreyPrimitive settings = template != null ? template : source;
        var st = source.transform;
        var go = GreyPrimitiveSettings.PlacePrimitive<Greyroad>(source.name + " Ledge", st.position, st.rotation, parent,
            meshCollider: settings.GetComponent<MeshCollider>() != null, select: false);
        var ledge = CopyPrimitiveSettings<Greyroad>(settings, go);
        if (template == null) go.GetComponent<MeshRenderer>().sharedMaterial = GreyPrimitiveSettings.GetOrCreateDefaultMaterial();
        ledge.SplineSmoothing = 1f; // an unlinked ledge passes smoothly through its derived vertices
        ledge.BaseWidth = template != null ? template.BaseWidth : 1f;
        ledge.BaseHeight = template != null ? template.BaseHeight : 3f;
        for (int face = 0; face < 6; face++) ledge.ActiveFaces[face] = template == null || template.ActiveFaces[face];
        if (template != null)
        {
            ledge.LedgeInset = template.LedgeInset;
            ledge.LedgeRise = template.LedgeRise;
            ledge.LedgeTilt = template.LedgeTilt;
            for (int corner = 0; corner < Greyroad.CornerCount; corner++)
                ledge.SetCornerOffset(corner, template.GetCornerOffset(corner));
        }

        Undo.RegisterCompleteObjectUndo(source, label);
        ledge.LinkAsLedge(source, side, start, end);
        ledge.RebuildMesh();
        EditorUtility.SetDirty(source);
        EditorUtility.SetDirty(ledge);
        return ledge;
    }

    /// <summary>Gives a new primitive the GameObject flags, renderer, collider and mesh settings of <paramref name="from"/>.</summary>
    static T CopyPrimitiveSettings<T>(GreyPrimitive from, GameObject go) where T : GreyPrimitive
    {
        go.layer = from.gameObject.layer;
        go.tag = from.gameObject.tag;
        GameObjectUtility.SetStaticEditorFlags(go, GameObjectUtility.GetStaticEditorFlags(from.gameObject));
        EditorUtility.CopySerialized(from.GetComponent<MeshRenderer>(), go.GetComponent<MeshRenderer>());
        var collider = from.GetComponent<MeshCollider>();
        if (collider != null) EditorUtility.CopySerialized(collider, go.GetComponent<MeshCollider>());
        var primitive = go.GetComponent<T>();
        primitive.SubdivisionMultiplier = from.SubdivisionMultiplier;
        primitive.PlanarUv = from.PlanarUv;
        primitive.FlipFaces = from.FlipFaces;
        return primitive;
    }

    /// <summary>Creates a ledge along the whole length of one side of a road, as one undo step, and selects it.</summary>
    internal static void CreateFullLedge(Greyroad source, int side)
    {
        Undo.IncrementCurrentGroup();
        int group = Undo.GetCurrentGroup();
        Undo.SetCurrentGroupName("Create Ledge");
        var ledge = CreateLedge(source, side, 0f, source.SegmentCount, null);
        Undo.CollapseUndoOperations(group);
        Selection.activeGameObject = ledge.gameObject;
    }

    static void SplitLedge(Greyroad ledge, float param)
    {
        float start = ledge.LedgeStart, end = ledge.LedgeEnd;
        // A ledge across a closed source's first vertex has the part after it one loop higher.
        if (ledge.LedgeSource.IsClosed && param < start) param += ledge.LedgeSource.SegmentCount;
        // Legitimate filter: a click on an end leaves no room for a second ledge.
        if (param - start < Greyroad.MinLedgeSpan || end - param < Greyroad.MinLedgeSpan) return;

        const string label = "Split Ledge";
        Undo.IncrementCurrentGroup();
        int group = Undo.GetCurrentGroup();
        Undo.SetCurrentGroupName(label);
        Undo.RegisterCompleteObjectUndo(ledge, label);
        float fraction = LedgeLengthFraction(ledge, param);
        var second = CreateLedge(ledge.LedgeSource, ledge.LedgeSide, param, end, ledge);
        ledge.SetLedgeRange(start, param);
        // Both pieces keep the cross-section the ledge had at the cut.
        for (int corner = 0; corner < 4; corner++)
        {
            Vector3 cut = Vector3.Lerp(ledge.GetCornerOffset(corner), ledge.GetCornerOffset(corner | 4), fraction);
            ledge.SetCornerOffset(corner | 4, cut);
            second.SetCornerOffset(corner, cut);
        }
        second.RebuildMesh();
        ledge.RebuildMesh();
        EditorUtility.SetDirty(ledge);
        Undo.CollapseUndoOperations(group);
    }

    /// <summary>Corner offset blend of a ledge (0 = start offsets, 1 = end offsets) at a source path parameter in its range.</summary>
    static float LedgeLengthFraction(Greyroad ledge, float param)
    {
        using var framesScope = ListPool<Greyroad.PathFrame>.Get(out var frames);
        ledge.GetPathFramesWorld(frames);
        for (int i = 0; i < frames.Count - 1; i++)
        {
            float from = frames[i].param, to = frames[i + 1].param;
            if (param > to) continue;
            float t = to - from > 1e-6f ? Mathf.Clamp01((param - from) / (to - from)) : 0f;
            return Mathf.Lerp(frames[i].lengthFraction, frames[i + 1].lengthFraction, t);
        }
        return 1f;
    }

    /// <summary>Hides or shows the clicked face; when it is selected, every selected ledge face gets the clicked face's new state.</summary>
    static void ToggleLedgeFace(Greyroad ledge, int face)
    {
        const string label = "Toggle Ledge Face";
        bool visible = !ledge.ActiveFaces[face];
        if (!IsSubSelected(ledge, SubKind.LedgeFace, face))
        {
            SetLedgeFaceVisible(ledge, face, visible, label);
            return;
        }
        Undo.IncrementCurrentGroup();
        int group = Undo.GetCurrentGroup();
        Undo.SetCurrentGroupName(label);
        foreach (var element in s_subSelection)
            SetLedgeFaceVisible((Greyroad)element.target, element.index, visible, label);
        Undo.CollapseUndoOperations(group);
    }

    static void SetLedgeFaceVisible(Greyroad ledge, int face, bool visible, string label)
    {
        Undo.RegisterCompleteObjectUndo(ledge, label);
        ledge.ActiveFaces[face] = visible;
        ledge.RebuildMesh();
        EditorUtility.SetDirty(ledge);
    }

    /// <summary>
    /// Turns a ledge into a normal road on its current path and moves it out of the roads' shared
    /// folder. The folder is removed once the source has no ledge left.
    /// </summary>
    internal static void UnlinkLedge(Greyroad ledge)
    {
        const string label = "Unlink Ledge";
        var source = ledge.LedgeSource;
        Transform folder = ledge.transform.parent;
        bool grouped = IsLedgeGroupFolder(folder, source);

        Undo.IncrementCurrentGroup();
        int group = Undo.GetCurrentGroup();
        Undo.SetCurrentGroupName(label);
        Undo.RegisterCompleteObjectUndo(ledge, label);
        Undo.RegisterCompleteObjectUndo(source, label);
        Undo.RecordObject(ledge.transform, label);
        ledge.UnlinkLedge();

        if (grouped)
        {
            Undo.SetTransformParent(ledge.transform, folder.parent, label);
            using var ledgesScope = ListPool<Greyroad>.Get(out var ledges);
            source.GetLedges(ledges);
            if (ledges.Count == 0)
            {
                Undo.SetTransformParent(source.transform, folder.parent, label);
                if (folder.childCount == 0) Undo.DestroyObjectImmediate(folder.gameObject);
            }
        }

        using (ListPool<(Transform child, Pose pose)>.Get(out var childPoses))
        {
            GreyPrimitiveEditor.RecordChildWorldPoses(ledge.transform, childPoses, label);
            ledge.RecenterPivot();
            GreyPrimitiveEditor.RestoreChildWorldPoses(childPoses);
        }
        GreyPrimitiveEditor.RebuildPrimitiveAndDependents(ledge);
        EditorUtility.SetDirty(ledge);
        EditorUtility.SetDirty(source);
        Undo.CollapseUndoOperations(group);
    }

    // ─── Hierarchy ──────────────────────────────────────────────

    /// <summary>
    /// Parent for a new ledge of <paramref name="source"/>: the plain folder that holds only the
    /// source and its ledges. Creates the folder in the source's place and moves the source into
    /// it when there is none yet.
    /// </summary>
    static Transform LedgeGroupParent(Greyroad source, string label)
    {
        Transform parent = source.transform.parent;
        // A road inside a prefab instance cannot be reparented, and a prefab's root cannot get a
        // sibling: their ledges go beside or under them.
        if (PrefabUtility.IsPartOfPrefabInstance(source.gameObject)) return parent;
        var stage = UnityEditor.SceneManagement.PrefabStageUtility.GetPrefabStage(source.gameObject);
        if (stage != null && stage.prefabContentsRoot == source.gameObject) return source.transform;
        // A road that is an input of a Boolean Result or compound stays a direct child of it.
        if (parent != null && parent.TryGetComponent<GreyPrimitive>(out _)) return parent;
        if (IsLedgeGroupFolder(parent, source)) return parent;

        var go = new GameObject("Linked Greyroads");
        SceneManager.MoveGameObjectToScene(go, source.gameObject.scene);
        go.transform.SetParent(parent, false);
        go.transform.SetSiblingIndex(source.transform.GetSiblingIndex());
        go.layer = source.gameObject.layer;
        Undo.RegisterCreatedObjectUndo(go, label);
        Undo.SetTransformParent(source.transform, go.transform, label);
        return go.transform;
    }

    /// <summary>
    /// True when <paramref name="folder"/> is the folder of a road and its ledges (see the overload with a
    /// source), with at least one ledge in it.
    /// </summary>
    internal static bool IsLedgeGroupFolder(Transform folder)
    {
        foreach (Transform child in folder)
            if (child.TryGetComponent<Greyroad>(out var road) && road.IsLedge)
                return IsLedgeGroupFolder(folder, road.LedgeSource);
        return false;
    }

    /// <summary>
    /// True when <paramref name="folder"/> is a component-less object whose children are exactly the
    /// source, ledges of it, and Boolean Results (a result takes the place of the road it was made from).
    /// </summary>
    static bool IsLedgeGroupFolder(Transform folder, Greyroad source)
    {
        // A scene-root road has no parent, so no folder.
        if (folder == null || PrefabUtility.IsPartOfAnyPrefab(folder.gameObject)) return false;
        var components = folder.GetComponents<Component>();
        if (components.Length != 1) return false;
        foreach (Transform child in folder)
        {
            if (child.TryGetComponent<GreyBooleanResult>(out _)) continue;
            if (!child.TryGetComponent<Greyroad>(out var road)) return false;
            if (road != source && road.LedgeSource != source) return false;
        }
        return true;
    }

    // ─── Draw ───────────────────────────────────────────────────

    /// <summary>Draws a ledge's outline and handles from the world frames in s_ldFrames.</summary>
    static void DrawLedge(Greyroad ledge, LedgeHover hover, bool creating = false)
    {
        var frames = s_ldFrames;
        if (frames.Count < 2) return; // source has no path to follow

        int selectedEdges = 0;
        foreach (var element in s_subSelection)
            if (element.kind == SubKind.LedgeEdge && ReferenceEquals(element.target, ledge)) selectedEdges |= 1 << element.index;
        int hoverEdge = hover.kind == LdHoverKind.Edge ? hover.edge : -1;

        var previousZ = Handles.zTest;
        Handles.zTest = UnityEngine.Rendering.CompareFunction.Always;
        for (int edge = 0; edge < 12; edge++)
        {
            bool selected = !creating && (selectedEdges & (1 << edge)) != 0;
            bool hot = !creating && edge == hoverEdge;
            Handles.color = creating ? GPEditShared.Create
                : selected ? GPEditShared.Selected
                : hot ? GPEditShared.OutlineHover : GPEditShared.Outline;
            int[] corners = GPEditShared.EdgeCornerIndices[edge];
            DrawLedgeEdgeLine(frames, corners[0], corners[1], selected ? 5f : hot ? 4f : 2f);
        }
        Handles.zTest = previousZ;
        if (creating) return;

        // RMB on the top line or an edge along the length splits the ledge there.
        if (hover.kind == LdHoverKind.Body || (hover.kind == LdHoverKind.Edge && s_ldDrag == LdDrag.None && IsLongLedgeEdge(hover.edge)))
            GPEditShared.DrawDot(hover.point, GPEditShared.NewVertex, 0.06f);
        if (hover.kind == LdHoverKind.Edge || hover.kind == LdHoverKind.Vertex)
        {
            bool localSpace = Tools.pivotRotation == PivotRotation.Local;
            if (s_ldDrag == LdDrag.Edge && ledge == s_ldTarget)
                s_ldCoordinates.Draw(s_ldCoordinates.anchor + s_ldCoordinates.delta);
            else if (hover.kind == LdHoverKind.Edge)
                DrawCoordinates(hover.point, LedgeEdgeCoordinates(frames, hover.edge, hover.frame, localSpace));
            else
                DrawCoordinates(hover.point, LedgeVertexCoordinates(frames, hover.corner, localSpace));
        }

        // Corner handles: small, so they do not crowd the face handles.
        int selectedCorners = 0;
        foreach (var element in s_subSelection)
            if (element.kind == SubKind.LedgeVertex && ReferenceEquals(element.target, ledge)) selectedCorners |= 1 << element.index;
        int hoverCorner = hover.kind == LdHoverKind.Vertex ? hover.corner : -1;
        for (int corner = 0; corner < Greyroad.CornerCount; corner++)
        {
            bool selected = (selectedCorners & (1 << corner)) != 0, hot = corner == hoverCorner;
            Color color = selected ? GPEditShared.Selected : hot ? GPEditShared.HandleHover : GPEditShared.Vertex;
            GPEditShared.DrawDot(LedgeCorner(frames, corner), color, selected ? 0.06f : hot ? 0.05f : 0.03f);
        }
        // A face handle moves along the face's normal; an end handle slides along the road, along the end's normal.
        // Ctrl on the top or bottom handle (fixed at the press during a drag) tilts the ledge: the handle swings
        // in toward and out from the road.
        if (hover.kind == LdHoverKind.Face || hover.kind == LdHoverKind.End)
        {
            Vector3 handle = LedgeFacePoint(frames, hover.face, out Vector3 normal);
            bool dragged = s_ldDrag == LdDrag.Face && ledge == s_ldTarget;
            bool tilt = hover.kind == LdHoverKind.Face
                && (hover.face == Greyroad.FaceTop || hover.face == Greyroad.FaceBottom)
                && (dragged ? s_ldTilting : Event.current.control);
            if (tilt)
            {
                Vector3 outward = LedgeMidFrame(frames).halfRight.normalized * ledge.LedgeSide;
                DrawCoordinates(handle, outward, -outward, -1);
            }
            else DrawCoordinates(handle, normal, Vector3.zero, -1);
        }

        for (int face = 0; face < 6; face++)
        {
            bool hot = (hover.kind == LdHoverKind.End || hover.kind == LdHoverKind.Face) && hover.face == face;
            bool selected = IsSubSelected(ledge, SubKind.LedgeFace, face);
            Color color = selected ? GPEditShared.Selected
                : hot ? GPEditShared.HandleHover
                : ledge.ActiveFaces[face] ? GPEditShared.HandleActive : GPEditShared.HandleInactive;
            float size = face >= Greyroad.FaceStartCap ? 0.07f : 0.05f;
            GPEditShared.DrawDot(LedgeFacePoint(frames, face, out _), color, selected ? size * 1.6f : hot ? size * 1.2f : size);
        }
    }

    /// <summary>Faint lines along both top edges of a normal road, marking where an RMB drag creates a ledge.</summary>
    static void DrawRoadEdgeHints(List<Greyroad.PathFrame> frames)
    {
        if (frames.Count < 2) return; // road has no path
        if (s_ldLine.Length < frames.Count) s_ldLine = new Vector3[frames.Count * 2];
        var previousZ = Handles.zTest;
        Handles.zTest = UnityEngine.Rendering.CompareFunction.Always;
        Handles.color = GPEditShared.CreateEdge;
        for (int side = -1; side <= 1; side += 2)
        {
            for (int i = 0; i < frames.Count; i++) s_ldLine[i] = PathPoint(frames[i], side);
            Handles.DrawAAPolyLine(1.5f, frames.Count, s_ldLine);
        }
        Handles.zTest = previousZ;
    }

    /// <summary>Draws the ledge edge between two corners: along the length when they differ only in the end bit, else straight across an end.</summary>
    static void DrawLedgeEdgeLine(List<Greyroad.PathFrame> frames, int cornerA, int cornerB, float width)
    {
        if ((cornerA ^ cornerB) == 4)
        {
            EnsureLineCapacity(frames.Count);
            for (int i = 0; i < frames.Count; i++) s_ldLine[i] = SectionCorner(frames[i], cornerA);
            Handles.DrawAAPolyLine(width, frames.Count, s_ldLine);
        }
        else Handles.DrawLine(LedgeCorner(frames, cornerA), LedgeCorner(frames, cornerB), width);
    }

    /// <summary>Marks the edge a symmetric edge drag moves along with the lead. Expects s_ldFrames to hold the lead ledge's frames.</summary>
    static void DrawLedgeSymmetryHighlight()
    {
        if (!s_ldCoordinates.symmetric || s_ldDragEdges.Count == 0) return;
        int mirrorAxes = s_ldDragEdges[0].mirrorAxes;
        if (mirrorAxes == 0) return; // partner not picked yet
        if (s_ldVertexDrag)
        {
            GPEditShared.DrawDot(LedgeCorner(s_ldFrames, s_ldEdge ^ mirrorAxes), GPEditShared.HandleHover, 0.055f);
            return;
        }
        int[] corners = GPEditShared.EdgeCornerIndices[s_ldEdge];
        var previousZ = Handles.zTest;
        Handles.zTest = UnityEngine.Rendering.CompareFunction.Always;
        Handles.color = GPEditShared.OutlineHover;
        DrawLedgeEdgeLine(s_ldFrames, corners[0] ^ mirrorAxes, corners[1] ^ mirrorAxes, 4f);
        Handles.zTest = previousZ;
    }
}
#endif

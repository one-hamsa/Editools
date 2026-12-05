using System.Collections.Generic;
using UnityEngine;

/// <summary>How a triangle of a curved Boolean input takes part in the bake.</summary>
enum CsgSourceKind
{
    Visible,
    Hidden,      // part of the solid, never rendered (a face the input hides)
    InternalCap, // closes the part of the input that takes part in the CSG; not a surface of the input
    CellFace,    // closes one cell of an input given in cells (see CsgSourcePatch.cell); not a surface of the input
}

/// <summary>
/// One piece of a curved Boolean input (a Greyroad or a Greypipe) with the vertex data its surface is
/// rendered with. A curved surface has no single frame to rebuild it in, as a box face has. A quad is the
/// bilinear patch p0 (0, 0), p1 (1, 0), p2 (1, 1), p3 (0, 1), which the CSG sees as the triangles (p0, p1, p2)
/// and (p0, p2, p3). Quads with the same <see cref="strip"/> are joined edge to edge along their first
/// axis (p1-p2 of one is p0-p3 of the next) and are rebuilt together after the cut: their fragments are
/// merged and meshed as one grid. A triangle (p0, p1, p2) is rendered as it is, unless it is
/// <see cref="flat"/> and the cut reached its face.
/// </summary>
struct CsgSourcePatch
{
    public Vector3 p0, p1, p2, p3;
    public Vector3 n0, n1, n2, n3;
    public Vector2 uv0, uv1, uv2, uv3;
    // uv0..uv3 are UVs of the input's own surface. A cut face made by an Operator takes them only when set.
    public bool hasUv;
    public bool quad;
    // Triangle: one of the triangles of a flat face (all those with its surface id), which is rebuilt as
    // one planar surface when the cut reaches it.
    public bool flat;
    public int strip;      // quad: id of the strip it belongs to
    public int stripIndex; // quad: its place in the strip, from 0
    public int cellsA, cellsB; // quad: grid cells an uncut quad is rendered with, along p0-p1 and along p0-p3
    public int surface;    // pieces with the same value form one smooth surface of the input
    public CsgSourceKind kind;
    // Pieces with the same value form one closed solid that is cut on its own; 0 for an input that is one
    // solid. An input in cells closes each of them with CellFace pieces, which a bake that cuts the input
    // as one solid leaves out.
    public int cell;
    public int otherCell;  // CellFace: the cell on the other side of the face
}

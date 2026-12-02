using System.Runtime.CompilerServices;

// The geometry core of the grey primitives: CSG, face outline remesh, polygon clipping, spline math.
// It knows only engine math types, so it also compiles outside Unity (see Tests~/Geometry).
[assembly: InternalsVisibleTo("Editools")]

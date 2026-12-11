using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Bibui.Stdlib;

namespace Bibui.Core.Draw;

// Path geometry (#164): a path and a stroke become polygons, with no pixels.
// Both renderers draw paths from it (the GL renderer fans and covers the
// polygons, the managed renderer fills them), and neither depends on the other.
//
// The data is a stream of points (PathPoint) on an arena the caller owns. A
// contour is a run of points from one flagged Start to the next; its Start
// point says whether it is closed. The stages are functions from one stream
// to another, each pushing its result on the arena it is given:
//
//   PolylinesFromPath     a path's verbs, curves flattened to a tolerance
//   DashesFromPolyline    one polyline's dashes, as open polylines
//   OutlineFromPolyline   one polyline stroked: closed polygons, non-zero
//
// and PolygonsFromPath runs them for a path drawn with a paint's stroke, the
// one function the renderers call. Everything is in the path's local px; the
// caller gives the scale from local to device px, which sets the tolerance in
// local px and the width of a hairline.

/// <summary>What a <see cref="PathPoint"/> is in its stream. The zero value is a point that continues its contour with a corner.</summary>
[Flags]
public enum PathPointFlags : byte
{
    None = 0,
    /// <summary>The first point of a contour.</summary>
    Start = 1,
    /// <summary>On a Start point: the contour is closed, its last point joined to its first.</summary>
    Closed = 2,
    /// <summary>A point inside a flattened curve: a stroke turns here smoothly (a round join), whatever the paint's join.</summary>
    Smooth = 4,
}

/// <summary>A point of a polyline or polygon stream, in local px, and what it is in its contour.</summary>
public struct PathPoint
{
    public Vector2 P;
    public PathPointFlags Flags;
}

/// <summary>How a fill's contours enclose. A stroke's outline is filled non-zero.</summary>
public enum PathFillRule : byte { NonZero, EvenOdd }

/// <summary>
/// How a path is stroked, in local px; the zero value is a fill. A width of 0
/// is a hairline: a device pixel wide (<see cref="PathGeometry.PolygonsFromPath"/>).
/// </summary>
public struct PathStroke
{
    public PaintStyle Style;        // Fill (0), Stroke, or StrokeAndFill
    public float Width;
    public StrokeCap Cap;
    public StrokeJoin Join;
    public bool Dashed;             // only a Stroke is dashed
    public DashPattern Dash;
}

/// <summary>
/// A path as the draw list carries it: a kept <see cref="VectorPath"/> (its
/// verbs, args and added paths), or else a payload's verbs and args.
/// </summary>
public ref struct PathSource
{
    public VectorPath? Kept;
    public ReadOnlySpan<PathVerb> Verbs;
    public ReadOnlySpan<float> Args;
}

/// <summary>
/// What <see cref="PathGeometry.PolygonsFromPath"/> pushed: <see cref="Count"/>
/// points, closed polygons, to fill by <see cref="Rule"/> with the paint's
/// colour times <see cref="Coverage"/> (less than 1 for a stroke thinner than
/// a device pixel), within the bounds (local px). The zero value is nothing
/// to draw.
/// </summary>
public struct PathPolygons
{
    public int Count;
    public PathFillRule Rule;
    public float Coverage;
    public float X0, Y0, X1, Y1;
}

/// <summary>Path geometry: a path and a stroke as polygons (see the file's header).</summary>
public static class PathGeometry
{
    /// <summary>A miter longer than this many half widths is a bevel, as Skia's default limit.</summary>
    public const float MiterLimit = 4f;

    /// <summary>How deep added paths nest before a path is refused (C6: it draws nothing).</summary>
    public const int MaxDepth = 16;

    // A pattern of more dashes than this on one contour is drawn solid, as Skia refuses one.
    private const float MaxDashes = 1_000_000f;

    // ── What goes in ─────────────────────────────────────────────────────────

    /// <summary>
    /// The stroke of an op's paint: the zero stroke (a fill) for a fill, its
    /// dash only when it is a plain stroke that the op dashes.
    /// </summary>
    public static PathStroke StrokeFromPaint(in PaintSpec paint, bool dashed, DashPattern dash)
    {
        if (paint.Style == PaintStyle.Fill) return default;
        bool dashes = dashed && paint.Style == PaintStyle.Stroke;
        return new PathStroke
        {
            Style = paint.Style, Width = paint.StrokeWidth, Cap = paint.StrokeCap, Join = paint.StrokeJoin,
            Dashed = dashes, Dash = dashes ? dash : default,
        };
    }

    /// <summary>The verbs <see cref="RoundRectPath"/> writes at most.</summary>
    public const int RoundRectVerbs = 10;

    /// <summary>The args <see cref="RoundRectPath"/> writes at most.</summary>
    public const int RoundRectArgs = 38;

    /// <summary>
    /// The outline of a <paramref name="w"/> × <paramref name="h"/> rect from
    /// (0, 0), its corners rounded by (<paramref name="rx"/>, <paramref name="ry"/>)
    /// (no larger than half its sides, scaled down together as Skia's rounded
    /// rect scales them), as a closed path written into
    /// <paramref name="verbs"/> and <paramref name="args"/>: clockwise from its
    /// top-left, each corner a quarter of its ellipse. A dashed border is this
    /// path stroked, moved to its rect by a translation. Returns how many verbs
    /// and args it wrote.
    /// </summary>
    public static (int Verbs, int Args) RoundRectPath(float w, float h, float rx, float ry, Span<PathVerb> verbs, Span<float> args)
    {
        if (!(rx > 0f && ry > 0f)) rx = ry = 0f;
        else
        {
            float f = MathF.Min(1f, MathF.Min(w * 0.5f / rx, h * 0.5f / ry));
            (rx, ry) = (rx * f, ry * f);
        }
        int v = 0, a = 0;
        if (rx > 0f)
        {
            Verb(verbs, ref v, args, ref a, PathVerb.Move, rx, 0f);
            Verb(verbs, ref v, args, ref a, PathVerb.Line, w - rx, 0f);
            Corner(verbs, ref v, args, ref a, rx, ry, w, ry);
            Verb(verbs, ref v, args, ref a, PathVerb.Line, w, h - ry);
            Corner(verbs, ref v, args, ref a, rx, ry, w - rx, h);
            Verb(verbs, ref v, args, ref a, PathVerb.Line, rx, h);
            Corner(verbs, ref v, args, ref a, rx, ry, 0f, h - ry);
            Verb(verbs, ref v, args, ref a, PathVerb.Line, 0f, ry);
            Corner(verbs, ref v, args, ref a, rx, ry, rx, 0f);
        }
        else
        {
            Verb(verbs, ref v, args, ref a, PathVerb.Move, 0f, 0f);
            Verb(verbs, ref v, args, ref a, PathVerb.Line, w, 0f);
            Verb(verbs, ref v, args, ref a, PathVerb.Line, w, h);
            Verb(verbs, ref v, args, ref a, PathVerb.Line, 0f, h);
        }
        verbs[v++] = PathVerb.Close;
        return (v, a);

        static void Verb(Span<PathVerb> verbs, ref int v, Span<float> args, ref int a, PathVerb verb, float x, float y)
        {
            verbs[v++] = verb;
            (args[a], args[a + 1]) = (x, y);
            a += 2;
        }

        // A clockwise quarter of the corner's ellipse, to (x, y): an SVG arc, small, sweeping.
        static void Corner(Span<PathVerb> verbs, ref int v, Span<float> args, ref int a, float rx, float ry, float x, float y)
        {
            verbs[v++] = PathVerb.Arc;
            (args[a], args[a + 1], args[a + 2], args[a + 3], args[a + 4], args[a + 5], args[a + 6]) = (rx, ry, 0f, 0f, 1f, x, y);
            a += 7;
        }
    }

    // ── The whole path ───────────────────────────────────────────────────────

    /// <summary>
    /// <paramref name="path"/> filled by <paramref name="rule"/> or stroked by
    /// <paramref name="stroke"/>, as closed polygons pushed on
    /// <paramref name="into"/> (an arena of <see cref="PathPoint"/>s; its
    /// work is on the other scratch arena when it is one). Curves are flattened to within
    /// <paramref name="tolerance"/> device px at <paramref name="scale"/>
    /// device px a local px; a stroke is dashed, then outlined, its outline
    /// filled non-zero.
    ///
    /// <para><b>Hairlines</b> (#164: the GL renderer's placement is the rule).
    /// A stroke whose width maps to a device pixel or less (a width of 0
    /// included) is outlined a device pixel wide, centred on the path, with
    /// <see cref="PathPolygons.Coverage"/> its width's share of that pixel (1
    /// for 0). Filled, each pixel gets the exact share of the one-pixel band
    /// it holds, wherever the band lies: a horizontal hairline at y + 0.5
    /// covers row y; at y + 0 half of rows y − 1 and y; at y + 0.25 a quarter
    /// and three quarters; at y + 0.75 three quarters and a quarter.</para>
    ///
    /// <para>Why this placement: (1) a hairline is then the limit of a stroke,
    /// the same band a stroke one device pixel wide is and a fill one pixel
    /// high is, so 0.9, 1 and 1.1 px look alike and a 1 px border lines up
    /// with the fill beside it; (2) the ink is conserved: every pixel's share
    /// is the area it holds, so a line carries one pixel of ink per pixel of
    /// length at any offset and any angle, moves smoothly as it is animated
    /// and is as heavy wherever it lies; (3) it needs no snapping or
    /// rounding to a grid, so it is one rule for both renderers and any
    /// scale. Skia's hairline (which the managed canvas copied) spreads one
    /// pixel of ink over each step of the line's major axis instead, which
    /// agrees on the axes but makes a diagonal lighter by up to a
    /// third.</para>
    ///
    /// <para>The zero result, with nothing pushed, for a path with a
    /// non-finite number, verbs past its args, added paths nested past
    /// <see cref="MaxDepth"/>, no segment, a non-finite or negative width, or
    /// a scale that is not a positive number (C6: checked here, once).</para>
    /// </summary>
    public static PathPolygons PolygonsFromPath(in PathSource path, PathFillRule rule, in PathStroke stroke, float scale, float tolerance, Arena into)
    {
        if (!(scale > 0f) || !float.IsFinite(scale) || !(tolerance > 0f)) return default;
        var style = stroke.Style;
        float width = stroke.Width;
        if (style == PaintStyle.StrokeAndFill && !(width > 0f)) style = PaintStyle.Fill;   // no stroke to add: the fill
        float coverage = 1f;
        if (style != PaintStyle.Fill)
        {
            if (!(width >= 0f) || !float.IsFinite(width)) return default;
            if (style == PaintStyle.Stroke && width * scale <= 1f)
            {
                if (width > 0f) coverage = width * scale;
                width = 1f / scale;
            }
        }
        float local = tolerance / scale;

        using var scratch = Scratch.Begin(into);
        var work = scratch.Arena;
        nuint linesAt = work.Pos;
        int lines = PolylinesFromPath(path, local, work);
        if (lines <= 0) return default;
        var polylines = Points(work, linesAt, lines);
        nuint outAt = into.Pos;

        if (style == PaintStyle.Fill)
        {
            // A fill: each closed polyline is its polygon (an open one is closed by the fill).
            var to = into.Push<PathPoint>(polylines.Length);
            for (int i = 0; i < polylines.Length; i++)
                to[i] = new PathPoint { P = polylines[i].P, Flags = polylines[i].Flags & PathPointFlags.Start };
        }
        else
        {
            if (style == PaintStyle.StrokeAndFill)
            {
                // The fill, oriented as the stroke's outline is (positive area), so
                // that the two add under non-zero rather than cancel: the whole
                // path is reversed when its first contour runs the other way, as
                // Skia orients a stroke and fill.
                bool reverse = SignedArea(Contour(polylines, 0)) < 0f;
                for (int at = 0; at < polylines.Length;)
                {
                    var c = Contour(polylines, at);
                    var to = into.Push<PathPoint>(c.Length);
                    for (int i = 0; i < c.Length; i++) to[i].P = c[reverse ? (c.Length - i) % c.Length : i].P;
                    to[0].Flags = PathPointFlags.Start;
                    at += c.Length;
                }
            }
            for (int at = 0; at < polylines.Length;)
            {
                var c = Contour(polylines, at);
                at += c.Length;
                if (!stroke.Dashed || style != PaintStyle.Stroke)
                {
                    OutlineFromPolyline(c, width, stroke.Cap, stroke.Join, local, into);
                    continue;
                }
                nuint dashesAt = work.Pos;
                int dashes = DashesFromPolyline(c, stroke.Dash, work);
                if (dashes < 0) OutlineFromPolyline(c, width, stroke.Cap, stroke.Join, local, into);   // not a pattern: solid
                else
                {
                    var pieces = Points(work, dashesAt, dashes);
                    for (int d = 0; d < pieces.Length;)
                    {
                        var piece = Contour(pieces, d);
                        d += piece.Length;
                        OutlineFromPolyline(piece, width, stroke.Cap, stroke.Join, local, into);
                    }
                }
                work.PopTo(dashesAt);
            }
            rule = PathFillRule.NonZero;
        }

        int count = (int)((into.Pos - outAt) / (nuint)Unsafe.SizeOf<PathPoint>());
        if (count == 0) return default;
        var result = new PathPolygons { Count = count, Rule = rule, Coverage = coverage, X0 = float.MaxValue, Y0 = float.MaxValue, X1 = float.MinValue, Y1 = float.MinValue };
        foreach (ref readonly var p in Points(into, outAt, count))
        {
            result.X0 = MathF.Min(result.X0, p.P.X);
            result.Y0 = MathF.Min(result.Y0, p.P.Y);
            result.X1 = MathF.Max(result.X1, p.P.X);
            result.Y1 = MathF.Max(result.Y1, p.P.Y);
        }
        if (!float.IsFinite(result.X0 + result.Y0 + result.X1 + result.Y1))
        {
            into.PopTo(outAt);
            return default;
        }
        return result;
    }

    /// <summary>The <paramref name="count"/> points pushed on <paramref name="a"/> from <paramref name="at"/>, a position read from its Pos.</summary>
    public static Span<PathPoint> Points(Arena a, nuint at, int count) =>
        MemoryMarshal.Cast<byte, PathPoint>(a.Span(a.BytesSince(at)))[..count];

    /// <summary>The contour that starts at <paramref name="at"/> of a stream: up to the next Start point, or the stream's end.</summary>
    public static Span<PathPoint> Contour(Span<PathPoint> stream, int at)
    {
        int end = at + 1;
        while (end < stream.Length && (stream[end].Flags & PathPointFlags.Start) == 0) end++;
        return stream[at..end];
    }

    // Twice nothing: the shoelace sum of a contour, closed; positive when it
    // turns as a stroke's outline does.
    private static float SignedArea(ReadOnlySpan<PathPoint> c)
    {
        float sum = 0f;
        for (int i = 0; i < c.Length; i++)
        {
            Vector2 a = c[i].P, b = c[(i + 1) % c.Length].P;
            sum += a.X * b.Y - b.X * a.Y;
        }
        return sum;
    }

    // ── Flattening ───────────────────────────────────────────────────────────

    // Where flattening is: the stream so far (from Base on the arena), the
    // contour being built, and the pen.
    private struct Pen
    {
        public nuint Base;          // the stream's first byte on the arena
        public int Count;           // points in the stream
        public int ContourStart;    // the index of the contour's Start point; -1 with none open
        public bool HasSegment;     // the open contour has a drawing verb
        public bool NeedsMove;      // after a close: a drawing verb starts at the last contour's start
        public Vector2 Current;
        public Vector2 LastMove;
    }

    /// <summary>
    /// <paramref name="path"/>'s contours as polylines pushed on
    /// <paramref name="into"/>, curves flattened to within
    /// <paramref name="tolerance"/> local px; returns how many points. A
    /// contour of one point is a drawing verb of no length (a dot, if its
    /// stroke has caps); a lone move draws nothing and is left out. -1, with
    /// nothing pushed, for a path that draws nothing by C6 (a non-finite
    /// number, verbs past its args, added paths nested too deep); 0 for one
    /// with no segment.
    /// </summary>
    public static int PolylinesFromPath(in PathSource path, float tolerance, Arena into)
    {
        var pen = new Pen { Base = into.Pos, ContourStart = -1 };
        bool ok = path.Kept is { } kept
            ? Flatten(kept.Verbs, kept.Args, kept, Matrix3x2.Identity, tolerance, into, ref pen, 0)
            : Flatten(path.Verbs, path.Args, null, Matrix3x2.Identity, tolerance, into, ref pen, 0);
        if (ok) EndContour(into, ref pen);
        if (!ok)
        {
            into.PopTo(pen.Base);
            return -1;
        }
        return pen.Count;
    }

    // The verbs flattened under m (an added path's transform, composed), on
    // into. False for a non-finite number, verbs past the args, an added
    // path without its owner, or nesting past MaxDepth.
    private static bool Flatten(ReadOnlySpan<PathVerb> verbs, ReadOnlySpan<float> a, VectorPath? owner, in Matrix3x2 m, float tolerance, Arena into, ref Pen pen, int depth)
    {
        if (depth > MaxDepth) return false;
        int need = 0;
        foreach (var verb in verbs) need += VectorPath.ArgCount(verb);
        if (need > a.Length) return false;
        foreach (float v in a[..need])
            if (!float.IsFinite(v)) return false;
        // The tolerance in this path's own units: an added path is flattened before its transform.
        float own = tolerance / MathF.Max(1e-12f, MaxScale(m));
        int at = 0, added = 0;
        foreach (var verb in verbs)
        {
            switch (verb)
            {
                case PathVerb.Move:
                    MoveTo(into, ref pen, Vector2.Transform(new Vector2(a[at], a[at + 1]), m));
                    break;
                case PathVerb.Line:
                    Begin(into, ref pen);
                    LineTo(into, ref pen, Vector2.Transform(new Vector2(a[at], a[at + 1]), m), smooth: false);
                    break;
                case PathVerb.Quad:
                {
                    Begin(into, ref pen);
                    Vector2 p0 = pen.Current, p1 = Vector2.Transform(new Vector2(a[at], a[at + 1]), m), p2 = Vector2.Transform(new Vector2(a[at + 2], a[at + 3]), m);
                    // Uniform steps: the chord error of n of them is |p0 − 2p1 + p2| / (4n²).
                    float dd = (p0 - 2 * p1 + p2).Length();
                    int n = Math.Clamp((int)MathF.Ceiling(MathF.Sqrt(dd / (4 * tolerance))), 1, 256);
                    for (int i = 1; i < n; i++)
                    {
                        float u = (float)i / n, w = 1 - u;
                        LineTo(into, ref pen, w * w * p0 + 2 * w * u * p1 + u * u * p2, smooth: true);
                    }
                    LineTo(into, ref pen, p2, smooth: false);
                    break;
                }
                case PathVerb.Cubic:
                {
                    Begin(into, ref pen);
                    Vector2 p0 = pen.Current;
                    Vector2 p1 = Vector2.Transform(new Vector2(a[at], a[at + 1]), m);
                    Vector2 p2 = Vector2.Transform(new Vector2(a[at + 2], a[at + 3]), m);
                    Vector2 p3 = Vector2.Transform(new Vector2(a[at + 4], a[at + 5]), m);
                    // |B''| ≤ 6·max(|p0−2p1+p2|, |p1−2p2+p3|), so the chord error is ≤ 3M/(4n²).
                    float most = MathF.Max((p0 - 2 * p1 + p2).Length(), (p1 - 2 * p2 + p3).Length());
                    int n = Math.Clamp((int)MathF.Ceiling(MathF.Sqrt(3 * most / (4 * tolerance))), 1, 512);
                    for (int i = 1; i < n; i++)
                    {
                        float u = (float)i / n, w = 1 - u;
                        LineTo(into, ref pen, w * w * w * p0 + 3 * w * w * u * p1 + 3 * w * u * u * p2 + u * u * u * p3, smooth: true);
                    }
                    LineTo(into, ref pen, p3, smooth: false);
                    break;
                }
                case PathVerb.Arc:
                    Begin(into, ref pen);
                    SvgArc(into, ref pen, m, own, a[at], a[at + 1], a[at + 2], a[at + 3] != 0f, a[at + 4] != 0f, a[at + 5], a[at + 6]);
                    break;
                case PathVerb.AddArc:
                    OvalArc(into, ref pen, m, own, a[at], a[at + 1], a[at + 2], a[at + 3], a[at + 4], a[at + 5]);
                    break;
                case PathVerb.Close:
                    Close(into, ref pen);
                    break;
                case PathVerb.AddPath:
                {
                    if (owner is null) return false;
                    var (source, transform) = owner.Added(added++);
                    if (!Flatten(source.Verbs, source.Args, source, transform * m, tolerance, into, ref pen, depth + 1)) return false;
                    break;
                }
            }
            at += VectorPath.ArgCount(verb);
        }
        return true;
    }

    // The largest length a unit vector takes under m's linear part.
    private static float MaxScale(in Matrix3x2 m) =>
        MathF.Max(MathF.Sqrt(m.M11 * m.M11 + m.M12 * m.M12), MathF.Sqrt(m.M21 * m.M21 + m.M22 * m.M22));

    private static ref PathPoint Push(Arena into, ref Pen pen)
    {
        pen.Count++;
        return ref into.Push<PathPoint>(1)[0];
    }

    private static ref PathPoint At(Arena into, in Pen pen, int i) => ref Points(into, pen.Base, pen.Count)[i];

    // A new contour at p; the open one ends first.
    private static void MoveTo(Arena into, ref Pen pen, Vector2 p)
    {
        EndContour(into, ref pen);
        pen.ContourStart = pen.Count;
        Push(into, ref pen) = new PathPoint { P = p, Flags = PathPointFlags.Start };
        (pen.Current, pen.LastMove, pen.NeedsMove, pen.HasSegment) = (p, p, false, false);
    }

    // A drawing verb with no contour open starts one where the pen is: at the
    // path's start, or after a close at the last contour's start.
    private static void Begin(Arena into, ref Pen pen)
    {
        if (pen.ContourStart >= 0 && !pen.NeedsMove) return;
        MoveTo(into, ref pen, pen.NeedsMove ? pen.LastMove : pen.Current);
    }

    // The contour's next point; one where the pen already is adds nothing but
    // makes the contour a drawing one.
    private static void LineTo(Arena into, ref Pen pen, Vector2 p, bool smooth)
    {
        pen.HasSegment = true;
        if (p == pen.Current) return;
        Push(into, ref pen) = new PathPoint { P = p, Flags = smooth ? PathPointFlags.Smooth : PathPointFlags.None };
        pen.Current = p;
    }

    private static void Close(Arena into, ref Pen pen)
    {
        if (pen.ContourStart < 0 || pen.NeedsMove) return;
        if (pen.HasSegment) At(into, pen, pen.ContourStart).Flags |= PathPointFlags.Closed;
        EndContour(into, ref pen);
        (pen.NeedsMove, pen.Current) = (true, pen.LastMove);
    }

    // The open contour ends: a lone move is taken out; a closed one's last
    // point, back on its first, is dropped (its first is the corner there).
    private static void EndContour(Arena into, ref Pen pen)
    {
        if (pen.ContourStart < 0) return;
        int start = pen.ContourStart;
        pen.ContourStart = -1;
        if (!pen.HasSegment)
        {
            pen.Count = start;
            into.PopTo(pen.Base + (nuint)(start * Unsafe.SizeOf<PathPoint>()));
            return;
        }
        bool closed = (At(into, pen, start).Flags & PathPointFlags.Closed) != 0;
        if (closed && pen.Count - start > 1 && At(into, pen, pen.Count - 1).P == At(into, pen, start).P)
        {
            pen.Count--;
            into.PopTo(pen.Base + (nuint)(pen.Count * Unsafe.SizeOf<PathPoint>()));
        }
    }

    // Steps around an ellipse of largest radius r so that a chord is within
    // tolerance of it: 2·acos(1 − tolerance / r) radians each, a quarter turn at most.
    private static float StepAngle(float r, float tolerance) =>
        r <= tolerance ? MathF.PI / 2 : MathF.Min(MathF.PI / 2, 2f * MathF.Acos(1f - tolerance / r));

    // How much an arc's flattened points are pushed out from its centre so that
    // its chords, each spanning `step` radians, enclose the arc's area rather
    // than fall inside it: the polygon's area n·r²·sin(step)/2 made the
    // sector's n·r²·step/2. The curve is then crossed, not undercut, and a
    // filled circle keeps its area.
    private static float AreaScale(float step)
    {
        step = MathF.Abs(step);
        return step < 1e-3f ? 1f : MathF.Sqrt(step / MathF.Sin(step));
    }

    // An SVG arc from the pen to (x, y), as SVG's implementation notes (F.6.5)
    // and Skia's arcTo take it: no radius is a line; radii too small for the
    // ends are scaled up; it ends exactly on (x, y). Flattened in the path's
    // own units (tolerance there), each point then put through m.
    private static void SvgArc(Arena into, ref Pen pen, in Matrix3x2 m, float tolerance, float rx, float ry, float angle, bool largeArc, bool sweep, float x, float y)
    {
        Matrix3x2.Invert(m, out var inverse);
        Vector2 end = new(x, y), endDevice = Vector2.Transform(end, m);
        Vector2 start = Vector2.Transform(pen.Current, inverse);
        if (rx == 0f || ry == 0f || start == end || !float.IsFinite(start.X + start.Y))
        {
            LineTo(into, ref pen, endDevice, smooth: false);
            return;
        }
        rx = MathF.Abs(rx);
        ry = MathF.Abs(ry);
        float phi = angle * (MathF.PI / 180f);
        float cos = MathF.Cos(phi), sin = MathF.Sin(phi);
        var mid = (start - end) * 0.5f;
        var p = new Vector2(cos * mid.X + sin * mid.Y, -sin * mid.X + cos * mid.Y);
        float lambda = p.X * p.X / (rx * rx) + p.Y * p.Y / (ry * ry);
        if (lambda > 1f)
        {
            float s = MathF.Sqrt(lambda);
            (rx, ry) = (rx * s, ry * s);
        }
        float num = rx * rx * ry * ry - rx * rx * p.Y * p.Y - ry * ry * p.X * p.X;
        float den = rx * rx * p.Y * p.Y + ry * ry * p.X * p.X;
        float k = den > 0f ? MathF.Sqrt(MathF.Max(0f, num / den)) : 0f;
        if (largeArc == sweep) k = -k;
        var cp = new Vector2(k * rx * p.Y / ry, -k * ry * p.X / rx);
        var centre = new Vector2(cos * cp.X - sin * cp.Y, sin * cp.X + cos * cp.Y) + (start + end) * 0.5f;
        float theta1 = MathF.Atan2((p.Y - cp.Y) / ry, (p.X - cp.X) / rx);
        float theta2 = MathF.Atan2((-p.Y - cp.Y) / ry, (-p.X - cp.X) / rx);
        float delta = theta2 - theta1;
        if (sweep && delta < 0f) delta += 2 * MathF.PI;
        else if (!sweep && delta > 0f) delta -= 2 * MathF.PI;
        if (MathF.Abs(delta) < 1e-6f)
        {
            LineTo(into, ref pen, endDevice, smooth: false);
            return;
        }
        int n = Math.Clamp((int)MathF.Ceiling(MathF.Abs(delta) / StepAngle(MathF.Max(rx, ry), tolerance)), 1, 4096);
        float grow = AreaScale(delta / n);
        for (int i = 1; i < n; i++)
        {
            float t = theta1 + delta * i / n;
            float ex = grow * rx * MathF.Cos(t), ey = grow * ry * MathF.Sin(t);
            var q = new Vector2(cos * ex - sin * ey, sin * ex + cos * ey) + centre;
            LineTo(into, ref pen, Vector2.Transform(q, m), smooth: true);
        }
        LineTo(into, ref pen, endDevice, smooth: false);
    }

    // An arc of the oval in (left, top, right, bottom), from start sweeping by
    // sweep degrees, clockwise from 3 o'clock on screen, as a new contour; a
    // sweep of a whole turn or more is the closed oval. An empty oval or no
    // sweep draws nothing.
    private static void OvalArc(Arena into, ref Pen pen, in Matrix3x2 m, float tolerance, float left, float top, float right, float bottom, float startDegrees, float sweepDegrees)
    {
        float rx = MathF.Abs(right - left) * 0.5f, ry = MathF.Abs(bottom - top) * 0.5f;
        if (rx == 0f && ry == 0f || sweepDegrees == 0f) return;
        var centre = new Vector2((left + right) * 0.5f, (top + bottom) * 0.5f);
        bool whole = MathF.Abs(sweepDegrees) >= 360f;
        float t0 = startDegrees * (MathF.PI / 180f);
        float delta = whole ? MathF.CopySign(2 * MathF.PI, sweepDegrees) : sweepDegrees * (MathF.PI / 180f);
        int n = Math.Clamp((int)MathF.Ceiling(MathF.Abs(delta) / StepAngle(MathF.Max(rx, ry), tolerance)), 1, 4096);
        // A whole oval's points are all on the grown ellipse; an arc's ends stay on its own.
        float grow = AreaScale(delta / n), g0 = whole ? grow : 1f;
        MoveTo(into, ref pen, Vector2.Transform(centre + new Vector2(g0 * rx * MathF.Cos(t0), g0 * ry * MathF.Sin(t0)), m));
        int last = whole ? n - 1 : n;
        for (int i = 1; i <= last; i++)
        {
            float t = t0 + delta * i / n, g = i < n ? grow : 1f;
            LineTo(into, ref pen, Vector2.Transform(centre + new Vector2(g * rx * MathF.Cos(t), g * ry * MathF.Sin(t)), m), smooth: i < n);
        }
        pen.HasSegment = true;
        if (whole)
        {
            // Closed through its start, which is then smooth too.
            At(into, pen, pen.ContourStart).Flags |= PathPointFlags.Smooth;
            Close(into, ref pen);
        }
    }

    // ── Dashing ──────────────────────────────────────────────────────────────

    /// <summary>
    /// <paramref name="contour"/>'s dashes by <paramref name="dash"/> (on and
    /// off lengths in local px, from its phase), each an open polyline pushed
    /// on <paramref name="into"/>; returns how many points. A closed contour
    /// whose pattern is on where it starts and ends is one dash through its
    /// start, as Skia dashes it; one with no gap at all stays closed. A dash of
    /// no length is a contour of one point (a dot under round or square
    /// caps). -1, with nothing pushed, when the pattern is not one (a negative
    /// or non-finite length, nothing on and off) or would make more than a
    /// million dashes: the contour is drawn solid.
    /// </summary>
    public static int DashesFromPolyline(ReadOnlySpan<PathPoint> contour, DashPattern dash, Arena into)
    {
        float on = dash.On, off = dash.Off, period = on + off;
        if (!(on >= 0f && off >= 0f && period > 0f) || !float.IsFinite(period + dash.Phase)) return -1;
        int n = contour.Length;
        bool closed = n > 0 && (contour[0].Flags & PathPointFlags.Closed) != 0;
        int segments = closed ? n : n - 1;
        float total = 0f;
        for (int i = 0; i < segments; i++) total += Vector2.Distance(contour[i].P, contour[(i + 1) % n].P);
        if (total / period > MaxDashes) return -1;
        nuint at = into.Pos;
        int count = 0;
        float phase = dash.Phase % period;
        if (phase < 0f) phase += period;

        if (n == 1 || total == 0f)
        {
            // A dot: a dash of no length where the pattern is on.
            if (phase < on || on == 0f) into.Push<PathPoint>(1)[0] = new PathPoint { P = contour[0].P, Flags = PathPointFlags.Start };
            return phase < on || on == 0f ? 1 : 0;
        }
        if (off == 0f && closed)
        {
            // No gap: the whole contour, still closed.
            contour.CopyTo(into.Push<PathPoint>(n));
            return n;
        }

        var walk = new DashWalk { On = on, Off = off, Into = into };
        if (closed && phase < on)
        {
            // Walked from where its first dash ends, round to its start, and the
            // first dash's part before that: the dash through the start is one.
            float s0 = on - phase;
            if (s0 >= total)
            {
                contour.CopyTo(into.Push<PathPoint>(n));
                return n;
            }
            (walk.IsOn, walk.Left) = (false, off);
            Walk(contour, closed, s0, total, ref walk);
            (walk.IsOn, walk.Left) = (true, float.PositiveInfinity);
            if (!walk.Open) Begin(ref walk, contour[0].P);
            Walk(contour, closed, 0f, s0, ref walk);
        }
        else
        {
            (walk.IsOn, walk.Left) = phase < on ? (true, on - phase) : (false, period - phase);
            if (walk.IsOn) Begin(ref walk, contour[0].P);
            Walk(contour, closed, 0f, total, ref walk);
        }
        count = (int)((into.Pos - at) / (nuint)Unsafe.SizeOf<PathPoint>());
        return count;
    }

    // The dash state machine: on or off, the length left in that state, and whether a dash is open.
    private struct DashWalk
    {
        public float On, Off, Left;
        public bool IsOn, Open;
        public Vector2 Last;        // the open dash's last point
        public Arena Into;
    }

    private static void Begin(ref DashWalk w, Vector2 p)
    {
        w.Into.Push<PathPoint>(1)[0] = new PathPoint { P = p, Flags = PathPointFlags.Start };
        (w.Open, w.Last) = (true, p);
    }

    // The open dash's next point; one where it already is adds nothing.
    private static void Add(ref DashWalk w, Vector2 p, PathPointFlags flags)
    {
        if (p == w.Last) return;
        w.Into.Push<PathPoint>(1)[0] = new PathPoint { P = p, Flags = flags };
        w.Last = p;
    }

    // Walks the contour's arc length from `from` to `to` (both within one
    // round of it), switching on and off as the pattern says; a dash open at
    // `to` stays open. Points of the contour passed inside a dash are its
    // points, with their flags.
    private static void Walk(ReadOnlySpan<PathPoint> c, bool closed, float from, float to, ref DashWalk w)
    {
        int n = c.Length, segments = closed ? n : n - 1;
        float s = 0f;
        for (int i = 0; i < segments && s < to; i++)
        {
            Vector2 a = c[i].P, b = c[(i + 1) % n].P;
            float len = Vector2.Distance(a, b);
            float s1 = s + len;
            if (s1 <= from || len == 0f)
            {
                s = s1;
                continue;
            }
            float t = MathF.Max(from, s);
            float end = MathF.Min(to, s1);
            while (true)
            {
                float step = MathF.Min(w.Left, end - t);
                t += step;
                w.Left -= step;
                if (w.Left > 0f) break;   // the range is walked; the state goes on past it
                // The state ends here: a dash closes, or a gap ends and a dash opens.
                var p = Vector2.Lerp(a, b, (t - s) / len);
                if (w.IsOn)
                {
                    if (w.Open) Add(ref w, p, PathPointFlags.None);
                    w.Open = false;
                    (w.IsOn, w.Left) = (false, w.Off);
                }
                else
                {
                    Begin(ref w, p);
                    (w.IsOn, w.Left) = (true, w.On);
                }
            }
            if (w.IsOn && w.Open)
            {
                if (end == s1)
                {
                    // The segment's end, inside a dash: the contour's own point.
                    var next = c[(i + 1) % n];
                    Add(ref w, next.P, next.Flags & PathPointFlags.Smooth);
                }
                else if (end == to) Add(ref w, Vector2.Lerp(a, b, (to - s) / len), PathPointFlags.None);   // the walk stops inside the dash
            }
            s = s1;
        }
    }

    // ── Stroking ─────────────────────────────────────────────────────────────

    /// <summary>
    /// <paramref name="contour"/> stroked <paramref name="width"/> wide: its
    /// outline as closed polygons pushed on <paramref name="into"/>, to fill
    /// non-zero; returns how many points. An open polyline is one polygon,
    /// along one side, round its end cap, back along the other and round its
    /// start cap; a closed one is two, each side all round, the inner one
    /// reversed. Every part of an outline turns the same way, so where a
    /// stroke overlaps itself its winding adds and never cancels.
    ///
    /// <para>The paint's join is made where verbs meet; inside a flattened
    /// curve the outline turns round. An inner corner meets at the offset
    /// lines' crossing where it lies within both segments, and otherwise runs
    /// through the centre point (as Skia's inner join does), which non-zero
    /// fills. A contour of one point is a dot under round and square caps
    /// (a square on the axes) and nothing under butt caps.</para>
    /// </summary>
    public static int OutlineFromPolyline(ReadOnlySpan<PathPoint> contour, float width, StrokeCap cap, StrokeJoin join, float tolerance, Arena into)
    {
        nuint at = into.Pos;
        float h = width * 0.5f;
        int n = contour.Length;
        if (!(h > 0f) || n == 0) return 0;
        bool closed = (contour[0].Flags & PathPointFlags.Closed) != 0;
        var o = new Outline { Into = into, H = h, Join = join, Tolerance = tolerance };
        if (n == 1)
        {
            Dot(ref o, contour[0].P, cap);
        }
        else if (closed)
        {
            Side(ref o, contour, reverse: false, closed: true);
            Side(ref o, contour, reverse: true, closed: true);
        }
        else
        {
            Side(ref o, contour, reverse: false, closed: false);
            Cap(ref o, contour[n - 1].P, Vector2.Normalize(contour[n - 1].P - contour[n - 2].P), cap);
            o.Started = true;   // the way back is the same polygon
            Side(ref o, contour, reverse: true, closed: false);
            Cap(ref o, contour[0].P, Vector2.Normalize(contour[0].P - contour[1].P), cap);
        }
        return (int)((into.Pos - at) / (nuint)Unsafe.SizeOf<PathPoint>());
    }

    // An outline being written: where to, the half width, the join, and
    // whether the polygon being written has its first point.
    private struct Outline
    {
        public Arena Into;
        public float H;
        public StrokeJoin Join;
        public float Tolerance;
        public bool Started;
    }

    private static void Emit(ref Outline o, Vector2 p)
    {
        o.Into.Push<PathPoint>(1)[0] = new PathPoint { P = p, Flags = o.Started ? PathPointFlags.None : PathPointFlags.Start };
        o.Started = true;
    }

    // The side to the right of travel, n = (dy, −dx), of the contour walked
    // forward or backward: open, from its first point's offset to its last's;
    // closed, a polygon of its own, a join at every point.
    private static void Side(ref Outline o, ReadOnlySpan<PathPoint> c, bool reverse, bool closed)
    {
        int n = c.Length;
        if (closed) o.Started = false;
        int first = closed ? 0 : 1, last = closed ? n : n - 1;
        if (!closed)
        {
            Vector2 p0 = c[reverse ? n - 1 : 0].P, p1 = c[reverse ? n - 2 : 1].P;
            Emit(ref o, p0 + o.H * Normal(Vector2.Normalize(p1 - p0)));
        }
        for (int i = first; i < last; i++)
        {
            // Walked backward, the k-th point is the (n − 1 − k)-th.
            int at = reverse ? n - 1 - i : i;
            int before = reverse ? n - 1 - (i + n - 1) % n : (i + n - 1) % n;
            int after = reverse ? n - 1 - (i + 1) % n : (i + 1) % n;
            Vector2 v = c[at].P, a = c[before].P, b = c[after].P;
            Join(ref o, v, Vector2.Normalize(v - a), Vector2.Normalize(b - v), Vector2.Distance(v, a), Vector2.Distance(b, v),
                (c[at].Flags & PathPointFlags.Smooth) != 0);
        }
        if (!closed)
        {
            Vector2 pl = c[reverse ? 0 : n - 1].P, pb = c[reverse ? 1 : n - 2].P;
            Emit(ref o, pl + o.H * Normal(Vector2.Normalize(pl - pb)));
        }
    }

    private static Vector2 Normal(Vector2 d) => new(d.Y, -d.X);

    // The outline's turn at v, from direction d0 (a segment len0 long) to d1
    // (len1 long), on the side to the right of travel.
    private static void Join(ref Outline o, Vector2 v, Vector2 d0, Vector2 d1, float len0, float len1, bool smooth)
    {
        Vector2 n0 = Normal(d0), n1 = Normal(d1);
        float cross = d0.X * d1.Y - d0.Y * d1.X, dot = Vector2.Dot(d0, d1);
        float h = o.H;
        if (MathF.Abs(cross) < 1e-6f && dot > 0f)
        {
            Emit(ref o, v + h * n0);   // straight on
            return;
        }
        if (cross > 0f || (MathF.Abs(cross) < 1e-6f && dot < 0f))
        {
            // The outer side of the turn (a turn back is outer too). Inside a
            // flattened curve a turn the tolerance takes in one step is the
            // offset lines' crossing: as near the round join as its chord.
            var kind = smooth ? StrokeJoin.Round : o.Join;
            if (smooth && cross > 0f && MathF.Atan2(cross, dot) <= StepAngle(h, o.Tolerance))
            {
                Emit(ref o, v + h * (n0 + n1) / (1f + dot));
                return;
            }
            if (kind == StrokeJoin.Miter && (1f + dot) * 0.5f >= 1f / (MiterLimit * MiterLimit))
            {
                Emit(ref o, v + h * (n0 + n1) / (1f + dot));
                return;
            }
            Emit(ref o, v + h * n0);
            if (kind == StrokeJoin.Round)
            {
                // A turn right back is half a turn, through the direction of travel.
                float turn = MathF.Atan2(cross, dot);
                Arc(ref o, v, n0, turn > 0f ? turn : MathF.PI);
            }
            Emit(ref o, v + h * n1);
            return;
        }
        // The inner side: where the two offset lines cross, if that lies on
        // both segments; else through the centre point.
        float back = h * -cross / (1f + dot);   // tan(turn / 2) · h
        if (dot > -0.999f && back <= len0 && back <= len1)
        {
            Emit(ref o, v + h * (n0 + n1) / (1f + dot));
            return;
        }
        Emit(ref o, v + h * n0);
        Emit(ref o, v);
        Emit(ref o, v + h * n1);
    }

    // The points strictly inside an arc of radius h about v, from v + h·n
    // turning by `turn` radians (positive: towards the direction of travel).
    private static void Arc(ref Outline o, Vector2 v, Vector2 n, float turn)
    {
        int steps = Math.Clamp((int)MathF.Ceiling(turn / StepAngle(o.H, o.Tolerance)), 1, 1024);
        for (int i = 1; i < steps; i++)
        {
            float a = turn * i / steps;
            float cos = MathF.Cos(a), sin = MathF.Sin(a);
            Emit(ref o, v + o.H * new Vector2(n.X * cos - n.Y * sin, n.X * sin + n.Y * cos));
        }
    }

    // An end's cap at p, travelling d: from p + h·n round to p − h·n.
    private static void Cap(ref Outline o, Vector2 p, Vector2 d, StrokeCap cap)
    {
        var n = Normal(d);
        switch (cap)
        {
            case StrokeCap.Square:
                Emit(ref o, p + o.H * (n + d));
                Emit(ref o, p + o.H * (d - n));
                break;
            case StrokeCap.Round:
                Arc(ref o, p, n, MathF.PI);
                break;
        }
    }

    // A drawing verb of no length: a circle under round caps, a square on the
    // axes under square caps, nothing under butt caps.
    private static void Dot(ref Outline o, Vector2 p, StrokeCap cap)
    {
        float h = o.H;
        switch (cap)
        {
            case StrokeCap.Square:
                Emit(ref o, p + new Vector2(h, -h));
                Emit(ref o, p + new Vector2(h, h));
                Emit(ref o, p + new Vector2(-h, h));
                Emit(ref o, p + new Vector2(-h, -h));
                break;
            case StrokeCap.Round:
            {
                var n = new Vector2(0f, -1f);
                Emit(ref o, p + h * n);
                Arc(ref o, p, n, 2f * MathF.PI);
                break;
            }
        }
    }
}

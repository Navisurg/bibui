// The managed renderer is named here on purpose: it draws its paths from this geometry while it exists; it is obsolete (#164).
#pragma warning disable CS0618
using System.Numerics;
using Bibui.Core;
using Bibui.Raster.Managed.Backend;
using Antialiasing = Bibui.Raster.Managed.Antialiasing;
using IRect = Bibui.Raster.Managed.IRect;
using Surface = Bibui.Raster.Managed.Surface;
using Bibui.Core.Draw;
using Bibui.Stdlib;

/// <summary>
/// Core's path geometry (#164): a path and a stroke as polygons, checked as
/// data with no renderer. Areas are measured by sampling the polygons'
/// winding number on a fine grid (non-zero or even-odd), so overlapping parts
/// of an outline count once, as a renderer fills them.
/// </summary>
internal static class PathGeometryTests
{
    public static void Register(Action<string, Action> run)
    {
        run("Path geometry: a filled square is its polygon; a circle's area is within its tolerance", () =>
        {
            using var into = new Into();
            var square = Kept(p => { p.MoveTo(10, 10); p.LineTo(50, 10); p.LineTo(50, 40); p.LineTo(10, 40); p.Close(); });
            var r = Fill(square, into);
            Check(r.Count == 4 && r.Rule == PathFillRule.NonZero && r.Coverage == 1f, $"four points ({r.Count})");
            Check((r.X0, r.Y0, r.X1, r.Y1) == (10f, 10f, 50f, 40f), "its bounds");
            Near(Area(into, r), 40 * 30, 2, "its area");

            into.Reset();
            var circle = Kept(p => p.AddArc(new RectF(-30, -30, 30, 30), 0, 360));
            r = Fill(circle, into, tolerance: 0.25f);
            double area = Area(into, r);
            // An inscribed polygon within 0.25 px of the circle: at most 2πr · 0.25 short.
            Check(area <= Math.PI * 900 + 2 && area >= Math.PI * 900 - 2 * Math.PI * 30 * 0.25 - 2, $"area {area:0.0} against {Math.PI * 900:0.0}");
            // A chord within 0.25 px of a radius of 30 spans 2·acos(1 − 0.25/30): 25 of them.
            Check(r.Count == 25, $"flattened as finely as the tolerance needs ({r.Count} points)");
        });

        run("Path geometry: nothing for an empty path, a lone move, a bad number, verbs past the args, a bad scale", () =>
        {
            using var into = new Into();
            Check(Fill(Kept(_ => { }), into).Count == 0, "empty");
            Check(Fill(Kept(p => p.MoveTo(5, 5)), into).Count == 0, "a lone move");
            Check(Fill(Kept(p => { p.MoveTo(5, 5); p.MoveTo(6, 6); }), into).Count == 0, "two moves");
            Check(Fill(Kept(p => { p.MoveTo(0, 0); p.LineTo(float.NaN, 4); p.LineTo(4, 4); }), into).Count == 0, "NaN");
            Check(Fill(Kept(p => { p.MoveTo(0, 0); p.LineTo(float.PositiveInfinity, 4); p.LineTo(4, 4); }), into).Count == 0, "infinity");
            PathVerb[] verbs = [PathVerb.Move, PathVerb.Line, PathVerb.Line];
            float[] args = [0, 0, 10, 0];
            var payload = new PathSource { Verbs = verbs, Args = args };
            Check(PathGeometry.PolygonsFromPath(payload, PathFillRule.NonZero, default, 1f, 0.25f, into.Arena).Count == 0, "verbs past the args");
            var line = Kept(p => { p.MoveTo(0, 0); p.LineTo(10, 0); });
            var stroke = new PathStroke { Style = PaintStyle.Stroke, Width = 2 };
            Check(Polygons(line, stroke, into, scale: 0f).Count == 0 && Polygons(line, stroke, into, scale: float.NaN).Count == 0, "a scale of no size");
            Check(Polygons(line, stroke with { Width = -1 }, into).Count == 0 && Polygons(line, stroke with { Width = float.NaN }, into).Count == 0, "a bad width");
            Check(into.Arena.Pos == 0, "and nothing was pushed");
        });

        run("Path geometry: a stroked line's caps: butt, square and round", () =>
        {
            using var into = new Into();
            var line = Kept(p => { p.MoveTo(10, 20); p.LineTo(50, 20); });
            var butt = Polygons(line, new PathStroke { Style = PaintStyle.Stroke, Width = 8 }, into);
            Near(Area(into, butt), 40 * 8, 1, "butt: the line's rect");
            Check((butt.X0, butt.X1, butt.Y0, butt.Y1) == (10f, 50f, 16f, 24f), "ending at its ends");
            into.Reset();
            var square = Polygons(line, new PathStroke { Style = PaintStyle.Stroke, Width = 8, Cap = StrokeCap.Square }, into);
            Near(Area(into, square), 48 * 8, 1, "square: half the width past each end");
            into.Reset();
            var round = Polygons(line, new PathStroke { Style = PaintStyle.Stroke, Width = 8, Cap = StrokeCap.Round }, into, tolerance: 0.02f);
            Near(Area(into, round), 40 * 8 + Math.PI * 16, 1.5, "round: a half circle at each end");
        });

        run("Path geometry: joins: a miter fills the outer corner, a bevel cuts it, a round join rounds it", () =>
        {
            using var into = new Into();
            var corner = Kept(p => { p.MoveTo(10, 50); p.LineTo(50, 50); p.LineTo(50, 10); });
            double Join(StrokeJoin join, out PathPolygons r)
            {
                into.Reset();
                r = Polygons(corner, new PathStroke { Style = PaintStyle.Stroke, Width = 10, Join = join }, into);
                return Area(into, r);
            }
            double miter = Join(StrokeJoin.Miter, out var m), bevel = Join(StrokeJoin.Bevel, out _), round = Join(StrokeJoin.Round, out _);
            // Two 40 × 10 arms overlapping at the corner's inner square, plus the outer corner square (25), its half (12.5) or its quarter circle (19.6).
            double arms = 40 * 10 + 40 * 10 - 25;
            Near(miter, arms + 25, 1.5, "miter");
            Near(bevel, arms + 12.5, 1.5, "bevel");
            Near(round, arms + Math.PI * 25 / 4, 1.5, "round");
            Check(m.X1 == 55f && m.Y1 == 55f, "the miter reaches the outer corner");
        });

        run("Path geometry: a closed stroke is a ring; inside a flattened curve the outline turns smoothly", () =>
        {
            using var into = new Into();
            var rect = Kept(p => { p.MoveTo(10, 10); p.LineTo(60, 10); p.LineTo(60, 40); p.LineTo(10, 40); p.Close(); });
            var r = Polygons(rect, new PathStroke { Style = PaintStyle.Stroke, Width = 4 }, into);
            Near(Area(into, r), 54 * 34 - 46 * 26, 1.5, "a rect's ring, mitered at its corners");
            Check(Winding(into, r, 35, 25) == 0, "nothing inside");

            into.Reset();
            var circle = Kept(p => p.AddArc(new RectF(-20, -20, 20, 20), 0, 360));
            r = Polygons(circle, new PathStroke { Style = PaintStyle.Stroke, Width = 6 }, into, tolerance: 0.1f);
            Near(Area(into, r), Math.PI * (23 * 23 - 17 * 17), 6, "a circle's ring, with no miter spikes");
            Check(r.X1 <= 23.1f && r.X0 >= -23.1f, $"its outline stays within the tolerance of the outer radius ({r.X0:0.00}, {r.X1:0.00})");
        });

        run("Path geometry: an outline's windings add and never cancel: a stroke over itself, a stroke and fill run either way", () =>
        {
            using var into = new Into();
            // A U-turn, its arms 4 px apart, stroked 10 wide: the arms overlap.
            var u = Kept(p => { p.MoveTo(10, 10); p.LineTo(60, 10); p.LineTo(60, 14); p.LineTo(10, 14); });
            var r = Polygons(u, new PathStroke { Style = PaintStyle.Stroke, Width = 10 }, into);
            for (float x = 12; x < 58; x += 5) Check(Winding(into, r, x, 12) != 0, $"covered between the arms at {x}");
            // A crossing: a figure eight's middle.
            into.Reset();
            var eight = Kept(p => { p.MoveTo(10, 10); p.LineTo(50, 50); p.LineTo(50, 10); p.LineTo(10, 50); p.Close(); });
            r = Polygons(eight, new PathStroke { Style = PaintStyle.Stroke, Width = 6 }, into);
            Check(Winding(into, r, 30, 30) != 0, "where it crosses itself");
            // Stroke and fill, a contour clockwise and one counter-clockwise: no hole along the edge.
            foreach (bool clockwise in (bool[])[true, false])
            {
                into.Reset();
                var box = Kept(p =>
                {
                    p.MoveTo(10, 10);
                    if (clockwise) { p.LineTo(50, 10); p.LineTo(50, 50); p.LineTo(10, 50); }
                    else { p.LineTo(10, 50); p.LineTo(50, 50); p.LineTo(50, 10); }
                    p.Close();
                });
                r = Polygons(box, new PathStroke { Style = PaintStyle.StrokeAndFill, Width = 6 }, into);
                Near(Area(into, r), 46 * 46, 2, clockwise ? "clockwise: the fill grown by half the width" : "counter-clockwise: the same");
            }
        });

        run("Path geometry: dashes fall where the pattern puts them, from the phase, and through a closed contour's start", () =>
        {
            using var into = new Into();
            var line = Kept(p => { p.MoveTo(0, 0); p.LineTo(50, 0); });
            var r = Polygons(line, new PathStroke { Style = PaintStyle.Stroke, Width = 2, Dashed = true, Dash = new DashPattern(10, 5) }, into);
            // On 0–10, 15–25, 30–40, 45–50.
            Near(Area(into, r), (10 + 10 + 10 + 5) * 2, 0.5, "four dashes");
            Check(Winding(into, r, 5, 0) != 0 && Winding(into, r, 12, 0) == 0 && Winding(into, r, 20, 0) != 0 && Winding(into, r, 47, 0) != 0, "on and off");
            into.Reset();
            r = Polygons(line, new PathStroke { Style = PaintStyle.Stroke, Width = 2, Dashed = true, Dash = new DashPattern(10, 5, 7) }, into);
            // From the phase: on 0–3, 8–18, 23–33, 38–48.
            Check(Winding(into, r, 2, 0) != 0 && Winding(into, r, 5, 0) == 0 && Winding(into, r, 10, 0) != 0 && Winding(into, r, 49, 0) == 0, "shifted by the phase");

            // A square's outline, 160 around, dashed 30 on 10 off from phase 20: the
            // first dash (10 long) and the last (20 long, 140–160) are one dash through the corner.
            using var dashes = new Into();
            var square = Kept(p => { p.MoveTo(0, 0); p.LineTo(40, 0); p.LineTo(40, 40); p.LineTo(0, 40); p.Close(); });
            var lines = Arena.Create(1 << 20);
            try
            {
                var source = new PathSource { Kept = square };
                int n = PathGeometry.PolylinesFromPath(source, 0.1f, lines);
                var contour = PathGeometry.Points(lines, 0, n);
                int count = PathGeometry.DashesFromPolyline(contour, new DashPattern(30, 10, 20), dashes.Arena);
                var stream = PathGeometry.Points(dashes.Arena, 0, count);
                int pieces = 0;
                for (int at = 0; at < count; at += PathGeometry.Contour(stream, at).Length) pieces++;
                Check(pieces == 4, $"four dashes, one through the start ({pieces})");
                var first = PathGeometry.Contour(stream, 0);
                bool through = false;
                for (int at = 0; at < count; at += PathGeometry.Contour(stream, at).Length)
                {
                    var piece = PathGeometry.Contour(stream, at);
                    foreach (var p in piece) through |= p.P == Vector2.Zero && piece[0].P != Vector2.Zero && piece[^1].P != Vector2.Zero;
                }
                Check(through, "a dash runs through the start corner");
                // A pattern with no gap leaves a closed contour closed.
                dashes.Reset();
                int whole = PathGeometry.DashesFromPolyline(contour, new DashPattern(10, 0), dashes.Arena);
                Check(whole == n && (PathGeometry.Points(dashes.Arena, 0, whole)[0].Flags & PathPointFlags.Closed) != 0, "no gap: still closed");
                Check(PathGeometry.DashesFromPolyline(contour, new DashPattern(-1, 4), dashes.Arena) == -1
                    && PathGeometry.DashesFromPolyline(contour, new DashPattern(0, 0), dashes.Arena) == -1, "not a pattern: drawn solid");
            }
            finally { lines.Release(); }
        });

        run("Path geometry: a hairline is a device pixel wide, its coverage its width's share; a drawing verb of no length is a dot", () =>
        {
            using var into = new Into();
            var line = Kept(p => { p.MoveTo(0, 10); p.LineTo(40, 10); });
            foreach (var (width, scale, band, coverage) in ((float, float, float, float)[])[(0f, 1f, 1f, 1f), (0.5f, 1f, 1f, 0.5f), (0f, 2f, 0.5f, 1f), (0.25f, 2f, 0.5f, 0.5f), (1f, 1f, 1f, 1f)])
            {
                into.Reset();
                var r = Polygons(line, new PathStroke { Style = PaintStyle.Stroke, Width = width }, into, scale: scale);
                Check(r.Y1 - r.Y0 == band && r.Coverage == coverage, $"width {width} at scale {scale}: {r.Y1 - r.Y0} px of local wide at coverage {r.Coverage}");
            }
            into.Reset();
            var dot = Kept(p => { p.MoveTo(20, 20); p.LineTo(20, 20); });
            Near(Area(into, Polygons(dot, new PathStroke { Style = PaintStyle.Stroke, Width = 10, Cap = StrokeCap.Round }, into, tolerance: 0.05f)), Math.PI * 25, 1, "round: a disc");
            into.Reset();
            Near(Area(into, Polygons(dot, new PathStroke { Style = PaintStyle.Stroke, Width = 10, Cap = StrokeCap.Square }, into)), 100, 0.5, "square: a square");
            into.Reset();
            Check(Polygons(dot, new PathStroke { Style = PaintStyle.Stroke, Width = 10 }, into).Count == 0, "butt: nothing");
        });

        run("Path geometry: arcs and added paths: an SVG arc ends on its point; an added path is flattened under its transform", () =>
        {
            using var into = new Into();
            // A half circle of radius 20 by an SVG arc, closed: half the disc.
            var half = Kept(p => { p.MoveTo(0, 0); p.ArcTo(20, 20, 0, false, true, 40, 0); p.Close(); });
            var r = Fill(half, into, tolerance: 0.05f);
            Near(Area(into, r), Math.PI * 400 / 2, 3, "half a disc");
            Check(r.X0 == 0f && r.X1 == 40f, "from one end to the other");
            // Radii too small for the ends are scaled up: still a half circle.
            into.Reset();
            var small = Kept(p => { p.MoveTo(0, 0); p.ArcTo(1, 1, 0, false, true, 40, 0); p.Close(); });
            Near(Area(into, Fill(small, into, tolerance: 0.05f)), Math.PI * 400 / 2, 3, "radii scaled up");
            // An icon at 24 units added at 2x: twice the size, flattened as finely.
            into.Reset();
            var icon = new VectorPath();
            icon.AddArc(new RectF(2, 2, 22, 22), 0, 360);
            var scaled = Kept(p => p.AddPath(icon, Matrix3x2.CreateScale(2f)));
            r = Fill(scaled, into, tolerance: 0.05f);
            Near(Area(into, r), Math.PI * 400, 5, "a circle of radius 20");
            Check(r.X0 > 3.9f && r.X1 < 44.1f, "where its transform puts it");
        });

        run("Managed renderer: paths, dashed lines and dashed borders are filled from core's geometry", () =>
        {
            using var renderer = new ManagedRenderer(Antialiasing.Exact);
            var surface = new Surface(96, 64);
            double Drawn(Action<DrawList> record)
            {
                var list = new DrawList();
                list.Push(DrawOpKind.Clear).Color = Rgba.Black;
                record(list);
                renderer.Draw(list, surface);
                var px = new uint[96 * 64];
                surface.ReadPixels(new IRect(0, 0, 96, 64), px);
                double sum = 0;
                foreach (uint p in px) sum += ((p >> 16) & 255) / 255.0;
                return sum;
            }
            var stroke = new PaintSpec { Color = Rgba.White, Style = PaintStyle.Stroke, StrokeWidth = 6, StrokeCap = StrokeCap.Round, IsAntialias = true };
            var line = Kept(p => { p.MoveTo(20, 30); p.LineTo(70, 30); });
            double path = Drawn(list =>
            {
                ref var op = ref list.Push(DrawOpKind.Path);
                (op.Resource, op.Paint) = (list.AddPath(line), stroke);
            });
            Near(path, 50 * 6 + Math.PI * 9, 1.5, "a stroked path with round caps");
            double dashed = Drawn(list =>
            {
                ref var op = ref list.Push(DrawOpKind.Line);
                (op.A, op.B, op.C, op.D, op.Paint) = (10, 20.5f, 60, 20.5f, PaintSpec.Stroke(Rgba.White, 1));
                (op.Dashed, op.Dash) = (true, new DashPattern(4, 6));
            });
            Near(dashed, 5 * 4, 0.5, "a dashed line: five dashes of four");
            double border = Drawn(list =>
            {
                ref var op = ref list.Push(DrawOpKind.Rect);
                (op.Rect, op.Paint) = (new RectF(10.5f, 10.5f, 50.5f, 40.5f), PaintSpec.Stroke(Rgba.White, 1));
                (op.Dashed, op.Dash) = (true, new DashPattern(5, 5));
            });
            Near(border, 140 / 2.0, 1, "a dashed border: half its outline");
        });
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    // The arena the polygons are pushed on: the caller's, not a scratch arena.
    private sealed class Into : IDisposable
    {
        public Arena Arena = Arena.Create(16 << 20);
        public void Reset() => Arena.PopTo(0);
        public void Dispose() => Arena.Release();
    }

    private static VectorPath Kept(Action<VectorPath> build)
    {
        var p = new VectorPath();
        build(p);
        return p;
    }

    private static PathPolygons Fill(VectorPath path, Into into, float tolerance = 0.25f) =>
        PathGeometry.PolygonsFromPath(new PathSource { Kept = path }, PathFillRule.NonZero, default, 1f, tolerance, into.Arena);

    private static PathPolygons Polygons(VectorPath path, PathStroke stroke, Into into, float scale = 1f, float tolerance = 0.25f) =>
        PathGeometry.PolygonsFromPath(new PathSource { Kept = path }, PathFillRule.NonZero, stroke, scale, tolerance, into.Arena);

    // The winding number of (x, y) around the polygons pushed from the arena's start.
    private static int Winding(Into into, in PathPolygons r, float x, float y)
    {
        var points = PathGeometry.Points(into.Arena, 0, r.Count);
        int winding = 0;
        for (int at = 0; at < points.Length;)
        {
            var c = PathGeometry.Contour(points, at);
            at += c.Length;
            for (int i = 0; i < c.Length; i++)
            {
                Vector2 a = c[i].P, b = c[(i + 1) % c.Length].P;
                if (a.Y <= y)
                {
                    if (b.Y > y && Cross(a, b, x, y) > 0) winding++;
                }
                else if (b.Y <= y && Cross(a, b, x, y) < 0) winding--;
            }
        }
        return winding;

        static float Cross(Vector2 a, Vector2 b, float x, float y) => (b.X - a.X) * (y - a.Y) - (x - a.X) * (b.Y - a.Y);
    }

    // The area the polygons fill by their rule, sampled 8 × 8 a px over their bounds.
    private static double Area(Into into, in PathPolygons r)
    {
        if (r.Count == 0) return 0;
        const int Per = 8;
        int inside = 0;
        for (float y = MathF.Floor(r.Y0) + 0.5f / Per; y < r.Y1; y += 1f / Per)
            for (float x = MathF.Floor(r.X0) + 0.5f / Per; x < r.X1; x += 1f / Per)
            {
                int w = Winding(into, r, x, y);
                if (r.Rule == PathFillRule.EvenOdd ? (w & 1) != 0 : w != 0) inside++;
            }
        return inside / (double)(Per * Per);
    }

    private static void Near(double value, double expected, double within, string what) =>
        Check(Math.Abs(value - expected) <= within, $"{what}: {value:0.00} against {expected:0.00}");

    static void Check(bool value, string message)
    {
        if (!value) throw new Exception(message);
    }
}

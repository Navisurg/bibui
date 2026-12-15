// The managed renderer is named here on purpose: it must place hairlines as the GL renderer does while it exists; it is obsolete (#164).
#pragma warning disable CS0618
using System.Numerics;
using Bibui.Core;
using Bibui.Core.Draw;
using Bibui.Gl;
using Bibui.Raster.Managed.Backend;
using Bibui.Stdlib;
using Antialiasing = Bibui.Raster.Managed.Antialiasing;
using IRect = Bibui.Raster.Managed.IRect;
using Surface = Bibui.Raster.Managed.Surface;

/// <summary>
/// Where a hairline lands (#164, decided: the GL renderer's placement is the
/// rule). A hairline, or a stroke a device pixel wide or thinner, is the band
/// one device pixel wide centred on its geometric line, and each pixel gets
/// the exact share of it that the band covers (times the stroke's width, for
/// a thinner one). So at y + 0.5 it fills row y; at y + 0 it is half of rows
/// y − 1 and y; at y + 0.25 a quarter and three quarters; at y + 0.75 three
/// quarters and a quarter. Every column it crosses sums to one pixel at any
/// offset, so it moves smoothly and is as heavy wherever it lies, and it is
/// the same band a stroke one pixel wide is, and a fill one pixel high.
///
/// Checked as data (core's geometry), and as pixels on both renderers: the
/// GL renderer on a surfaceless EGL context, the managed renderer, which now
/// draws such strokes from core's geometry too, in its exact mode and in its
/// default mode.
/// </summary>
internal static class HairlineTests
{
    private static readonly float[] Offsets = [0f, 0.25f, 0.5f, 0.75f];

    public static void Register(Action<string, Action> run)
    {
        run("Hairlines: core's geometry makes a hairline the one-pixel band centred on its line, at any offset", () =>
        {
            var into = Arena.Create(1 << 20);
            try
            {
                foreach (float f in Offsets)
                {
                    foreach (float width in (float[])[0f, 1f])
                    {
                        into.PopTo(0);
                        var line = new VectorPath();
                        line.MoveTo(4, 10 + f);
                        line.LineTo(40, 10 + f);
                        var r = PathGeometry.PolygonsFromPath(new PathSource { Kept = line }, PathFillRule.NonZero,
                            new PathStroke { Style = PaintStyle.Stroke, Width = width }, 1f, 0.25f, into);
                        Check(r.Y0 == 9.5f + f && r.Y1 == 10.5f + f && r.Coverage == 1f, $"width {width} at y + {f}: from {r.Y0} to {r.Y1}");
                    }
                }
                // Under a scale of 2, a hairline is half a local px: still one device px.
                into.PopTo(0);
                var half = new VectorPath();
                half.MoveTo(4, 10);
                half.LineTo(40, 10);
                var h = PathGeometry.PolygonsFromPath(new PathSource { Kept = half }, PathFillRule.NonZero, new PathStroke { Style = PaintStyle.Stroke }, 2f, 0.25f, into);
                Check(h.Y1 - h.Y0 == 0.5f, $"at scale 2: {h.Y1 - h.Y0} local px");
            }
            finally { into.Release(); }
        });

        run("Hairlines: the managed renderer places hairlines, 1 px lines and 1 px borders as the GL renderer does, at x + 0, .25, .5 and .75", () =>
        {
            foreach (var mode in (Antialiasing[])[Antialiasing.Exact, Antialiasing.BaselineCompatible])
            {
                using var renderer = new ManagedRenderer(mode);
                var surface = new Surface(64, 64);
                foreach (float f in Offsets)
                    foreach (var (what, list, vertical) in Scenes(f))
                    {
                        renderer.Draw(list, surface);
                        var px = new uint[64 * 64];
                        surface.ReadPixels(new IRect(0, 0, 64, 64), px);
                        Expect(i => ((px[i] >> 16) & 255) / 255.0, f, vertical, $"managed ({mode}), {what} at + {f}");
                    }
            }
        });

        run("Hairlines: the GL renderer places hairlines, 1 px lines and 1 px borders at x + 0, .25, .5 and .75 as the rule says", () =>
        {
            using var h = GlHarness.Open(64, 64);
            if (h is null)
            {
                Console.WriteLine("         (no EGL with OpenGL ES 3 on this machine: not run)");
                return;
            }
            using var r = new GlRenderer(h.Target);
            foreach (float f in Offsets)
                foreach (var (what, list, vertical) in Scenes(f))
                {
                    r.Draw(list);
                    var px = h.Read();
                    Expect(i => px[i * 4] / 255.0, f, vertical, $"GL, {what} at + {f}");
                }
        });

        run("Hairlines: a diagonal hairline is its band too, on both renderers: each pixel its exact share, as much ink as the band", () =>
        {
            Vector2 from = new(8, 50.25f), to = new(56, 22.25f);
            var list = Cleared();
            ref var d = ref list.Push(DrawOpKind.Line);
            (d.A, d.B, d.C, d.D, d.Paint) = (from.X, from.Y, to.X, to.Y, PaintSpec.Stroke(Rgba.White, 0));
            using (var managed = new ManagedRenderer(Antialiasing.BaselineCompatible))
            {
                var surface = new Surface(64, 64);
                managed.Draw(list, surface);
                var mp = new uint[64 * 64];
                surface.ReadPixels(new IRect(0, 0, 64, 64), mp);
                Diagonal(i => ((mp[i] >> 16) & 255) / 255.0, from, to, 0.01, "managed");
            }
            using var h = GlHarness.Open(64, 64);
            if (h is null) return;
            using var r = new GlRenderer(h.Target);
            r.Draw(list);
            var gp = h.Read();
            // The GL renderer's segment coverage is its SDF's, exact along the band's sides but not at every pixel.
            Diagonal(i => gp[i * 4] / 255.0, from, to, 0.05, "GL");
        });
    }

    // Columns 12 to 51 of a diagonal hairline from `from` to `to`: each pixel
    // within `within` of the band's exact share, and the sum within 1%.
    private static void Diagonal(Func<int, double> coverage, Vector2 from, Vector2 to, double within, string who)
    {
        double sum = 0, exact = 0;
        for (int y = 0; y < 64; y++)
            for (int x = 12; x < 52; x++)
            {
                double want = Band(from, to, x, y), got = coverage(y * 64 + x);
                Check(Math.Abs(got - want) <= within, $"{who}: ({x}, {y}) is {got:0.000}, the band's share {want:0.000}");
                (sum, exact) = (sum + got, exact + want);
            }
        Check(Math.Abs(sum - exact) <= exact * 0.01, $"{who}: {sum:0.0} pixels of ink, the band's {exact:0.0}");
    }

    // The exact share of pixel (x, y) within half a pixel of the segment a–b (butt ends), by 16 × 16 samples.
    private static double Band(Vector2 a, Vector2 b, int x, int y)
    {
        var d = b - a;
        float len = d.Length();
        var u = d / len;
        int inside = 0;
        for (int j = 0; j < 16; j++)
            for (int i = 0; i < 16; i++)
            {
                var p = new Vector2(x + (i + 0.5f) / 16, y + (j + 0.5f) / 16) - a;
                float along = Vector2.Dot(p, u), across = MathF.Abs(p.X * u.Y - p.Y * u.X);
                if (along >= 0 && along <= len && across <= 0.5f) inside++;
            }
        return inside / 256.0;
    }

    // White on black at offset f: a horizontal line at y 20 + f across x 8..56,
    // a vertical one at x 20 + f across y 8..56, and a rect's border with its
    // top edge at y 20 + f and its left edge at x 20 + f. Each as a hairline
    // (width 0) and a stroke one device pixel wide.
    private static IEnumerable<(string What, DrawList List, bool Vertical)> Scenes(float f)
    {
        foreach (float width in (float[])[0f, 1f])
        {
            var h = Cleared();
            ref var a = ref h.Push(DrawOpKind.Line);
            (a.A, a.B, a.C, a.D, a.Paint) = (8, 20 + f, 56, 20 + f, PaintSpec.Stroke(Rgba.White, width));
            yield return ($"a horizontal line {width} wide", h, false);
            var v = Cleared();
            ref var b = ref v.Push(DrawOpKind.Line);
            (b.A, b.B, b.C, b.D, b.Paint) = (20 + f, 8, 20 + f, 56, PaintSpec.Stroke(Rgba.White, width));
            yield return ($"a vertical line {width} wide", v, true);
            var box = Cleared();
            ref var c = ref box.Push(DrawOpKind.Rect);
            (c.Rect, c.Paint) = (new RectF(20 + f, 20 + f, 50 + f, 50 + f), PaintSpec.Stroke(Rgba.White, width));
            yield return ($"a border {width} wide (its top edge)", box, false);
            yield return ($"a border {width} wide (its left edge)", box, true);
        }
    }

    private static DrawList Cleared()
    {
        var list = new DrawList();
        list.Push(DrawOpKind.Clear).Color = Rgba.Black;
        return list;
    }

    // Column 36 (inside every scene's top edge, away from its ends and
    // corners), or row 36 for a vertical edge: pixels 14 to 26 across the
    // band at 20 + f, each the exact share of it that pixel covers.
    private static void Expect(Func<int, double> coverage, float f, bool vertical, string what)
    {
        for (int k = 14; k < 27; k++)
        {
            double lo = 19.5 + f, hi = 20.5 + f;
            double want = Math.Clamp(Math.Min(hi, k + 1) - Math.Max(lo, k), 0, 1);
            double got = coverage(vertical ? 36 * 64 + k : k * 64 + 36);
            Check(Math.Abs(got - want) <= 1.5 / 255, $"{what}: {(vertical ? "column" : "row")} {k} is {got:0.000}, the band's share {want:0.000}");
        }
    }

    static void Check(bool value, string message)
    {
        if (!value) throw new Exception(message);
    }
}

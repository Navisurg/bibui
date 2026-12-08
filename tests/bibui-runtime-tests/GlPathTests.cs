using System.Numerics;
using Bibui.Core;
using Bibui.Core.Draw;
using Bibui.Core.Runtime;
using Bibui.Raster.Gl;
using Size = Bibui.Core.Size;
using FillRule = Bibui.Raster.Managed.FillRule;

/// <summary>
/// The GL renderer's path module (#144, section 9), drawn with no window on
/// a surfaceless GLES 3.0 context (<see cref="GlHarness"/>): stencil-then-cover
/// into coverage cells. Each case is checked by what it should show, read back
/// in linear light: the fill rules, strokes' joins and caps, curves at several
/// scales, dashes, gradients and paths larger than a cell. Then the cache:
/// reused, dropped and full, with pixels identical each way, and steady frames
/// that allocate nothing.
/// </summary>
static class GlPathTests
{
    public static void Register(Action<string, Action> run)
    {
        // ── Fill rules ───────────────────────────────────────────────────────

        run("GL paths: a pentagram fills its centre non-zero and leaves it open even-odd; the module's cell is the coverage", () =>
        {
            using var h = Open(96, 96);
            if (h is null) return;
            using var r = new GlRenderer(h.Target);
            var star = Star(48, 48, 40);
            var list = Cleared(Rgba.Black);
            PathOp(list, star, PaintSpec.Fill(Rgba.White));
            r.Draw(list);
            var px = h.Read();
            Check(Coverage(px, 96, 48, 48) > 0.99, $"non-zero: the centre is covered ({Coverage(px, 96, 48, 48):0.000})");
            Check(Coverage(px, 96, 48, 14) > 0.99, "and a point's middle");
            Check(Coverage(px, 96, 2, 2) < 0.01 && Coverage(px, 96, 48, 92) < 0.01, "and nothing outside");

            // The module itself, data in and a cell out: even-odd opens the centre.
            foreach (var (rule, centre) in ((FillRule, bool)[])[(FillRule.NonZero, true), (FillRule.EvenOdd, false)])
            {
                var input = new PathInput { Kept = star, Rule = rule, Transform = Matrix3x2.Identity, Visible = new PixelRect(0, 0, 96, 96) };
                var cell = PathModule.PathCoverage(ref r._paths, h.Gl, input);
                Check(cell.W > 0 && !cell.Transient && cell.Texture == r._paths.Page, $"{rule}: a cell of the page");
                var texels = h.ReadR8(cell.Texture, cell.U, cell.V, cell.W, cell.H);
                byte at(int x, int y) => texels[(y - cell.Y) * cell.W + (x - cell.X)];
                Check(centre ? at(48, 48) == 255 : at(48, 48) == 0, $"{rule}: the centre's coverage is {at(48, 48)}");
                Check(at(48, 14) == 255, $"{rule}: a point's middle is covered");
            }
            Check(h.Error() == 0 && r.GlError() == 0, "no GL error");
        });

        run("GL paths: a filled circle covers its area within 1%, at fractional positions, its edge antialiased", () =>
        {
            using var h = Open(96, 96);
            if (h is null) return;
            using var r = new GlRenderer(h.Target);
            foreach (float f in (float[])[0f, 0.25f, 0.5f, 0.75f])
            {
                var circle = Kept(p => p.AddArc(new RectF(48 + f - 30, 48 - 30, 48 + f + 30, 48 + 30), 0, 360));
                var list = Cleared(Rgba.Black);
                PathOp(list, circle, PaintSpec.Fill(Rgba.White));
                r.Draw(list);
                var px = h.Read();
                double sum = 0;
                int partial = 0;
                for (int y = 0; y < 96; y++)
                    for (int x = 0; x < 96; x++)
                    {
                        double c = Coverage(px, 96, x, y);
                        sum += c;
                        if (c > 0.05 && c < 0.95) partial++;
                    }
                Check(Math.Abs(sum - Math.PI * 900) <= Math.PI * 900 * 0.01, $"at x + {f}: area {sum:0.0} against {Math.PI * 900:0.0}");
                Check(partial > 60, $"at x + {f}: the edge has partly covered pixels ({partial})");
                Check(Coverage(px, 96, 48, 48) > 0.99 && Coverage(px, 96, (int)(48 + f + 29), 48) > 0.99 - 1e-9 || Coverage(px, 96, (int)(48 + f + 28), 48) > 0.99,
                    $"at x + {f}: whole inside");
                Check(Coverage(px, 96, (int)(48 + f + 31), 48) < 0.01, $"at x + {f}: empty outside");
            }
        });

        // ── Strokes: joins and caps ──────────────────────────────────────────

        run("GL paths: a stroke's joins (miter, round, bevel) and caps (butt, round, square) reach as far as they should", () =>
        {
            using var h = Open(120, 80);
            if (h is null) return;
            using var r = new GlRenderer(h.Target);
            // A right angle at (60, 20), 10 px wide: a miter reaches the corner's outer square, a bevel cuts it, a round join rounds it.
            var corner = Kept(p => { p.MoveTo(20, 20); p.LineTo(60, 20); p.LineTo(60, 60); });
            double Tip(StrokeJoin join)
            {
                var list = Cleared(Rgba.Black);
                PathOp(list, corner, Stroke(Rgba.White, 10, StrokeCap.Butt, join));
                r.Draw(list);
                var px = h.Read();
                Check(Coverage(px, 120, 40, 20) > 0.99 && Coverage(px, 120, 60, 40) > 0.99, $"{join}: the legs are covered");
                Check(Coverage(px, 120, 40, 26) < 0.01 && Coverage(px, 120, 66, 40) < 0.01, $"{join}: nothing past the legs' sides");
                return Coverage(px, 120, 64, 15);   // in the corner's outer square, beyond the bevel's cut
            }
            double miter = Tip(StrokeJoin.Miter), round = Tip(StrokeJoin.Round), bevel = Tip(StrokeJoin.Bevel);
            Check(miter > 0.99, $"a miter fills the outer corner ({miter:0.00})");
            Check(bevel < 0.01, $"a bevel leaves it empty ({bevel:0.00})");
            Check(round < 0.01, $"a round join leaves the square's far corner empty ({round:0.00})");
            var list2 = Cleared(Rgba.Black);
            PathOp(list2, corner, Stroke(Rgba.White, 10, StrokeCap.Butt, StrokeJoin.Round));
            r.Draw(list2);
            Check(Coverage(h.Read(), 120, 62, 17) > 0.99, "a round join covers the arc's inside");

            // A line from x 30 to 90 at y 40, 12 px wide: a butt cap ends at 90, a square cap at 96, a round cap rounds to 96.
            var line = Kept(p => { p.MoveTo(30, 40); p.LineTo(90, 40); });
            foreach (var (cap, covered, end, square) in ((StrokeCap, int, int, bool)[])[(StrokeCap.Butt, 89, 90, false), (StrokeCap.Square, 95, 96, true), (StrokeCap.Round, 94, 96, false)])
            {
                var list = Cleared(Rgba.Black);
                PathOp(list, line, Stroke(Rgba.White, 12, cap, StrokeJoin.Miter));
                r.Draw(list);
                var px = h.Read();
                Check(Coverage(px, 120, covered, 40) > 0.99, $"{cap}: covered at x {covered}");
                Check(Coverage(px, 120, end, 40) < 0.01, $"{cap}: nothing at x {end}");
                Check(square == Coverage(px, 120, 94, 45) > 0.99, $"{cap}: the cap's corner {(square ? "covered" : "not covered")}");
                Check(square != Coverage(px, 120, 94, 45) < 0.01, $"{cap}: the cap's corner {(square ? "covered" : "empty")}");
                Check(Coverage(px, 120, 29, 40) < 0.01 == (cap == StrokeCap.Butt), $"{cap}: the start's cap likewise");
            }

            // A hairline (width 0) is a device pixel wide: each column sums to one pixel.
            var hair = Kept(p => { p.MoveTo(10, 10.5f); p.LineTo(110, 70.5f); });
            var hl = Cleared(Rgba.Black);
            PathOp(hl, hair, Stroke(Rgba.White, 0, StrokeCap.Butt, StrokeJoin.Miter));
            r.Draw(hl);
            var hp = h.Read();
            for (int x = 20; x < 100; x += 7)
            {
                double sum = 0;
                for (int y = 0; y < 80; y++) sum += Coverage(hp, 120, x, y);
                Check(Math.Abs(sum - Math.Sqrt(1 + 0.36)) <= 0.3, $"the hairline's column {x} sums {sum:0.00}, a pixel across");
            }
        });

        // ── Curves at several scales ─────────────────────────────────────────

        run("GL paths: a curve is flattened at its scale: a ring stroked at scales 1, 2.5 and 4 keeps its area and its round edge", () =>
        {
            using var h = Open(256, 256);
            if (h is null) return;
            using var r = new GlRenderer(h.Target);
            // A circle of cubics, radius 10 local px, stroked 2 wide, drawn under a scale.
            var ring = Kept(p =>
            {
                const float k = 0.5522847f * 10;
                p.MoveTo(10, 0);
                p.CubicTo(10, k, k, 10, 0, 10);
                p.CubicTo(-k, 10, -10, k, -10, 0);
                p.CubicTo(-10, -k, -k, -10, 0, -10);
                p.CubicTo(k, -10, 10, -k, 10, 0);
                p.Close();
            });
            foreach (float scale in (float[])[1f, 2.5f, 4f])
            {
                var list = Cleared(Rgba.Black);
                list.Push(DrawOpKind.PushTransform).Matrix = Matrix3x2.CreateScale(scale) * Matrix3x2.CreateTranslation(128, 128);
                PathOp(list, ring, Stroke(Rgba.White, 2, StrokeCap.Butt, StrokeJoin.Miter));
                list.Push(DrawOpKind.Pop);
                r.Draw(list);
                var px = h.Read();
                double sum = 0, worst = 0;
                for (int y = 0; y < 256; y++)
                    for (int x = 0; x < 256; x++)
                    {
                        double c = Coverage(px, 256, x, y);
                        sum += c;
                        // Every pixel well inside the ring's band is whole, and well outside it empty.
                        double d = Math.Sqrt((x + 0.5 - 128) * (x + 0.5 - 128) + (y + 0.5 - 128) * (y + 0.5 - 128)) / scale;
                        double band = Math.Abs(d - 10) * scale;   // device px from the ring's middle
                        if (band < scale - 1.2) worst = Math.Max(worst, 1 - c);
                        if (band > scale + 1.2) worst = Math.Max(worst, c);
                    }
                double area = Math.PI * (11 * 11 - 9 * 9) * scale * scale;
                Check(Math.Abs(sum - area) <= area * 0.02, $"scale {scale}: area {sum:0.0} against {area:0.0}");
                Check(worst < 0.01, $"scale {scale}: off by {worst:0.000} away from the edges");
            }
            Check(r._paths.Fans.Count - 1 >= 3, "a fan for each scale");
        });

        // ── Dashes, gradients, paths larger than a cell ──────────────────────

        run("GL paths: a dashed line and a dashed border draw their dashes and gaps", () =>
        {
            using var h = Open(120, 60);
            if (h is null) return;
            using var r = new GlRenderer(h.Target);
            var list = Cleared(Rgba.Black);
            ref var line = ref list.Push(DrawOpKind.Line);
            (line.A, line.B, line.C, line.D, line.Paint) = (10, 10.5f, 110, 10.5f, PaintSpec.Stroke(Rgba.White, 1));
            (line.Dashed, line.Dash) = (true, new DashPattern(10, 10));
            ref var rect = ref Rect(list, new RectF(10, 25, 110, 55), PaintSpec.Stroke(Rgba.White, 2), 6, 6);
            (rect.Dashed, rect.Dash) = (true, new DashPattern(8, 4));
            r.Draw(list);
            var px = h.Read();
            for (int d = 0; d < 5; d++)
            {
                Check(Coverage(px, 120, 15 + 20 * d, 10) > 0.99, $"dash {d} drawn");
                Check(Coverage(px, 120, 25 + 20 * d, 10) < 0.01, $"gap {d} empty");
            }
            int on = 0, off = 0;
            for (int x = 20; x < 100; x++)
            {
                double c = Coverage(px, 120, x, 25);
                if (c > 0.9) on++;
                else if (c < 0.1) off++;
            }
            Check(on > 40 && off > 15, $"the border's top edge has dashes ({on} px) and gaps ({off} px)");
            Check(Coverage(px, 120, 60, 40) < 0.01, "and its inside is empty");
        });

        run("GL paths: a path larger than a cell is covered where it is visible, in tiles; a gradient fills a path in device px", () =>
        {
            using var h = Open(700, 560);
            if (h is null) return;
            using var r = new GlRenderer(h.Target);
            // 640 × 520: wider than a cell and than a tile.
            var big = Kept(p => { p.MoveTo(20, 20); p.LineTo(660, 20); p.LineTo(660, 540); p.LineTo(20, 540); p.Close(); });
            var list = Cleared(Rgba.Black);
            list.Push(DrawOpKind.PushClip).Rect = new RectF(0, 0, 600, 560);
            PathOp(list, big, PaintSpec.Fill(Rgba.White));
            list.Push(DrawOpKind.Pop);
            r.Draw(list);
            var px = h.Read();
            foreach (var (x, y) in ((int, int)[])[(20, 20), (511, 300), (512, 300), (599, 539), (300, 531), (300, 532)])
                Check(Coverage(px, 700, x, y) > 0.99, $"({x}, {y}) covered");
            foreach (var (x, y) in ((int, int)[])[(19, 300), (600, 300), (650, 300), (300, 540), (300, 19)])
                Check(Coverage(px, 700, x, y) < 0.01, $"({x}, {y}) empty: outside the path or the clip");
            Check(r._paths.Transients > 0, "it went through the transient texture");

            // A linear gradient from white at y 20 to black at y 540, on the same path.
            var g = Cleared(Rgba.Black);
            ref var op = ref PathOp(g, big, PaintSpec.Fill(Rgba.White));
            op.Shading = new Shading { Present = true, Type = GradientType.Linear, Start = new Vector2(0, 20), End = new Vector2(0, 540), ColorStart = g.AddColors([Rgba.White, Rgba.Black]), ColorCount = 2 };
            r.Draw(g);
            var gp = h.Read();
            Check(gp[(30 * 700 + 300) * 4] > 240 && gp[(530 * 700 + 300) * 4] < 15, $"the gradient runs from white to black down the path ({gp[(30 * 700 + 300) * 4]}, {gp[(530 * 700 + 300) * 4]})");
            Check(Math.Abs(gp[(280 * 700 + 300) * 4] - 128) <= 3, $"and is halfway in sRGB values halfway down ({gp[(280 * 700 + 300) * 4]})");
            Check(h.Error() == 0 && r.GlError() == 0, "no GL error");
        });

        run("GL paths: an empty path, a lone move, a non-finite number, a zero-area outline and a path outside the clip draw nothing", () =>
        {
            using var h = Open(48, 32);
            if (h is null) return;
            using var r = new GlRenderer(h.Target);
            var list = Cleared(new Rgba(10, 20, 30));
            PathOp(list, Kept(_ => { }), PaintSpec.Fill(Rgba.White));
            PathOp(list, Kept(p => p.MoveTo(5, 5)), PaintSpec.Fill(Rgba.White));
            PathOp(list, Kept(p => { p.MoveTo(5, 5); p.LineTo(float.NaN, 9); p.LineTo(20, 20); }), PaintSpec.Fill(Rgba.White));
            PathOp(list, Kept(p => { p.MoveTo(5, 5); p.LineTo(30, 5); }), PaintSpec.Fill(Rgba.White));            // a fill of no area
            PathOp(list, Kept(p => { p.MoveTo(100, 100); p.LineTo(140, 100); p.LineTo(140, 140); }), PaintSpec.Fill(Rgba.White));   // off the target
            PathOp(list, Payload(p => { p.MoveTo(5, 5); p.LineTo(30, 5); p.LineTo(30, float.PositiveInfinity); }), PaintSpec.Fill(Rgba.White));
            r.Draw(list);
            Check(AllAre(h.Read(), 10, 20, 30) && r.LastFrameDraws == 0, "nothing drawn, no draw call");
            Check(h.Error() == 0 && r.GlError() == 0, "no GL error");
        });

        // ── The cache ────────────────────────────────────────────────────────

        run("GL paths: an unchanged scene is drawn from its cells again, and byte-identically with the cache dropped", () =>
        {
            var (list, w, hgt) = Scene();
            using var h = Open(w, hgt);
            if (h is null) return;
            using var r = new GlRenderer(h.Target);
            r.Draw(list);
            var first = h.Read();
            long fans = r._paths.FanMisses, cells = r._paths.CellMisses, renders = r._paths.Renders, transients = r._paths.Transients;
            Check(fans >= 6 && cells >= 6, $"the first frame built its fans ({fans}) and cells ({cells})");
            r.Draw(list);
            Check(h.Read().AsSpan().SequenceEqual(first), "the second frame is byte-identical");
            Check(r._paths.FanMisses == fans && r._paths.CellMisses == cells, "and built nothing");
            Check(r._paths.Renders - renders == r._paths.Transients - transients, "its only stencil passes were the transient path's");
            for (int i = 0; i < 3; i++)
            {
                r.DropPaths();
                r.Draw(list);
                Check(h.Read().AsSpan().SequenceEqual(first), $"dropped before frame {i + 3}: byte-identical");
            }
            Check(r._paths.FanMisses == 4 * fans, "each drop built every fan again");

            // A whole-pixel move draws from the same cell; a quarter-pixel move makes the next phase's.
            long before = r._paths.CellMisses;
            r.Draw(Moved(3, 2));
            Check(r._paths.CellMisses == before, "moved by whole pixels: the cell is reused");
            r.Draw(Moved(3.25f, 2));
            Check(r._paths.CellMisses == before + 1, "moved by a quarter pixel: a cell of its own");

            static DrawList Moved(float x, float y)
            {
                var moved = Cleared(Rgba.Black);
                moved.Push(DrawOpKind.PushTransform).Matrix = Matrix3x2.CreateTranslation(x, y);
                PathOp(moved, Icon, Stroke(Rgba.White, 2, StrokeCap.Round, StrokeJoin.Round));
                moved.Push(DrawOpKind.Pop);
                return moved;
            }
        });

        run("GL paths: fans unused for 120 frames are dropped; the page and the vertex buffer, when full, give up old entries and draw as a fresh cache does", () =>
        {
            using var h = Open(256, 256);
            if (h is null) return;
            using var r = new GlRenderer(h.Target);
            using var fresh = new GlRenderer(h.Target);
            r._paths.VertexBudget = 4096;   // a small buffer: blocks are taken back from fans not drawn this frame
            // 200 frames of 24 new paths each, ~100 px a side: more cells than the page holds, more vertices than the budget.
            var rng = new Random(8);
            for (int frame = 0; frame < 200; frame++)
            {
                var list = Cleared(Rgba.Black);
                for (int i = 0; i < 24; i++)
                {
                    float x = rng.Next(0, 150), y = rng.Next(0, 150), s = 60 + rng.Next(0, 40), turn = rng.NextSingle() * 6;
                    list.Push(DrawOpKind.PushTransform).Matrix = Matrix3x2.CreateTranslation(x, y);
                    PathOp(list, Kept(p => p.AddArc(new RectF(0, 0, s, s * 0.8f), turn * 60, 200 + turn * 20)),
                        i % 3 == 0 ? PaintSpec.Fill(new Rgba(255, 255, 255, 120)) : Stroke(new Rgba(255, 255, 255, 120), 3 + i % 4, StrokeCap.Round, StrokeJoin.Round));
                    list.Push(DrawOpKind.Pop);
                }
                r.Draw(list);
                if (frame % 20 != 19) continue;
                var mine = h.Read();
                fresh.DropPaths();
                fresh.Draw(list);
                Check(h.Read().AsSpan().SequenceEqual(mine), $"frame {frame}: byte-identical to a fresh cache");
            }
            Check(r._paths.CellDrops > 100, $"cells were taken back ({r._paths.CellDrops})");
            Check(r._paths.FanDrops > 100, $"fans were dropped ({r._paths.FanDrops})");
            // Past its budget the buffer grows only to what one frame's fans need, not with every frame's new paths.
            Check(r._paths.VertexCapacity <= 4 * 4096 && r._paths.BufferGrows <= 2, $"the buffer grew {r._paths.BufferGrows} times, to {r._paths.VertexCapacity} vertices");
            // Unused for 121 frames, every fan goes.
            var empty = Cleared(Rgba.Black);
            for (int i = 0; i < 122; i++) r.Draw(empty);
            Check(r._paths.FanFirst == 0, "unused for 120 frames: every fan dropped");
            Check(h.Error() == 0 && r.GlError() == 0, "no GL error");
        });

        // ── Mask blur (section 10) ───────────────────────────────────────────

        run("GL paths: a path's mask blur is its coverage blurred by the Gaussian, halved or not, reaching into the clip from outside it", () =>
        {
            using var h = Open(160, 96);
            if (h is null) return;
            using var r = new GlRenderer(h.Target);
            var square = Kept(p => { p.MoveTo(40, 8); p.LineTo(120, 8); p.LineTo(120, 88); p.LineTo(40, 88); p.Close(); });
            foreach (float sigma in (float[])[1.5f, 2.5f, 6.5f])
            {
                var list = Cleared(Rgba.Black);
                PathOp(list, square, PaintSpec.Fill(Rgba.White)).MaskBlurSigma = sigma;
                long passes = r.BlurPasses;
                r.Draw(list);
                var px = h.Read();
                // The square's coverage times the Gaussian, across and down: within 2/255 beyond a byte's step.
                double down = GlRendererTests.Cdf((48.5 - 8) / sigma) - GlRendererTests.Cdf((48.5 - 88) / sigma);
                for (int x = 40 - (int)(3 * sigma) - 2; x < 40 + (int)(3 * sigma) + 2; x++)
                {
                    double want = (GlRendererTests.Cdf((x + 0.5 - 40) / sigma) - GlRendererTests.Cdf((x + 0.5 - 120) / sigma)) * down;
                    double got = Coverage(px, 160, x, 48);
                    Check(Math.Abs(got - want) <= 2.0 / 255 + GlRendererTests.Quantum(want), $"σ {sigma} at x {x}: {got:0.0000}, the Gaussian's {want:0.0000}");
                }
                Check(Coverage(px, 160, 40 - (int)MathF.Ceiling(3 * sigma) - 2, 48) == 0, $"σ {sigma}: nothing beyond its reach");
                int halvings = sigma > 4f ? 1 : 0;
                Check(r.BlurPasses - passes == 2 + halvings, $"σ {sigma}: {halvings} halvings and two passes, not {r.BlurPasses - passes}");
            }

            // A path larger than a cell, wholly left of the clip: its blur still reaches into it.
            var wide = Kept(p => { p.MoveTo(-400, 8); p.LineTo(120, 8); p.LineTo(120, 88); p.LineTo(-400, 88); p.Close(); });
            var clipped = Cleared(Rgba.Black);
            clipped.Push(DrawOpKind.PushClip).Rect = new RectF(124, 0, 160, 96);
            PathOp(clipped, wide, PaintSpec.Fill(Rgba.White)).MaskBlurSigma = 2.5f;
            clipped.Push(DrawOpKind.Pop);
            r.Draw(clipped);
            var cp = h.Read();
            for (int x = 124; x < 130; x++)
            {
                double want = 1 - GlRendererTests.Cdf((x + 0.5 - 120) / 2.5);
                double got = Coverage(cp, 160, x, 48);
                Check(Math.Abs(got - want) <= 2.0 / 255 + GlRendererTests.Quantum(want), $"the clipped tail at x {x}: {got:0.0000}, the Gaussian's {want:0.0000}");
            }
            Check(Coverage(cp, 160, 118, 48) == 0, "nothing outside the clip");

            // Steady frames make no target and allocate nothing.
            var steady = Cleared(Rgba.Black);
            PathOp(steady, square, Stroke(Rgba.White, 3, StrokeCap.Round, StrokeJoin.Round)).MaskBlurSigma = 3f;
            for (int i = 0; i < 20; i++) r.Draw(steady);
            long made = r.TargetsMade, before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 100; i++) r.Draw(steady);
            long drawn = GC.GetAllocatedBytesForCurrentThread() - before;
            Check(drawn == 0 && r.TargetsMade == made, $"steady: {drawn} bytes and {r.TargetsMade - made} targets over 100 frames");
            Check(h.Error() == 0 && r.GlError() == 0, "no GL error");
        });

        run("GL paths: steady frames of icons, a spinner and a chart allocate nothing; nor do frames whose payload path changes each frame", () =>
        {
            var rt = BibuiRuntime.Create();
            rt.SetBuild(() =>
            {
                var page = rt.Column().Sized(Size.Fill, Size.Fill);
                using (rt.Parent(page))
                {
                    var row = rt.Row();
                    using (rt.Parent(row))
                        foreach (string name in (string[])["x", "check", "search", "x", "check"]) rt.Icon(name, 18);
                    rt.Spinner();
                }
                return page;
            }, TestBuild.Window(240, 80));
            using var h = Open(240, 80);
            if (h is null) return;
            using var r = new GlRenderer(h.Target);
            for (int i = 0; i < 3; i++) { rt.Step(); r.Draw(rt.DrawList); }
            Check(r._paths.FanMisses >= 4, $"the icons and the spinner are paths ({r._paths.FanMisses} fans)");
            var pixels = h.Read();
            int lit = 0;
            for (int i = 0; i < pixels.Length; i += 4) if (Math.Abs(pixels[i] - pixels[4]) > 40) lit++;
            Check(lit > 200, $"and they drew ({lit} px)");
            for (int i = 0; i < 20; i++) r.Draw(rt.DrawList);
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 200; i++) r.Draw(rt.DrawList);
            long drawn = GC.GetAllocatedBytesForCurrentThread() - before;
            Check(drawn == 0, $"steady: drawing allocated {drawn} bytes over 200 frames");

            // Stepped: the spinner's arc is a new kept path every frame, a fan and a cell each frame.
            long misses = r._paths.FanMisses;
            drawn = 0;
            for (int i = 0; i < 200; i++)
            {
                rt.Step();
                long at = GC.GetAllocatedBytesForCurrentThread();
                r.Draw(rt.DrawList);
                if (i >= 50) drawn += GC.GetAllocatedBytesForCurrentThread() - at;
            }
            Check(r._paths.FanMisses - misses >= 150, $"the spinner's arc built a fan each frame ({r._paths.FanMisses - misses} in 200)");
            Check(drawn == 0, $"stepped: drawing allocated {drawn} bytes over 150 frames");

            // A payload path that changes every frame: a fan and a cell each frame, the old ones aging out.
            var list = Cleared(Rgba.Black);
            var chart = new VectorPath();
            for (int frame = 0; frame < 400; frame++)
            {
                if (frame == 200) before = GC.GetAllocatedBytesForCurrentThread();
                list.Reset();
                list.Push(DrawOpKind.Clear).Color = Rgba.Black;
                chart.Rewind();
                chart.MoveTo(10, 40);
                for (int i = 1; i < 12; i++) chart.LineTo(10 + i * 18, 40 + 25 * MathF.Sin(frame * 0.1f + i));
                PathOp(list, chart, Stroke(Rgba.White, 2, StrokeCap.Round, StrokeJoin.Round), kept: false);
                r.Draw(list);
            }
            drawn = GC.GetAllocatedBytesForCurrentThread() - before;
            Check(drawn == 0, $"changing: drawing allocated {drawn} bytes over 200 frames");
            Check(r._paths.Fans.Count < 200, $"the fans aged out and their nodes were reused ({r._paths.Fans.Count - 1} nodes)");
        });
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    // An icon of the registry's shape: an X and a check, 24 units, stroked.
    static readonly VectorPath Icon = Kept(p => { p.MoveTo(4, 4); p.LineTo(20, 20); p.MoveTo(20, 4); p.LineTo(4, 20); p.MoveTo(6, 12); p.LineTo(10, 16); p.LineTo(18, 8); });

    // A scene of paths of every kind: icons stroked at two positions, a fill,
    // a ring of curves, an even-sized star, a dashed line, a gradient, and one
    // larger than a cell (transient).
    static (DrawList List, int Width, int Height) Scene()
    {
        var list = Cleared(Rgba.Black);
        list.Push(DrawOpKind.PushTransform).Matrix = Matrix3x2.CreateTranslation(10, 10);
        PathOp(list, Icon, Stroke(Rgba.White, 2, StrokeCap.Round, StrokeJoin.Round));
        list.Push(DrawOpKind.Pop);
        list.Push(DrawOpKind.PushTransform).Matrix = Matrix3x2.CreateTranslation(40.5f, 10);
        PathOp(list, Icon, Stroke(new Rgba(200, 120, 40), 2, StrokeCap.Round, StrokeJoin.Round));
        list.Push(DrawOpKind.Pop);
        PathOp(list, Star(100, 30, 22), PaintSpec.Fill(Rgba.White));
        PathOp(list, Kept(p => p.AddArc(new RectF(140, 10, 190, 50), 30, 300)), Stroke(Rgba.White, 5, StrokeCap.Round, StrokeJoin.Miter));
        PathOp(list, Kept(p => { p.MoveTo(200, 10); p.QuadTo(260, 0, 250, 50); p.CubicTo(230, 60, 210, 30, 200, 10); }), PaintSpec.Fill(new Rgba(80, 200, 255, 200)));
        list.Push(DrawOpKind.PushTransform).Matrix = Matrix3x2.CreateRotation(0.4f) * Matrix3x2.CreateTranslation(60, 80);
        PathOp(list, Star(0, 0, 20), Stroke(Rgba.White, 3, StrokeCap.Butt, StrokeJoin.Bevel));
        list.Push(DrawOpKind.Pop);
        ref var dashed = ref list.Push(DrawOpKind.Line);
        (dashed.A, dashed.B, dashed.C, dashed.D, dashed.Paint) = (10, 120, 250, 120, PaintSpec.Stroke(Rgba.White, 2));
        (dashed.Dashed, dashed.Dash) = (true, new DashPattern(6, 3));
        ref var g = ref PathOp(list, Payload(p => { p.MoveTo(10, 130); p.LineTo(300, 130); p.LineTo(300, 290); p.LineTo(10, 290); p.Close(); }), PaintSpec.Fill(Rgba.White), kept: false);
        g.Shading = new Shading { Present = true, Type = GradientType.Radial, Start = new Vector2(150, 200), End = new Vector2(150, 200), Radius = 120, ColorStart = list.AddColors([Rgba.White, new Rgba(0, 0, 80)]), ColorCount = 2 };
        return (list, 320, 300);
    }

    static GlHarness? Open(int width, int height)
    {
        var h = GlHarness.Open(width, height);
        if (h is null) Console.WriteLine("         (no EGL with OpenGL ES 3 on this machine: not run)");
        return h;
    }

    static DrawList Cleared(Rgba color)
    {
        var list = new DrawList();
        list.Push(DrawOpKind.Clear).Color = color;
        return list;
    }

    static VectorPath Kept(Action<VectorPath> build)
    {
        var path = new VectorPath { Kept = true };
        build(path);
        return path;
    }

    static VectorPath Payload(Action<VectorPath> build)
    {
        var path = new VectorPath();
        build(path);
        return path;
    }

    // A five-pointed star, drawn in one stroke through every second point: it crosses itself.
    static VectorPath Star(float cx, float cy, float radius) => Kept(p =>
    {
        for (int i = 0; i < 5; i++)
        {
            float a = -MathF.PI / 2 + i * 4 * MathF.PI / 5;
            float x = cx + radius * MathF.Cos(a), y = cy + radius * MathF.Sin(a);
            if (i == 0) p.MoveTo(x, y);
            else p.LineTo(x, y);
        }
        p.Close();
    });

    static PaintSpec Stroke(Rgba color, float width, StrokeCap cap, StrokeJoin join) =>
        new() { Color = color, Style = PaintStyle.Stroke, StrokeWidth = width, StrokeCap = cap, StrokeJoin = join, IsAntialias = true };

    // A path op naming a kept path, or carrying the path's verbs and args.
    static ref DrawOp PathOp(DrawList list, VectorPath path, PaintSpec paint, bool kept = true)
    {
        int resource = -1, start = 0, start2 = 0;
        if (kept) resource = list.AddPath(path);
        else (start, start2) = (list.AddVerbs(path.Verbs), list.AddFloats(path.Args));
        ref var op = ref list.Push(DrawOpKind.Path);
        (op.Resource, op.Paint) = (resource, paint);
        if (!kept) (op.Start, op.Count, op.Start2, op.Count2) = (start, path.Verbs.Length, start2, path.Args.Length);
        return ref op;
    }

    static ref DrawOp Rect(DrawList list, RectF rect, PaintSpec paint, float rx = 0, float ry = 0)
    {
        ref var op = ref list.Push(DrawOpKind.Rect);
        (op.Rect, op.Paint, op.A, op.B) = (rect, paint, rx, ry);
        return ref op;
    }

    // A pixel's coverage of white over black, in linear light.
    static double Coverage(byte[] rgba, int width, int x, int y) => GlHarness.Linear(rgba[(y * width + x) * 4]);

    static bool AllAre(byte[] rgba, byte r, byte g, byte b)
    {
        for (int i = 0; i < rgba.Length; i += 4)
            if (rgba[i] != r || rgba[i + 1] != g || rgba[i + 2] != b) return false;
        return true;
    }

    static void Check(bool value, string message)
    {
        if (!value) throw new Exception(message);
    }
}

using System.Numerics;
using Bibui.Core;
using Bibui.Core.Draw;
using Bibui.Core.Runtime;
using Bibui.Gl;
using Size = Bibui.Core.Size;

/// <summary>
/// The GL renderer's paths (#144, section 9), drawn with no window on a
/// surfaceless GLES 3.0 context (<see cref="GlHarness"/>): stencil-then-cover
/// into coverage cells, the covers carried out by the submit from the GPU
/// frame's commands. Each case is checked by what it should show, white on
/// black read back as coverage: the fill rules, strokes' joins and caps,
/// curves at several scales, dashes, gradients and paths larger than a cell.
/// Then the cache: reused, dropped and full, with pixels identical each way,
/// and steady frames that allocate nothing. What is data (which commands, how
/// many covers) is <see cref="GpuFrameTests"/>'s, with no context.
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

            // The pass itself, data in and a cell out, its commands carried out: even-odd opens the centre.
            foreach (var (rule, centre) in ((PathFillRule, bool)[])[(PathFillRule.NonZero, true), (PathFillRule.EvenOdd, false)])
            {
                var input = new PathInput { Kept = star, Rule = rule, Transform = Matrix3x2.Identity, Visible = new PixelRect(0, 0, 96, 96) };
                int from = GpuFrame.CountOf<GpuCommand>(r._frame.Commands);
                var cell = GpuPaths.CellFrom(r._frame, r._frame.Paths, input);
                Check(cell.W > 0 && !cell.Transient && cell.Texture == GpuTexture.RefPathPage, $"{rule}: a cell of the page");
                SubmitPaths(r, h, from);
                var texels = h.ReadR8(r._paths.Page, cell.U, cell.V, cell.W, cell.H);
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
            Check(r._frame.Paths.FanNodes >= 3, "a fan for each scale");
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
            Check(r._frame.Paths.Transients > 0, "it went through the transient texture");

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

        run("GL paths: a path's mask blur is its coverage times the Gaussian, halved or not; a path outside the clip blurs its tail into it", () =>
        {
            using var h = Open(128, 128);
            if (h is null) return;
            using var r = new GlRenderer(h.Target);
            var square = Kept(p => { p.MoveTo(48, 48); p.LineTo(80, 48); p.LineTo(80, 80); p.LineTo(48, 80); p.Close(); });
            // A square's blur, separably, in coverage; a byte's step and 2/255 off it at most, everywhere.
            static (double Worst, int X, int Y) Off(byte[] px, int width, int height, float x0, float y0, float x1, float y1, float sigma, float clipX0)
            {
                (double worst, int wx, int wy) = (0, 0, 0);
                for (int y = 0; y < height; y++)
                    for (int x = 0; x < width; x++)
                    {
                        double want = x < clipX0 ? 0 : (GlRendererTests.Cdf((x + 0.5 - x0) / sigma) - GlRendererTests.Cdf((x + 0.5 - x1) / sigma))
                            * (GlRendererTests.Cdf((y + 0.5 - y0) / sigma) - GlRendererTests.Cdf((y + 0.5 - y1) / sigma));
                        double off = Math.Abs(Coverage(px, width, x, y) - want) - GlRendererTests.Quantum(want);
                        if (off > worst) (worst, wx, wy) = (off, x, y);
                    }
                return (worst, wx, wy);
            }
            foreach (float sigma in (float[])[1.5f, 2.5f, 6.5f])
            {
                var list = Cleared(Rgba.Black);
                PathOp(list, square, PaintSpec.Fill(Rgba.White)).MaskBlurSigma = sigma;
                r.Draw(list);
                var (worst, wx, wy) = Off(h.Read(), 128, 128, 48, 48, 80, 80, sigma, 0);
                Check(worst <= 2.0 / 255, $"σ {sigma}: off the Gaussian by {worst * 255:0.00}/255 beyond a byte's step at ({wx}, {wy})");
            }

            // Wholly left of the clip by 4 px: its tail is drawn inside the clip, and nothing outside it.
            var left = Kept(p => { p.MoveTo(24, 48); p.LineTo(60, 48); p.LineTo(60, 80); p.LineTo(24, 80); p.Close(); });
            var clipped = Cleared(Rgba.Black);
            clipped.Push(DrawOpKind.PushClip).Rect = new RectF(64, 0, 128, 128);
            PathOp(clipped, left, PaintSpec.Fill(Rgba.White)).MaskBlurSigma = 3f;
            clipped.Push(DrawOpKind.Pop);
            r.Draw(clipped);
            var cp = h.Read();
            var (cw, cx, cy) = Off(cp, 128, 128, 24, 48, 60, 80, 3f, 64);
            Check(cw <= 2.0 / 255 && Coverage(cp, 128, 64, 64) > 0.05, $"left of the clip: off the Gaussian's tail by {cw * 255:0.00}/255 at ({cx}, {cy}); {Coverage(cp, 128, 64, 64):0.000} at the clip's edge");

            // A colour and a gradient paint the blurred coverage as they paint the cell.
            var coloured = Cleared(Rgba.Black);
            PathOp(coloured, square, PaintSpec.Fill(new Rgba(255, 128, 0))).MaskBlurSigma = 2.5f;
            r.Draw(coloured);
            var kp = h.Read();
            int at = (64 * 128 + 64) * 4;
            Check(kp[at] == 255 && Math.Abs(kp[at + 1] - 128) <= 1 && kp[at + 2] == 0, $"the paint's colour inside: ({kp[at]}, {kp[at + 1]}, {kp[at + 2]})");
            int edge = (64 * 128 + 48) * 4;
            double share = GlRendererTests.Cdf(0.5 / 2.5) - GlRendererTests.Cdf((48.5 - 80) / 2.5);
            Check(Math.Abs(kp[edge] - 255 * share) <= 2 && Math.Abs(kp[edge + 1] - 128 * share) <= 2, $"and the Gaussian's share of it at the edge: ({kp[edge]}, {kp[edge + 1]}), {255 * share:0.0} and {128 * share:0.0}");

            // Steady frames of a blurred stroke allocate nothing and make no target.
            var stroked = Cleared(Rgba.Black);
            PathOp(stroked, Kept(p => { p.MoveTo(20, 100); p.CubicTo(40, 60, 80, 120, 110, 90); }), Stroke(Rgba.White, 3, StrokeCap.Round, StrokeJoin.Round)).MaskBlurSigma = 5f;
            for (int i = 0; i < 10; i++) r.Draw(stroked);
            uint next = h.NextTextureName();
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 100; i++) r.Draw(stroked);
            long drawn = GC.GetAllocatedBytesForCurrentThread() - before;
            Check(drawn == 0 && h.NextTextureName() == next, $"steady: {drawn} bytes over 100 frames; no target made");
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

        run("GL paths: a cell's neighbours on the page never show: its quad's margin samples nothing outside the cell", () =>
        {
            // Two 32 × 32 squares: cells of one class, side by side on the page's first shelf.
            using var h = Open(128, 64);
            if (h is null) return;
            using var r = new GlRenderer(h.Target);
            VectorPath Square() => Kept(p => { p.MoveTo(0, 0); p.LineTo(32, 0); p.LineTo(32, 32); p.LineTo(0, 32); p.Close(); });
            var a = Square();
            var b = Square();
            DrawList At(params (VectorPath Path, float X)[] paths)
            {
                var list = Cleared(Rgba.Black);
                foreach (var (path, x) in paths)
                {
                    list.Push(DrawOpKind.PushTransform).Matrix = Matrix3x2.CreateTranslation(x, 16);
                    PathOp(list, path, PaintSpec.Fill(Rgba.White));
                    list.Push(DrawOpKind.Pop);
                }
                return list;
            }
            r.Draw(At((a, 8), (b, 80)));
            // B alone, its cell's left neighbour A's full column: nothing of it beside B.
            r.Draw(At((b, 80)));
            var px = h.Read();
            for (int y = 10; y < 54; y++)
            {
                Check(Coverage(px, 128, 79, y) == 0 && Coverage(px, 128, 112, y) == 0, $"row {y}: nothing beside the cell ({Coverage(px, 128, 79, y):0.00}, {Coverage(px, 128, 112, y):0.00})");
                if (y >= 16 && y < 48) Check(Coverage(px, 128, 80, y) == 1 && Coverage(px, 128, 111, y) == 1, $"row {y}: the cell's own edges whole");
            }
            for (int x = 76; x < 116; x++) Check(Coverage(px, 128, x, 15) == 0 && Coverage(px, 128, x, 48) == 0, $"column {x}: nothing above or below the cell");
            Check(Coverage(px, 128, 20, 30) == 0, "and A is not drawn");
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
            var paths = r._frame.Paths;
            long fans = paths.FanMisses, cells = paths.CellMisses, covers = paths.Covers, transients = paths.Transients;
            Check(fans >= 6 && cells >= 6, $"the first frame built its fans ({fans}) and cells ({cells})");
            r.Draw(list);
            Check(h.Read().AsSpan().SequenceEqual(first), "the second frame is byte-identical");
            Check(paths.FanMisses == fans && paths.CellMisses == cells, "and built nothing");
            Check(paths.Covers - covers == paths.Transients - transients, "its only covers were the transient path's");
            for (int i = 0; i < 3; i++)
            {
                r.DropPaths();
                r.Draw(list);
                Check(h.Read().AsSpan().SequenceEqual(first), $"dropped before frame {i + 3}: byte-identical");
            }
            Check(paths.FanMisses == 4 * fans, "each drop built every fan again");

            // A whole-pixel move draws from the same cell; a quarter-pixel move makes the next phase's.
            long before = paths.CellMisses;
            r.Draw(Moved(3, 2));
            Check(paths.CellMisses == before, "moved by whole pixels: the cell is reused");
            r.Draw(Moved(3.25f, 2));
            Check(paths.CellMisses == before + 1, "moved by a quarter pixel: a cell of its own");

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
            var paths = r._frame.Paths;
            paths.VertexBudget = 4096;   // a small buffer: blocks are taken back from fans not drawn this frame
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
            Check(paths.CellDrops > 100, $"cells were taken back ({paths.CellDrops})");
            Check(paths.FanDrops > 100, $"fans were dropped ({paths.FanDrops})");
            // Past its budget the buffer grows only to what one frame's fans need, not with every frame's new paths.
            Check(paths.VertexCapacity <= 4 * 4096 && paths.BufferGrows <= 3, $"the buffer was made and grew {paths.BufferGrows} times, to {paths.VertexCapacity} vertices");
            // Unused for 121 frames, every fan goes.
            var empty = Cleared(Rgba.Black);
            for (int i = 0; i < 122; i++) r.Draw(empty);
            Check(paths.FanFirst is null, "unused for 120 frames: every fan dropped");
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
            Check(r._frame.Paths.FanMisses >= 4, $"the icons and the spinner are paths ({r._frame.Paths.FanMisses} fans)");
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
            // Once fans age out (120 frames), their nodes and blocks are reused: nothing more is made.
            long misses = r._frame.Paths.FanMisses;
            drawn = 0;
            for (int i = 0; i < 600; i++)
            {
                rt.Step();
                long at = GC.GetAllocatedBytesForCurrentThread();
                r.Draw(rt.DrawList);
                if (i >= 450) drawn += GC.GetAllocatedBytesForCurrentThread() - at;
            }
            Check(r._frame.Paths.FanMisses - misses >= 500, $"the spinner's arc built a fan each frame ({r._frame.Paths.FanMisses - misses} in 600)");
            Check(drawn == 0, $"stepped: drawing allocated {drawn} bytes over 150 frames, once fans aged out");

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
            Check(r._frame.Paths.FanNodes < 200, $"the fans aged out and their nodes were reused ({r._frame.Paths.FanNodes} nodes)");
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

    // A pixel's coverage of white over black: the framebuffer stores sRGB values, blended in them.
    static double Coverage(byte[] rgba, int width, int x, int y) => rgba[(y * width + x) * 4] / 255.0;

    // The path commands the frame holds from command `from` on, carried out
    // as the submit carries them out: for a test of the pass on its own.
    static void SubmitPaths(GlRenderer r, GlHarness h, int from)
    {
        var f = r._frame;
        foreach (ref readonly var c in GpuFrame.All<GpuCommand>(f.Commands)[from..])
        {
            switch (c.Kind)
            {
                case GpuCommandKind.GrowPathVertices: GlPaths.Grow(r._paths, h.Gl, c.Count, c.First); break;
                case GpuCommandKind.UploadPathVertices:
                    GlPaths.Upload(r._paths, h.Gl, c.First, System.Runtime.InteropServices.MemoryMarshal.Cast<byte, Vector2>(f.Bytes.Span(f.Bytes.BytesSince(0)).Slice(c.Start, c.Count * 8)));
                    break;
                case GpuCommandKind.CoverPaths:
                    foreach (ref readonly var cover in GpuFrame.All<GpuCover>(f.Covers).Slice(c.First, c.Count)) GlPaths.Cover(r._paths, h.Gl, cover);
                    break;
            }
        }
    }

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

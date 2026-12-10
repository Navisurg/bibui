using Bibui.Core;
using Bibui.Core.Draw;
using Bibui.Gl;

/// <summary>
/// The GL renderer's layers and blur (#144, sections 10 and 13), drawn with no
/// window on the Wayland platform's surfaceless EGL (llvmpipe), as the rest of
/// its pixel tests are; run by <c>gl-pixel-tests --checks</c> (moved here from
/// the runtime tests, #161, #165): blur against the Gaussian at
/// edges and at fractional sigmas, each blend mode against its formula, colour
/// matrices, nested layers, all in sRGB values (#164: linear light for text
/// only); a scrim through every kind of layer as Skia draws it; and the pooled
/// targets reused with nothing allocated in steady frames. Which layers,
/// passes and targets a list makes is <see cref="GpuFrameTests"/>'s, as data.
/// </summary>
static partial class GlRendererTests
{
    public static void RegisterLayers(Action<string, Action> run)
    {
        // ── Blur ─────────────────────────────────────────────────────────────

        run("GL renderer: a backdrop blur of an edge is the Gaussian's CDF at fractional sigmas, halved or not", () =>
        {
            using var h = Open(160, 64);
            if (h is null) return;
            using var r = new GlRenderer(h.Target);
            foreach (float sigma in (float[])[0.7f, 1.5f, 2.5f, 4f, 6.5f, 11f])
            {
                var list = Cleared(Rgba.Black);
                Rect(list, new RectF(80, 0, 160, 64), PaintSpec.Fill(Rgba.White));
                Backdrop(list, new PixelRect(0, 0, 160, 64), new RectF(8, 8, 152, 56), sigma);
                r.Draw(list);
                var px = h.Read();
                // Halved (σ over 4) or not, within 2/255 of the CDF beyond a byte's step: a blur sums sRGB values.
                const double tolerance = 2.0 / 255;
                double worst = 0;
                for (int x = 80 - (int)(3 * sigma) - 2; x < 80 + (int)(3 * sigma) + 2; x++)
                {
                    double want = Cdf((x + 0.5 - 80) / sigma);
                    double got = Coverage(px, 160, x, 32);
                    worst = Math.Max(worst, Math.Abs(got - want) - Quantum(want));
                }
                Check(worst <= tolerance, $"σ {sigma}: off the CDF by {worst * 255:0.00}/255 beyond a byte's step");
                Check(Coverage(px, 160, 4, 32) == 0 && Coverage(px, 160, 156, 32) == 1, $"σ {sigma}: nothing drawn outside the op's rect");
            }
            Check(r.GlError() == 0, "no GL error");
        });

        run("GL renderer: beyond its region a backdrop is transparent; an image blur spreads its texture into transparency", () =>
        {
            using var h = Open(128, 64);
            if (h is null) return;
            using var r = new GlRenderer(h.Target);
            const float Sigma = 2.5f;
            var list = Cleared(new Rgba(0, 0, 0, 0));
            Rect(list, new RectF(32, 16, 96, 48), PaintSpec.Fill(Rgba.White));
            Backdrop(list, new PixelRect(32, 16, 96, 48), new RectF(0, 0, 128, 64), Sigma);
            r.Draw(list);
            var px = h.Read();
            for (int x = 20; x < 32; x++)
            {
                double want = Cdf((x + 0.5 - 32) / Sigma), got = px[(32 * 128 + x) * 4 + 3] / 255.0;
                Check(Math.Abs(got - want) <= 2.0 / 255, $"backdrop, alpha at x {x}: {got:0.0000}, the CDF {want:0.0000}");
            }

            var white = new byte[16 * 16 * 4];
            Array.Fill(white, (byte)255);
            var t = r.CreateTexture(TextureFormat.RGBA8, TextureKind.Static, 16, 16, white);
            foreach (float sigma in (float[])[1.5f, 2.5f, 6f])
            {
                var image = Cleared(Rgba.Black);
                ref var op = ref image.Push(DrawOpKind.Texture);
                (op.Texture, op.Rect, op.Paint, op.ImageBlurSigma) = (t, new RectF(40, 24, 56, 40), new PaintSpec { Color = Rgba.Black }, sigma);
                r.Draw(image);
                var ip = h.Read();
                const double tolerance = 2.0 / 255;
                for (int x = 20; x < 76; x++)
                {
                    double want = (Cdf((x + 0.5 - 40) / sigma) - Cdf((x + 0.5 - 56) / sigma)) * (Cdf((32.5 - 24) / sigma) - Cdf((32.5 - 40) / sigma));
                    double got = Coverage(ip, 128, x, 32);
                    Check(Math.Abs(got - want) <= tolerance + Quantum(want), $"image blur σ {sigma} at x {x}: {got:0.0000}, the Gaussian's {want:0.0000}");
                }
                Check(Coverage(ip, 128, 40 - (int)(3 * sigma) - 6, 32) == 0, $"σ {sigma}: transparent beyond its reach");
            }
            Check(r.GlError() == 0, "no GL error");
        });

        run("GL renderer: a blur reads nothing past its extent, though its pooled targets hold white there and a halving leaves the full-size source above it", () =>
        {
            using var h = Open(160, 160);
            if (h is null) return;
            using var r = new GlRenderer(h.Target);
            // Dirties a pooled target of each size the blurs below take (64², 128², 256²): white over all of it.
            var dirty = Cleared(Rgba.Black);
            foreach (int side in (int[])[160, 128, 64])
            {
                ref var clip = ref dirty.Push(DrawOpKind.PushClip);
                clip.Rect = new RectF(0, 0, side, side);
                Opacity(dirty, 254);
                Rect(dirty, new RectF(0, 0, 160, 160), PaintSpec.Fill(Rgba.White));
                dirty.Push(DrawOpKind.Pop);
                dirty.Push(DrawOpKind.Pop);
            }
            // σ 3 is not halved; σ 6 is halved once and σ 11 twice, so the down pass reads a target whose rows past the halved extent are the source's.
            foreach (float sigma in (float[])[3f, 6f, 11f])
            {
                r.Draw(dirty);
                var list = Cleared(new Rgba(0, 0, 0, 0));
                Rect(list, new RectF(64, 64, 96, 96), PaintSpec.Fill(Rgba.White));
                Backdrop(list, new PixelRect(64, 64, 96, 96), new RectF(0, 0, 160, 160), sigma);
                r.Draw(list);
                var px = h.Read();
                // Outside the square, drawn over transparency: the square times the Gaussian, separably, in alpha, within 2/255 beyond a byte's step.
                double worst = 0;
                int wx = 0, wy = 0;
                for (int y = 0; y < 160; y++)
                    for (int x = 0; x < 160; x++)
                    {
                        bool inside = x >= 64 && x < 96 && y >= 64 && y < 96;
                        double want = inside ? 1 : (Cdf((x + 0.5 - 64) / sigma) - Cdf((x + 0.5 - 96) / sigma)) * (Cdf((y + 0.5 - 64) / sigma) - Cdf((y + 0.5 - 96) / sigma));
                        double off = Math.Abs(px[(y * 160 + x) * 4 + 3] / 255.0 - want) - Quantum(want);
                        if (off > worst) (worst, wx, wy) = (off, x, y);
                    }
                Check(worst <= 2.0 / 255, $"σ {sigma}: off the Gaussian by {worst * 255:0.00}/255 beyond a byte's step at ({wx}, {wy})");
            }
            Check(r.GlError() == 0, "no GL error");
        });

        // ── sRGB values ──────────────────────────────────────────────────────

        run("GL renderer: a 50% black scrim over white is 127 through an opacity layer, a colour matrix, a backdrop blur and a shadow, as Skia draws it", () =>
        {
            using var h = Open(64, 64);
            if (h is null) return;
            using var r = new GlRenderer(h.Target);
            var black = Rgba.Black;

            // An opacity group of black at 128/255.
            var group = Cleared(Rgba.White);
            Opacity(group, 128);
            Rect(group, new RectF(0, 0, 64, 64), PaintSpec.Fill(black));
            group.Push(DrawOpKind.Pop);
            r.Draw(group);
            Check(Near(h.Read(), 64, 32, 32, 127, 127, 127, 1), $"an opacity layer: {Show8(h.Read(), 64, 32, 32)}, not 127");

            // A matrix that is not an opacity (an alpha translation too small to change a byte): alpha at 128/255.
            var matrix = Cleared(Rgba.White);
            Matrix(matrix, [1, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0.50196f, 0.0000001f]);
            Rect(matrix, new RectF(0, 0, 64, 64), PaintSpec.Fill(black));
            matrix.Push(DrawOpKind.Pop);
            r.Draw(matrix);
            Check(Near(h.Read(), 64, 32, 32, 127, 127, 127, 1), $"a colour matrix: {Show8(h.Read(), 64, 32, 32)}, not 127");

            // A 50% scrim, then a backdrop blur of the whole window: a flat colour blurs to itself.
            var blurred = Cleared(Rgba.White);
            Rect(blurred, new RectF(0, 0, 64, 64), PaintSpec.Fill(new Rgba(0, 0, 0, 128)));
            Backdrop(blurred, new PixelRect(0, 0, 64, 64), new RectF(0, 0, 64, 64), 3f);
            r.Draw(blurred);
            Check(Near(h.Read(), 64, 32, 32, 127, 127, 127, 1), $"a backdrop blur over a scrim: {Show8(h.Read(), 64, 32, 32)}, not 127");

            // A shadow's inside, far from its edges: its colour at its alpha.
            var shadow = Cleared(Rgba.White);
            ref var s = ref Rect(shadow, new RectF(-40, -40, 104, 104), default);
            s.Paint = PaintSpec.Fill(new Rgba(0, 0, 0, 128));
            s.MaskBlurSigma = 4f;
            r.Draw(shadow);
            Check(Near(h.Read(), 64, 32, 32, 127, 127, 127, 1), $"a shadow: {Show8(h.Read(), 64, 32, 32)}, not 127");
            Check(r.GlError() == 0, "no GL error");
        });

        // ── Blend modes ──────────────────────────────────────────────────────

        run("GL renderer: each blend mode composites by its formula in sRGB values, over opaque and translucent colour", () =>
        {
            using var h = Open(64, 64);
            if (h is null) return;
            using var r = new GlRenderer(h.Target);
            var src = new Rgba(90, 200, 150, 160);
            foreach (var under in (Rgba[])[new Rgba(200, 120, 40), new Rgba(60, 180, 220, 128)])
            {
                foreach (var mode in Enum.GetValues<BlendMode>())
                {
                    var list = Cleared(under);
                    ref var clip = ref list.Push(DrawOpKind.PushClip);
                    clip.Rect = new RectF(8.5f, 8, 56, 56);
                    list.Push(DrawOpKind.PushBlendMode).Blend = mode;
                    Rect(list, new RectF(16, 16, 48, 48), PaintSpec.Fill(src));
                    list.Push(DrawOpKind.Pop);
                    list.Push(DrawOpKind.Pop);
                    r.Draw(list);
                    var px = h.Read();
                    var s = Premul(src);
                    var d = Premul(under);
                    var inside = Blended(mode, s, d);
                    Check(Near(px, 64, 32, 32, inside, 3.0 / 255), $"{mode} over {under}: {Show(px, 64, 32, 32)}, the formula {Show(inside)}");
                    // In the layer but not under the rect: the layer is transparent there.
                    var empty = Blended(mode, [0, 0, 0, 0], d);
                    Check(Near(px, 64, 12, 32, empty, 3.0 / 255), $"{mode} over {under}, nothing drawn: {Show(px, 64, 12, 32)}, the formula {Show(empty)}");
                    // A column half inside the clip: half of the result, half of what was there.
                    double[] half = [(empty[0] + d[0]) / 2, (empty[1] + d[1]) / 2, (empty[2] + d[2]) / 2, (empty[3] + d[3]) / 2];
                    Check(Near(px, 64, 8, 32, half, 3.0 / 255), $"{mode} over {under}, a half-covered column: {Show(px, 64, 8, 32)}, {Show(half)}");
                    Check(Near(px, 64, 4, 32, d, 1.0 / 255), $"{mode}: nothing outside the clip changes");
                }
            }
            Check(r.GlError() == 0, "no GL error");
        });

        // ── Colour matrices ──────────────────────────────────────────────────

        run("GL renderer: a colour matrix composites its group through the matrix, on straight sRGB values, transparent pixels included", () =>
        {
            using var h = Open(64, 64);
            if (h is null) return;
            using var r = new GlRenderer(h.Target);
            var under = new Rgba(30, 60, 90);
            var src = new Rgba(200, 100, 50, 200);
            float[] m =
            [
                0, 0, 1, 0, 0,          // r ← b
                0, 0.5f, 0, 0, 0.2f,    // g ← g / 2 + 0.2
                1, 0, 0, 0, 0,          // b ← r
                0, 0, 0, 0.8f, 0.1f,    // a ← 0.8 a + 0.1
            ];
            var list = Cleared(under);
            ref var clip = ref list.Push(DrawOpKind.PushClip);
            clip.Rect = new RectF(8, 8, 56, 56);
            Matrix(list, m);
            Rect(list, new RectF(16, 16, 48, 48), PaintSpec.Fill(src));
            list.Push(DrawOpKind.Pop);
            list.Push(DrawOpKind.Pop);
            r.Draw(list);
            var px = h.Read();
            var d = Premul(under);
            var inside = SrcOver(Through(m, src), d);
            Check(Near(px, 64, 32, 32, inside, 3.0 / 255), $"inside the rect: {Show(px, 64, 32, 32)}, the matrix's {Show(inside)}");
            var empty = SrcOver(Through(m, new Rgba(0, 0, 0, 0)), d);
            Check(Near(px, 64, 12, 32, empty, 3.0 / 255), $"a transparent pixel of the layer: {Show(px, 64, 12, 32)}, the matrix's {Show(empty)}");
            Check(Near(px, 64, 4, 32, d, 1.0 / 255), "nothing outside the clip changes");

            var nan = Cleared(under);
            m[0] = float.NaN;
            Matrix(nan, m);
            Rect(nan, new RectF(16, 16, 48, 48), PaintSpec.Fill(src));
            nan.Push(DrawOpKind.Pop);
            r.Draw(nan);
            Check(AllAre(h.Read(), under.R, under.G, under.B), "a matrix with a NaN in it composites nothing");
            Check(r.GlError() == 0, "no GL error");
        });

        // ── Nested layers ────────────────────────────────────────────────────

        run("GL renderer: nested layers composite inner first: an opacity group inside a Multiply layer inside a matrix layer", () =>
        {
            using var h = Open(96, 32);
            if (h is null) return;
            using var r = new GlRenderer(h.Target);
            var under = new Rgba(220, 200, 120);
            var a = new Rgba(40, 120, 230);
            var b = new Rgba(250, 60, 60);
            var c = new Rgba(180, 220, 250);
            // Not an opacity: 0.7531 of alpha is no whole byte's step.
            float[] m = [1, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0.7531f, 0];
            var list = Cleared(under);
            Matrix(list, m);
            Rect(list, new RectF(0, 0, 96, 32), PaintSpec.Fill(c));
            list.Push(DrawOpKind.PushBlendMode).Blend = BlendMode.Multiply;
            Rect(list, new RectF(0, 0, 64, 32), PaintSpec.Fill(a));
            Opacity(list, 128);
            Rect(list, new RectF(32, 0, 96, 32), PaintSpec.Fill(b));
            list.Push(DrawOpKind.Pop);
            list.Push(DrawOpKind.Pop);
            list.Push(DrawOpKind.Pop);
            r.Draw(list);
            var px = h.Read();
            var d = Premul(under);
            double[] Scaled(double[] c, double k) => [c[0] * k, c[1] * k, c[2] * k, c[3] * k];
            var half = Scaled(Premul(b), 128 / 255.0);
            foreach (var (x, inner) in ((int, double[])[])[(16, Premul(a)), (48, SrcOver(half, Premul(a))), (80, half)])
            {
                var multiplied = Blended(BlendMode.Multiply, inner, Premul(c));   // the Multiply layer's content onto the matrix layer's
                var want = SrcOver(Scaled(multiplied, 0.7531), d);
                Check(Near(px, 96, x, 16, want, 4.0 / 255), $"x {x}: {Show(px, 96, x, 16)}, composited inner first {Show(want)}");
            }
            Check(r.GlError() == 0, "no GL error");
        });

        run("GL renderer: layers sized to what they hold composite where it is: a cleared rect in an opacity group, a Multiply group in it, a shadow beside", () =>
        {
            using var h = Open(160, 128);
            if (h is null) return;
            using var r = new GlRenderer(h.Target);
            var under = new Rgba(220, 200, 120);
            var c = new Rgba(40, 120, 230);
            var a = new Rgba(250, 60, 60);
            var list = Cleared(under);
            Opacity(list, 128);
            Rect(list, new RectF(30, 20, 130, 110), PaintSpec.Fill(c));   // opaque, on whole pixels, 100 × 90: a clear of its rect
            list.Push(DrawOpKind.PushBlendMode).Blend = BlendMode.Multiply;
            Rect(list, new RectF(60, 40, 100, 90), PaintSpec.Fill(a));
            list.Push(DrawOpKind.Pop);
            list.Push(DrawOpKind.Pop);
            Opacity(list, 128);
            Rect(list, new RectF(140, 40, 150, 50), PaintSpec.Fill(Rgba.Black)).MaskBlurSigma = 2f;
            list.Push(DrawOpKind.Pop);
            r.Draw(list);
            var px = h.Read();
            var d = Premul(under);
            double[] Half(double[] v) => [v[0] * 128 / 255.0, v[1] * 128 / 255.0, v[2] * 128 / 255.0, v[3] * 128 / 255.0];
            Check(Near(px, 160, 10, 10, d, 1.0 / 255) && Near(px, 160, 150, 120, d, 1.0 / 255) && Near(px, 160, 135, 60, d, 1.0 / 255), "outside every group: unchanged");
            var outer = SrcOver(Half(Premul(c)), d);
            foreach (var (x, y) in ((int, int)[])[(31, 21), (128, 108), (40, 100)])
                Check(Near(px, 160, x, y, outer, 3.0 / 255), $"({x}, {y}) in the cleared rect: {Show(px, 160, x, y)}, {Show(outer)}");
            var multiplied = SrcOver(Half(Blended(BlendMode.Multiply, Premul(a), Premul(c))), d);
            foreach (var (x, y) in ((int, int)[])[(61, 41), (98, 88), (80, 65)])
                Check(Near(px, 160, x, y, multiplied, 3.0 / 255), $"({x}, {y}) in the Multiply group: {Show(px, 160, x, y)}, {Show(multiplied)}");
            // The shadow's tail is drawn past its rect: a sigma out, darker than the window; its centre at half black over it.
            Check(px[(45 * 160 + 152) * 4] < under.R - 8, $"the shadow's tail a sigma out: {Show(px, 160, 152, 45)}");
            Check(Near(px, 160, 145, 45, SrcOver(Half(Premul(new Rgba(0, 0, 0, 255))), d), 0.08), $"the shadow's centre: {Show(px, 160, 145, 45)}");
            Check(r.GlError() == 0, "no GL error");
        });

        // ── Pooled targets ───────────────────────────────────────────────────

        run("GL renderer: layers and blurs draw into pooled targets: steady frames make none and allocate nothing; unused ones are deleted", () =>
        {
            using var h = Open(128, 96);
            if (h is null) return;
            using var r = new GlRenderer(h.Target);
            var white = new byte[8 * 8 * 4];
            Array.Fill(white, (byte)255);
            var t = r.CreateTexture(TextureFormat.RGBA8, TextureKind.Static, 8, 8, white);
            var list = Cleared(new Rgba(20, 40, 60));
            Rect(list, new RectF(10, 10, 60, 60), PaintSpec.Fill(new Rgba(200, 80, 40)));
            Backdrop(list, new PixelRect(0, 0, 80, 80), new RectF(20, 20, 70, 70), 3f);
            Backdrop(list, new PixelRect(40, 20, 128, 96), new RectF(50, 30, 120, 90), 9f);
            Opacity(list, 128);
            list.Push(DrawOpKind.PushBlendMode).Blend = BlendMode.Overlay;
            Rect(list, new RectF(30, 30, 90, 70), PaintSpec.Fill(new Rgba(90, 200, 150, 160)));
            Matrix(list, [0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 1, 0]);
            Rect(list, new RectF(40, 40, 80, 80), PaintSpec.Fill(new Rgba(250, 250, 10)));
            list.Push(DrawOpKind.Pop);
            list.Push(DrawOpKind.Pop);
            list.Push(DrawOpKind.Pop);
            ref var op = ref list.Push(DrawOpKind.Texture);
            (op.Texture, op.Rect, op.Paint, op.ImageBlurSigma) = (t, new RectF(90, 10, 110, 30), new PaintSpec { Color = Rgba.Black }, 2f);
            for (int i = 0; i < 10; i++) r.Draw(list);
            uint next = h.NextTextureName();
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 200; i++) r.Draw(list);
            long drawn = GC.GetAllocatedBytesForCurrentThread() - before;
            Check(drawn == 0, $"drawing allocated {drawn} bytes over 200 frames");
            Check(h.NextTextureName() == next, "no target made in steady frames");
            Check(GpuFrame.CountOf<GpuTarget>(r._frame.Targets) <= 6, $"the frame's layers and blurs share {GpuFrame.CountOf<GpuTarget>(r._frame.Targets)} targets");
            Check(r.GlError() == 0, "no GL error");

            // Unused for 120 frames, they are deleted.
            var plain = Cleared(Rgba.Black);
            for (int i = 0; i < 125; i++) r.Draw(plain);
            Check(h.NextTextureName() < next, "targets unused for 120 frames are deleted: their names come back");
        });
    }

    // ── Helpers for layers ───────────────────────────────────────────────────

    static void Backdrop(DrawList list, PixelRect region, RectF rect, float sigma)
    {
        ref var op = ref list.Push(DrawOpKind.BackdropBlur);
        (op.Region, op.Rect, op.A) = (region, rect, sigma);
    }

    static void Matrix(DrawList list, float[] m)
    {
        int start = list.AddFloats(m);
        ref var op = ref list.Push(DrawOpKind.PushColorMatrix);
        (op.Start, op.Count) = (start, 20);
    }

    static void Opacity(DrawList list, byte alpha) => Matrix(list, [1, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, alpha / 255f, 0]);

    // A colour as premultiplied (r, g, b, a) in sRGB values, as the renderer blends it.
    static double[] Premul(Rgba c)
    {
        double a = c.A / 255.0;
        return [c.R / 255.0 * a, c.G / 255.0 * a, c.B / 255.0 * a, a];
    }

    static double[] SrcOver(double[] s, double[] d) => [s[0] + d[0] * (1 - s[3]), s[1] + d[1] * (1 - s[3]), s[2] + d[2] * (1 - s[3]), s[3] + d[3] * (1 - s[3])];

    // A mode's formula on premultiplied colour, as section 10 and the draw list define it.
    static double[] Blended(BlendMode mode, double[] s, double[] d)
    {
        double sa = s[3], da = d[3];
        switch (mode)
        {
            case BlendMode.SrcOver: return SrcOver(s, d);
            case BlendMode.Src: return s;
            case BlendMode.Plus: return [Math.Min(1, s[0] + d[0]), Math.Min(1, s[1] + d[1]), Math.Min(1, s[2] + d[2]), Math.Min(1, sa + da)];
            case BlendMode.Screen: return [s[0] + d[0] - s[0] * d[0], s[1] + d[1] - s[1] * d[1], s[2] + d[2] - s[2] * d[2], sa + da - sa * da];
        }
        double a = sa + da - sa * da;
        var o = new double[4];
        for (int i = 0; i < 3; i++)
        {
            double core = mode == BlendMode.Multiply ? s[i] * d[i]
                : 2 * d[i] <= da ? 2 * s[i] * d[i] : sa * da - 2 * (da - d[i]) * (sa - s[i]);   // Overlay
            o[i] = Math.Clamp(core + s[i] * (1 - da) + d[i] * (1 - sa), 0, a);
        }
        o[3] = a;
        return o;
    }

    // A colour through a 4×5 matrix on its straight sRGB values, then premultiplied.
    static double[] Through(float[] m, Rgba c)
    {
        double[] v = [c.R / 255.0, c.G / 255.0, c.B / 255.0, c.A / 255.0];
        if (c.A == 0) v = [0, 0, 0, 0];
        var o = new double[4];
        for (int row = 0; row < 4; row++)
            o[row] = Math.Clamp(m[5 * row] * v[0] + m[5 * row + 1] * v[1] + m[5 * row + 2] * v[2] + m[5 * row + 3] * v[3] + m[5 * row + 4], 0, 1);
        return [o[0] * o[3], o[1] * o[3], o[2] * o[3], o[3]];
    }

    // A pixel, premultiplied in sRGB values, is within tolerance of want beyond a byte's step.
    static bool Near(byte[] rgba, int width, int x, int y, double[] want, double tolerance)
    {
        int i = (y * width + x) * 4;
        for (int c = 0; c < 4; c++)
            if (Math.Abs(rgba[i + c] / 255.0 - want[c]) > tolerance + 0.5 / 255) return false;
        return true;
    }

    static string Show(byte[] rgba, int width, int x, int y)
    {
        int i = (y * width + x) * 4;
        return Show([rgba[i] / 255.0, rgba[i + 1] / 255.0, rgba[i + 2] / 255.0, rgba[i + 3] / 255.0]);
    }

    static string Show8(byte[] rgba, int width, int x, int y)
    {
        int i = (y * width + x) * 4;
        return $"({rgba[i]}, {rgba[i + 1]}, {rgba[i + 2]})";
    }

    static string Show(double[] c) => $"({c[0]:0.000}, {c[1]:0.000}, {c[2]:0.000}, {c[3]:0.000})";
}

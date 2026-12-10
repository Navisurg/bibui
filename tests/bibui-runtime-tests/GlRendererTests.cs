using System.Numerics;
using Bibui.Core;
using Bibui.Core.Draw;
using Bibui.Core.Runtime;
using Bibui.Gl;
using Bibui.Stdlib;
using Bibui.Text;
using Bibui.Text.FreeType;
using Size = Bibui.Core.Size;

/// <summary>
/// The GL renderer (#144, section 13), drawn with no window: a surfaceless EGL
/// display, an OpenGL ES 3.0 context and a framebuffer of the test's own
/// (<see cref="GlHarness"/>), read back. Each hard case is checked by what it
/// should show, never against another renderer: coverage is read back in sRGB
/// values, where the renderer blends (text alone in linear light). Then the atlas's generations, its
/// behaviour when full, allocation, and the ownership of its GL objects.
/// Where this machine has no EGL with OpenGL ES 3, each says so and checks
/// nothing (CI has Mesa's software rasterizer).
/// </summary>
static class GlRendererTests
{
    public static void Register(Action<string, Action> run)
    {
        // ── Zero and empty ───────────────────────────────────────────────────

        run("GL renderer: an empty list draws its clear; zero-area and empty ops write no instance; the zero target draws nothing", () =>
        {
            using var h = Open(48, 32);
            if (h is null) return;
            using var r = new GlRenderer(h.Target);
            var list = Cleared(new Rgba(10, 20, 30));
            r.Draw(list);
            Check(AllAre(h.Read(), 10, 20, 30), "only the clear, in its sRGB values");
            Check(r.LastFrameDraws == 0, "and no draw call");

            Rect(list, new RectF(10, 10, 10, 30), PaintSpec.Fill(Rgba.White));            // no width
            Rect(list, new RectF(10, 10, 30, 10), PaintSpec.Fill(Rgba.White));            // no height
            ref var line = ref list.Push(DrawOpKind.Line);
            (line.A, line.B, line.C, line.D, line.Paint) = (5, 5, 5, 5, PaintSpec.Stroke(Rgba.White, 2));   // a butt line of no length
            list.Push(DrawOpKind.Points).Paint = PaintSpec.Fill(Rgba.White);              // no points
            list.Push(DrawOpKind.Glyphs);                                                 // no glyphs
            Rect(list, new RectF(float.NaN, 0, 10, 10), PaintSpec.Fill(Rgba.White));      // dropped at the op
            r.Draw(list);
            Check(AllAre(h.Read(), 10, 20, 30) && r.LastFrameDraws == 0, "none of them drew anything");
            Check(h.Error() == 0 && r.GlError() == 0, "no GL error");

            var zero = new GlRenderer(new GlTarget());
            zero.Draw(list);
            Check(zero.CreateTexture(TextureFormat.R8, TextureKind.Static, 2, 2, new byte[4]).IsNone, "the zero target makes no texture");
            zero.Dispose();
        });

        // ── Hairlines and 1 px borders at fractional positions ───────────────

        run("GL renderer: a 1 px border, a hairline and a 1 px line at x + 0, .25, .5, .75 cover one pixel across their columns on every row", () =>
        {
            using var h = Open(64, 64);
            if (h is null) return;
            using var r = new GlRenderer(h.Target);
            foreach (float f in (float[])[0f, 0.25f, 0.5f, 0.75f])
            {
                foreach (var (what, width) in ((string, float)[])[("1 px border", 1f), ("hairline", 0f)])
                {
                    var list = Cleared(Rgba.Black);
                    Rect(list, new RectF(10 + f, 8, 50 + f, 56), PaintSpec.Stroke(Rgba.White, width));
                    r.Draw(list);
                    var px = h.Read();
                    for (int y = 12; y < 52; y++)
                    {
                        double sum = 0;
                        for (int x = 5; x < 16; x++) sum += Coverage(px, 64, x, y);
                        Check(Math.Abs(sum - 1.0) <= 0.02, $"{what} at x + {f}: row {y} sums {sum:0.000}");
                    }
                }
                var lines = Cleared(Rgba.Black);
                ref var op = ref lines.Push(DrawOpKind.Line);
                (op.A, op.B, op.C, op.D, op.Paint) = (20 + f, 4, 20 + f, 60, PaintSpec.Stroke(Rgba.White, 1));
                r.Draw(lines);
                var lp = h.Read();
                for (int y = 8; y < 56; y++)
                {
                    double sum = 0;
                    for (int x = 15; x < 26; x++) sum += Coverage(lp, 64, x, y);
                    Check(Math.Abs(sum - 1.0) <= 0.02, $"a 1 px line at x + {f}: row {y} sums {sum:0.000}");
                }
            }
        });

        // ── Corner radii ─────────────────────────────────────────────────────

        run("GL renderer: corner coverage matches the circle within 1/32 at small and large radii; radius 0 is sharp; a radius past half the side is clamped", () =>
        {
            using var h = Open(96, 96);
            if (h is null) return;
            using var r = new GlRenderer(h.Target);
            foreach (float radius in (float[])[2.5f, 6f, 12f, 30f])
            {
                var list = Cleared(Rgba.Black);
                Rect(list, new RectF(20, 20, 80, 80), PaintSpec.Fill(Rgba.White), radius, radius);
                r.Draw(list);
                var px = h.Read();
                double worst = 0;
                for (int y = 18; y < 20 + (int)radius + 2; y++)
                    for (int x = 18; x < 20 + (int)radius + 2; x++)
                        worst = Math.Max(worst, Math.Abs(Coverage(px, 96, x, y) - RoundedRectArea(x, y, 20, 20, 80, 80, radius)));
                Check(worst <= 1.0 / 32, $"radius {radius}: the corner's coverage is off the circle's by {worst:0.0000}");
            }

            var sharp = Cleared(Rgba.Black);
            Rect(sharp, new RectF(20, 20, 80, 80), PaintSpec.Fill(Rgba.White));
            r.Draw(sharp);
            var sp = h.Read();
            Check(Coverage(sp, 96, 20, 20) > 0.99 && Coverage(sp, 96, 19, 19) < 0.01 && Coverage(sp, 96, 19, 20) < 0.01, "radius 0: the corner pixel is whole, its neighbours outside empty");

            var huge = Cleared(Rgba.Black);
            Rect(huge, new RectF(20, 30, 80, 50), PaintSpec.Fill(Rgba.White), 400, 400);
            r.Draw(huge);
            var a = h.Read();
            var pill = Cleared(Rgba.Black);
            Rect(pill, new RectF(20, 30, 80, 50), PaintSpec.Fill(Rgba.White), 10, 10);
            r.Draw(pill);
            Check(a.AsSpan().SequenceEqual(h.Read()), "radius 400 on a 60 × 20 rect draws the pill radius 10 draws (both radii scaled together)");
        });

        // ── Clipping ─────────────────────────────────────────────────────────

        run("GL renderer: nothing is drawn outside nested clips' intersection; a clip at a fractional edge has one partial column", () =>
        {
            using var h = Open(64, 64);
            if (h is null) return;
            using var r = new GlRenderer(h.Target);
            var list = Cleared(Rgba.Black);
            list.Push(DrawOpKind.PushClip).Rect = new RectF(10, 10, 50, 50);
            list.Push(DrawOpKind.PushClip).Rect = new RectF(30.5f, 0, 64, 40);
            Rect(list, new RectF(0, 0, 64, 64), PaintSpec.Fill(Rgba.White));
            list.Push(DrawOpKind.Pop);
            list.Push(DrawOpKind.Pop);
            Rect(list, new RectF(0, 60, 4, 64), PaintSpec.Fill(Rgba.White));   // after the pops: unclipped
            r.Draw(list);
            var px = h.Read();
            for (int y = 0; y < 60; y++)
                for (int x = 0; x < 64; x++)
                {
                    double c = Coverage(px, 64, x, y);
                    double want = y >= 10 && y < 40 && x >= 30 && x < 50 ? (x == 30 ? 0.5 : 1.0) : 0.0;
                    Check(Math.Abs(c - want) < 0.01, $"({x}, {y}): coverage {c:0.000}, wanted {want}");
                }
            Check(Coverage(px, 64, 2, 62) > 0.99, "the pops end both clips");
        });

        // ── Text at fractional scales ────────────────────────────────────────

        run("GL renderer: at scales 1.25 and 1.5 every baseline is on a whole device pixel and every glyph's ink is inside its cell", () =>
        {
            foreach (float scale in (float[])[1.25f, 1.5f])
            {
                var rt = BibuiRuntime.Create();
                rt.SetBuild(() =>
                {
                    var page = rt.Column().Sized(Size.Fill, Size.Fill);
                    using (rt.Parent(page))
                    {
                        rt.Text("Inline fenced code keeps the caret visible", FontSize.Px(13f));
                        rt.Text("Hamburgefonstiv 0123456789", FontSize.Px(11f));
                    }
                    return page;
                }, TestBuild.Window(300, 60, scale), theme: "bibui-light");
                rt.Step();
                var frame = rt.WindowOf();
                using var h = Open(frame.Width, frame.Height);
                if (h is null) return;
                using var r = new GlRenderer(h.Target);
                r.Draw(rt.DrawList);
                var px = h.Read();
                var inside = new bool[frame.Width * frame.Height];
                var fonts = rt.DrawList.Fonts!;
                int glyphs = 0;
                foreach (var e in rt.DrawList.GlyphEntries)
                {
                    float baseline = MathF.Floor(e.Position.Y + 0.5f);
                    Check(baseline == MathF.Round(baseline), "a whole pixel");
                    var box = TextLayer.GlyphBoxOf(fonts, e.Glyph);
                    if (box.Format == GlyphFormat.Empty) continue;
                    int x0 = (int)MathF.Floor(e.Position.X + 0.125f) + box.Left, y0 = (int)baseline - box.Top;
                    Check(y0 + box.Height - (int)baseline <= box.Height, "the cell sits on the baseline row");
                    for (int y = Math.Max(0, y0); y < Math.Min(frame.Height, y0 + box.Height); y++)
                        for (int x = Math.Max(0, x0); x < Math.Min(frame.Width, x0 + box.Width); x++) inside[y * frame.Width + x] = true;
                    glyphs++;
                }
                Check(glyphs > 40, $"the text has glyphs ({glyphs})");
                int bgAt = (frame.Width * (frame.Height - 2) + frame.Width - 2) * 4;
                int ink = 0;
                for (int i = 0; i < inside.Length; i++)
                {
                    bool differs = Math.Abs(px[i * 4] - px[bgAt]) > 1 || Math.Abs(px[i * 4 + 1] - px[bgAt + 1]) > 1 || Math.Abs(px[i * 4 + 2] - px[bgAt + 2]) > 1;
                    if (!differs) continue;
                    ink++;
                    Check(inside[i], $"scale {scale}: ink at ({i % frame.Width}, {i / frame.Width}) outside every glyph's cell");
                }
                Check(ink > 200, $"scale {scale}: the text drew ink ({ink} px)");
            }
        });

        // ── Textures ─────────────────────────────────────────────────────────

        run("GL renderer: each texture format draws its look; a lookup draws its table's entry; a texture past GL_MAX_TEXTURE_SIZE is refused", () =>
        {
            using var h = Open(40, 8);
            if (h is null) return;
            using var r = new GlRenderer(h.Target);
            var rgba = r.CreateTexture(TextureFormat.RGBA8, TextureKind.Static, 1, 1, [200, 100, 50, 255]);
            var bgra = r.CreateTexture(TextureFormat.BGRA8, TextureKind.Static, 1, 1, [50, 100, 200, 255]);
            var grey = r.CreateTexture(TextureFormat.R8, TextureKind.Static, 1, 1, [77]);
            var rg = r.CreateTexture(TextureFormat.RG8, TextureKind.Static, 1, 1, [30, 160]);
            var mask = r.CreateTexture(TextureFormat.A8, TextureKind.Static, 1, 1, [255]);
            var table = new byte[256 * 4];
            for (int i = 0; i < 256; i++) (table[i * 4], table[i * 4 + 1], table[i * 4 + 2], table[i * 4 + 3]) = ((byte)i, (byte)(255 - i), 7, 255);
            var lut = r.CreateTexture(TextureFormat.RGBA8, TextureKind.Static, 256, 1, table);
            var list = Cleared(Rgba.Black);
            int x = 0;
            foreach (var t in (TextureHandle[])[rgba, bgra, grey, rg, mask])
            {
                ref var op = ref list.Push(DrawOpKind.Texture);
                (op.Texture, op.Rect, op.Paint) = (t, new RectF(x, 0, x + 8, 8), new PaintSpec { Color = Rgba.Black, FilterQuality = FilterQuality.None });
                x += 8;
            }
            r.Draw(list);
            var px = h.Read();
            Check(Is(px, 40, 4, 4, 200, 100, 50), "RGBA8 as it is");
            Check(Is(px, 40, 12, 4, 200, 100, 50), "BGRA8 in its order");
            Check(Is(px, 40, 20, 4, 77, 77, 77), "R8 grey");
            Check(Is(px, 40, 28, 4, 30, 160, 0), "RG8 (r, g, 0)");
            Check(Is(px, 40, 36, 4, 255, 255, 255), "A8 white coverage");

            var through = Cleared(Rgba.Black);
            ref var l = ref through.Push(DrawOpKind.Texture);
            (l.Texture, l.Rect, l.Paint) = (grey, new RectF(0, 0, 8, 8), new PaintSpec { Color = Rgba.Black, FilterQuality = FilterQuality.None });
            l.Resource = through.AddLookup(new TextureLookup(lut, TextureChannel.R));
            r.Draw(through);
            Check(Is(h.Read(), 40, 4, 4, 77, 178, 7), "R8 77 picks the table's entry 77");

            int max;
            unsafe { h.Gl.glGetIntegerv(GlFunctions.GL_MAX_TEXTURE_SIZE, &max); }
            Check(r.CreateTexture(TextureFormat.R8, TextureKind.Stream, max + 1, 1, []).IsNone, $"a texture {max + 1} wide is refused");
            var nothing = Cleared(Rgba.Black);
            ref var none = ref nothing.Push(DrawOpKind.Texture);
            (none.Texture, none.Rect, none.Paint) = (TextureHandle.None, new RectF(0, 0, 40, 8), new PaintSpec { Color = Rgba.Black });
            r.Draw(nothing);
            Check(AllAre(h.Read(), 0, 0, 0), "and drawing the refused handle draws nothing");
            r.ReleaseTexture(rgba);
            r.Draw(list);
            Check(Is(h.Read(), 40, 4, 4, 0, 0, 0), "a released texture draws nothing");
            Check(r.GlError() == 0, "no GL error");
        });

        // ── Gradients, shadows, opacity layers ───────────────────────────────

        run("GL renderer: a gradient interpolates in sRGB values as Skia does; a shadow's edge is the Gaussian's CDF within 2/255; a group's opacity is one layer", () =>
        {
            using var h = Open(128, 64);
            if (h is null) return;
            using var r = new GlRenderer(h.Target);
            var list = Cleared(Rgba.Black);
            ref var op = ref Rect(list, new RectF(0, 0, 128, 16), default);
            list.SetPaint(ref op, new RasterPaint(new PaintSpec { Color = Rgba.Black, IsAntialias = true })
            {
                Shader = RasterShader.Linear(new Vector2(0, 0), new Vector2(128, 0), [new Rgba(255, 0, 0), new Rgba(0, 0, 255)], []),
            });
            r.Draw(list);
            var px = h.Read();
            Check(Near(px, 128, 0, 8, 255, 0, 0, 3) && Near(px, 128, 127, 8, 0, 0, 255, 3), "red at its start, blue at its end");
            Check(Near(px, 128, 64, 8, 127, 0, 127, 3), "the middle is half of each in sRGB values");

            const float Sigma = 4f;
            var shadow = Cleared(Rgba.Black);
            ref var s = ref Rect(shadow, new RectF(40, 10, 100, 54), default);
            s.Paint = PaintSpec.Fill(Rgba.White);
            s.MaskBlurSigma = Sigma;
            r.Draw(shadow);
            var sp = h.Read();
            for (int x = 20; x < 60; x++)
            {
                double want = 0.5 * (1 + Erf((x + 0.5 - 40) / (Sigma * Math.Sqrt(2))));
                double got = Coverage(sp, 128, x, 32);
                Check(Math.Abs(got - want) <= 2.0 / 255 + Quantum(want), $"shadow at x {x}: {got:0.0000}, the CDF {want:0.0000}");
            }
            Check(Coverage(sp, 128, 2, 32) == 0, "transparent beyond three sigmas");

            var group = Cleared(Rgba.Black);
            int start = group.AddFloats([1, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 102 / 255f, 0]);   // 0.4, as PushOpacity steps it
            ref var push = ref group.Push(DrawOpKind.PushColorMatrix);
            (push.Start, push.Count) = (start, 20);
            Rect(group, new RectF(10, 10, 50, 50), PaintSpec.Fill(Rgba.White));
            Rect(group, new RectF(30, 30, 70, 60), PaintSpec.Fill(Rgba.White));
            group.Push(DrawOpKind.Pop);
            r.Draw(group);
            var gp = h.Read();
            double alone = Coverage(gp, 128, 15, 15), both = Coverage(gp, 128, 40, 40);
            Check(Math.Abs(alone - 0.4) < 0.01 && Math.Abs(both - 0.4) < 0.01, $"0.4 of white where one or both rects are ({alone:0.000}, {both:0.000}): composited once");
            Check(Coverage(gp, 128, 80, 40) == 0, "nothing outside the group");
            Check(r.GlError() == 0, "no GL error");
        });

        run("GL renderer: alpha and a fade blend in sRGB values; text blends in linear light, on dark and on light", () =>
        {
            using var h = Open(64, 64);
            if (h is null) return;
            using var r = new GlRenderer(h.Target);

            // A 50% black scrim over white is half of white in sRGB values (188 in linear light).
            var scrim = Cleared(Rgba.White);
            Rect(scrim, new RectF(0, 0, 64, 64), PaintSpec.Fill(new Rgba(0, 0, 0, 128)));
            r.Draw(scrim);
            Check(Near(h.Read(), 64, 32, 32, 127, 127, 127, 1), "a 50% black scrim over white: 127");

            // A black-to-transparent fade over white: unpremultiplied in sRGB values, so its middle is 128.
            var fade = Cleared(Rgba.White);
            ref var op = ref Rect(fade, new RectF(0, 0, 64, 16), default);
            fade.SetPaint(ref op, new RasterPaint(new PaintSpec { Color = Rgba.Black, IsAntialias = true })
            {
                Shader = RasterShader.Linear(new Vector2(0, 0), new Vector2(64, 0), [new Rgba(0, 0, 0, 255), new Rgba(0, 0, 0, 0)], []),
            });
            r.Draw(fade);
            var fp = h.Read();
            Check(Near(fp, 64, 0, 8, 0, 0, 0, 3) && Near(fp, 64, 63, 8, 255, 255, 255, 3) && Near(fp, 64, 32, 8, 128, 128, 128, 4),
                $"the fade: black, then {fp[(8 * 64 + 32) * 4]} in the middle, then white");

            // Text: the sRGB pixels, read in linear light, are the glyph's coverage blended linearly.
            using var fonts = new Fonts();
            var face = TextLayer.FaceBuiltIn(fonts, 400);
            var o = TextLayer.GlyphFromStrike(fonts, face.Strike(30f).Node!, (ushort)face.FreeType.GlyphIndex('O'), 0, TextAntialias.Grayscale);
            var box = TextLayer.GlyphBoxOf(fonts, o);
            var raster = new byte[box.Width * box.Height];
            Check(TextLayer.GlyphRasterInto(fonts, o, raster, box.Width), "the O rasterised by the test");
            int x0 = 20 + box.Left, y0 = 40 - box.Top;
            foreach (var (ink, ground) in ((Rgba, Rgba)[])[(Rgba.Black, Rgba.White), (Rgba.White, Rgba.Black)])
            {
                var list = new DrawList { Fonts = fonts };
                list.Push(DrawOpKind.Clear).Color = ground;
                var entries = list.GlyphsReserve(1, out int start);
                entries[0] = new GlyphEntry { Glyph = o, Position = new Vector2(20.3f, 40f), Color = ink };
                list.GlyphsCommit(start, 1);
                r.Draw(list);
                var px = h.Read();
                double worst = 0;
                int partial = 0;
                for (int y = 0; y < box.Height; y++)
                    for (int x = 0; x < box.Width; x++)
                    {
                        double a = raster[y * box.Width + x] / 255.0;
                        double want = ink.R == 0 ? 1 - a : a;
                        double got = GlHarness.Linear(px[((y0 + y) * 64 + x0 + x) * 4]);
                        worst = Math.Max(worst, Math.Abs(got - want));
                        if (a > 0.1 && a < 0.9) partial++;
                    }
                Check(partial > 20 && worst <= 0.02, $"{(ink.R == 0 ? "dark on light" : "light on dark")}: off a linear blend by {worst:0.0000} at most, over {partial} partial pixels");
            }
            Check(r.GlError() == 0, "no GL error");
        });

        run("GL renderer: the shaders' version line is derived from what GL answers: GLES 3.00 on an ES context, 3.30 core on desktop GL", () =>
        {
            Check(GlFunctions.EsFromVersion("OpenGL ES 3.2 Mesa 26.2.5"u8) && GlFunctions.EsFromVersion("OpenGL ES 3.0"u8), "GLES answers \"OpenGL ES …\"");
            Check(!GlFunctions.EsFromVersion("4.6 (Core Profile) Mesa 26.2.5"u8) && !GlFunctions.EsFromVersion("3.3.0 NVIDIA 550.0"u8) && !GlFunctions.EsFromVersion(""u8),
                "desktop GL answers its number first; no answer is not ES");
            Check(GlShaders.VersionFor(es: true) == "#version 300 es\n" && GlShaders.VersionFor(es: false) == "#version 330 core\n", "the two lines");
            using var h = Open(8, 8);
            if (h is null) return;
            Check(h.Gl.Es, "the Wayland platform's EGL makes an ES context, and the table says so");
        });

        // ── A resize while drawing ───────────────────────────────────────────

        run("GL renderer: frames at alternating sizes draw whole, with no GL error", () =>
        {
            using var h = Open(64, 48);
            if (h is null) return;
            using var r = new GlRenderer(h.Target);
            for (int i = 0; i < 12; i++)
            {
                var (w, hh) = i % 2 == 0 ? (64, 48) : (100, 30);
                h.Resize(w, hh);
                var list = Cleared(Rgba.Black);
                Rect(list, new RectF(0.5f, 0.5f, w - 0.5f, hh - 0.5f), PaintSpec.Fill(new Rgba(0, 200, 0)));
                r.Draw(list);
                var px = h.Read();
                Check(Is(px, w, 1, 1, 0, 200, 0) && Is(px, w, w - 2, hh - 2, 0, 200, 0) && px[((hh - 1) * w + w - 1) * 4 + 1] > 0, $"frame {i} at {w} × {hh}: drawn to its corners");
                Check(r.GlError() == 0, $"frame {i}: no GL error");
            }
        });

        // ── The atlas's generations (the maintainer's three tests) ───────────

        run("GL atlas: pixels are byte-identical with every atlas entry dropped before each frame, and kept", () =>
        {
            var rt = BibuiRuntime.Create();
            int frame = 0;
            rt.SetBuild(() =>
            {
                frame++;
                var page = rt.Column().Sized(Size.Fill, Size.Fill);
                using (rt.Parent(page))
                {
                    rt.Text($"Frame {frame}: a counter that changes");
                    rt.Text("Kept text, the same every frame 0123456789", FontSize.Px(11f + frame % 4));
                    rt.Button("b", "A button");
                }
                return page;
            }, TestBuild.Window(320, 120));
            using var h = Open(320, 120);
            if (h is null) return;
            using var kept = new GlRenderer(h.Target);
            using var dropped = new GlRenderer(h.Target);
            for (int i = 0; i < 12; i++)
            {
                rt.Step();
                kept.Draw(rt.DrawList);
                var a = h.Read();
                dropped.DropGlyphAtlas();
                dropped.Draw(rt.DrawList);
                var b = h.Read();
                Check(a.AsSpan().SequenceEqual(b), $"frame {i}: the same pixels");
                if (i == 11) Check(a.Distinct().Count() > 4, "text was drawn");
            }
            Check(dropped._atlas.Misses > 4 * kept._atlas.Misses, $"the dropped atlas rasterised every frame ({dropped._atlas.Misses} against {kept._atlas.Misses})");
        });

        run("GL atlas: an entry naming a node freed and reused misses and is derived again; its old ref draws nothing, never the old cell", () =>
        {
            using var h = Open(48, 48);
            if (h is null) return;
            using var fonts = new Fonts();
            using var r = new GlRenderer(h.Target);
            var face = TextLayer.FaceBuiltIn(fonts, 400);
            var o = TextLayer.GlyphFromStrike(fonts, face.Strike(30f).Node!, (ushort)face.FreeType.GlyphIndex('O'), 0, TextAntialias.Grayscale);
            var oldList = ListOf(fonts, o);
            r.Draw(oldList);
            Check(r._atlas.Misses == 1 && r._atlas.Entries[o.Id].Gen == o.Gen, "the O rasterised into a cell for its generation");
            var withO = h.Read();

            for (ulong k = 0; k <= TextEngine.KeepGlyphFrames; k++) TextLayer.FontsEndFrame(fonts);
            var i = TextLayer.GlyphFromStrike(fonts, face.Strike(30f).Node!, (ushort)face.FreeType.GlyphIndex('i'), 0, TextAntialias.Grayscale);
            Check(i == new GlyphRef(o.Id, o.Gen + 1), "the O's node, freed, now holds an i");

            long stale = r._atlas.Stale;
            r.Draw(oldList);
            Check(r._atlas.Stale == stale + 1 && r._atlas.Misses == 1, "the old list's entry is stale: not drawn, nothing derived");
            Check(AllAre(h.Read(), 255, 255, 255), "the old list draws only its clear, though the atlas still holds the O's cell");

            r.Draw(ListOf(fonts, i));
            Check(r._atlas.Misses == 2, "the i's entry has the O's generation: a miss");
            CellIsRaster(h, r, fonts, i, "the cell holds the i, not the O");
            var withI = h.Read();
            Check(!withI.AsSpan().SequenceEqual(withO), "and an i is drawn, not the O");
            r.Draw(ListOf(fonts, i));
            Check(h.Read().AsSpan().SequenceEqual(withI) && r._atlas.Misses == 2, "drawn again, a hit");
        });

        run("GL atlas: 100,000 random steps of glyph nodes freed and reused never draw a wrong glyph", () =>
        {
            using var h = Open(64, 64);
            if (h is null) return;
            using var fonts = new Fonts();
            using var r = new GlRenderer(h.Target);
            var faces = new[] { TextLayer.FaceBuiltIn(fonts, 400), TextLayer.FaceBuiltIn(fonts, 600), fonts.Provider.Face(fonts.Engine.DefaultItalic) };
            float[] sizes = [9f, 12.5f, 14f, 17f, 23.75f, 31f];
            var rng = new Random(144);
            var old = new List<GlyphRef>();
            int checkedCells = 0, staleDrawn = 0, freedAll = 0, gpuChecked = 0;
            for (int step = 0; step < 100_000; step++)
            {
                int roll = rng.Next(1000);
                if (roll < 2)
                {
                    for (ulong k = 0; k <= TextEngine.KeepGlyphFrames; k++) TextLayer.FontsEndFrame(fonts);
                    freedAll++;
                }
                else if (roll < 60) TextLayer.FontsEndFrame(fonts);

                if (roll % 97 == 1 && old.Count > 0)
                {
                    // An entry kept from an earlier frame: drawn only while its node is still its glyph's.
                    var kept = old[rng.Next(old.Count)];
                    bool live = TextLayer.GlyphNodeOf(fonts, kept).Gen != 0;
                    long stale = r._atlas.Stale;
                    r.Draw(ListOf(fonts, kept));
                    if (!live)
                    {
                        Check(r._atlas.Stale == stale + 1, $"step {step}: a stale entry was not counted stale");
                        if (staleDrawn % 25 == 0) Check(AllAre(h.Read(), 255, 255, 255), $"step {step}: a stale entry drew something");
                        staleDrawn++;
                    }
                    continue;
                }

                var face = faces[rng.Next(faces.Length)];
                var strike = face.Strike(sizes[rng.Next(sizes.Length)]).Node!;
                var glyph = TextLayer.GlyphFromStrike(fonts, strike, (ushort)rng.Next(1, 400), rng.Next(4),
                    rng.Next(8) == 0 ? TextAntialias.Subpixel : TextAntialias.Grayscale);
                r.Draw(ListOf(fonts, glyph));
                if (TextLayer.GlyphBoxOf(fonts, glyph).Format != GlyphFormat.Empty)
                {
                    bool gpu = step % 1000 == 0;
                    CellIsRaster(h, r, fonts, glyph, $"step {step}", gpu);
                    checkedCells++;
                    if (gpu) gpuChecked++;
                }
                if (old.Count < 64) old.Add(glyph);
                else old[rng.Next(old.Count)] = glyph;
            }
            Check(freedAll > 100 && staleDrawn > 50 && checkedCells > 80_000 && gpuChecked > 50,
                $"the steps freed and reused nodes often: {freedAll} times everything freed, {staleDrawn} stale entries, {checkedCells} cells checked ({gpuChecked} on the GPU)");
            Check(r.GlError() == 0, "no GL error");
        });

        // ── The atlas when full ──────────────────────────────────────────────

        run("GL atlas: more distinct glyphs than a page holds draw every frame as a fresh atlas does, with evictions; a steady frame then misses and flushes nothing", () =>
        {
            var rt = BibuiRuntime.Create();
            int frame = 0;
            string text = "The quick brown fox jumps over the lazy dog: 0123456789 ÅÄÖ åäö !?#&@";
            rt.SetBuild(() =>
            {
                var page = rt.Column().Sized(Size.Fill, Size.Fill);
                using (rt.Parent(page))
                    for (int i = 0; i < 6; i++) rt.Text(text, FontSize.Px(frame < 360 ? 9f + frame / 4f + i * 0.0625f : 14f));
                return page;
            }, TestBuild.Window(1400, 400));
            using var h = Open(1400, 400);
            if (h is null) return;
            using var r = new GlRenderer(h.Target);
            using var fresh = new GlRenderer(h.Target);
            int compared = 0;
            for (frame = 0; frame < 360; frame++)
            {
                rt.Step();
                r.Draw(rt.DrawList);
                if (frame % 15 != 14) continue;
                // A renderer whose atlas is dropped before the frame has every
                // glyph of it fresh: the full atlas draws the same pixels.
                var a = h.Read();
                fresh.DropGlyphAtlas();
                fresh.Draw(rt.DrawList);
                Check(a.AsSpan().SequenceEqual(h.Read()), $"frame {frame}: the full atlas draws what a fresh one does");
                compared++;
            }
            Check(compared == 24, "frames compared");
            Check(r._atlas.Evictions > 1000, $"the page filled and evicted ({r._atlas.Evictions} cells taken, {r._atlas.Misses} misses, {r._atlas.FullFlushes} flushes to make room)");
            Check(r.GlError() == 0, "no GL error");
            rt.Step();
            r.Draw(rt.DrawList);
            long misses = r._atlas.Misses, full = r._atlas.FullFlushes, flushes = r.Flushes;
            for (int i = 0; i < 5; i++) { rt.Step(); r.Draw(rt.DrawList); }
            Check(r._atlas.Misses == misses && r._atlas.FullFlushes == full, "steady frames miss nothing and never flush for room");
            Check(r.Flushes - flushes == 5, $"one flush a steady frame ({r.Flushes - flushes} in 5)");
        });

        // ── Memory and ownership ─────────────────────────────────────────────

        run("GL renderer: steady frames draw text, shapes and textures allocating nothing", () =>
        {
            var rt = BibuiRuntime.Create();
            int frame = 0;
            rt.SetBuild(() =>
            {
                frame++;
                var page = rt.Column().Sized(Size.Fill, Size.Fill);
                using (rt.Parent(page))
                {
                    rt.Text("Steady text, recorded glyph by glyph");
                    rt.Text(frame % 2 == 0 ? "even frames" : "odd frames");
                    rt.Button("b", "A button");
                }
                return page;
            }, TestBuild.Window(240, 80));
            using var h = Open(240, 80);
            if (h is null) return;
            using var r = new GlRenderer(h.Target);
            for (int i = 0; i < 20; i++) { rt.Step(); r.Draw(rt.DrawList); }
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 200; i++) r.Draw(rt.DrawList);
            long drawn = GC.GetAllocatedBytesForCurrentThread() - before;
            Check(drawn == 0, $"drawing allocated {drawn} bytes over 200 frames");
        });

        run("GL renderer: made, drawn with and disposed 1,000 times on one context, GL's object names are reused", () =>
        {
            using var h = Open(32, 32);
            if (h is null) return;
            var list = Cleared(Rgba.Black);
            Rect(list, new RectF(4, 4, 28, 28), PaintSpec.Fill(Rgba.White), 4, 4);
            uint first = h.NextTextureName();
            for (int i = 0; i < 1000; i++)
            {
                using var r = new GlRenderer(h.Target);
                var t = r.CreateTexture(TextureFormat.R8, TextureKind.Static, 2, 2, new byte[4]);
                r.Draw(list);
                Check(!t.IsNone, "a texture made");
            }
            uint last = h.NextTextureName();
            Check(last <= first + 8, $"texture names reused: the next is {last}, against {first} before");
            Check(h.Error() == 0, "no GL error");
        });
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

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

    static ref DrawOp Rect(DrawList list, RectF rect, PaintSpec paint, float rx = 0, float ry = 0)
    {
        ref var op = ref list.Push(DrawOpKind.Rect);
        (op.Rect, op.Paint, op.A, op.B) = (rect, paint, rx, ry);
        return ref op;
    }

    // A list of one glyph entry, its pen at (20.3, 40), in black, on white.
    static DrawList ListOf(Fonts fonts, GlyphRef glyph)
    {
        var list = new DrawList { Fonts = fonts };
        list.Push(DrawOpKind.Clear).Color = Rgba.White;
        var entries = list.GlyphsReserve(1, out int start);
        entries[0] = new GlyphEntry { Glyph = glyph, Position = new Vector2(20.3f, 40f), Color = Rgba.Black };
        list.GlyphsCommit(start, 1);
        return list;
    }

    // The renderer's cell for glyph holds exactly what the text layer
    // rasterises for it now (a subpixel raster as the mean of its samples), in
    // the CPU mirror and, when asked, in the texture on the GPU.
    static void CellIsRaster(GlHarness h, GlRenderer r, Fonts fonts, GlyphRef glyph, string what, bool gpu = false)
    {
        var box = TextLayer.GlyphBoxOf(fonts, glyph);
        if (box.Width > ShelfPacker.MaxSide || box.Height > ShelfPacker.MaxSide) return;
        var entry = r._atlas.Entries[glyph.Id];
        Check(entry.Gen == glyph.Gen && entry.Cell is not null && entry.Box == box, $"{what}: the entry is the node's at its generation, with its box");
        var cell = entry.Cell!;
        Check(cell.Owner == glyph.Id && cell.Width >= box.Width && cell.Height >= box.Height && (cell.X, cell.Y) == (entry.X, entry.Y),
            $"{what}: the cell is the node's and holds its box");
        int bytes = GlyphBox.BytesPerPixel(box.Format), row = box.Width * bytes;
        var raster = new byte[row * box.Height];
        Check(TextLayer.GlyphRasterInto(fonts, glyph, raster, row), $"{what}: rasterised by the test");
        var expected = new byte[box.Width * box.Height];
        for (int i = 0; i < expected.Length; i++)
            expected[i] = bytes == 3 ? (byte)((raster[3 * i] + raster[3 * i + 1] + raster[3 * i + 2] + 1) / 3) : raster[i];
        var mirror = r._atlas.Mirror.Span(r._atlas.Mirror.BytesSince(0));
        for (int y = 0; y < box.Height; y++)
            Check(mirror.Slice((entry.Y + y) * GlAtlas.PageSide + entry.X, box.Width).SequenceEqual(expected.AsSpan(y * box.Width, box.Width)),
                $"{what}: row {y} of the cell is the node's raster");
        if (!gpu) return;
        var texels = h.ReadR8(r._atlas.Texture, entry.X, entry.Y, box.Width, box.Height);
        Check(texels.AsSpan().SequenceEqual(expected), $"{what}: the texture on the GPU holds the same");
    }

    // A pixel's coverage of white over black: everything but text blends in sRGB values.
    static double Coverage(byte[] rgba, int width, int x, int y) => rgba[(y * width + x) * 4] / 255.0;

    // A byte's step: what reading back can be off by.
    static double Quantum(double v) => 1.0 / 255;

    static bool AllAre(byte[] rgba, byte r, byte g, byte b)
    {
        for (int i = 0; i < rgba.Length; i += 4)
            if (rgba[i] != r || rgba[i + 1] != g || rgba[i + 2] != b) return false;
        return true;
    }

    static bool Is(byte[] rgba, int width, int x, int y, byte r, byte g, byte b) => Near(rgba, width, x, y, r, g, b, 0);

    static bool Near(byte[] rgba, int width, int x, int y, int r, int g, int b, int tolerance)
    {
        int i = (y * width + x) * 4;
        return Math.Abs(rgba[i] - r) <= tolerance && Math.Abs(rgba[i + 1] - g) <= tolerance && Math.Abs(rgba[i + 2] - b) <= tolerance;
    }

    // The share of pixel (x, y) inside the rounded rect, by 32 × 32 samples.
    static double RoundedRectArea(int px, int py, float x0, float y0, float x1, float y1, float radius)
    {
        radius = Math.Min(radius, Math.Min(x1 - x0, y1 - y0) / 2);
        int inside = 0;
        for (int sy = 0; sy < 32; sy++)
            for (int sx = 0; sx < 32; sx++)
            {
                float x = px + (sx + 0.5f) / 32, y = py + (sy + 0.5f) / 32;
                if (x < x0 || x > x1 || y < y0 || y > y1) continue;
                float cx = Math.Clamp(x, x0 + radius, x1 - radius), cy = Math.Clamp(y, y0 + radius, y1 - radius);
                if ((x - cx) * (x - cx) + (y - cy) * (y - cy) <= radius * radius) inside++;
            }
        return inside / 1024.0;
    }

    // erf, to 1.5e-7 (Abramowitz and Stegun 7.1.26).
    static double Erf(double x)
    {
        double s = Math.Sign(x);
        x = Math.Abs(x);
        double t = 1 / (1 + 0.3275911 * x);
        double y = 1 - ((((1.061405429 * t - 1.453152027) * t + 1.421413741) * t - 0.284496736) * t + 0.254829592) * t * Math.Exp(-x * x);
        return s * y;
    }

    static void Check(bool value, string message)
    {
        if (!value) throw new Exception(message);
    }
}

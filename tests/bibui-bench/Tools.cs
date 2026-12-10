using System.Diagnostics;
using System.Globalization;
using Bibui.Core;
using Bibui.Core.Draw;
using Bibui.Core.Imaging;
using Bibui.Core.Runtime;
using Bibui.Core.Theming;
using Bibui.Text;
using ComponentGallery;

namespace BibuiBench;

/// <summary>
/// What the runner does besides timing: placing the window, reading /proc,
/// the gallery's pages read back from the window and compared by SSIM, and
/// #112's quality measures on what the window shows.
/// </summary>
internal static class Tools
{
    /// <summary>Draws plain frames until the window is placed and has held its size for 30 frames; false if it closed or took over 15 s.</summary>
    public static bool Settle(Host host, int width, int height)
    {
        var clock = Stopwatch.StartNew();
        bool placed = false;
        int steady = 0, lastW = 0, lastH = 0;
        while (!host.IsClosing() && clock.Elapsed.TotalSeconds < 15)
        {
            if (!placed) placed = Host.Place(width, height);
            FrameBegin(host);
            FrameEnd(host, null);
            var f = host.Frame();
            steady = f.Width == lastW && f.Height == lastH && placed && MathF.Abs(f.Width / f.Scale - width) < 2 ? steady + 1 : 0;
            (lastW, lastH) = (f.Width, f.Height);
            if (steady >= 30) return true;
        }
        Console.Error.WriteLine($"the window did not settle at {width}x{height}: {lastW}x{lastH} (a paced Wayland window draws only while workspace 11 is shown; for numbers, use run --unpaced)");
        return false;
    }

    /// <summary>A frame's start, to its build: the events, then BeginBuild. The caller builds, then calls <see cref="FrameEnd"/>.</summary>
    public static void FrameBegin(Host host)
    {
        var r = host.Runtime;
        r.RequestFrame();
        var events = host.Events();
        r.ConsumeFrame();
        r.BeginBuild(host.Frame(), events);
    }

    /// <summary>A frame's end: EndBuild, the draw and the swap; when <paramref name="rgba"/> is given, the framebuffer is read into it before the swap.</summary>
    public static void FrameEnd(Host host, byte[]? rgba)
    {
        host.Runtime.EndBuild();
        host.BeginDraw();
        host.Draw();
        host.Present();
        if (rgba is not null) host.GlCalls.ReadBack(host.Gl, rgba);
        host.Swap();
    }

    /// <summary>A line of /proc/self/status in kB (VmRSS:, VmHWM:).</summary>
    public static long StatusKiB(string field)
    {
        foreach (var line in File.ReadLines("/proc/self/status"))
            if (line.StartsWith(field)) return long.Parse(line[field.Length..].Trim().Split(' ')[0]);
        return 0;
    }

    // ── The gallery ──────────────────────────────────────────────────────────

    /// <summary>Every gallery page, and its open state, as the window shows it: three frames each, the third read back.</summary>
    public static int Gallery(Options opt)
    {
        var theme = GalleryOptions.Parse([], out _)!.Theme();
        var runtime = BibuiRuntime.Create();
        using var host = Host.Open(opt.Host, runtime, opt.Width, opt.Height);
        if (!Settle(host, opt.Width, opt.Height)) return 1;
        Directory.CreateDirectory(opt.Out);
        foreach (var (name, state, dropDown) in GalleryShell.Pages())
        {
            // Each page on a runtime of its own, as the gallery's references are drawn.
            var page = BibuiRuntime.Create();
            page.SetTheme(theme);
            page.OS = runtime.OS;
            Bibui.Text.Fontconfig.UseColorEmoji(page.Fonts);
            if (dropDown is not null) page.OpenDropDown(dropDown);
            host.Runtime = page;
            var gallery = new Gallery { State = state };
            var f = host.Frame();
            var rgba = new byte[f.Width * f.Height * 4];
            for (int i = 0; i < 3; i++)
            {
                FrameBegin(host);
                GalleryShell.BuildGallery(page, gallery);
                FrameEnd(host, i == 2 ? rgba : null);
            }
            File.WriteAllBytes(Path.Combine(opt.Out, $"{name}.png"), Png.Encode(rgba, f.Width, f.Height, f.Width * 4, ChannelOrder.Rgba, AlphaMode.Straight));
            Console.WriteLine($"  {name}.png {f.Width}x{f.Height}");
        }
        host.Runtime = runtime;
        return 0;
    }

    /// <summary>
    /// SSIM between the pages of two gallery runs: the mean over 8×8 windows of
    /// the luma, with the usual constants. Pages under <paramref name="threshold"/>
    /// are flagged for a person to look at.
    /// </summary>
    public static int Diff(string a, string b, double threshold)
    {
        var scores = new List<(string Name, double Ssim)>();
        var paths = Directory.GetFiles(a, "*.png");
        Array.Sort(paths, StringComparer.Ordinal);
        foreach (var path in paths)
        {
            string name = Path.GetFileNameWithoutExtension(path), other = Path.Combine(b, name + ".png");
            if (!File.Exists(other)) continue;
            var x = Png.DecodeFile(path);
            var y = Png.DecodeFile(other);
            if (x.Width != y.Width || x.Height != y.Height) { Console.WriteLine($"{name,-24} sizes differ: {x.Width}x{x.Height} and {y.Width}x{y.Height}"); continue; }
            double s = Ssim(Luma(x), Luma(y), x.Width, x.Height);
            scores.Add((name, s));
            // And how many pixels differ at all, and by how much at most: SSIM forgives what is small.
            int differ = 0, most = 0;
            Span<byte> px = x.Pixels, py = y.Pixels;
            for (int i = 0; i < px.Length; i++)
            {
                int d = Math.Abs(px[i] - py[i]);
                if (d > most) most = d;
                if (d != 0 && (i & 3) != 3) differ++;
            }
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"{name,-24} ssim {s:0.0000}  channels differing {100.0 * differ / (px.Length / 4 * 3):0.000}%  max {most,3}{(s < threshold ? "  < threshold: look at it" : "")}"));
        }
        if (scores.Count == 0) return 1;
        var sorted = new double[scores.Count];
        double sum = 0;
        int under = 0;
        for (int i = 0; i < sorted.Length; i++) { sorted[i] = scores[i].Ssim; sum += sorted[i]; if (sorted[i] < threshold) under++; }
        Array.Sort(sorted);
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"{scores.Count} pages: mean {sum / sorted.Length:0.0000}, median {sorted[sorted.Length / 2]:0.0000}, min {sorted[0]:0.0000}, under {threshold}: {under}"));
        return 0;
    }

    private static float[] Luma(RgbaImage image)
    {
        var p = image.Pixels;
        var l = new float[image.Width * image.Height];
        for (int y = 0; y < image.Height; y++)
            for (int x = 0; x < image.Width; x++)
            {
                int i = y * image.Stride + x * 4;
                l[y * image.Width + x] = 0.299f * p[i] + 0.587f * p[i + 1] + 0.114f * p[i + 2];
            }
        return l;
    }

    private static double Ssim(float[] a, float[] b, int w, int h)
    {
        const double C1 = 6.5025, C2 = 58.5225;   // (0.01·255)², (0.03·255)²
        double total = 0;
        int windows = 0;
        for (int y0 = 0; y0 + 8 <= h; y0 += 8)
            for (int x0 = 0; x0 + 8 <= w; x0 += 8)
            {
                double ma = 0, mb = 0, va = 0, vb = 0, cov = 0;
                for (int y = y0; y < y0 + 8; y++) for (int x = x0; x < x0 + 8; x++) { ma += a[y * w + x]; mb += b[y * w + x]; }
                ma /= 64; mb /= 64;
                for (int y = y0; y < y0 + 8; y++)
                    for (int x = x0; x < x0 + 8; x++)
                    {
                        double da = a[y * w + x] - ma, db = b[y * w + x] - mb;
                        va += da * da; vb += db * db; cov += da * db;
                    }
                va /= 63; vb /= 63; cov /= 63;
                total += (2 * ma * mb + C1) * (2 * cov + C2) / ((ma * ma + mb * mb + C1) * (va + vb + C2));
                windows++;
            }
        return total / windows;
    }

    // ── #112's quality measures ──────────────────────────────────────────────

    /// <summary>#112's sentence-like line: 49 letter pairs, "fenced" and "caret" among them, and four l's.</summary>
    public const string Sentence = "Inline fenced code keeps the caret visible while scrolling smoothly";

    /// <summary>The sentence in Inter 400 at 14 device px on bibui-dark and bibui-light, read back from the window, measured and saved.</summary>
    public static int Quality(Options opt)
    {
        var runtime = BibuiRuntime.Create();
        using var host = Host.Open(opt.Host, runtime, opt.Width, opt.Height);
        if (!Settle(host, opt.Width, opt.Height)) return 1;
        Directory.CreateDirectory(opt.Out);
        var report = new Report(opt.Host);
        foreach (string theme in (string[])["bibui-dark", "bibui-light"])
        {
            runtime.SetTheme(ThemeRegistry.Load(theme));
            var f = host.Frame();
            var rgba = new byte[f.Width * f.Height * 4];
            for (int i = 0; i < 3; i++)
            {
                FrameBegin(host);
                QualityPage(runtime);
                FrameEnd(host, i == 2 ? rgba : null);
            }
            var q = QualityFromDrawList(runtime.DrawList, rgba, f.Width);
            Console.WriteLine($"{opt.Host} {theme}: stem of l {q.Stem:0.00} px ({q.StemLinear:0.00} in linear light), {q.Touching} of {q.Pairs} pairs touching ({q.TouchingLinear} in linear light)");
            report.Scalar("quality-" + theme, "stem_l", "px", q.Stem);
            report.Scalar("quality-" + theme, "stem_l_linear", "px", q.StemLinear);
            report.Scalar("quality-" + theme, "touching", "pairs", q.Touching);
            report.Scalar("quality-" + theme, "touching_linear", "pairs", q.TouchingLinear);
            q.Save(rgba, f.Width, Path.Combine(opt.Out, $"{opt.Host}-{theme}"));
        }
        report.WriteCsv(Path.Combine(opt.Out, $"{opt.Host}-quality.csv"));
        return 0;
    }

    private static void QualityPage(BibuiRuntime r)
    {
        var page = r.BeginParent(r.Column().Sized(Size.Fill, Size.Fill));
        page.Style = new Style { Padding = EdgeInsets.All(20f), BackgroundColor = UiColor.Background };
        r.Text(Sentence, FontSize.Px(14f / r.ScaleFactor));
        r.EndParent(page);
    }

    // The sentence's glyphs, and their pens in device px.
    private static Quality QualityFromDrawList(DrawList list, byte[] rgba, int width)
    {
        foreach (ref readonly var op in list.Ops)
        {
            if (op.Kind != DrawOpKind.Glyphs || op.Count < 20) continue;
            var entries = list.GlyphEntries.Slice(op.Start, op.Count);
            var pen = PensOf(entries);
            return BibuiBench.Quality.Measure(Sentence, pen, entries[0].Position.Y, TextLayer.StrikeOfGlyph(list.Fonts!, entries[0].Glyph).Size, entries[0].Color, rgba, width);
        }
        return default;
    }

    /// <summary>The sentence's pen at each char, in device px: one glyph a char, or one a char that is not a space.</summary>
    public static float[] PensOf(ReadOnlySpan<GlyphEntry> entries)
    {
        var pen = new float[Sentence.Length];
        for (int c = 0, g = 0; c < Sentence.Length; c++)
        {
            if (entries.Length != Sentence.Length && Sentence[c] == ' ') { pen[c] = float.NaN; continue; }
            pen[c] = entries[g++].Position.X;
        }
        return pen;
    }
}

/// <summary>
/// #112's measures of one line of text: the stem of `l` in px of coverage, and
/// the letter pairs with no clear column between them (no column under 25 %
/// coverage on every row of the x-height band). The stem is summed across the
/// l's advance on a row at 0.6 em, above the x-height and below the cap height. Coverage is read from the
/// pixels against the background and the text colour, in their sRGB values,
/// as a person sees them, and in linear light, where a linear blend keeps the
/// mask's own coverage.
/// </summary>
internal readonly record struct Quality(double Stem, double StemLinear, int Touching, int TouchingLinear, int Pairs, int Left, int Top, int Right, int Bottom)
{
    private const float XHeight = 0.546f;   // Inter's, in em

    public static Quality Measure(string text, float[] pen, float baselineY, float size, Rgba fg, byte[] rgba, int width)
    {
        int baseline = (int)MathF.Floor(baselineY + 0.5f);
        int bgAt = (width + 1) * 4;   // pixel (1, 1): the page's background
        float bg = (rgba[bgAt] + rgba[bgAt + 1] + rgba[bgAt + 2]) / 3f, ink = (fg.R + fg.G + fg.B) / 3f;
        float Cov(int x, int y)
        {
            int i = (y * width + x) * 4;
            return Math.Clamp(((rgba[i] + rgba[i + 1] + rgba[i + 2]) / 3f - bg) / (ink - bg), 0f, 1f);
        }
        // The same in linear light: what a blend in linear light preserves of the mask's coverage.
        float bgLin = Linear(bg), inkLin = Linear(ink);
        float CovLinear(int x, int y)
        {
            int i = (y * width + x) * 4;
            return Math.Clamp((Linear((rgba[i] + rgba[i + 1] + rgba[i + 2]) / 3f) - bgLin) / (inkLin - bgLin), 0f, 1f);
        }
        int top = baseline - (int)MathF.Round(XHeight * size);
        // A glyph's pen and the next glyph's: its advance box.
        float Next(int c) { for (int k = c + 1; k < text.Length; k++) if (!float.IsNaN(pen[k])) return pen[k]; return pen[c] + size * 0.5f; }
        int touching = 0, touchingLinear = 0, pairs = 0, ls = 0;
        double stem = 0, stemLinear = 0;
        for (int c = 0; c < text.Length; c++)
        {
            if (float.IsNaN(pen[c])) continue;
            if (text[c] == 'l')
            {
                // A row above the x-height and below the cap height: only the l's stem is there.
                int y = baseline - (int)MathF.Round(0.6f * size);
                for (int x = (int)MathF.Floor(pen[c]); x < (int)MathF.Ceiling(Next(c)); x++) { stem += Cov(x, y); stemLinear += CovLinear(x, y); }
                ls++;
            }
            if (c + 1 >= text.Length || !char.IsLetter(text[c]) || !char.IsLetter(text[c + 1])) continue;
            pairs++;
            float midA = (pen[c] + Next(c)) / 2, midB = (pen[c + 1] + Next(c + 1)) / 2;
            bool clear = false, clearLinear = false;
            for (int x = (int)MathF.Floor(midA); x <= (int)MathF.Ceiling(midB); x++)
            {
                bool column = true, columnLinear = true;
                for (int y = top; y < baseline; y++) { column &= Cov(x, y) < 0.25f; columnLinear &= CovLinear(x, y) < 0.25f; }
                clear |= column;
                clearLinear |= columnLinear;
            }
            if (!clear) touching++;
            if (!clearLinear) touchingLinear++;
        }
        float first = pen[0], last = Next(text.Length - 1);
        return new Quality(ls == 0 ? 0 : stem / ls, ls == 0 ? 0 : stemLinear / ls, touching, touchingLinear, pairs,
            (int)first - 6, baseline - (int)(size * 1.2f), (int)last + 6, baseline + (int)(size * 0.5f));
    }

    private static float Linear(float v) { float c = v / 255f; return c <= 0.04045f ? c / 12.92f : MathF.Pow((c + 0.055f) / 1.055f, 2.4f); }

    /// <summary>The line's crop at 1× and at 4× (nearest), as PNGs at <paramref name="stem"/>-1x.png and -4x.png.</summary>
    public void Save(byte[] rgba, int width, string stem)
    {
        int w = Right - Left, h = Bottom - Top;
        foreach (int z in (int[])[1, 4])
        {
            var crop = new byte[w * z * h * z * 4];
            for (int y = 0; y < h * z; y++)
                for (int x = 0; x < w * z; x++)
                    rgba.AsSpan(((Top + y / z) * width + Left + x / z) * 4, 4).CopyTo(crop.AsSpan((y * w * z + x) * 4));
            File.WriteAllBytes($"{stem}-{z}x.png", Png.Encode(crop, w * z, h * z, w * z * 4, ChannelOrder.Rgba, AlphaMode.Straight));
        }
    }
}

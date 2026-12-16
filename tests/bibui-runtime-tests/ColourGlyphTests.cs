using Bibui.Core;
using Bibui.Core.Runtime;
using Bibui.Gl;
using Bibui.Text;
using Bibui.Text.FreeType;
using Size = Bibui.Core.Size;

/// <summary>
/// Colour glyphs on the GL renderer (#174): an emoji between two lines of text
/// is drawn in its own colours, at the text's size, where Skia draws it, and
/// clear of the lines. Once from a bitmap face (the CBDT emoji subset, whose
/// one strike is 109 px) and once from COLR layers (the Noto Znamenny subset);
/// then, with no context, the page a GPU frame puts the emoji on, in one cell.
/// </summary>
static class ColourGlyphTests
{
    public static void Register(Action<string, Action> run)
    {
        foreach (var (font, text) in ((string, string)[])[("NotoColorEmoji-subset.ttf", "ok \U0001F44D ok"), ("NotoZnamenny-COLR-subset.ttf", "ok \U0001CF00 ok")])
            run($"Colour glyphs: GL draws {font}'s glyph between two lines in colour, where Skia draws it, clear of the lines", () =>
            {
                var rt = BibuiRuntime.Create();
                rt.Fonts.UseClusterFont(FontData.FromFile(Path.Combine(AppContext.BaseDirectory, "Fixtures", font)));
                rt.SetBuild(() =>
                {
                    var col = rt.Column().Sized(Size.Px(200f), Size.Px(120f));
                    col.Style.BackgroundColor = UiColor.Rgba(255, 255, 255, 255);
                    using (rt.Parent(col))
                    {
                        rt.Text("a line above");
                        rt.Text(text, FontSize.Px(28f));
                        rt.Text("a line below");
                    }
                    return col;
                }, TestBuild.Window(200, 120, 2f), "default-light");
                using var h = GlHarness.Open(400, 240);
                if (h is null) { Console.WriteLine("         (no EGL with OpenGL ES 3 on this machine: not run)"); return; }
                using var gl = new GlRenderer(h.Target);
                rt.Step();
                gl.Draw(rt.DrawList);
                var (glBox, inkRows) = Ink(h.Read(), 400, 240, bgra: false);
                var (skiaBox, _) = Ink(rt.LastFrame().RawBgraBytes, 400, 240, bgra: true);

                Check(glBox.Count > 50 && Math.Abs(glBox.Count - skiaBox.Count) * 4 <= skiaBox.Count,
                    $"the glyph is in colour, not grey or the text's, as much as Skia's ({glBox.Count} coloured px, Skia {skiaBox.Count})");
                Check(Math.Abs(glBox.Left - skiaBox.Left) <= 2 && Math.Abs(glBox.Top - skiaBox.Top) <= 2
                    && Math.Abs(glBox.Right - skiaBox.Right) <= 2 && Math.Abs(glBox.Bottom - skiaBox.Bottom) <= 2,
                    $"GL's glyph spans {glBox}, Skia's {skiaBox}");
                // The rows with ink are three bands, a line each: the glyph is within the middle one.
                var bands = new List<(int Top, int Bottom)>();
                for (int y = 0; y < 240; y++)
                    if (inkRows[y])
                    {
                        if (bands.Count > 0 && bands[^1].Bottom == y) bands[^1] = (bands[^1].Top, y + 1);
                        else bands.Add((y, y + 1));
                    }
                Check(bands.Count == 3 && glBox.Top >= bands[1].Top && glBox.Bottom <= bands[1].Bottom,
                    $"the glyph ({glBox.Top}..{glBox.Bottom}) on its own line, clear of the others: ink bands {string.Join(", ", bands)}");
            });
        ColourPage(run);
    }

    // The frame's GPU work, with no context: the emoji's instance samples the
    // colour page, uploaded to that page, in a batch of its own between the text's.
    static void ColourPage(Action<string, Action> run) =>
        run("Colour glyphs: a GPU frame puts an emoji's cell on the colour page, and batches text, emoji, text", () =>
        {
            var rt = BibuiRuntime.Create();
            rt.Fonts.UseClusterFont(FontData.FromFile(Path.Combine(AppContext.BaseDirectory, "Fixtures", "NotoColorEmoji-subset.ttf")));
            rt.SetBuild(() => rt.Text("ok \U0001F44D ok"), TestBuild.Window(200, 40, 2f));
            rt.Step();
            var f = new GpuFrame();
            try
            {
                GpuFrame.Build(f, rt.DrawList, 400, 80, new Bibui.Core.Draw.TextureTable<GpuTexture>());
                var glyphs = GpuFrame.All<GlyphInstance>(f.Glyphs).ToArray();
                Check(glyphs.Count(g => g.Page == 1) == 1 && glyphs.Count(g => g.Page == 0) == 4, $"one instance on the colour page, the four letters on coverage: pages {string.Join("", glyphs.Select(g => g.Page))}");
                var pages = GpuFrame.All<GpuBatch>(f.Batches).ToArray().Where(b => b.Stream == 1).Select(b => b.Page);
                Check(string.Join(",", pages) == "0,1,0", $"glyph batches by page: {string.Join(",", pages)}");
                Check(GpuFrame.All<GpuCommand>(f.Commands).ToArray().Count(c => c.Kind == GpuCommandKind.UploadAtlas && c.Page == 1) == 1, "the emoji's cell uploaded to the colour page");
                var face = rt.Fonts.ClusterFace;
                var phases = Enumerable.Range(0, 4).Select(p => TextLayer.GlyphFromStrike(rt.Fonts, face.Strike(40f).Node!, (ushort)face.FreeType.GlyphIndex(0x1F44D), p, GlyphHinting.None));
                Check(phases.Distinct().Count() == 1, "an emoji is one node, so one cell, at every quarter-pixel phase");
            }
            finally { GpuFrame.Release(f); }
        });

    // The box of a frame's strongly coloured pixels, and which rows have ink
    // of any kind (text or glyph) on the white ground.
    static ((int Left, int Top, int Right, int Bottom, int Count) Box, bool[] InkRows) Ink(byte[] px, int width, int height, bool bgra)
    {
        int left = int.MaxValue, top = int.MaxValue, right = 0, bottom = 0, count = 0;
        var rows = new bool[height];
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                int i = (y * width + x) * 4;
                int r = px[i + (bgra ? 2 : 0)], g = px[i + 1], b = px[i + (bgra ? 0 : 2)];
                if (Math.Min(r, Math.Min(g, b)) < 200) rows[y] = true;
                if (Math.Max(r, Math.Max(g, b)) - Math.Min(r, Math.Min(g, b)) <= 80) continue;
                (left, top, right, bottom, count) = (Math.Min(left, x), Math.Min(top, y), Math.Max(right, x + 1), Math.Max(bottom, y + 1), count + 1);
            }
        return (count == 0 ? default : (left, top, right, bottom, count), rows);
    }

    static void Check(bool value, string message)
    {
        if (!value) throw new Exception(message);
    }
}

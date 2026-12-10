// The managed renderer is named here on purpose: its linear-light text blending is tested while it exists; it is obsolete (#164).
#pragma warning disable CS0618
using System.Numerics;
using Bibui.Core;
using Bibui.Core.Draw;
using Bibui.Core.Runtime;
using Bibui.Core.Runtime.Platform;
using Bibui.Raster.Managed.Backend;
using Bibui.Text;
using Bibui.Text.FreeType;
using Bibui.Text.FreeType.Native;
using Surface = Bibui.Raster.Managed.Surface;

/// <summary>
/// The text policy (#144, section 8), as the text layer rasterises glyph nodes
/// and the managed renderer blends them: no horizontal hinting, light hinting
/// below a device scale of 2 and none from 2, stems darkened by ⅛ px at 14 px
/// and below tapering to none at 24 px, and blending in linear light. Checked
/// against FreeType driven by the test, and by what the pixels weigh.
/// </summary>
static class TextPolicyTests
{
    public static void Register(Action<string, Action> run)
    {
        run("Text policy: darkening is ⅛ px at 14 px and below, tapering to none at 24 px", () =>
        {
            Check(TextEngine.DarkeningFromSize(9f) == 8 && TextEngine.DarkeningFromSize(14f) == 8, "⅛ px (8/64) at 14 px and below");
            Check(TextEngine.DarkeningFromSize(19f) == 4 && TextEngine.DarkeningFromSize(16.5f) == 6, "halfway, half: linear between 14 and 24 px");
            Check(TextEngine.DarkeningFromSize(24f) == 0 && TextEngine.DarkeningFromSize(56f) == 0, "none at 24 px and above");
        });

        run("Text policy: a node's box and raster are FreeType's, loaded, moved by the phase, darkened and rendered as the policy says", () =>
        {
            using var fonts = new Fonts();
            var face = TextLayer.FaceBuiltIn(fonts, 400);
            var font = face.FreeType;
            int cases = 0;
            foreach (float size in (float[])[9f, 12f, 14f, 15.5f, 19f, 23f, 24f, 31f])
                foreach (char c in "alWgO.")
                    foreach (float scale in (float[])[1f, 2f])
                        foreach (var edges in (TextAntialias[])[TextAntialias.Grayscale, TextAntialias.Subpixel])
                            for (int phase = 0; phase < 4; phase++)
                            {
                                var strike = face.Strike(size);
                                ushort id = (ushort)font.GlyphIndex(c);
                                var glyph = TextLayer.GlyphFromStrike(fonts, strike.Node!, id, phase, edges, TextLayer.HintingFromScale(scale));
                                var box = TextLayer.GlyphBoxOf(fonts, glyph);
                                int samples = edges == TextAntialias.Subpixel ? 3 : 1;
                                var raster = new byte[box.Width * samples * box.Height];
                                Check(TextLayer.GlyphRasterInto(fonts, glyph, raster, box.Width * samples), $"{c} at {size} px: rasterised");

                                // The reference: the outline loaded with the policy's flags,
                                // moved by the phase after loading, widened on x, rendered.
                                int load = FT.LOAD_NO_BITMAP | FT.LOAD_IGNORE_GLOBAL_ADVANCE_WIDTH
                                    | (edges == TextAntialias.Subpixel ? FT.LOAD_TARGET_LCD : FT.LOAD_TARGET_LIGHT)
                                    | (scale >= 2f ? FT.LOAD_NO_HINTING : 0);
                                int darken = size <= 14f ? 8 : size >= 24f ? 0 : (int)MathF.Round(8f * (24f - size) / 10f);
                                var (left, top, width, rows, want) = Rendered(strike, id, load, phase, darken, edges);
                                string what = $"{c} at {size} px, scale {scale}, {edges}, phase {phase}";
                                Check(box == (rows == 0 ? default : new GlyphBox((short)left, (short)top, (ushort)width, (ushort)rows,
                                    edges == TextAntialias.Subpixel ? GlyphFormat.Subpixel : GlyphFormat.Coverage)),
                                    $"{what}: box {box}, FreeType's ({left}, {top}, {width}×{rows})");
                                Check(raster.AsSpan().SequenceEqual(want), $"{what}: the raster is FreeType's");
                                cases++;
                            }
            Check(cases == 8 * 6 * 2 * 2 * 4, "every case ran");
        });

        run("Text policy: a stem darkened at 14 px is ⅛ px wider, and as wide in each phase", () =>
        {
            using var fonts = new Fonts();
            var face = TextLayer.FaceBuiltIn(fonts, 400);
            var strike = face.Strike(14f);
            ushort l = (ushort)face.FreeType.GlyphIndex('l');
            for (int phase = 0; phase < 4; phase++)
            {
                var glyph = TextLayer.GlyphFromStrike(fonts, strike.Node!, l, phase, TextAntialias.Grayscale, GlyphHinting.Light);
                var box = TextLayer.GlyphBoxOf(fonts, glyph);
                var raster = new byte[box.Width * box.Height];
                Check(TextLayer.GlyphRasterInto(fonts, glyph, raster, box.Width), "rasterised");
                var plain = Rendered(strike, l, FT.LOAD_NO_BITMAP | FT.LOAD_IGNORE_GLOBAL_ADVANCE_WIDTH | FT.LOAD_TARGET_LIGHT, phase, 0, TextAntialias.Grayscale);
                // A row halfway up the stem, in each raster's own rows from the baseline.
                int y = box.Top - 5, plainY = plain.Top - 5;
                float darkened = 0f, undarkened = 0f;
                for (int x = 0; x < box.Width; x++) darkened += raster[y * box.Width + x] / 255f;
                for (int x = 0; x < plain.Width; x++) undarkened += plain.Raster[plainY * plain.Width + x] / 255f;
                Check(MathF.Abs(darkened - undarkened - 0.125f) < 0.02f, $"phase {phase}: the stem is {darkened:0.000} px, {darkened - undarkened:0.000} px more than undarkened");
            }
        });

        run("Text policy: a strike drawn at scale 1 and at scale 2 has a node for each hinting", () =>
        {
            using var fonts = new Fonts();
            var face = TextLayer.FaceBuiltIn(fonts, 400);
            var strike = face.Strike(28f).Node!;
            ushort e = (ushort)face.FreeType.GlyphIndex('e');
            Check(TextLayer.HintingFromScale(1f) == GlyphHinting.Light && TextLayer.HintingFromScale(1.5f) == GlyphHinting.Light, "below 2, light hinting");
            Check(TextLayer.HintingFromScale(2f) == GlyphHinting.None && TextLayer.HintingFromScale(3f) == GlyphHinting.None, "from 2, none");
            var light = TextLayer.GlyphFromStrike(fonts, strike, e, 0, TextAntialias.Grayscale, GlyphHinting.Light);
            var none = TextLayer.GlyphFromStrike(fonts, strike, e, 0, TextAntialias.Grayscale, GlyphHinting.None);
            Check(light != none, "another hinting is another node");
            Check(TextLayer.GlyphFromStrike(fonts, strike, e, 0, TextAntialias.Grayscale, GlyphHinting.Light) == light
                && TextLayer.GlyphFromStrike(fonts, strike, e, 0, TextAntialias.Grayscale, GlyphHinting.None) == none, "each found again");
            Check(TextLayer.GlyphNodeOf(fonts, light).Hinting == GlyphHinting.Light && TextLayer.GlyphNodeOf(fonts, none).Hinting == GlyphHinting.None,
                "the node says how it is hinted");
        });

        run("Text policy: recording hints a text's glyphs as the window's scale says", () =>
        {
            foreach (float scale in (float[])[1f, 1.25f, 2f])
            {
                var r = BibuiRuntime.Create();
                r.BeginBuild(new WindowFrame(400, 100, scale, 60f));
                r.Text("Hinted", FontSize.Px(14f));
                r.EndBuild();
                var fonts = r.DrawList.Fonts!;
                var want = scale >= 2f ? GlyphHinting.None : GlyphHinting.Light;
                Check(r.DrawList.GlyphEntries.Length == 6, $"scale {scale}: six glyphs recorded");
                foreach (ref readonly var entry in r.DrawList.GlyphEntries)
                    Check(TextLayer.GlyphNodeOf(fonts, entry.Glyph).Hinting == want, $"scale {scale}: hinted {TextLayer.GlyphNodeOf(fonts, entry.Glyph).Hinting}, want {want}");
            }
        });

        run("Text policy: the managed renderer draws a stem as heavy in linear light on a dark ground as on a light one", () =>
        {
            // #144, section 13's case: the l's stem within 0.05 px between the two themes.
            using var fonts = new Fonts();
            using var renderer = new ManagedRenderer();
            var face = TextLayer.FaceBuiltIn(fonts, 400);
            var strike = face.Strike(14f);
            ushort l = (ushort)face.FreeType.GlyphIndex('l');
            float Stem(Rgba ground, Rgba ink, float x)
            {
                var surface = new Surface(32, 32);
                var list = new DrawList { Fonts = fonts };
                list.Push(DrawOpKind.Clear).Color = ground;
                var glyph = TextLayer.GlyphFromStrike(fonts, strike.Node!, l, (int)((x + 0.125f - MathF.Floor(x + 0.125f)) * 4f) & 3, TextAntialias.Grayscale, GlyphHinting.Light);
                var entries = list.GlyphsReserve(1, out int start);
                entries[0] = new GlyphEntry { Glyph = glyph, Position = new Vector2(x, 24f), Color = ink };
                list.GlyphsCommit(start, 1);
                renderer.Draw(list, surface);
                // The row halfway up the stem, its coverage in linear light: (lin(px) − lin(ground)) / (lin(ink) − lin(ground)).
                double g = Linear(ground.R), k = Linear(ink.R), sum = 0;
                for (int px = 0; px < 32; px++) sum += (Linear((byte)(surface.GetPixelArgb(px, 19) >> 16)) - g) / (k - g);
                return (float)sum;
            }
            for (int q = 0; q < 4; q++)
            {
                float x = 10f + q * 0.25f;
                float dark = Stem(new Rgba(0x18, 0x18, 0x1B, 255), new Rgba(0xF4, 0xF4, 0xF5, 255), x);
                float light = Stem(new Rgba(0xFF, 0xFF, 0xFF, 255), new Rgba(0x09, 0x09, 0x0B, 255), x);
                Check(MathF.Abs(dark - light) < 0.05f, $"at x {x}: {dark:0.000} px on dark, {light:0.000} px on light");
            }
        });
    }

    // glyph of strike loaded with load, its outline moved right by phase
    // quarter pixels, widened on x by darken (26.6) and rendered: its box and
    // its rows, tightly packed.
    static (int Left, int Top, int Width, int Rows, byte[] Raster) Rendered(FontStrike strike, ushort glyph, int load, int phase, int darken, TextAntialias edges)
    {
        strike.Activate();
        IntPtr face = strike.Font.FtFace;
        Check(FT.FT_Load_Glyph(face, glyph, load) == 0, "the reference loads");
        IntPtr slot = FT.Read<IntPtr>(face, FT.Face_Glyph);
        FT.FT_Outline_Translate(slot + FT.Slot_Outline, phase * 16, 0);
        if (darken != 0) FT.FT_Outline_EmboldenXY(slot + FT.Slot_Outline, darken, 0);
        Check(FT.FT_Render_Glyph(slot, edges == TextAntialias.Subpixel ? FT.RENDER_MODE_LCD : FT.RENDER_MODE_NORMAL) == 0, "the reference renders");
        IntPtr bitmap = slot + FT.Slot_Bitmap;
        int rows = (int)FT.Read<uint>(bitmap, FT.Bitmap_Rows), bytes = (int)FT.Read<uint>(bitmap, FT.Bitmap_Width);
        int pitch = FT.Read<int>(bitmap, FT.Bitmap_Pitch);
        IntPtr buffer = FT.Read<IntPtr>(bitmap, FT.Bitmap_Buffer);
        var raster = new byte[rows * bytes];
        for (int y = 0; y < rows; y++) System.Runtime.InteropServices.Marshal.Copy(buffer + y * pitch, raster, y * bytes, bytes);
        int samples = edges == TextAntialias.Subpixel ? 3 : 1;
        return (FT.Read<int>(slot, FT.Slot_BitmapLeft), FT.Read<int>(slot, FT.Slot_BitmapTop), bytes / samples, rows, raster);
    }

    static double Linear(byte v)
    {
        double c = v / 255.0;
        return c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
    }

    static void Check(bool value, string message)
    {
        if (!value) throw new Exception(message);
    }
}

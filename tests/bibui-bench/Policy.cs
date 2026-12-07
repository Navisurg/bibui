using System.Runtime.InteropServices;
using Bibui.Core;
using Bibui.Core.Draw;
using Bibui.Core.Runtime;
using Bibui.Core.Theming;
using Bibui.Glyphs;
using Bibui.Text.FreeType.Native;

namespace BibuiBench;

/// <summary>
/// #112's pictures for text policies the GL renderer may take, drawn on the CPU
/// before it exists: the quality sentence as the text layer lays it out (its
/// glyphs and positions from a headless frame's draw list), each glyph loaded
/// and rendered by FreeType with the policy's flags, at its quarter-pixel phase,
/// on a whole-pixel baseline, and blended as the policy blends. Measured as the
/// window's pictures are (<see cref="Quality"/>).
/// </summary>
internal static unsafe class Policy
{
    private const int LOAD_TARGET_LIGHT = 1 << 16;   // FT_LOAD_TARGET_(FT_RENDER_MODE_LIGHT)

    [DllImport("libfreetype.so.6")] private static extern int FT_Outline_EmboldenXY(nint outline, nint xstrength, nint ystrength);

    private enum Blend { MaskGamma, Linear }

    // Name, load flags, blend, emboldening on x in 1/64 px, and the size in device px.
    private static readonly (string Name, int Flags, Blend Blend, int Embolden, float Size)[] Variants =
    [
        ("A-today-full-hinting-maskgamma", FT.LOAD_FORCE_AUTOHINT | FT.LOAD_TARGET_NORMAL, Blend.MaskGamma, 0, 14f),
        ("B-light-hinting-maskgamma", LOAD_TARGET_LIGHT, Blend.MaskGamma, 0, 14f),
        ("C-light-hinting-linear", LOAD_TARGET_LIGHT, Blend.Linear, 0, 14f),
        ("D-light-hinting-linear-darken-eighth-px", LOAD_TARGET_LIGHT, Blend.Linear, 8, 14f),
        ("E-light-hinting-linear-darken-quarter-px", LOAD_TARGET_LIGHT, Blend.Linear, 16, 14f),
        ("F-unhinted-linear", FT.LOAD_NO_HINTING, Blend.Linear, 0, 14f),
        ("G-light-hinting-linear-2x", LOAD_TARGET_LIGHT, Blend.Linear, 0, 28f),
        ("H-unhinted-linear-2x", FT.LOAD_NO_HINTING, Blend.Linear, 0, 28f),
    ];

    public static int Write(string outDir)
    {
        Directory.CreateDirectory(outDir);
        using var csv = new StreamWriter(Path.Combine(outDir, "policy.csv"));
        csv.WriteLine("variant,theme,stem_l_px,stem_l_linear_px,touching,touching_linear,pairs");
        foreach (string theme in (string[])["bibui-dark", "bibui-light"])
        {
            // The 14 px variants, one above the other at 3×: the sheet a person compares.
            var sheet = new List<byte>();
            int sheetWidth = 0, sheetHeight = 0;
            foreach (var (name, flags, blend, embolden, size) in Variants)
            {
                var (list, bg) = Laid(theme, size);
                var q = Draw(list, bg, flags, blend, embolden, out byte[] rgba, out int width);
                if (size == 14f)
                {
                    const int Z = 3;
                    sheetWidth = (q.Right - q.Left) * Z;
                    for (int y = q.Top * Z; y < q.Bottom * Z; y++, sheetHeight++)
                        for (int x = q.Left * Z; x < q.Right * Z; x++)
                            for (int c = 0; c < 4; c++) sheet.Add(rgba[((y / Z) * width + x / Z) * 4 + c]);
                }

                q.Save(rgba, width, Path.Combine(outDir, $"{name}-{theme}"));
                csv.WriteLine($"{name},{theme},{q.Stem:0.00},{q.StemLinear:0.00},{q.Touching},{q.TouchingLinear},{q.Pairs}");
                Console.WriteLine($"{name,-40} {theme,-12} stem of l {q.Stem:0.00} px ({q.StemLinear:0.00} in linear light), {q.Touching} of {q.Pairs} pairs touching ({q.TouchingLinear} in linear light)");
            }
            File.WriteAllBytes(Path.Combine(outDir, $"sheet-{theme}.png"),
                Bibui.Core.Imaging.Png.Encode(sheet.ToArray(), sheetWidth, sheetHeight, sheetWidth * 4, Bibui.Core.Imaging.ChannelOrder.Rgba, Bibui.Core.Imaging.AlphaMode.Straight));
        }
        return 0;
    }

    // The sentence laid out by bibui, headless, at scale 1: its draw list and the page's background.
    private static (DrawList List, Rgba Background) Laid(string theme, float size)
    {
        var r = BibuiRuntime.Create();
        r.SetTheme(ThemeRegistry.Load(theme));
        r.BeginBuild(new Bibui.Core.Runtime.Platform.WindowFrame(1800, 160, 1f, 60f));
        var page = r.BeginParent(r.Column().Sized(Size.Fill, Size.Fill));
        page.Style = new Style { Padding = EdgeInsets.All(20f), BackgroundColor = UiColor.Background };
        r.Text(Tools.Sentence, FontSize.Px(size));
        r.EndParent(page);
        r.EndBuild();
        Rgba bg = default;
        foreach (ref readonly var op in r.DrawList.Ops)
            if (op.Kind == DrawOpKind.Rect) { bg = op.Paint.Color; break; }
        return (r.DrawList, bg);
    }

    private static Quality Draw(DrawList list, Rgba bg, int flags, Blend blend, int embolden, out byte[] rgba, out int width)
    {
        const int Width = 1800, Height = 160;
        (width, rgba) = (Width, new byte[Width * Height * 4]);
        for (int i = 0; i < Width * Height; i++) (rgba[i * 4], rgba[i * 4 + 1], rgba[i * 4 + 2], rgba[i * 4 + 3]) = (bg.R, bg.G, bg.B, 255);
        foreach (ref readonly var op in list.Ops)
        {
            if (op.Kind != DrawOpKind.Glyphs) continue;
            var strike = list.FaceAt(op.Resource).Strike(op.C);
            var glyphs = list.Glyphs.Slice(op.Start, op.Count);
            var positions = list.Points.Slice(op.Start2, op.Count);
            var table = MaskGamma.Table(op.Color.R, op.Color.G, op.Color.B);
            var pen = new float[Tools.Sentence.Length];
            for (int c = 0, g = 0; c < Tools.Sentence.Length; c++)
            {
                if (op.Count != Tools.Sentence.Length && Tools.Sentence[c] == ' ') { pen[c] = float.NaN; continue; }
                pen[c] = op.A + positions[g++].X;
            }
            int baseline = (int)MathF.Floor(op.B + 0.5f);
            for (int g = 0; g < glyphs.Length; g++)
            {
                // x: the pen at a quarter pixel (+1/8 floored, as today), the phase moved into the outline; y: a whole pixel.
                float px = op.A + positions[g].X + 0.125f;
                int ix = (int)MathF.Floor(px), phase = (int)((px - ix) * 4f) & 3;
                strike.Activate();
                nint face = strike.Font.FtFace;
                if (FT.FT_Load_Glyph(face, glyphs[g], flags | FT.LOAD_NO_BITMAP | FT.LOAD_IGNORE_GLOBAL_ADVANCE_WIDTH) != 0) continue;
                nint slot = FT.Read<nint>(face, FT.Face_Glyph);
                if (embolden != 0) FT_Outline_EmboldenXY(slot + FT.Slot_Outline, embolden, 0);
                if (phase != 0) FT.FT_Outline_Translate(slot + FT.Slot_Outline, phase * 16, 0);
                if (FT.FT_Render_Glyph(slot, FT.RENDER_MODE_NORMAL) != 0) continue;
                nint bmp = slot + FT.Slot_Bitmap;
                int rows = (int)FT.Read<uint>(bmp, FT.Bitmap_Rows), cols = (int)FT.Read<uint>(bmp, FT.Bitmap_Width);
                int pitch = FT.Read<int>(bmp, FT.Bitmap_Pitch);
                byte* buf = (byte*)FT.Read<nint>(bmp, FT.Bitmap_Buffer);
                int left = ix + FT.Read<int>(slot, FT.Slot_BitmapLeft), top = baseline - FT.Read<int>(slot, FT.Slot_BitmapTop);
                for (int y = 0; y < rows; y++)
                    for (int x = 0; x < cols; x++)
                    {
                        int dx = left + x, dy = top + y;
                        if (dx < 0 || dy < 0 || dx >= Width || dy >= Height) continue;
                        int i = (dy * Width + dx) * 4;
                        float cov = buf[y * pitch + x] / 255f;
                        if (blend == Blend.MaskGamma) cov = table[buf[y * pitch + x]] / 255f;
                        for (int ch = 0; ch < 3; ch++)
                        {
                            byte src = ch == 0 ? op.Color.R : ch == 1 ? op.Color.G : op.Color.B;
                            rgba[i + ch] = blend == Blend.Linear
                                ? Encode(Decode(src) * cov + Decode(rgba[i + ch]) * (1 - cov))
                                : (byte)MathF.Round(src * cov + rgba[i + ch] * (1 - cov));
                        }
                    }
            }
            return Quality.Measure(Tools.Sentence, pen, op.B, op.C, op.Color, rgba, Width);
        }
        return default;
    }

    // The sRGB transfer, both ways: what GL_FRAMEBUFFER_SRGB does on a blend.
    private static float Decode(byte v) { float c = v / 255f; return c <= 0.04045f ? c / 12.92f : MathF.Pow((c + 0.055f) / 1.055f, 2.4f); }
    private static byte Encode(float l) => (byte)MathF.Round(255f * (l <= 0.0031308f ? l * 12.92f : 1.055f * MathF.Pow(l, 1f / 2.4f) - 0.055f));
}

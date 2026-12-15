using System.Numerics;
using Bibui.Core.Draw;
using StrikeNode = Bibui.Text.FreeType.StrikeNode;

namespace Bibui.Core;

/// <summary>
/// Text, icons and the backdrop blur. Split out because they are the draws that
/// need more than geometry and a paint: text is recorded glyph by glyph as the
/// text layer's glyph nodes, icons parse SVG from the registry, and the blur
/// snapshots the surface. The paint machinery for those stays on DrawingContext
/// — this file owns the drawing.
/// </summary>
public readonly ref partial struct DrawContext
{
    // Half a quarter pixel: a pen lands on the quarter pixel x + 1/8 floors to.
    private const float SubpixelBias = 1f / 8f;

    /// <summary>
    /// Ascent and descent of <paramref name="font"/> at this canvas's scale, in
    /// physical px: one baseline for every glyph of a text.
    /// </summary>
    public TextMetrics FontMetrics(in Font font) => TextLayer.StyleFromFont(Fonts, font, Scale).Metrics;

    /// <summary>
    /// Baseline-to-baseline distance between wrapped lines, in logical px — the
    /// leading that <see cref="Fonts.LineHeight"/> does not bake into a single line.
    /// </summary>
    public static float LineAdvance(float fontSize) => TextLayer.LineAdvanceFromSize(fontSize);

    /// <summary>
    /// One line of <paramref name="text"/> in <paramref name="font"/>, drawn as a
    /// <see cref="Text"/> is: walked as layout walks a text (TextLayer.GlyphsFromChars)
    /// and recorded from its glyphs, at (<paramref name="x"/>, <paramref name="top"/>) in
    /// physical px, its ascent at the top. For a draw callback's own text.
    /// </summary>
    public void DrawText(ReadOnlySpan<char> text, float x, float top, in Font font, Rgba color)
    {
        if (text.IsEmpty) return;
        var style = TextLayer.StyleFromFont(Fonts, font, Scale);
        DrawGlyphs(TextLayer.GlyphsFromChars(Fonts, text, style), x, top - style.Metrics.Ascent, color);
    }

    /// <summary>
    /// <paramref name="text"/> in <paramref name="font"/>, its ascent at
    /// <paramref name="top"/>: recorded from the glyphs layout walked it into
    /// this frame, or walked again when it has none, or ones walked in another style.
    /// </summary>
    internal void DrawTextTop(Text text, float x, float top, in Font font, Rgba color)
    {
        if (text.Content.IsEmpty) return;
        var style = TextLayer.StyleFromFont(Fonts, font, Scale);
        var glyphs = TextLayer.GlyphsAreCurrent(Fonts, text.Glyphs, style) ? text.Glyphs : TextLayer.GlyphsFromChars(Fonts, text.Content, style);
        DrawGlyphs(glyphs, x * Scale, top * Scale - style.Metrics.Ascent, color);
    }

    // The glyphs a text was walked into, its pen at (x, baselineY) in physical
    // px, recorded one entry each: the pen through the transform in force, in
    // device px, the glyph node of its strike at the device size, of the
    // pen's quarter pixel and hinted for the canvas's scale, and the colour.
    // Under a rotation or a skew nothing is recorded: text is drawn only
    // upright, as the managed renderer always drew it (#144).
    // Every glyph is recorded, a space too: what a node's raster holds is the text layer's
    // rasteriser's, and a renderer that renders glyphs itself (Skia, a colour
    // emoji) may draw what that one has nothing for.
    //
    // The pen is mapped in two steps, the text's origin through the transform
    // and then each glyph's pen times its scale, as renderers placed text
    // before glyphs were recorded in device px: a glyph lands on the device
    // pixel, and the quarter pixel, it always did.
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private void DrawGlyphs(GlyphSpan span, float x, float baselineY, Rgba color)
    {
        var fonts = Fonts;
        var glyphs = TextLayer.GlyphsOf(fonts, span);
        if (glyphs.IsEmpty) return;
        ref readonly var m = ref _ctx.Transform();
        if (!(m.M12 == 0f && m.M21 == 0f && m.M11 == m.M22 && m.M11 > 0f)) return;
        float s = m.M11;
        var origin = Vector2.Transform(new Vector2(x, baselineY), m);
        var entries = List.GlyphsReserve(glyphs.Length, out int start);
        var hinting = TextLayer.HintingFromScale(Scale);
        int used = 0;
        int from = 0;                  // the Id of the text's strike the glyph is set in; 0 is none
        StrikeNode? strike = null;     // and the strike drawn at the device size
        foreach (ref readonly var g in glyphs)
        {
            if (g.Strike != from)
            {
                from = g.Strike;
                var node = TextLayer.StrikeFromId(fonts, from);
                strike = s == 1f ? node : TextLayer.StrikeScaled(fonts, node, s);
            }
            float px = s == 1f ? origin.X + g.PenX : origin.X + g.PenX * s;
            float py = s == 1f ? origin.Y + g.PenY : origin.Y + g.PenY * s;
            float biased = px + SubpixelBias;
            var glyph = TextLayer.GlyphFromStrike(fonts, strike!, g.Glyph, (int)((biased - MathF.Floor(biased)) * 4f) & 3, hinting);
            if (glyph.Id == 0) continue;   // a glyph id past its font's: nothing to name
            entries[used++] = new GlyphEntry { Glyph = glyph, Position = new Vector2(px, py), Color = color };
        }
        List.GlyphsCommit(start, used);
    }

    // An icon with no path: one glyph in the built-in Inter's SemiBold, centred
    // in the logical rect.
    private void DrawGlyphCentered(ReadOnlySpan<char> text, float rectX, float rectY, float rectW, float rectH,
        float fontSize, Rgba color)
    {
        var style = TextLayer.StyleFromFaceSize(Fonts, TextLayer.FaceBuiltIn(Fonts, 600), fontSize * Scale);
        var metrics = style.Metrics;
        float textWidth = TextLayer.WidthFromChars(Fonts, text, style, 1f);
        float textHeight = metrics.Descent - metrics.Ascent;
        float textX = (rectX * Scale) + ((rectW * Scale) - textWidth) / 2f;
        float baselineY = (rectY * Scale) + ((rectH * Scale) - textHeight) / 2f - metrics.Ascent;

        DrawGlyphs(TextLayer.GlyphsFromChars(Fonts, text, style), textX, baselineY, color);
    }

    /// <summary>
    /// Draws a Lucide-style icon by name (24×24 viewBox, stroke-based), centred
    /// on (<paramref name="cx"/>, <paramref name="cy"/>) in logical px and scaled
    /// from 24 px to <paramref name="size"/>: what <c>runtime.Icon</c> draws in
    /// its box, for a component that draws an icon of its own.
    ///
    /// An unknown or null name draws a fallback glyph — the uppercase first letter,
    /// or "·" if empty — so the layout slot is never silently blank and a shipped
    /// app does not fall over. An unknown name is still a mistake: check one that
    /// comes from data with <see cref="Icons.IsKnown"/>.
    /// </summary>
    public void DrawIcon(string? iconName, float cx, float cy, float size, Rgba color)
    {
        var srcPath = SvgPathParser.Parse(IconRegistry.Get(iconName));
        if (srcPath is null)
        {
            var glyph = string.IsNullOrEmpty(iconName)
                ? new System.Text.Rune('·')
                : System.Text.Rune.TryCreate(char.ToUpperInvariant(iconName[0]), out var r) ? r : System.Text.Rune.ReplacementChar;
            Span<char> chars = stackalloc char[2];
            int length = glyph.EncodeToUtf16(chars);
            DrawGlyphCentered(chars[..length], cx - size / 2f, cy - size / 2f, size, size, size * 0.75f, color);
            return;
        }

        // Scale from the 24×24 viewbox to the target size. Position is applied by
        // the canvas rather than baked into the path, so the cached geometry is the
        // same for every instance of an icon at a given size — bake the translation
        // in and every on-screen position would be its own entry.
        float s = size / 24f * Scale;

        // The parse is process-wide and backend-free. The icon is added at its own
        // 24-unit scale and mapped to the target size, so a renderer builds the
        // parsed path and then scales it, in that order: the scaled geometry is
        // exactly what scaling the parsed path gives.
        var scaledPath = Path(
            CacheKey.Of([CacheKey.Bits(s)], CacheKey.OfString(iconName)),
            (srcPath, s),
            static (p, path) => path.AddPath(p.srcPath, Matrix3x2.CreateScale(p.s, p.s)));

        float strokeW = MathF.Max(1f, 1.5f * (size / 18f) * Scale);
        var paint = new Paint { Stroke = color, StrokeWidth = strokeW, Cap = StrokeCap.Round, Join = StrokeJoin.Round };

        PushTransform(Matrix3x2.CreateTranslation((cx - size / 2f) * Scale, (cy - size / 2f) * Scale));
        DrawPath(scaledPath, paint);
        PopTransform();
    }

    /// <summary>
    /// Blurs what is already painted in this rect, so a translucent fill over it
    /// reads as frosted glass. Call before painting the node's own content.
    ///
    /// An operation rather than access to the surface: the snapshot it needs is a
    /// picture of the frame so far, so there is no key that could name it and no
    /// way to cache it. Exposing the surface would hand callers a factory for
    /// exactly the uncached native objects the rest of this API exists to avoid.
    /// </summary>
    internal void BlurBackdrop(float x, float y, float w, float h, float sigma)
    {
        if (sigma <= 0f)
        {
            return;
        }

        // Snapshot a region padded by ~2 sigma so the blur kernel has real neighbouring
        // pixels to sample at the edges; otherwise the snapshot's own edges read as
        // transparent and the border fades. The paint is then clipped back to the exact
        // unpadded rect so the extra margin never bleeds onto neighbouring content.
        float pad = sigma * 2f;
        float padX = MathF.Max(0f, x - pad);
        float padY = MathF.Max(0f, y - pad);
        float padRight = x + w + pad;
        float padBottom = y + h + pad;
        if (SurfaceWidth > 0f)
        {
            padRight = MathF.Min(padRight, SurfaceWidth);
        }
        if (SurfaceHeight > 0f)
        {
            padBottom = MathF.Min(padBottom, SurfaceHeight);
        }

        var physSubset = new PixelRect(
            (int)MathF.Round(padX * Scale), (int)MathF.Round(padY * Scale),
            (int)MathF.Round(padRight * Scale), (int)MathF.Round(padBottom * Scale));
        if (physSubset.Width <= 0 || physSubset.Height <= 0)
        {
            return;
        }

        var clipRect = new RectF(x * Scale, y * Scale, (x + w) * Scale, (y + h) * Scale);
        ref var op = ref List.Push(DrawOpKind.BackdropBlur);
        (op.Region, op.Rect, op.A) = (physSubset, clipRect, sigma * Scale);
    }
}

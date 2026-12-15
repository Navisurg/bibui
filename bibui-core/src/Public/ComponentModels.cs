namespace Bibui.Core;

/// <summary>
/// A text: the UTF-16 <see cref="Content"/>, drawn as it stands on one line in
/// one font. Built with <c>runtime.Text</c>, which says everything
/// about it in the call; only its <see cref="Size"/> may be changed afterwards.
/// </summary>
public sealed class Text : UiNode
{
    internal Text() { }

    // Its own copy of what it shows: a pooled text keeps the buffer from frame
    // to frame, so it is allocated again only for a longer text.
    internal readonly BibuiStr ContentStr = new(0);

    // Its glyphs in Fonts.FrameGlyphs, as layout's walk (TextLayer.GlyphsFromChars)
    // last returned them, with the style they were walked in: the painter
    // records from them when the span is this frame's and the style matches,
    // and walks the chars itself when not.
    internal GlyphSpan Glyphs;

    /// <summary>
    /// What it shows: a copy of the text it was built with, so what the
    /// caller passed may change as soon as the call returns.
    /// </summary>
    public ReadOnlySpan<char> Content => ContentStr.Str;

    /// <summary>
    /// Its size, always said: what it was built with, or the size pushed with
    /// <c>runtime.BeginFontSize</c>, or <see cref="ComponentSize.Md"/>. Set it
    /// on the text that came back to change it.
    /// </summary>
    public FontSize Size { get; set; } = ComponentSize.Md;

    /// <summary>Its weight: the one pushed with <c>runtime.BeginFontFace</c> when it was built.</summary>
    public FontWeight Weight { get; internal set; }

    /// <summary>Which of the theme's families it is set in.</summary>
    public FontSlot Family { get; internal set; }

    /// <summary>Its colour; null is <see cref="UiColor.TextPrimary"/>.</summary>
    public UiColor? Color { get; internal set; }
}

/// <summary>Which of the theme's families a text is set in. <see cref="Count"/> is not a family: it is how many there are.</summary>
public enum FontSlot { Body, Display, Heading, Mono, Count }

/// <summary>
/// The face of a family a text is set in: its weight, upright or italic. The
/// value is the face's column in the runtime's slot table; bit 0 is bold, bit 1
/// italic. <see cref="Count"/> is not a face: it is how many there are, for
/// tables sized by them.
/// </summary>
public enum FontWeight { Regular = 0, Bold = 1, Italic = 2, BoldItalic = 3, Count = 4 }

public enum ComponentSize { Sm, Md, Lg, Xl, Xxl }

/// <summary>
/// How large a text is: one of the theme's size steps, or a size in logical
/// pixels. A step converts to one, so anything that takes a step takes this.
/// Pixels are for text that scales with something continuous — a view zoomed
/// by the caller lays its text out at the step's size times the zoom.
/// </summary>
public readonly record struct FontSize
{
    private readonly ComponentSize _step;
    private readonly float _pixels;   // 0: the step

    private FontSize(ComponentSize step, float pixels) => (_step, _pixels) = (step, pixels);

    /// <summary><paramref name="pixels"/> logical px, whatever the theme's steps are.</summary>
    public static FontSize Px(float pixels) => new(default, pixels > 0f ? pixels
        : throw new ArgumentOutOfRangeException(nameof(pixels), pixels, "A font size is larger than zero."));

    public static implicit operator FontSize(ComponentSize step) => new(step, 0f);

    /// <summary>The size in logical px, under <paramref name="theme"/>'s steps.</summary>
    internal float In(Bibui.Core.Theming.ThemeTokens theme) => _pixels > 0f ? _pixels : FontResolution.SizeFromStep(_step, theme);

    /// <summary>The same size times <paramref name="factor"/>, in pixels.</summary>
    public FontSize Times(float factor, Bibui.Core.Theming.ThemeTokens theme) => Px(In(theme) * factor);
}
public enum BadgeVariant { Default, Primary, Success, Destructive, Outline }
// AccentForeground is the colour that reads *on* an accent fill, not the accent
// itself — the pair a Primary button needs.
public enum TextColor { Primary, Secondary, Disabled, Accent, AccentForeground }

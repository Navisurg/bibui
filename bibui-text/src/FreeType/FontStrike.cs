using Bibui.Stdlib;

namespace Bibui.Text.FreeType;

/// <summary>
/// A handle to one <see cref="Font"/> at one physical px size: the strike that
/// measures and shapes it (<see cref="TextEngine.Strike(Font, float)"/>).
///
/// <para>The engine frees a strike unused for 600 frames and counts its node's
/// generation up; a call on a stale handle makes the strike again first. Two
/// handles are equal when they name the same font and size.</para>
///
/// <para>Advances are FreeType's linear (unhinted) ones, so text is measured
/// at subpixel precision. <c>default</c> is no strike: zero metrics, advances
/// and glyphs. Confined to its engine's thread.</para>
/// </summary>
public readonly struct FontStrike : IEquatable<FontStrike>
{
    /// <summary>The font; null for the default handle.</summary>
    public readonly Font Font;

    /// <summary>Physical px per em.</summary>
    public readonly float Size;

    /// <summary>The line metrics at <see cref="Size"/>.</summary>
    public readonly FontMetrics Metrics;

    // Size over the bitmap size a bitmap-only face's strike picked; 1 for an outline face.
    internal readonly float BitmapScale;

    // Stale once Gen differs from the node's. A reference is safe: the engine never lets a node go.
    internal readonly StrikeNode? Node;
    internal readonly uint Gen;

    internal FontStrike(StrikeNode node)
    {
        Font = node.Font;
        Size = node.Size;
        Metrics = node.Metrics;
        BitmapScale = node.BitmapScale;
        Node = node;
        Gen = node.Gen;
    }

    /// <summary>
    /// Makes this size the active one on the font's FreeType face. Strikes of a
    /// font share the face and its glyph slot: call it right before a load.
    /// </summary>
    public void Activate()
    {
        if (Font is null) return;
        Font.Engine.LoadedGlyph = null;     // the caller loads next
        TextEngine.StrikeActivate(Font.Engine.StrikeNodeFrom(this));
    }

    /// <summary>The linear advance of <paramref name="glyph"/> in px.</summary>
    public float Advance(uint glyph)
    {
        if (Font is null) return 0f;
        return TextEngine.StrikeAdvance(Font.Engine.StrikeNodeFrom(this), glyph);
    }

    /// <summary>Shapes <paramref name="text"/> (a grapheme cluster) with HarfBuzz into <paramref name="into"/>, cleared first.</summary>
    public void Shape(ReadOnlySpan<char> text, GlyphRun into)
    {
        into.Clear();
        if (Font is null) return;
        var engine = Font.Engine;
        TextEngine.StrikeShape(engine, engine.StrikeNodeFrom(this), text, into);
        into.Strike = this;
    }

    public bool Equals(FontStrike other) => Font == other.Font && Size.Equals(other.Size);

    public override bool Equals(object? obj) => obj is FontStrike other && Equals(other);

    public override int GetHashCode() => HashCode.Combine(Font, Size);

    public static bool operator ==(FontStrike a, FontStrike b) => a.Equals(b);

    public static bool operator !=(FontStrike a, FontStrike b) => !a.Equals(b);

    public override string ToString() => Font is null ? "no strike" : $"{Font} @ {Size}px";
}

/// <summary>
/// A strike: one font at one size. On the engine's chains and LRU while live, on
/// its free list once freed; never let go while the engine lives. Written only
/// by the engine's strike functions, on its thread.
/// </summary>
internal sealed class StrikeNode : IHashClassNode<StrikeNode>, IDllClassNode<StrikeNode>
{
    public StrikeNode? HashNext { get; set; }
    public ulong Key { get; set; }              // StrikeKey(font, size)
    public StrikeNode? Next { get; set; }       // the LRU while live, least recently used first; the free list while free
    public StrikeNode? Prev { get; set; }       // the LRU while live

    public uint Gen;                  // counted up each time the node is freed (S6): a handle with another is stale
    public ulong LastFrame;           // TextEngine.Frame that last used it
    public Font Font = null!;         // the engine's, opened for the engine's life
    public int Id;                    // from 1, kept through reuse: a glyph node's key names its strike by it
    public float Size;                // physical px per em
    public FontMetrics Metrics;
    public float BitmapScale;         // see FontStrike.BitmapScale
    public nint FtSize;               // its FT_Size on the font's face; FreeType's, done when the node is freed
    public nint HbFont;               // its hb_font; HarfBuzz's, destroyed when the node is freed

    // Kept with the node across reuse (popped when made again), released with the engine.
    public Arena Arena;
    public ArenaSlice<float> Advances;       // per glyph id, px; NaN until loaded
    public ArenaSlice<DirectGlyph> Direct;   // per char below 256 (TextLayer.GlyphDirect)
    public ArenaSlice<GlyphSlot> GlyphSlots; // the glyph nodes recorded this frame, by glyph id and phase (TextEngine.GlyphFromStrike)
}

/// <summary>
/// A glyph node recorded in its strike this frame, by glyph id's low 8 bits and
/// phase, so the next ask this frame skips the engine's chains. Good only in the
/// frame it was filled in, which no recorded node outlives.
/// </summary>
internal struct GlyphSlot
{
    public ulong Frame;      // TextEngine.Frame + 1 when it was filled; 0 for never
    public GlyphRef Ref;
    public ushort Glyph;     // the slot is shared by ids with the same low 8 bits
    public GlyphHinting Hinting;
}

/// <summary>A char below 256's glyph and advance, filled the first time it is measured the slow way.</summary>
internal struct DirectGlyph
{
    public ushort Glyph;
    public bool Filled;
    public float Advance;
}

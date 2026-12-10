using Bibui.Stdlib;

namespace Bibui.Text.FreeType;

/// <summary>
/// One <see cref="Font"/> at one physical pixel size: a handle to the strike
/// that measures and shapes it. Get one from
/// <see cref="TextEngine.Strike(Font, float)"/>; asking again for the same font
/// and size is a lookup.
///
/// <para><b>A handle.</b> The strike itself is a node of its engine's
/// (<see cref="StrikeNode"/>): its FreeType size, its HarfBuzz font, its
/// advances. <see cref="Node"/> and <see cref="Gen"/> say which node, and
/// which use of it. The engine frees a strike nobody asked for in 600 of its
/// frames, and counts the node's generation up, so a handle kept past that is
/// stale (an engine counts frames only when the text layer ends one, so one
/// used on its own keeps every strike). What a handle
/// carries stays true of its font and size (they are what a strike is made
/// from); what it asks of the node (<see cref="Activate"/>,
/// <see cref="Advance"/>, <see cref="Shape"/>) makes the strike again first
/// when it was freed. Two handles are equal when they name the same font at
/// the same size, whichever node holds it.</para>
///
/// <para><b>Advances.</b> FreeType's <i>linear</i> (unhinted, 16.16) advances, so
/// text measures and positions at subpixel precision (the hinted advance would
/// move layouts by 1-6%), as the Skia backend's text paint measures. Drawing a
/// strike's glyphs is a rasterizer's, from the glyph nodes the text layer
/// makes in it (<see cref="TextLayer.GlyphRasterInto"/>).</para>
///
/// <para><c>default</c> is no strike: no font, size 0, zero metrics;
/// <see cref="Activate"/> does nothing, every advance is 0 and shaping gives no
/// glyphs. Confined to its engine's thread.</para>
/// </summary>
public readonly struct FontStrike : IEquatable<FontStrike>
{
    /// <summary>The font; null for the default handle.</summary>
    public readonly Font Font;

    /// <summary>Physical px per em.</summary>
    public readonly float Size;

    /// <summary>The line metrics at <see cref="Size"/>.</summary>
    public readonly FontMetrics Metrics;

    // How much a bitmap-only face's glyphs are scaled to reach Size: the size
    // over the bitmap size the strike picked. 1 for an outline face.
    internal readonly float BitmapScale;

    // Its node, and the node's generation when the handle was made: the handle
    // is stale once they differ. A reference, not an index: the engine never
    // lets a node go (a freed one waits on its free list), so the reference
    // always names a node, and reading it needs no store of nodes to index.
    // Null for the default handle.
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
    /// Makes this strike's size the active one on its font's FreeType face
    /// (<see cref="Font.FtFace"/>), for a load at this size. Every strike of a
    /// font shares the face, its active size and its one glyph slot: call it on
    /// the engine's thread right before loading a glyph, and read the slot before
    /// anything else of the font's engine is called.
    /// </summary>
    public void Activate()
    {
        if (Font is null) return;
        TextEngine.StrikeActivate(Font.Engine.StrikeNodeFrom(this));
    }

    /// <summary>The linear advance of <paramref name="glyph"/> in px: FreeType's 16.16 linearHoriAdvance as a float.</summary>
    public float Advance(uint glyph)
    {
        if (Font is null) return 0f;
        return TextEngine.StrikeAdvance(Font.Engine.StrikeNodeFrom(this), glyph);
    }

    /// <summary>
    /// Shapes <paramref name="text"/> with HarfBuzz, the font's default features
    /// on, into <paramref name="into"/> (cleared first): a grapheme cluster the
    /// text layer sets in the cluster face, whose sequence the font's ligature
    /// makes one glyph.
    /// </summary>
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
/// A strike: one font at one size, and what every glyph of it shares. A node
/// of its engine's, referred to by handles (<see cref="FontStrike"/>) and
/// styles, so a class (rule C4): found by its key on the engine's chains
/// (<see cref="TextEngine.StrikeHeads"/>), on the engine's LRU while live, and
/// on its free list once freed, its generation counted up, to be made again by
/// the next new strike. Never let go while the engine lives. Written only by
/// the engine's strike functions, on the engine's thread.
/// </summary>
internal sealed class StrikeNode : IHashClassNode<StrikeNode>, IDllClassNode<StrikeNode>
{
    public StrikeNode? HashNext { get; set; }   // its chain in TextEngine.StrikeHeads while live
    public ulong Key { get; set; }              // StrikeKey(font, size): what the chains find it by
    public StrikeNode? Next { get; set; }       // the LRU while live, least recently used first; the free list while free
    public StrikeNode? Prev { get; set; }       // the LRU while live

    public uint Gen;                  // counted up each time the node is freed (S6): a handle with another is stale
    public ulong LastFrame;           // the engine's frame (TextEngine.Frame) that last used it
    public Font Font = null!;         // its font: the engine's, opened for the engine's life
    public int Id;                    // 1, 2, …: its number among the engine's strike nodes, set when first made and kept
                                      // through reuse; unique among live strikes, so a glyph node's key names its strike by it
    public float Size;                // physical px per em
    public FontMetrics Metrics;
    public float BitmapScale;         // see FontStrike.BitmapScale
    public nint FtSize;               // its FT_Size on the font's face; FreeType's, done when the node is freed
    public nint HbFont;               // its hb_font; HarfBuzz's, destroyed when the node is freed

    // The strike's own memory, kept with the node across reuse (popped to 0
    // when the node is made again) and released with the engine: the advances
    // and the direct tables below, bulk data read in order, so values on an arena.
    public Arena Arena;
    public ArenaSlice<float> Advances;       // per glyph id, px; NaN until loaded
    public ArenaSlice<DirectGlyph> Direct;   // per char below 256 (TextLayer.GlyphDirect)
    public ArenaSlice<GlyphSlot> GlyphSlots; // the glyph nodes recorded this frame, by glyph id and phase (TextEngine.GlyphFromStrike)
}

/// <summary>
/// A glyph node recorded in its strike this engine frame, by its glyph id's
/// low 8 bits and its phase (<see cref="TextEngine.GlyphSlotOf"/>): the ref
/// <see cref="TextEngine.GlyphFromStrike"/> gave for that glyph, phase and
/// edges, so the next ask for it this frame reads one entry of the strike's
/// table instead of the engine's chains and the node. Good only in the frame
/// it was filled in: a node recorded this frame is freed at no frame's end
/// before the next, and the engine counts its frame up at that end, so no slot
/// outlives what it names. The zero slot was filled in no frame.
/// </summary>
internal struct GlyphSlot
{
    public ulong Frame;      // TextEngine.Frame + 1 when it was filled; 0 for never
    public GlyphRef Ref;     // the node GlyphFromStrike gave
    public ushort Glyph;     // its glyph id: the slot is shared by the ids with the same low 8 bits
    public byte Edges;       // its edges and hinting (TextEngine.EdgesOf)
}

/// <summary>
/// For a char below 256, its glyph and advance in physical px, side by side,
/// once <see cref="Filled"/>: layout's walk reads one entry per char. Filled
/// the first time the char is measured the slow way
/// (<see cref="TextEngine.StrikeNext"/>).
/// </summary>
internal struct DirectGlyph
{
    public ushort Glyph;
    public bool Filled;
    public float Advance;
}

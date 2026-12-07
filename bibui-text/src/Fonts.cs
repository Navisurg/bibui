using Bibui.Stdlib;
using Bibui.Text.FreeType;

namespace Bibui.Text;

/// <summary>
/// Everything about text that is not drawing it: the typefaces, a font's
/// metrics, how wide a text is, its glyphs, and where it breaks into lines at a
/// width. Text is UTF-16 throughout. Layout, the painter and the runtime all ask
/// this one instance, so what is drawn is what was measured: a text's glyphs are
/// walked from per-character tables (<see cref="FontStrike"/>), and a
/// <c>Text</c> layout walked is drawn from that walk.
///
/// <para>It knows nothing about a canvas, and nothing about a raster backend:
/// faces, metrics and measurements come from the FreeType + HarfBuzz engine it
/// owns, so whichever backend draws, layout is the same. Sizes are logical px; a measurement is
/// taken at the physical size, <c>logical × scale</c>, because hinting moves
/// glyph advances with the pixel size. A <see cref="Font"/> carries its scale,
/// so what takes one needs nothing else.</para>
///
/// <para>The runtime hands out the renderer's own instance as
/// <c>runtime.Fonts</c>, and the font a text built at some point would get as
/// <c>runtime.FontInScope()</c>.</para>
/// </summary>
public sealed class Fonts : IDisposable
{
    // The one text engine every configuration measures with, whatever draws:
    // confined to the rendering thread, as Fonts is. Everything below is data;
    // what is done with it is the functions on TextLayer (Fonts/TextLayer.cs).
    internal readonly TextEngine Engine = new();
    internal readonly FontProvider Provider;

    // Where the tables below keep their slots (ClusterTable, WrapTable),
    // committed as they grow: 16 MiB holds tables for about 100,000 wraps
    // asked within KeepWrapFrames. Released with the Fonts.
    internal const nuint ArenaCapacity = 16 << 20;
    internal readonly Arena Arena = Arena.Create(ArenaCapacity);

    // ── Styles ───────────────────────────────────────────────────────────────

    // A face at a physical size, with what text asks of it. Found by the face's
    // id and the size's bits in one 64-bit key, so a lookup hashes no name.
    // Never evicted: a style is a name others hold (StyleRun, a run's Style)
    // and holds no FreeType or HarfBuzz object. Its strike is the engine's,
    // which frees it when unused; the style's handle is renewed when it is
    // next asked for (TextLayer.StrikeOfStyle).
    internal readonly Dictionary<ulong, FontStyle> Styles = new();

    // The style asked for last: a text asks for its style up to five times (its
    // width and line height in layout, once per axis, then its baseline in the
    // painter), and texts next to each other mostly share one, so most asks
    // compare one key and skip the dictionary.
    internal FontStyle? LastStyle;

    // The edges asked for (UseTextAntialias): only handed down, the painter
    // copying it into each frame's draw list. Measuring never reads it.
    internal TextAntialias TextAntialias;

    // ── This frame's glyphs ──────────────────────────────────────────────────

    // The frame's glyph cache, keyed by the Text instead of a hash of its chars:
    // layout walks a text's glyphs into the next free slice of FrameGlyphs
    // (TextLayer.GlyphsFromChars) and the Text keeps the span; the painter
    // records from the slice instead of walking again. Emptied when layout
    // starts (TextLayer.GlyphsBegin), so all of it lives one frame. The array
    // grows when a frame needs more room and never shrinks, so once the
    // largest frame has been seen it is never allocated again. A GlyphSpan
    // walked in another frame (its Frame is not GlyphFrame) names nothing here.
    internal int GlyphFrame;
    internal TextGlyph[] FrameGlyphs = new TextGlyph[4096];
    internal int FrameGlyphCount;

    // ── Grapheme clusters ────────────────────────────────────────────────────

    // The face a grapheme cluster the text's own face cannot set is set in: the
    // built-in Inter until a platform sets up the system's colour emoji font
    // (UseClusterFont), at start-up. Always a face: with no emoji font, a
    // cluster Inter cannot set is not one this face can either, so it stays in
    // the text's own face as before. Tests set a fixture face here.
    internal FontFace ClusterFace;

    // A cluster's shape, by a 64-bit hash of its chars seeded with the style
    // it is shaped in (TextLayer.ClusterShape): HarfBuzz shapes a cluster once,
    // and every walk after copies it. A fixed table of ClusterCapacity slots,
    // made once: slots are handed out in order (ClusterUsed) until all are,
    // then the least recently used is recycled and its key removed. Clusters[0]
    // is the sentinel of the LRU ring: its NextLru the most recent, its PrevLru
    // the least. ClusterTable holds at most ClusterCapacity keys, so once it
    // has grown to hold them it pushes nothing more.
    internal const int ClusterCapacity = 1024;
    internal NodeHashTable ClusterTable;
    internal readonly ClusterShape[] Clusters = new ClusterShape[ClusterCapacity + 1];
    internal int ClusterUsed;

    // ── Wraps ────────────────────────────────────────────────────────────────

    // A text's lines at a width (TextLayer.LinesFromText), kept until they go
    // KeepWrapFrames frames unasked; then the node goes on the free list, its
    // lines' array with it, and the next miss fills it, so once the free nodes
    // cover the working set a wrap allocates nothing. Found by the low 64 bits
    // of its key in WrapTable; the node holds the whole key, and a node whose
    // key differs is a miss.
    // NOTE(k): lines handed out are good until the frame ends (WrapsEvict); held
    // past that, they may be some other wrap's.
    internal const ulong KeepWrapFrames = 60;
    internal NodeHashTable WrapTable;
    internal WrapNode[] WrapNodes = new WrapNode[64];  // by index, [0] nil: grown by doubling, never shrunk
    internal int WrapUsed;                             // nodes handed out after the nil node
    internal int WrapFirst, WrapLast;                  // the kept wraps, least recently asked first
    internal int WrapFree;                             // evicted nodes, their arrays kept, linked by Next
    internal ulong WrapFrame;

    /// <summary>Fonts on a text engine of their own, which the renderer owns with them.</summary>
    internal Fonts()
    {
        Provider = new FontProvider(Engine);
        ClusterFace = TextLayer.FaceBuiltIn(this, 400);
        ClusterTable = NodeHashTable.Create(Arena);
        WrapTable = NodeHashTable.Create(Arena);
    }

    public void Dispose()
    {
        Engine.Dispose();
        Arena.Release();
    }

    // ── Public: setting up ───────────────────────────────────────────────────

    /// <summary>
    /// Sets the face grapheme clusters this text's own faces cannot set are set
    /// in: the system's colour emoji font, as its bytes. A platform calls it once,
    /// at start-up, with the font however it gets it (on Linux,
    /// <see cref="Fontconfig.UseColorEmoji"/>). Bytes FreeType cannot open leave
    /// the face as it was; with none set, clusters stay in the built-in Inter.
    /// </summary>
    public void UseClusterFont(Bibui.Text.FreeType.FontData font) => TextLayer.ClusterFaceFromData(this, font);

    /// <summary>
    /// Asks for text's edges to be drawn <paramref name="antialias"/> from the next
    /// frame on: grayscale, the default, or subpixel, for an RGB-striped panel.
    /// Layout is the same either way.
    /// </summary>
    public void UseTextAntialias(TextAntialias antialias) => TextAntialias = antialias;

    // ── Public: line metrics in a Font ───────────────────────────────────────

    /// <summary>
    /// The height of one line of text in <paramref name="font"/>, in logical px:
    /// the font's ascent to its descent, with no leading. What layout gives a
    /// one-line text.
    /// </summary>
    public float LineHeight(in Font font) => TextLayer.LineBoxFromFont(this, font);

    /// <summary>
    /// The distance from one line's top to the next's in <paramref name="font"/>,
    /// in logical px: what layout puts between the lines of a wrapped text. At
    /// least <see cref="LineHeight"/>; the difference is the leading.
    /// </summary>
    public float LineAdvance(in Font font) => TextLayer.LineAdvanceFromSize(font.Size);

}

/// <summary>
/// How text's glyph edges are asked to be drawn: one coverage a pixel, or one per
/// colour stripe of the panel, which keeps thin stems solid at small sizes.
/// </summary>
public enum TextAntialias : byte
{
    Grayscale,
    Subpixel,
}

/// <summary>
/// Where a text too wide for its width is broken: between words, or anywhere,
/// for text where words do not matter — a log, a path, a hash.
/// </summary>
public enum TextWrap { Words, Characters }

/// <summary>Vertical extents of a font at a size, in physical px. Ascent is negative (above the baseline).</summary>
public readonly record struct TextMetrics(float Ascent, float Descent, float Leading);

/// <summary>
/// A resolved font: its size in logical px, the face it is set in, and the
/// surface scale it is measured at. Everything <see cref="Fonts"/> needs to
/// measure in it, so nothing else has to be passed alongside.
///
/// <para>A font comes from the theme, never from a family's name:
/// <c>runtime.FontInScope()</c> gives the one a text built there would get. So
/// text is set only in faces the theme provides.</para>
/// </summary>
public readonly record struct Font
{
    internal Font(float size, FontFace face, float scale) => (Size, Face, Scale) = (size, face, scale);

    /// <summary>Its size in logical px.</summary>
    public float Size { get; }

    /// <summary>The face it is set in: the theme's family at the weight asked for, or the built-in Inter.</summary>
    public FontFace Face { get; }

    /// <summary>The surface scale it is measured at: logical px times this is physical px.</summary>
    public float Scale { get; }
}

/// <summary>
/// One face at one physical size, and what text asks of it: the strike that
/// measures and shapes, and its metrics. <see cref="TextLayer.StyleFromFaceSize"/>
/// keeps one per (face, size), under <see cref="Key"/>.
/// </summary>
public sealed class FontStyle
{
    public ulong Key;              // the face's id << 32 | the size's bits: what a cache key under this style holds of it
    public FontFace Face = null!;
    public FontStrike Strike;      // the engine's handle to its strike: renewed when the engine has freed it (TextLayer.StrikeOfStyle)
    public TextMetrics Metrics;
}

/// <summary>
/// One glyph of a text, as layout's walk sets it (<see cref="TextLayer.GlyphsFromChars"/>):
/// its strike, its id, and its pen from the text's start. A style change
/// inside a text is another strike on some glyphs; nothing else marks it.
/// </summary>
internal struct TextGlyph
{
    public int Strike;              // the engine's strike node it is set in: the text's style's, or the cluster face's; live this frame
    public ushort Glyph;            // the font's glyph id
    public float PenX, PenY;        // from the text's start, physical px, y down (HarfBuzz's offsets)
}

/// <summary>
/// A text's glyphs in <see cref="Fonts.FrameGlyphs"/>: <c>Count</c> from
/// <c>First</c>, walked in style <c>Style</c> (its key) in frame <c>Frame</c>,
/// which is the span's generation, and the walk's pen at its end. Good while
/// <c>Frame</c> is <see cref="Fonts.GlyphFrame"/>; the zero span is no glyphs.
/// Whoever lays a text out keeps its span with it, as the <c>Text</c> node does.
/// </summary>
internal readonly struct GlyphSpan
{
    public readonly int First, Count;   // a slice of Fonts.FrameGlyphs
    public readonly int Frame;          // the Fonts.GlyphFrame they were walked in
    public readonly ulong Style;        // the key of the style they were walked in (FontStyle.Key); 0 for none
    public readonly float Width;        // the text's width, physical px: the walk's pen at its end

    public GlyphSpan(int first, int count, int frame, ulong style, float width)
        => (First, Count, Frame, Style, Width) = (first, count, frame, style, width);
}

/// <summary>
/// A grapheme cluster's shape in one style, kept by <see cref="Fonts.Clusters"/>:
/// its glyphs, each placed from the cluster's pen (HarfBuzz's advances before
/// it plus its offset), and how far it moves the pen. The font's ligature makes
/// nearly every emoji one glyph; a shape of more than eight is not kept.
/// </summary>
internal struct ClusterShape
{
    public ulong Hash;              // its key, to remove it from Fonts.ClusterTable when its slot is recycled
    public int NextLru, PrevLru;    // its neighbours in the LRU ring
    public int GlyphCount;
    public ClusterGlyphs Glyphs;
    public ClusterPoints Points;    // each glyph from the cluster's pen, physical px, y down
    public float Advance;           // the cluster's width at the style's size, physical px
}

[System.Runtime.CompilerServices.InlineArray(8)]
internal struct ClusterGlyphs { private ushort _glyph; }

[System.Runtime.CompilerServices.InlineArray(8)]
internal struct ClusterPoints { private System.Numerics.Vector2 _point; }

/// <summary>
/// One step of measuring a text that is not the fast path's (<see cref="TextLayer.GlyphNext"/>):
/// a grapheme cluster the cluster face sets, or one code point in the text's face.
/// Its advance in physical px, the style it is set in, and its glyphs: one
/// (<see cref="Glyph"/>), or a cluster's, kept in the cluster cache
/// (<see cref="Slot"/>) or, too long to keep, in its engine's scratch run until
/// the next shaping (<see cref="Slot"/> 0).
/// </summary>
public readonly struct GlyphStep
{
    /// <summary>Where the step starts: the char asked about, or before it, when a mark makes one cluster of chars already measured (1️⃣).</summary>
    public readonly int Start;
    /// <summary>Where the next step starts.</summary>
    public readonly int Next;
    /// <summary>How far it moves the pen, physical px.</summary>
    public readonly float Advance;
    /// <summary>The style it is set in: the text's own, or the cluster face's at the same size.</summary>
    public readonly FontStyle Style;
    /// <summary>Whether it is a cluster set in the cluster face.</summary>
    public readonly bool ClusterFace;
    /// <summary>A text-face step's glyph.</summary>
    public readonly ushort Glyph;
    /// <summary>A cluster's slot in the cluster cache; 0 when it was too long to keep.</summary>
    public readonly int Slot;

    internal GlyphStep(int start, int next, float advance, FontStyle style, bool clusterFace, ushort glyph, int slot)
        => (Start, Next, Advance, Style, ClusterFace, Glyph, Slot) = (start, next, advance, style, clusterFace, glyph, slot);
}

/// <summary>
/// A kept wrap: a text's lines at a width, and when they were last asked for.
/// <see cref="Fonts.WrapNodes"/>[index], index 0 nil. On Fonts' LRU while kept;
/// on its free list once evicted, its array kept for the next miss.
/// </summary>
internal struct WrapNode : IDllNode<WrapNode>
{
    public int Next, Prev;          // the LRU while kept, least recently asked first; the free list (Next) while free
    public WrapKey Key;             // the whole key; Fonts.WrapTable holds its low 64 bits
    public ulong Touched;           // the Fonts.WrapFrame it was last asked for
    public TextLine[] Lines;        // [0, Count) are the wrap's: made at the node's first use, grown, never shrunk
    public int Count;

    public static ref int NextOf(ref WrapNode node) => ref node.Next;
    public static ref int PrevOf(ref WrapNode node) => ref node.Prev;
}

/// <summary>
/// One line of a text broken at a width: the chars [<see cref="Start"/>,
/// <see cref="End"/>) of the text, and where the line after it starts
/// (<see cref="Next"/>), past the space it broke at or the line break. The last
/// line is the one that ends at the text's end; its Next is its End.
/// </summary>
public readonly record struct TextLine(int Start, int End, int Next);

/// <summary>
/// One run of a text set in more than one style: from <see cref="Start"/> until
/// the next run's start, or the text's end, the text is set in <see cref="Style"/>.
/// A styled text is given as its runs in order, the first starting at 0; a run
/// may be empty (its start the next one's). Each run's piece is measured as a
/// text of its own set beside the one before it. A cluster is never split: one
/// that a run starts inside is measured whole in the run it starts in, and the
/// run takes over after it.
/// </summary>
public readonly record struct StyleRun(int Start, FontStyle Style);

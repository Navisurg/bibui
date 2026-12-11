using Bibui.Stdlib;
using Bibui.Text.FreeType;

namespace Bibui.Text;

/// <summary>
/// Everything about text but drawing it, UTF-16 throughout. Layout, the painter
/// and the runtime all ask this one instance, so what is drawn is what was
/// measured. Sizes are logical px, measured at <c>logical × scale</c>.
/// </summary>
public sealed class Fonts : IDisposable
{
    // Confined to the rendering thread, as Fonts is. The functions over this data are TextLayer's.
    internal readonly TextEngine Engine = new();
    internal readonly FontProvider Provider;

    // ── Styles ───────────────────────────────────────────────────────────────

    // By face id and size bits. Never evicted: others hold styles by name, and a
    // style holds no native object; its strike handle is renewed when freed.
    internal readonly Dictionary<ulong, FontStyle> Styles = new();

    // A text asks for its style up to five times, and neighbours mostly share one.
    internal FontStyle? LastStyle;

    // Only handed down into each frame's draw list; measuring never reads it.
    internal TextAntialias TextAntialias;

    // ── This frame's glyphs ──────────────────────────────────────────────────

    // Layout walks a text's glyphs into the next slice and the Text keeps the
    // span; the painter records from it. Lives one frame (emptied at
    // GlyphsBegin); grown, never shrunk. A span of another frame names nothing.
    internal int GlyphFrame;
    internal TextGlyph[] FrameGlyphs = new TextGlyph[4096];
    internal int FrameGlyphCount;

    // ── Grapheme clusters ────────────────────────────────────────────────────

    // For clusters the text's face cannot set: the built-in Inter until a
    // platform sets the colour emoji font. Always a face.
    internal FontFace ClusterFace;

    // Shaped once, keyed by a hash of chars and style. Past ClusterCapacity a new
    // shape takes the LRU node, so none is allocated again; no free list.
    internal const int ClusterCapacity = 1024;
    internal readonly ClusterShape?[] ClusterHeads = new ClusterShape?[ClusterCapacity];   // a chain per slot: as many as shapes
    internal ClusterShape? ClusterFirst, ClusterLast;   // every shape, least recently used first
    internal int ClusterCount;                          // shapes made, at most ClusterCapacity

    // ── Wraps ────────────────────────────────────────────────────────────────

    // A text's lines at a width, kept until unasked for KeepWrapFrames, then
    // freed with its array for the next miss to reuse.
    // NOTE(k): lines handed out are good until the frame ends (WrapsEvict).
    internal const ulong KeepWrapFrames = 60;
    // A few hundred multi-line fields at most; past this, chains grow longer.
    internal const int WrapSlots = 1024;
    internal readonly WrapNode?[] WrapHeads = new WrapNode?[WrapSlots];   // the kept wraps' chains, by Key
    internal WrapNode? WrapFirst, WrapLast;   // the kept wraps, least recently asked first
    internal WrapNode? WrapFree;              // evicted nodes, their arrays kept
    internal ulong WrapFrame;

    internal Fonts()
    {
        Provider = new FontProvider(Engine);
        ClusterFace = TextLayer.FaceBuiltIn(this, 400);
    }

    public void Dispose() => Engine.Dispose();

    // ── Public: setting up ───────────────────────────────────────────────────

    /// <summary>Sets the colour emoji face for clusters the text's faces cannot set. Bytes FreeType cannot open change nothing.</summary>
    public void UseClusterFont(Bibui.Text.FreeType.FontData font) => TextLayer.ClusterFaceFromData(this, font);

    /// <summary>Asks for text's edges drawn <paramref name="antialias"/> from the next frame on. Layout is the same either way.</summary>
    public void UseTextAntialias(TextAntialias antialias) => TextAntialias = antialias;

    // ── Public: line metrics in a Font ───────────────────────────────────────

    /// <summary>One line's height in <paramref name="font"/>, logical px: ascent to descent, no leading.</summary>
    public float LineHeight(in Font font) => TextLayer.LineBoxFromFont(this, font);

    /// <summary>From one line's top to the next's in <paramref name="font"/>, logical px: <see cref="LineHeight"/> plus leading.</summary>
    public float LineAdvance(in Font font) => TextLayer.LineAdvanceFromSize(font.Size);

}

/// <summary>How glyph edges are drawn: one coverage a pixel, or one per colour stripe of the panel.</summary>
public enum TextAntialias : byte
{
    Grayscale,
    Subpixel,
}

/// <summary>Where a text too wide is broken: between words, or anywhere (a log, a path, a hash).</summary>
public enum TextWrap { Words, Characters }

/// <summary>Vertical extents of a font at a size, in physical px. Ascent is negative (above the baseline).</summary>
public readonly record struct TextMetrics(float Ascent, float Descent, float Leading);

/// <summary>A resolved font: all <see cref="Fonts"/> needs to measure. It comes from the theme, never a family's name.</summary>
public readonly record struct Font
{
    internal Font(float size, FontFace face, float scale) => (Size, Face, Scale) = (size, face, scale);

    /// <summary>Its size in logical px.</summary>
    public float Size { get; }

    /// <summary>The face it is set in.</summary>
    public FontFace Face { get; }

    /// <summary>The surface scale it is measured at: logical px times this is physical px.</summary>
    public float Scale { get; }
}

/// <summary>One face at one physical size: its strike and metrics, kept one per (face, size).</summary>
public sealed class FontStyle
{
    public ulong Key;              // the face's id << 32 | the size's bits: what a cache key under this style holds of it
    public FontFace Face = null!;
    public FontStrike Strike;      // the engine's handle to its strike: renewed when the engine has freed it (TextLayer.StrikeOfStyle)
    public TextMetrics Metrics;
}

/// <summary>One glyph of a text. No reference: one written per char would cost a GC write barrier each.</summary>
internal struct TextGlyph
{
    public int Strike;              // the engine's strike, by Id: live this frame
    public ushort Glyph;            // the font's glyph id
    public float PenX, PenY;        // from the text's start, physical px, y down (HarfBuzz's offsets)
}

/// <summary>A text's glyphs in <see cref="Fonts.FrameGlyphs"/>, good while <c>Frame</c> is current.</summary>
internal readonly struct GlyphSpan
{
    public readonly int First, Count;   // a slice of Fonts.FrameGlyphs
    public readonly int Frame;          // the Fonts.GlyphFrame they were walked in
    public readonly ulong Style;        // the key of the style they were walked in (FontStyle.Key); 0 for none
    public readonly float Width;        // the text's width, physical px: the walk's pen at its end

    public GlyphSpan(int first, int count, int frame, ulong style, float width)
        => (First, Count, Frame, Style, Width) = (first, count, frame, style, width);
}

/// <summary>A grapheme cluster's shape in one style. One of more than eight glyphs is not kept.</summary>
internal sealed class ClusterShape : IHashClassNode<ClusterShape>, IDllClassNode<ClusterShape>
{
    public ClusterShape? HashNext { get; set; }
    public ulong Key { get; set; }                // the hash of its chars and style
    public ClusterShape? Next { get; set; }       // the LRU
    public ClusterShape? Prev { get; set; }

    public int GlyphCount;
    public ClusterGlyphs Glyphs;
    public ClusterPoints Points;    // each glyph from the cluster's pen, physical px, y down
    public float Advance;           // the cluster's width at the style's size, physical px
}

[System.Runtime.CompilerServices.InlineArray(8)]
internal struct ClusterGlyphs { private ushort _glyph; }

[System.Runtime.CompilerServices.InlineArray(8)]
internal struct ClusterPoints { private System.Numerics.Vector2 _point; }

/// <summary>One step of measuring off the fast path: a cluster in the cluster face, or one code point.</summary>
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
    // Null when too long to keep (in the scratch run) or not a cluster. Good until the next shaping.
    internal readonly ClusterShape? Shape;

    internal GlyphStep(int start, int next, float advance, FontStyle style, bool clusterFace, ushort glyph, ClusterShape? shape)
        => (Start, Next, Advance, Style, ClusterFace, Glyph, Shape) = (start, next, advance, style, clusterFace, glyph, shape);
}

/// <summary>A kept wrap: a text's lines at a width. On the LRU while kept, the free list once evicted.</summary>
internal sealed class WrapNode : IHashClassNode<WrapNode>, IDllClassNode<WrapNode>
{
    public WrapNode? HashNext { get; set; }
    public ulong Key { get; set; }            // Whole's low 64 bits
    public WrapNode? Next { get; set; }       // the LRU while kept, least recently asked first; the free list while free
    public WrapNode? Prev { get; set; }       // the LRU while kept

    public WrapKey Whole;                     // the whole key: a node found by Key whose Whole differs is a miss
    public ulong Touched;                     // the Fonts.WrapFrame it was last asked for
    public TextLine[] Lines = new TextLine[64];   // [0, Count) are the wrap's: made with the node, grown, never shrunk
    public int Count;
}

/// <summary>One line of a broken text: chars [Start, End), and where the next starts. The last line's Next is its End.</summary>
public readonly record struct TextLine(int Start, int End, int Next);

/// <summary>
/// One run of a styled text, from <see cref="Start"/> to the next run; runs are
/// in order from 0. A cluster is measured whole in the run it starts in.
/// </summary>
public readonly record struct StyleRun(int Start, FontStyle Style);

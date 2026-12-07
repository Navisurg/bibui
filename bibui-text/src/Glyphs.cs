using Bibui.Stdlib;

namespace Bibui.Text;

/// <summary>
/// A glyph as it is drawn: one glyph id of one strike (a font at a size), at
/// one quarter-pixel x phase, with one kind of edges, hinted as the device
/// scale it is drawn at says, and the box its raster covers. What a renderer
/// draws from: the draw list names a node per glyph (<see cref="GlyphRef"/>),
/// and a renderer's atlas cell for it is derived from it (#144, section 7).
///
/// <para>The text layer's table (<see cref="TextLayer.GlyphTableOf"/>, by
/// index; index 0 is nil). A node is made the first time a glyph is recorded,
/// with no pixels: <see cref="TextLayer.GlyphRasterInto"/> writes those into
/// memory the caller gives. Its box is made the first time one is asked for
/// (<see cref="TextLayer.GlyphBoxOf"/>, or the raster), from the one load
/// FreeType needs for both, so a renderer that never asks pays nothing for it.
/// A node is freed once no frame has recorded it for 600 frames, or when its
/// strike is freed, and its <see cref="Gen"/> is counted up then, so a
/// <see cref="GlyphRef"/> made before names nothing. A live node's generation
/// is never 0. Renderers read the table; only the text layer writes it.</para>
/// </summary>
public struct GlyphNode : IDllNode<GlyphNode>
{
    // The engine's LRU while live, least recently recorded first; its free list (Next) while free.
    internal int Next, Prev;

    /// <summary>
    /// Counted up each time the node is freed, from 1: a <see cref="GlyphRef"/>
    /// with another generation names a glyph that is gone, and a zeroed record
    /// of a renderer's never matches a live node.
    /// </summary>
    public uint Gen;

    /// <summary>Its strike: a node of the text engine's, the font and the size.</summary>
    public int Strike;

    /// <summary>The font's glyph id.</summary>
    public ushort Glyph;

    /// <summary>0..3: the x offset, in quarter pixels, it is rasterised at.</summary>
    public byte Phase;

    /// <summary>The edges it is rasterised with: one coverage a pixel, or three.</summary>
    public TextAntialias Antialias;

    // Its box, once Sized (TextEngine.GlyphSize): what its raster is, nothing
    // (a space) or coverage of one or three samples a pixel; the raster's left
    // edge from the pen's whole pixel and its top row above the baseline; its
    // size in px, 0 for an empty glyph. Read through TextLayer.GlyphBoxOf,
    // which sizes the node first.
    internal GlyphFormat Format;
    internal short Left, Top;
    internal ushort Width, Height;
    internal bool Sized;            // the box above is made: once, at the first ask; a node made again starts unsized

    // How its outline is hinted: chosen from the device scale it is recorded
    // at (TextEngine.HintingFromScale), so a strike drawn at two scales has a
    // node for each. Beside Sized, where the node has a byte to spare.
    internal GlyphHinting Hinting;

    // The engine frame (TextEngine.Frame) that last recorded it.
    internal ulong LastFrame;

    static ref int ISllNode<GlyphNode>.NextOf(ref GlyphNode node) => ref node.Next;
    static ref int IDllNode<GlyphNode>.PrevOf(ref GlyphNode node) => ref node.Prev;
}

/// <summary>
/// How a glyph node's outline is hinted (#144's text policy): vertically only,
/// FreeType's light hinting, for glyphs drawn below a device scale of 2; not at
/// all from 2. Never horizontally.
/// </summary>
internal enum GlyphHinting : byte
{
    Light,
    None,
}

/// <summary>
/// What a glyph node's raster is (<see cref="GlyphNode.Format"/>). The zero
/// value is a glyph with nothing to draw.
/// </summary>
public enum GlyphFormat : byte
{
    /// <summary>Nothing to draw: a space, or a glyph FreeType could not load.</summary>
    Empty,
    /// <summary>One byte of coverage a pixel.</summary>
    Coverage,
    /// <summary>Three bytes of coverage a pixel, left to right: an RGB-striped panel's red, green and blue (<see cref="TextAntialias.Subpixel"/>).</summary>
    Subpixel,
}

/// <summary>
/// A glyph node, by its index in the text layer's table and its generation
/// when the ref was made: what a draw list's entry names. A ref whose
/// generation is no longer its node's names nothing. <c>default</c> is the
/// nil node, which is never drawn.
/// </summary>
public readonly record struct GlyphRef(int Node, uint Gen);

/// <summary>
/// A glyph node's raster box and format (<see cref="TextLayer.GlyphBoxOf"/>):
/// what a caller sizes its memory by before it asks for the raster.
/// <c>default</c> is an empty glyph.
/// </summary>
public readonly record struct GlyphBox(short Left, short Top, ushort Width, ushort Height, GlyphFormat Format)
{
    /// <summary>The bytes a pixel of <paramref name="format"/> takes: 0 for an empty glyph, 1 for coverage, 3 for subpixel coverage.</summary>
    public static int BytesPerPixel(GlyphFormat format) => format switch
    {
        GlyphFormat.Coverage => 1,
        GlyphFormat.Subpixel => 3,
        _ => 0,
    };
}

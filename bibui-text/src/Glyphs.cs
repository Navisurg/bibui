using Bibui.Stdlib;

namespace Bibui.Text;

/// <summary>
/// A glyph as it is drawn: one glyph id of one strike (a font at a size), at
/// one quarter-pixel x phase, with one kind of edges, hinted as the device
/// scale it is drawn at says, and the box its raster covers. What a renderer
/// draws from: the draw list names a node per glyph (<see cref="GlyphRef"/>),
/// and a renderer's atlas cell for it is derived from it (#144, section 7).
///
/// <para>A node of the text engine's, referred to by every draw list entry and
/// atlas cell made from it, and reused, so a <c>sealed</c> class (rules C4,
/// M5): found by its strike, glyph id, phase, edges and hinting on the
/// engine's hash chains, on the engine's LRU while live, and on its free list once freed. A
/// node is made the first time a glyph is recorded, with no pixels:
/// <see cref="TextLayer.GlyphRasterInto"/> writes those into memory the caller
/// gives. Its box is made the first time one is asked for
/// (<see cref="TextLayer.GlyphBoxOf"/>, or the raster), from the one load
/// FreeType needs for both, so a renderer that never asks pays nothing for it.
/// A node is freed once no frame has recorded it for 600 frames, or when its
/// strike is freed, and its <see cref="Gen"/> is counted up then, so a
/// <see cref="GlyphRef"/> made before names nothing. A live node's generation
/// is never 0. Renderers read a node through <see cref="TextLayer.GlyphNodeOf"/>;
/// only the text engine writes it, on the text layer's thread.</para>
/// </summary>
public sealed class GlyphNode : IHashClassNode<GlyphNode>, IDllClassNode<GlyphNode>
{
    // The engine's links: its chain in TextEngine.GlyphHeads while live; the
    // engine's LRU while live, least recently recorded first; its free list
    // (Next) while free. Internal fields behind the constraint interfaces, so
    // a renderer reading the node cannot relink it.
    internal GlyphNode? HashNext, Next, Prev;
    internal ulong Key;             // TextEngine.GlyphKey of its strike, glyph, phase, edges and hinting: what the chains find it by

    /// <summary>
    /// Its number, 1, 2, …: set when the node is first made and kept through
    /// reuse. What a <see cref="GlyphRef"/> names it by, since a draw list's
    /// entries are native memory and cannot hold a reference.
    /// </summary>
    public readonly int Id;

    /// <summary>
    /// Counted up each time the node is freed, from 1: a <see cref="GlyphRef"/>
    /// with another generation names a glyph that is gone, and a zeroed record
    /// of a renderer's never matches a live node.
    /// </summary>
    public uint Gen;

    /// <summary>
    /// Its strike's number (the engine's strike node): equal for two live
    /// glyph nodes set in the same font at the same size, so a renderer groups
    /// glyphs by it. Its font and size are <see cref="TextLayer.StrikeOfGlyph"/>'s.
    /// </summary>
    public int Strike;

    /// <summary>The font's glyph id.</summary>
    public ushort Glyph;

    /// <summary>0..3: the x offset, in quarter pixels, it is rasterised at.</summary>
    public byte Phase;

    /// <summary>The edges it is rasterised with: one coverage a pixel, or three.</summary>
    public TextAntialias Antialias;

    // Its strike: what it is loaded through. Live while the node is; the
    // engine frees a strike's glyph nodes with it.
    internal Bibui.Text.FreeType.StrikeNode StrikeNode = null!;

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
    // node for each.
    internal GlyphHinting Hinting;

    // The engine frame (TextEngine.Frame) that last recorded it.
    internal ulong LastFrame;

    internal GlyphNode(int id) => Id = id;

    GlyphNode? IHashClassNode<GlyphNode>.HashNext { get => HashNext; set => HashNext = value; }
    ulong IHashClassNode<GlyphNode>.Key => Key;
    GlyphNode? ISllClassNode<GlyphNode>.Next { get => Next; set => Next = value; }
    GlyphNode? IDllClassNode<GlyphNode>.Prev { get => Prev; set => Prev = value; }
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
/// A glyph node, by its <see cref="GlyphNode.Id"/> and its generation when the
/// ref was made: what a draw list's entry names, a value in native memory. A
/// ref whose generation is no longer its node's names nothing
/// (<see cref="TextLayer.GlyphNodeOf"/> is the nil node, generation 0). <c>default</c> names no
/// node, and is never drawn.
/// </summary>
public readonly record struct GlyphRef(int Id, uint Gen);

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

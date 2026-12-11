using Bibui.Stdlib;

namespace Bibui.Text;

/// <summary>
/// A glyph as it is drawn: a strike's glyph id at a quarter-pixel phase, with
/// its edges and hinting; a renderer's atlas cell is derived from it. Made with
/// no pixels; freed once unrecorded for 600 frames or with its strike, its
/// <see cref="Gen"/> counted up. Only the text engine writes it, on its thread.
/// </summary>
public sealed class GlyphNode : IHashClassNode<GlyphNode>, IDllClassNode<GlyphNode>
{
    // The engine's links (chain, LRU, free list): internal, so a renderer cannot relink the node.
    internal GlyphNode? HashNext, Next, Prev;
    internal ulong Key;             // TextEngine.GlyphKey of its strike, glyph, phase, edges and hinting: what the chains find it by

    /// <summary>Its number from 1, kept through reuse: what a <see cref="GlyphRef"/> names it by, since draw-list entries are native memory.</summary>
    public readonly int Id;

    /// <summary>Counted up each time the node is freed, from 1, so a zeroed record never matches a live node.</summary>
    public uint Gen;

    /// <summary>Its strike's number: equal for glyphs of one font at one size, so a renderer groups by it.</summary>
    public int Strike;

    /// <summary>The font's glyph id.</summary>
    public ushort Glyph;

    /// <summary>0..3: the x offset, in quarter pixels, it is rasterised at.</summary>
    public byte Phase;

    /// <summary>The edges it is rasterised with: one coverage a pixel, or three.</summary>
    public TextAntialias Antialias;

    // Live while the node is: the engine frees a strike's glyph nodes with it.
    internal Bibui.Text.FreeType.StrikeNode StrikeNode = null!;

    // Its box, once Sized (read through TextLayer.GlyphBoxOf, which sizes it first).
    internal GlyphFormat Format;
    internal short Left, Top;
    internal ushort Width, Height;
    internal bool Sized;            // a reused node starts unsized

    // From the device scale it is recorded at: a strike drawn at two scales has a node for each.
    internal GlyphHinting Hinting;

    internal ulong LastFrame;       // TextEngine.Frame that last recorded it

    internal GlyphNode(int id) => Id = id;

    GlyphNode? IHashClassNode<GlyphNode>.HashNext { get => HashNext; set => HashNext = value; }
    ulong IHashClassNode<GlyphNode>.Key => Key;
    GlyphNode? ISllClassNode<GlyphNode>.Next { get => Next; set => Next = value; }
    GlyphNode? IDllClassNode<GlyphNode>.Prev { get => Prev; set => Prev = value; }
}

/// <summary>How an outline is hinted (#144's text policy): light (vertical only) below a device scale of 2, none from 2.</summary>
internal enum GlyphHinting : byte
{
    Light,
    None,
}

/// <summary>What a glyph node's raster is. The zero value has nothing to draw.</summary>
public enum GlyphFormat : byte
{
    /// <summary>Nothing to draw: a space, or a glyph FreeType could not load.</summary>
    Empty,
    /// <summary>One byte of coverage a pixel.</summary>
    Coverage,
    /// <summary>Three bytes of coverage a pixel, left to right: an RGB-striped panel's red, green and blue (<see cref="TextAntialias.Subpixel"/>).</summary>
    Subpixel,
}

/// <summary>A glyph node by id and generation, as native draw-list memory names it. A stale ref, or <c>default</c>, names nothing.</summary>
public readonly record struct GlyphRef(int Id, uint Gen);

/// <summary>A glyph node's raster box and format: what a caller sizes its memory by. <c>default</c> is an empty glyph.</summary>
public readonly record struct GlyphBox(short Left, short Top, ushort Width, ushort Height, GlyphFormat Format)
{
    /// <summary>The bytes a pixel of <paramref name="format"/> takes.</summary>
    public static int BytesPerPixel(GlyphFormat format) => format switch
    {
        GlyphFormat.Coverage => 1,
        GlyphFormat.Subpixel => 3,
        _ => 0,
    };
}

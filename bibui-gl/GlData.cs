using System.Runtime.InteropServices;
using Bibui.Stdlib;

namespace Bibui.Gl;

/// <summary>
/// One shape instance, 48 bytes, as the rect program's shape stream reads it
/// (#144): a rect (or a segment's ends) in local px, its radii,
/// stroke and soft edge as halves, its colour in sRGB with straight alpha, its
/// kind and flags, and rows of the frame's tables. Pushed on the GPU frame's
/// shape stream, which is uploaded whole; never kept.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal struct ShapeInstance
{
    public float X0, Y0, X1, Y1;    // device px after a folded transform, else local px; a segment's ends for a segment
    public Half Rx, Ry;             // corner radii, clamped to half the sides
    public Half Stroke, Soft;       // border or line width; a Gaussian's sigma for a shadow
    public uint Color;              // R, G, B, A bytes in that order: sRGB, straight alpha
    public ushort Kind;             // GlShaders.Kind* | flags << 8
    public ushort Clip;             // the frame table's clip row
    public ushort Paint;            // a gradient's ramp row; an image's slots and format
    public ushort Transform;        // the frame table's transform row; 0: none (folded into the coordinates)
    public ushort U0, V0, U1, V1;   // texels of the slot's texture across the rect
    public uint Extra;              // a gradient's geometry row (low half); a lookup's channels; a path cell's texture slot (bits 16..19)
}

/// <summary>
/// One glyph instance, 16 bytes, as the glyph stream reads it (#144): the
/// cell's top-left in whole device px, its place and size in the
/// page, the palette row of its colour and the clip row.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 2)]
internal struct GlyphInstance
{
    public short X, Y;              // the cell's top-left: the pen's whole pixel plus the node's box
    public ushort AtlasX, AtlasY;   // the cell's top-left in its page
    public byte W, H;               // the raster's size: at most ShelfPacker.MaxSide
    public ushort Color;            // the frame table's palette row
    public ushort Clip;             // the frame table's clip row
    public byte Flags, Page;        // none yet; the atlas page of its format (GpuAtlasPage.Index: 0 coverage, 1 colour)
}

/// <summary>
/// A pooled render target (#144), the GL submit's: a texture of
/// RGBA8 (sRGB values, premultiplied) at a power-of-two size and its
/// framebuffer, on the renderer's target list. In use from the frame that
/// takes it for one of its layers to that frame's end; then pooled, and its GL
/// objects deleted once unused for 120 frames. A node referred to and reused
/// through a free list, so a <c>sealed</c> class linked by reference (rules
/// C4, M5).
/// </summary>
internal sealed class RenderTarget : IDllClassNode<RenderTarget>
{
    public RenderTarget? Next { get; set; }    // the list it is on: in use this frame, pooled (least recently used first), or dead
    public RenderTarget? Prev { get; set; }
    public uint Texture, Framebuffer;           // 0 while dead
    public int Width, Height;
    public ulong LastFrame;                     // the submit's frame that last used it
}

using System.Numerics;
using System.Runtime.InteropServices;
using Bibui.Core;
using Bibui.Core.Draw;
using Bibui.Stdlib;

namespace Bibui.Raster.Gl;

/// <summary>
/// One shape instance, 48 bytes, as the rect program's shape stream reads it
/// (#144, section 5): a rect (or a segment's ends) in local px, its radii,
/// stroke and soft edge as halves, its colour in sRGB with straight alpha, its
/// kind and flags, and rows of the frame's tables. Written straight into the
/// mapped instance buffer; never kept.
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
    public uint Extra;              // a gradient's geometry row (low half); a lookup's channels; a cell's texture slot (bits 16..19)
}

/// <summary>
/// One glyph instance, 16 bytes, as the glyph stream reads it (#144, section
/// 5): the cell's top-left in whole device px, its place and size in the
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
    public byte Flags, Page;        // none yet; the page of its format
}

/// <summary>
/// A run of instances of one stream drawn by one instanced draw: where it
/// starts in its stream's buffer, how many, the textures it binds and the
/// device bounds of what it draws. A frame's batches are on the renderer's
/// frame lists, in paint order.
/// </summary>
internal unsafe struct Batch
{
    public const int MaxSlots = 8;

    public byte Stream;             // 0: shapes, 1: glyphs
    public int First, Count;        // instances of the stream's buffer
    public float X0, Y0, X1, Y1;    // device bounds of what its instances draw
    public int SlotCount;
    public fixed uint Slots[MaxSlots];  // a texture name and, in bit 31, nearest sampling
}

/// <summary>
/// What a push of the draw list changed, to restore at its pop: the transform
/// and the clip in force before it, and the layer it opened, if any. The
/// renderer's current state is one of these too.
/// </summary>
internal struct DrawState
{
    public Matrix3x2 Matrix;        // local to device
    public bool General;            // a rotation or skew: instances carry a transform row
    public float Scale;             // device px per local px, sqrt |det|
    public ushort TransformRow;     // in the frame table, valid while TransformGen is the table's
    public uint TransformGen;
    public float ClipX0, ClipY0, ClipX1, ClipY1;   // device px
    public ushort ClipRow;
    public uint ClipGen;
    public int Layer;               // this push opened layer Layer - 1 of the frame's; 0 for none
}

/// <summary>
/// A layer opened in this frame (#144, section 10): the pooled target it
/// draws into, the device rect it covers, and how it is composited at its
/// pop: at an alpha (opacity), through a colour matrix, by a blend mode.
/// </summary>
internal struct OpenLayer
{
    public int Target;              // a node of the target pool
    public int X, Y, W, H;          // device px
    public byte Alpha;
    public BlendMode Mode;          // SrcOver for an opacity or a matrix
    public bool HasMatrix;
    public int MatrixStart;         // the matrix's 20 floats in the draw list's, when HasMatrix
}

/// <summary>
/// How a blur of sigma is drawn (#144, section 10): halved
/// <see cref="Halvings"/> times by a box, so the Gaussian left is at most 4
/// texels, then blurred across and down. The source sits <see cref="Pad"/>
/// texels inside an extent of <see cref="Width"/> × <see cref="Height"/>
/// (multiples of <see cref="Step"/>) with nothing around it, so the blur
/// spreads into transparency, never past the extent. Made by
/// <c>GlRenderer.BlurPlanFor</c>; the zero plan blurs nothing.
/// </summary>
internal struct BlurPlan
{
    public int Halvings;
    public int Step;                // 2^Halvings: source texels per texel of the blurred result
    public int Pad;                 // texels around the source: its reach, a multiple of Step
    public int Width, Height;       // the extent, in source texels
    public float Sigma;             // the Gaussian's sigma at the halved size, in its texels
}

/// <summary>
/// A pooled render target (#144, section 10): a texture of SRGB8_ALPHA8 at a
/// power-of-two size and its framebuffer, on the renderer's target list. In
/// use from the frame that takes it to that frame's end; then free, and
/// deleted once unused for 120 frames.
/// </summary>
internal struct RenderTarget : IDllNode<RenderTarget>
{
    public int Next, Prev;          // the free targets, most recently used last, or the frame's in-use list
    public uint Texture, Framebuffer;
    public int Width, Height;
    public ulong LastFrame;

    public static ref int NextOf(ref RenderTarget node) => ref node.Next;
    public static ref int PrevOf(ref RenderTarget node) => ref node.Prev;
}

/// <summary>
/// A list of one frame (or of the renderer's life): its elements pushed one
/// after another on an arena only it pushes onto, so they are one span from
/// the arena's start. It grows by moving to an arena twice the size when a
/// push does not fit, so a frame drawn after the largest allocates nothing.
/// The draw list's arrays are the same shape (core's <c>FrameArray</c>,
/// internal there). The zero list is empty and has no arena.
/// </summary>
internal struct FrameList<T> where T : unmanaged
{
    public Arena Arena;
    public int Count;

    private const int SmallestBytes = 4096;

    public static Span<T> Span(in FrameList<T> list) => MemoryMarshal.Cast<byte, T>(list.Arena.Span(list.Arena.BytesSince(0)));

    /// <summary>One zeroed element at the end, to fill: moved, with the rest, to an arena twice the size first when it does not fit.</summary>
    public static unsafe ref T Push(ref FrameList<T> list)
    {
        nuint need = checked((nuint)(list.Count + 1) * (nuint)sizeof(T));
        if (need > list.Arena.Capacity)
        {
            var grown = Arena.Create(Math.Max(Math.Max(list.Arena.Capacity * 2, need), SmallestBytes));
            Span(list).CopyTo(grown.Push<T>(list.Count));
            list.Arena.Release();
            list.Arena = grown;
        }
        list.Count++;
        return ref list.Arena.Push<T>(1)[0];
    }

    public static unsafe void PopTo(ref FrameList<T> list, int count)
    {
        list.Arena.PopTo((nuint)count * (nuint)sizeof(T));
        list.Count = count;
    }

    public static void Release(ref FrameList<T> list)
    {
        list.Arena.Release();
        list = default;
    }
}

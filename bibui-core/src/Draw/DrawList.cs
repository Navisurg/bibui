using System.Numerics;
using System.Runtime.InteropServices;
using Bibui.Stdlib;

namespace Bibui.Core.Draw;

/// <summary>What a <see cref="DrawOp"/> does. A push is undone by the <see cref="Pop"/> that matches it.</summary>
public enum DrawOpKind : byte
{
    /// <summary>Fills the whole target with <see cref="DrawOp.Color"/>: the frame's first op.</summary>
    Clear,
    /// <summary>Clips to <see cref="DrawOp.Rect"/>.</summary>
    PushClip,
    /// <summary>
    /// Applies <see cref="DrawOp.Matrix"/> before the current transform: current =
    /// Matrix × current. A translation and a scale are matrices like any other; a
    /// renderer may take the cheaper path for them.
    /// </summary>
    PushTransform,
    /// <summary>
    /// Draws what follows, to its Pop, into a layer composited with
    /// <see cref="DrawOp.Blend"/>. SrcOver composites as if there were no layer,
    /// and a renderer may draw it without one.
    /// </summary>
    PushBlendMode,
    /// <summary>
    /// Draws what follows, to its Pop, into a layer composited through a 4×5
    /// colour matrix: 20 floats in <see cref="DrawList.Floats"/> from Start, row
    /// by row, (r, g, b, a, translate) on straight colour in 0..1. Opacity is a
    /// matrix that only scales alpha. The identity changes nothing, and a renderer
    /// may draw it without a layer.
    /// </summary>
    PushColorMatrix,
    Pop,
    /// <summary><see cref="DrawOp.Rect"/> with corner radii (A, B), in the op's paint: a plain rect at 0.</summary>
    Rect,
    /// <summary>From (A, B) to (C, D).</summary>
    Line,
    /// <summary>A path: <see cref="DrawList.PathAt"/>(Resource) when Resource ≥ 0, else verbs and args from the payload.</summary>
    Path,
    /// <summary><see cref="DrawOp.Count"/> points from <see cref="DrawList.Points"/>, as <see cref="DrawOp.Mode"/> says.</summary>
    Points,
    /// <summary>
    /// <see cref="DrawOp.Texture"/> scaled into <see cref="DrawOp.Rect"/>: with its
    /// format's default look, or through <see cref="DrawList.LookupAt"/>(Resource)
    /// when that is not <see cref="TextureLookup.None"/>.
    /// </summary>
    Texture,
    /// <summary>Blurs what is painted in <see cref="DrawOp.Region"/> by A and draws it back clipped to <see cref="DrawOp.Rect"/>.</summary>
    BackdropBlur,
    /// <summary>
    /// <see cref="DrawOp.Count"/> glyphs from <see cref="DrawList.GlyphEntries"/>
    /// at Start, each its own glyph node at its own device position in its own
    /// colour: a place in paint order, not a run. Texts recorded one after
    /// another with nothing between them are one op.
    /// </summary>
    Glyphs,
}

/// <summary>
/// How a layer's pixels are combined with what is under them, Skia's modes on
/// premultiplied colour. SrcOver is ordinary alpha blending and the default;
/// nothing about it is special.
/// </summary>
public enum BlendMode : byte
{
    /// <summary>Over what is under it: s + d·(1 − sa).</summary>
    SrcOver,
    /// <summary>Multiplied into what is under it, darkening: s·d + s·(1 − da) + d·(1 − sa).</summary>
    Multiply,
    /// <summary>Added to what is under it, clamped: min(1, s + d).</summary>
    Plus,
    /// <summary>The inverse of multiplying the inverses, lightening: s + d − s·d.</summary>
    Screen,
    /// <summary>Multiply where what is under it is dark, Screen where it is light.</summary>
    Overlay,
    /// <summary>Replaces what is under it, over the whole layer, transparent included.</summary>
    Src,
}

/// <summary>
/// What a colour matrix (<see cref="DrawOpKind.PushColorMatrix"/>) amounts to, so
/// a renderer takes the cheapest way that draws it: none for the identity, an
/// opacity layer for one that only scales alpha.
/// </summary>
public static class ColorMatrices
{
    /// <summary>Changes nothing: the identity, translation zero.</summary>
    public static bool IsIdentity(ReadOnlySpan<float> m)
    {
        for (int i = 0; i < 20; i++)
            if (m[i] != (i is 0 or 6 or 12 or 18 ? 1f : 0f)) return false;
        return true;
    }

    /// <summary>
    /// Only scales alpha, by a whole 1/255 step: what an opacity layer does.
    /// <paramref name="alpha"/> is that step.
    /// </summary>
    public static bool IsOpacity(ReadOnlySpan<float> m, out byte alpha)
    {
        alpha = 0;
        for (int i = 0; i < 20; i++)
            if (i != 18 && m[i] != (i is 0 or 6 or 12 ? 1f : 0f)) return false;
        float a = m[18] * 255f;
        if (a < 0f || a > 255f || MathF.Abs(a - MathF.Round(a)) > 1e-3f) return false;
        alpha = (byte)MathF.Round(a);
        return true;
    }
}

/// <summary>A paint's gradient, as values: the colours and stops are ranges of <see cref="DrawList.Colors"/> and <see cref="DrawList.Floats"/>.</summary>
public struct Shading
{
    public bool Present;
    public GradientType Type;
    public Vector2 Start, End;
    public float Radius;
    public int ColorStart, ColorCount;
    public int StopStart, StopCount;
}

/// <summary>
/// One draw, in physical pixels with resolved colours. Fixed-size and holding
/// no references, so a frame is one array of these, reused from frame to frame;
/// each op uses the fields its <see cref="Kind"/> names and leaves the rest.
/// What varies in size lives in the <see cref="DrawList"/>'s payload, which an
/// op indexes by range; what is shared or kept is named by index (paths, faces)
/// or handle (textures).
/// </summary>
public struct DrawOp
{
    public DrawOpKind Kind;
    public PointMode Mode;          // Points
    public BlendMode Blend;         // PushBlendMode
    public Rgba Color;              // Clear
    public RectF Rect;              // Rect, PushClip, Texture, BackdropBlur's clip
    public float A, B, C, D;        // see DrawOpKind
    public Matrix3x2 Matrix;        // PushTransform
    public int Start, Count;        // payload: points, glyph entries, path verbs, a colour matrix's floats
    public int Start2, Count2;      // payload: path args
    public int Resource;            // DrawList.PathAt or LookupAt (Texture); -1 for none
    public TextureHandle Texture;   // Texture
    public PixelRect Region;        // BackdropBlur's read region

    // The paint, for the kinds that take one.
    public PaintSpec Paint;
    public float MaskBlurSigma, ImageBlurSigma;
    public bool Dashed;
    public DashPattern Dash;
    public Shading Shading;
}

/// <summary>
/// One glyph to draw: its glyph node (the text layer's, <see cref="TextLayer.GlyphTableOf"/>)
/// at the generation it was recorded at, where its pen is in device px (every
/// transform already applied), and its colour. A renderer places the node's
/// raster at the pen's whole pixel plus the node's box; the node's phase is the
/// pen's quarter pixel. 20 bytes; the draw list carries one per glyph drawn.
/// </summary>
public struct GlyphEntry
{
    public GlyphRef Glyph;
    public Vector2 Position;
    public Rgba Color;
}

/// <summary>
/// A frame's draws, in paint order: what the core records after layout and a
/// renderer executes. Reset when a frame starts recording and valid until the
/// next one does. Renderers read it through spans; only the core writes it.
///
/// <para>Its arrays live on arenas only the draw list pushes onto, one an
/// array, so each is one contiguous run of pushes (<see cref="FrameArray{T}"/>):
/// written in order, read in order and popped to its start whole as the next
/// frame starts recording (rule M4). An array grows by moving to an arena twice
/// the size, only when a frame needs more than any before it, so a frame
/// recorded after the largest allocates nothing. The arenas are the list's for
/// its life, which is its runtime's: as the runtime's fonts, they are released
/// with the process.</para>
/// </summary>
public sealed class DrawList
{
    private FrameArray<DrawOp> _ops;
    private FrameArray<Vector2> _points;
    private FrameArray<PathVerb> _verbs;
    private FrameArray<float> _floats;
    private FrameArray<Rgba> _colors;
    private FrameArray<GlyphEntry> _glyphEntries;
    // Empty until a frame draws through a table: most frames never do.
    private FrameArray<TextureLookup> _lookups;

    // Kept paths an op names by index: references to managed objects, so not
    // on an arena. Cleared per frame, storage kept.
    private readonly List<VectorPath> _paths = [];

    public ReadOnlySpan<DrawOp> Ops => FrameArray<DrawOp>.Span(_ops);
    public ReadOnlySpan<Vector2> Points => FrameArray<Vector2>.Span(_points);
    public ReadOnlySpan<PathVerb> Verbs => FrameArray<PathVerb>.Span(_verbs);
    public ReadOnlySpan<float> Floats => FrameArray<float>.Span(_floats);
    public ReadOnlySpan<Rgba> Colors => FrameArray<Rgba>.Span(_colors);
    public ReadOnlySpan<GlyphEntry> GlyphEntries => FrameArray<GlyphEntry>.Span(_glyphEntries);

    /// <summary>The edges this frame's text asks for: the text layer's (<see cref="Fonts.UseTextAntialias"/>).</summary>
    public TextAntialias TextAntialias { get; internal set; }

    /// <summary>
    /// The fonts this frame's text was measured and recorded with: whose glyph
    /// table (<see cref="TextLayer.GlyphTableOf"/>) the glyph entries name nodes
    /// of, and what <see cref="TextLayer.GlyphRasterInto"/> rasterises them
    /// with. Null for a list no runtime recorded, which has no glyphs.
    /// </summary>
    public Fonts? Fonts { get; internal set; }

    /// <summary>A kept path an op names: its <see cref="VectorPath.Id"/> is the renderer's cache key.</summary>
    public VectorPath PathAt(int index) => _paths[index];

    /// <summary>
    /// The table a texture op draws through: <see cref="TextureLookup.None"/> for
    /// any index that names none (-1 included), so a renderer asks with the op's
    /// <see cref="DrawOp.Resource"/> as it is.
    /// </summary>
    public TextureLookup LookupAt(int index)
    {
        var lookups = FrameArray<TextureLookup>.Span(_lookups);
        return index >= 0 && index < lookups.Length ? lookups[index] : TextureLookup.None;
    }

    // ── Recording, the core's side ───────────────────────────────────────────

    internal void Reset()
    {
        FrameArray<DrawOp>.Reset(ref _ops);
        FrameArray<Vector2>.Reset(ref _points);
        FrameArray<PathVerb>.Reset(ref _verbs);
        FrameArray<float>.Reset(ref _floats);
        FrameArray<Rgba>.Reset(ref _colors);
        FrameArray<GlyphEntry>.Reset(ref _glyphEntries);
        FrameArray<TextureLookup>.Reset(ref _lookups);
        _paths.Clear();
    }

    // NOTE(k): the op is the array's until the next Push: a push that grows
    // the array moves it. Fill it, and push other arrays' payload, before then.
    internal ref DrawOp Push(DrawOpKind kind)
    {
        ref var op = ref FrameArray<DrawOp>.Push(ref _ops, 1)[0];
        op.Kind = kind;
        op.Resource = -1;
        return ref op;
    }

    /// <summary>
    /// Room for <paramref name="n"/> glyph entries at the end of the list's, for
    /// the painter to fill in place; <see cref="GlyphsCommit"/> then keeps the
    /// first ones it used, in a glyph op of their own or the one before them.
    /// </summary>
    internal Span<GlyphEntry> GlyphsReserve(int n, out int start)
    {
        start = _glyphEntries.Count;
        return FrameArray<GlyphEntry>.Push(ref _glyphEntries, n);
    }

    /// <summary>
    /// Keeps the first <paramref name="used"/> entries reserved from
    /// <paramref name="start"/> and gives back the rest. They extend the glyph
    /// op recorded last when nothing was recorded after it, and are an op of
    /// their own otherwise; none record nothing.
    /// </summary>
    internal void GlyphsCommit(int start, int used)
    {
        FrameArray<GlyphEntry>.PopTo(ref _glyphEntries, start + used);
        if (used == 0) return;
        var ops = FrameArray<DrawOp>.Span(_ops);
        if (ops.Length > 0 && ops[^1].Kind == DrawOpKind.Glyphs)
        {
            ops[^1].Count += used;
            return;
        }
        ref var op = ref Push(DrawOpKind.Glyphs);
        (op.Start, op.Count) = (start, used);
    }

    internal int AddPoints(ReadOnlySpan<Vector2> points) => FrameArray<Vector2>.Append(ref _points, points);
    internal int AddVerbs(ReadOnlySpan<PathVerb> verbs) => FrameArray<PathVerb>.Append(ref _verbs, verbs);
    internal int AddFloats(ReadOnlySpan<float> floats) => FrameArray<float>.Append(ref _floats, floats);
    internal int AddColors(ReadOnlySpan<Rgba> colors) => FrameArray<Rgba>.Append(ref _colors, colors);
    internal int AddLookup(TextureLookup lookup) => FrameArray<TextureLookup>.Append(ref _lookups, [lookup]);

    internal int AddPath(VectorPath path)
    {
        _paths.Add(path);
        return _paths.Count - 1;
    }

    /// <summary>Puts <paramref name="paint"/> on <paramref name="op"/>, its gradient's colours and stops into the payload.</summary>
    internal void SetPaint(ref DrawOp op, in RasterPaint paint)
    {
        op.Paint = paint.Spec;
        op.MaskBlurSigma = paint.MaskBlurSigma;
        op.ImageBlurSigma = paint.ImageBlurSigma;
        if (paint.Dash is { } dash) (op.Dashed, op.Dash) = (true, dash);
        if (paint.Shader is { } s)
        {
            op.Shading = new Shading
            {
                Present = true,
                Type = s.Type,
                Start = s.Start,
                End = s.End,
                Radius = s.Radius,
                ColorStart = AddColors(s.Colors),
                ColorCount = s.Colors.Length,
                StopStart = AddFloats(s.Stops),
                StopCount = s.Stops?.Length ?? 0,
            };
        }
    }
}

/// <summary>
/// One of the draw list's arrays: its elements pushed one after another on an
/// arena only it pushes onto, so they are one span from the arena's start.
/// The zero array is empty and has no arena; its first push makes one.
/// </summary>
internal struct FrameArray<T> where T : unmanaged
{
    public Arena Arena;   // the elements, from its start, and nothing else
    public int Count;

    // The smallest arena an array is given: a frame's handful of ops or points
    // does not grow it again.
    private const int SmallestBytes = 4096;

    public static Span<T> Span(in FrameArray<T> array)
        => MemoryMarshal.Cast<byte, T>(array.Arena.Span(array.Arena.BytesSince(0)));

    /// <summary>
    /// <paramref name="n"/> zeroed elements pushed at the end, to fill: moved,
    /// with the rest, to an arena twice the size first when they do not fit.
    /// Spans of the array taken before are not good after a push that moves it.
    /// </summary>
    public static unsafe Span<T> Push(ref FrameArray<T> array, int n)
    {
        nuint need = checked((nuint)(array.Count + n) * (nuint)sizeof(T));
        if (need > array.Arena.Capacity)
        {
            var grown = Arena.Create(Math.Max(Math.Max(array.Arena.Capacity * 2, need), SmallestBytes));
            Span(array).CopyTo(grown.Push<T>(array.Count));
            array.Arena.Release();
            array.Arena = grown;
        }
        array.Count += n;
        return array.Arena.Push<T>(n);
    }

    /// <summary>Pushes <paramref name="items"/> at the end; returns where they start.</summary>
    public static int Append(ref FrameArray<T> array, ReadOnlySpan<T> items)
    {
        int at = array.Count;
        items.CopyTo(Push(ref array, items.Length));
        return at;
    }

    /// <summary>Keeps the first <paramref name="count"/> elements and pops the rest.</summary>
    public static unsafe void PopTo(ref FrameArray<T> array, int count)
    {
        array.Arena.PopTo((nuint)count * (nuint)sizeof(T));
        array.Count = count;
    }

    public static void Reset(ref FrameArray<T> array) => PopTo(ref array, 0);
}

/// <summary>
/// Draws a frame's list into CPU memory: a renderer's <c>Draw(DrawList, RasterPixels)</c>,
/// handed to code that has pixels to fill and no business choosing how (a
/// window's memory, the test server's screenshots).
/// </summary>
public delegate void DrawToPixels(DrawList list, RasterPixels target);

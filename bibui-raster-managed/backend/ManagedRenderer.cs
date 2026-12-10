using System.Numerics;
using System.Runtime.CompilerServices;
using Bibui.Core;
using Bibui.Text;
using Bibui.Core.Draw;
using Bibui.Glyphs;
using Bibui.Stdlib;
using BPaintStyle = Bibui.Core.PaintStyle;
using BStrokeCap = Bibui.Core.StrokeCap;
using BStrokeJoin = Bibui.Core.StrokeJoin;
using BPathVerb = Bibui.Core.Draw.PathVerb;
using MPath = Bibui.Raster.Managed.Path;

namespace Bibui.Raster.Managed.Backend;


/// <summary>
/// Draws a <see cref="DrawList"/> with the managed rasterizer and the
/// FreeType/HarfBuzz text engine: no Skia anywhere on the drawing path, and
/// Native AOT clean. Into a managed <see cref="Surface"/>, or into CPU memory
/// the caller owns (a GL window's frame memory, a test's array).
///
/// <para>Holds what the rasterizer draws with: a native path per kept
/// <see cref="VectorPath"/>, gradient shaders by content, the mask blur and its
/// shadow cache, the caller's textures, and its glyph atlas, a cell for each
/// glyph node it draws (<see cref="GlyphAtlas"/>). Shapes are antialiased
/// <see cref="Antialiasing.BaselineCompatible"/> by default, so frames match the
/// fixture baselines, which Skia draws; pass <see cref="Antialiasing.Exact"/>
/// for exact coverage.</para>
///
/// <para>Paths, dashed strokes and strokes a device pixel wide or thinner
/// (hairlines) are core's path geometry (#164), filled with exact coverage,
/// so they land where the GL renderer puts them.</para>
///
/// <para>Every frame is drawn whole: the renderer keeps no damage tracking
/// (#164; the GL renderer may track damage later).</para>
///
/// <para>Not thread-safe: one thread draws at a time.</para>
///
/// <para><b>Obsolete</b> (#164): the GL renderer (<c>Bibui.Gl</c>'s
/// <c>GlRenderer</c>) replaces it. It is kept until it is removed, and may
/// keep blending text in sRGB over translucent pixels until then. A later CPU
/// renderer would reimplement the GL renderer's shaders and follow its frame.</para>
/// </summary>
[Obsolete("The managed renderer is obsolete (#164): use the GL renderer, Bibui.Gl's GlRenderer. It draws whole frames, without damage tracking, until it is removed.")]
public sealed class ManagedRenderer : IDisposable
{
    /// <summary>A renderer bound to nothing: it draws into the memory or the surface each call names.</summary>
    public ManagedRenderer(Antialiasing antialiasing = Antialiasing.BaselineCompatible)
    {
        Antialiasing = antialiasing;
    }

    /// <summary>
    /// A renderer bound to <paramref name="target"/>, memory a platform presents:
    /// <see cref="Draw(DrawList)"/> draws into whatever memory it holds then. A
    /// platform that cycles buffers points it at each in turn.
    /// </summary>
    public ManagedRenderer(CpuTarget target, Antialiasing antialiasing = Antialiasing.BaselineCompatible)
        : this(antialiasing)
    {
        ArgumentNullException.ThrowIfNull(target);
        _target = target;
    }

    // The memory this renderer is bound to, or null; fixed for its life.
    private readonly CpuTarget? _target;

    /// <summary>Draws <paramref name="list"/> into the memory the bound target holds now.</summary>
    public void Draw(DrawList list)
        => Draw(list, (_target ?? throw new InvalidOperationException(
            "This renderer is bound to no target: draw with Draw(list, pixels).")).Pixels);

    public Antialiasing Antialiasing { get; }

    /// <summary>The mask blur and the shadow cache, shared by every surface this draws.</summary>
    public GaussianMaskBlur MaskBlur { get; } = new();

    // ── Textures ─────────────────────────────────────────────────────────────
    // Made by usage code, which owns them: a draw list only names a handle.

    private readonly TextureTable<ManagedTexture> _textures = new();

    /// <summary>
    /// A <paramref name="width"/> × <paramref name="height"/> texture of
    /// <paramref name="format"/>, from <paramref name="pixels"/> (rows
    /// <paramref name="rowBytes"/> apart, or packed tight when 0; RGBA8 is straight
    /// alpha). Empty pixels make a Stream texture of zeros. The kind is a hint
    /// here: a Stream texture is overwritten in place. The caller owns it:
    /// <see cref="ReleaseTexture"/> frees it.
    /// </summary>
    public TextureHandle CreateTexture(TextureFormat format, TextureKind kind, int width, int height,
        ReadOnlySpan<byte> pixels, int rowBytes = 0)
    {
        var texture = new ManagedTexture(format, kind, width, height);
        if (!(pixels.IsEmpty && kind == TextureKind.Stream))
            texture.Write(pixels, TexturePixels.RowBytes(format, width, height, pixels, rowBytes));
        return _textures.Add(texture);
    }

    /// <summary>
    /// Overwrites a Stream texture's pixels, the whole texture, in place, at the
    /// size and format it was made with. A Static texture does not change: its
    /// update is ignored. So is a released handle.
    /// </summary>
    public void UpdateTexture(TextureHandle texture, ReadOnlySpan<byte> pixels, int rowBytes = 0)
    {
        if (_textures.Get(texture) is not { Kind: TextureKind.Stream } t) return;
        t.Write(pixels, TexturePixels.RowBytes(t.Format, t.Width, t.Height, pixels, rowBytes));
        _textures.Touch(texture);
    }

    /// <summary>Frees <paramref name="texture"/>; drawing it afterwards draws nothing.</summary>
    public void ReleaseTexture(TextureHandle texture) => _textures.Remove(texture);

    // ── Targets ──────────────────────────────────────────────────────────────

    // A canvas per surface drawn on: a canvas keeps its state stacks. Surfaces
    // over memory the caller owns are found again by the memory they were made over.
    private readonly Dictionary<Surface, Canvas> _canvases = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<RasterPixels, Surface> _wrapped = [];

    /// <summary>
    /// Draws <paramref name="target"/>'s pixels from <paramref name="list"/>:
    /// BGRA8888 premultiplied memory the caller owns. The same memory drawn into
    /// again is the same surface, and keeps its canvas.
    /// </summary>
    public void Draw(DrawList list, RasterPixels target)
    {
        if (!_wrapped.TryGetValue(target, out var surface))
        {
            // A host cycles a few buffers; one that resizes leaves the old ones
            // behind, so the table is dropped rather than grown past a handful.
            if (_wrapped.Count >= 8)
            {
                foreach (var old in _wrapped.Values) _canvases.Remove(old);
                _wrapped.Clear();
            }
            surface = Surface.Wrap(target.Address, target.Width, target.Height, target.RowBytes, PixelOrder.Bgra8888);
            _wrapped[target] = surface;
        }
        Draw(list, surface);
    }

    /// <summary>
    /// Draws <paramref name="list"/> onto <paramref name="surface"/>: the whole frame.
    /// </summary>
    public void Draw(DrawList list, Surface surface)
    {
        if (!_canvases.TryGetValue(surface, out var canvas))
            _canvases[surface] = canvas = new Canvas(surface) { Antialiasing = Antialiasing, MaskBlur = MaskBlur };

        if (list.Fonts is { } fonts) GlyphAtlas.BindTo(ref _atlas, fonts);
        GlyphAtlas.Advance(ref _atlas);
        for (int k = 0; k < list.Ops.Length; k++) Exec(list, k, canvas);
    }

    // ── Paths ────────────────────────────────────────────────────────────────

    // A path's polygons, from core's path geometry (#164), and the native path
    // they are filled through: both rewound for each path. The arena holds
    // only PathPoints.
    private readonly Arena _polygons = Arena.Create(64u << 20);
    private readonly MPath _fill = new();

    /// <summary>How far a flattened curve may be from the curve, in device px: finer than the GL renderer's quarter pixel, as this fills with exact coverage, not four samples.</summary>
    internal const float PathTolerance = 0.1f;

    // A path, or a dashed line or border made a path: core's geometry makes its
    // polygons (curves flattened, a stroke dashed and outlined, a hairline a
    // device pixel wide with its coverage), and the canvas fills them with the
    // op's paint, its alpha times their coverage.
    private void Polygons(Canvas c, in PathSource source, in DrawOp op, DrawList list)
    {
        var m = c.Matrix;
        float scale = MathF.Max(MathF.Sqrt(m.M11 * m.M11 + m.M12 * m.M12), MathF.Sqrt(m.M21 * m.M21 + m.M22 * m.M22));
        _polygons.PopTo(0);
        var stroke = PathGeometry.StrokeFromPaint(op.Paint, op.Dashed, op.Dash);
        var r = PathGeometry.PolygonsFromPath(source, PathFillRule.NonZero, stroke, scale, PathTolerance, _polygons);
        if (r.Count == 0) return;
        _fill.Rewind();
        _fill.FillRule = r.Rule == PathFillRule.EvenOdd ? FillRule.EvenOdd : FillRule.NonZero;
        var points = PathGeometry.Points(_polygons, 0, r.Count);
        for (int at = 0; at < points.Length;)
        {
            var contour = PathGeometry.Contour(points, at);
            at += contour.Length;
            _fill.MoveTo(contour[0].P);
            for (int i = 1; i < contour.Length; i++) _fill.LineTo(contour[i].P);
            _fill.Close();
        }
        var paint = Convert(op, list, c);
        paint.Style = PaintStyle.Fill;
        if (r.Coverage < 1f) paint.Color = (paint.Color & 0x00FFFFFFu) | (uint)MathF.Round((paint.Color >> 24) * r.Coverage) << 24;
        // Filled with exact coverage in either mode: the polygons are core's,
        // not Skia's, so there are no baselines to match, and the rule for
        // where an edge lands (a hairline's band among them) is each pixel's
        // exact share. The supersampler would round a thin band's edges.
        var mode = c.Antialiasing;
        c.Antialiasing = Antialiasing.Exact;
        c.DrawPath(_fill, paint);
        c.Antialiasing = mode;
        _polygons.PopTo(0);
    }

    private void Path(Canvas c, in DrawOp op, DrawList list)
    {
        var source = op.Resource >= 0
            ? new PathSource { Kept = list.PathAt(op.Resource) }
            : new PathSource { Verbs = list.Verbs.Slice(op.Start, op.Count), Args = list.Floats.Slice(op.Start2, op.Count2) };
        Polygons(c, source, op, list);
    }

    // Whether the paint strokes a device pixel wide or thinner, a hairline
    // included: such a stroke is core's geometry's one-pixel band (#164: the
    // GL renderer's placement is the rule), not the canvas's Skia hairline,
    // which spreads one pixel of ink over each step of its major axis.
    private static bool Hairline(Canvas c, in PaintSpec paint)
    {
        if (paint.Style != BPaintStyle.Stroke) return false;
        var m = c.Matrix;
        float scale = MathF.Max(MathF.Sqrt(m.M11 * m.M11 + m.M12 * m.M12), MathF.Sqrt(m.M21 * m.M21 + m.M22 * m.M22));
        return paint.StrokeWidth * scale <= 1f;
    }

    // A line drawn as a path: a dashed one (a stroke the GL renderer dashes
    // too), or a hairline.
    private void LineAsPath(Canvas c, float ax, float ay, float bx, float by, in DrawOp op, DrawList list)
    {
        ReadOnlySpan<BPathVerb> verbs = [BPathVerb.Move, BPathVerb.Line];
        ReadOnlySpan<float> args = [ax, ay, bx, by];
        Polygons(c, new PathSource { Verbs = verbs, Args = args }, op, list);
    }

    // Points joined as lines (pairs, or a polyline), each a hairline path.
    private void PointLinesAsPaths(Canvas c, in DrawOp op, DrawList list)
    {
        var points = list.Points.Slice(op.Start, op.Count);
        int step = op.Mode == PointMode.Lines ? 2 : 1;
        for (int i = 0; i + 1 < points.Length; i += step)
            LineAsPath(c, points[i].X, points[i].Y, points[i + 1].X, points[i + 1].Y, op, list);
    }

    // A border drawn as a path, the rect's outline moved to the rect: a
    // dashed one, or a hairline.
    private void RectAsPath(Canvas c, in DrawOp op, DrawList list)
    {
        var r = ToRect(op.Rect).Sorted();
        Span<BPathVerb> verbs = stackalloc BPathVerb[PathGeometry.RoundRectVerbs];
        Span<float> args = stackalloc float[PathGeometry.RoundRectArgs];
        var (v, a) = PathGeometry.RoundRectPath(r.Width, r.Height, op.A, op.B, verbs, args);
        c.Save();
        c.Translate(r.Left, r.Top);
        Polygons(c, new PathSource { Verbs = verbs[..v], Args = args[..a] }, op, list);
        c.Restore();
    }

    // ── Ops ──────────────────────────────────────────────────────────────────

    private readonly ImageShader _imageShader = new();
    // The cells its text is drawn from, one per glyph node (GlyphAtlas).
    internal GlyphAtlas _atlas;

    // Gradient shaders by content, so a gradient drawn every frame is built once.
    private readonly Dictionary<CacheKey, GradientShader> _gradients = [];

    /// <summary>Draws the <paramref name="k"/>-th op of <paramref name="list"/> onto <paramref name="c"/>.</summary>
    private void Exec(DrawList list, int k, Canvas c)
    {
        ref readonly var op = ref list.Ops[k];
        switch (op.Kind)
        {
            case DrawOpKind.Clear: c.Clear(op.Color.Argb); break;
            case DrawOpKind.PushClip: c.Save(); c.ClipRect(ToRect(op.Rect)); break;
            case DrawOpKind.PushTransform: c.Save(); Transform(c, op.Matrix); break;
            case DrawOpKind.PushBlendMode:
                // SrcOver composites as if there were no layer: none is made.
                if (op.Blend == BlendMode.SrcOver) c.Save();
                else c.SaveLayer((LayerMode)op.Blend);
                break;
            case DrawOpKind.PushColorMatrix:
            {
                var m = list.Floats.Slice(op.Start, op.Count);
                if (ColorMatrices.IsIdentity(m)) c.Save();
                else if (ColorMatrices.IsOpacity(m, out byte alpha)) c.SaveLayer(alpha);
                else c.SaveLayer(m);
                break;
            }
            case DrawOpKind.Pop: c.Restore(); break;
            case DrawOpKind.Rect:
                if (op.Paint.Style == BPaintStyle.Stroke && (op.Dashed || Hairline(c, op.Paint))) RectAsPath(c, op, list);
                else c.DrawRoundRect(ToRect(op.Rect).Sorted(), op.A, op.B, Convert(op, list, c));
                break;
            case DrawOpKind.Line:
                if (op.Dashed || Hairline(c, op.Paint)) LineAsPath(c, op.A, op.B, op.C, op.D, op, list);
                else c.DrawLine(op.A, op.B, op.C, op.D, Convert(op, list, c));
                break;
            case DrawOpKind.Path: Path(c, op, list); break;
            case DrawOpKind.Points:
                if (op.Mode != PointMode.Points && Hairline(c, op.Paint)) PointLinesAsPaths(c, op, list);
                else Points(c, op.Mode, list.Points.Slice(op.Start, op.Count), Convert(op, list, c));
                break;
            case DrawOpKind.Texture:
                if (_textures.Get(op.Texture) is not { } img) break;
                Bitmap(c, img, list.LookupAt(op.Resource), op);
                break;
            case DrawOpKind.BackdropBlur: BackdropBlur(c, op.Region, op.Rect, op.A); break;
            case DrawOpKind.Glyphs: Glyphs(c, in op, list); break;
        }
    }

    // A translation as a translation, a uniform scale after it as a scale, and
    // anything else as the whole matrix before the canvas's own: the calls the
    // frame was drawn with before it was recorded.
    private static void Transform(Canvas c, in Matrix3x2 m)
    {
        if (m.M12 != 0f || m.M21 != 0f || m.M11 != m.M22) c.SetMatrix(m * c.Matrix);
        else
        {
            c.Translate(m.M31, m.M32);
            if (m.M11 != 1f) c.Scale(m.M11, m.M11);
        }
    }

    private static void Points(Canvas c, PointMode mode, ReadOnlySpan<Vector2> points, Paint p)
    {
        var line = p;
        p.Style = PaintStyle.Stroke;
        switch (mode)
        {
            case PointMode.Points:
            {
                float h = MathF.Max(p.StrokeWidth, 1f) * 0.5f;
                var fill = p;
                fill.Style = PaintStyle.Fill;
                foreach (var pt in points)
                {
                    var rc = new Rect(pt.X - h, pt.Y - h, pt.X + h, pt.Y + h);
                    if (p.Cap == LineCap.Round) c.DrawOval(rc, fill);
                    else c.DrawRect(rc, fill);
                }
                break;
            }
            case PointMode.Lines:
                for (int i = 0; i + 1 < points.Length; i += 2)
                    c.DrawLine(points[i].X, points[i].Y, points[i + 1].X, points[i + 1].Y, line);
                break;
            default:
                for (int i = 0; i + 1 < points.Length; i++)
                    c.DrawLine(points[i].X, points[i].Y, points[i + 1].X, points[i + 1].Y, line);
                break;
        }
    }

    // A texture, plainly or through a table (TextureLookup); a released table draws nothing.
    private void Bitmap(Canvas c, ManagedTexture texture, TextureLookup lookup, in DrawOp op)
    {
        var table = lookup.IsNone ? null : _textures.Get(lookup.Table);
        if (!lookup.IsNone && table is null) return;
        var d = ToRect(op.Rect);
        if (d.IsEmpty) return;
        var (pixels, width, height) = (texture.Argb, texture.Width, texture.Height);
        if (op.ImageBlurSigma > 0) (pixels, width, height, d) = BlurBitmap(c, pixels, width, height, d, op.ImageBlurSigma);
        _imageShader.Set(pixels, width, height, d, op.Paint.FilterQuality != FilterQuality.None);
        if (table is not null) _imageShader.SetLookup(texture.Format, lookup, table);
        // The paint's alpha modulates the image, as an SKPaint's does.
        var p = new Paint { Color = op.Paint.Color.Argb | 0x00FFFFFFu, Shader = _imageShader };
        c.DrawRect(d, p);
    }

    /// <summary>
    /// An image drawn with an image blur. The blur (<see cref="ImageBlur"/>) is
    /// applied to the image's own pixels with sigma mapped into them,
    /// transparent beyond the edges; the result, grown by the blur's reach, is
    /// then drawn as the image would be. Exact for an unscaled draw, which is the
    /// only kind bibui makes.
    /// </summary>
    private static (uint[], int, int, Rect) BlurBitmap(Canvas c, uint[] pixels, int width, int height, Rect d, float sigma)
    {
        var m = c.Matrix;
        float sx = d.Width / width * MathF.Sqrt(MathF.Abs(m.GetDeterminant()));
        float s = sx > 0 ? sigma / sx : sigma;
        int spread = ImageBlur.Spread(s);
        var src = new IRect(0, 0, width, height);
        var dst = new IRect(-spread, -spread, width + spread, height + spread);
        var output = new uint[dst.Width * dst.Height];
        ImageBlur.Blur(pixels, width, src, output, dst, s);
        float px = d.Width / width, py = d.Height / height;
        return (output, dst.Width, dst.Height, new Rect(d.Left - spread * px, d.Top - spread * py, d.Right + spread * px, d.Bottom + spread * py));
    }

    /// <summary>
    /// Frosted glass. The surface's device pixels in <paramref name="region"/>
    /// are snapshotted and drawn back blurred through the current transform, so
    /// the transform's translation moves the result and the clip; its scale
    /// scales sigma (bibui only translates here).
    /// </summary>
    private static void BackdropBlur(Canvas c, PixelRect region, RectF clip, float sigma)
    {
        var m = c.Matrix;
        float scale = MathF.Sqrt(MathF.Abs(m.GetDeterminant()));
        int dx = (int)MathF.Round(m.M31), dy = (int)MathF.Round(m.M32);
        var r = ToRect(clip);
        var deviceClip = new Rect(r.Left * m.M11 + m.M31, r.Top * m.M22 + m.M32, r.Right * m.M11 + m.M31, r.Bottom * m.M22 + m.M32).Sorted();
        c.DrawBackdropBlur(new IRect(region.Left, region.Top, region.Right, region.Bottom), deviceClip, sigma * scale, dx, dy);
    }

    // Each entry's glyph node drawn from its cell, at the entry's pen: its whole
    // pixel (x + 1/8 floored, the node's phase being the quarter pixel past it;
    // y rounded) plus the node's box. The pen is in device px already, so the
    // canvas's transform is not applied; its clip is. The node's format says
    // how its cell is blended: subpixel coverage for an RGB-striped panel. An
    // entry whose node has been freed since it was recorded is not drawn
    // (counted as stale): it names a glyph that is gone, and its node may be
    // another's. Per glyph, on a hit: a generation compared in the node and in
    // the atlas, and the cell touched.
    private void Glyphs(Canvas c, in DrawOp op, DrawList list)
    {
        var entries = list.GlyphEntries.Slice(op.Start, op.Count);
        if (entries.IsEmpty || list.Fonts is not { } fonts) return;
        var clip = c.DeviceClipBounds;
        var coverage = GlyphAtlas.Pixels(_atlas.Coverage);
        var subpixel = GlyphAtlas.Pixels(_atlas.Subpixel);
        uint argb = 0;
        ReadOnlySpan<byte> gamma = default;
        foreach (ref readonly var e in entries)
        {
            if (TextLayer.GlyphNodeOf(fonts, e.Glyph).Gen == 0) { _atlas.Stale++; continue; }
            ref var entry = ref GlyphAtlas.EntryOf(ref _atlas, e.Glyph.Id);
            if (!GlyphAtlas.Holds(entry, e.Glyph))
            {
                GlyphAtlas.Derive(ref _atlas, fonts, e.Glyph, ref entry);
                // A page made by the miss is past the spans taken before it.
                coverage = GlyphAtlas.Pixels(_atlas.Coverage);
                subpixel = GlyphAtlas.Pixels(_atlas.Subpixel);
            }
            var box = entry.Box;
            if (box.Format == GlyphFormat.Empty) continue;
            int x = (int)MathF.Floor(e.Position.X + SubpixelBias) + box.Left;
            int y = (int)MathF.Floor(e.Position.Y + 0.5f) - box.Top;
            if (x >= clip.Right || y >= clip.Bottom || x + box.Width <= clip.Left || y + box.Height <= clip.Top) continue;
            if (gamma.IsEmpty || e.Color.Argb != argb)
            {
                argb = e.Color.Argb;
                gamma = MaskGamma.Table(e.Color.R, e.Color.G, e.Color.B);
            }
            if (entry.Cell is not null)
            {
                bool lcd = box.Format == GlyphFormat.Subpixel;
                ref var page = ref lcd ? ref _atlas.Subpixel : ref _atlas.Coverage;
                page.Packer.Touch(entry.Cell);
                Blend(c, box, (lcd ? subpixel : coverage)[entry.Offset..], page.Width * page.BytesPerPixel, x, y, argb, gamma);
                continue;
            }
            // Larger than a cell: rasterised into scratch memory each time it is drawn.
            using var scratch = Scratch.Begin();
            int rowBytes = box.Width * GlyphBox.BytesPerPixel(box.Format);
            var raster = scratch.Arena.Push<byte>(rowBytes * box.Height);
            TextLayer.GlyphRasterInto(fonts, e.Glyph, raster, rowBytes);
            Blend(c, box, raster, rowBytes, x, y, argb, gamma);
        }
    }

    // Half a quarter pixel: a pen lands on the quarter pixel x + 1/8 floors to.
    private const float SubpixelBias = 1f / 8f;

    // A glyph's coverage, rows stride bytes apart, blended at (x, y) as its format says.
    private static void Blend(Canvas c, in GlyphBox box, ReadOnlySpan<byte> coverage, int stride, int x, int y, uint argb, ReadOnlySpan<byte> gamma)
    {
        if (box.Format == GlyphFormat.Subpixel) c.DrawSubpixel(coverage, box.Width, box.Height, stride, x, y, argb, gamma);
        else c.DrawA8(coverage, box.Width, box.Height, stride, x, y, argb, gamma);
    }

    /// <summary>Drops the glyph atlas: every glyph is rasterised again. Changes nothing but speed.</summary>
    internal void DropGlyphAtlas() => GlyphAtlas.Drop(ref _atlas);

    // ── Paint ────────────────────────────────────────────────────────────────

    /// <summary>The op's paint as the rasterizer's.</summary>
    private Paint Convert(in DrawOp op, DrawList list, Canvas c)
    {
        var spec = op.Paint;
        var p = new Paint
        {
            Color = spec.Color.Argb,
            Style = spec.Style switch
            {
                BPaintStyle.Stroke => PaintStyle.Stroke,
                BPaintStyle.StrokeAndFill => PaintStyle.StrokeAndFill,
                _ => PaintStyle.Fill,
            },
            StrokeWidth = spec.StrokeWidth,
            Cap = spec.StrokeCap switch { BStrokeCap.Round => LineCap.Round, BStrokeCap.Square => LineCap.Square, _ => LineCap.Butt },
            Join = spec.StrokeJoin switch { BStrokeJoin.Round => LineJoin.Round, BStrokeJoin.Bevel => LineJoin.Bevel, _ => LineJoin.Miter },
            Aliased = !spec.IsAntialias,
        };
        // Shadows blur by sigma mapped through the transform (times the
        // geometric mean of its axis scales, capped at 532); gradients shade per
        // pixel, and the paint's alpha modulates them.
        if (op.MaskBlurSigma > 0)
        {
            var m = c.Matrix;
            float d0 = new Vector2(m.M11, m.M12).Length(), d1 = new Vector2(m.M21, m.M22).Length();
            p.MaskBlurSigma = MathF.Min(op.MaskBlurSigma * MathF.Sqrt(d0 * d1), 532f);
        }
        if (op.Shading is { Present: true, ColorCount: > 0 } s) p.Shader = Gradient(s, list);
        return p;
    }

    private GradientShader Gradient(in Shading s, DrawList list)
    {
        var colors = list.Colors.Slice(s.ColorStart, s.ColorCount);
        var stops = list.Floats.Slice(s.StopStart, s.StopCount);
        var key = CacheKey.OfGradient(s.Type == GradientType.Radial ? 1 : 0, s.Start, s.End, s.Radius, colors, stops);
        if (_gradients.TryGetValue(key, out var g)) return g;
        if (_gradients.Count >= 256) _gradients.Clear();
        var argb = new uint[colors.Length];
        for (int i = 0; i < argb.Length; i++) argb[i] = colors[i].Argb;
        ReadOnlySpan<float> evenOr = stops.Length == argb.Length ? stops : default;
        g = s.Type == GradientType.Radial
            ? GradientShader.Radial(s.Start, s.Radius, argb, evenOr)
            : GradientShader.Linear(s.Start, s.End, argb, evenOr);
        _gradients[key] = g;
        return g;
    }

    internal static Rect ToRect(RectF r) => new(r.Left, r.Top, r.Right, r.Bottom);

    public void Dispose()
    {
        _polygons.Release();
        GlyphAtlas.Dispose(ref _atlas);
    }
}

/// <summary>
/// One texture, as this renderer keeps it: premultiplied ARGB with the format's
/// default look (<see cref="Argb"/>: what drawing, lookups and blurring
/// read), made once and written in place. Draw thread only.
/// </summary>
internal sealed class ManagedTexture(TextureFormat format, TextureKind kind, int width, int height)
{
    public readonly TextureFormat Format = format;
    public readonly TextureKind Kind = kind;
    public readonly int Width = width, Height = height;
    public readonly uint[] Argb = new uint[width * height];

    /// <summary>Takes <paramref name="pixels"/>, rows <paramref name="rowBytes"/> apart, into <see cref="Argb"/>.</summary>
    public void Write(ReadOnlySpan<byte> pixels, int rowBytes)
    {
        // The default looks: R8 grey (r, r, r, 1), A8 white coverage (1, 1, 1, a),
        // RG8 (r, g, 0, 1), RGBA8 and BGRA8 as they are — premultiplied, as the canvas draws.
        for (int y = 0; y < Height; y++)
        {
            var raw = pixels.Slice(y * rowBytes);
            var argb = Argb.AsSpan(y * Width, Width);
            switch (Format)
            {
                case TextureFormat.R8:
                    for (int i = 0; i < argb.Length; i++) { uint v = raw[i]; argb[i] = 0xFF000000u | v << 16 | v << 8 | v; }
                    break;
                case TextureFormat.A8:
                    for (int i = 0; i < argb.Length; i++) { uint a = raw[i]; argb[i] = a << 24 | a << 16 | a << 8 | a; }
                    break;
                case TextureFormat.RG8:
                    for (int i = 0; i < argb.Length; i++) argb[i] = 0xFF000000u | (uint)raw[2 * i] << 16 | (uint)raw[2 * i + 1] << 8;
                    break;
                case TextureFormat.BGRA8:
                    for (int i = 0; i < argb.Length; i++)
                        argb[i] = PixelMath.Premul((uint)raw[4 * i + 3] << 24 | (uint)raw[4 * i + 2] << 16 | (uint)raw[4 * i + 1] << 8 | raw[4 * i]);
                    break;
                default:
                    for (int i = 0; i < argb.Length; i++)
                        argb[i] = PixelMath.Premul((uint)raw[4 * i + 3] << 24 | (uint)raw[4 * i] << 16 | (uint)raw[4 * i + 1] << 8 | raw[4 * i + 2]);
                    break;
            }
        }
    }
}

/// <summary>
/// A bitmap drawn into a destination rect: nearest or bilinear sampling,
/// clamped at the edges (not yet checked against Skia's low-quality sampling),
/// then the sample mapped. A plain draw's map is the identity; a lookup's takes
/// the sample's raw channels — what the format stores, straight — and draws the
/// table entry they pick, as the Skia lookup does.
/// </summary>
internal sealed class ImageShader : Shader
{
    private uint[] _px = [];
    private int _w, _h;
    private Rect _dest;
    private bool _bilinear;
    private Matrix3x2 _deviceToImage;

    // The lookup, when there is one: _table is null for a plain draw.
    private uint[]? _table;
    private int _tw, _th;
    private uint _rawMask;          // ARGB bytes the format really stores; the rest read 0
    private bool _straight;         // RGBA8/BGRA8: un-premultiply before reading
    private int _xShift, _yShift;   // bit position of the picking channel in ARGB; -1 picks entry 0

    public void Set(uint[] pixels, int width, int height, Rect dest, bool bilinear)
    {
        _px = pixels;
        _w = width;
        _h = height;
        _dest = dest;
        _bilinear = bilinear;
        _table = null;
    }

    public void SetLookup(TextureFormat format, TextureLookup lookup, ManagedTexture table)
    {
        (_table, _tw, _th) = (table.Argb, table.Width, table.Height);
        // The look of each format (ManagedTexture.Write) holds its raw channels
        // where they belong; what it fills in that the format lacks is masked off.
        _rawMask = format switch
        {
            TextureFormat.R8 => 0xFFFF0000u,
            TextureFormat.A8 => 0xFF000000u,
            TextureFormat.RG8 => 0xFFFFFF00u,
            _ => 0xFFFFFFFFu,
        };
        _straight = format is TextureFormat.RGBA8 or TextureFormat.BGRA8;
        (_xShift, _yShift) = (Shift(lookup.X), Shift(lookup.Y));
    }

    private static int Shift(TextureChannel channel) => channel switch
    {
        TextureChannel.R => 16,
        TextureChannel.G => 8,
        TextureChannel.B => 0,
        TextureChannel.A => 24,
        _ => -1,
    };

    public override void Begin(in Matrix3x2 localToDevice)
    {
        Matrix3x2.Invert(localToDevice, out var deviceToLocal);
        var localToImage = Matrix3x2.CreateTranslation(-_dest.Left, -_dest.Top)
                           * Matrix3x2.CreateScale(_w / _dest.Width, _h / _dest.Height);
        _deviceToImage = deviceToLocal * localToImage;
    }

    public override void ShadeSpan(int x, int y, Span<uint> dst)
    {
        var m = _deviceToImage;
        for (int i = 0; i < dst.Length; i++)
        {
            var p = Vector2.Transform(new Vector2(x + i + 0.5f, y + 0.5f), m);
            uint s = _bilinear ? Bilinear(p.X - 0.5f, p.Y - 0.5f) : At((int)MathF.Floor(p.X), (int)MathF.Floor(p.Y));
            dst[i] = _table is null ? s : Lookup(s);
        }
    }

    private uint Lookup(uint s)
    {
        if (_straight) s = Unpremul(s);
        s &= _rawMask;
        int col = _xShift < 0 ? 0 : Math.Min((int)(s >> _xShift & 0xFF), _tw - 1);
        int row = _yShift < 0 ? 0 : Math.Min((int)(s >> _yShift & 0xFF), _th - 1);
        return _table![row * _tw + col];
    }

    private static uint Unpremul(uint p)
    {
        uint a = p >> 24;
        if (a is 0 or 255) return p;
        uint Ch(int sh) => Math.Min(255u, (((p >> sh) & 0xFF) * 255 + a / 2) / a) << sh;
        return a << 24 | Ch(16) | Ch(8) | Ch(0);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private uint At(int x, int y) => _px[Math.Clamp(y, 0, _h - 1) * _w + Math.Clamp(x, 0, _w - 1)];

    private uint Bilinear(float u, float v)
    {
        int x0 = (int)MathF.Floor(u), y0 = (int)MathF.Floor(v);
        uint fx = (uint)((u - x0) * 256f), fy = (uint)((v - y0) * 256f);
        uint a = At(x0, y0), b = At(x0 + 1, y0), c = At(x0, y0 + 1), d = At(x0 + 1, y0 + 1);
        uint top = Lerp(a, b, fx), bot = Lerp(c, d, fx);
        return Lerp(top, bot, fy);
    }

    private static uint Lerp(uint a, uint b, uint t)
    {
        if (t == 0) return a;
        return PixelMath.MulQ(a, 256 - t) + PixelMath.MulQ(b, t);
    }
}

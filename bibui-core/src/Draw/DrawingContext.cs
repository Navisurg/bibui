using System.Numerics;
using Bibui.Core;
using Bibui.Core.Draw;
using Bibui.Core.Theming;

namespace Bibui.Core.Draw;

internal sealed class DrawingContext
{
    private DrawList _list = null!;
    private float _scale;
    private readonly Fonts _fonts;

    /// <summary>
    /// Logical surface dimensions, set by the painter at frame start.
    /// </summary>
    internal float SurfaceWidth { get; set; }
    internal float SurfaceHeight { get; set; }

    /// <summary>The theme this frame is painted in — the one the painter resolves every token against.</summary>
    internal ThemeTokens Theme { get; private set; } = null!;

    // Made once per painter; Begin sets what changes from frame to frame, so a
    // frame allocates no context.
    internal DrawingContext(Fonts fonts, RenderCaches caches)
    {
        _fonts = fonts;
        _caches = caches;
    }

    /// <summary>Starts a frame's recording into <paramref name="list"/>.</summary>
    internal void Begin(DrawList list, float scale, FrameInput input, ThemeTokens theme, float width, float height)
    {
        _list = list;
        _scale = scale;
        _input = input;
        Theme = theme;
        SurfaceWidth = width;
        SurfaceHeight = height;
        PaintDepth = 0;
        (StateDepth, StateFloor) = (0, 0);
        _matrices[0] = Matrix3x2.Identity;
    }

    // The clip/transform/opacity stack's depth, and the depth a pop may not go
    // below: the painter raises the floor around a callback, so the callback
    // cannot pop what the painter pushed, and pops what it left pushed itself.
    // Written through StatePush and StatePop.
    internal int StateDepth;
    internal int StateFloor;

    // The transform in force at each depth of the state stack, [0] the
    // identity: what a glyph's pen is mapped through when it is recorded, in
    // device px. Composed as the renderers compose the ops (TransformPushed),
    // so a pen lands where the canvas's matrix puts it. Reused from frame to
    // frame, grown, never shrunk.
    private Matrix3x2[] _matrices = new Matrix3x2[16];

    /// <summary>The transform in force: every transform pushed and not popped, the latest applied first.</summary>
    internal ref readonly Matrix3x2 Transform() => ref _matrices[StateDepth];

    /// <summary>One level more on the state stack, with <paramref name="transform"/> in force in it.</summary>
    internal void StatePush(in Matrix3x2 transform)
    {
        if (StateDepth + 1 == _matrices.Length) Array.Resize(ref _matrices, _matrices.Length * 2);
        _matrices[++StateDepth] = transform;
    }

    internal void StatePop() => StateDepth--;

    /// <summary>
    /// <paramref name="m"/> pushed on <paramref name="current"/>: applied before
    /// it. A translation, and a uniform scale after it, as a translation then a
    /// scale, and anything else as the whole matrix: the steps the renderers'
    /// canvases take for a <see cref="DrawOpKind.PushTransform"/>, so the
    /// product is the canvas's to the bit.
    /// </summary>
    internal static Matrix3x2 TransformPushed(in Matrix3x2 m, in Matrix3x2 current)
    {
        if (m.M12 != 0f || m.M21 != 0f || m.M11 != m.M22) return m * current;
        var moved = Matrix3x2.CreateTranslation(m.M31, m.M32) * current;
        return m.M11 != 1f ? Matrix3x2.CreateScale(m.M11, m.M11) * moved : moved;
    }

    // The current paint: what a draw without its own is drawn in. A stack reused
    // from frame to frame; the painter restores its depth after every callback,
    // so one that forgets a pop does not leak its paint into the next.
    private Paint[] _paints = new Paint[8];

    internal int PaintDepth { get; set; }

    internal Paint CurrentPaint => PaintDepth > 0 ? _paints[PaintDepth - 1] : DefaultPaint;

    private static readonly Paint DefaultPaint = Paint.Filled(Rgba.Black);

    internal void PushPaint(in Paint paint)
    {
        if (PaintDepth == _paints.Length) Array.Resize(ref _paints, PaintDepth * 2);
        _paints[PaintDepth++] = paint;
    }

    internal void PopPaint()
    {
        if (PaintDepth > 0) PaintDepth--;
    }

    // Owned by the renderer, shared across frames.
    private readonly RenderCaches _caches;

    // This frame's input record. Held, not unpacked: Dt reads through it so the
    // value exists once on the render path rather than in a field here too.
    private FrameInput _input = FrameInput.None;

    /// <inheritdoc cref="FrameInput.Dt"/>
    public float Dt => _input.Dt;

    /// <inheritdoc cref="FrameInput.ReducedMotion"/>
    public bool ReducedMotion => _input.ReducedMotion;

    /// <inheritdoc cref="FrameInput.Rates"/>
    public MotionRates Rates => _input.Rates;

    internal DrawList List => _list;

    internal float Scale => _scale;
    internal RenderCaches Caches => _caches;
    internal Fonts Fonts => _fonts;

    /// <summary>The context handed to a Box.Draw callback, over this frame's caches.</summary>
    internal DrawContext DrawContextFor(float x, float y, float w, float h) =>
        new(this, ToPhysical(x, y, w, h));

    /// <summary>
    /// The whole surface as a draw context. This is the boundary between owning a
    /// frame and drawing into it: the renderer holds the DrawingContext for the
    /// lifecycle and descends through this, so its own
    /// components reach exactly the API a client component does.
    /// </summary>
    internal DrawContext Root => DrawContextFor(0f, 0f, SurfaceWidth, SurfaceHeight);
    internal RectF ToPhysical(float x, float y, float w, float h) =>
        new(x * _scale, y * _scale, (x + w) * _scale, (y + h) * _scale);

    /// <summary>
    /// Parses <c>#rrggbb</c> or <c>#rrggbbaa</c>, as the theme spells colours.
    ///
    /// Over a span rather than a string: the old form allocated on every call —
    /// one for the TrimStart and one per channel for the substring — and a
    /// colour is parsed for every fill, stroke and glyph run of every frame. A
    /// string converts implicitly, so callers are unchanged.
    ///
    /// A malformed digit gives black, the same answer a wrong length already
    /// gave, rather than the exception Convert.ToByte used to throw.
    /// </summary>
    internal static Rgba ParseColor(ReadOnlySpan<char> hex) => Rgba.Parse(hex);
}

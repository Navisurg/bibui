namespace Bibui.Core.Runtime;

// An icon and a spinner are components like any other: a keyless Box, sized
// here, that draws itself in its Draw. Nothing else in the tree, the layout or
// the painter knows them. What the Draw reads is a paint record, the n-th of
// the frame for the n-th call, from a pool rewound with the leaves; each
// record's delegate is bound once, when the record is made, so a steady frame
// binds none and allocates nothing.
public sealed partial class BibuiRuntime
{
    private readonly NodePool<IconPaint> _iconPaints = new(static () => new IconPaint());
    private readonly NodePool<SpinnerPaint> _spinnerPaints = new(static () => new SpinnerPaint());

    private const float SpinnerDiameter = 24f;

    /// <summary>
    /// The icon named <paramref name="name"/>: a keyless box linked under the
    /// parent in scope, a square <paramref name="size"/> px on a side, or the
    /// size pushed with <see cref="FontSize"/>, or Md — so an icon beside a
    /// label is the label's size. The size stacks do not reach it. It draws the
    /// icon's path in <paramref name="color"/>, or <see cref="UiColor.TextPrimary"/>,
    /// resolved at paint.
    ///
    /// <para>The name is one of bibui's icons or one the app registered with
    /// <see cref="Icons.Register"/>. A name neither has
    /// (<see cref="Icons.IsKnown"/>) throws in a debug build; a release build
    /// draws its first letter.</para>
    ///
    /// <para>Built from public pieces: a <see cref="Box"/> whose
    /// <see cref="Box.Draw"/> calls <see cref="DrawContext.DrawIcon"/>, which an
    /// app may compose itself for an icon of another shape.</para>
    /// </summary>
    public Box Icon(string name, float? size = null, UiColor? color = null)
    {
        ArgumentNullException.ThrowIfNull(name);
#if DEBUG
        if (!Icons.IsKnown(name))
            throw new ArgumentException($"There is no icon called '{name}' (see Icons.IsKnown; an app adds its own with Icons.Register at start-up).", nameof(name));
#endif
        var paint = _iconPaints.Next();
        paint.Name = name;
        paint.Side = (size is { } pixels ? Bibui.Core.FontSize.Px(pixels) : SizeInScope()).In(_theme);
        paint.Color = color ?? UiColor.TextPrimary;

        var box = Box();
        box.SizeX = box.SizeY = SemanticSize.Pixels(paint.Side);
        // Unclipped: a stroke's soft edge may reach the box's edge, and the
        // icon was never cut there.
        box.Style.Draw = DrawFlags.Unclipped;
        box.Draw = paint.Draw;
        return box;
    }

    /// <summary>
    /// A spinner <paramref name="diameter"/> px across: a keyless box linked
    /// under the parent in scope, drawing a ring in <paramref name="trackColor"/>
    /// (or <see cref="UiColor.Border"/>) and a 270° arc turning on it once a
    /// second in <paramref name="color"/> (or <see cref="UiColor.TextPrimary"/>),
    /// <paramref name="strokeWidth"/> wide, or a ninth of the diameter within
    /// 1..4 px. It asks for frames for as long as it is drawn, so it needs no
    /// clock from the caller.
    /// </summary>
    public Box Spinner(float diameter = SpinnerDiameter, float? strokeWidth = null,
        UiColor? color = null, UiColor? trackColor = null)
    {
        var paint = _spinnerPaints.Next();
        paint.Diameter = diameter;
        paint.Stroke = strokeWidth ?? Math.Clamp(diameter / 9f, 1f, 4f);
        paint.Color = color ?? UiColor.TextPrimary;
        paint.Track = trackColor ?? UiColor.Border;

        var box = Box();
        box.SizeX = box.SizeY = SemanticSize.Pixels(diameter);
        // Unclipped: the ring's stroke reaches the box's edge.
        box.Style.Draw = DrawFlags.Unclipped;
        box.Draw = paint.Draw;
        return box;
    }

    // What an icon's box draws. Written by Icon during the build, read by Draw
    // at paint, in the same frame; the pool rewinds after the paint.
    private sealed class IconPaint
    {
        public string Name = "";
        public float Side;           // logical px
        public UiColor Color;
        public readonly DrawCallback Draw;

        public IconPaint() => Draw = Paint;

        // In the corner of the box, as large as the box allows, up to its side.
        private void Paint(Box box, DrawContext ctx)
        {
            float w = MathF.Min(box.Extent.X, Side), h = MathF.Min(box.Extent.Y, Side);
            ctx.DrawIcon(Name, w / 2f, h / 2f, MathF.Min(w, h), ctx.Resolve(Color));
        }
    }

    // What a spinner's box draws. Written by Spinner during the build, read by
    // Draw at paint, in the same frame; the pool rewinds after the paint.
    private sealed class SpinnerPaint
    {
        public float Diameter;       // logical px
        public float Stroke;         // logical px
        public UiColor Color;
        public UiColor Track;
        public readonly DrawCallback Draw;

        // Every spinner turns on the one ramp, so spinners on screen together
        // turn together.
        private static readonly AnimKey Spin = AnimKey.For(null, "spin");

        public SpinnerPaint() => Draw = Paint;

        private void Paint(Box box, DrawContext ctx)
        {
            float centre = Diameter / 2f;
            float radius = (Diameter - Stroke) / 2f;

            // One turn per ramp. The ramp asks for the next frame by never
            // settling, so the spinner keeps itself spinning.
            //
            // NOTE(k): the arc's path is kept, keyed by its start angle, so each
            // frame it turns is a new path for the renderer to build (#164).
            float rotation = ctx.Sawtooth(Spin) * 360f;
            ctx.DrawArc(centre, centre, radius, Stroke, ctx.Resolve(Track), startAngle: 0f, sweepAngle: 360f);
            ctx.DrawArc(centre, centre, radius, Stroke, ctx.Resolve(Color), startAngle: rotation - 90f, sweepAngle: 270f);
        }
    }
}

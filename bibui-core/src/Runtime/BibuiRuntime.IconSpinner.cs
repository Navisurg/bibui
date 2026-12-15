using System.Numerics;

namespace Bibui.Core.Runtime;

// An icon and a spinner are components like any other: a keyless Box, sized
// here, that draws itself in its Draw. Nothing else in the tree, the layout or
// the painter knows them.
public sealed partial class BibuiRuntime
{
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
        float side = (size is { } pixels ? Bibui.Core.FontSize.Px(pixels) : SizeInScope()).In(_theme);
        UiColor ink = color ?? UiColor.TextPrimary;

        var box = Box();
        box.SizeX = box.SizeY = SemanticSize.Pixels(side);
        // Unclipped: a stroke's soft edge may reach the box's edge, and the
        // icon was never cut there.
        box.Style.Draw = DrawFlags.Unclipped;
        // NOTE(k): a closure per icon per frame: A3's known debt, copied on
        // purpose until Box.Draw can carry data (rules.md, A3).
        box.Draw = (b, ctx) =>
        {
            // In the corner of the box, as large as the box allows, up to its side.
            float w = MathF.Min(b.Extent.X, side), h = MathF.Min(b.Extent.Y, side);
            ctx.DrawIcon(name, w / 2f, h / 2f, MathF.Min(w, h), ctx.Resolve(ink));
        };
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
        var box = Box();
        box.SizeX = box.SizeY = SemanticSize.Pixels(diameter);
        // Unclipped: the ring's stroke reaches the box's edge.
        box.Style.Draw = DrawFlags.Unclipped;
        if (strokeWidth is null && color is null && trackColor is null)
        {
            // The plain spinner reads all it needs from its box and the theme:
            // one delegate for every spinner, made once.
            box.Draw = SpinnerDefaultDraw;
        }
        else
        {
            // NOTE(k): a closure per spinner per frame, only for one that says
            // its own stroke or colours: A3's known debt, copied on purpose.
            // It captures locals of this block, not the parameters: a captured
            // parameter makes the closure at the method's entry, for the plain
            // spinner too.
            float across = diameter, stroke = strokeWidth ?? SpinnerStroke(diameter);
            UiColor arc = color ?? UiColor.TextPrimary, track = trackColor ?? UiColor.Border;
            box.Draw = (_, ctx) => DrawSpinner(ctx, across, stroke, ctx.Resolve(arc), ctx.Resolve(track));
        }
        return box;
    }

    private static readonly DrawCallback SpinnerDefaultDraw = static (box, ctx) =>
    {
        float diameter = box.Extent.X;
        DrawSpinner(ctx, diameter, SpinnerStroke(diameter), ctx.Resolve(UiColor.TextPrimary), ctx.Resolve(UiColor.Border));
    };

    private static float SpinnerStroke(float diameter) => Math.Clamp(diameter / 9f, 1f, 4f);

    // Every spinner turns on the one ramp, so spinners on screen together turn
    // together.
    private static readonly AnimKey Spin = AnimKey.For(null, "spin");

    // The ring, and a 270° arc turned about the centre. The arc is always the
    // same path (one start angle), so the renderer's cache keeps it and a
    // turning spinner makes nothing new; the turn is a transform.
    private static void DrawSpinner(DrawContext ctx, float diameter, float stroke, Rgba arc, Rgba track)
    {
        float centre = diameter / 2f;
        float radius = (diameter - stroke) / 2f;

        // One turn per ramp. The ramp asks for the next frame by never
        // settling, so the spinner keeps itself spinning.
        float rotation = ctx.Sawtooth(Spin) * 360f;
        ctx.DrawArc(centre, centre, radius, stroke, track, startAngle: 0f, sweepAngle: 360f);

        // Unturned, nothing is pushed: the arc is drawn exactly where it starts.
        bool turned = rotation != 0f;
        if (turned)
        {
            float c = centre * ctx.Scale;
            ctx.PushTransform(Matrix3x2.CreateRotation(rotation * MathF.PI / 180f, new Vector2(c, c)));
        }
        ctx.DrawArc(centre, centre, radius, stroke, arc, startAngle: -90f, sweepAngle: 270f);
        if (turned) ctx.PopTransform();
    }
}

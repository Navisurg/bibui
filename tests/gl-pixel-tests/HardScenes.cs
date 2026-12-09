using System.Numerics;
using Bibui.Core;
using Bibui.Core.Draw;
using Bibui.Core.Runtime;
using Size = Bibui.Core.Size;

namespace GlPixelTests;

/// <summary>
/// The hard cases from #144's test plan, a few broad scenes rather than many
/// small ones: text at small sizes on dark and on light; 1 px borders and
/// hairlines at fractional positions; corner radii; nested clips; paths with
/// strokes, joins and dashes; blur; opacity layers; gradients. Drawn in
/// physical px from draw callbacks, so a fraction is a fraction of a device
/// pixel at every scale; text through text nodes, as an app sets it.
/// </summary>
internal static class HardScenes
{
    public static void Add(List<Scene> scenes)
    {
        scenes.Add(new Scene { Name = "text-dark", Width = 720, Height = 520, Theme = "bibui-dark", Build = Text });
        scenes.Add(new Scene { Name = "text-light", Width = 720, Height = 520, Theme = "bibui-light", Build = Text });
        scenes.Add(Canvas("hairlines", Hairlines));
        scenes.Add(Canvas("corners", Corners));
        scenes.Add(Canvas("clips", Clips));
        scenes.Add(Canvas("paths", Paths));
        scenes.Add(new Scene { Name = "blur", Width = 720, Height = 520, Theme = "bibui-light", Build = Blur });
        scenes.Add(Canvas("opacity", Opacity));
        scenes.Add(new Scene { Name = "gradients", Width = 720, Height = 520, Theme = "bibui-dark", Build = Gradients });
    }

    // A scene that is one draw callback over the whole window.
    private static Scene Canvas(string name, DrawCallback draw) => new()
    {
        Name = name, Width = 720, Height = 520, Theme = "bibui-dark",
        Build = r => r.Box().Sized(Size.Fill, Size.Fill).Draw = draw,
    };

    private static readonly Rgba Dark = new(16, 20, 24), Light = new(246, 246, 242);

    // Two panels, dark and light, each drawn by panel(ctx, left, ink): the same marks on both grounds.
    private static void Panels(DrawContext ctx, Action<DrawContext, float, Rgba> panel)
    {
        float half = MathF.Floor(ctx.Rect.Width / 2);
        ctx.DrawRect(new RectF(0, 0, half, ctx.Rect.Height), 0, Paint.Filled(Dark));
        ctx.DrawRect(new RectF(half, 0, ctx.Rect.Width, ctx.Rect.Height), 0, Paint.Filled(Light));
        panel(ctx, 0, Rgba.White);
        panel(ctx, half, Rgba.Black);
    }

    // ── Text ─────────────────────────────────────────────────────────────────

    private static readonly float[] TextSizes = [8, 9, 10, 11, 12, 13, 14, 16, 20];

    // #112's sentence at 14 device px, then a pangram at each small size, a
    // secondary colour, bold, and colour glyphs.
    private static void Text(BibuiRuntime r)
    {
        var page = r.BeginParent(r.Column().Sized(Size.Fill, Size.Fill));
        page.Style = new Style { Padding = EdgeInsets.All(16f), BackgroundColor = UiColor.Background };
        r.Text("Inline fenced code keeps the caret visible while scrolling smoothly", FontSize.Px(14f / r.ScaleFactor));
        r.Gap(8f);
        foreach (float size in TextSizes)
            r.Text($"{size} px  The quick brown fox jumps over the lazy dog 0123456789 illl1|", FontSize.Px(size));
        r.Gap(8f);
        r.Text("Secondary: Hamburgefonstiv, rn m, cl d, vv w, ffi fl", FontSize.Px(12f), TextColor.Secondary);
        r.Text("Bold 11 px: Hamburgefonstiv 0123456789", FontSize.Px(11f), weight: FontWeight.Bold);
        r.Text("Italic 13 px: Hamburgefonstiv 0123456789", FontSize.Px(13f), weight: FontWeight.Italic);
        r.Text("Colour glyphs: \U0001F3A8 ✅ \U0001F680 \U0001F44D\U0001F3FD ❤️", FontSize.Px(16f));
        r.EndParent(page);
    }

    // ── 1 px borders and hairlines ───────────────────────────────────────────

    private static readonly float[] Fractions = [0f, 0.25f, 0.5f, 0.75f];

    // Per fraction of a device px, a column: a 1 px border, a hairline (stroke
    // width 0), a border of 1 logical px, a 1 px line across and down, and a
    // 1 px wide fill; then a fan of 1 px lines at many angles.
    private static void Hairlines(Box _, DrawContext ctx) => Panels(ctx, HairlinePanel);

    private static void HairlinePanel(DrawContext ctx, float left, Rgba ink)
    {
        float s = ctx.Scale;
        for (int i = 0; i < Fractions.Length; i++)
        {
            float f = Fractions[i], x = left + MathF.Round((16 + i * 84) * s) + f, w = 64 * s;
            float y = MathF.Round(16 * s) + f;
            ctx.DrawRect(new RectF(x, y, x + w, y + 40 * s), 0, Paint.Stroked(ink, 1f));
            y += MathF.Round(52 * s);
            ctx.DrawRect(new RectF(x, y, x + w, y + 40 * s), 0, new Paint { Stroke = ink, StrokeWidth = 0f });
            y += MathF.Round(52 * s);
            ctx.DrawRect(new RectF(x, y, x + w, y + 40 * s), 0, Paint.Stroked(ink, s));
            y += MathF.Round(52 * s);
            ctx.DrawLine(x, y, x + w, y, Paint.Stroked(ink, 1f));
            ctx.DrawLine(x, y + 8 * s, x, y + 48 * s, Paint.Stroked(ink, 1f));
            ctx.DrawRect(new RectF(x + 16 * s, y + 8 * s, x + 16 * s + 1, y + 48 * s), 0, Paint.Filled(ink));
            ctx.DrawRect(new RectF(x + 24 * s, y + 8 * s + 0.5f, x + w, y + 8 * s + 1.5f), 0, Paint.Filled(ink));
        }
        float cx = left + 180 * s, cy = 380 * s, radius = 110 * s;
        for (int k = 0; k <= 24; k++)
        {
            float a = MathF.PI * k / 24;
            ctx.DrawLine(cx, cy, cx + MathF.Cos(a) * radius, cy - MathF.Sin(a) * radius, Paint.Stroked(ink, 1f));
        }
    }

    // ── Corners ──────────────────────────────────────────────────────────────

    private static readonly float[] Radii = [0f, 1f, 2f, 2.5f, 4f, 6f, 12f, 24f, 999f];

    // Per radius (logical px): filled, stroked 1 device px, stroked 2 logical
    // px, and filled at half a device px off; then small boxes like checkboxes.
    private static void Corners(Box _, DrawContext ctx) => Panels(ctx, CornerPanel);

    private static void CornerPanel(DrawContext ctx, float left, Rgba ink)
    {
        float s = ctx.Scale;
        var accent = new Rgba(37, 99, 235);
        for (int i = 0; i < Radii.Length; i++)
        {
            float x = left + MathF.Round((12 + i * 38) * s), w = 30 * s, r = Radii[i] * s;
            float y = MathF.Round(16 * s);
            ctx.DrawRect(new RectF(x, y, x + w, y + 60 * s), r, Paint.Filled(accent));
            y += MathF.Round(72 * s);
            ctx.DrawRect(new RectF(x, y, x + w, y + 60 * s), r, Paint.Stroked(ink, 1f));
            y += MathF.Round(72 * s);
            ctx.DrawRect(new RectF(x, y, x + w, y + 60 * s), r, Paint.Stroked(ink, 2 * s));
            y += MathF.Round(72 * s) + 0.5f;
            ctx.DrawRect(new RectF(x + 0.5f, y, x + 0.5f + w, y + 60 * s), r, new Paint { Fill = accent, Stroke = ink, StrokeWidth = 1f });
        }
        for (int i = 0; i < 8; i++)
        {
            float x = left + MathF.Round((16 + i * 40) * s) + Fractions[i % 4], y = MathF.Round(320 * s) + Fractions[i / 2 % 4];
            ctx.DrawRect(new RectF(x, y, x + 16 * s, y + 16 * s), 4 * s, i % 2 == 0 ? Paint.Stroked(ink, s) : Paint.Filled(accent));
            ctx.DrawRect(new RectF(x, y + 32 * s, x + 36 * s, y + 52 * s), 10 * s, Paint.Filled(i % 2 == 0 ? accent : ink));
        }
        // A large rounded rect: the long, shallow curve.
        ctx.DrawRect(new RectF(left + 16 * s, 410 * s, left + 340 * s, 500 * s), 40 * s, new Paint { Fill = accent, Stroke = ink, StrokeWidth = 1f });
    }

    // ── Clips ────────────────────────────────────────────────────────────────

    // Nested clips at fractional edges, each level filling what it lets
    // through; a clip under a translation and a scale; a disjoint pair that
    // shows nothing; shapes and hairlines cut by a clip's edge.
    private static void Clips(Box _, DrawContext ctx)
    {
        float s = ctx.Scale;
        ctx.DrawRect(new RectF(0, 0, ctx.Rect.Width, ctx.Rect.Height), 0, Paint.Filled(Dark));

        // Three levels, each inside the last, at x + .25, .5, .75.
        float x = 20 * s, y = 20 * s;
        ctx.PushClip(new RectF(x + 0.25f, y + 0.25f, x + 300 * s + 0.25f, y + 220 * s + 0.25f));
        Stripes(ctx, new RectF(0, 0, 400 * s, 300 * s), new Rgba(60, 70, 90), new Rgba(90, 100, 130), 12 * s);
        ctx.PushClip(new RectF(x + 30 * s + 0.5f, y + 30 * s + 0.5f, x + 400 * s, y + 190 * s + 0.5f));
        ctx.DrawRect(new RectF(0, 0, 500 * s, 400 * s), 0, Paint.Filled(new Rgba(37, 99, 235, 200)));
        ctx.PushClip(new RectF(x + 60 * s + 0.75f, y + 60 * s + 0.75f, x + 240 * s + 0.75f, y + 160 * s + 0.75f));
        ctx.DrawRect(new RectF(x + 40 * s, y + 40 * s, x + 280 * s, y + 200 * s), 40 * s, Paint.Filled(new Rgba(250, 180, 40)));
        for (int k = 0; k < 20; k++) ctx.DrawLine(x, y + k * 12 * s, x + 320 * s, y + k * 12 * s + 80 * s, Paint.Stroked(Rgba.Black, 1f));
        ctx.PopClip();
        ctx.PopClip();
        ctx.PopClip();

        // A clip under a translation and a scale of 1.5.
        ctx.PushTransform(Matrix3x2.CreateScale(1.5f) * Matrix3x2.CreateTranslation(360 * s, 20 * s));
        ctx.PushClip(new RectF(10 * s + 0.5f, 10 * s, 200 * s, 130 * s + 0.5f));
        Stripes(ctx, new RectF(0, 0, 240 * s, 160 * s), new Rgba(40, 140, 90), new Rgba(20, 90, 60), 10 * s);
        ctx.DrawRect(new RectF(30 * s, 30 * s, 230 * s, 110 * s), 20 * s, new Paint { Fill = new Rgba(240, 240, 240), Stroke = Rgba.Black, StrokeWidth = 1f });
        ctx.PopClip();
        ctx.PopTransform();

        // Disjoint clips: nothing inside them is drawn.
        ctx.PushClip(new RectF(20 * s, 270 * s, 120 * s, 360 * s));
        ctx.PushClip(new RectF(140 * s, 270 * s, 240 * s, 360 * s));
        ctx.DrawRect(new RectF(0, 0, ctx.Rect.Width, ctx.Rect.Height), 0, Paint.Filled(new Rgba(255, 0, 0)));
        ctx.PopClip();
        ctx.PopClip();
        ctx.DrawRect(new RectF(20 * s, 270 * s, 240 * s, 360 * s), 0, Paint.Stroked(Rgba.White, 1f));

        // A circle and a stroked rounded rect cut by a clip's fractional edges.
        ctx.PushClip(new RectF(280 * s + 0.5f, 270 * s + 0.25f, 680 * s + 0.5f, 480 * s + 0.75f));
        var circle = ctx.ScratchPath();
        circle.AddArc(new RectF(230 * s, 220 * s, 430 * s, 420 * s), 0, 360);
        ctx.DrawPath(circle, Paint.Filled(new Rgba(200, 60, 120)));
        ctx.DrawRect(new RectF(500 * s, 240 * s, 720 * s, 520 * s), 30 * s, Paint.Stroked(Rgba.White, 3 * s));
        ctx.PopClip();
    }

    private static void Stripes(DrawContext ctx, RectF rect, Rgba a, Rgba b, float band)
    {
        ctx.DrawRect(rect, 0, Paint.Filled(a));
        for (float x = rect.Left; x < rect.Right; x += 2 * band)
            ctx.DrawRect(new RectF(x, rect.Top, MathF.Min(x + band, rect.Right), rect.Bottom), 0, Paint.Filled(b));
    }

    // ── Paths ────────────────────────────────────────────────────────────────

    private static readonly StrokeJoin[] Joins = [StrokeJoin.Miter, StrokeJoin.Round, StrokeJoin.Bevel];
    private static readonly StrokeCap[] Caps = [StrokeCap.Butt, StrokeCap.Round, StrokeCap.Square];

    // A zigzag in each join; a line in each cap over its centre line; dashes
    // on lines, a rect and a circle; curves at 1 px and wider; a star and a
    // ring (a hole by winding); a hairline curve; icon-sized shapes.
    private static void Paths(Box _, DrawContext ctx)
    {
        float s = ctx.Scale;
        ctx.DrawRect(new RectF(0, 0, ctx.Rect.Width, ctx.Rect.Height), 0, Paint.Filled(Light));
        var ink = new Rgba(30, 30, 40);
        var accent = new Rgba(37, 99, 235);

        for (int i = 0; i < Joins.Length; i++)
        {
            var zig = ctx.ScratchPath();
            float x = (20 + i * 120) * s, y = 30 * s;
            zig.MoveTo(x, y + 60 * s);
            zig.LineTo(x + 25 * s, y);
            zig.LineTo(x + 50 * s, y + 60 * s);
            zig.LineTo(x + 75 * s, y + 10 * s);
            zig.LineTo(x + 100 * s, y + 40 * s);
            ctx.DrawPath(zig, new Paint { Stroke = accent, StrokeWidth = 10 * s, Join = Joins[i] });
        }
        for (int i = 0; i < Caps.Length; i++)
        {
            float y = (120 + i * 24) * s;
            ctx.DrawLine(40 * s, y, 320 * s, y, new Paint { Stroke = accent, StrokeWidth = 12 * s, Cap = Caps[i] });
            ctx.DrawLine(40 * s, y, 320 * s, y, Paint.Stroked(Rgba.White, 1f));
        }

        // Dashes.
        for (int i = 0; i < 4; i++)
        {
            float y = (210 + i * 16) * s, width = (i + 1) * s;
            ctx.DrawLine(40 * s, y, 320 * s, y, new Paint { Stroke = ink, StrokeWidth = width, Dash = new DashPattern(6 * s, 4 * s, i * 2 * s), Cap = i == 3 ? StrokeCap.Round : StrokeCap.Butt });
        }
        ctx.DrawRect(new RectF(40 * s + 0.5f, 280 * s + 0.5f, 180 * s + 0.5f, 340 * s + 0.5f), 8 * s, new Paint { Stroke = ink, StrokeWidth = 1f, Dash = new DashPattern(4 * s, 3 * s) });
        var dashedCircle = ctx.ScratchPath();
        dashedCircle.AddArc(new RectF(200 * s, 270 * s, 290 * s, 360 * s), 0, 360);
        ctx.DrawPath(dashedCircle, new Paint { Stroke = accent, StrokeWidth = 3 * s, Dash = new DashPattern(10 * s, 6 * s) });

        // Curves.
        var curve = ctx.ScratchPath();
        curve.MoveTo(380 * s, 60 * s);
        curve.CubicTo(460 * s, -20 * s, 520 * s, 160 * s, 690 * s, 50 * s);
        ctx.DrawPath(curve, Paint.Stroked(ink, 1f));
        var wide = ctx.ScratchPath();
        wide.MoveTo(380 * s, 120 * s);
        wide.QuadTo(530 * s, 20 * s, 690 * s, 130 * s);
        ctx.DrawPath(wide, new Paint { Stroke = accent, StrokeWidth = 6 * s, Cap = StrokeCap.Round });
        var hair = ctx.ScratchPath();
        hair.MoveTo(380 * s, 170 * s);
        hair.CubicTo(450 * s, 120 * s, 600 * s, 230 * s, 690 * s, 160 * s);
        ctx.DrawPath(hair, new Paint { Stroke = ink, StrokeWidth = 0f });

        // A star (self-crossing) and a ring (two contours, opposite windings).
        var star = ctx.ScratchPath();
        float cx = 450 * s, cy = 300 * s, outer = 70 * s;
        for (int k = 0; k < 5; k++)
        {
            float a = -MathF.PI / 2 + k * 4 * MathF.PI / 5;
            if (k == 0) star.MoveTo(cx + MathF.Cos(a) * outer, cy + MathF.Sin(a) * outer);
            else star.LineTo(cx + MathF.Cos(a) * outer, cy + MathF.Sin(a) * outer);
        }
        star.Close();
        ctx.DrawPath(star, new Paint { Fill = new Rgba(250, 180, 40), Stroke = ink, StrokeWidth = 1.5f * s, Join = StrokeJoin.Round });
        var ring = ctx.ScratchPath();
        ring.AddArc(new RectF(540 * s, 230 * s, 680 * s, 370 * s), 0, 360);
        ring.AddArc(new RectF(580 * s, 270 * s, 640 * s, 330 * s), 0, -360);
        ctx.DrawPath(ring, Paint.Filled(new Rgba(200, 60, 120)));

        // Icon-sized: a check and a chevron at 16 logical px, 1.5 px strokes.
        for (int i = 0; i < 6; i++)
        {
            float x = (40 + i * 30) * s + Fractions[i % 4], y = 400 * s + Fractions[(i + 1) % 4];
            var check = ctx.ScratchPath();
            check.MoveTo(x + 3 * s, y + 8 * s);
            check.LineTo(x + 7 * s, y + 12 * s);
            check.LineTo(x + 13 * s, y + 4 * s);
            ctx.DrawPath(check, new Paint { Stroke = ink, StrokeWidth = 1.5f * s, Cap = StrokeCap.Round, Join = StrokeJoin.Round });
            var chevron = ctx.ScratchPath();
            chevron.MoveTo(x + 4 * s, y + 30 * s);
            chevron.LineTo(x + 8 * s, y + 34 * s);
            chevron.LineTo(x + 12 * s, y + 30 * s);
            ctx.DrawPath(chevron, new Paint { Stroke = accent, StrokeWidth = 1.5f * s, Cap = StrokeCap.Round, Join = StrokeJoin.Round });
        }
    }

    // ── Blur ─────────────────────────────────────────────────────────────────

    // Shadows of several blurs, a blurred path and bar, then a row striped by
    // a gradient of hard stops: a node's box shadow over it, and frosted panes
    // (backdrop blur), one flush with the window's right edge. A draw callback
    // paints after its box's children, so the stripes are the row's own
    // background, which is painted before them.
    private static void Blur(BibuiRuntime r)
    {
        var page = r.BeginParent(r.Column().Sized(Size.Fill, Size.Fill));
        page.Style = new Style { Padding = new EdgeInsets(24f, 0f, 24f, 24f), BackgroundColor = UiColor.Background };
        page.Draw = BlurCanvas;
        r.Gap(226f);
        var row = r.BeginParent(r.Row().Sized(Size.Fill, Size.Px(240f)));
        row.Style = new Style { Padding = new EdgeInsets(40f, 0f, 40f, 24f), BackgroundGradient = HardStripes };
        var card = r.Box().Sized(Size.Px(160f), Size.Px(120f));
        card.Style = new Style
        {
            BackgroundColor = UiColor.Surface, CornerRadius = 12f,
            Shadow = new BoxShadow { OffsetY = 8f, Blur = 24f, Color = "#00000066" },
        };
        r.Gap(40f);
        var frosted = r.Box().Sized(Size.Px(200f), Size.Px(160f));
        frosted.Style = new Style { BackdropBlur = 6f, BackgroundColor = "#FFFFFF55", CornerRadius = 10f };
        r.Spacer(Size.Fill);
        var edge = r.Box().Sized(Size.Px(160f), Size.Px(160f));
        edge.Style = new Style { BackdropBlur = 12f, BackgroundColor = "#00000033" };
        r.EndParent(row);
        r.EndParent(page);
    }

    // Twelve stripes, amber and blue, as a horizontal gradient of hard stops.
    private static readonly Gradient HardStripes = MakeStripes();

    private static Gradient MakeStripes()
    {
        var stops = new ColorStop[48];
        for (int i = 0; i < 24; i++)
        {
            UiColor c = i % 2 == 0 ? "#FAB428" : "#2563EB";
            stops[2 * i] = new ColorStop(i / 24f, c);
            stops[2 * i + 1] = new ColorStop((i + 1) / 24f, c);
        }
        return Gradient.Horizontal(stops);
    }

    private static void BlurCanvas(Box _, DrawContext ctx)
    {
        float s = ctx.Scale;
        ctx.DrawShadow(24, 24, 120, 80, 8, 0, 4, 2, 0, new Rgba(0, 0, 0, 120));
        ctx.DrawShadow(184, 24, 120, 80, 8, 0, 8, 12, 0, new Rgba(0, 0, 0, 120));
        ctx.DrawShadow(344, 24, 120, 80, 8, 0, 12, 32, 4, new Rgba(0, 0, 0, 140));
        ctx.DrawRect(ctx.Physical(24, 24, 120, 80), 8 * s, Paint.Filled(Rgba.White));
        ctx.DrawRect(ctx.Physical(184, 24, 120, 80), 8 * s, Paint.Filled(Rgba.White));
        ctx.DrawRect(ctx.Physical(344, 24, 120, 80), 8 * s, Paint.Filled(Rgba.White));
        var blob = ctx.ScratchPath();
        blob.AddArc(ctx.Physical(520, 30, 140, 100), 0, 360);
        ctx.DrawPath(blob, new Paint { Fill = new Rgba(37, 99, 235), Blur = 6 * s });
        ctx.DrawRect(ctx.Physical(24, 160, 640, 30), 4 * s, new Paint { Fill = new Rgba(200, 60, 120), Blur = 1.5f * s });
    }

    // ── Opacity ──────────────────────────────────────────────────────────────

    // A group at half opacity (its overlap no darker) beside the same shapes
    // each at half alpha; a group inside a group; scrims of black on white and
    // white on black at 25, 50 and 75 %, where the blending's space shows; a
    // greyscale colour matrix over colour.
    private static void Opacity(Box _, DrawContext ctx)
    {
        float s = ctx.Scale;
        Stripes(ctx, new RectF(0, 0, ctx.Rect.Width, ctx.Rect.Height), Light, new Rgba(220, 222, 228), 16 * s);
        var red = new Rgba(220, 40, 60);
        var blue = new Rgba(37, 99, 235);

        ctx.PushOpacity(0.5f);
        ctx.DrawRect(ctx.Physical(24, 24, 120, 90), 10 * s, Paint.Filled(red));
        ctx.DrawRect(ctx.Physical(84, 64, 120, 90), 10 * s, Paint.Filled(blue));
        ctx.PopOpacity();
        ctx.DrawRect(ctx.Physical(244, 24, 120, 90), 10 * s, Paint.Filled(red.WithAlpha(128)));
        ctx.DrawRect(ctx.Physical(304, 64, 120, 90), 10 * s, Paint.Filled(blue.WithAlpha(128)));

        ctx.PushOpacity(0.6f);
        ctx.DrawRect(ctx.Physical(464, 24, 220, 130), 12 * s, Paint.Filled(Rgba.Black));
        ctx.PushOpacity(0.5f);
        ctx.DrawRect(ctx.Physical(494, 54, 160, 70), 30 * s, Paint.Filled(new Rgba(250, 180, 40)));
        ctx.PopOpacity();
        ctx.PopOpacity();

        // Scrims: a band of black, white and colour, covered by 25/50/75 % of black and of white.
        float top = 190;
        ctx.DrawRect(ctx.Physical(24, top, 672, 150), 0, Paint.Filled(Rgba.White));
        ctx.DrawRect(ctx.Physical(24, top + 50, 672, 50), 0, Paint.Filled(Rgba.Black));
        ctx.DrawRect(ctx.Physical(24, top + 100, 672, 50), 0, Paint.Filled(blue));
        for (int i = 0; i < 3; i++)
        {
            byte a = (byte)(64 * (i + 1));
            ctx.DrawRect(ctx.Physical(24 + i * 112, top, 112, 150), 0, Paint.Filled(new Rgba(0, 0, 0, a)));
            ctx.DrawRect(ctx.Physical(360 + i * 112, top, 112, 150), 0, Paint.Filled(new Rgba(255, 255, 255, a)));
        }

        // Greyscale over colour.
        ReadOnlySpan<float> grey =
        [
            0.2126f, 0.7152f, 0.0722f, 0, 0,
            0.2126f, 0.7152f, 0.0722f, 0, 0,
            0.2126f, 0.7152f, 0.0722f, 0, 0,
            0, 0, 0, 1, 0,
        ];
        for (int pass = 0; pass < 2; pass++)
        {
            float x = 24 + pass * 340;
            if (pass == 1) ctx.PushColorMatrix(grey);
            for (int k = 0; k < 6; k++)
            {
                var c = new Rgba((byte)(40 * k + 30), (byte)(200 - 30 * k), (byte)(90 + 25 * k));
                ctx.DrawRect(ctx.Physical(x + k * 52, 370, 46, 120), 8 * s, Paint.Filled(c));
            }
            if (pass == 1) ctx.PopColorMatrix();
        }
    }

    // ── Gradients ────────────────────────────────────────────────────────────

    // Black to white and colour to colour, horizontal and vertical, several
    // stops, radial, a rounded one with a stroke, and a node's own background
    // gradient (the path an app's style takes).
    private static void Gradients(BibuiRuntime r)
    {
        var page = r.BeginParent(r.Column().Sized(Size.Fill, Size.Fill));
        page.Style = new Style { Padding = EdgeInsets.All(24f), BackgroundColor = UiColor.Background };
        page.Draw = GradientCanvas;
        r.Gap(380f);
        var row = r.BeginParent(r.Row().Sized(Size.Fill, Size.Px(90f)));
        var a = r.Box().Sized(Size.Px(320f), Size.Fill);
        a.Style = new Style { CornerRadius = 12f, BackgroundGradient = Gradient.Horizontal(new ColorStop(0f, "#7C3AED"), new ColorStop(0.5f, "#DB2777"), new ColorStop(1f, "#F59E0B")) };
        r.Gap(24f);
        var b = r.Box().Sized(Size.Px(320f), Size.Fill);
        b.Style = new Style { CornerRadius = 12f, BorderColor = "#FFFFFF", BackgroundGradient = Gradient.Radial((0.3f, 0.3f), (1.2f, 1f), new ColorStop(0f, "#FDE68A"), new ColorStop(1f, "#1E3A8A")) };
        r.EndParent(row);
        r.EndParent(page);
    }

    private static void GradientCanvas(Box _, DrawContext ctx)
    {
        float s = ctx.Scale;
        Rgba[] blackWhite = [Rgba.Black, Rgba.White];
        Rgba[] redBlue = [new Rgba(255, 0, 0), new Rgba(0, 0, 255)];
        Rgba[] greenMagenta = [new Rgba(0, 255, 0), new Rgba(255, 0, 255)];
        Rgba[] rainbow = [new Rgba(255, 0, 0), new Rgba(255, 255, 0), new Rgba(0, 255, 0), new Rgba(0, 255, 255), new Rgba(0, 0, 255)];
        float[] two = [0f, 1f];
        float[] five = [0f, 0.2f, 0.5f, 0.8f, 1f];
        var rows = new (Rgba[] Colors, float[] Stops)[] { (blackWhite, two), (redBlue, two), (greenMagenta, two), (rainbow, five) };
        for (int i = 0; i < rows.Length; i++)
        {
            var rect = ctx.Physical(24, 24 + i * 44, 440, 36);
            var shader = RasterShader.Linear(new Vector2(rect.Left, 0), new Vector2(rect.Right, 0), rows[i].Colors, rows[i].Stops);
            ctx.DrawRect(rect, 0, new Paint { Shader = shader });
        }
        var vertical = ctx.Physical(488, 24, 80, 168);
        ctx.DrawRect(vertical, 0, new Paint { Shader = RasterShader.Linear(new Vector2(0, vertical.Top), new Vector2(0, vertical.Bottom), blackWhite, two) });
        var radial = ctx.Physical(588, 24, 108, 168);
        ctx.DrawRect(radial, 16 * s, new Paint { Shader = RasterShader.Radial(new Vector2((radial.Left + radial.Right) / 2, (radial.Top + radial.Bottom) / 2), 84 * s, [Rgba.White, new Rgba(37, 99, 235), Rgba.Black], [0f, 0.6f, 1f]) });
        ctx.DrawRRectGradient(24, 220, 672, 120, 24, [(0f, "#0EA5E9"), (1f, "#22C55E")], (0f, 0f), (1f, 1f), Rgba.White, 1f);
        ctx.DrawRRectGradient(48, 244, 200, 72, 36, [(0f, "#000000"), (1f, "#00000000")], (0f, 0.5f), (1f, 0.5f));
    }
}

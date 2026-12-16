using System.Numerics;
using Bibui.Core;
using Bibui.Core.Draw;
using Bibui.Core.Imaging;
using Bibui.Core.Runtime;
using Bibui.Core.TextEdit;
using Bibui.Stdlib;

namespace ComponentGallery;

/// <summary>
/// A drop is a paste: one box claims <see cref="InteractionKinds.Paste"/>, and
/// takes a PNG file dragged onto it from another app, or copied and pasted with
/// Ctrl+V while it has focus. Dragged over with a list of files it lights up;
/// with anything else it turns red and shakes. On the Silk window only the drop
/// arrives (GLFW reports no drag before it); run with <c>-p:App=Wayland</c> to
/// see the drag.
/// </summary>
internal static class DemoDrop
{
    private static TextureHandle s_picture;
    private static float s_aspect = 1f;   // the picture's width over its height
    private static float s_jiggle;        // seconds of shake left
    private static bool s_refused;        // last frame's: dragged over with what it can't take

    internal static void Build(BibuiRuntime runtime)
    {
        var box = runtime.BoxFromId("drop-target",
            InteractionKinds.LeftPress | InteractionKinds.Keyboard | InteractionKinds.Paste);
        var i = runtime.InteractionsFor(box);

        // While dragged over: a list of files may hold a PNG; anything else cannot.
        bool over = i.Hovering && runtime.Dragging;
        var types = runtime.OS.GetDropTypes is { } get ? get() : default;
        bool files = types.Contains("text/uri-list");
        if (over && !files && !s_refused) s_jiggle = 0.4f;
        s_refused = over && !files;

        if (i.Pasted.Source != DataSource.None)
        {
            // Naively, on the UI thread: the first PNG named, as a URI or a copied path.
            string data = i.Pasted.PasteData ?? "";
            var paths = UriList.PathsFromText(data);
            paths.Add(data.Trim());
            string? png = paths.Find(p =>
                p.EndsWith(".png", StringComparison.OrdinalIgnoreCase) && File.Exists(p));
            s_jiggle = 0.4f;   // unless it loads
            if (png is not null)
            {
                try
                {
                    var image = Png.DecodeFile(png);
                    Release(s_picture);
                    s_picture = Create(image);
                    (s_aspect, s_jiggle) = ((float)image.Width / Math.Max(1, image.Height), 0f);
                }
                catch (Exception e) when (e is IOException or PngException) { }
            }
        }

        box.Sized(Size.Fill, Size.Px(320f));
        box.Style.CornerRadius = 16f;
        box.Style.BorderWidth = 3f;
        box.Style.BorderColor = s_refused || s_jiggle > 0f ? UiColor.Destructive
            : over || i.Focused ? UiColor.Accent : UiColor.Border;
        box.Style.BackgroundColor = over && files ? UiColor.SurfaceRaised : UiColor.Surface;
        box.Style.Translate = new Vector2(MathF.Sin(s_jiggle * 70f) * 20f * s_jiggle, 0f);
        s_jiggle = Math.Max(0f, s_jiggle - runtime.Dt);
        if (s_jiggle > 0f) runtime.RequestFrame();

        var (shown, aspect) = (s_picture, s_aspect);
        box.Draw = (_, ctx) =>
        {
            if (shown.IsNone) return;
            // Fit inside the box, keeping the picture's shape.
            var r = ctx.Rect;
            float w = Math.Min(r.Width, r.Height * aspect) * 0.9f, h = w / aspect;
            ctx.DrawTexture(shown, RectF.FromXywh(r.MidX - w / 2f, r.MidY - h / 2f, w, h),
                new Paint { Fill = Rgba.Black });
        };
        runtime.BeginParent(box);
        runtime.BeginCenterXY();
        if (s_picture.IsNone)
            runtime.Text("Drop a PNG here, or click and press Ctrl+V", textColor: TextColor.Secondary);
        runtime.EndCenterXY();
        runtime.EndParent(box);
    }

    // On the renderer the gallery draws with, as the texture page makes its own.
    private static TextureHandle Create(RgbaImage image)
    {
        var (f, k, w, h) = (TextureFormat.RGBA8, TextureKind.Static, image.Width, image.Height);
        return DemoTexture.SkiaGl?.CreateTexture(f, k, w, h, image.Pixels, image.Stride)
            ?? DemoTexture.SkiaCpu?.CreateTexture(f, k, w, h, image.Pixels, image.Stride)
            ?? DemoTexture.Managed?.CreateTexture(f, k, w, h, image.Pixels, image.Stride)
            ?? DemoTexture.Gl?.CreateTexture(f, k, w, h, image.Pixels, image.Stride) ?? default;
    }

    private static void Release(TextureHandle texture)
    {
        if (texture.IsNone) return;
        DemoTexture.SkiaGl?.ReleaseTexture(texture);
        DemoTexture.SkiaCpu?.ReleaseTexture(texture);
        DemoTexture.Managed?.ReleaseTexture(texture);
        DemoTexture.Gl?.ReleaseTexture(texture);
    }
}

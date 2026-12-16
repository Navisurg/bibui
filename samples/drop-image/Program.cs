// One box that takes a paste: drag a PNG file onto it, or copy one and press
// Ctrl+V with the box focused, and it shows the picture. A drop and a paste
// are the same claim, InteractionKinds.Paste.
//
//   dotnet run --project samples/drop-image -p:App=Wayland   # lights up while dragged over
//   dotnet run --project samples/drop-image                  # GLFW: only the drop
//   dotnet run --project samples/drop-image -- --first-frame # one frame headless (CI)

using System.Numerics;
using Bibui.App;
using Bibui.Core;
using Bibui.Core.Draw;
using Bibui.Core.Imaging;
using Bibui.Core.Runtime;
using Bibui.Core.Runtime.Platform;
using Bibui.Core.TextEdit;
using Bibui.Raster.Skia;

var runtime = BibuiRuntime.Create();
TextureHandle picture = default;
float aspect = 1f;      // the picture's width over its height
float jiggle = 0f;      // seconds of shake left
bool refused = false;   // last frame's: dragged over with something it can't take

if (args.Contains("--first-frame"))
{
    using var cpu = new SkiaCpuRenderer();
    runtime.BeginBuild(new WindowFrame(480, 360, 1f, 60f));
    Build(null);
    runtime.EndBuild();
    FramePixels.Bgra(runtime, cpu.Draw, out _, out _);
    return;
}

using var app = BibuiApp.Open(runtime, new("Drop a PNG", 480, 360));
app.Frame = Frame;
while (app.WaitForFrame()) Frame();

void Frame()
{
    runtime.BeginBuild(app.Window.Frame, app.Events);
    Build(app);
    runtime.EndBuild();
    app.Present();
}

void Build(BibuiApp? app)
{
    var page = runtime.BeginParent(runtime.Column().Sized(Size.Fill, Size.Fill));
    page.Style = new Style { Padding = EdgeInsets.All(24f), BackgroundColor = UiColor.Background };
    var box = runtime.BoxFromId("target",
        InteractionKinds.LeftPress | InteractionKinds.Keyboard | InteractionKinds.Paste);
    var i = runtime.InteractionsFor(box);

    // While dragged over: a list of files may hold a PNG; anything else cannot.
    bool over = i.Hovering && runtime.Dragging;
    var types = runtime.OS.GetDropTypes is { } get ? get() : default;
    bool files = types.Contains("text/uri-list");
    if (over && !files && !refused) jiggle = 0.4f;
    refused = over && !files;

    if (i.Pasted.Source != DataSource.None)
    {
        // Naively, on the UI thread: the first PNG named, as a URI or a copied path.
        string data = i.Pasted.PasteData ?? "";
        var paths = UriList.PathsFromText(data);
        paths.Add(data.Trim());
        string? png = paths.Find(p =>
            p.EndsWith(".png", StringComparison.OrdinalIgnoreCase) && File.Exists(p));
        jiggle = 0.4f;   // unless it loads
        if (png is not null && app is not null)
        {
            try
            {
                var image = Png.DecodeFile(png);
                if (!picture.IsNone) app.Renderer.ReleaseTexture(picture);
                picture = app.Renderer.CreateTexture(TextureFormat.RGBA8, TextureKind.Static,
                    image.Width, image.Height, image.Pixels, image.Stride);
                (aspect, jiggle) = ((float)image.Width / Math.Max(1, image.Height), 0f);
            }
            catch (Exception e) when (e is IOException or PngException) { }
        }
    }

    box.Sized(Size.Fill, Size.Fill);
    box.Style.CornerRadius = 16f;
    box.Style.BorderWidth = 3f;
    box.Style.BorderColor = refused || jiggle > 0f ? UiColor.Destructive
        : over || i.Focused ? UiColor.Accent : UiColor.Border;
    box.Style.BackgroundColor = over && files ? UiColor.SurfaceRaised : UiColor.Surface;
    box.Style.Translate = new Vector2(MathF.Sin(jiggle * 70f) * 20f * jiggle, 0f);
    jiggle = Math.Max(0f, jiggle - runtime.Dt);
    if (jiggle > 0f) runtime.RequestFrame();

    var shown = picture;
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
    if (picture.IsNone)
        runtime.Text("Drop a PNG here, or click and press Ctrl+V", textColor: TextColor.Secondary);
    runtime.EndCenterXY();
    runtime.EndParent(box);
    runtime.EndParent(page);
}

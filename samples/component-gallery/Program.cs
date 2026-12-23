// The managed renderer is named here on purpose: the gallery still offers the managed renderer, obsolete (#164), while it exists.
#pragma warning disable CS0618
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Bibui.Agent;
using Bibui.App;
using Bibui.Core;
using Bibui.Core.Runtime;
using Bibui.Core.TextEdit;
using ComponentGallery;
using static ComponentGallery.GalleryShell;
using Bibui.Core.Draw;
using Bibui.Raster.Skia;
using Bibui.Core.Runtime.Platform;
using Bibui.Models;
using Bibui.Raster.Managed.Backend;
using Bibui.Socket;
using Bibui.Text;

// ── Component Gallery ─────────────────────────────────────────────────────────
// A page for each of bibui's components, and for the patterns an application
// composes from them. The sidebar lists the pages by group; the panel to its
// right shows the chosen one, working: every demo is built from runtime pieces
// the way an application builds it.
// The window is resizable: the sidebar narrows, then folds behind a menu
// bar (ShellLayout), and the page scrolls.
//
// Usage (GalleryOptions.Usage has the whole list):
//   dotnet run             → opens interactive window (Silk + Skia on the GPU)
//   dotnet run -p:App=Wayland
//                          → on another Bibui.App package: here raw Wayland and the
//                            GL renderer (samples/BibuiApp.props lists them)
//   dotnet run -- reference → renders every page, and its open state, to reference/
//   dotnet run -- check    → lays every page out at several window sizes and
//                            reports anything cut, spilling, or off the window
//   dotnet run -- --accent "#E11D48" --mode light
//                          → the same gallery in a theme generated from one seed
//   dotnet run -- --first-frame
//                          → renders the first frame headless and exits (CI's start-up check)

if (GalleryOptions.Parse(args, out string? error) is not { } options)
{
    Console.Error.WriteLine(error);
    Console.Error.WriteLine();
    Console.Error.WriteLine(GalleryOptions.Usage);
    Environment.Exit(2);
    return;
}
if (options.Help)
{
    Console.WriteLine(GalleryOptions.Usage);
    return;
}

// The size the window opens at, in logical px. Only that: the window is
// resizable, and the shell lays itself out for whatever size it is given
// (ShellLayout).
const int StartWidth = 1100, StartHeight = 820;

if (options.Reference)
{
    WriteReferences(options);
    return;
}

if (options.Check)
{
    Environment.Exit(CheckLayouts(options));
    return;
}

var runtime = BibuiRuntime.Create();
runtime.SetTheme(options.Theme());
HotReloadListener.Register(runtime.RequestFrame);
var gallery = new Gallery { State = InitialState() };

// CI's start-up check: one frame headless, then exit; a throw fails it.
if (options.FirstFrame)
{
    using var cpu = new SkiaCpuRenderer();
    DemoTexture.SkiaCpu = cpu;
    runtime.BeginBuild(new WindowFrame(StartWidth, StartHeight, 1f, 60f));
    BuildGallery(runtime, gallery);
    runtime.EndBuild();
    FramePixels.Bgra(runtime, cpu.Draw, out _, out _);
    return;
}

// The window and renderer of the Bibui.App package the gallery was built with.
using var app = BibuiApp.Open(runtime, new("Component Gallery", StartWidth, StartHeight), new BibuiAppOptions
{
    AppId = "bibui-component-gallery",
    MinWidth = ShellLayout.MinWidth,
    MinHeight = ShellLayout.MinHeight,
});
// The texture page's textures, on the renderer that draws them.
object renderer = app.Renderer;
(DemoTexture.SkiaGl, DemoTexture.SkiaCpu, DemoTexture.Managed, DemoTexture.Gl) =
    (renderer as SkiaGlRenderer, renderer as SkiaCpuRenderer, renderer as ManagedRenderer, renderer as Bibui.Gl.GlRenderer);

// A socket, off unless asked for: BIBUI_SOCKET=1 (test_all_pages.sh says how). Its model
// listens to the agent's commands and the gallery's one: a screenshot, the frame the window
// shows, copied out between Draw and Present, so it holds what the window's renderer drew,
// textures too. The agent is drawn over the gallery while one is connected, unless
// BIBUI_AGENT_CURSOR=off.
using var socket = Environment.GetEnvironmentVariable("BIBUI_SOCKET") == "1" ? AppSocket.Open("component-gallery", runtime.RequestFrame) : null;
if (socket is not null) Console.Error.WriteLine($"Socket: {socket.Path}");
var agent = new StrongBox<AgentCursor>(AgentCursor.Start("Agent", UiColor.Hex("#3B82F6")));
bool drawAgent = Environment.GetEnvironmentVariable("BIBUI_AGENT_CURSOR") != "off";
var model = new Model<Context>(wake: runtime.RequestFrame);
model.Listen(AgentCmdOps.All, Agent.ApplyFor<Context>(runtime, app.Window.Events, agent));
// A screenshot asked for: Asked until the frame drawn next is read (Frame, below), Taken after, with why
// when it was not written; its command, held by Again meanwhile, is answered then.
var shot = (State: Shot.None, Path: "", Why: "");
model.Listen(GalleryCmdOps.All, (Model<Context> _, Cmd cmd, in Context _, Pushes<Context> push) =>
{
    if (cmd is not GalleryCmd.Screenshot asked) return;
    if (shot.State == Shot.None) shot = (Shot.Asked, asked.Path, "");
    if (shot.State == Shot.Asked)
    {
        push.Again();
        return;
    }
    if (shot.Why.Length > 0) push.Refuse(shot.Why);
    shot = (Shot.None, "", "");
});

// Undo in the fields that edit: 16 blocks of 64 KB, 1 MB of history each.
// The fields release it when they lose focus; the gallery when it closes.
TextEditState[] undoable = [.. DemoInputs.EditableStates(), DemoStyledTextField.State.Edit];
foreach (var edit in undoable) (edit.UndoMaxBlocks, edit.UndoBlockSize) = (16, 64 * 1024);
app.Frame = Frame;
while (app.WaitForFrame())
{
    if (socket is not null)
        while (socket.TryPull(out var line)) model.PushCmdString(line, socket.Answer);
    model.Run();
    Frame();
}
foreach (var edit in undoable) TextEditState.ClearUndo(edit);

void Frame()
{
    runtime.BeginBuild(app.Window.Frame, app.Events);
    BuildGallery(runtime, gallery);
    // The agent's cursor, last in the frame so it is over everything.
    if (socket is not null && drawAgent)
    {
        agent.Value.Connected = socket.HasClient;
        AgentCursorUi.Build(runtime, agent.Value, size: 1.5f);
    }
    runtime.EndBuild();

    // Drawn, then read for a screenshot asked for, then shown.
    app.Draw();
    if (shot.State == Shot.Asked)
    {
        var (w, h) = (runtime.Window.Width, runtime.Window.Height);
        var pixels = GC.AllocateArray<byte>(Math.Max(1, w * h * 4), pinned: true);
        var into = new RasterPixels(System.Runtime.InteropServices.Marshal.UnsafeAddrOfPinnedArrayElement(pixels, 0), w, h, w * 4);
        string why = "";
        try
        {
            if (app.ReadPixels(into)) File.WriteAllBytes(shot.Path, FramePixels.Png(pixels, w, h, runtime.ScaleFactor));
            else why = "The window changed size as the screenshot was taken: ask again.";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { why = $"The screenshot was not written: {e.Message}"; }
        shot = (Shot.Taken, shot.Path, why);
    }
    app.Present();
}

// ── Reference pictures ────────────────────────────────────────────────────────
// Every page as the window shows it, rendered headlessly — and, where the page
// has an open state, opened too — to reference/: what the rebuilt gallery is
// compared with.

static void WriteReferences(GalleryOptions options)
{
    // A generated theme's pictures go beside the checked-in ones, not over them.
    var outDir = Path.GetFullPath(options.OutDir ?? Path.Combine(AppContext.BaseDirectory, "..", "..", "..",
        options.Accent is null ? "reference" : "reference-seed"));
    var theme = options.Theme();
    var sizes = options.Sizes.Count > 0 ? options.Sizes : [(StartWidth, StartHeight)];
    using var skia = new SkiaCpuRenderer();
    DemoTexture.SkiaCpu = skia;   // the texture page's textures, on the renderer that draws it
    foreach (var (width, height) in sizes)
    {
        // One size writes straight into the directory; several, a folder each.
        var dir = sizes.Count == 1 ? outDir : Path.Combine(outDir, $"{width}x{height}");
        Directory.CreateDirectory(dir);
        foreach (var (name, state, dropDown) in Pages())
            WriteReference(dir, name, state, dropDown, theme, new WindowFrame(width, height, 1f, 60f), skia);
    }
    Console.WriteLine($"Done — references in {outDir}");
}

// A page that cannot be rendered — a layout ring, say — leaves what it threw
// instead of a picture, and the rest go on.
static void WriteReference(string outDir, string name, GalleryState state, string? dropDown,
    Bibui.Core.Theming.ThemeTokens theme, WindowFrame window, SkiaCpuRenderer skia)
{
    var runtime = BibuiRuntime.Create();
    runtime.SetTheme(theme);
    if (dropDown is not null) runtime.OpenDropDown(dropDown);
    try
    {
        File.WriteAllBytes(Path.Combine(outDir, $"{name}.png"), RenderSettled(runtime, new Gallery { State = state }, skia, window, out _));
        Console.WriteLine($"  wrote {name}.png");
    }
    catch (Exception e)
    {
        File.WriteAllText(Path.Combine(outDir, $"{name}.error.txt"), $"{e.GetType().Name}: {e.Message}\n");
        Console.WriteLine($"  {name}: {e.GetType().Name}: {e.Message}");
    }
}

// Three frames on the window: laid out, and wrapped at that width; the last drawn
// with Skia. Its root is the gallery's box, as the last frame laid it out.
static byte[] RenderSettled(BibuiRuntime runtime, Gallery gallery, SkiaCpuRenderer skia, WindowFrame window, out Box root)
{
    root = null!;
    for (int i = 0; i < 3; i++)
    {
        runtime.BeginBuild(window);
        root = BuildGallery(runtime, gallery);
        runtime.EndBuild();
    }
    return FramePixels.Png(runtime, skia.Draw);
}

// ── Layout check ──────────────────────────────────────────────────────────────
// Every page at every size, headless: what is cut, spills out of its box, or is
// off the surface (LayoutCheck). The exit code is the number of pages at fault,
// capped at 1.

static int CheckLayouts(GalleryOptions options)
{
    var sizes = options.Sizes.Count > 0
        ? options.Sizes
        : [(ShellLayout.MinWidth, ShellLayout.MinHeight), (840, 600), (900, 700), (1100, 820), (1600, 1000)];
    int pages = 0, faulty = 0;
    using var skia = new SkiaCpuRenderer();
    DemoTexture.SkiaCpu = skia;   // the texture page's textures, on the renderer that draws it
    foreach (var (width, height) in sizes)
    {
        string? dir = options.OutDir is { } o ? Path.Combine(Path.GetFullPath(o), $"{width}x{height}") : null;
        if (dir is not null) Directory.CreateDirectory(dir);
        // And the sidebar on its own, as the menu shows it in a narrow window.
        var menu = ("menu-open", InitialState() with { MenuOpen = true }, (string?)null);
        foreach (var (name, state, dropDown) in Pages().Append(menu))
        {
            pages++;
            var runtime = BibuiRuntime.Create();
            runtime.SetTheme(options.Theme());
            if (dropDown is not null) runtime.OpenDropDown(dropDown);
            List<LayoutCheck.Fault> faults;
            try
            {
                byte[] png = RenderSettled(runtime, new Gallery { State = state }, skia, new WindowFrame(width, height, 1f, 60f), out var root);
                if (dir is not null) File.WriteAllBytes(Path.Combine(dir, $"{name}.png"), png);
                faults = LayoutCheck.Check(runtime, root, width, height);
            }
            catch (Exception e)
            {
                faults = [new("throws", name, $"{e.GetType().Name}: {e.Message}")];
            }
            if (faults.Count == 0) continue;
            faulty++;
            Console.WriteLine($"{width}x{height} {name}: {faults.Count} fault(s)");
            foreach (var f in faults.Take(8)) Console.WriteLine($"    {f}");
        }
    }
    Console.WriteLine($"{pages - faulty}/{pages} pages laid out whole at {string.Join(", ", sizes.Select(s => $"{s.Width}x{s.Height}"))}");
    return faulty == 0 ? 0 : 1;
}

// Where a screenshot asked for is: none, asked and not yet read, read (written, or why not).
enum Shot { None, Asked, Taken }

/// <summary>The gallery's own commands, beside the agent's.</summary>
[CommandSet]
public abstract partial record GalleryCmd
{
    [ReadsOnly, Description("Writes the frame the window shows as a PNG: it changes no model.")]
    public sealed record Screenshot([Description("The file to write: absolute, or from the folder the gallery was started in.")] string Path) : GalleryCmd;
}

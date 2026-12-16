using Bibui.Core.Runtime;
using Bibui.Core.Runtime.Platform;
using Bibui.Text;

namespace Bibui.App;

/// <summary>
/// What a <see cref="BibuiApp"/> is opened with, beyond its window. The same in
/// every Bibui.App package.
/// </summary>
public sealed record BibuiAppOptions
{
    /// <summary>
    /// Starts the test server. It also starts when the environment variable
    /// <c>BIBUI_TEST_SERVER=1</c> is set; otherwise it is off.
    /// </summary>
    public bool TestServer { get; init; }

    /// <summary>The port the test server listens on, on 127.0.0.1.</summary>
    public int TestServerPort { get; init; } = BibuiTestServer.DefaultPort;

    /// <summary>The application id a Wayland compositor groups and themes the window by; the Silk window has none.</summary>
    public string AppId { get; init; } = "bibui";

    /// <summary>The smallest logical width a Wayland compositor may give the window; the Silk window has none.</summary>
    public int MinWidth { get; init; } = 240;

    /// <summary>The smallest logical height a Wayland compositor may give the window; the Silk window has none.</summary>
    public int MinHeight { get; init; } = 160;
}

/// <summary>
/// A window and a renderer for a <see cref="BibuiRuntime"/>, and what its loop
/// calls. Each Bibui.App package is one combination of window and renderer,
/// with this same type and the same calls, so changing the package changes how
/// the app is drawn and nothing in its code. The app owns the loop; its frame
/// builds and presents, and the window calls it too (during a resize):
/// <code>
/// using var app = BibuiApp.Open(runtime, new("App", 800, 600));
/// app.Frame = Frame;
/// while (app.WaitForFrame()) Frame();
///
/// void Frame()
/// {
///     runtime.BeginBuild(app.Window.Frame, app.Events);
///     Build();
///     runtime.EndBuild();
///     app.Present();
/// }
/// </code>
/// The parts it is made of (the window, the renderer) are packages of their
/// own, for an app that writes the loop itself.
/// </summary>
public sealed partial class BibuiApp : IDisposable
{
    /// <summary>The runtime this app draws.</summary>
    public readonly BibuiRuntime Runtime;

    /// <summary>The window. Its own module calls take it.</summary>
    public readonly AppWindow Window;

    /// <summary>
    /// The renderer, bound to the window. What textures are made on
    /// (<c>CreateTexture</c>, <c>UpdateTexture</c>, <c>ReleaseTexture</c>, the same
    /// calls in every renderer).
    /// </summary>
#pragma warning disable CS0618 // AppRenderer is the obsolete managed renderer in the managed app packages (#164), named while they use it
    public readonly AppRenderer Renderer;
#pragma warning restore CS0618

    /// <summary>The test server, when it was started (<see cref="BibuiAppOptions.TestServer"/>); null otherwise.</summary>
    public readonly BibuiTestServer? TestServer;

    /// <summary>
    /// This frame's input, for <c>runtime.BeginBuild</c>: the window's events, or,
    /// while a test-server command runs, the server's. Set by <see cref="WaitForFrame"/>.
    /// </summary>
    public List<WindowEvent> Events { get; private set; } = [];

    /// <summary>
    /// The app's frame, the loop's body: the window calls it when it must be
    /// drawn without input asking (a resize, which on Windows and macOS holds
    /// the loop). It builds and presents (<see cref="Present"/>), and does not wait
    /// (<see cref="WaitForFrame"/>). Without one, the window asks the loop for a
    /// frame instead, drawn once the loop runs again.
    /// </summary>
    public Action? Frame
    {
        get => _frame;
        set
        {
            _frame = value;
            Window.OnRefresh = value ?? Runtime.RequestFrame;
        }
    }
    private Action? _frame;

    private BibuiApp(BibuiRuntime runtime, AppWindow window, BibuiAppOptions options)
    {
        Runtime = runtime;
        Window = window;
        Renderer = MakeRenderer();
        if (options.TestServer || BibuiTestServer.IsEnabled) TestServer = StartTestServer(runtime, options.TestServerPort);
        Window.OnRefresh = runtime.RequestFrame;
    }

    /// <summary>Opens the window and makes the renderer on it.</summary>
    public static BibuiApp Open(BibuiRuntime runtime, PlatformWindowOptions window, BibuiAppOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        options ??= new BibuiAppOptions();
        // Before the first frame: what of text is the system's (its colour emoji font).
        SetUpText(runtime.Fonts);
        return new BibuiApp(runtime, OpenWindow(runtime, window, options), options);
    }

    /// <summary>
    /// Waits until there is a frame to draw, and returns true; false once the
    /// window is closing. Input, or a frame requested from outside a build (a
    /// client, a worker, the window), is drawn at once, whether or not the
    /// window is shown. A frame the build requested (an animation's next) is
    /// drawn once the window has shown the last one: on Wayland its frame
    /// callback ends the wait. With nothing to draw it waits on the OS and uses
    /// nothing. The frame's input is then in <see cref="Events"/>, and one owed
    /// frame is taken.
    /// </summary>
    public bool WaitForFrame()
    {
        while (!Window.IsClosing)
        {
            Window.GetEvents(wait: !HasFrame());
            if (Window.IsClosing) break;
            // Awake is not the same as having something to draw: a focus change, a
            // wake with nothing owed, or a frame of the build's own while the last
            // is unshown draws nothing, and waits again.
            if (!HasFrame()) continue;
            Events = TestServer?.Step(Window.Events) ?? Window.Events;
            // Taken before the frame is built, so what the build asks for is still owed after it.
            Runtime.ConsumeFrame();
            return true;
        }
        return false;
    }

    // Whether WaitForFrame draws now, from what the runtime and the window say.
    private bool HasFrame() => BuildsFor(Window.Events.Count > 0 || Runtime.RequestedFromOutside,
        Runtime.FramesRequested > 0, FrameWaits());

    /// <summary>
    /// Whether the loop builds a frame: for a reason from outside (input, a
    /// request from outside a build) always, so a hidden window answers; for a
    /// request of the build's own only when no frame waits to be shown, so a
    /// hidden window's animation stops and a shown one keeps the display's pace.
    /// </summary>
    internal static bool BuildsFor(bool outsideReason, bool insideReason, bool frameWaits) =>
        outsideReason || insideReason && !frameWaits;

    // The server, with screenshots drawn as this combination can draw into memory.
    private BibuiTestServer StartTestServer(BibuiRuntime runtime, int port)
    {
        var output = Environment.GetEnvironmentVariable(BibuiTestServer.OutputVariable);
        if (string.IsNullOrWhiteSpace(output)) output = Path.Combine(Directory.GetCurrentDirectory(), "bibui-test-output");
        var server = new BibuiTestServer(runtime, output, port, draw: ScreenshotDraw());
        server.Start();
        Console.Error.WriteLine($"[BibuiTestServer] listening on 127.0.0.1:{port}; token in {server.TokenFile}; output in {server.OutputDirectory}");
        return server;
    }

    /// <summary>Stops the test server, then frees the renderer, then the window: GPU resources before the context they live on.</summary>
    public void Dispose()
    {
        TestServer?.Dispose();
        DisposeRenderer();
        Window.Dispose();
    }

    // What each combination says: how its platform sets up the text layer, how
    // its window opens, its renderer is made and a frame is drawn into it,
    // whether a frame drawn waits to be shown, and what draws a test-server
    // screenshot.
    private static partial void SetUpText(Fonts fonts);
    private static partial AppWindow OpenWindow(BibuiRuntime runtime, PlatformWindowOptions window, BibuiAppOptions options);
#pragma warning disable CS0618 // AppRenderer is the obsolete managed renderer in the managed app packages (#164), named while they use it
    private partial AppRenderer MakeRenderer();
#pragma warning restore CS0618
    /// <summary>Draws the runtime's <c>DrawList</c> into the window, which shows it when it can: the end of the app's frame.</summary>
    public partial void Present();
    private partial bool FrameWaits();
    private partial Bibui.Core.Draw.DrawToPixels ScreenshotDraw();
    private partial void DisposeRenderer();
}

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
    /// drawn and the loop cannot (a resize, which on Windows and macOS holds the
    /// loop). It builds and presents (<see cref="Present"/>), and does not wait
    /// (<see cref="WaitForFrame"/>). Without one, the window asks the loop for a
    /// frame instead, drawn once the loop runs again. A window that paces its
    /// own frames (<c>PacesFrames</c>, Wayland) never holds the loop, so it is
    /// never handed the frame: it always asks the loop, which draws once the
    /// window is ready.
    /// </summary>
    public Action? Frame
    {
        get => _frame;
        set
        {
            _frame = value;
            Window.OnRefresh = Window.PacesFrames ? Runtime.RequestFrame : value ?? Runtime.RequestFrame;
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
    /// window is closing. With nothing owed and no input it waits on the OS and
    /// uses nothing. With a frame owed (<c>runtime.RequestFrame</c>) it sleeps
    /// until it is due, at the window's refresh rate, and takes the input that
    /// came meanwhile. The frame's input is then in <see cref="Events"/>, and one
    /// owed frame is taken. On a window that paces its frames (Wayland) a frame
    /// is drawn only when there is a reason and the window is ready: its wait
    /// without waiting returns once the compositor has answered the last swap,
    /// and answers the OS meanwhile.
    /// </summary>
    public bool WaitForFrame()
    {
        while (!Window.IsClosing)
        {
            bool idle = Runtime.FramesRequested == 0 && Window.Events.Count == 0;
            // A window whose wait paces the loop (a compositor's frame callback) needs no sleep.
            if (!idle && !Window.PacesFrames) Runtime.SleepUntilNextFrame();
            Window.GetEvents(wait: idle);
            if (Window.IsClosing) break;
            // Awake is not the same as having something to draw: a focus change or
            // a wake with nothing owed draws nothing, and waits again.
            if (Runtime.FramesRequested == 0 && Window.Events.Count == 0) continue;
            // A reason that came while the window waited idle: on a window that
            // paces its frames, the next round's wait (not idle) returns only
            // once it is ready, so the frame is drawn then, with this input.
            if (idle && Window.PacesFrames) continue;
            Events = TestServer?.Step(Window.Events) ?? Window.Events;
            // Taken before the frame is built, so what the build asks for is still owed after it.
            Runtime.ConsumeFrame();
            return true;
        }
        return false;
    }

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
    // its window opens, its renderer is made and a frame is drawn into it, and
    // what draws a test-server screenshot.
    private static partial void SetUpText(Fonts fonts);
    private static partial AppWindow OpenWindow(BibuiRuntime runtime, PlatformWindowOptions window, BibuiAppOptions options);
#pragma warning disable CS0618 // AppRenderer is the obsolete managed renderer in the managed app packages (#164), named while they use it
    private partial AppRenderer MakeRenderer();
#pragma warning restore CS0618
    /// <summary>Draws the runtime's <c>DrawList</c> into the window and shows it: the end of the app's frame.</summary>
    public partial void Present();
    private partial Bibui.Core.Draw.DrawToPixels ScreenshotDraw();
    private partial void DisposeRenderer();
}

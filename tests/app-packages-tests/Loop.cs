using Bibui.Core.Draw;
using Bibui.Core.Runtime;
using Bibui.Core.Runtime.Platform;
using Bibui.Text;

namespace Bibui.App;

// BibuiApp.cs built as each package builds it, on a window of the test's own
// and no renderer: the loop every package runs, without a compositor.
public sealed partial class BibuiApp
{
    private static partial void SetUpText(Fonts fonts) { }

    private static partial TestWindow OpenWindow(
        BibuiRuntime runtime, PlatformWindowOptions window, BibuiAppOptions options)
    {
        var opened = new TestWindow();
        runtime.OS = new OSWindow { Wake = opened.Wake };
        return opened;
    }

    private partial TestRenderer MakeRenderer() => new();
    public partial void Present() { }
    private partial bool FrameWaits() => Window.FrameWaits;
    private partial DrawToPixels ScreenshotDraw() => static (list, target) => { };
    private partial void DisposeRenderer() { }
}

/// <summary>
/// A window no compositor ever answers. Its wait ends on a <see cref="Wake"/>;
/// with none within half a second it closes the window, so a loop that waits
/// when it should not returns false instead of hanging.
/// </summary>
public sealed class TestWindow
{
    public readonly List<WindowEvent> Events = [];
    public bool IsClosing;
    public Action? OnRefresh { get; set; }

    // The test's: a frame drawn is not yet shown. The test clears it, from
    // another thread, and wakes the wait, as a compositor's ask would.
    public volatile bool FrameWaits;

    // Released by Wake, from any thread; taken by a wait.
    private readonly SemaphoreSlim _woken = new(0);

    public void Wake() => _woken.Release();

    public List<WindowEvent> GetEvents(bool wait)
    {
        if (wait && !_woken.Wait(TimeSpan.FromMilliseconds(500))) IsClosing = true;
        return Events;
    }

    public void Dispose() => _woken.Dispose();
}

public sealed class TestRenderer;

internal static class Loop
{
    // Input or a request from outside a build gives a frame, whatever the
    // window; a request the build made waits until the window has shown the
    // last frame; with neither, the loop waits on the window.
    public static int Run()
    {
        int failures = 0;
        void Check(bool ok, string what)
        {
            if (!ok) failures++;
            Console.WriteLine($"  [{(ok ? "PASS" : "FAIL")}] loop: {what}");
        }

        Check(BibuiApp.BuildsFor(true, false, false) && BibuiApp.BuildsFor(true, true, true),
            "an outside reason builds, whether a frame waits to be shown or not");
        Check(BibuiApp.BuildsFor(false, true, false) && !BibuiApp.BuildsFor(false, true, true),
            "the build's own request builds only once no frame waits: after the window's ask");
        Check(!BibuiApp.BuildsFor(false, false, false) && !BibuiApp.BuildsFor(false, false, true),
            "no reason builds nothing");

        var runtime = BibuiRuntime.Create();
        using var app = BibuiApp.Open(runtime, new PlatformWindowOptions("Loop", 320, 240));

        bool all = true;
        for (int i = 0; i < 4; i++) all &= app.WaitForFrame();
        Check(all && runtime.FramesRequested == 0,
            "the frames a runtime starts owing are given, and the window never waits");

        // A frame drawn that the window never shows (hidden), and a client on
        // another thread asking while the loop waits.
        app.Window.FrameWaits = true;
        var client = new Thread(() => { Thread.Sleep(100); runtime.RequestFrame(); });
        client.Start();
        Check(app.WaitForFrame(), "a request from outside gives a frame from a window that never shows one");
        client.Join();

        // What that request still owes is the loop's own continuation: it waits
        // for the window's ask, which comes from another thread.
        var ask = new Thread(() => { Thread.Sleep(100); app.Window.FrameWaits = false; app.Window.Wake(); });
        ask.Start();
        Check(app.WaitForFrame() && !app.Window.FrameWaits,
            "with only a frame of its own owed and one unshown, the loop waits for the window's ask");
        ask.Join();
        all = true;
        while (all && runtime.FramesRequested > 0) all &= app.WaitForFrame();
        Check(all, "and once shown, the rest of the frames it owes, without waiting");

        Check(!app.WaitForFrame() && app.Window.IsClosing, "with nothing owed, the loop waits on the window");
        return failures;
    }
}

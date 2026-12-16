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
    // A frame owed is a frame, whatever the window: the loop asks it to wait
    // only when nothing is owed.
    public static int Run()
    {
        var runtime = BibuiRuntime.Create();
        using var app = BibuiApp.Open(runtime, new PlatformWindowOptions("Loop", 320, 240));
        int failures = 0;
        void Check(bool ok, string what)
        {
            if (!ok) failures++;
            Console.WriteLine($"  [{(ok ? "PASS" : "FAIL")}] loop: {what}");
        }

        bool all = true;
        for (int i = 0; i < 4; i++) all &= app.WaitForFrame();
        Check(all && runtime.FramesRequested == 0,
            "the frames a runtime starts owing are given, and the window never waits");

        // A client on another thread asks while the loop waits with nothing owed.
        var client = new Thread(() => { Thread.Sleep(100); runtime.RequestFrame(); });
        client.Start();
        Check(app.WaitForFrame(), "a request made while the loop waits gives a frame");
        client.Join();
        all = true;
        while (all && runtime.FramesRequested > 0) all &= app.WaitForFrame();
        Check(all, "and the rest of the frames it owes, without waiting");

        Check(!app.WaitForFrame() && app.Window.IsClosing, "with nothing owed, the loop waits on the window");
        return failures;
    }
}

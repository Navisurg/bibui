using Bibui.App;
using Bibui.Core;
using Bibui.Core.Draw;
using Bibui.Core.Runtime;
using Bibui.Core.Runtime.Platform;
using Bibui.Text;

namespace AppPackagesTests
{
    // The loop every package shares, over a window shown, hidden and shown again.
    internal static class Loop
    {
        public static int Run()
        {
            int failures = 0;
            void Check(bool ok, string what)
            {
                if (!ok) failures++;
                Console.WriteLine($"  [{(ok ? "PASS" : "FAIL")}] loop: {what}");
            }

            string output = Path.Combine(Path.GetTempPath(), $"bibui-loop-{Environment.ProcessId}");
            Environment.SetEnvironmentVariable(BibuiTestServer.OutputVariable, output);
            var runtime = BibuiRuntime.Create();
            using var app = BibuiApp.Open(runtime, new("loop", 400, 300),
                new BibuiAppOptions { TestServer = true, TestServerPort = 39871 });
            var window = app.Window;
            bool animate = true;

            window.ReadyForFrame = true;
            Check(Frames() == 1 && window.Swaps == 1, "shown: an animation stops when the screen stops asking");
            window.Events.Add(WindowEvent.KeyPress(Key.A, KeyModifiers.None));
            Check(Frames() == 0, "input waits for the screen's ask");

            // Hidden: a test client's press, a key down and then up a frame later.
            string reply = "";
            var client = new Thread(() =>
            {
                using var tcp = new System.Net.Sockets.TcpClient("127.0.0.1", 39871);
                using var reader = new StreamReader(tcp.GetStream());
                using var writer = new StreamWriter(tcp.GetStream()) { AutoFlush = true };
                writer.WriteLine($"{{\"token\":\"{app.TestServer!.Token}\",\"cmd\":\"press\",\"key\":\"A\"}}");
                reply = reader.ReadLine() ?? "";
                window.IsClosing = true;
                window.Wake();
            });
            window.WaitMs = 5000;
            client.Start();
            Frames();
            client.Join();
            window.WaitMs = 0;
            Check(reply.Contains("\"ok\":true") && window.Swaps == 1, "hidden: a test client is answered");

            animate = false;
            window.ReadyForFrame = true;
            Check(Frames() == 1 && window.Swaps == 2, "shown again: the newest frame is shown at the first ask");
            Directory.Delete(output, recursive: true);
            return failures;

            // The loop until it waits with nothing to wake it; at most 10 frames.
            int Frames()
            {
                int frames = 0;
                for (; frames < 10 && app.WaitForFrame(); frames++)
                {
                    runtime.BeginBuild(window.Frame, app.Events);
                    if (animate) runtime.RequestFrame();
                    runtime.EndBuild();
                    app.Present();
                }
                window.IsClosing = false;
                return frames;
            }
        }
    }

    // The screen asks when the test says so, and not again after a swap. A wait
    // nothing wakes within WaitMs stands for one that lasts for ever: it closes.
    public sealed class TestWindow : IDisposable
    {
        public readonly List<WindowEvent> Events = [];
        public readonly OSWindow OS;
        public Action? OnRefresh;
        public WindowFrame Frame => new(400, 300, 1f, 60f);
        public bool IsClosing, ReadyForFrame;
        public int WaitMs, Swaps;
        private readonly SemaphoreSlim _wake = new(0);

        public TestWindow() => OS = new OSWindow { Wake = Wake };

        public List<WindowEvent> GetEvents(bool wait)
        {
            if (wait && !_wake.Wait(WaitMs)) IsClosing = true;
            return Events;
        }

        public void Swap() => (Swaps, ReadyForFrame) = (Swaps + 1, false);
        public void Wake() => _wake.Release();
        public void Dispose() => _wake.Dispose();
    }
}

namespace Bibui.App
{
    // What a package says, for the test window: nothing drawn.
    public sealed partial class BibuiApp
    {
        private static partial void SetUpText(Fonts fonts) { }

        private static partial AppPackagesTests.TestWindow OpenWindow(BibuiRuntime runtime,
            PlatformWindowOptions window, BibuiAppOptions options)
        {
            var opened = new AppPackagesTests.TestWindow();
            runtime.OS = opened.OS;
            return opened;
        }

        private partial object MakeRenderer() => new();
        private partial void Draw() { }
        private partial DrawToPixels ScreenshotDraw() => default!;
        private partial void DisposeRenderer() => Runtime.OS = default;
    }
}

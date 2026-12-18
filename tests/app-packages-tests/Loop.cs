using Bibui.App;
using Bibui.Core;
using Bibui.Core.Draw;
using Bibui.Core.Runtime;
using Bibui.Core.Runtime.Platform;
using Bibui.Text;

namespace AppPackagesTests
{
    /// <summary>
    /// The loop every package shares (<see cref="BibuiApp.WaitForFrame"/> and
    /// <see cref="BibuiApp.Present"/>), over a window whose screen asks for the
    /// first frame and then never again: shown, then hidden.
    /// </summary>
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

            Check(!BibuiApp.BuildsFrame(work: false, screenAsked: true, askedFromOutside: true),
                "no work: no frame, whoever asked");
            Check(BibuiApp.BuildsFrame(work: true, screenAsked: true, askedFromOutside: false),
                "work, and the screen asked: a frame");
            Check(!BibuiApp.BuildsFrame(work: true, screenAsked: false, askedFromOutside: false),
                "work, and nobody asked: it waits");
            Check(BibuiApp.BuildsFrame(work: true, screenAsked: false, askedFromOutside: true),
                "work, and someone outside asked: a frame");

            var runtime = BibuiRuntime.Create();
            using var app = BibuiApp.Open(runtime, new("loop", 400, 300));
            var window = app.Window;
            bool animate = true;
            app.Frame = Frame;

            window.ReadyForFrame = true;
            Check(Frames() == 1 && window.Swaps == 1 && window.Waits == 1,
                "an animation is shown at the screen's ask, and stops once it stops asking");

            window.Events.Add(WindowEvent.KeyPress(Key.A, KeyModifiers.None));
            Check(Frames() == 0 && window.Events.Count == 1, "input waits until the screen asks");

            // A worker's or a test client's request, while the loop waits.
            window.WaitMs = 5000;
            var client = new Thread(() => { Thread.Sleep(50); runtime.RequestFrame(); });
            client.Start();
            bool built = app.WaitForFrame();
            window.WaitMs = 0;
            if (built) Frame();
            client.Join();
            Check(built && app.Renderer.Draws == 2 && window.Swaps == 1 && window.Events.Count == 0,
                "a request from another thread builds and draws a frame the screen did not ask for");
            Check(Frames() == 0 && runtime.FramesRequested > 0,
                "that frame is owed to the screen, and the debt wakes nothing");

            animate = false;
            window.ReadyForFrame = true;
            Check(Frames() == 1 && window.Swaps == 2, "shown again, the owed frame is built and shown at the first ask");

            while (runtime.FramesRequested > 0) runtime.ConsumeFrame();
            window.ReadyForFrame = true;
            int waits = window.Waits;
            Check(Frames() == 0 && window.Waits == waits + 1, "with no work it waits, though the screen asks");
            Check(HiddenAnswersClient(), "a hidden window answers a test client's command of several frames");
            return failures;

            void Frame()
            {
                runtime.BeginBuild(window.Frame, app.Events);
                if (animate) runtime.RequestFrame();
                runtime.EndBuild();
                app.Present();
            }

            // The app's loop, until it waits with nothing to wake it; at most 10
            // frames, so a loop that never waits fails instead of spinning.
            int Frames()
            {
                int frames = 0;
                while (frames < 10 && app.WaitForFrame())
                {
                    frames++;
                    Frame();
                }
                window.IsClosing = false;
                return frames;
            }
        }

        /// <summary>
        /// A test client's <c>press</c> (a key down, then up in a later frame) to an
        /// app whose window the screen never asks to draw: every frame is the
        /// client's, built because it waits.
        /// </summary>
        private static bool HiddenAnswersClient()
        {
            string output = Path.Combine(Path.GetTempPath(), $"bibui-loop-{Environment.ProcessId}");
            Environment.SetEnvironmentVariable(BibuiTestServer.OutputVariable, output);
            var runtime = BibuiRuntime.Create();
            using var app = BibuiApp.Open(runtime, new("loop", 400, 300),
                new BibuiAppOptions { TestServer = true, TestServerPort = 39871 });
            var window = app.Window;
            window.WaitMs = 5000;
            string reply = "";
            var client = new Thread(() =>
            {
                using var tcp = new System.Net.Sockets.TcpClient("127.0.0.1", 39871);
                using var stream = tcp.GetStream();
                using var reader = new StreamReader(stream);
                using var writer = new StreamWriter(stream) { AutoFlush = true };
                writer.WriteLine($"{{\"token\":\"{app.TestServer!.Token}\",\"cmd\":\"press\",\"key\":\"A\"}}");
                reply = reader.ReadLine() ?? "";
                window.IsClosing = true;
                window.Wake();
            });
            client.Start();
            while (app.WaitForFrame())
            {
                runtime.BeginBuild(window.Frame, app.Events);
                runtime.EndBuild();
                app.Present();
            }
            client.Join();
            Directory.Delete(output, recursive: true);
            return reply.Contains("\"ok\":true") && window.Swaps == 0;
        }
    }

    /// <summary>
    /// A window whose screen asks for a frame only when the test says so
    /// (<see cref="ReadyForFrame"/>), and not again after a swap: it gets no
    /// frame callbacks. A wait nothing wakes within <see cref="WaitMs"/> stands
    /// for one that lasts for ever: the window closes, and the loop returns.
    /// </summary>
    public sealed class TestWindow : IDisposable
    {
        public readonly List<WindowEvent> Events = [];
        public readonly OSWindow OS;
        public Action? OnRefresh;
        public WindowFrame Frame => new(400, 300, 1f, 60f);
        public bool IsClosing;
        public bool ReadyForFrame;
        public int WaitMs;
        public int Waits, Swaps;
        private readonly SemaphoreSlim _wake = new(0);

        public TestWindow() => OS = new OSWindow { Wake = Wake };

        public List<WindowEvent> GetEvents(bool wait)
        {
            if (!wait) return Events;
            Waits++;
            if (!_wake.Wait(WaitMs)) IsClosing = true;
            return Events;
        }

        public void Swap() => (Swaps, ReadyForFrame) = (Swaps + 1, false);
        public void Wake() => _wake.Release();
        public void Dispose() => _wake.Dispose();
    }

    /// <summary>Counts the frames drawn; draws nothing.</summary>
    public sealed class TestRenderer
    {
        public int Draws;
    }
}

namespace Bibui.App
{
    // What a package says, for the test window: nothing drawn, no text set up.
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

        private partial AppPackagesTests.TestRenderer MakeRenderer() => new();
        public partial Action? Frame { get => field; set => field = value; }
        private partial void Draw() => Renderer.Draws++;
        private partial DrawToPixels ScreenshotDraw() => default!;
        private partial void DisposeRenderer() => Runtime.OS = default;
    }
}

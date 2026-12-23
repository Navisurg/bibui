// The interactive demo: a counter, a slider-driven split, a name field and a
// checkbox, in a window. The build is App.cs's; this is the loop around it.
//
//   dotnet run --project samples/bibui-app
//   dotnet run --project samples/bibui-app -- --first-frame   # one frame headless, then exit (CI)
//   BIBUI_SOCKET=1 dotnet run --project samples/bibui-app     # with a socket an agent drives it through (bibui-cli)

using Bibui.Agent;
using Bibui.Models;
using Bibui.Socket;
using Bibui.Core.Runtime;
using Bibui.Core.Runtime.Platform;
using Bibui.Raster.Skia;
using BibuiApp;
using App = Bibui.App.BibuiApp;   // the window and renderer; BibuiApp is this sample's namespace

var runtime = BibuiRuntime.Create();
HotReloadListener.Register(runtime.RequestFrame);   // dotnet watch: a code change draws a frame
var state = new DemoState();

// CI's check that the app starts: one frame built and drawn headless, then exit.
if (args.Contains("--first-frame"))
{
    using var cpu = new SkiaCpuRenderer();
    runtime.BeginBuild(new WindowFrame(720, 1200, 1f, 60f));
    Demo.Build(runtime, state);
    runtime.EndBuild();
    FramePixels.Bgra(runtime, cpu.Draw, out _, out _);
    return;
}

// The window and Skia on its GL context, from Bibui.App.SilkSkiaGl.
using var app = App.Open(runtime, new("bibui — interactive demo", 720, 1200));

// A socket, off unless asked for (BIBUI_SOCKET=1): a client drives the app through it with
// the agent's commands, the only ones its model listens to: the demo has none of its own.
using var socket = Environment.GetEnvironmentVariable("BIBUI_SOCKET") == "1" ? AppSocket.Open("bibui-app", runtime.RequestFrame) : null;
if (socket is not null) Console.Error.WriteLine($"Socket: {socket.Path}");
var model = new Model<NoContext>(wake: runtime.RequestFrame);
model.Listen(AgentCmdOps.All, Agent.ApplyFor<NoContext>(runtime, app.Window.Events));

app.Frame = Frame;
while (app.WaitForFrame())
{
    if (socket is not null)
        while (socket.TryPull(out var line)) model.PushCmdString(line, socket.Answer);
    model.Run();
    Frame();
}

void Frame()
{
    runtime.BeginBuild(app.Window.Frame, app.Events);
    Demo.Build(runtime, state);
    runtime.EndBuild();
    app.Present();
}

// The context of an app with no commands of its own: nothing to say where code is.
readonly record struct NoContext;

// themepicker: a live theme editor. The theme is a subtree of the model; a Theme button opens a floating panel over
// the app that edits it, and the whole app follows as it changes. The data is ThemePicker.cs's; the functions over it
// Read.cs, Ui.cs, Write.cs and App.cs. This is the loop around them.
//
//   dotnet run --project samples/themepicker
//   BIBUI_SOCKET=1 dotnet run --project samples/themepicker    # with a socket an agent drives it through (bibui-cli)

using Bibui.Agent;
using Bibui.App;
using Bibui.Core.Draw;
using Bibui.Core.Runtime;
using Bibui.Core.Runtime.Platform;
using Bibui.Models;
using Bibui.Socket;

//- setup: the runtime and its window, the model and its subtrees, the commands it listens to, the socket
var runtime = BibuiRuntime.Create();
using var app = BibuiApp.Open(runtime, new("Theme picker", 1100, 760), new BibuiAppOptions { AppId = "bibui-themepicker" });
var model = new Model<Context>(wake: runtime.RequestFrame, context: Context.Ops);
App.ModelNodeFromDefaults(model.Tree);
var state = new AppState { Model = model, Fonts = App.FontsFromDisk() };
model.Listen(AgentCmdOps.All, Agent.ApplyFor<Context>(runtime, app.Window.Events));
model.Listen(ThemeCmdOps.All, (Model<Context> m, Cmd cmd, in Context ctx, Pushes<Context> push) => App.Apply(state, m, cmd, ctx, push));
using var socket = Environment.GetEnvironmentVariable("BIBUI_SOCKET") == "1"
    ? AppSocket.Open("themepicker", runtime.RequestFrame, model.PushCmdString, model.TryTakeAnswer) : null;
if (socket is not null) Console.Error.WriteLine($"Socket: {socket.Path}");
state.Socket = socket;

app.Frame = Frame;
while (app.WaitForFrame())
{
    socket?.Pull();
    model.Run();
    socket?.Answer();
    Frame();
}

void Frame()
{
    state.Frame++;

    //- ModelNode -> Context, Theme, panels, view state
    model.SetContext(Read.ContextFromModelNode(model.Tree));
    state.Theme = Read.ThemeFromModelNode(model.Tree);
    // NOTE(k): a stopgap, not the design. The theme is read from the tree every frame, but bibui's ThemeTokens is
    // handed over only when it differs: SetTheme asks for a frame (called every frame, the loop never idles) and a
    // ThemeTokens allocates. It goes when bibui's theming is replaced by a flat struct the runtime reads each frame.
    if (state.Theme != state.Shown)
    {
        runtime.SetTheme(Read.ThemeTokensFromTheme(state.Theme));
        state.Shown = state.Theme;
    }
    Read.PanelsFromModelNode(state);
    Read.ViewStatesFromPanels(state);

    //- build
    runtime.BeginBuild(app.Window.Frame, app.Events);
    Ui.Build(runtime, state);
    runtime.EndBuild();

    //- write back; evict; prune
    Write.ModelNodeFromViewStates(state);
    Write.EvictViewStates(state);
    model.Tree.PruneScratch();

    //- drawn, then read for a screenshot asked for, then shown
    app.Draw();
    if (state.ShotState == Shot.Asked)
    {
        var (w, h) = (runtime.Window.Width, runtime.Window.Height);
        var pixels = GC.AllocateArray<byte>(Math.Max(1, w * h * 4), pinned: true);
        var into = new RasterPixels(System.Runtime.InteropServices.Marshal.UnsafeAddrOfPinnedArrayElement(pixels, 0), w, h, w * 4);
        string why = "";
        try
        {
            if (app.ReadPixels(into)) File.WriteAllBytes(state.ShotPath, FramePixels.Png(pixels, w, h, runtime.ScaleFactor));
            else why = "The window changed size as the screenshot was taken: ask again.";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { why = $"The screenshot was not written: {e.Message}"; }
        (state.ShotState, state.ShotWhy) = (Shot.Taken, why);
    }
    app.Present();
}

// An agent driving a headless app, end to end: bibui-cli sends lines over the app's socket, the app's loop
// pulls them into its model, which runs the agent's commands and the app's own, and each line is answered.
//
//   dotnet run --project tests/agent-tests

using System.ComponentModel;
using Bibui.Agent;
using Bibui.Cli;
using Bibui.Core;
using Bibui.Core.Runtime;
using Bibui.Core.Runtime.Platform;
using Bibui.Core.Theming;
using Bibui.Models;
using Bibui.Socket;

int passed = 0, failed = 0;

void Run(string name, Action test)
{
    try
    {
        test();
        Console.WriteLine($"  [PASS] {name}");
        passed++;
    }
    catch (Exception ex)
    {
        Console.WriteLine($"  [FAIL] {name}");
        Console.WriteLine($"         {ex.Message}");
        failed++;
    }
}

static void Eq<T>(T expected, T actual, string message)
{
    if (!Equals(expected, actual)) throw new Exception($"{message}: expected {expected} but got {actual}");
}

static void IsTrue(bool value, string message)
{
    if (!value) throw new Exception(message);
}

// bibui-cli with these arguments: its exit code, what it printed and what it said was wrong.
static (int Code, string Out, string Err) Cli(params string[] args)
{
    var (output, error) = (new StringWriter(), new StringWriter());
    int code = Bibui.Cli.Cli.Run(args, output, error);
    return (code, output.ToString(), error.ToString());
}

// The sockets' folder, this run's own: where the app opens its socket and bibui-cli looks.
var folder = Path.Combine(Path.GetTempPath(), "bibui-agent-tests-" + Guid.NewGuid().ToString("N")[..8]);
Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", folder);

Run("A line from a client is pulled from the socket, run by the model that listens to its name, and answered: the app's commands and the agent's reads", () =>
{
    using var app = new CounterApp();
    var path = app.Socket.Path;
    Eq($"counter-{Environment.ProcessId}.sock", Path.GetFileName(path), "the socket is named for the app and its process");
    if (!OperatingSystem.IsWindows())
    {
        Eq(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path), "the socket is the user's alone");
        Eq(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(Path.GetDirectoryName(path)!), "and its folder");
    }
    var list = Cli("list");
    Eq((0, $"counter\t{Environment.ProcessId}\t{path}\n"), (list.Code, list.Out), "bibui-cli list finds it");

    var (code, output, error) = Cli("counter.set 5; model.get ;model.ops");
    Eq((0, ""), (code, error), "three lines, split on ;, each answered");
    IsTrue(output.StartsWith("gen 1\ngen 1\nscratch #2\ncounter #3 {\n  count #4: 5 #5\n}\n"), $"the set's generation; then model.get's, and the tree with ids: {output}");
    IsTrue(output.Contains("\ncounter.set Value\n  Sets the count to a value.\n") && output.Contains("\nui.click Id [Button]\n")
        && output.Contains("\nnode.set Node Value\n"), $"model.ops: every command listened to, its line and what it does: {output}");

    var quoted = Cli("--app", "counter", "counter.set \"7; or so\"; model.get");
    Eq(0, quoted.Code, "a ; inside quotes is the argument's");
    IsTrue(quoted.Out.Contains("count #4: \"7; or so\" #5"), $"set as one string: {quoted.Out}");
});

Run("ui.click reaches a button through a real frame, and is answered once the command it set off has run; one below a list's fold is scrolled into view first", () =>
{
    using var app = new CounterApp();
    var click = Cli("ui.click add");
    Eq((0, "gen 1\n"), (click.Code, click.Out), "a move, a press and a release, a frame each; the increment ran before the answer");
    IsTrue(Cli("model.get").Out.Contains("count #4: 1 #"), "the model says so");

    // The same button by where it is, as for what has no UI id: its centre from the outline's [x,y wxh].
    var at = System.Text.RegularExpressions.Regex.Match(Cli("ui.tree add 0").Out, @"\[([\d.]+),([\d.]+) ([\d.]+)x([\d.]+)\]");
    float F(int g) => float.Parse(at.Groups[g].Value, System.Globalization.CultureInfo.InvariantCulture);
    var centre = $"{F(1) + F(3) / 2} {F(2) + F(4) / 2}".Replace(',', '.');
    var clickAt = Cli($"ui.click_at {centre}");
    Eq((0, "gen 2\n"), (clickAt.Code, clickAt.Out), $"ui.click_at {centre}: the same click by a point");

    var tree = Cli("ui.tree list 1").Out;
    IsTrue(tree.Contains("box #list [") && tree.Contains("ViewScrollY ClampY Clip") && tree.Contains("\n  box #row-0 ") && !tree.Contains("\"Row 0\""),
        $"ui.tree: one node and a level under it, with its claims: {tree}");

    var below = Cli("ui.click row-25; model.get");
    Eq(0, below.Code, $"clicked: {below.Err}");
    IsTrue(below.Out.Contains("count #4: 125 #"), $"the row's command ran: {below.Out}");
    IsTrue(Cli("ui.click row-0; model.get").Out.Contains("count #4: 100 #"), "and back up");

    var typed = Cli("ui.click name; ui.type ab; ui.key Left \"\" 2; ui.type c; ui.tree name");
    IsTrue(typed.Code == 0 && System.Text.RegularExpressions.Regex.IsMatch(typed.Out, "text \\[[^]]*\\] \"c\"\n +text \\[[^]]*\\] \"ab\""), $"typed into the field the click focused, keys between: {typed.Out}{typed.Err}");
});

Run("A line nobody listens to is refused, with why, and bibui-cli sends no more", () =>
{
    using var app = new CounterApp();
    var nobody = Cli("nope.x 1; counter.set 9");
    Eq((1, "", "refused: nope.x: no such command.\n"), (nobody.Code, nobody.Out, nobody.Err), "refused, on stderr");
    IsTrue(Cli("model.get").Out.Contains("count #4: 0 #"), "the set after it never sent");
    var gone = Cli("ui.click nope");
    Eq((1, "refused: No node 'nope' in the tree.\n"), (gone.Code, gone.Err), "a node not in the tree");
    var unread = Cli("counter.set");
    Eq((1, "refused: counter.set needs Value: The new count.\n"), (unread.Code, unread.Err), "a line its set's table does not read");
});

try { Directory.Delete(folder, recursive: true); } catch (IOException) { }
Console.WriteLine();
Console.WriteLine($"Results: {passed} passed, {failed} failed");
if (failed > 0) Environment.Exit(1);

/// <summary>The counter's commands: the app's own, beside the agent's.</summary>
[CommandSet]
public abstract partial record CounterCmd
{
    [Description("Sets the count to a value.")]
    public sealed record Counter_Set([Description("The new count.")] string Value) : CounterCmd;

    [Description("Adds one to the count.")]
    public sealed record Counter_Increment : CounterCmd;
}

/// <summary>
/// A counter app with no window: a runtime, a model whose subtree counter holds the count, its
/// socket, and its frame loop on a thread of its own, running a frame whenever one is owed, as an app's loop does.
/// Its UI: the count, a button adding one, a text field, and a scrolling list of buttons 100 px tall and far
/// taller inside, row-i setting the count to 100 + i.
/// </summary>
sealed class CounterApp : IDisposable
{
    public readonly AppSocket Socket;
    private readonly BibuiRuntime _runtime = BibuiRuntime.Create();
    private readonly Model<Context> _model;
    private readonly List<WindowEvent> _events = [];   // the window's, as a host's: the agent's events go in, BeginBuild takes them
    private readonly Thread _loop;
    private volatile bool _stopping;

    public CounterApp()
    {
        _runtime.SetTheme(ThemeRegistry.Load("bibui-dark"));
        _model = new Model<Context>(wake: _runtime.RequestFrame);
        var counter = _model.Tree.ModelNodeFromParent(_model.Tree.Root, "counter");
        _model.Tree.AddChildOrWrite(counter, "count", "0");
        _model.Listen(AgentCmdOps.All, Agent.ApplyFor<Context>(_runtime, _events));
        _model.Listen(CounterCmdOps.All, Apply);
        Socket = AppSocket.Open("counter", _runtime.RequestFrame, _model.PushCmdString, _model.TryTakeAnswer);
        _loop = new Thread(Loop) { IsBackground = true, Name = "counter app loop" };
        _loop.Start();
    }

    static void Apply(Model<Context> model, Cmd cmd, in Context ctx, Pushes<Context> push)
    {
        var t = model.Tree;
        var counter = t.Child(t.Root, "counter")!;
        switch (cmd)
        {
            case CounterCmd.Counter_Set set: t.AddChildOrWrite(counter, "count", set.Value); break;
            case CounterCmd.Counter_Increment:
                t.AddChildOrWrite(counter, "count", Parse.StringFromLong(Parse.LongFromString(t.ValueOfChild(counter, "count")) + 1));
                break;
        }
    }

    private void Loop()
    {
        var window = new WindowFrame(400, 300, 1f, 60f);
        var (name, nameEdit) = (new BibuiStr(32), new Bibui.Core.TextEdit.TextEditState());   // the field's text is the UI's, not the model's
        while (!_stopping)
        {
            if (_runtime.FramesRequested == 0) { Thread.Sleep(1); continue; }
            _runtime.ConsumeFrame();

            Socket.Pull();
            _model.Run();
            Socket.Answer();

            _runtime.BeginBuild(window, _events);
            var counter = _model.Tree.Child(_model.Tree.Root, "counter");
            _runtime.Text($"Count {_model.Tree.ValueOfChild(counter, "count")}");
            if (_runtime.Button("add", "Add one").Clicked) _model.Cmds.CounterIncrement();
            _runtime.TextField("name", name, nameEdit);
            var list = _runtime.BoxFromId("list", InteractionKinds.ViewScrollY | InteractionKinds.ClampY | InteractionKinds.Clip);
            list.ChildLayoutAxis = LayoutAxis.Y;
            _runtime.BeginParent(list);
            for (int i = 0; i < 30; i++)
                if (_runtime.Button($"row-{i}", $"Row {i}").Clicked) _model.Cmds.CounterSet(Parse.StringFromLong(100 + i));
            _runtime.EndParent(list);
            _runtime.InteractionsFor(list);
            (list.SizeX, list.SizeY) = (SemanticSize.Pixels(200), SemanticSize.Pixels(100));
            list.AllowOverflowY = true;
            _runtime.EndBuild();
        }
    }

    public void Dispose()
    {
        Socket.Dispose();
        _stopping = true;
        _loop.Join(TimeSpan.FromSeconds(2));
    }
}

using System.Text.Json.Nodes;
using Bibui.Commands;
using Bibui.Port;
using CounterApp = TestPortSocketTests.CounterApp;

/// <summary>
/// bibui-port's commands, run in-process as the tool runs them, against a headless
/// app's port.
/// </summary>
static class BibuiPortTests
{
    static void Eq<T>(T expected, T actual, string message)
    {
        if (!Equals(expected, actual)) throw new Exception($"{message}: expected {expected} but got {actual}");
    }

    static void IsTrue(bool value, string message)
    {
        if (!value) throw new Exception(message);
    }

    // bibui-port with these arguments: its exit code, what it printed and what it said was wrong.
    static (int Code, string Out, string Err) Tool(params string[] args)
    {
        var (output, error) = (new StringWriter(), new StringWriter());
        int code = PortTool.Run(args, output, error);
        return (code, output.ToString(), error.ToString());
    }

    // What the counter shows: its "Count N" text, read from the tree as a client sees it.
    static string Shown(string socket)
    {
        using var port = new Port(socket);
        return Port.FindAll(port.Tree(), n => n.Text?.StartsWith("Count ") == true) is [var text] ? text.Text! : "";
    }

    public static void Register(Action<string, Action> run)
    {
        run("bibui-port: a node is hidden by the innermost ancestor claiming Clip that has its centre outside it", () =>
        {
            var tree = Port.Parse(JsonNode.Parse("""
                {"kind":"box","x":0,"y":0,"w":400,"h":300,"children":[
                  {"kind":"box","id":"list","x":0,"y":0,"w":200,"h":100,"claims":["ViewScrollY","Clip"],"children":[
                    {"kind":"box","id":"top","x":0,"y":10,"w":200,"h":20,"claims":["LeftPress"]},
                    {"kind":"box","id":"deep","x":0,"y":250,"w":200,"h":20,"claims":["LeftPress"]}]}]}
                """)!);
            IsTrue(Port.Hiding(Port.Find(tree, "top")!) is null, "inside the list: in view");
            Eq("list", Port.Hiding(Port.Find(tree, "deep")!)?.Id, "below its fold: hidden by it");
        });

        run("bibui-port: list finds the app's socket, and skips one whose process is gone", () =>
        {
            using var app = new CounterApp();
            File.WriteAllText(Path.Combine(app.Folder, "gone-999999999.sock"), "");
            var running = Port.Running(app.Folder);
            Eq(1, running.Count, "one app");
            Eq(("counter", Environment.ProcessId), (running[0].Name, running[0].Pid), "named for the app and its process");
        });

        run("bibui-port: click, cmd, tree, find and screenshot", () =>
        {
            using var app = new CounterApp(list: true);
            var socket = app.Port.SocketPath!;

            var click = Tool("--socket", socket, "click", "add");
            Eq((0, ""), (click.Code, click.Err), "click");
            IsTrue(click.Out.StartsWith("clicked #add at "), $"says where: {click.Out}");
            Eq("Count 1", Shown(socket), "the click ran before the answer came");
            var set = Tool("--socket", socket, "cmd", "counter.set 10", "--json");
            Eq(0, set.Code, "cmd");
            Eq(10, JsonNode.Parse(set.Out)!["count"]!.GetValue<int>(), "answered with its effect, by the app");
            Eq("Count 10", Shown(socket), "and shown");

            var tree = Tool("--socket", socket, "tree", "--id", "list", "--depth", "1").Out;
            IsTrue(tree.StartsWith("box #list [") && tree.Contains("ViewScrollY ClampY Clip") && tree.Contains("\n  box #row-0 "), $"one node's outline, with its claims: {tree[..Math.Min(300, tree.Length)]}");
            IsTrue(!tree.Contains("\"Row 0\""), "no deeper than asked");
            IsTrue(Tool("--socket", socket, "tree", "--json", "--id", "add").Out.StartsWith("""{"kind":"box","id":"add","""), "one node as JSON");
            IsTrue(Tool("--socket", socket, "find", "Add one").Out.Contains("in #add"), "find names what to click for a text");

            var png = Path.Combine(app.Folder, "tool.png");
            Eq(0, Tool("--socket", socket, "screenshot", png).Code, "screenshot");
            IsTrue(File.Exists(png), "written by the app");
        });

        run("bibui-port click: a button below a list's fold is scrolled into view, then clicked", () =>
        {
            using var app = new CounterApp(list: true);
            var socket = app.Port.SocketPath!;
            using (var port = new Port(socket))
                IsTrue(Port.Hiding(Port.Find(port.Tree(), "row-25")!) is not null, "out of view to begin with");
            Eq(0, Tool("--socket", socket, "click", "row-25").Code, "clicked");
            Eq("Count 125", Shown(socket), "the row's command ran");
            Eq(0, Tool("--socket", socket, "click", "row-0").Code, "and back up");
            Eq("Count 100", Shown(socket), "the first row's");
        });

        run("bibui-port: an unknown id and a refused command exit 1, with the reason", () =>
        {
            using var app = new CounterApp();
            var socket = app.Port.SocketPath!;
            var unknown = Tool("--socket", socket, "click", "nope");
            Eq((1, true), (unknown.Code, unknown.Err.Contains("No node 'nope'")), "an unknown id");
            var refused = Tool("--socket", socket, "cmd", "counter.nope");
            Eq((1, true), (refused.Code, refused.Err.Contains("counter.nope")), "a refused command");
            Eq((1, true), (Tool("click").Code, Tool("click").Err.Contains("takes an id")), "a command missing its argument");
        });

        run("bibui-port ops and cmd: what the app says its commands take is listed; a line it cannot read refused in its words", () =>
        {
            using var app = new CounterApp();
            var socket = app.Port.SocketPath!;
            var ops = Tool("--socket", socket, "ops");
            IsTrue(ops.Code == 0 && ops.Out.Contains("counter.set  Set count") && ops.Out.Contains("Value: string  The new count."), $"listed: {ops.Out}");

            var missing = Tool("--socket", socket, "cmd", "counter.set");
            Eq((1, true), (missing.Code, missing.Err.Contains("counter.set needs Value: The new count.")), $"a missing argument, in the command's words: {missing.Err}");
            var wrong = Tool("--socket", socket, "cmd", "counter.set \"ten");
            Eq((1, true), (wrong.Code, wrong.Err.Contains("a quote is not closed")), $"a line that does not read: {wrong.Err}");
            var unknown = Tool("--socket", socket, "cmd", "counter.sett");
            Eq((1, true), (unknown.Code, unknown.Err.Contains("bibui-port ops")), "an unknown command");
            var confirmed = Tool("--socket", socket, "cmd", "counter.set", "3", "--json");
            Eq(0, confirmed.Code, "a line in pieces, joined");
            Eq(3, JsonNode.Parse(confirmed.Out)!["count"]!.GetValue<int>(), "and it ran");
        });
    }
}

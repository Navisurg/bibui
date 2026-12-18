using System.Text;
using System.Globalization;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Bibui.Port;

/// <summary>
/// bibui-port's commands: each call finds the app's socket, does one thing, prints
/// the answer and exits 0, or prints the reason on stderr and exits 1.
/// </summary>
public static class PortTool
{
    public const string Usage = """
        bibui-port: drive a running bibui app through its test port.

        usage: bibui-port [--app <name> | --socket <path>] <command> [args]

          list                          the running apps' sockets
          tree [--id <id>] [--depth N]  the UI tree as an outline; --json for the answer's JSON
          find <text>                   nodes whose id or text holds the text
          get [path] [--depth N] [--describe] [--outline]
                                        the app's model at path, as text: a node a line, its name,
                                        its id (#50) and its value, its children braced under it.
                                        A path is a subtree's name (a child of the model's root:
                                        scratch, or one of the app's: get with no path shows them
                                        all) or an id (#50), then children's names or ids
                                        (<subtree>/page/panel); none, every subtree
                                        (scratch's ids are below 0, #-7). What a command changed: get
                                        the same path before it and after. --outline is the default,
                                        kept for old scripts. --describe says what each name is, and → the
                                        commands a menu on it offers
          log [since]                   the commands logged after generation since, a line each, as
                                        cmd sends them: a replay sends them again, in order
          text                          the app as text, drawn through its lenses (as its screen is,
                                        through theirs): its model, and what it has open; for an
                                        app that answers it
          schema                        what each name in the model is, its arguments, and the commands a
                                        menu on it offers
          ops                           the app's commands: what each one does, and its arguments in
                                        order; --json for the list
          click <id> [--right|--middle] scroll into view if hidden, then click at the centre
          hover <id>                    the same, a move without a press
          drag <id> <x> <y>             press at the node, move to x y, release
          drag <x> <y> <x> <y>          the same from a point: to select text, from its first letter to its last
          scroll <id> <steps>           wheel steps over a node; a negative one shows what is below
          move <x> <y>                  move the pointer there, in logical pixels
          type <text>                   type into what has the keyboard
          key <key> [--ctrl --shift --alt --super] [--repeat N]
                                        press and release a key (Enter, Tab, Left, A, ...)
          cmd <line>                    an app command, as the log writes it: its name and its arguments
                                        in order, each a number, a text, true or false, a node's id ($9)
                                        or an expression, as written ('panel.open(cases.keys)',
                                        'node.set($18, 5, "fps")'); a name alone takes none. Answers the
                                        generation it left the model at (--json: as JSON). Its name is
                                        checked against the app's commands first
          eval <expr>                   the app's eval command: an expression evaluated against the
                                        model, answered as text through its lenses (cmd 'eval(expr)')
          screenshot <path> [--id <id>] the frame on screen as a PNG the app writes; one node's rect with --id

        The model is a tree of nodes, each a name, maybe a value (an expression), and children,
        under one root, each of its children a subtree: scratch, built in (what is drawn and not
        kept), and the app's, each by its name (its document, its settings). Every command run is
        in the log.
        A node is named by its id (#50; $50 in a line), never given twice, so an id of a gone node
        resolves to nothing. Ids increase in the order nodes are made. Set a node with
        'node.set($50, <expression>)', or a child of it by name with 'node.set($50, "x", "title")'.
        A command never carries where it acts: the app's context is what is selected in its tree,
        set by a command of its own (panel.focus($7)).

        cmd answers the generation it left the model at: "gen 40 → 41" (every command run is one,
        and logged); "gen 41: no change" when it was refused, with why. What it changed: get the
        same path before and after. A click,
        key, type, drag, scroll or hover that changed the model says so the same way. With
        --json, cmd prints the answer as it came: {"from":40,"gen":41}. A command that answers
        (eval) prints what it answered after it.

        With no --app or --socket, the only app running.
        Coordinates are logical pixels from the window's top-left.
        """;

    public static int Run(string[] args, TextWriter output, TextWriter error)
    {
        //- options, anywhere; the rest is the command and its arguments
        string? app = null, id = null;
        int depth = int.MaxValue, repeat = 1;
        bool json = false, describe = false;
        string button = "left";
        var modifiers = new List<string>();
        var rest = new List<string>();
        for (int i = 0; i < args.Length; i++)
        {
            string? Value() => i + 1 < args.Length ? args[++i] : null;
            switch (args[i])
            {
                case "--app" or "--socket": app = Value(); break;
                case "--id": id = Value(); break;
                case "--depth": depth = int.TryParse(Value(), out var d) && d >= 0 ? d : -1; break;
                case "--json": json = true; break;
                case "--outline": break;   // accepted: the model is answered as an outline always (said in the help)
                case "--describe": describe = true; break;
                case "--repeat": repeat = int.TryParse(Value(), out var r) && r > 0 ? r : -1; break;
                case "--right" or "--middle": button = args[i][2..]; break;
                case "--ctrl" or "--shift" or "--alt" or "--super": modifiers.Add(args[i][2..]); break;
                case "-h" or "--help": rest.Insert(0, "help"); break;
                default: rest.Add(args[i]); break;
            }
        }
        if (depth < 0 || repeat < 0) return Fail(error, "--depth and --repeat take a number above 0.");
        if (rest.Count == 0 || rest[0] == "help") { output.Write(Usage); return rest.Count == 0 ? 1 : 0; }
        var (command, argv) = (rest[0], rest.GetRange(1, rest.Count - 1));
        var needs = command switch
        {
            "find" or "type" => "a text", "click" or "hover" => "an id", "drag" => "an id, x and y", "scroll" => "an id and wheel steps",
            "move" => "x and y", "key" => "a key", "cmd" => "a command's name", "eval" => "an expression", "screenshot" => "a path", _ => null,
        };
        if (needs is not null && argv.Count == 0) return Fail(error, $"{command} takes {needs}.");

        try
        {
            if (command == "list")
            {
                foreach (var (name, pid, path) in Port.Running()) output.WriteLine($"{name}\t{pid}\t{path}");
                return 0;
            }

            using var port = new Port(Port.SocketFor(app));
            return Command(port, command, argv, id, depth, json, describe, button, modifiers, repeat, output, error);
        }
        catch (PortException e) { return Fail(error, e.Message); }
        catch (SocketException e) { return Fail(error, $"The app's socket: {e.Message}"); }
        catch (IOException e) { return Fail(error, $"The app's socket: {e.Message}"); }
        catch (JsonException e) { return Fail(error, $"Not JSON: {e.Message}"); }
    }

    // One command on a connected port: its answer printed, 0; or the reason, 1.
    private static int Command(Port port, string command, List<string> argv, string? id, int depth, bool json, bool describe,
        string button, List<string> modifiers, int repeat, TextWriter output, TextWriter error)
    {
        bool Number(string text, out float value) => float.TryParse(text, CultureInfo.InvariantCulture, out value);
        switch (command)
        {
            case "tree" when json:
                var answer = port.Ask("""{"$cmd":"test.tree"}""")!;
                var subtree = id is null ? answer : FindJson(answer, id) ?? throw new PortException($"No node '{id}' in the tree.");
                output.WriteLine(subtree.ToJsonString(Port.Relaxed));
                return 0;

            case "tree":
                var tree = port.Tree();
                Outline(output, id is null ? tree : Port.Find(tree, id) ?? throw new PortException($"No node '{id}' in the tree."), 0, depth);
                return 0;

            case "find":
                var found = Port.FindAll(port.Tree(), n =>
                    (n.Id?.Contains(argv[0], StringComparison.OrdinalIgnoreCase) ?? false)
                    || (n.Text?.Contains(argv[0], StringComparison.OrdinalIgnoreCase) ?? false));
                foreach (var n in found)
                {
                    // A text's nearest ancestor with an id is what a click names.
                    var owner = n.Parent;
                    while (n.Id is null && owner is not null && owner.Id is null) owner = owner.Parent;
                    output.WriteLine(n.Id is null && owner is not null ? $"{n}  in #{owner.Id}" : n.ToString());
                }
                return found.Count > 0 ? 0 : Fail(error, $"Nothing holds '{argv[0]}'.");

            case "get":
                var get = new JsonObject { ["$cmd"] = "model.get", ["path"] = argv.Count > 0 ? argv[0] : "" };
                if (depth != int.MaxValue) get["depth"] = depth;
                if (describe) get["describe"] = true;
                var got = port.Ask(get);
                if (json) { output.WriteLine(got?.ToJsonString(Port.Relaxed)); return 0; }
                output.WriteLine($"gen {got?["gen"]}");
                output.Write(got?["text"]?.GetValue<string>());
                return 0;
            case "text":
                output.Write(port.Ask("""{"$cmd":"model.text"}""")?["text"]?.GetValue<string>());
                return 0;
            case "schema":
                output.Write(port.Ask("""{"$cmd":"model.schema"}""")?["text"]?.GetValue<string>());
                return 0;
            case "log":
                var log = new JsonObject { ["$cmd"] = "model.log" };
                if (argv.Count > 0 && long.TryParse(argv[0], out var logSince)) log["since"] = logSince;
                var logged = port.Ask(log);
                if (json) { output.WriteLine(logged?.ToJsonString(Port.Relaxed)); return 0; }
                output.Write(logged?["text"]?.GetValue<string>());
                return 0;
            case "ops" when json: output.WriteLine(port.Ask("""{"$cmd":"test.ops"}""")?.ToJsonString(Port.Relaxed)); return 0;
            case "ops":
                foreach (var op in Ops(port))
                {
                    output.WriteLine($"{op["wire"]}  {op["label"]}{(op["readOnly"]?.GetValue<bool>() == true ? "  [read-only]" : "")}");
                    if (op["description"]?.GetValue<string>() is { Length: > 0 } description) output.WriteLine($"    {description}");
                    foreach (var arg in op["args"] as JsonArray ?? [])
                        output.WriteLine($"    {arg!["name"]}: {arg["type"]}{(arg["description"]?.GetValue<string>() is { Length: > 0 } d ? $"  {d}" : "")}");
                }
                return 0;

            case "click":
                var (x, y) = port.Click(argv[0], button).Centre;
                output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"clicked #{argv[0]} at {x:0.#},{y:0.#}"));
                PrintMade(output, port.Made, always: false);
                return 0;

            case "hover":
                port.Hover(argv[0]);
                PrintMade(output, port.Made, always: false);
                return 0;

            case "drag" when argv.Count == 4 && Number(argv[0], out var fx) && Number(argv[1], out var fy):
                if (!Number(argv[2], out var tx) || !Number(argv[3], out var ty)) return Fail(error, "drag takes x y to drag from and x y to drag to.");
                port.Drag(fx, fy, tx, ty);
                PrintMade(output, port.Made, always: false);
                return 0;

            case "drag":
                if (argv.Count < 3 || !Number(argv[1], out var dx) || !Number(argv[2], out var dy))
                    return Fail(error, "drag takes an id, and x and y to drag to.");
                port.Drag(argv[0], dx, dy);
                PrintMade(output, port.Made, always: false);
                return 0;

            case "scroll":
                if (argv.Count < 2 || !Number(argv[1], out var steps)) return Fail(error, "scroll takes an id and wheel steps.");
                port.Scroll(argv[0], steps);
                PrintMade(output, port.Made, always: false);
                return 0;

            case "move":
                if (argv.Count < 2 || !Number(argv[0], out var mx) || !Number(argv[1], out var my))
                    return Fail(error, "move takes x and y, in logical pixels.");
                port.Ask(new JsonObject { ["$cmd"] = "test.events", ["events"] = new JsonArray(new JsonObject { ["kind"] = "mouse_move", ["x"] = mx, ["y"] = my }) });
                return 0;

            case "type":
                port.Type(string.Join(' ', argv));
                PrintMade(output, port.Made, always: false);
                return 0;

            case "key":
                port.Key(argv[0], modifiers, repeat);
                PrintMade(output, port.Made, always: false);
                return 0;

            case "eval" or "cmd":
                // A line, the rest as typed; eval's expression the argument of the app's eval command. A name alone takes none.
                var line = command == "eval" ? $"eval({string.Join(' ', argv)})" : string.Join(' ', argv);
                if (!line.Contains('(')) line += "()";
                string wire = line[..line.IndexOf('(')].Trim();
                // Its name checked against the app's commands before it is sent; its arguments the app reads, and says why not.
                var ops = Ops(port);
                if (ops.Count > 0 && !ops.Any(o => o["wire"]?.GetValue<string>() == wire))
                    return Fail(error, $"No command '{wire}': bibui-port ops lists the app's commands.");
                // An app that reports its model answers what the command changed in it.
                var made = port.Ask(line);
                if (json) { if (made is not null) output.WriteLine(made.ToJsonString(Port.Relaxed)); }
                else PrintMade(output, port.Made, always: true);
                return 0;

            case "screenshot":
                var file = Path.GetFullPath(argv[0]);     // the app writes it, from its own folder
                var shot = new JsonObject { ["$cmd"] = "test.screenshot", ["path"] = file };
                if (id is not null) shot["id"] = id;
                port.Ask(shot);
                output.WriteLine(file);
                return 0;

            default:
                return Fail(error, $"No command '{command}': see bibui-port help.");
        }
    }

    // The app's commands, as test.ops lists them: one entry each.
    private static List<JsonNode> Ops(Port port) =>
        port.Ask("""{"$cmd":"test.ops"}""") is JsonArray list ? [.. list.OfType<JsonNode>()] : [];

    // What the requests did to the model: "gen 40 → 41" when they changed it, "gen 41: no change" when they did not
    // (only when always: a hover that did nothing says nothing); then what the commands answered (an eval's value).
    private static void PrintMade(TextWriter output, List<JsonObject> made, bool always)
    {
        long from = -1, gen = -1;
        var answered = new System.Text.StringBuilder();
        var errors = new List<string>();
        foreach (var answer in made)
        {
            if (from < 0) from = answer["from"]?.GetValue<long>() ?? -1;
            gen = answer["gen"]?.GetValue<long>() ?? gen;
            if (answer["error"] is { } why) errors.Add($"  ({why})");
            if (answer["output"] is JsonValue said && said.TryGetValue<string>(out var text)) answered.Append(text);
        }
        made.Clear();
        if (from < 0) return;
        if (gen != from) output.WriteLine($"gen {from} → {gen}");
        else if (always && answered.Length == 0) output.WriteLine($"gen {gen}: no change");
        foreach (var line in errors) output.WriteLine(line);
        output.Write(answered.ToString());
    }

    private static int Fail(TextWriter error, string reason)
    {
        error.WriteLine(reason);
        return 1;
    }

    private static void Outline(TextWriter output, PortNode node, int level, int depth)
    {
        output.Write(new string(' ', 2 * level));
        output.WriteLine(node);
        if (level < depth)
            foreach (var child in node.Children) Outline(output, child, level + 1, depth);
    }

    private static JsonNode? FindJson(JsonNode node, string id)
    {
        if (node["id"]?.GetValue<string>() == id) return node;
        if (node["children"] is JsonArray children)
            foreach (var child in children)
                if (FindJson(child!, id) is { } found) return found;
        return null;
    }
}

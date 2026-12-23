// Bibui.Commands as an app uses it: the command set below is run through cmdgen before this
// compiles, and the tests read what it wrote, and run a Model of it; and the model's tree of nodes.
//
//   dotnet run --project tests/commands-tests

using System.ComponentModel;
using Bibui.Commands;
using Bibui.Stdlib;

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

//- the model: commands, generations, the log

Run("Model: commands run in the order pushed, and follow-ups in the same Run, after their batch", () =>
{
    var log = new Log();
    var model = new Commands<Context>((tree, cmd, in _, m) =>
    {
        log.Ran.Add(TestCmdOps.Of((TestCmd)cmd).Wire);
        if (cmd is TestCmd.Counter_Reset) m.Cmds.CounterSet("0");   // a follow-up
    });
    model.Cmds.CounterIncrementBy("2");
    model.Cmds.CounterReset();
    model.Cmds.CounterIncrementBy("3");
    Eq(true, model.HasPending, "pending before Run");
    model.Run();
    Eq("counter.increment_by counter.reset counter.increment_by counter.set", string.Join(' ', log.Ran), "the order run");
    Eq(false, model.HasPending, "nothing pending after");
});

Run("Model: a command that only answers is logged as any is, its output kept until taken", () =>
{
    var model = new Commands<Context>((tree, cmd, in _, push) => push.Output($"ran {TestCmdOps.Of((TestCmd)cmd).Wire}\n"));
    model.Cmds.CounterReset();
    model.Cmds.CounterIncrementBy("2");
    model.Run();
    Eq((2L, 2), (model.Model.Gen, model.Log.Count), "every command: a generation and the log, whatever it wrote");
    Eq("ran counter.reset\nran counter.increment_by\n", string.Concat(model.Outputs), "what each answered, in the order they ran");
    model.Outputs.Clear();
    model.Cmds.CounterReset();
    model.Run();
    Eq(1, model.Outputs.Count, "taken, then only the next run's");
});


// The tests' names: what a shelf's nodes are called, and what each is (N.Meta, below);
// its one subtree, shelf, made under the root as an app makes its own.
static Model Shelf()
{
    var t = Nodes.NewModel(N.Meta);
    New(t, t.Root, N.Shelf);
    return t;
}

// A count, as the tests' apply keeps it: a node `count` under shelf, its atom a number. Increment adds, set
// sets, reset pushes a set of 0 (a follow-up), peek reads and changes nothing, scratch writes only scratch.
static void Count(Model t, Cmd cmd, in Context ctx, Pushes<Context> m)
{
    var count = ChildOrNew(t, Subtree(t, N.Shelf), N.Count);
    long n = IntOf(count);
    switch (cmd)
    {
        case TestCmd.Counter_IncrementBy(var amount): Say(t, count, CmdArgs.StringFromLong(n + CmdArgs.LongFromString(amount))); break;
        case TestCmd.Counter_Set(var value): Say(t, count, value); break;
        case TestCmd.Counter_Reset: m.Cmds.CounterSet("0"); break;
        case TestCmd.Counter_Scratch: SetChild(t, Subtree(t, Nodes.Scratch), N.Count, CmdArgs.StringFromLong(n)); break;
        case TestCmd.Counter_Peek or TestCmd.Counter_Point or TestCmd.Counter_Note or TestCmd.Item_Mark or TestCmd.Item_Swap or TestCmd.Shelf_Pick or TestCmd.Shelf_Label: break;
    }
}

static long CountOf(Model t) => IntOf(t.Child(Subtree(t, N.Shelf), N.Count));

// A shelf: lists under its root, its items, each with a name: what the tree tests read.
static (Model T, ModelNode Lists, ModelNode A, ModelNode B) ShelfWithItems()
{
    var t = Shelf();
    var lists = New(t, Subtree(t, N.Shelf), N.Lists);
    New(t, lists, N.Title, "shopping");
    var a = New(t, lists, N.Item);
    New(t, a, N.Name, "pear");
    var b = New(t, lists, N.Item);
    New(t, b, N.Name, "plum");
    return (t, lists, a, b);
}

// The children's strings of a node, in order: what a test compares.
static string Kids(ModelNode parent)
{
    var names = new List<string>();
    for (var c = parent.First; c is not null; c = c.Next) names.Add(c.Value);
    return string.Join(' ', names);
}

Run("Model: a push wakes the loop, once per push", () =>
{
    int wakes = 0;
    var model = new Commands<Context>((Model _, Cmd _, in Context _, Pushes<Context> _) => { }, wake: () => wakes++);
    model.Cmds.CounterReset();
    model.Cmds.CounterReset();
    Eq(2, wakes, "wakes");
});

Run("Model: every command publishes one generation and is logged, one that writes nothing too", () =>
{
    var model = new Commands<Context>(Count, model: Shelf());
    model.Cmds.CounterIncrementBy("2");
    model.Cmds.CounterPeek();
    model.Cmds.CounterIncrementBy("3");
    model.Run();
    Eq(3L, model.Model.Gen, "three generations: the peek's too");
    Eq(3, model.Log.Count, "all logged");
    Eq(new TestCmd.Counter_IncrementBy("3"), model.Log[2].Cmd, "the third, made by the second increment");
    Eq(5L, CountOf(model.Model), "the model now");
    model.Cmds.CounterSet("5");   // the same value: written again, nothing compared
    model.Run();
    Eq(4L, model.Model.Gen, "a write is a write");
});

Run("Model: a command that writes only scratch is logged as any is: a replay runs it too", () =>
{
    var model = new Commands<Context>(Count, model: Shelf());
    model.Cmds.CounterIncrementBy("1");
    model.Cmds.CounterScratch();
    model.Run();
    Eq(2L, model.Model.Gen, "both published");
    Eq("counter.increment_by,counter.scratch", string.Join(",", model.Log.Select(e => TestCmdOps.Of((TestCmd)e.Cmd).Wire)), "both in the log");
    Eq(1L, IntOf(Kid(Subtree(model.Model, Nodes.Scratch), N.Count)), "scratch written");
});

Run("Model: a follow-up remembers the generation that pushed it", () =>
{
    var model = new Commands<Context>(Count, model: Shelf());
    model.Cmds.CounterIncrementBy("4");
    model.Run();
    model.Cmds.CounterReset();   // writes nothing itself, pushes Set(0)
    model.Run();
    Eq(3L, model.Model.Gen, "the reset and the set each published");
    var set = model.Log[2];
    Eq(new TestCmd.Counter_Set("0"), set.Cmd, "the follow-up made generation 3");
    Eq(2L, set.CauseGen, "its cause: the reset, generation 2");

    var chained = new Commands<Context>((t, cmd, in c, m) =>
    {
        Count(t, cmd, c, m);
        if (cmd is TestCmd.Counter_IncrementBy("1")) m.Cmds.CounterIncrementBy("10");   // a follow-up of a command that changed the model
    }, model: Shelf());
    chained.Cmds.CounterIncrementBy("1");
    chained.Run();
    Eq(1L, chained.Log[1].CauseGen, "pushed by generation 1");
    Eq(11L, CountOf(chained.Model), "both ran");
});

Run("Tree: new nodes are their parent's last child; a node is its id, string and links; reads are total", () =>
{
    var (t, lists, a, b) = ShelfWithItems();
    Eq("title item item", Kids(lists), "children in order");
    Eq(lists, a.Parent, "its parent");
    Eq(b, t.FromId(b.Id), "found by its id");
    Eq((ModelNode?)null, t.FromId(new NodeId(999)), "an id never given: nil");
    Eq(a, t.Child(lists, N.Item), "the first of a string");
    Eq(b, NextNamed(a), "the next of its string, past others");
    Eq((ModelNode?)null, NextNamed(b), "none past the last");
    Eq("plum", t.ValueOf(t.Child(b, N.Name)?.First), "an atom's string");
    Eq("", t.ValueOf(null), "null's: empty");
    Eq(0L, IntOf(t.Child(b, N.Name)), "read as a number when it is none: the zero value");
    Eq((ModelNode?)null, t.Child(t.Child(null, N.Lists), N.Item), "null's children: null, all the way down");
    Eq(lists, Above(t.Child(a, N.Name), N.Lists), "the nearest above of a string");
});

Run("Tree: released, a node and all under it are gone, their ids stale for good; the nodes reused with new ids", () =>
{
    var (t, lists, a, b) = ShelfWithItems();
    var (idA, idName) = (a.Id, Kid(a, N.Name).Id);
    int live = t.ById.Count;
    t.ReleaseModelNode(a);
    Eq((false, false), ((t.FromId(idA) is not null), (t.FromId(idName) is not null)), "it and its child: gone");
    Eq(live - 3, t.ById.Count, "all three: it, its child, and the atom its child says");
    Eq("title item", Kids(lists), "out of its parent's children");
    var c = New(t, lists, N.Item);
    Eq(true, c.Id.Value > idName.Value, "a node from the pool gets an id never given");
    Eq("item", c.Value, "and holds its own string, not the one released");
    Eq((ModelNode?)null, t.FromId(idA), "and the old id still finds nothing");
    t.ReleaseModelNode(t.Root);
    Eq(true, (t.FromId(t.Root.Id) is not null), "the root is never released");
});

Run("Tree: a move takes a node and all under it to another parent", () =>
{
    var (t, lists, a, b) = ShelfWithItems();
    var other = New(t, Subtree(t, N.Shelf), N.Lists);
    Move(t, b, other);
    Eq(("title item", "item"), (Kids(lists), Kids(other)), "moved");
    Eq("plum", TextOf(t.Child(b, N.Name)), "its children with it");
    Move(t, a, other);
    Eq("item item", Kids(other), "the last of its new parent");
});

Run("Tree: one root, its children subtrees: scratch built in, the app's made under it", () =>
{
    var t = Shelf();
    Eq("scratch", Kids(Nodes.NewModel(N.Meta).Root), "a new model: the root, scratch alone under it");
    Eq("scratch shelf", Kids(t.Root), "the app's after it");
    Eq(t.Root.First, Subtree(t, Nodes.Scratch), "scratch: the root's first child");
});

Run("Tree: the children of a string, met by a foreach; one released while met is passed safely", () =>
{
    var (t, lists, a, b) = ShelfWithItems();
    var names = new List<string>();
    foreach (var item in t.Children(lists, N.Item)) names.Add(TextOf(t.Child(item, N.Name)));
    Eq("pear plum", string.Join(" ", names), "each of the string, in order; the title passed by");
    foreach (var item in t.Children(lists, N.Item)) t.ReleaseModelNode(item);
    Eq("title", Kids(lists), "every one released as it was met");
    Eq(0, NamedCount(t.Children(null, N.Item)), "a null parent's: none");
});

Run("Tree: scratch keeps what is looked up: a top-level scratch node no lookup touched since the last prune goes at it", () =>
{
    var (t, _, a, _) = ShelfWithItems();
    var scratch = Subtree(t, Nodes.Scratch);
    var menu = New(t, scratch, N.Count, CmdArgs.StringFromNodeId(a.Id));
    var time = New(t, scratch, N.Name);
    New(t, time, N.Title);
    t.PruneScratch();
    Eq("count name", Kids(scratch), "made since the last prune: made is touched");
    t.ChildFor(scratch, N.Count, CmdArgs.StringFromNodeId(a.Id));
    t.PruneScratch();
    Eq("count", Kids(scratch), "the one looked up kept; the other let go, its subtree with it");
    t.FromId(menu.Id);
    t.PruneScratch();
    Eq("count", Kids(scratch), "found by its id: touched too");
    t.Child(t.Root, N.Shelf);
    t.PruneScratch();
    Eq("", Kids(scratch), "nothing looked it up: gone; a lookup outside scratch touches nothing there");
    Eq("scratch shelf", Kids(t.Root), "the subtrees are never pruned");
});

Run("Tree: state kept for another node is found by its string and what its first child holds (#50), made when there is none", () =>
{
    var (t, _, a, b) = ShelfWithItems();
    var scratch = Subtree(t, Nodes.Scratch);
    var forA = ChildForOrNew(t, scratch, N.Count, a.Id);
    ChildForOrNew(t, scratch, N.Count, b.Id);
    Eq(forA, t.ChildFor(scratch, N.Count, CmdArgs.StringFromNodeId(a.Id)), "found by the node it is for");
    Eq(forA, ChildForOrNew(t, scratch, N.Count, a.Id), "made once");
    Eq(a.Id, CmdArgs.NodeIdFromString(t.ValueOf(forA.First)), "its atom names the node");
    Eq(2, ChildCount(scratch), "one each");
});

Run("Metadata: a node's by its string; a child named as one of its parent's parameters is described by the parameter", () =>
{
    var (t, lists, a, _) = ShelfWithItems();
    var bitmap = New(t, lists, N.Bitmap);
    var w = New(t, bitmap, "w", "540");
    Eq("What it is called.", Nodes.MetaOf(t, Kid(a, N.Name)).Description, "its string's");
    Eq("Its width.", Nodes.MetaOf(t, w).Description, "a parameter's: its parent name's");
    Eq(NodeMeta.None, Nodes.MetaOfChild(t, bitmap, "depth"), "a name no parameter has, and the app has none for");
});

Run("node.set, node.new, node.delete, node.move: built-ins over strings, sent as lines; a set written as given", () =>
{
    var model = new Commands<Context>((_, _, in _, _) => { }, model: Shelf());
    var t = model.Model;
    var shelf = Subtree(t, N.Shelf);
    var lists = New(t, shelf, N.Lists);
    OpInfo[] ops = [.. TestCmdOps.All, .. BuiltinCmd.Ops];
    void Send(string line)
    {
        var cmd = CmdText.FromLine(line, ops, out var why);
        Eq("", why, line);
        model.Push(cmd!);
        model.Run();
    }

    Send($"node.new {lists.Id} item");
    var item = Kid(lists, N.Item);
    Eq(true, item.Parent == lists && item.First is null, "node.new: made, the last child, no value");
    Send($"node.new {item.Id} name pear");
    Eq("pear", TextOf(t.Child(item, N.Name)), "node.new with a value: an atom under it");
    var name = Kid(item, N.Name);
    Send($"node.set {name.First!.Id} \"two words\"");
    Eq("two words", TextOf(name), "node.set: the atom's string");
    model.SetNode(name.First!.Id, "plum");
    model.Run();
    Eq("plum", TextOf(name), "pushed by code");
    Eq(true, model.Log[^1].Cmd is BuiltinCmd.Node_Set, "logged as the library's");
    Eq($"node.set \"{name.First!.Id}\" plum", CmdText.LineOf(model.Log[^1].Cmd, ops), "its line");
    model.SetNode(name.Id, "label");                    // a named value's own string: renamed
    model.Run();
    Eq(("label", "plum"), (Kids(item), TextOf(name)), "a node's own string, whatever it holds");
    model.SetNode(new NodeId(9999), "x");                // a node gone
    model.Run();
    Eq(true, model.Refusals[^1].Contains("no such node"), "a node gone: refused");
    model.SetNode(shelf.Id, "other");                    // a subtree's name is the app's setup's
    model.Run();
    Eq((true, "shelf"), (model.Refusals[^1].Contains("the app's setup names it"), shelf.Value), "a subtree: refused");

    var other = New(t, shelf, N.Lists);
    Send($"node.move {item.Id} {other.Id}");
    Eq(other, item.Parent, "node.move");
    var gone = item.Id;
    Send($"node.delete {gone}");
    Eq(false, (t.FromId(gone) is not null), "node.delete");
    model.Push(CmdText.FromLine($"node.delete {shelf.Id}", ops, out _)!);
    model.Run();
    Eq(true, (t.FromId(shelf.Id) is not null), "a subtree: not deleted");
});

Run("ModelText: an outline, a node a line, ids, a named value on one line with its atom's id; saved without ids, read back the same", () =>
{
    var (t, lists, a, _) = ShelfWithItems();
    Say(t, Kid(a, N.Name), "apple");
    var text = new System.Text.StringBuilder();
    ModelText.Write(text, t, lists, new ModelText.Outline());
    var said = text.ToString();
    Eq(true, said.StartsWith($"lists #{lists.Id.Value} {{\n  title #"), $"a line each, its id, children braced: {said}");
    var name = Kid(a, N.Name);
    Eq(true, said.Contains($"name #{name.Id.Value}: apple #{name.First!.Id.Value}\n"), $"a named value, its atom's id after it: {said}");
    text.Clear();
    ModelText.Write(text, t, lists, new ModelText.Outline(Depth: 0));
    Eq($"lists #{lists.Id.Value} {{ … 3 }}\n", text.ToString(), "past its depth: how many under it");
    text.Clear();
    ModelText.Write(text, t, t.Child(a, N.Name), new ModelText.Outline(Describe: true));
    Eq(true, text.ToString().Contains("// Name: What it is called."), $"described: {text}");

    var saved = ModelText.Save(t, Subtree(t, N.Shelf));
    Eq(false, saved.Contains('#'), "saved: no ids");
    var copy = Shelf();
    Eq("", ModelText.Load(copy, Subtree(copy, N.Shelf), saved), "read back");
    Eq(saved, ModelText.Save(copy, Subtree(copy, N.Shelf)), "the same text again");
    Eq("apple", TextOf(t.Child(Kid(Kid(Subtree(copy, N.Shelf), N.Lists), N.Item), N.Name)), "its values");
    var outlined = Shelf();
    Eq("", ModelText.Load(outlined, Subtree(outlined, N.Shelf), said), "an outline reads too: its ids passed over");
    Eq(ModelText.Save(t, lists), ModelText.Save(outlined, Kid(Subtree(outlined, N.Shelf), N.Lists)), "the same nodes");
    Eq(true, ModelText.Load(copy, Subtree(copy, Nodes.Scratch), "item: \"open") is { } why && why.StartsWith("line 1:"), "a quote not closed: why, by its line");
    Eq(true, ModelText.Load(copy, Subtree(copy, Nodes.Scratch), "item {\n").Length > 0, "braces left open: said");
});

Run("Tree: scratch's ids count down from -1, apart from the rest: drawing takes no id a command's node would have had", () =>
{
    var drawn = Shelf();
    var quiet = Shelf();
    var first = New(drawn, Subtree(drawn, N.Shelf), N.Lists);
    var x = New(drawn, Subtree(drawn, Nodes.Scratch), N.Count, "1");
    var second = New(drawn, Subtree(drawn, N.Shelf), N.Lists);
    New(quiet, Subtree(quiet, N.Shelf), N.Lists);
    var again = New(quiet, Subtree(quiet, N.Shelf), N.Lists);
    Eq(true, x.Id.Value < 0 && Subtree(drawn, Nodes.Scratch).Id.Value < 0, $"scratch's below 0: {x.Id}");
    Eq(again.Id, second.Id, "the shelf node's id whether scratch was drawn or not");
    Eq(true, first.Id.Value > 0, "the rest's above 0");
    Eq(true, NodeId.TryParse("#-7", out var back) && back == new NodeId(-7), "#-7 reads");
    Eq(x, drawn.FromId(x.Id), "found by its id");
});

Run("Model: a replay of the log gives the logged nodes the ids they had, whatever scratch was drawn", () =>
{
    var live = new Commands<Context>(Count, model: Shelf());
    live.Cmds.CounterScratch();   // scratch first: its node takes no id the count would have had
    live.Cmds.CounterIncrementBy("2");
    live.Run();
    var replayed = new Commands<Context>(Count, model: Shelf());
    foreach (var entry in live.Log) replayed.Push(entry.Cmd, entry.Ctx);
    replayed.Run();
    var (a, b) = (Kid(Subtree(live.Model, N.Shelf), N.Count), Kid(Subtree(replayed.Model, N.Shelf), N.Count));
    Eq((a.Id, 2L), (b.Id, IntOf(b)), "the same id, the same value");
});

Run("Model: a replay of the log's lines, sent again as text, gives the same tree", () =>
{
    var live = new Commands<Context>(Count, model: Shelf());
    OpInfo[] ops = [.. TestCmdOps.All, .. BuiltinCmd.Ops];
    var lists = New(live.Model, Subtree(live.Model, N.Shelf), N.Lists);
    live.Push(new BuiltinCmd.Node_New { Node = CmdArgs.StringFromNodeId(lists.Id), Name = "two words", Value = "a \"quoted\" {value}" });
    live.Cmds.CounterIncrementBy("7");
    live.Run();
    var replayed = new Commands<Context>(Count, model: Shelf());
    New(replayed.Model, Subtree(replayed.Model, N.Shelf), N.Lists);   // the same setup
    foreach (var entry in live.Log)
    {
        var line = CmdText.LineOf(entry.Cmd, ops);
        replayed.Push(CmdText.FromLine(line, ops, out var why) ?? throw new Exception($"{line}: {why}"));
    }
    replayed.Run();
    Eq(ModelText.Save(live.Model, Subtree(live.Model, N.Shelf)), ModelText.Save(replayed.Model, Subtree(replayed.Model, N.Shelf)), "the same text");
});

Run("node.new, node.delete, node.move, node.set: only in a subtree outside scratch, never a subtree itself; refused, they say why", () =>
{
    var (t, lists, a, b) = ShelfWithItems();
    var model = new Commands<Context>((_, _, in _, _) => { }, model: t);
    var scratch = Subtree(t, Nodes.Scratch);
    var drawn = New(t, scratch, N.Item);
    static string S(NodeId id) => CmdArgs.StringFromNodeId(id);
    model.Push(new BuiltinCmd.Node_New { Node = S(scratch.Id), Name = N.Item });                    // scratch is drawing's
    model.Push(new BuiltinCmd.Node_Set { Node = S(scratch.Id), Value = "x" });                     // a subtree's name is the setup's
    model.Push(new BuiltinCmd.Node_Delete { Node = S(drawn.Id) });                                 // scratch's
    model.Push(new BuiltinCmd.Node_Move { Node = S(drawn.Id), To = S(lists.Id) });                 // scratch into shelf
    model.Push(new BuiltinCmd.Node_Move { Node = S(b.Id), To = S(lists.Id), After = S(b.Id) });     // after itself
    model.Push(new BuiltinCmd.Node_Move { Node = S(b.Id), To = S(lists.Id), After = S(new NodeId(9999)) });   // after a node gone
    model.Push(new BuiltinCmd.Node_Delete { Node = S(Subtree(t, N.Shelf).Id) });                    // a subtree itself
    model.Push(new BuiltinCmd.Node_Move { Node = S(b.Id), To = S(Subtree(t, N.Shelf).Id), After = S(a.Id) });   // after a child of another parent
    model.Push(new BuiltinCmd.Node_Move { Node = S(lists.Id), To = S(Kid(a, N.Name).Id) });         // under itself
    model.Push(new BuiltinCmd.Node_New { Node = S(t.Root.Id), Name = "theme" });                    // a subtree: the app's setup makes them
    model.Run();
    Eq(10, model.Refusals.Count, string.Join("\n", model.Refusals));
    Eq((0L, "title item item", 1, "scratch"), (model.Model.Gen, Kids(lists), ChildCount(scratch), scratch.Value), "nothing changed");
    Eq(true, model.Refusals[0].Contains("subtree scratch") && model.Refusals[1].Contains("the app's setup names it"), model.Refusals[0] + " | " + model.Refusals[1]);
    model.Refusals.Clear();
    model.Push(new BuiltinCmd.Node_New { Node = S(lists.Id), Name = "two words" });
    model.Push(new BuiltinCmd.Node_Move { Node = S(b.Id), To = S(lists.Id), After = S(a.Id) });
    model.Run();
    Eq((0, "title item item two words"), (model.Refusals.Count, Kids(lists)), "allowed: made (any string), moved");
});

Run("Text: a tree saved, loaded and saved again reads the same: flags, named values, a container with only a flag (braces, the metadata's), a container holding one, an atom beside parts", () =>
{
    var t = Nodes.NewModel([new NodeMeta { Name = "panel", Container = true }]);
    var shelf = New(t, t.Root, "shelf");
    var panel = New(t, shelf, "panel");
    New(t, panel, "selected");
    var page = New(t, shelf, "page");
    New(t, page, "selected");
    New(t, page, "title", "Cases");
    New(t, page, "fmt", "RGBA8");
    var time = New(t, shelf, "player_time");
    New(t, time, CmdArgs.StringFromNodeId(page.Id));
    New(t, time, "start_frame", "338");
    var holder = New(t, shelf, "holder");   // a container holding one container: braces, both
    var inner = New(t, holder, "panel");
    New(t, inner, "title", "x");
    var saved = ModelText.Save(t, shelf);
    Eq(true, saved.Contains("panel {\n  selected\n}") && saved.Contains("holder {\n  panel {\n    title: x\n  }\n}"), saved);
    Eq(true, saved.Contains("page {\n  selected\n  title: Cases\n  fmt: RGBA8\n}"), saved);
    Eq(true, saved.Contains($"player_time {{\n  \"#{page.Id.Value}\"\n  start_frame: 338\n}}"), saved);
    var other = New(t, t.Root, "other");
    Eq("", ModelText.Load(t, other, saved), "it reads");
    Eq(saved, ModelText.Save(t, other), "saved again: the same text");
    Eq((true, "Cases"), (t.Child(Kid(other, "page"), "selected") is not null, TextOf(Kid(Kid(other, "page"), "title"))), "a flag and a named value, as they were");
});

Run("Text: awkward strings are quoted with escapes and read back as they were: save, load, save gives the same text", () =>
{
    string[] awkward =
    [
        "", " ", "two words", " lead", "trail ", "a:b", ":", "{", "}", "{}", "#7", "a#b", "#", "say \"hi\"", "\"",
        "line\nbreak", "tab\there", "return\r", "back\\slash", "\\", "//not a comment", "/", "ünïcode ✓", "plain_word", "-3.5",
    ];
    var t = Nodes.NewModel();
    var shelf = New(t, t.Root, "shelf");
    foreach (var s in awkward)
    {
        New(t, shelf, "value", s);           // a named value saying it
        New(t, shelf, s);                    // an atom alone
        var box = New(t, shelf, s);          // a container named by it
        New(t, box, s);
        New(t, box, s, s);
    }
    var saved = ModelText.Save(t, shelf);
    var other = New(t, t.Root, "other");
    Eq("", ModelText.Load(t, other, saved), "it reads");
    Eq(saved, ModelText.Save(t, other), "saved again: the same text");
    var (x, y) = (shelf.First, other.First);
    for (; x is not null && y is not null; x = x.Next, y = y.Next)
        Eq($"{x.Value}|{Kids(x)}", $"{y.Value}|{Kids(y)}", "each node's string, as it was");
    Eq((ModelNode?)null, x ?? y, "as many nodes");
    Eq(true, saved.Contains("value: \"two words\"\n") && saved.Contains("value: \"say \\\"hi\\\"\"\n") && saved.Contains("value: \"line\\nbreak\"\n"), saved);
    Eq(true, saved.Contains("value: plain_word\n") && saved.Contains("value: -3.5\n") && saved.Contains("value: back\\slash\n"), "a string that reads back bare: as it is");
    Eq(true, saved.Contains("value: \"\"\n") && saved.Contains("\"//not a comment\"\n"), "empty, and a comment's start: quoted");
});

Run("ModelText: new Outline() is every default; past its depth, how many under it", () =>
{
    var (t, lists, a, _) = ShelfWithItems();
    var text = new System.Text.StringBuilder();
    ModelText.Write(text, t, lists, new ModelText.Outline());
    Eq(true, text.ToString().Contains($"name #{Kid(a, N.Name).Id.Value}: pear #"), $"ids, all of it: {text}");
    text.Clear();
    ModelText.Write(text, t, lists, new ModelText.Outline(Depth: 0));
    Eq($"lists #{lists.Id.Value} {{ … 3 }}\n", text.ToString(), "past its depth: how many under it");
});

Run("ModelText: a subtree's file read whole or not at all; saved whole, beside it first; comments skipped, a line that does not read refused by its number", () =>
{
    var (t, lists, _, _) = ShelfWithItems();
    var file = Path.Combine(Path.GetTempPath(), $"commands-tests-{Environment.ProcessId}.model");
    var theme = New(t, t.Root, "theme");
    New(t, theme, N.Count, "3");
    ModelText.SaveFile(t, theme, file);
    Eq((true, false), (File.Exists(file), File.Exists(file + ".new")), "written, nothing left beside it");
    File.WriteAllText(file, "// a comment\ncount: 4\ncount: \"5\n");
    Eq(true, ModelText.LoadFile(t, theme, file) is var why && why.Contains("line 3:"), $"refused by its line: {ModelText.LoadFile(t, theme, file)}");
    Eq(3L, IntOf(t.Child(theme, N.Count)), "the subtree as it was");
    File.WriteAllText(file, "// a comment\ncount: 4\n");
    Eq("", ModelText.LoadFile(t, theme, file), "reads");
    Eq((4L, 1), (IntOf(t.Child(theme, N.Count)), ChildCount(theme)), "in place of what it held");
    File.Delete(file);
});

Run("ModelText: a path, a root's name or a node's id, then children's strings or ids", () =>
{
    var (t, lists, a, b) = ShelfWithItems();
    Eq(lists, ModelText.NodeFromPath(t, "shelf/lists"), "by names");
    Eq(t.Child(b, N.Name), ModelText.NodeFromPath(t, $"shelf/lists/{b.Id}/name"), "an id among its children");
    Eq(a, ModelText.NodeFromPath(t, a.Id.ToString()), "an id alone");
    Eq((ModelNode?)null, ModelText.NodeFromPath(t, "shelf/nope"), "a name it has not: nil");
    Eq((ModelNode?)null, ModelText.NodeFromPath(t, $"shelf/{a.Id}"), "an id that is not a child there: nil");
});

Run("Context: a scope puts a context on top until it ends; one built from the top keeps what outer scopes set", () =>
{
    var (t, _, a, b) = ShelfWithItems();
    var model = new Commands<Context>((_, _, in _, _) => { }, model: t);
    Eq(true, model.GetCtx().Item.IsNone && model.GetCtx().View.IsNone, "empty to begin with");
    using (model.ContextScope(model.GetCtx() with { Item = a.Id, View = a.Id }))
    {
        using (model.ContextScope(model.GetCtx() with { ItemTo = b.Id }))
            Eq((a.Id, b.Id, a.Id), (model.GetCtx().Item, model.GetCtx().ItemTo, model.GetCtx().View), "inner: its own field, and the outer's");
        Eq(true, model.GetCtx().ItemTo.IsNone && model.GetCtx().Item == a.Id, "the inner ended: as the outer set it");
        using (model.ContextScope(model.GetCtx() with { Item = default }))
            Eq(true, model.GetCtx().Item.IsNone, "a scope may clear a field");
    }
    Eq(true, model.GetCtx().Item.IsNone, "every scope ended: empty");
    int Deep(int n) { using var _ = model.ContextScope(model.GetCtx() with { Item = n % 2 == 0 ? a.Id : b.Id }); return n == 0 ? (model.GetCtx().Item == a.Id ? 1 : 0) : Deep(n - 1); }
    Eq(1, Deep(80), "80 deep: past the stack's first size, grown");
    Eq(true, model.GetCtx().Item.IsNone, "and every one popped");
});

Run("Context: a command is queued with the top and its apply is given it; a follow-up runs in its context, or in a changed copy", () =>
{
    var (t, _, na, nb) = ShelfWithItems();
    var (a, b) = (na.Id, nb.Id);
    var ran = new List<string>();
    var model = new Commands<Context>((_, cmd, in ctx, push) =>
    {
        ran.Add($"{TestCmdOps.Of((TestCmd)cmd).Wire} {ctx.Item} {ctx.ItemFrom} {ctx.ItemTo}");
        if (cmd is TestCmd.Item_Swap) push.Push(new TestCmd.Item_Mark());                     // in the running command's context
        if (cmd is TestCmd.Item_Swap) push.Push(new TestCmd.Item_Mark(), ctx with { Item = ctx.ItemTo });   // in a changed copy
    }, model: t);
    using (model.ContextScope(model.GetCtx() with { Item = a }))
        model.Push(new TestCmd.Item_Mark());
    model.Push(new TestCmd.Item_Mark());   // outside every scope: none
    using (model.ContextScope(model.GetCtx() with { ItemFrom = a, ItemTo = b }))
        model.Push(new TestCmd.Item_Swap());
    model.Run();
    Eq(string.Join(" | ", [$"item.mark {a} #0 #0", "item.mark #0 #0 #0", $"item.swap #0 {a} {b}",
                           $"item.mark #0 {a} {b}", $"item.mark {b} {a} {b}"]),
       string.Join(" | ", ran), "each in the context it was pushed in");
    Eq(true, model.GetCtx().ItemFrom.IsNone, "after Run, the top is as it was");
});

Run("Context: a command is offered only where the context holds what it declares; one with no arguments is its own value", () =>
{
    var (t, _, a, _) = ShelfWithItems();
    var model = new Commands<Context>((_, _, in _, _) => { }, model: t, context: Context.Ops);
    var mark = TestCmdOps.Of(new TestCmd.Item_Mark());
    Eq("item:global::Bibui.Commands.NodeId:item", string.Join(",", mark.Context.Select(f => $"{f.Name}:{f.Type}:{f.Kind}")), "what it declares, by wire name, and the name of node it is");
    Eq(true, mark.Cmd is TestCmd.Item_Mark, "no arguments: the command itself");
    Eq(true, TestCmdOps.Of(new TestCmd.Counter_Set("1")).Cmd is null, "arguments: none");
    Eq(false, model.Offers(mark), "no item: not offered");
    using (model.ContextScope(model.GetCtx() with { Item = a.Id }))
        Eq(true, model.Offers(mark), "an item: offered");
    Eq(true, model.Offers(TestCmdOps.Of(new TestCmd.Counter_Reset())), "one that reads nothing: offered anywhere");
});

Run("Context: a field holds any type, not only a node: a key, named by its type (ShelfKey: Shelf)", () =>
{
    var t = Shelf();
    var seen = new List<int>();
    var model = new Commands<Context>((_, cmd, in ctx, _) => seen.Add(ctx.Shelf.Id), model: t, context: Context.Ops);
    var pick = TestCmdOps.Of(new TestCmd.Shelf_Pick());
    Eq("shelf:ShelfKey", string.Join(",", pick.Context.Select(f => $"{f.Name}:{f.Type}")), "what it declares, by wire name and type");
    model.Push(new TestCmd.Shelf_Pick());
    model.Run();
    Eq("0", string.Join(",", seen), "pushed without one: run as it is, its apply finding the zero key");
    seen.Clear();
    using (model.ContextScope(model.GetCtx() with { Shelf = new ShelfKey(3) }))
    {
        Eq(true, model.Offers(pick), "a shelf: offered");
        model.Push(new TestCmd.Shelf_Pick());
    }
    model.Run();
    Eq("3", string.Join(",", seen), "its apply reads the key from the context");
});

Run("Context: never on a line: the log writes a command's arguments only; the context it ran in is the app's, from its tree", () =>
{
    var (t, _, na, nb) = ShelfWithItems();
    var (a, b) = (na.Id, nb.Id);
    var model = new Commands<Context>((tree, _, in _, _) => SetChild(tree, Subtree(tree, N.Shelf), N.Count, "1"), model: t, context: Context.Ops);
    using (model.ContextScope(model.GetCtx() with { Item = a, ItemFrom = a, ItemTo = b }))
        model.Push(new TestCmd.Item_Swap());
    model.Run();
    var log = new System.Text.StringBuilder();
    CmdText.Log(log, model, [.. TestCmdOps.All, .. BuiltinCmd.Ops], 0);
    Eq($"gen {model.Model.Gen}: item.swap", log.ToString().Trim(), "its name, no context");

    model.SetContext(new Context { Item = a });
    Eq(a, model.GetCtx().Item, "the bottom of the stack: what a line sent runs in");
    using (model.ContextScope(model.GetCtx() with { Item = b })) Eq(b, model.GetCtx().Item, "a scope over it");
    Eq(a, model.GetCtx().Item, "and back");
});

Run("NodeId: written #1043, read back (with or without its #)", () =>
{
    var id = new NodeId(1043);
    Eq("#1043", id.ToString(), "its text");
    Eq(true, NodeId.TryParse("#1043", out var back) && back == id, "read back");
    Eq(true, NodeId.TryParse("1043", out back) && back == id, "and without its #");
    Eq(false, NodeId.TryParse("23#1043", out _), "a slot and an id: not an id");
    Eq(false, NodeId.TryParse("a7", out _), "not a number");
});

Run("CmdArgs: a number or a node's id to an argument's string and back, mirrored; a string that is none gives the zero value", () =>
{
    Eq("-7", CmdArgs.StringFromLong(-7), "a long");
    Eq(-7L, CmdArgs.LongFromString("-7"), "and back");
    Eq((0L, 0L, 0L), (CmdArgs.LongFromString("seven"), CmdArgs.LongFromString(""), CmdArgs.LongFromString("1.5")), "no long: 0");
    Eq("#9", CmdArgs.StringFromNodeId(new NodeId(9)), "a node's id, as the outline writes it");
    Eq((new NodeId(9), new NodeId(9)), (CmdArgs.NodeIdFromString("#9"), CmdArgs.NodeIdFromString("9")), "and back, with or without its #");
    Eq((NodeId.None, NodeId.None), (CmdArgs.NodeIdFromString("x"), CmdArgs.NodeIdFromString("")), "no id: none");
    Eq("0.25", CmdArgs.StringFromDouble(0.25), "a double");
    Eq((0.25, 0.0), (CmdArgs.DoubleFromString("0.25"), CmdArgs.DoubleFromString("half")), "and back; no double: 0");
    Eq(("true", "false"), (CmdArgs.StringFromBool(true), CmdArgs.StringFromBool(false)), "a bool");
    Eq((true, false, false), (CmdArgs.BoolFromString("true"), CmdArgs.BoolFromString("false"), CmdArgs.BoolFromString("yes")), "and back; anything but true: false");
    Eq("#aaffaaff", CmdArgs.StringFromU32Hex(0xaaffaaff), "a u32 in hex, after a #");
    Eq((0xaaffaaffu, 0xffu), (CmdArgs.U32HexFromString("#aaffaaff"), CmdArgs.U32HexFromString("#ff")), "and back");
    Eq((0u, 0u, 0u), (CmdArgs.U32HexFromString("aaffaaff"), CmdArgs.U32HexFromString("#xyz"), CmdArgs.U32HexFromString("#aaffaaff0")), "no #, not hex, too long: 0");
});

Run("Tree: a state struct read from a subtree, updated a few times, written back: the subtree says what the struct says", () =>
{
    var t = Nodes.NewModel([]);
    var theme = t.ModelNodeFromParent(t.Root, "theme");
    Eq("", ModelText.Load(t, theme, """
        background: "#14141aff"
        font: Inter
        font_size: 13
        """), "the theme as saved");

    // as an app's frame does: the struct from the tree at its start, edits on the struct, the struct back at its end
    var state = (
        Background: CmdArgs.U32HexFromString(t.ValueOfChild(theme, "background")),
        Font: t.ValueOfChild(theme, "font"),
        FontSize: CmdArgs.LongFromString(t.ValueOfChild(theme, "font_size")),
        Shadows: CmdArgs.BoolFromString(t.ValueOfChild(theme, "shadows")));
    Eq((0x14141affu, "Inter", 13L, false), state, "read: a missing value its zero value");

    state.Background = 0x3b82f6ff;
    state.FontSize += 2;
    state.FontSize += 1;
    state.Font = "Iosevka Term";
    state.Shadows = true;

    t.AddChildOrWrite(theme, "background", CmdArgs.StringFromU32Hex(state.Background));
    t.AddChildOrWrite(theme, "font", state.Font);
    t.AddChildOrWrite(theme, "font_size", CmdArgs.StringFromLong(state.FontSize));
    t.AddChildOrWrite(theme, "shadows", CmdArgs.StringFromBool(state.Shadows));

    Eq("""
        background: "#3b82f6ff"
        font: "Iosevka Term"
        font_size: 16
        shadows: true

        """.Replace("\r", ""), ModelText.Save(t, theme), "written back: each value in its place, the missing one added last");
});

Run("cmdgen: the table holds each command's wire name, label, description, contracts and arguments, all strings", () =>
{
    var set = TestCmdOps.ByWire("counter.increment_by")!;
    Eq("Add", set.Label, "its [Label]");
    Eq("Adds to the count.", set.Description, "its [Description]");
    Eq(OpFlags.None, set.Flags, "no contract");
    Eq(typeof(TestCmd.Counter_IncrementBy), set.Type, "its type");
    Eq("Amount:string:How much to add.", string.Join(',', set.Args.Select(a => $"{a.Name}:{a.Type}:{a.Description}")), "its argument");
    Eq("Text:string?:", string.Join(',', TestCmdOps.ByWire("counter.note")!.Args.Select(a => $"{a.Name}:{a.Type}:{a.Description}")), "one with a default may be left out");

    var reset = TestCmdOps.Of(new TestCmd.Counter_Reset());
    Eq(OpFlags.None, reset.Flags, "no contract");
    Eq(OpFlags.ReadOnly, TestCmdOps.ByWire("counter.peek")!.Flags, "[ReadsOnly]");

    var bare = TestCmdOps.ByWire("counter.set")!;
    Eq("Counter set", bare.Label, "a label made from the name, without [Label]");
    Eq("", bare.Description, "no description");
    Eq("", bare.Arg("Value")!.Description, "an argument without one");

    Eq(reset, TestCmdOps.ByLabel("Reset"), "by label");
    Eq(reset, TestCmdOps.ByType(typeof(TestCmd.Counter_Reset)), "by type");
    Eq(null, TestCmdOps.ByWire("counter.nope"), "an unknown wire name");
    Eq(12, TestCmdOps.All.Length, "every command");
});

Run("CmdText: a command is a line, its name and its string arguments in order, quoted as the text form quotes; the app's and the library's alike; written as read", () =>
{
    OpInfo[] ops = [.. TestCmdOps.All, .. BuiltinCmd.Ops];
    Eq(new TestCmd.Counter_IncrementBy("4"), CmdText.FromLine("counter.increment_by 4", ops, out _), "the app's");
    Eq(new TestCmd.Counter_IncrementBy("4"), CmdText.FromLine("  counter.increment_by \t \"4\"  ", ops, out _), "spaces around, a quoted argument");
    var set = CmdText.FromLine("node.set #4 \"two words\"", ops, out _) as BuiltinCmd.Node_Set;
    Eq("#4|two words", set is null ? "none" : $"{set.Node}|{set.Value}", "the library's, an id as the outline writes it");
    Eq("node.set \"#4\" \"two words\"", CmdText.LineOf(set!, ops), "written back, each string by the text form's rule");
    Eq(set, CmdText.FromLine(CmdText.LineOf(set!, ops), ops, out _), "and read again: the same command");
    Eq("counter.point \"#9\"", CmdText.LineOf(new TestCmd.Counter_Point("#9"), ops), "a node's id");
    Eq("counter.reset", CmdText.LineOf(new TestCmd.Counter_Reset(), ops), "none");
    Eq(new TestCmd.Counter_Note(""), CmdText.FromLine("counter.note", ops, out _), "one left out that may be: \"\"");
    Eq("counter.note \"\"", CmdText.LineOf(new TestCmd.Counter_Note(""), ops), "written: an empty string, quoted");
    foreach (var awkward in (string[])["", "a:b", "{ }", "say \"hi\"", "line\nbreak", "//x", "#", "back\\slash"])
    {
        var note = new TestCmd.Counter_Note(awkward);
        Eq(note, CmdText.FromLine(CmdText.LineOf(note, ops), ops, out _), $"read back: {CmdText.LineOf(note, ops)}");
    }

    Eq(null, CmdText.FromLine("counter.increment_by", ops, out var why), "an argument left out it needs");
    Eq("counter.increment_by needs Amount: How much to add.", why, "why, in the command's words");
    Eq(null, CmdText.FromLine("counter.increment_by 1 2", ops, out why), "too many");
    Eq("counter.increment_by takes 1 arguments: Amount.", why, "why");
    Eq(null, CmdText.FromLine("counter.nope", ops, out why), "no such command");
    Eq("counter.nope: no command of this app.", why, "why");
    Eq(null, CmdText.FromLine("counter.set \"4", ops, out why), "a quote not closed");
    Eq("counter.set: argument 1: a quote is not closed.", why, "why");
    Eq(null, CmdText.FromLine("   ", ops, out why), "no name");
});

//- the tree as a test writes it: a node from its parent, a named value with its atom

// A node holding name, the last child of parent; with a value, an atom under it holding that.
static ModelNode New(Model t, ModelNode parent, string name, string? value = null)
{
    var node = t.ModelNodeFromParent(parent, name);
    if (value is not null) t.ModelNodeFromParent(node, value);
    return node;
}

static ModelNode Subtree(Model t, string name) => t.Child(t.Root, name) ?? throw new Exception($"no subtree {name}");

// What a named value says: its atom's string, as text or as a number.
static string TextOf(ModelNode? node) => node?.First?.Value ?? "";
static long IntOf(ModelNode? node) => CmdArgs.LongFromString(TextOf(node));

// A named value made to say value: its atom's string set, or its atom made.
static void Say(Model t, ModelNode node, string value)
{
    if (node.First is { } atom) atom.Value = value;
    else t.ModelNodeFromParent(node, value);
}

static int NamedCount(NamedChildren children)
{
    int n = 0;
    foreach (var _ in children) n++;
    return n;
}

static int ChildCount(ModelNode node)
{
    int n = 0;
    for (var c = node.First; c is not null; c = c.Next) n++;
    return n;
}

// A node's first child of a string, read without a store (stamps nothing).
static ModelNode? FirstOf(ModelNode? parent, string name)
{
    foreach (var c in new NamedChildren(parent?.First, name)) return c;
    return null;
}

static ModelNode? NextNamed(ModelNode node)
{
    for (var c = node.Next; c is not null; c = c.Next)
        if (c.Value == node.Value) return c;
    return null;
}

static ModelNode? Above(ModelNode? node, string name)
{
    for (; node is not null; node = node.Parent)
        if (node.Value == name) return node;
    return null;
}

// A child a test knows is there.
static ModelNode Kid(ModelNode? parent, string name) => FirstOf(parent, name) ?? throw new Exception($"no {name} under {parent?.Value}");

static ModelNode ChildOrNew(Model t, ModelNode parent, string name) => t.Child(parent, name) ?? New(t, parent, name);

static void SetChild(Model t, ModelNode parent, string name, string value) => Say(t, ChildOrNew(t, parent, name), value);

static ModelNode ChildForOrNew(Model t, ModelNode parent, string name, NodeId key) =>
    t.ChildFor(parent, name, CmdArgs.StringFromNodeId(key)) ?? New(t, parent, name, CmdArgs.StringFromNodeId(key));

// a move as a test makes it: out of its parent's list, the last of the new one
static void Move(Model t, ModelNode node, ModelNode parent)
{
    var from = node.Parent!;
    Dll.Remove(ref from.First, ref from.Last, node);
    Dll.PushBack(ref parent.First, ref parent.Last, node);
    node.Parent = parent;
}

Console.WriteLine($"\nResults: {passed} passed, {failed} failed");
return failed == 0 ? 0 : 1;

sealed class Log
{
    public readonly List<string> Ran = [];
}

[CommandSet]
public abstract partial record TestCmd
{
    [Label("Add"), Description("Adds to the count.")]
    public sealed record Counter_IncrementBy([Description("How much to add.")] string Amount) : TestCmd;

    [Label("Reset"), Description("Sets the count to zero.")]
    public sealed record Counter_Reset : TestCmd;

    // No [Label], no [Description]: cmdgen warns (CMDGEN5), and the table makes do.
    public sealed record Counter_Set(string Value) : TestCmd;

    [Description("Reads the count.")]
    [ReadsOnly]
    public sealed record Counter_Peek : TestCmd;

    [Description("Writes the count into scratch: an unlogged root.")]
    public sealed record Counter_Scratch : TestCmd;

    [Description("Not handled anywhere: cmdgen warns (CMDGEN4).")]
    public sealed record Counter_Unused : TestCmd;

    [Description("Carries a node's id, as the outline writes it.")]
    public sealed record Counter_Point(string At) : TestCmd;

    [Description("Carries a text that may be left out.")]
    public sealed record Counter_Note(string Text = "") : TestCmd;

    [Description("Marks the item the context is about.")]
    [Context.DependsOn(N.Item)]
    public sealed record Item_Mark : TestCmd;

    [Description("Swaps two items: the context's from and to.")]
    [Context.DependsOn(N.Item, Role.From), Context.DependsOn(N.Item, Role.To)]
    public sealed record Item_Swap : TestCmd;

    [Description("Picks the shelf the context is about: a key of a layer's, not a node.")]
    [Context.DependsOn<ShelfKey>]
    public sealed record Shelf_Pick : TestCmd;

    [Description("Labels a shelf: the context's label, a text of the app's own context.")]
    [Context.DependsOn(nameof(Context.Label))]
    [Context.DependsOn(nameof(Context.Height))]
    public sealed record Shelf_Label : TestCmd;
}


// The shelf's names, and what each is: written by hand, as an app writes its own.
public static class N
{
    public const string Shelf = "shelf";
    public const string Count = "count";
    public const string Lists = "lists";
    public const string Title = "title";
    public const string Item = "item";
    public const string Name = "name";
    public const string Bitmap = "bitmap";

    public static readonly NodeMeta[] Meta =
    [
        new() { Name = Shelf, Label = "Shelf", Description = "The tests' logged root: what a shelf holds." },
        new() { Name = Count, Label = "Count", Description = "A count: the tests' apply's." },
        new() { Name = Lists, Label = "Lists", Description = "The items, in order, and a title among them." },
        new() { Name = Title, Label = "Title", Description = "What the list is called." },
        new() { Name = Item, Label = "Shelf item", Description = "An item.", Row = [TestCmdOps.Of(new TestCmd.Item_Mark())] },
        new() { Name = Name, Label = "Name", Description = "What it is called." },
        new() { Name = Bitmap, Label = "Bitmap", Description = "A picture.", Params = [new() { Name = "w", Description = "Its width." }, new() { Name = "h", Description = "Its height." }, new() { Name = "fmt", Description = "Its format." }] },
    ];
}

// A layer's own key, as the context test picks one: a shelf's.
public readonly record struct ShelfKey(int Id);

// The context's fields of the tests' own, named by the commands that read them.
#pragma warning disable CS0282   // its fields in two parts, in no set order: nothing depends on its layout
public readonly partial record struct Context
{
    public string Label { get; init; }
    public long Height { get; init; }
}
#pragma warning restore CS0282

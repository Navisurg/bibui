// Bibui.Models as an app uses it: the command set below is run through cmdgen before this
// compiles, and the tests read what it wrote, and run a Model of it; and the model's tree of nodes.
//
//   dotnet run --project tests/commands-tests

using System.ComponentModel;
using Bibui.Models;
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
    var model = Listening((tree, cmd, in _, m) =>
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
    var model = Listening((tree, cmd, in _, push) => push.Output($"ran {TestCmdOps.Of((TestCmd)cmd).Wire}\n"));
    model.Cmds.CounterReset();
    model.Cmds.CounterIncrementBy("2");
    model.Run();
    Eq((2L, 2), (model.Gen, model.Log.Count), "every command: a generation and the log, whatever it wrote");
    Eq("ran counter.reset\nran counter.increment_by\n", string.Concat(model.Outputs), "what each answered, in the order they ran");
    model.Outputs.Clear();
    model.Cmds.CounterReset();
    model.Run();
    Eq(1, model.Outputs.Count, "taken, then only the next run's");
});


Run("Model: lines from outside run with typed commands in the order pushed, by the set listening to their name, and are answered", () =>
{
    var answers = new List<string>();
    int held = 0;
    var model = Listening((m, cmd, in ctx, push) =>
    {
        // a note is held for one Run more, as a click spread over frames is
        if (cmd is TestCmd.Counter_Note && held++ == 0) push.Again();
        else if (cmd is TestCmd.Counter_Peek) push.Output("5\n");
        else Count(m, cmd, ctx, push);
    }, tree: Shelf());
    var threw = false;
    try { model.Listen([TestCmdOps.ByWire("counter.set")!], (_, _, in _, _) => { }); }
    catch (InvalidOperationException) { threw = true; }
    Eq(true, threw, "a name listened to twice fails at start");

    model.PushCmdString("counter.set 2");
    model.Cmds.CounterIncrementBy("3");
    model.PushCmdString("counter.peek");
    model.PushCmdString("counter.nope 1");
    model.PushCmdString("counter.set");
    model.PushCmdString($"node.set {Parse.StringFromNodeId(NodeId.None)} x");
    model.Run();
    while (model.TryTakeAnswer(out var a)) answers.Add(a);
    Eq("gen 1\n|gen 2\n5\n|refused: counter.nope: no such command.|refused: counter.set needs Value.|refused: node.set #0: no such node: it is gone, or never was.",
        string.Join('|', answers), "in order: a set, a read with its output, nobody's, one that does not read, a built-in refused");
    Eq((5L, 0, 0), (CountOf(model.Tree), model.Outputs.Count, model.Refusals.Count), "a line's output and refusals are its answer's alone");

    answers.Clear();
    model.PushCmdString("counter.note hi");
    model.Run();
    while (model.TryTakeAnswer(out var a)) answers.Add(a);
    Eq((0, false), (answers.Count, model.HasPending), "held by Again: no answer yet, nothing pending");
    model.Cmds.CounterIncrementBy("1");
    model.Run();
    while (model.TryTakeAnswer(out var a)) answers.Add(a);
    Eq("gen 4\n", string.Join('|', answers), "run again after what was pushed before this Run (the increment, gen 3), then published and answered");
});

// A model listening to the tests' set with apply, as an app makes one.
static Model<Context> Listening(Apply<Context> apply, Action? wake = null, ModelTree? tree = null, ContextOps<Context>? context = null)
{
    var model = new Model<Context>(wake, tree, context);
    model.Listen(TestCmdOps.All, apply);
    return model;
}

// The tests' names: what a shelf's nodes are called (N, below); its one subtree, shelf, made under the root as an app makes its own.
static ModelTree Shelf()
{
    var t = new ModelTree();
    New(t, t.Root, N.Shelf);
    return t;
}

// A count, as the tests' apply keeps it: a node `count` under shelf, its atom a number. Increment adds, set
// sets, reset pushes a set of 0 (a follow-up), peek reads and changes nothing, scratch writes only scratch.
static void Count(Model<Context> model, Cmd cmd, in Context ctx, Pushes<Context> m)
{
    var t = model.Tree;
    var count = ChildOrNew(t, Subtree(t, N.Shelf), N.Count);
    long n = IntOf(count);
    switch (cmd)
    {
        case TestCmd.Counter_IncrementBy(var amount): Say(t, count, Parse.StringFromLong(n + Parse.LongFromString(amount))); break;
        case TestCmd.Counter_Set(var value): Say(t, count, value); break;
        case TestCmd.Counter_Reset: m.Cmds.CounterSet("0"); break;
        case TestCmd.Counter_Scratch: SetChild(t, Subtree(t, "scratch"), N.Count, Parse.StringFromLong(n)); break;
        case TestCmd.Counter_Peek or TestCmd.Counter_Point or TestCmd.Counter_Note or TestCmd.Item_Mark or TestCmd.Item_Swap or TestCmd.Shelf_Pick or TestCmd.Shelf_Label: break;
    }
}

static long CountOf(ModelTree t) => IntOf(t.Child(Subtree(t, N.Shelf), N.Count));

// A shelf: lists under its root, its items, each with a name: what the tree tests read.
static (ModelTree T, ModelNode Lists, ModelNode A, ModelNode B) ShelfWithItems()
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
    var model = Listening((Model<Context> _, Cmd _, in Context _, Pushes<Context> _) => { }, wake: () => wakes++);
    model.Cmds.CounterReset();
    model.Cmds.CounterReset();
    Eq(2, wakes, "wakes");
});

Run("Model: every command publishes one generation and is logged, but a [ReadsOnly] one", () =>
{
    var model = Listening(Count, tree: Shelf());
    model.Cmds.CounterIncrementBy("2");
    model.Cmds.CounterPeek();
    model.Cmds.CounterIncrementBy("3");
    model.Run();
    Eq(2L, model.Gen, "two generations: the peek changes no model");
    Eq(2, model.Log.Count, "the peek not logged: a replay has nothing to run again");
    Eq(new TestCmd.Counter_IncrementBy("3"), model.Log[1].Cmd, "the second, made by the second increment");
    Eq(5L, CountOf(model.Tree), "the model now");
    model.Cmds.CounterSet("5");   // the same value: written again, nothing compared
    model.Run();
    Eq(3L, model.Gen, "a write is a write");
});

Run("Model: a command that writes only scratch is logged as any is: a replay runs it too", () =>
{
    var model = Listening(Count, tree: Shelf());
    model.Cmds.CounterIncrementBy("1");
    model.Cmds.CounterScratch();
    model.Run();
    Eq(2L, model.Gen, "both published");
    Eq("counter.increment_by,counter.scratch", string.Join(",", model.Log.Select(e => TestCmdOps.Of((TestCmd)e.Cmd).Wire)), "both in the log");
    Eq(1L, IntOf(Kid(Subtree(model.Tree, "scratch"), N.Count)), "scratch written");
});

Run("Model: a follow-up remembers the generation that pushed it", () =>
{
    var model = Listening(Count, tree: Shelf());
    model.Cmds.CounterIncrementBy("4");
    model.Run();
    model.Cmds.CounterReset();   // writes nothing itself, pushes Set(0)
    model.Run();
    Eq(3L, model.Gen, "the reset and the set each published");
    var set = model.Log[2];
    Eq(new TestCmd.Counter_Set("0"), set.Cmd, "the follow-up made generation 3");
    Eq(2L, set.CauseGen, "its cause: the reset, generation 2");

    var chained = Listening((t, cmd, in c, m) =>
    {
        Count(t, cmd, c, m);
        if (cmd is TestCmd.Counter_IncrementBy("1")) m.Cmds.CounterIncrementBy("10");   // a follow-up of a command that changed the model
    }, tree: Shelf());
    chained.Cmds.CounterIncrementBy("1");
    chained.Run();
    Eq(1L, chained.Log[1].CauseGen, "pushed by generation 1");
    Eq(11L, CountOf(chained.Tree), "both ran");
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
    Eq("scratch", Kids(new ModelTree().Root), "a new model: the root, scratch alone under it");
    Eq("scratch shelf", Kids(t.Root), "the app's after it");
    Eq(t.Root.First, Subtree(t, "scratch"), "scratch: the root's first child");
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
    var scratch = Subtree(t, "scratch");
    var menu = New(t, scratch, N.Count, Parse.StringFromNodeId(a.Id));
    var time = New(t, scratch, N.Name);
    New(t, time, N.Title);
    t.PruneScratch();
    Eq("count name", Kids(scratch), "made since the last prune: made is touched");
    t.ChildFor(scratch, N.Count, Parse.StringFromNodeId(a.Id));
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
    var scratch = Subtree(t, "scratch");
    var forA = ChildForOrNew(t, scratch, N.Count, a.Id);
    ChildForOrNew(t, scratch, N.Count, b.Id);
    Eq(forA, t.ChildFor(scratch, N.Count, Parse.StringFromNodeId(a.Id)), "found by the node it is for");
    Eq(forA, ChildForOrNew(t, scratch, N.Count, a.Id), "made once");
    Eq(a.Id, Parse.NodeIdFromString(t.ValueOf(forA.First)), "its atom names the node");
    Eq(2, ChildCount(scratch), "one each");
});

Run("node.set, node.new, node.delete, node.move: built-ins over strings, sent as lines; a set written as given", () =>
{
    var model = Listening((_, _, in _, _) => { }, tree: Shelf());
    var t = model.Tree;
    var shelf = Subtree(t, N.Shelf);
    var lists = New(t, shelf, N.Lists);
    OpInfo[] ops = [.. TestCmdOps.All, .. BuiltinCmd.Ops];
    void Send(string line)
    {
        var cmd = Parse.CmdFromString(line, ops, out var why);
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
    Eq($"node.set \"{name.First!.Id}\" plum", Parse.StringFromCmd(model.Log[^1].Cmd, ops), "its line");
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
    model.Push(Parse.CmdFromString($"node.delete {shelf.Id}", ops, out _)!);
    model.Run();
    Eq(true, (t.FromId(shelf.Id) is not null), "a subtree: not deleted");
});

Run("Text: written with ids, a node a line, a named value on one line with its atom's id; without, saved; either read back the same; one that does not read says why, by its line", () =>
{
    var (t, lists, a, _) = ShelfWithItems();
    Say(t, Kid(a, N.Name), "apple");
    var shelf = Subtree(t, N.Shelf);
    var said = Parse.StringFromModelNode(shelf, ids: true);
    Eq(true, said.StartsWith($"lists #{lists.Id.Value} {{\n  title #"), $"a line each, its id, children braced: {said}");
    var name = Kid(a, N.Name);
    Eq(true, said.Contains($"name #{name.Id.Value}: apple #{name.First!.Id.Value}\n"), $"a named value, its atom's id after it: {said}");

    var saved = Parse.StringFromModelNode(shelf, ids: false);
    Eq(false, saved.Contains('#'), "saved: no ids");
    var copy = Shelf();
    Eq("", Parse.ModelNodeFromString(copy, Subtree(copy, N.Shelf), saved), "read back");
    Eq(saved, Parse.StringFromModelNode(Subtree(copy, N.Shelf), ids: false), "the same text again");
    var outlined = Shelf();
    Eq("", Parse.ModelNodeFromString(outlined, Subtree(outlined, N.Shelf), said), "an outline reads too: its ids passed over");
    Eq(saved, Parse.StringFromModelNode(Subtree(outlined, N.Shelf), ids: false), "the same nodes");

    var scratch = Subtree(copy, "scratch");
    Eq("", Parse.ModelNodeFromString(copy, scratch, "// a comment\ncount: 4 // and one after\nflag a { b c }\n"), "comments passed over; a line's breaks are whitespace");
    Eq("count flag a", Kids(scratch), "every node read");
    Eq(true, Parse.ModelNodeFromString(copy, scratch, "// a comment\ncount: 4\ncount: \"5\n") is var why && why.StartsWith("line 3:"), $"a quote not closed, by its line: {why}");
    Eq(true, Parse.ModelNodeFromString(copy, scratch, "item {\n").Length > 0, "braces left open: said");
    Eq(true, Parse.ModelNodeFromString(copy, scratch, "item }\n").Length > 0, "a brace that closes nothing: said");
    Eq("count flag a", Kids(scratch), "nothing made by what did not read");
});

Run("Model: a replay of the log gives the logged nodes the ids they had", () =>
{
    var live = Listening(Count, tree: Shelf());
    live.Cmds.CounterScratch();
    live.Cmds.CounterIncrementBy("2");
    live.Run();
    var replayed = Listening(Count, tree: Shelf());
    foreach (var entry in live.Log) replayed.Push(entry.Cmd, entry.Ctx);
    replayed.Run();
    var (a, b) = (Kid(Subtree(live.Tree, N.Shelf), N.Count), Kid(Subtree(replayed.Tree, N.Shelf), N.Count));
    Eq((a.Id, 2L), (b.Id, IntOf(b)), "the same id, the same value");
});

Run("Model: a replay of the log's lines, sent again as text, gives the same tree", () =>
{
    var live = Listening(Count, tree: Shelf());
    OpInfo[] ops = [.. TestCmdOps.All, .. BuiltinCmd.Ops];
    var lists = New(live.Tree, Subtree(live.Tree, N.Shelf), N.Lists);
    live.Push(new BuiltinCmd.Node_New { Node = Parse.StringFromNodeId(lists.Id), Name = "two words", Value = "a \"quoted\" {value}" });
    live.Cmds.CounterIncrementBy("7");
    live.Run();
    var replayed = Listening(Count, tree: Shelf());
    New(replayed.Tree, Subtree(replayed.Tree, N.Shelf), N.Lists);   // the same setup
    foreach (var entry in live.Log)
    {
        var line = Parse.StringFromCmd(entry.Cmd, ops);
        replayed.Push(Parse.CmdFromString(line, ops, out var why) ?? throw new Exception($"{line}: {why}"));
    }
    replayed.Run();
    Eq(Parse.StringFromModelNode(Subtree(live.Tree, N.Shelf), ids: false), Parse.StringFromModelNode(Subtree(replayed.Tree, N.Shelf), ids: false), "the same text");
});

Run("node.new, node.delete, node.move, node.set: only in a subtree outside scratch, never a subtree itself; refused, they say why", () =>
{
    var (t, lists, a, b) = ShelfWithItems();
    var model = Listening((_, _, in _, _) => { }, tree: t);
    var scratch = Subtree(t, "scratch");
    var drawn = New(t, scratch, N.Item);
    static string S(NodeId id) => Parse.StringFromNodeId(id);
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
    Eq((0L, "title item item", 1, "scratch"), (model.Gen, Kids(lists), ChildCount(scratch), scratch.Value), "nothing changed");
    Eq(true, model.Refusals[0].Contains("subtree scratch") && model.Refusals[1].Contains("the app's setup names it"), model.Refusals[0] + " | " + model.Refusals[1]);
    model.Refusals.Clear();
    model.Push(new BuiltinCmd.Node_New { Node = S(lists.Id), Name = "two words" });
    model.Push(new BuiltinCmd.Node_Move { Node = S(b.Id), To = S(lists.Id), After = S(a.Id) });
    model.Run();
    Eq((0, "title item item two words"), (model.Refusals.Count, Kids(lists)), "allowed: made (any string), moved");
});

Run("Text: a tree saved, loaded and saved again reads the same: flags, named values, a node with only a flag (panel: selected), a container holding one, an atom beside parts", () =>
{
    var t = new ModelTree();
    var shelf = New(t, t.Root, "shelf");
    var panel = New(t, shelf, "panel");
    New(t, panel, "selected");
    var page = New(t, shelf, "page");
    New(t, page, "selected");
    New(t, page, "title", "Cases");
    New(t, page, "fmt", "RGBA8");
    var time = New(t, shelf, "player_time");
    New(t, time, Parse.StringFromNodeId(page.Id));
    New(t, time, "start_frame", "338");
    var holder = New(t, shelf, "holder");   // a container holding one container: braces, both
    var inner = New(t, holder, "panel");
    New(t, inner, "title", "x");
    var saved = Parse.StringFromModelNode(shelf, ids: false);
    Eq(true, saved.Contains("panel: selected\n") && saved.Contains("holder {\n  panel {\n    title: x\n  }\n}"), saved);
    Eq(true, saved.Contains("page {\n  selected\n  title: Cases\n  fmt: RGBA8\n}"), saved);
    Eq(true, saved.Contains($"player_time {{\n  \"#{page.Id.Value}\"\n  start_frame: 338\n}}"), saved);
    var other = New(t, t.Root, "other");
    Eq("", Parse.ModelNodeFromString(t, other, saved), "it reads");
    Eq(saved, Parse.StringFromModelNode(other, ids: false), "saved again: the same text");
    Eq((true, "Cases"), (t.Child(Kid(other, "page"), "selected") is not null, TextOf(Kid(Kid(other, "page"), "title"))), "a flag and a named value, as they were");
});

Run("Text: awkward strings are quoted with escapes and read back as they were: save, load, save gives the same text", () =>
{
    string[] awkward =
    [
        "", " ", "two words", " lead", "trail ", "a:b", ":", "{", "}", "{}", "#7", "a#b", "#", "say \"hi\"", "\"",
        "line\nbreak", "tab\there", "return\r", "back\\slash", "\\", "//not a comment", "/", "ünïcode ✓", "plain_word", "-3.5",
    ];
    var t = new ModelTree();
    var shelf = New(t, t.Root, "shelf");
    foreach (var s in awkward)
    {
        New(t, shelf, "value", s);           // a named value saying it
        New(t, shelf, s);                    // an atom alone
        var box = New(t, shelf, s);          // a container named by it
        New(t, box, s);
        New(t, box, s, s);
    }
    var saved = Parse.StringFromModelNode(shelf, ids: false);
    var other = New(t, t.Root, "other");
    Eq("", Parse.ModelNodeFromString(t, other, saved), "it reads");
    Eq(saved, Parse.StringFromModelNode(other, ids: false), "saved again: the same text");
    var (x, y) = (shelf.First, other.First);
    for (; x is not null && y is not null; x = x.Next, y = y.Next)
        Eq($"{x.Value}|{Kids(x)}", $"{y.Value}|{Kids(y)}", "each node's string, as it was");
    Eq((ModelNode?)null, x ?? y, "as many nodes");
    Eq(true, saved.Contains("value: \"two words\"\n") && saved.Contains("value: \"say \\\"hi\\\"\"\n") && saved.Contains("value: \"line\\nbreak\"\n"), saved);
    Eq(true, saved.Contains("value: plain_word\n") && saved.Contains("value: -3.5\n") && saved.Contains("value: back\\slash\n"), "a string that reads back bare: as it is");
    Eq(true, saved.Contains("value: \"\"\n") && saved.Contains("\"//not a comment\"\n"), "empty, and a comment's start: quoted");
});

Run("Context: a scope puts a context on top until it ends; one built from the top keeps what outer scopes set", () =>
{
    var (t, _, a, b) = ShelfWithItems();
    var model = Listening((_, _, in _, _) => { }, tree: t);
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
    var model = Listening((_, cmd, in ctx, push) =>
    {
        ran.Add($"{TestCmdOps.Of((TestCmd)cmd).Wire} {ctx.Item} {ctx.ItemFrom} {ctx.ItemTo}");
        if (cmd is TestCmd.Item_Swap) push.Push(new TestCmd.Item_Mark());                     // in the running command's context
        if (cmd is TestCmd.Item_Swap) push.Push(new TestCmd.Item_Mark(), ctx with { Item = ctx.ItemTo });   // in a changed copy
    }, tree: t);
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
    var model = Listening((_, _, in _, _) => { }, tree: t, context: Context.Ops);
    var mark = TestCmdOps.Of(new TestCmd.Item_Mark());
    Eq("item:global::Bibui.Models.NodeId:item", string.Join(",", mark.Context.Select(f => $"{f.Name}:{f.Type}:{f.Kind}")), "what it declares, by wire name, and the name of node it is");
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
    var model = Listening((_, cmd, in ctx, _) => seen.Add(ctx.Shelf.Id), tree: t, context: Context.Ops);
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
    var model = Listening((m, _, in _, _) => SetChild(m.Tree, Subtree(m.Tree, N.Shelf), N.Count, "1"), tree: t, context: Context.Ops);
    using (model.ContextScope(model.GetCtx() with { Item = a, ItemFrom = a, ItemTo = b }))
        model.Push(new TestCmd.Item_Swap());
    model.Run();
    Eq("item.swap", Parse.StringFromCmd(model.Log[^1].Cmd, [.. TestCmdOps.All, .. BuiltinCmd.Ops]), "its name, no context");

    model.SetContext(new Context { Item = a });
    Eq(a, model.GetCtx().Item, "the bottom of the stack: what a line sent runs in");
    using (model.ContextScope(model.GetCtx() with { Item = b })) Eq(b, model.GetCtx().Item, "a scope over it");
    Eq(a, model.GetCtx().Item, "and back");
});

Run("Tree: a state struct read from a subtree, updated a few times, written back: the subtree says what the struct says, each value by Parse's pairs", () =>
{
    var t = new ModelTree();
    var theme = t.ModelNodeFromParent(t.Root, "theme");
    Eq("", Parse.ModelNodeFromString(t, theme, """
        background: "#14141aff"
        font: Inter
        font_size: 13
        scale: 1.25
        focus: "#9"
        accent: "#fff"      // not eight digits: read as its zero value
        border: wide
        """), "the theme as saved");

    // as an app's frame does: the struct from the tree at its start, edits on the struct, the struct back at its end
    var state = (
        Background: Parse.U32HexFromString(t.ValueOfChild(theme, "background")),
        Font: t.ValueOfChild(theme, "font"),
        FontSize: Parse.LongFromString(t.ValueOfChild(theme, "font_size")),
        Scale: Parse.DoubleFromString(t.ValueOfChild(theme, "scale")),
        Focus: Parse.NodeIdFromString(t.ValueOfChild(theme, "focus")),
        Accent: Parse.U32HexFromString(t.ValueOfChild(theme, "accent")),
        Border: Parse.LongFromString(t.ValueOfChild(theme, "border")),
        Shadows: Parse.BoolFromString(t.ValueOfChild(theme, "shadows")));
    Eq((0x14141affu, "Inter", 13L, 1.25, new NodeId(9), 0u, 0L, false), state, "read: what does not read, or is missing, its zero value");

    state.Background = 0x3b82f6ff;
    state.FontSize += 2;
    state.FontSize += 1;
    state.Font = "Iosevka Term";
    state.Scale = 0.5;
    state.Focus = new NodeId(12);
    state.Shadows = true;

    t.AddChildOrWrite(theme, "background", Parse.StringFromU32Hex(state.Background));
    t.AddChildOrWrite(theme, "font", state.Font);
    t.AddChildOrWrite(theme, "font_size", Parse.StringFromLong(state.FontSize));
    t.AddChildOrWrite(theme, "scale", Parse.StringFromDouble(state.Scale));
    t.AddChildOrWrite(theme, "focus", Parse.StringFromNodeId(state.Focus));
    t.AddChildOrWrite(theme, "accent", Parse.StringFromU32Hex(state.Accent));
    t.AddChildOrWrite(theme, "border", Parse.StringFromLong(state.Border));
    t.AddChildOrWrite(theme, "shadows", Parse.StringFromBool(state.Shadows));

    Eq("""
        background: "#3b82f6ff"
        font: "Iosevka Term"
        font_size: 16
        scale: 0.5
        focus: "#12"
        accent: "#00000000"
        border: 0
        shadows: true

        """.Replace("\r", ""), Parse.StringFromModelNode(theme, ids: false), "written back: each value in its place, the missing one added last");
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

Run("Parse: a command is a line, its name and its string arguments in order, quoted as the text form quotes; the app's and the library's alike; written as read", () =>
{
    OpInfo[] ops = [.. TestCmdOps.All, .. BuiltinCmd.Ops];
    Eq(new TestCmd.Counter_IncrementBy("4"), Parse.CmdFromString("counter.increment_by 4", ops, out _), "the app's");
    Eq(new TestCmd.Counter_IncrementBy("4"), Parse.CmdFromString("  counter.increment_by \t \"4\"  ", ops, out _), "spaces around, a quoted argument");
    var set = Parse.CmdFromString("node.set #4 \"two words\"", ops, out _) as BuiltinCmd.Node_Set;
    Eq("#4|two words", set is null ? "none" : $"{set.Node}|{set.Value}", "the library's, an id as the outline writes it");
    Eq("node.set \"#4\" \"two words\"", Parse.StringFromCmd(set!, ops), "written back, each string by the text form's rule");
    Eq(set, Parse.CmdFromString(Parse.StringFromCmd(set!, ops), ops, out _), "and read again: the same command");
    Eq("counter.point \"#9\"", Parse.StringFromCmd(new TestCmd.Counter_Point("#9"), ops), "a node's id");
    Eq("counter.reset", Parse.StringFromCmd(new TestCmd.Counter_Reset(), ops), "none");
    Eq(new TestCmd.Counter_Note(""), Parse.CmdFromString("counter.note", ops, out _), "one left out that may be: \"\"");
    Eq("counter.note \"\"", Parse.StringFromCmd(new TestCmd.Counter_Note(""), ops), "written: an empty string, quoted");
    foreach (var awkward in (string[])["", "a:b", "{ }", "say \"hi\"", "line\nbreak", "//x", "#", "back\\slash"])
    {
        var note = new TestCmd.Counter_Note(awkward);
        Eq(note, Parse.CmdFromString(Parse.StringFromCmd(note, ops), ops, out _), $"read back: {Parse.StringFromCmd(note, ops)}");
    }

    Eq(null, Parse.CmdFromString("counter.increment_by", ops, out var why), "an argument left out it needs");
    Eq("counter.increment_by needs Amount: How much to add.", why, "why, in the command's words");
    Eq(null, Parse.CmdFromString("counter.increment_by 1 2", ops, out why), "too many");
    Eq("counter.increment_by takes 1 arguments: Amount.", why, "why");
    Eq(null, Parse.CmdFromString("counter.nope", ops, out why), "no such command");
    Eq("counter.nope: no command of this app.", why, "why");
    Eq(null, Parse.CmdFromString("counter.set \"4", ops, out why), "a quote not closed");
    Eq("counter.set: argument 1: a quote is not closed.", why, "why");
    Eq(null, Parse.CmdFromString("   ", ops, out why), "no name");
});

//- the tree as a test writes it: a node from its parent, a named value with its atom

// A node holding name, the last child of parent; with a value, an atom under it holding that.
static ModelNode New(ModelTree t, ModelNode parent, string name, string? value = null)
{
    var node = t.ModelNodeFromParent(parent, name);
    if (value is not null) t.ModelNodeFromParent(node, value);
    return node;
}

static ModelNode Subtree(ModelTree t, string name) => t.Child(t.Root, name) ?? throw new Exception($"no subtree {name}");

// What a named value says: its atom's string, as text or as a number.
static string TextOf(ModelNode? node) => node?.First?.Value ?? "";
static long IntOf(ModelNode? node) => Parse.LongFromString(TextOf(node));

// A named value made to say value: its atom's string set, or its atom made.
static void Say(ModelTree t, ModelNode node, string value)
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

static ModelNode ChildOrNew(ModelTree t, ModelNode parent, string name) => t.Child(parent, name) ?? New(t, parent, name);

static void SetChild(ModelTree t, ModelNode parent, string name, string value) => Say(t, ChildOrNew(t, parent, name), value);

static ModelNode ChildForOrNew(ModelTree t, ModelNode parent, string name, NodeId key) =>
    t.ChildFor(parent, name, Parse.StringFromNodeId(key)) ?? New(t, parent, name, Parse.StringFromNodeId(key));

// a move as a test makes it: out of its parent's list, the last of the new one
static void Move(ModelTree t, ModelNode node, ModelNode parent)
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


// The shelf's names: written by hand, as an app writes its own.
public static class N
{
    public const string Shelf = "shelf";
    public const string Count = "count";
    public const string Lists = "lists";
    public const string Title = "title";
    public const string Item = "item";
    public const string Name = "name";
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

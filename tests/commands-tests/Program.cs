// Bibui.Commands as an app uses it: the command set below is run through cmdgen before this
// compiles, and the tests read what it wrote, and run a Model of it; and the model's tree of nodes.
//
//   dotnet run --project tests/commands-tests

using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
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
    var model = new Model<Context>((tree, cmd, in _, m) =>
    {
        log.Ran.Add(TestCmdOps.Of((TestCmd)cmd).Wire);
        if (cmd is TestCmd.Counter_Reset) m.Cmds.CounterSet(0);   // a follow-up
    });
    model.Cmds.CounterIncrementBy(2);
    model.Cmds.CounterReset();
    model.Cmds.CounterIncrementBy(3);
    Eq(true, model.HasPending, "pending before Run");
    model.Run();
    Eq("counter.increment_by counter.reset counter.increment_by counter.set", string.Join(' ', log.Ran), "the order run");
    Eq(false, model.HasPending, "nothing pending after");
});

Run("Model: a command that only answers is logged as any is, its output kept until taken", () =>
{
    var model = new Model<Context>((tree, cmd, in _, push) => push.Output($"ran {TestCmdOps.Of((TestCmd)cmd).Wire}\n"));
    model.Cmds.CounterReset();
    model.Cmds.CounterIncrementBy(2);
    model.Run();
    Eq((2L, 2), (model.Gen, model.Log.Count), "every command: a generation and the log, whatever it wrote");
    Eq("ran counter.reset\nran counter.increment_by\n", string.Concat(model.Outputs), "what each answered, in the order they ran");
    model.Outputs.Clear();
    model.Cmds.CounterReset();
    model.Run();
    Eq(1, model.Outputs.Count, "taken, then only the next run's");
});


// The tests' names: what a shelf's nodes are called, and what each is (cmdgen's N.Meta, from the declarations below);
// its one subtree, shelf, made under the root as an app makes its own.
static ModelStore Shelf()
{
    var t = Nodes.NewStore(N.Meta);
    New(t, t.Root, N.Shelf);
    return t;
}

// A count, as the tests' apply keeps it: a node `count` under shelf, its value a number. Increment adds, set
// sets, reset pushes a set of 0 (a follow-up), peek reads and changes nothing, scratch writes only scratch.
static void Count(ModelStore t, Cmd cmd, in Context ctx, Pushes<Context> m)
{
    var count = ChildOrNew(t, Subtree(t, N.Shelf), N.Count);
    long n = IntOf(count);
    switch (cmd)
    {
        case TestCmd.Counter_IncrementBy(var amount): count.Value = Exprs.Lit(n + amount); break;
        case TestCmd.Counter_Set(var value): count.Value = Exprs.Lit(value); break;
        case TestCmd.Counter_Reset: m.Cmds.CounterSet(0); break;
        case TestCmd.Counter_Scratch: SetChild(t, Subtree(t, Nodes.Scratch), N.Count, Exprs.Lit(n)); break;
        case TestCmd.Counter_Peek or TestCmd.Counter_Point or TestCmd.Item_Mark or TestCmd.Item_Swap or TestCmd.Shelf_Pick or TestCmd.Shelf_Label: break;
    }
}

static long CountOf(ModelStore t) => IntOf(Nodes.Child(Subtree(t, N.Shelf), N.Count));

// A shelf: lists under its root, its items, each with a name: what the tree tests read.
static (ModelStore T, ModelNode Lists, ModelNode A, ModelNode B) ShelfWithItems()
{
    var t = Shelf();
    var lists = New(t, Subtree(t, N.Shelf), N.Lists);
    New(t, lists, N.Title, Exprs.Lit("shopping"));
    var a = New(t, lists, N.Item);
    New(t, a, N.Name, Exprs.Lit("pear"));
    var b = New(t, lists, N.Item);
    New(t, b, N.Name, Exprs.Lit("plum"));
    return (t, lists, a, b);
}

// The children's names of a node, in order: what a test compares.
static string Kids(ModelNode parent)
{
    var names = new List<string>();
    for (var c = parent.First; c is not null; c = c.Next) names.Add(c.Name);
    return string.Join(' ', names);
}

// An evaluation context reading t's model.
static EvalContext Reading(ModelStore t)
{
    var ctx = new EvalContext();
    Eval.Select(ctx);
    Eval.AddBuiltinFunctionSymbols(ctx);
    ModelEval.AddSymbols(ctx, () => t);
    return ctx;
}

Run("Model: a push wakes the loop, once per push", () =>
{
    int wakes = 0;
    var model = new Model<Context>((ModelStore _, Cmd _, in Context _, Pushes<Context> _) => { }, wake: () => wakes++);
    model.Cmds.CounterReset();
    model.Cmds.CounterReset();
    Eq(2, wakes, "wakes");
});

Run("Model: every command publishes one generation and is logged, one that writes nothing too", () =>
{
    var model = new Model<Context>(Count, store: Shelf());
    model.Cmds.CounterIncrementBy(2);
    model.Cmds.CounterPeek();
    model.Cmds.CounterIncrementBy(3);
    model.Run();
    Eq(3L, model.Gen, "three generations: the peek's too");
    Eq(3, model.Log.Count, "all logged");
    Eq(new TestCmd.Counter_IncrementBy(3), model.Log[2].Cmd, "the third, made by the second increment");
    Eq(5L, CountOf(model.Store), "the model now");
    model.Cmds.CounterSet(5);   // the same value: written again, nothing compared
    model.Run();
    Eq(4L, model.Gen, "a write is a write");
});

Run("Model: a command that writes only scratch is logged as any is: a replay runs it too", () =>
{
    var model = new Model<Context>(Count, store: Shelf());
    model.Cmds.CounterIncrementBy(1);
    model.Cmds.CounterScratch();
    model.Run();
    Eq(2L, model.Gen, "both published");
    Eq("counter.increment_by,counter.scratch", string.Join(",", model.Log.Select(e => TestCmdOps.Of((TestCmd)e.Cmd).Wire)), "both in the log");
    Eq(1L, IntOf(Kid(Subtree(model.Store, Nodes.Scratch), N.Count)), "scratch written");
});

Run("Model: a follow-up remembers the generation that pushed it", () =>
{
    var model = new Model<Context>(Count, store: Shelf());
    model.Cmds.CounterIncrementBy(4);
    model.Run();
    model.Cmds.CounterReset();   // writes nothing itself, pushes Set(0)
    model.Run();
    Eq(3L, model.Gen, "the reset and the set each published");
    var set = model.Log[2];
    Eq(new TestCmd.Counter_Set(0), set.Cmd, "the follow-up made generation 3");
    Eq(2L, set.CauseGen, "its cause: the reset, generation 2");

    var chained = new Model<Context>((t, cmd, in c, m) =>
    {
        Count(t, cmd, c, m);
        if (cmd is TestCmd.Counter_IncrementBy(1)) m.Cmds.CounterIncrementBy(10);   // a follow-up of a command that changed the model
    }, store: Shelf());
    chained.Cmds.CounterIncrementBy(1);
    chained.Run();
    Eq(1L, chained.Log[1].CauseGen, "pushed by generation 1");
    Eq(11L, CountOf(chained.Store), "both ran");
});

Run("Model: a read moves no generation", () =>
{
    var model = new Model<Context>(Count, store: Shelf());
    model.Do(new TestCmd.Counter_IncrementBy(1));
    long gen = model.Gen;
    Reading(model.Store);
    Eval.Run(Parsed("shelf.count"));
    Eq(gen, model.Gen, "a read: not moved");
});

Run("Tree: new nodes are their parent's last child; a node is its id, name, value and links; reads are total", () =>
{
    var (t, lists, a, b) = ShelfWithItems();
    Eq("title item item", Kids(lists), "children in order");
    Eq(lists, a.Parent, "its parent");
    Eq(b, Nodes.FromId(t, b.Id), "found by its id");
    Eq((ModelNode?)null, Nodes.FromId(t, new NodeId(999)), "an id never given: nil");
    Eq(a, Nodes.Child(lists, N.Item), "the first of a name");
    Eq(b, NextNamed(a), "the next of its name, past others");
    Eq((ModelNode?)null, NextNamed(b), "none past the last");
    Eq("plum", TextOf(Nodes.Child(b, N.Name)), "a value, read as what it holds");
    Eq(0L, IntOf(Nodes.Child(b, N.Name)), "read as another kind: the zero value");
    Eq((ModelNode?)null, Nodes.Child(Nodes.Child(null, N.Lists), N.Item), "null's children: null, all the way down");
    Eq(lists, Above(Nodes.Child(a, N.Name), N.Lists), "the nearest above of a name");
});

Run("Tree: released, a node and all under it are gone, their ids stale for good; the nodes reused with new ids", () =>
{
    var (t, lists, a, b) = ShelfWithItems();
    var (idA, idName) = (a.Id, Kid(a, N.Name).Id);
    int live = t.ById.Count;
    Nodes.ReleaseModelNode(t, a);
    Eq((false, false), (Nodes.Holds(t, idA), Nodes.Holds(t, idName)), "it and its child: gone");
    Eq(live - 2, t.ById.Count, "both");
    Eq("title item", Kids(lists), "out of its parent's children");
    var c = New(t, lists, N.Item);
    Eq(true, c.Id.Value > idName.Value, "a node from the pool gets an id never given");
    Eq((ModelNode?)null, Nodes.FromId(t, idA), "and the old id still finds nothing");
    Nodes.ReleaseModelNode(t, t.Root);
    Eq(true, Nodes.Holds(t, t.Root.Id), "the root is never released");
});

Run("Tree: a move takes a node and all under it to another parent", () =>
{
    var (t, lists, a, b) = ShelfWithItems();
    var other = New(t, Subtree(t, N.Shelf), N.Lists);
    Move(t, b, other);
    Eq(("title item", "item"), (Kids(lists), Kids(other)), "moved");
    Eq("plum", TextOf(Nodes.Child(b, N.Name)), "its children with it");
    Move(t, a, other);
    Eq("item item", Kids(other), "the last of its new parent");
});

Run("Tree: one root, its children subtrees: scratch built in, the app's made under it; a node's subtree, scratch or not", () =>
{
    var t = Shelf();
    Eq("scratch", Kids(Nodes.NewStore(N.Meta).Root), "a new store: the root, scratch alone under it");
    Eq("scratch shelf", Kids(t.Root), "the app's after it");
    Eq(Subtree(t, Nodes.Scratch), Nodes.ScratchOf(t), "scratch: the root's child of that name");
    var theme = New(t, t.Root, "theme");
    var count = New(t, theme, N.Count);
    Eq(theme, Nodes.SubtreeOf(t, count), "a node's subtree");
    Eq(theme, Nodes.SubtreeOf(t, theme), "a subtree's: itself");
    Eq<ModelNode?>(null, Nodes.SubtreeOf(t, t.Root), "the root's: none");
    Eq<ModelNode?>(null, Nodes.SubtreeOf(t, null), "null's: none");
    Eq((false, true), (Nodes.InScratch(t, count), Nodes.InScratch(t, New(t, Nodes.ScratchOf(t), N.Count))), "in scratch or not");
});

Run("Tree: state kept for another node is found by its name and the node it names ($50), made when there is none", () =>
{
    var (t, _, a, b) = ShelfWithItems();
    var scratch = Subtree(t, Nodes.Scratch);
    var forA = ChildForOrNew(t, scratch, N.Count, a.Id);
    ChildForOrNew(t, scratch, N.Count, b.Id);
    Eq(forA, Nodes.ChildFor(scratch, N.Count, a.Id), "found by the node it is for");
    Eq(forA, ChildForOrNew(t, scratch, N.Count, a.Id), "made once");
    Eq(a.Id, Nodes.LiteralOf(forA).AsNodeId, "its value names the node");
    Eq(2, ChildCount(scratch), "one each");
});

Run("ModelEval: a root by its name, a node by its id; a container's members its children by name, a leaf its value, in its node's place", () =>
{
    var (t, lists, a, b) = ShelfWithItems();
    Reading(t);
    Eq("\"shopping\"", Exprs.ValueText(Eval.Run(Parsed("shelf.lists.title"))), "a leaf: its literal");
    Eq(3L, Eval.Count(Eval.Run(Parsed("shelf.lists"))), "a container's parts: its children");
    Eq("\"plum\"", Exprs.ValueText(Eval.Run(Parsed("shelf.lists[2].name"))), "by place");
    Eq("\"plum\"", Exprs.ValueText(Eval.Run(Parsed($"${b.Id.Value}.name"))), "a node by its id");
    var title = Eval.Run(Parsed("shelf.lists.title"));
    Eq(Kid(lists, N.Title).Id, ModelEval.IdOf(title), "a leaf's place: its node");
    Eq(true, ModelEval.IsNode(Eval.Run(Parsed("shelf.lists"))), "a container: a node");
    Eq(false, ModelEval.IsNode(title), "a leaf: its value, no node");
    New(t, lists, N.Rule, Exprs.Name("shelf").Get("lists").Get("item"));
    Eq("shelf.lists.item", Exprs.ValueText(Eval.Run(Parsed("shelf.lists.rule"))), "an expression: held as written, never evaluated");
    New(t, lists, N.Framed, Exprs.Lit(Value.Of(a.Id)));
    Eq("\"pear\"", Exprs.ValueText(Eval.Run(Parsed("shelf.lists.framed.name"))), "a node literal: read through, as the node it names");
    var gone = a.Id;
    Nodes.ReleaseModelNode(t, a);
    Eq($"none: ${gone.Value} is gone", Exprs.ValueText(Eval.Run(Parsed($"${gone.Value}.name"))), "an id gone: none, and why");
});

Run("ModelEval: an editable name's leaf is of an editable type, written where it is; another's is not", () =>
{
    var (t, _, a, _) = ShelfWithItems();
    Reading(t);
    var name = Eval.Run(Parsed($"${a.Id.Value}.name"));
    Eq(true, name.Type!.Editable, "name: editable");
    Eq(false, Eval.Run(Parsed("shelf.lists.title")).Type!.Editable, "title: not");
    var written = new List<string>();
    Eval.Current!.WriteSpace = (in Value at, in Value to) => { written.Add($"{ModelEval.IdOf(at)} {Exprs.ValueText(to)}"); return true; };
    Eq(true, Eval.Write(name, Value.Of("apple")), "written through the context's write");
    Eq($"{Kid(a, N.Name).Id} \"apple\"", written[0], "at the leaf's node");
    Eq(false, Eval.Write(Value.Of(3), Value.Of(4)), "a number worked out: no place, nothing written");
});

Run("node.set, node.new, node.delete, node.move: built-ins over names; a set only where the name is editable, a literal of its type", () =>
{
    var model = new Model<Context>((_, _, in _, _) => { }, store: Shelf());
    var t = model.Store;
    var shelf = Subtree(t, N.Shelf);
    var lists = New(t, shelf, N.Lists);
    var wire = CmdJson.For(Json.Default.Options, TestCmdOps.All);
    void Send(string json) { model.Push(JsonSerializer.Deserialize(json, wire)!); model.Run(); }

    Send($"{{\"$cmd\":\"node.new\",\"Node\":\"{lists.Id}\",\"Name\":\"item\"}}");
    var item = Kid(lists, N.Item);
    Eq(true, item.Parent == lists, "node.new: made, the last child");
    Send($"{{\"$cmd\":\"node.set\",\"Node\":\"{item.Id}\",\"Key\":\"name\",\"Value\":\"\\\"pear\\\"\"}}");
    Eq("pear", TextOf(Nodes.Child(item, N.Name)), "node.set with a key: its child of that name, made, set");
    var name = Kid(item, N.Name);
    model.SetNode(name.Id, Exprs.Lit("plum"));
    model.Run();
    Eq("plum", TextOf(name), "the node itself");
    Eq(true, model.Log[^1].Cmd is BuiltinCmd.Node_Set, "logged as the library's");

    long gen = model.Gen;
    model.SetNode(name.Id, Exprs.Lit(3L));                          // not its type
    model.SetNode(New(t, lists, N.Title, Exprs.Lit("x")).Id, Exprs.Lit("y"));   // not editable
    model.Push(new BuiltinCmd.Node_Set { Node = item.Id, Key = "title", Value = Exprs.Lit("z") });   // a child whose name is not editable
    model.SetNode(new NodeId(9999), Exprs.Lit("x"));                // a node gone
    gen = model.Gen;
    model.Run();
    Eq(gen, model.Gen, "each refused: nothing written");
    model.SetNode(ChildOrNew(t, item, N.Weight).Id, Exprs.Lit(2L));
    model.Run();
    Eq(2.0, Nodes.LiteralOf(Nodes.Child(item, N.Weight)).AsReal, "a real's name takes an int literal");
    model.SetNode(Kid(item, N.Weight).Id, Exprs.Name("shelf").Get("lists").Get("item").Get("weight"));
    model.Run();
    Eq("shelf.lists.item.weight", Exprs.Text(Kid(item, N.Weight).Value!), "any other expression: kept as written");

    var other = New(t, shelf, N.Lists);
    Send($"{{\"$cmd\":\"node.move\",\"Node\":\"{item.Id}\",\"To\":\"{other.Id}\"}}");
    Eq(other, item.Parent, "node.move");
    var gone = item.Id;
    Send($"{{\"$cmd\":\"node.delete\",\"Node\":\"{gone}\"}}");
    Eq(false, Nodes.Holds(t, gone), "node.delete");
    Send($"{{\"$cmd\":\"node.delete\",\"Node\":\"{shelf.Id}\"}}");
    Eq(true, Nodes.Holds(t, shelf.Id), "a root: not deleted");
});

Run("ModelText: an outline, a node a line, ids, values as written; saved without ids, read back the same", () =>
{
    var (t, lists, a, _) = ShelfWithItems();
    Kid(a, N.Name).Value = Exprs.Lit("apple");
    var text = new System.Text.StringBuilder();
    ModelText.Write(text, t, lists, new ModelText.Outline());
    var said = text.ToString();
    Eq(true, said.StartsWith($"lists #{lists.Id.Value} {{\n  title #"), $"a line each, its id, children braced: {said}");
    Eq(true, said.Contains($"name #{Kid(a, N.Name).Id.Value}: \"apple\"\n"), $"a value as written: {said}");
    text.Clear();
    ModelText.Write(text, t, lists, new ModelText.Outline(Depth: 0));
    Eq($"lists #{lists.Id.Value} {{ … 3 }}\n", text.ToString(), "past its depth: how many under it");
    text.Clear();
    ModelText.Write(text, t, Nodes.Child(a, N.Name), new ModelText.Outline(Describe: true));
    Eq(true, text.ToString().Contains("// Name: What it is called. [editable] [text]"), $"described: {text}");

    var saved = ModelText.Save(t, Subtree(t, N.Shelf));
    Eq(false, saved.Contains('#'), "saved: no ids");
    var copy = Shelf();
    Eq("", ModelText.Load(copy, Subtree(copy, N.Shelf), saved), "read back");
    Eq(saved, ModelText.Save(copy, Subtree(copy, N.Shelf)), "the same text again");
    Eq("apple", TextOf(Nodes.Child(Kid(Kid(Subtree(copy, N.Shelf), N.Lists), N.Item), N.Name)), "its values");
    Eq(true, ModelText.Load(copy, Subtree(copy, Nodes.Scratch), "item: f(") is { } why && why.StartsWith("line 1:"), "a value that does not parse: why, by its line");
    Eq(true, ModelText.Load(copy, Subtree(copy, Nodes.Scratch), "item {\n").Length > 0, "braces left open: said");
});

Run("Tree: scratch's ids count down from -1, apart from the rest: drawing takes no id a command's node would have had", () =>
{
    var drawn = Shelf();
    var quiet = Shelf();
    var first = New(drawn, Subtree(drawn, N.Shelf), N.Lists);
    var x = New(drawn, Subtree(drawn, Nodes.Scratch), N.Count, Exprs.Lit(1L));
    var second = New(drawn, Subtree(drawn, N.Shelf), N.Lists);
    New(quiet, Subtree(quiet, N.Shelf), N.Lists);
    var again = New(quiet, Subtree(quiet, N.Shelf), N.Lists);
    Eq(true, x.Id.Value < 0 && Subtree(drawn, Nodes.Scratch).Id.Value < 0, $"scratch's below 0: {x.Id}");
    Eq(again.Id, second.Id, "the shelf node's id whether scratch was drawn or not");
    Eq(true, first.Id.Value > 0, "the rest's above 0");
    Eq(true, NodeId.TryParse("#-7", out var back) && back == new NodeId(-7), "#-7 reads");
    Eq(x, Nodes.FromId(drawn, x.Id), "found by its id");
});

Run("Model: a replay of the log gives the logged nodes the ids they had, whatever scratch was drawn", () =>
{
    var live = new Model<Context>(Count, store: Shelf());
    live.Cmds.CounterScratch();   // scratch first: its node takes no id the count would have had
    live.Cmds.CounterIncrementBy(2);
    live.Run();
    var replayed = new Model<Context>(Count, store: Shelf());
    foreach (var entry in live.Log) replayed.Push(entry.Cmd, entry.Ctx);
    replayed.Run();
    var (a, b) = (Kid(Subtree(live.Store, N.Shelf), N.Count), Kid(Subtree(replayed.Store, N.Shelf), N.Count));
    Eq((a.Id, 2L), (b.Id, IntOf(b)), "the same id, the same value");
});

Run("ModelEval: a node literal read through at most a few times: a node that names itself reads as none, too deep, never round and round", () =>
{
    var (t, lists, a, _) = ShelfWithItems();
    var note = New(t, a, N.Note);
    note.Value = Exprs.Lit(Value.Of(note.Id));   // $note: itself
    var ring = (New(t, a, N.Note), New(t, a, N.Note));
    ring.Item1.Value = Exprs.Lit(Value.Of(ring.Item2.Id));
    ring.Item2.Value = Exprs.Lit(Value.Of(ring.Item1.Id));
    Eq(Status.TooDeep, ModelEval.ValueOf(t, note).Status, "itself");
    Eq(Status.TooDeep, ModelEval.ValueOf(t, ring.Item1).Status, "a ring");
    var self = ModelEval.ValueOf(t, note);
    Eq(true, Exprs.ValueText(self).Contains("too many times"), $"printed, as a title is: {Exprs.ValueText(self)}");
    var ctx = Reading(t);
    Eq(Status.TooDeep, Eval.Run(Parsed($"${note.Id.Value}")).Status, "as an expression reads it");
    var model = new Model<Context>((_, _, in _, _) => { }, store: t);
    model.SetNode(note.Id, Parsed($"${note.Id.Value}"));   // node.set #16 Value=$16
    model.Run();
    Eq(Status.TooDeep, Eval.Run(Parsed($"${note.Id.Value}")).Status, "set from outside: still none, no overflow");
});

Run("node.set with a key: checked before anything is made; refused, it writes nothing, publishes nothing, logs nothing, and says why", () =>
{
    var (t, lists, a, _) = ShelfWithItems();
    var model = new Model<Context>((_, _, in _, _) => { }, store: t);
    long gen = model.Gen;
    int log = model.Log.Count;
    model.Push(new BuiltinCmd.Node_Set { Node = lists.Id, Key = N.Weight, Value = Exprs.Lit("heavy") });   // weight takes a real
    model.Push(new BuiltinCmd.Node_Set { Node = lists.Id, Key = N.Title, Value = Exprs.Lit("x") });        // title is not editable
    model.Run();
    Eq(((ModelNode?)null, gen, log), (Nodes.Child(lists, N.Weight), model.Gen, model.Log.Count), "no child made, no generation, no log");
    Eq(2, model.Refusals.Count, $"each said: {string.Join(" | ", model.Refusals)}");
    Eq(true, model.Refusals[0].Contains("weight takes a f64") && model.Refusals[1].Contains("title is not editable"), string.Join(" | ", model.Refusals));
});

Run("node.new, node.delete, node.move: only in a subtree outside scratch, never a subtree itself, a name that reads back; refused, they say why", () =>
{
    var (t, lists, a, b) = ShelfWithItems();
    var model = new Model<Context>((_, _, in _, _) => { }, store: t);
    var scratch = Subtree(t, Nodes.Scratch);
    var drawn = New(t, scratch, N.Item);
    model.Push(new BuiltinCmd.Node_New { Node = scratch.Id, Name = N.Item });                 // scratch is drawing's
    model.Push(new BuiltinCmd.Node_New { Node = lists.Id, Name = "two words" });              // no name
    model.Push(new BuiltinCmd.Node_Delete { Node = drawn.Id });                               // scratch's
    model.Push(new BuiltinCmd.Node_Move { Node = drawn.Id, To = lists.Id });                  // scratch into shelf
    model.Push(new BuiltinCmd.Node_Move { Node = b.Id, To = lists.Id, After = b.Id });        // after itself
    model.Push(new BuiltinCmd.Node_Move { Node = b.Id, To = lists.Id, After = new NodeId(9999) });   // after a node gone
    model.Push(new BuiltinCmd.Node_Delete { Node = Subtree(t, N.Shelf).Id });       // a subtree itself
    model.Push(new BuiltinCmd.Node_Move { Node = b.Id, To = Subtree(t, N.Shelf).Id, After = a.Id });   // after a child of another parent
    model.Push(new BuiltinCmd.Node_Move { Node = lists.Id, To = Kid(a, N.Name).Id });       // under itself
    model.Push(new BuiltinCmd.Node_New { Node = t.Root.Id, Name = "theme" });                // a subtree: the app's setup makes them
    model.Run();
    Eq(10, model.Refusals.Count, string.Join("\n", model.Refusals));
    Eq((0L, "title item item", 1), (model.Gen, Kids(lists), ChildCount(scratch)), "nothing changed");
    Eq(true, model.Refusals[0].Contains("subtree scratch") && model.Refusals[1].Contains("is no name"), model.Refusals[0] + " | " + model.Refusals[1]);
    model.Refusals.Clear();
    model.Push(new BuiltinCmd.Node_New { Node = lists.Id, Name = "item_2" });
    model.Push(new BuiltinCmd.Node_Move { Node = b.Id, To = lists.Id, After = a.Id });
    model.Run();
    Eq((0, "title item item item_2"), (model.Refusals.Count, Kids(lists)), "allowed: made, moved");
});

Run("A lens call's arguments are named by its parameters, and are what they are by the lens's parameter: editable, its description", () =>
{
    var (t, lists, _, _) = ShelfWithItems();
    var range = new LensFunc { Name = "range", Params = [new LensParam("lo", ArgWhen.Once, "Where it starts."), new LensParam("hi", ArgWhen.Once, "Where it ends.")] };
    t.Lenses.ByName[range.Name] = range;
    var call = New(t, lists, Nodes.LensCall, Exprs.Name("range"));
    var lo = New(t, call, "lo", Exprs.Lit(0L));
    Eq(("lo", true, "Where it starts."), (Nodes.MetaOf(t, lo).Name, Nodes.MetaOf(t, lo).Editable, Nodes.MetaOf(t, lo).Description), "its parameter's");
    Eq(Nodes.MetaOf(t, lo), Nodes.MetaOfChild(t, call, "lo"), "made once, the same each time");
    Eq(true, Nodes.MetaOfChild(t, call, "hi").Editable, "a child not there yet: its parameter's too");
    Eq(NodeMeta.None, Nodes.MetaOfChild(t, call, "width"), "a name no parameter has, and the app has none for");
    var model = new Model<Context>((_, _, in _, _) => { }, store: t);
    model.Push(new BuiltinCmd.Node_Set { Node = call.Id, Key = "hi", Value = Parsed("count(it)") });
    model.Run();
    Eq("count(it)", Exprs.Text(Kid(call, "hi").Value!), "set by node.set, made");
});

Run("ModelText: new Outline() is every default; past its depth, how many under it", () =>
{
    var (t, lists, a, _) = ShelfWithItems();
    var text = new System.Text.StringBuilder();
    ModelText.Write(text, t, lists, new ModelText.Outline());
    Eq(true, text.ToString().Contains($"name #{Kid(a, N.Name).Id.Value}: \"pear\""), $"ids, all of it: {text}");
    text.Clear();
    ModelText.Write(text, t, lists, new ModelText.Outline(Depth: 0));
    Eq($"lists #{lists.Id.Value} {{ … 3 }}\n", text.ToString(), "past its depth: how many under it");
});

Run("ModelText: a subtree's file read whole or not at all; saved whole, beside it first; comments skipped, a name that does not read back refused by its line", () =>
{
    var (t, lists, _, _) = ShelfWithItems();
    var file = Path.Combine(Path.GetTempPath(), $"commands-tests-{Environment.ProcessId}.model");
    var theme = New(t, t.Root, "theme");
    New(t, theme, N.Count, Exprs.Lit(3L));
    ModelText.SaveFile(t, theme, file);
    Eq((true, false), (File.Exists(file), File.Exists(file + ".new")), "written, nothing left beside it");
    File.WriteAllText(file, "// a comment\ncount: 4\nbad name: 1\n");
    Eq(true, ModelText.LoadFile(t, theme, file) is var why && why.Contains("line 3:"), $"refused by its line: {ModelText.LoadFile(t, theme, file)}");
    Eq(3L, IntOf(Nodes.Child(theme, N.Count)), "the subtree as it was");
    File.WriteAllText(file, "// a comment\ncount: 4\n");
    Eq("", ModelText.LoadFile(t, theme, file), "reads");
    Eq((4L, 1), (IntOf(Nodes.Child(theme, N.Count)), ChildCount(theme)), "in place of what it held");
    File.Delete(file);
});

Run("ModelText: a path, a root's name or a node's id, then children's names or ids", () =>
{
    var (t, lists, a, b) = ShelfWithItems();
    Eq(lists, ModelText.NodeFromPath(t, "shelf/lists"), "by names");
    Eq(Nodes.Child(b, N.Name), ModelText.NodeFromPath(t, $"shelf/lists/{b.Id}/name"), "an id among its children");
    Eq(a, ModelText.NodeFromPath(t, a.Id.ToString()), "an id alone");
    Eq((ModelNode?)null, ModelText.NodeFromPath(t, "shelf/nope"), "a name it has not: nil");
    Eq((ModelNode?)null, ModelText.NodeFromPath(t, $"shelf/{a.Id}"), "an id that is not a child there: nil");
});

Run("Context: a scope puts a context on top until it ends; one built from the top keeps what outer scopes set", () =>
{
    var (t, _, a, b) = ShelfWithItems();
    var model = new Model<Context>((_, _, in _, _) => { }, store: t);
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
    var model = new Model<Context>((_, cmd, in ctx, push) =>
    {
        ran.Add($"{TestCmdOps.Of((TestCmd)cmd).Wire} {ctx.Item} {ctx.ItemFrom} {ctx.ItemTo}");
        if (cmd is TestCmd.Item_Swap) push.Push(new TestCmd.Item_Mark());                     // in the running command's context
        if (cmd is TestCmd.Item_Swap) push.Push(new TestCmd.Item_Mark(), ctx with { Item = ctx.ItemTo });   // in a changed copy
    }, store: t);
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
    var model = new Model<Context>((_, _, in _, _) => { }, store: t, context: Context.Ops);
    var mark = TestCmdOps.Of(new TestCmd.Item_Mark());
    Eq("item:global::Bibui.Commands.NodeId:item", string.Join(",", mark.Context.Select(f => $"{f.Name}:{f.Type}:{f.Kind}")), "what it declares, by wire name, and the name of node it is");
    Eq(true, mark.Cmd is TestCmd.Item_Mark, "no arguments: the command itself");
    Eq(true, TestCmdOps.Of(new TestCmd.Counter_Set(1)).Cmd is null, "arguments: none");
    Eq(false, model.Offers(mark), "no item: not offered");
    using (model.ContextScope(model.GetCtx() with { Item = a.Id }))
        Eq(true, model.Offers(mark), "an item: offered");
    Eq(true, model.Offers(TestCmdOps.Of(new TestCmd.Counter_Reset())), "one that reads nothing: offered anywhere");
});

Run("Context: a field of the app's own is filled from a value of its type; a node, or another type, never", () =>
{
    var c = new Context();
    Eq(true, Context.Ops.Fill(ref c, "label", Value.Of("top")) && c.Label == "top", "a text: set");
    Eq(true, Context.Ops.Fill(ref c, "height", Value.Of(3)) && c.Height == 3, "a number: set");
    Eq(false, Context.Ops.Fill(ref c, "label", Value.Of(4)), "a number for a text: not set");
    Eq("top", c.Label, "and the field as it was");
    Eq(false, Context.Ops.Fill(ref c, "shelf", Value.Of(1)), "a layer's key: a type it does not fill");
    Eq(false, Context.Ops.Fill(ref c, "item", Value.Of(1)), "a node: never");
    Eq(false, Context.Ops.Fill(ref c, "nothing", Value.Of("x")), "no such field: nothing");
    var label = TestCmdOps.Of(new TestCmd.Shelf_Label());
    Eq("label,height", string.Join(",", label.Context.Select(f => f.Name)), "read by a command: on the wire by its name");
    Eq(null, Context.Ops.Missing(c, label)?.Name, "filled: nothing missing");
});


Run("Context: a field holds any type, not only a node: a key, named by its type (ShelfKey: Shelf), its JSON on the wire", () =>
{
    var t = Shelf();
    var seen = new List<int>();
    var queried = new List<Query<Context>>();
    var model = new Model<Context>((_, cmd, in ctx, _) =>
        {
            if (cmd is Query<Context> q) queried.Add(q);
            else seen.Add(ctx.Shelf.Id);
        }, store: t, context: Context.Ops, opOf: c => c is TestCmd tc ? TestCmdOps.Of(tc) : null);
    var pick = TestCmdOps.Of(new TestCmd.Shelf_Pick());
    Eq("shelf:ShelfKey", string.Join(",", pick.Context.Select(f => $"{f.Name}:{f.Type}")), "what it declares, by wire name and type");
    Eq(true, model.Offers(pick), "no shelf (the zero key): offered all the same, as a value can be asked for");
    model.Push(new TestCmd.Shelf_Pick());
    model.Run();
    Eq("0,1", $"{seen.Count},{queried.Count}", "pushed without one: not run; its apply given a query instead");
    Eq(true, queried[0].Held is TestCmd.Shelf_Pick && queried[0].Ctx.Shelf.Id == 0, "the query holds the command, and the context it was pushed in");
    model.Push(queried[0].Held, queried[0].Ctx with { Shelf = new ShelfKey(5) });
    model.Run();
    Eq("5", string.Join(",", seen), "pushed again filled in: run, as any command");
    seen.Clear();
    using (model.ContextScope(model.GetCtx() with { Shelf = new ShelfKey(3) }))
    {
        Eq(true, model.Offers(pick), "a shelf: offered");
        model.Push(new TestCmd.Shelf_Pick());
    }
    model.Run();
    Eq("3", string.Join(",", seen), "its apply reads the key from the context");

    var buffer = new System.Buffers.ArrayBufferWriter<byte>();
    using (var json = new Utf8JsonWriter(buffer))
    {
        json.WriteStartObject();
        Context.Ops.Write(json, pick, new Context { Shelf = new ShelfKey(3) });
        json.WriteEndObject();
    }
    var text = System.Text.Encoding.UTF8.GetString(buffer.WrittenSpan);
    Eq("{\"shelf\":{\"Id\":3}}", text, "written as its JSON");
    var read = new Context();
    using var doc = JsonDocument.Parse(text);
    Eq(null, Context.Ops.Read(pick, doc.RootElement, t, ref read), "read back");
    Eq(new ShelfKey(3), read.Shelf, "the same key");
    using var wrong = JsonDocument.Parse("{\"shelf\":\"three\"}");
    Eq(true, Context.Ops.Read(pick, wrong.RootElement, t, ref read)?.StartsWith("shelf:") == true, "a value its JSON does not read: refused, by its name");
});

Run("Context: the log writes each command as a client sends it, its declared fields beside its arguments", () =>
{
    var (t, _, na, nb) = ShelfWithItems();
    var (a, b) = (na.Id, nb.Id);
    var model = new Model<Context>((tree, _, in _, _) => SetChild(tree, Subtree(tree, N.Shelf), N.Count, Exprs.Lit(1L)), store: t, context: Context.Ops);
    using (model.ContextScope(model.GetCtx() with { Item = a, ItemFrom = a, ItemTo = b }))
        model.Push(new TestCmd.Item_Swap());
    model.Run();
    var buffer = new System.Buffers.ArrayBufferWriter<byte>();
    using (var json = new Utf8JsonWriter(buffer))
        ModelJson.Log(json, model, CmdJson.For(Json.Default.Options, TestCmdOps.All), TestCmdOps.All, 0);
    var log = System.Text.Encoding.UTF8.GetString(buffer.WrittenSpan);
    Eq(true, log.Contains($"{{\"$cmd\":\"item.swap\",\"item_from\":\"{a}\",\"item_to\":\"{b}\"}}"), $"its from and to, not its item: {log}");
});

Run("Context: on the wire a command has only the fields it declares, beside its arguments; read back, a node of another name refused", () =>
{
    var (t, lists, na, nb) = ShelfWithItems();
    var (a, b) = (na.Id, nb.Id);
    var swap = TestCmdOps.Of(new TestCmd.Item_Swap());
    var all = new Context { Item = a, ItemFrom = a, ItemTo = b, View = a };
    var buffer = new System.Buffers.ArrayBufferWriter<byte>();
    using (var json = new Utf8JsonWriter(buffer))
    {
        json.WriteStartObject();
        Context.Ops.Write(json, swap, all);
        json.WriteEndObject();
    }
    var text = System.Text.Encoding.UTF8.GetString(buffer.WrittenSpan);
    Eq($"{{\"item_from\":\"{a}\",\"item_to\":\"{b}\"}}", text, "its two, not item, not the view");

    var read = new Context();
    using var doc = JsonDocument.Parse(text);
    Eq(null, Context.Ops.Read(swap, doc.RootElement, t, ref read), "read back");
    Eq((a, b, true), (read.ItemFrom, read.ItemTo, read.Item.IsNone), "its two, the rest none");

    using var wrong = JsonDocument.Parse($"{{\"item_from\":\"{lists.Id}\"}}");
    Eq(true, Context.Ops.Read(swap, wrong.RootElement, t, ref read)?.Contains("names no item") == true, "a list where an item goes: refused");
});

Run("Views: one state per node, kept while asked for, dropped when not, or when its node is gone", () =>
{
    var (t, _, a, b) = ShelfWithItems();
    var idA = a.Id;
    var views = new ViewStates();
    var va = Views.From(views, a.Id, frame: 1);
    Views.User<List<int>>(va).Add(7);
    Eq(7, Views.User<List<int>>(Views.From(views, a.Id, frame: 2))[0], "the same state, and its data, the next frame");
    Views.From(views, b.Id, frame: 2);
    Views.Evict(views, t, frame: 2);
    Eq(2, views.ByNode.Count, "both asked for in frame 2: kept");
    Views.From(views, a.Id, frame: 3);
    Views.Evict(views, t, frame: 3);
    Eq(1, views.ByNode.Count, "b not asked for in frame 3: dropped");
    Nodes.ReleaseModelNode(t, a);
    Views.From(views, idA, frame: 4);   // asked for, but its node is gone
    Views.Evict(views, t, frame: 4);
    Eq(false, views.ByNode.ContainsKey(idA), "a's node released: dropped");
});

Run("cmdgen: the names' metadata, from the constants' attributes", () =>
{
    var name = N.Meta.First(m => m.Name == N.Name);
    Eq(("Name", "What it is called.", true, EvalTypes.Text), (name.Label, name.Description, name.Editable, name.ValueType), "a name's label, description, editable, value type");
    var item = N.Meta.First(m => m.Name == N.Item);
    Eq("Shelf item", item.Label, "its [Label]");
    Eq("item.mark", string.Join(",", item.Row.Select(o => o.Wire)), "its row: the commands a menu on it offers");
    Eq((false, null), (N.Meta.First(m => m.Name == N.Rule).Editable, N.Meta.First(m => m.Name == N.Rule).ValueType), "no attributes: not editable, any expression");
    Eq(EvalTypes.Real, N.Meta.First(m => m.Name == N.Weight).ValueType, "[Value<double>]: a real");
});

Run("Lenses: called, the value seen through the lens; lenses stack; arguments split as the lens says; a leaf read kept where it is", () =>
{
    var (t, lists, a, _) = ShelfWithItems();
    var ctx = Reading(t);
    var lenses = new LensTable();
    var crop = new LensFunc { Name = "crop", Params = [new("from", ArgWhen.Once, "Where it starts.")] };
    var tableLens = new LensFunc { Name = "table", Params = [new("columns", ArgWhen.PerPart, "What each column shows of a part.", Repeats: true)] };
    lenses.ByName.Add(tableLens.Name, tableLens);
    lenses.ByName.Add(crop.Name, crop);
    foreach (var lens in lenses.ByName.Values) ctx.Add(lens.Name, new Value(lenses.Callable, 0, 0, 0, lens));
    var items = Exprs.Name("shelf").Get("lists");

    // A lens: the same value, its type carrying the lens, its kind and steps what it shows'.
    var table = Eval.Run(Exprs.Call("table", items, Exprs.It.Get("name")));
    Eq(EvalKind.Parts, table.Kind, "a table of parts is parts");
    Eq(3L, table.Type!.Count!(table), "its steps are what it shows'");
    Eq("table", table.Type.Lens!.Func.Name, "its lens");
    Eq("it.name", Exprs.Text(table.Type.Lens.PerPart[0]), "its columns: its per-part arguments");
    Eq("table(shelf.lists, it.name)", Exprs.Text(table.Type.Lens.Call), "the call as written, kept");
    var call = Exprs.Call("table", items, Exprs.It.Get("name"));
    int made = lenses.LensedTypes.Count;
    var once = Eval.Run(call);
    Eq(true, ReferenceEquals(once.Type, Eval.Run(call).Type), "the same call again: the same type, from the lens table's cache");
    Eq(made, lenses.LensedTypes.Count, "a call built again, saying what one before said: its type found, none made");
    Eval.Run(Exprs.Call("table", items, Exprs.It.Get("title")));
    Eq(made + 1, lenses.LensedTypes.Count, "another call: made once, on its first miss");

    // Stacked: both kept, each with its own arguments.
    var both = Eval.Run(Exprs.Call("crop", Exprs.Call("table", items, Exprs.It.Get("name")), Exprs.Lit(1)));
    Eq(true, Lenses.Of(both, crop) is { Once.Length: 1 } && Lenses.Of(both, tableLens) is { PerPart.Length: 1 }, "a lens over a lens keeps both");
    Eq(ModelEval.NodeType, EvalTypes.Bare(both.Type), "under both, the node");
    Eq("1", Exprs.ValueText(Eval.Run(Lenses.Of(both, crop)!.Once[0])), "a once argument, kept as written, evaluated when asked");

    // A leaf read: its value, kept where it is (its node).
    var seen = Eval.Run(items.At(1).Get("name"));
    Eq(EvalKind.Text, seen.Kind, "a leaf: its value");
    Eq("\"pear\"", Exprs.ValueText(seen), "its value");
    Eq(Kid(a, N.Name).Id, ModelEval.IdOf(seen), "kept where it is: its node, from its place in the model space");

    // A data lens: its steps in place of what it shows', for whoever reads it.
    var first = new LensFunc { Name = "first", Count = (in Value _) => 1 };
    lenses.ByName.Add(first.Name, first);
    ctx.Add(first.Name, new Value(lenses.Callable, 0, 0, 0, first));
    Eq("1", Exprs.ValueText(Eval.Run(Exprs.Call("count", Exprs.Call("first", items)))), "count through a data lens: its own");
});

Run("Parse: an address literal finds its node through the model, as one built in code does", () =>
{
    var (t, _, a, _) = ShelfWithItems();
    Reading(t);
    long id = a.Id.Value;
    Eq("\"pear\"", Exprs.ValueText(Eval.Run(Parsed($"${id}.name"))), "$id.name, parsed");
    Eq($"none: ${id + 99} is gone", Exprs.ValueText(Eval.Run(Parsed($"${id + 99}.name"))), "an address naming no node: none, at evaluation, and why");
});


Run("Value: a row's field read by key is a Value, as the evaluator's: a number, a text, a node by its id, an expression", () =>
{
    var id = new NodeId(7);
    Eq(-7L, Value.Of(-7).AsInt, "an int");
    Eq(0.55, Value.Of(0.55).AsReal, "a real");
    Eq(true, Value.Of(true).AsBool, "a bool");
    Eq("#5E5E66", Value.Of("#5E5E66").AsText, "a text");
    Eq(true, Value.Of(id) is { Type: var node } v7 && v7.AsNodeId == id && node == EvalTypes.Node, "a node, by its id (its place in the model space)");
    Eq("$7", Exprs.ValueText(Value.Of(id)), "printed as an address");
    Eq("", Value.Of(-7).AsText, "an int read as a text: none");
});

Run("Arrays: a value in a space, its type nested arrays over a number; indexing steps the offset and the type; a number read through the context's read; its range, its shape; a lens stays on its parts", () =>
{
    // The space: 2 × 3 of u16, 0..5, little-endian, kind 7.
    byte[] bytes = [0, 0, 1, 0, 2, 0, 3, 0, 4, 0, 5, 0];
    var space = new EvalSpace(7, 42);
    var ctx = new EvalContext
    {
        ReadSpace = (in EvalSpace s, long offset, Span<byte> into) =>
            s == space && offset >= 0 && offset + into.Length <= bytes.Length && bytes.AsSpan((int)offset, into.Length).TryCopyTo(into),
    };
    Eval.Select(ctx);
    var lenses = new LensTable();
    var text = new LensFunc { Name = "text" };   // a lens that only says something: its value seen through it, as it is
    ctx.Add(text.Name, new Value(lenses.Callable, 0, 0, 0, text));
    var type = Arrays.Array(2, Arrays.Array(3, EvalTypes.U16));
    Eq(true, ReferenceEquals(type, Arrays.Array(2, Arrays.Array(3, EvalTypes.U16))), "interned: the same type");
    ctx.Add("a", Eval.ValueFromSpace(type, space, 0));
    Value Run(string text) => Eval.Run(ExpParser.Parse(text, out _)!);

    Eq(2L, Eval.Count(Run("a")), "its count");
    Eq("u16 2 × 3", Exprs.ValueText(Run("a")), "printed: its number type and its shape");
    var row = Run("a[1]");
    Eq(true, ReferenceEquals(row.Type, Arrays.Array(3, EvalTypes.U16)), "a part: the element's type");
    Eq(6L, Eval.OffsetOf(row), "at the offset stepped: 1 × 3 × 2 bytes");
    Eq(4L, Run("a[1][1]").AsInt, "an element: read through the context's read");
    Eq(true, ReferenceEquals(Run("a[1][1]").Type, EvalTypes.U16), "of its own number type: a u16 read is a u16");
    Eq("u16", Run("a[1][1].elem").AsText, "a number's elem: its own type's name");
    Eq(true, Run("a[2]").IsNone, "past its count: none");
    Eq(true, Eval.RangeOf(row, out var range) && range == new SpaceRange(space, 6, 6), "a part's range: its space, its offset, its type's size");
    Eq("u16", Run("a.elem").AsText, "elem: the number type's name");
    Eq("2 × 3", Exprs.ValueText(Run("a.shape")), "shape: the counts down the nesting");
    Eq(3L, Run("a.shape[1]").AsInt, "shape[1]");
    Eq(12L, Run("a.length").AsInt, "length: its bytes");

    var seen = Run("text(a)");
    Eq(true, Eval.RangeOf(seen, out var through) && through == new SpaceRange(space, 0, 12), "a lensed array's range: through its lens");
    Eq("text", Run("text(a)[1]").Type?.Lens?.Func.Name, "a lensed array's part: seen through the lens still");
    Eq(5L, Run("text(a)[1][2]").AsInt, "and its element, read");

    // How a value was reached: what it was evaluated from; a part stepped to by code, its parent's and the step, made once
    Eq("a[1]", Exprs.Text(Run("a[1]").Expr!), "evaluated: its expression");
    var whole = Run("a");
    var part = Eval.At(whole, 1);
    Eq("a[1]", Exprs.Text(part.Expr!), "a part stepped to: its parent's, indexed");
    Eq(true, ReferenceEquals(part.Expr, Eval.At(whole, 1).Expr), "stepped to again: the same expression, found, not made");
    Eq("a.shape", Exprs.Text(Eval.Member(whole, "shape").Expr!), "a member stepped to: its parent's, and the name");
    Eq(true, Run("a[1]").Equals(Eval.At(whole, 1)), "equal however it was reached");
    Eq("a[1]", Exprs.Text(Eval.At(Run("text(a)"), 1).Expr!), "a part of a value reached through a lens: a part of what the lens is over");

    ctx.ReadSpace = (in EvalSpace _, long _, Span<byte> _) => false;
    Eq(Status.Pending, Run("a[0][0]").Status, "bytes not there yet: pending");
});

Run("NodeId: written #1043, read back (with or without its #), and in a command's JSON as that string", () =>
{
    var id = new NodeId(1043);
    Eq("#1043", id.ToString(), "its text");
    Eq(true, NodeId.TryParse("#1043", out var back) && back == id, "read back");
    Eq(true, NodeId.TryParse("1043", out back) && back == id, "and without its #");
    Eq(false, NodeId.TryParse("23#1043", out _), "a slot and an id: not an id");
    Eq(false, NodeId.TryParse("a7", out _), "not a number");
});

Run("cmdgen: the table holds each command's wire name, label, description, contracts and arguments", () =>
{
    var set = TestCmdOps.ByWire("counter.increment_by")!;
    Eq("Add", set.Label, "its [Label]");
    Eq("Adds to the count.", set.Description, "its [Description]");
    Eq(OpFlags.None, set.Flags, "no contract");
    Eq(typeof(TestCmd.Counter_IncrementBy), set.Type, "its type");
    Eq("Amount:int:How much to add.", string.Join(',', set.Args.Select(a => $"{a.Name}:{a.Type}:{a.Description}")), "its argument");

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
    Eq(11, TestCmdOps.All.Length, "every command");
});

Run("CmdJson: one JSON for Cmd, the app's commands and the library's by their $cmd names; an app's with a built-in's name refused at startup", () =>
{
    var json = CmdJson.For(Json.Default.Options, TestCmdOps.All);
    Eq(new TestCmd.Counter_IncrementBy(4), JsonSerializer.Deserialize("{\"$cmd\":\"counter.increment_by\",\"Amount\":4}", json), "the app's");
    var set = JsonSerializer.Deserialize("{\"$cmd\":\"node.set\",\"Node\":\"#4\",\"Key\":\"zoom\",\"Value\":\"2\"}", json) as BuiltinCmd.Node_Set;
    Eq("#4 zoom 2", set is null ? "none" : $"{set.Node} {set.Key} {Exprs.Text(set.Value!)}", "the library's, through the same JSON");
    Eq("{\"$cmd\":\"node.set\",\"Node\":\"#4\",\"Key\":\"zoom\",\"Value\":\"2\"}", JsonSerializer.Serialize<Cmd>(set!, json), "written as read");
    OpInfo clash = TestCmdOps.All[0] with { Wire = "node.set" };
    bool refused;
    try { CmdJson.For(Json.Default.Options, [clash]); refused = false; }
    catch (InvalidOperationException) { refused = true; }
    Eq(true, refused, "an app's node.set: two commands of one name");
});

Run("cmdgen: the wire ctx are the JSON's", () =>
{
    var json = JsonSerializer.Serialize<TestCmd>(new TestCmd.Counter_IncrementBy(4), Json.Default.TestCmd);
    Eq("{\"$cmd\":\"counter.increment_by\",\"Amount\":4}", json, "written");
    Eq(new TestCmd.Counter_IncrementBy(4), JsonSerializer.Deserialize(json, Json.Default.TestCmd), "read back");
});

Run("it: a stack of parents; each evaluated once, under the ones below it; none at the top; put back after a scope", () =>
{
    var ctx = new EvalContext();
    Eval.Select(ctx);
    Eval.AddBuiltinFunctionSymbols(ctx);
    int evaluated = 0;
    ctx.Add("counted", EvalTypes.Function("counted", "Its argument, counting how often it is called.",
        (in Value _, ReadOnlySpan<Value> args, Expr.Call _) => { evaluated++; return args.Length == 1 ? args[0] : Value.None; }));
    Value Run(string text) => Eval.Run(ExpParser.Parse(text, out _)!);

    Eq(true, Run("it").IsNone, "no parent: none");
    using (Eval.PushIt(ExpParser.Parse("counted(7)", out _)!))
    {
        Eq(0, evaluated, "pushed: not evaluated yet");
        Eq(7L, Run("it").AsInt, "it: the parent's value");
        Eq(7L, Run("it").AsInt, "read again");
        Eq(1, evaluated, "evaluated once, the first time it was read");
        using (Eval.PushIt(ExpParser.Parse("counted(it)", out _)!))   // a parent over the one below it
            Eq(7L, Run("it").AsInt, "a parent's own it: the one under it");
        Eq("counted(7)", Exprs.Text(Eval.ItExpr()!), "its expression: as pushed");
        using (Eval.PushIt(Value.Of(3)))
            Eq(3L, Run("it").AsInt, "a value pushed as it is");
        using (Eval.PushNoIt())
            Eq(true, Run("it").IsNone, "at the top of an evaluation: none");
        Eq(7L, Run("it").AsInt, "after each scope: the parent as it was");
    }
    Eq(true, Run("it").IsNone, "popped: none again");
    Eq(0, ctx.ParentCount, "nothing left pushed");
});

//- the text form: ExpParser reads what Exprs.Text prints (docs/proposals/expression-grammar.md)

// The same expression, node for node: Call's arguments are an array, which record equality compares
// by reference, so compared here by their elements.
static bool SameExpr(Expr a, Expr b) => (a, b) switch
{
    (Expr.Name x, Expr.Name y) => x.Id == y.Id,
    (Expr.It, Expr.It) => true,
    (Expr.Member x, Expr.Member y) => x.Key == y.Key && SameExpr(x.Of, y.Of),
    (Expr.Index x, Expr.Index y) => SameExpr(x.Of, y.Of) && SameExpr(x.At, y.At),
    (Expr.Call x, Expr.Call y) => SameExpr(x.Callee, y.Callee) && x.Args.Length == y.Args.Length && x.Args.Zip(y.Args).All(z => SameExpr(z.First, z.Second)),
    (Expr.Lit x, Expr.Lit y) => x.Value.Type == y.Value.Type && x.Value.At == y.Value.At && x.Value.Id.Equals(y.Value.Id)
                               && (x.Value.Real == y.Value.Real || double.IsNaN(x.Value.Real) && double.IsNaN(y.Value.Real)) && Equals(x.Value.Holder, y.Value.Holder),
    (Expr.Not x, Expr.Not y) => SameExpr(x.Of, y.Of),
    (Expr.Binary x, Expr.Binary y) => x.Op == y.Op && SameExpr(x.Left, y.Left) && SameExpr(x.Right, y.Right),
    _ => false,
};

static Expr Parsed(string text) =>
    ExpParser.Parse(text, out var error) ?? throw new Exception($"did not parse: {ExpParser.Describe(text, error)}");

Run("Parse: each form of Expr, and printed back as written", () =>
{
    string[] texts =
    [
        "root", "it", "it.mode.source", "root.graph.mode[2]", "vessels(it.mode)", "f()", "f(a)(b)", "a.b[0](x).c",
        "3", "-1", "0", "2.5", "2.0", "-0.25", "1E-05", "\"Arterial\"", "\"a \\\"b\\\" \\\\ c\\n\"", "true", "false", "$15",
        "!it.done", "!!a", "a == b", "a != b", "a < b", "a <= b", "a > b", "a >= b", "a && b", "a || b",
        "a && b && c", "a || b && c", "(a || b) && c", "a && (b && c)", "!a == b", "!(a == b)", "(a < b) == c",
        "(!a).b", "(a && b).c", "x[i == 0]", "table(cases, it.title, vessels(it.mode).volume_ml)",
        "count(root.lists.item) > 2 && it.weight != -1", "it.it.true.false",
    ];
    foreach (var text in texts) Eq(text, Exprs.Text(Parsed(text)), $"`{text}` read and printed");
});

Run("Parse: what Exprs.Text prints reads back as the same expression", () =>
{
    var it = Exprs.It;
    Expr[] built =
    [
        Exprs.Call("table", Exprs.Name("cases"), it.Get("title"), Exprs.Call("vessels", it.Get("mode")).Get("volume_ml")),
        it.Get("weight").Op(BinaryOp.Greater, Exprs.Lit(1.0)),
        it.Get("a").Op(BinaryOp.And, it.Get("b").Op(BinaryOp.And, it.Get("c"))),                      // leaning right: kept by parentheses
        it.Get("a").Op(BinaryOp.Or, it.Get("b")).Op(BinaryOp.And, it.Get("c")),
        it.Get("a").Op(BinaryOp.Eq, it.Get("b")).Op(BinaryOp.Eq, it.Get("c")),                                                     // a comparison of a comparison
        new Expr.Not(it.Get("a").Op(BinaryOp.Eq, Exprs.Lit(0))),
        new Expr.Member(new Expr.Not(it), "x"),
        Exprs.Lit(2.0), Exprs.Lit(0.1), Exprs.Lit(1e300), Exprs.Lit(-7), Exprs.Lit(long.MinValue),
        Exprs.Lit("quote \" backslash \\ tab \t line \n end"),
        new Expr.Lit(Value.Of(new NodeId(1043))).Get("name"),
        Exprs.Name("root").Get("lists").Get("item").At(Exprs.Lit(0)),
    ];
    foreach (var e in built)
    {
        var text = Exprs.Text(e);
        Eq(true, SameExpr(e, Parsed(text)), $"`{text}` reads back as what printed it");
    }
});

Run("Parse: precedence and grouping, as the tree they make", () =>
{
    var e = Parsed("a || b && c == d");
    Eq(true, e is Expr.Binary { Op: BinaryOp.Or, Right: Expr.Binary { Op: BinaryOp.And, Right: Expr.Binary { Op: BinaryOp.Eq } } }, "|| loosest, then &&, then ==");
    Eq(true, Parsed("a && b && c") is Expr.Binary { Op: BinaryOp.And, Left: Expr.Binary { Op: BinaryOp.And } }, "a chain leans left");
    Eq(true, Parsed("!a == b") is Expr.Binary { Left: Expr.Not }, "! binds tighter than a comparison");
    Eq(true, Parsed("!a.b") is Expr.Not { Of: Expr.Member }, "a step binds tighter than !");
    Eq(true, Parsed("3.x") is Expr.Member { Of: Expr.Lit { Value.Kind: EvalKind.Int }, Key: "x" }, "a point without a digit after it is a step");
    Eq(EvalKind.Int, Parsed("2") is Expr.Lit l ? l.Value.Kind : EvalKind.None, "2 is an int");
    Eq(EvalKind.Real, Parsed("2.0") is Expr.Lit r ? r.Value.Kind : EvalKind.None, "2.0 is a real");
    Eq(EvalTypes.Node, Parsed(" $15 ") is Expr.Lit a ? a.Value.Type : null, "an address: a node, by its id");
    Eq("table(cases, it.title)", Exprs.Text(Parsed("  table ( cases ,\n\tit . title )  ")), "space between tokens means nothing");
});

Run("Parse: a text that is not an expression says where it stopped and what it wanted", () =>
{
    (string Text, int At, string Expected)[] bad =
    [
        ("", 0, "an expression"),
        ("heat(plane(fit, \"tmax\")", 23, "\",\" or \")\""),
        ("a.", 2, "a key after \".\""),
        ("a[0", 3, "\"]\""),
        ("(a", 2, "\")\""),
        ("a b", 2, "the end, or an operator"),
        ("a < b < c", 6, "no second comparison: add parentheses"),
        ("a = b", 2, "\"==\""),
        ("a & b", 2, "\"&&\""),
        ("\"open", 0, "a closing '\"'"),
        ("$", 0, "an address: $ and digits"),
        ("$ 15", 0, "an address: $ and digits"),
        ("$99999999999999999999", 0, "an address whose id fits a long"),
        ("99999999999999999999", 0, "an int that fits a long"),
        ("- 1", 0, "an expression"),
        ("f(a,)", 4, "an expression"),
        ("it.1", 3, "a key after \".\""),
    ];
    foreach (var (text, at, expected) in bad)
    {
        Eq(null, ExpParser.Parse(text, out var error), $"`{text}` does not parse");
        Eq(new ParseError(at, expected), error, $"`{text}`: where and why");
    }
    ExpParser.Parse("f(x", out var e2);
    Eq("f(x\n   ^ at 3: expected \",\" or \")\"", ExpParser.Describe("f(x", e2), "described: a caret under where it stopped");
});

Run("Parse: spans give each node its place in the text", () =>
{
    var spans = new Dictionary<Expr, (int From, int To)>(ReferenceEqualityComparer.Instance);
    const string text = "vessels(it.mode).volume_ml > 2";
    var e = ExpParser.Parse(text, out _, spans)!;
    var compare = (Expr.Binary)e;
    var member = (Expr.Member)compare.Left;
    Eq("vessels(it.mode).volume_ml > 2", text[spans[e].From..spans[e].To], "the whole");
    Eq("vessels(it.mode).volume_ml", text[spans[member].From..spans[member].To], "a step: from where its value starts");
    Eq("it.mode", text[spans[((Expr.Call)member.Of).Args[0]].From..spans[((Expr.Call)member.Of).Args[0]].To], "an argument");
    Eq("2", text[spans[compare.Right].From..spans[compare.Right].To], "a literal");
});

Run("Parse: an expression in JSON is its text, both ways", () =>
{
    var e = Parsed("table(root.lists.item, it.name, it.weight > 1.5)");
    var json = JsonSerializer.Serialize(e);
    Eq("\"table(root.lists.item, it.name, it.weight \\u003E 1.5)\"", json, "written as its text");
    Eq(true, SameExpr(e, JsonSerializer.Deserialize<Expr>(json)!), "read back as the same expression");
    string? why = null;
    try { JsonSerializer.Deserialize<Expr>("\"f(\""); } catch (JsonException ex) { why = ex.Message; }
    Eq("f(\n  ^ at 2: expected an expression", why, "a text that does not parse: the parser's description");
});

//- Status: why a value is none, said where it was made

// A shelf with its items, the language's builtins, and `later`: a hook that answers pending, as a
// cache does for what it has not made yet.
EvalContext StatusShelf()
{
    var (t, _, _, _) = ShelfWithItems();
    var ctx = Reading(t);
    ctx.Add("later", EvalTypes.Function("later", "Answers pending.",
        (in Value _, ReadOnlySpan<Value> _, Expr.Call _) => new Value(null, 0, 0, 0, "the thing asked for") { Status = Status.Pending }));
    return ctx;
}

string Said(EvalContext ctx, string text) => Exprs.ValueText(Eval.Run(Parsed(text)));

Run("Status: a name nothing registered", () =>
{
    var ctx = StatusShelf();
    Eq("none: cupboard is no name", Said(ctx, "cupboard.lists"), "the first step's why, through the steps after it");
});

Run("Status: a member the node does not have", () =>
{
    var ctx = StatusShelf();
    Eq("none: shelf.lists.titel is no member", Said(ctx, "shelf.lists.titel"), "no member, by its name");
});

Run("Status: a part that is not there", () =>
{
    var ctx = StatusShelf();
    Eq("none: shelf.lists[7] is no part", Said(ctx, "shelf.lists[7].name"), "past the last");
});

Run("Status: a call of what cannot be called", () =>
{
    var ctx = StatusShelf();
    Eq("none: shelf(1) is not a function", Said(ctx, "shelf(1)"), "a node is not a function");
});

Run("Status: pending stays pending through the steps and conditions after it", () =>
{
    var ctx = StatusShelf();
    Eq("pending: the thing asked for not produced yet", Said(ctx, "later()"), "the hook's own status");
    Eq("pending: the thing asked for not produced yet", Said(ctx, "later().volume_ml"), "a member of it: still pending, not no member");
    Eq("pending: the thing asked for not produced yet", Said(ctx, "later() > 2 && true"), "a condition on it: not known yet");
    Eq("pending: the thing asked for not produced yet", Said(ctx, "!later()"), "nor its not");
});

//- the tree as a test writes it: a node from its parent, a value by the field

static ModelNode New(ModelStore t, ModelNode parent, string name, Expr? value = null)
    => Nodes.ModelNodeFromParent(t, parent, name, value);

static ModelNode Subtree(ModelStore t, string name) => Nodes.Child(t.Root, name) ?? throw new Exception($"no subtree {name}");

static long IntOf(ModelNode? node) => Nodes.LiteralOf(node).AsInt;
static string TextOf(ModelNode? node) => Nodes.LiteralOf(node).AsText;

static int ChildCount(ModelNode node)
{
    int n = 0;
    for (var c = node.First; c is not null; c = c.Next) n++;
    return n;
}

static ModelNode? NextNamed(ModelNode node)
{
    for (var c = node.Next; c is not null; c = c.Next)
        if (c.Name == node.Name) return c;
    return null;
}

static ModelNode? Above(ModelNode? node, string name)
{
    for (; node is not null; node = node.Parent)
        if (node.Name == name) return node;
    return null;
}

// A child a test knows is there.
static ModelNode Kid(ModelNode? parent, string name) => Nodes.Child(parent, name) ?? throw new Exception($"no {name} under {parent?.Name}");

static ModelNode ChildOrNew(ModelStore t, ModelNode parent, string name) => Nodes.Child(parent, name) ?? New(t, parent, name);

static void SetChild(ModelStore t, ModelNode parent, string name, Expr? value) => ChildOrNew(t, parent, name).Value = value;

static ModelNode ChildForOrNew(ModelStore t, ModelNode parent, string name, NodeId key) =>
    Nodes.ChildFor(parent, name, key) ?? New(t, parent, name, Exprs.Lit(Value.Of(key)));

// a move as a test makes it: out of its parent's list, the last of the new one
static void Move(ModelStore t, ModelNode node, ModelNode parent)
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
[JsonPolymorphic(TypeDiscriminatorPropertyName = "$cmd")]
public abstract partial record TestCmd
{
    [Label("Add"), Description("Adds to the count.")]
    public sealed record Counter_IncrementBy([Description("How much to add.")] int Amount) : TestCmd;

    [Label("Reset"), Description("Sets the count to zero.")]
    public sealed record Counter_Reset : TestCmd;

    // No [Label], no [Description]: cmdgen warns (CMDGEN5), and the table makes do.
    public sealed record Counter_Set(int Value) : TestCmd;

    [Description("Reads the count.")]
    [ReadsOnly]
    public sealed record Counter_Peek : TestCmd;

    [Description("Writes the count into scratch: an unlogged root.")]
    public sealed record Counter_Scratch : TestCmd;

    [Description("Not handled anywhere: cmdgen warns (CMDGEN4).")]
    public sealed record Counter_Unused : TestCmd;

    [Description("Carries a handle: its JSON is the handle's text.")]
    public sealed record Counter_Point(NodeId At) : TestCmd;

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

[JsonSerializable(typeof(TestCmd))]
partial class Json : JsonSerializerContext;

// The shelf's names: what cmdgen writes N.Meta from.
[NodeNames]
public static partial class N
{
    [Description("The tests' logged root: what a shelf holds.")]
    public const string Shelf = "shelf";

    [Description("A count: the tests' apply's.")] [Value<long>]
    public const string Count = "count";

    [Description("The items, in order, and a title among them.")]
    public const string Lists = "lists";

    [Description("What the list is called.")] [Value<string>]
    public const string Title = "title";

    [Label("Shelf item"), Description("An item.")] [Row(typeof(TestCmd.Item_Mark))]
    public const string Item = "item";

    [Description("What it is called.")] [Editable] [Value<string>]
    public const string Name = "name";

    [Description("How much it counts.")] [Editable] [Value<double>]
    public const string Weight = "weight";

    [Description("Which item to pick: an expression, kept as written.")]
    public const string Rule = "rule";

    [Description("The item a list frames.")] [Value<NodeId>]
    public const string Framed = "framed";

    [Description("A note: anything, an expression, set from outside.")] [Editable]
    public const string Note = "note";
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

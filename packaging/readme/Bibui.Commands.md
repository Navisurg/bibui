# Bibui.Commands

An app's model and the commands that change it. The model is a tree of nodes, each with a typed
row of facts; every change is a command record, pushed from wherever it starts (a button, a key,
a test port, an agent) and applied in one place, in the order pushed. Values in the model are read
through a small expression language and seen through lenses. Before the app compiles, cmdgen
writes what the declarations imply: typed ids, row tables, wire names, push methods and a table
of what each command is.

```csharp
using System.ComponentModel;
using System.Text.Json.Serialization;
using Bibui.Commands;

[NodeSet]
public static partial class Node
{
    public sealed record Root();

    [Description("A panel: a node shown through a lens.")]
    [In(typeof(Root), Many = true)]
    [Row(typeof(AppCmd.Panel_Close))]                 // the buttons a panel's row shows
    public sealed record Panel(NodeId Shows, Expr? Lens);
}

[CommandSet]
[JsonPolymorphic(TypeDiscriminatorPropertyName = "$cmd")]
public abstract partial record AppCmd                 // cmdgen makes it a Cmd
{
    [Description("Closes a panel.")]
    [Context.DependsOn<PanelId>]                      // what it reads from the context: the panel it is in
    public sealed record Panel_Close : AppCmd;
}

static void Apply(Model<Context> model, Cmd cmd, in Context ctx, Pushes<Context> push)   // the app's commands; the built-ins are the model's
{
    switch (cmd)
    {
        case AppCmd.Panel_Close: Nodes.Release(model.Tree, ctx.Panel); break;
    }
}

var model = new Model<Context>(Apply, wake: runtime.RequestFrame, context: Context.Ops);
using (model.ContextScope(model.GetCtx() with { Panel = panel }))
    model.Push(new AppCmd.Panel_Close());   // queued with the context on top; applied at model.Run(), at the top of the next frame
```

- **Nodes.** A `[NodeSet]` declares the app's kinds of node as records. Each kind gets a typed id
  (`PanelId`), a record struct whose zero value is no node, so lookups return it instead of null.
  A node's facts are its row, in its kind's table: read with `id.RowFromId(store)` or a getter
  per field, written whole with `Modify`. `[In]` says where a kind may sit in the tree; the tree
  itself (`ModelTree`, edited through `Nodes`) holds only ids, kinds and links.
- **Commands.** A command is a record nested in an `abstract partial record` marked
  `[CommandSet]`. Its wire name comes from its type name (`Panel_Close` is `panel.close`), and
  it is sent and logged as one line, its name and its arguments in order, each a simple value or
  an expression: `panel.open(cases.keys, "Cases")`, `node.set($18, 5, "fps")` (`Parse`). The
  expression parser reads it, so a line of the log can be sent again as it is. The library's own
  commands (`BuiltinCmd`: `node.set`, `node.new`, `node.delete`, `node.move`) go through the
  same model, log and wire.
- **The context** is the environment a command runs in (which panel, which case); its
  arguments are what to do. A command declares what it reads, `[Context.DependsOn<PanelId>]`,
  with a `Role` (`From`, `To`) for a second of a type. What it reads may be any type: a node of
  the model (`PanelId`), or a key of a layer's (`CaseKey`). cmdgen makes the app's `Context`, a
  field per type and role some command declares, named by the type (`Panel`, `PanelFrom`,
  `Case`), and `View`. Code says where it is in a scope (`model.ContextScope(model.GetCtx() with
  { … })`), and a command is queued with the top; its apply is given it. A context never comes on
  the wire: the bottom of the stack is the app's, set from its tree each frame
  (`model.SetContext`, from what is selected), and a command of the app's own selects
  (`panel.focus($7)`).
- **The `Model<Context>`** is the only writer of the tree. It queues what is pushed and applies
  it in `Run`, one command at a time, each in its context; commands pushed while one is applied
  run in the same `Run`, in its context unless given another. A command that changed the tree
  publishes a generation, kept in a log with the command that made it and its context
  (`TryEntry`), so an older generation can still be read.
- **Expressions and lenses.** `Expr` is a small language over everything the app exposes:
  the model's nodes and fields, and whatever symbols an app adds for its layers (a cache, a
  file, a computed layer). A lens is a function call that says how a value is seen
  (`bitmap(it, 960, 540, RGBA8)`, `rows(it, …)`); the app draws a value by its lens.
- **What a command is.** `[Description]` on the record and its arguments, `[Label]`, `[Short]`
  and `[Icon]` for where it is shown, and `[ReadsOnly]`. cmdgen copies them into a table,
  `<Set>Ops.All`: an `OpInfo` per command, with what it reads from the context and, for one
  without arguments, the command itself (`OpInfo.Cmd`), so library code can show a node's row of
  commands for any app and the app pushes the one pressed. Nothing is reflected.
- **Reading the model from outside.** `Parse` writes the tree as text, with ids or without, and
  a command as a line, and reads both back, for a test port, a CLI or a saved subtree.

cmdgen runs as a build step the package brings (`buildTransitive`), before the compiler. It
warns of a command no `case` handles (CMDGEN4), and of one with no `[Description]` (CMDGEN5).

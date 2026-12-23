# Bibui.Models

An app's model and the commands that change it. The model is a tree of nodes, each holding a string;
what a string means is the app's. Every change to the app's state is a command record, pushed from
wherever it starts (a button, a key, an agent's line) and applied in one place, in the order
pushed. Before the app compiles, cmdgen writes what the declarations imply: wire names, push
methods and a table of what each command is.

```csharp
using System.ComponentModel;
using Bibui.Models;

[CommandSet]
public abstract partial record AppCmd                 // cmdgen makes it a Cmd
{
    [Description("Closes a panel.")]
    [Context.DependsOn("panel")]                      // what it reads from the context: the panel it is in
    public sealed record Panel_Close : AppCmd;
}

static void Apply(Model<Context> model, Cmd cmd, in Context ctx, Pushes<Context> push)   // the app's commands; the built-ins are the model's
{
    switch (cmd)
    {
        case AppCmd.Panel_Close: model.Tree.ReleaseModelNode(model.Tree.FromId(ctx.Panel)); break;
    }
}

var model = new Model<Context>(wake: runtime.RequestFrame, context: Context.Ops);
model.Listen(AppCmdOps.All, Apply);         // before the loop: this set's commands go to Apply
using (model.ContextScope(model.GetCtx() with { Panel = panel }))
    model.Push(new AppCmd.Panel_Close());   // queued with the context on top; applied at model.Run(), at the top of the next frame
```

- **The tree.** `ModelTree` holds the nodes: a root, and under it `scratch` (what is drawn and not
  kept) and the app's own subtrees, made at its setup. A node is an id, a string and links; a node
  with no children is an atom, a name is a container's string. `ModelTree` reads (`Child`,
  `ValueOfChild`, …) and writes (`SetValue`, `ModelNodeFromParent`, `ReleaseModelNode`,
  `AddChildOrWrite`), and knows nothing of commands.
- **Commands.** A command is a record nested in an `abstract partial record` marked
  `[CommandSet]`, its arguments strings. Its wire name comes from its type name (`Panel_Close` is
  `panel.close`), and it is sent and logged as one line, its name and its arguments in order:
  `node.set "#18" 5`. The library's own commands (`BuiltinCmd`: `node.set`, `node.new`,
  `node.delete`, `node.move`) go through the same model, log and wire.
- **The context** is the environment a command runs in (which panel, which case); its
  arguments are what to do. A command declares what it reads, `[Context.DependsOn("panel")]`,
  with a `Role` (`From`, `To`) for a second of a kind. What it reads may be a node (by its name) or
  a key of a layer's (`[Context.DependsOn<CaseKey>]`). cmdgen makes the app's `Context`, a field
  per name or type and role some command declares. Code says where it is in a scope
  (`model.ContextScope(model.GetCtx() with { … })`), and a command is queued with the top; its
  apply is given it. A context never comes on the wire: the bottom of the stack is the app's, set
  from its tree each frame (`model.SetContext`, from what is selected).
- **The `Model<Context>`** holds the tree (`model.Tree`) and runs what is pushed in `Run`,
  one command at a time, each in its context: `node.*` itself, any other by the apply that
  `Listen` gave its set (a name listened to twice throws). `PushCmdString(line, answer)` queues a
  line from outside, read by its set's table when it runs and answered `gen 41` (and what it
  output), or `refused: ` and why; a name nobody listens to is refused. Commands pushed while one
  is applied run in the same `Run`, in its context unless given another; one that calls
  `push.Again()` runs again in the next `Run`. Each command run is one generation, kept in the
  log with the command and its context, but a `[ReadsOnly]` one.
- **What a command is.** `[Description]` on the record and its arguments, `[Label]`, `[Short]`
  and `[Icon]` for where it is shown, and `[ReadsOnly]`. cmdgen copies them into a table,
  `<Set>Ops.All`: an `OpInfo` per command, with what it reads from the context and, for one
  without arguments, the command itself (`OpInfo.Cmd`). Nothing is reflected.
- **Text.** `Parse` writes the tree as text, with ids or without, and a command as a line, and
  reads both back, for an agent's line, a CLI or a saved subtree. The grammar is at the top of
  `Parse.cs`.

cmdgen runs as a build step the package brings (`buildTransitive`), before the compiler. It
warns of a command no `case` handles (CMDGEN4), and of one with no `[Description]` (CMDGEN5).

using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

using Bibui.Stdlib;

namespace Bibui.Commands;

/// <summary>
/// A command: the one way a model changes. The library's own (<see cref="BuiltinCmd"/>) and each app's
/// (its [CommandSet], a record deriving from this, cmdgen's table beside it) are one set to the model, its
/// log and the wire, told apart by their $cmd names (<see cref="CmdJson"/>). Not closed: a set is closed
/// in its own assembly, and cmdgen checks the app's against its apply.
/// </summary>
public abstract record Cmd;

/// <summary>
/// A model's one state change: <paramref name="cmd"/> applied to <paramref name="store"/>, in place:
/// the only thing it writes, in the context it was pushed in (<paramref name="ctx"/>: which panel, which
/// case; its arguments say what to do). It may push follow-ups through <paramref name="push"/>; they run
/// in the same <see cref="Model{TCtx}.Run"/>, after this batch, in this command's context unless given
/// another. It is given the tree to write rather than the model, so it can be run on a tree that is not
/// the model's (a dry run on a fork, a replay, a test), and cannot reach the model's log or its published
/// generations. A command that must also act on the app's runtime is the rare one: the app's apply
/// captures what it needs, and says so where it does.
/// </summary>
public delegate void Apply<TCtx>(ModelStore store, Cmd cmd, in TCtx ctx, Pushes<TCtx> push) where TCtx : struct;

/// <summary>
/// Where commands are pushed, and what they answer: what an apply is given for its follow-ups and
/// its output, and what <c>model.Cmds</c> pushes through (cmdgen's push methods:
/// <c>push.Cmds.PanelSpawn()</c>). Onto a model's queue, in the context on top of its stack (inside an
/// apply, the running command's), and its outputs; or into a list (a dry run, a test), in the context
/// it was made with, where an output goes nowhere.
/// </summary>
public readonly struct Pushes<TCtx> where TCtx : struct
{
    private readonly Model<TCtx>? _model;
    private readonly List<(Cmd Cmd, TCtx Ctx)>? _into;
    private readonly TCtx _ctx;   // the list's: what a push without one is queued with

    public Pushes(Model<TCtx> model) => _model = model;
    public Pushes(List<(Cmd Cmd, TCtx Ctx)> into, in TCtx ctx = default) => (_into, _ctx) = (into, ctx);

    /// <summary>Queues <paramref name="cmd"/> in the context on top: the running command's, inside an apply.</summary>
    public void Push(Cmd cmd)
    {
        if (_model is not null) _model.Push(cmd);
        else _into?.Add((cmd, _ctx));
    }

    /// <summary>Queues <paramref name="cmd"/> in <paramref name="ctx"/>: the running command's with a field changed (<c>ctx with { Node = x }</c>).</summary>
    public void Push(Cmd cmd, in TCtx ctx)
    {
        if (_model is not null) _model.Push(cmd, ctx);
        else _into?.Add((cmd, ctx));
    }

    /// <summary>
    /// What the command running answers, as text: a read's result (an eval's value), kept with the
    /// model's <see cref="Model{TCtx}.Outputs"/> until whoever asked takes them. A command has no return value
    /// (it is queued and runs later), so this is how a read answers its caller.
    /// </summary>
    public void Output(string text) => _model?.Outputs.Add(text);

    /// <summary>
    /// Why the command running did nothing (a node it may not touch, one gone), as text: kept with the model's
    /// <see cref="Model{TCtx}.Refusals"/> until whoever asked takes them (a test port answers it as an error).
    /// </summary>
    public void Refuse(string why) => _model?.Refusals.Add(why);
}

/// <summary>
/// The commands every model runs itself, beside its app's: the library's, so an app neither declares
/// nor applies them (Model.Run runs them; the app's apply never sees one). Pushed as any command is
/// (<see cref="Model{TCtx}.SetField"/> pushes one), logged as any is, and on the wire by their $cmd names, beside
/// the app's (<see cref="CmdJson"/>): an app's command of the same name is a mistake its JSON refuses.
/// </summary>
public abstract record BuiltinCmd : Cmd
{
    private BuiltinCmd() { }

    /// <summary>
    /// Sets a node's value to <see cref="Value"/>, kept as written: the node itself, or with <see cref="Key"/> its child
    /// of that name (made when it has none). Refused, nothing made, for a node gone, a name the app does not mark
    /// editable, or a literal its value type does not take (ModelEval.Set). The generic setter, for what knows a node
    /// only by its place (a drawer, an agent): code that knows what it writes pushes a command of its own.
    /// </summary>
    public sealed record Node_Set : BuiltinCmd
    {
        public NodeId Node;        // the node, or its parent when Key names a child
        public string Key = "";    // a child's name; empty: the node itself
        public Expr? Value;        // what it says: an expression, its text on the wire
    }

    /// <summary>Makes a node named <see cref="Name"/>, saying <see cref="Value"/>, the last child of <see cref="Node"/>. Refused under a node gone, the root itself (its subtrees are the app's setup's) or scratch (drawing's), or a name that does not read back from text.</summary>
    public sealed record Node_New : BuiltinCmd
    {
        public NodeId Node;        // its parent
        public string Name = "";
        public Expr? Value;
    }

    /// <summary>Releases a node and everything under it. Refused for a node gone, a subtree itself (the root's child), or one in scratch.</summary>
    public sealed record Node_Delete : BuiltinCmd
    {
        public NodeId Node;
    }

    /// <summary>Moves a node, everything under it with it, to be <see cref="To"/>'s child after <see cref="After"/> (its last when none). Refused for a node gone, a subtree itself, one in scratch, a place under the node itself or in another subtree, or an After that is no child of To.</summary>
    public sealed record Node_Move : BuiltinCmd
    {
        public NodeId Node;
        public NodeId To;
        public NodeId After;
    }

    /// <summary>The built-in commands as a client lists them, beside the app's (a test port's schema): each its wire name and type.</summary>
    public static readonly OpInfo[] Ops =
    [
        new("node.set", "Set node",
            "Sets a node's value, kept as written: the node itself, or with Key its child of that name (made when it has none). Nothing for a node gone, a name the app does not mark editable, or a literal its value type does not take.",
            OpKind.Command, OpFlags.None, typeof(Node_Set),
            [new("Node", "NodeId", "The node, or its parent when Key names a child."),
             new("Key", "string", "A child's name (title); empty: the node itself."),
             new("Value", "Expr", "An expression, its text: a literal (2, \"text\", true, $7) or any other, kept as written.")]),
        new("node.new", "New node", "Makes a node, the last child of Node: named Name (letters, digits and _), saying Value. Only in a subtree outside scratch.",
            OpKind.Command, OpFlags.None, typeof(Node_New),
            [new("Node", "NodeId", "Its parent."), new("Name", "string", "What it is: view, title."), new("Value", "Expr", "What it says; none for a container.")]),
        new("node.delete", "Delete node", "Releases a node and everything under it; not a subtree itself, and only outside scratch.",
            OpKind.Command, OpFlags.None, typeof(Node_Delete), [new("Node", "NodeId", "The node.")]),
        new("node.move", "Move node", "Moves a node, all under it, to be To's child after After (a child of To; none: last), in the same subtree, outside scratch.",
            OpKind.Command, OpFlags.None, typeof(Node_Move),
            [new("Node", "NodeId", "The node."), new("To", "NodeId", "Its new parent."), new("After", "NodeId", "The child it goes after; none: last.")]),
    ];
}

/// <summary>The built-in commands' JSON metadata, generated at compile time; read through <see cref="CmdJson"/>, with the app's.</summary>
[JsonSourceGenerationOptions(IncludeFields = true)]
[JsonSerializable(typeof(Cmd))]
[JsonSerializable(typeof(BuiltinCmd.Node_Set))]
[JsonSerializable(typeof(BuiltinCmd.Node_New))]
[JsonSerializable(typeof(BuiltinCmd.Node_Delete))]
[JsonSerializable(typeof(BuiltinCmd.Node_Move))]
public partial class BuiltinJson : JsonSerializerContext;

/// <summary>
/// Commands on the wire: one JSON type for <see cref="Cmd"/>, its $cmd naming the app's commands (its table,
/// cmdgen's {Set}Ops) and the library's (<see cref="BuiltinCmd.Ops"/>) alike. What a test port reads a
/// command with and a log writes one as. Made once, at startup.
/// </summary>
public static class CmdJson
{
    /// <summary>
    /// <see cref="Cmd"/> as JSON, read with <paramref name="app"/>'s options (its converters, its strictness)
    /// and its metadata, the built-ins' beside it, each command by its wire name in <paramref name="ops"/>
    /// or the library's. An app command with a built-in's name: InvalidOperationException, at startup.
    /// </summary>
    public static JsonTypeInfo<Cmd> For(JsonSerializerOptions app, IReadOnlyList<OpInfo> ops)
    {
        foreach (var op in ops)
            foreach (var builtin in BuiltinCmd.Ops)
                if (op.Wire == builtin.Wire) throw new InvalidOperationException($"{op.Type.Name} is {op.Wire}: the library's command of that name. Name it another.");
        var options = new JsonSerializerOptions(app)
        {
            IncludeFields = true,   // the built-ins' arguments are fields, whatever the app's options say
            TypeInfoResolver = JsonTypeInfoResolver.Combine(app.TypeInfoResolver, BuiltinJson.Default)
                .WithAddedModifier(info =>
                {
                    if (info.Type != typeof(Cmd)) return;
                    var poly = new JsonPolymorphismOptions { TypeDiscriminatorPropertyName = "$cmd" };
                    foreach (var op in ops) poly.DerivedTypes.Add(new JsonDerivedType(op.Type, op.Wire));
                    foreach (var op in BuiltinCmd.Ops) poly.DerivedTypes.Add(new JsonDerivedType(op.Type, op.Wire));
                    info.PolymorphismOptions = poly;
                }),
        };
        return (JsonTypeInfo<Cmd>)options.GetTypeInfo(typeof(Cmd));
    }
}

/// <summary>
/// One logged command, as the model's log holds it: the command (the app's or the library's), the context it ran in, the
/// generation it made, and the generation of the command that pushed it (0 when it came from outside: a key, a click, a
/// client). What it changed is not kept: the log is what a replay runs again; what a command changed, a reader sees by
/// reading the tree before it and after.
/// </summary>
public readonly record struct LogEntry<TCtx>(long Gen, long CauseGen, Cmd Cmd, TCtx Ctx) where TCtx : struct;

/// <summary>
/// An app's model: its tree of facts (<see cref="Store"/>), and the one place it changes. Commands
/// are pushed from anywhere on the owner thread (the build, key bindings, a test port) and run
/// together, in the order pushed, when the loop calls <see cref="Run"/>, usually at the top of a
/// frame. Every command publishes a generation and is kept in the log, in order, so a replay runs them again:
/// one that writes only scratch (a menu opened, a player sought) too. The tree is one, written in place. The app's runtime
/// (what it derives from the tree and keeps to draw it) is not here: the app holds the model, not
/// the other way round. One thread runs it; nothing here is shared.
/// <para>
/// It also keeps the context stack: what the code running now is about (which panel, which case: the
/// app's <typeparamref name="TCtx"/>, cmdgen's Context). Code says where it is in a scope
/// (<see cref="ContextScope"/>), and a command is queued with a copy of the top. The model never reads a field of it: it stores, copies and hands
/// it back, so it needs nothing of <typeparamref name="TCtx"/> but that it is a value.
/// </para>
/// <code>
/// var ui = new Model&lt;Context&gt;(App.Apply, wake: runtime.RequestFrame, context: Context.Ops);
/// using (ui.ContextScope(ui.GetCtx() with { Panel = p }))
///     ui.Push(new AppCmd.Panel_Close());   // queued with { Panel = p }
/// ui.Run();                                // applied in that context, published and logged
/// </code>
/// </summary>
/// <summary>
/// A command pushed in a context that lacks a value it reads (Model.Push): what is queued in its place, for the app to
/// ask for what it lacks (a query). Answered, the app pushes <paramref name="Held"/> again in its context filled in.
/// </summary>
public sealed record Query<TCtx>(Cmd Held, TCtx Ctx) : Cmd where TCtx : struct;

public sealed class Model<TCtx> where TCtx : struct
{
    /// <summary>The tree: read by anyone on the owner thread; outside scratch written only by the apply, inside <see cref="Run"/>.</summary>
    public readonly ModelStore Store;

    /// <summary>The last published generation: one per command run; 0 before any ran. Readers compare it (a cache over the tree).</summary>
    public long Gen;

    /// <summary>The logged commands, in the order they ran: what a replay runs again. Written by <see cref="Run"/>.</summary>
    public readonly List<LogEntry<TCtx>> Log = new();

    /// <summary>
    /// What the commands run answered, in the order they ran (<see cref="Pushes{TCtx}.Output"/>):
    /// written by the apply, inside <see cref="Run"/>; taken and cleared by whoever answers for them
    /// (a test port, once its answer is due). A command that only answers changes nothing, so it
    /// publishes no generation and the log does not keep it.
    /// </summary>
    public readonly List<string> Outputs = new();

    /// <summary>Why the commands run did nothing, in the order they ran (<see cref="Pushes{TCtx}.Refuse"/>): taken and cleared as <see cref="Outputs"/> are.</summary>
    public readonly List<string> Refusals = new();

    /// <summary>The app's functions over its context (cmdgen's Context.Ops): what a command lacks, and its context on the wire; null: none.</summary>
    public readonly ContextOps<TCtx>? Context;

    /// <summary>
    /// Whether a command is offered where code is now: the top holds every node it reads, so what it lacks, if
    /// anything, can be asked for (a value: <see cref="Query{TCtx}"/>). Made once, so a row asking every frame makes no garbage.
    /// </summary>
    public readonly Func<OpInfo, bool> Offers;

    /// <summary>A command's entry (cmdgen's ops' Of): what it reads from the context; null for one the app has none for.</summary>
    public readonly Func<Cmd, OpInfo?>? OpOf;

    private readonly Apply<TCtx> _apply;
    private readonly Action? _wake;   // asks the loop for a frame, so what is pushed gets run (runtime.RequestFrame)
    private List<(Cmd Cmd, TCtx Ctx, long Cause)> _pending = new(64), _running = new(64);   // each in its context, with the generation that pushed it
    private TCtx[] _stack = new TCtx[64];   // the context scopes open now; [0] the empty context, never popped
    private int _top;

    /// <summary>
    /// A model. <paramref name="wake"/> is called on every push. It starts from <paramref name="store"/>
    /// (Nodes.NewStore with the app's names, cmdgen's N.Meta), or an empty one. <paramref name="context"/> is the
    /// app's context functions (cmdgen's Context.Ops); <paramref name="opOf"/>, a command's entry (cmdgen's ops'
    /// Of): with both, a command pushed lacking a value of its context is queued as a <see cref="Query{TCtx}"/>.
    /// </summary>
    public Model(Apply<TCtx> apply, Action? wake = null, ModelStore? store = null, ContextOps<TCtx>? context = null,
        Func<Cmd, OpInfo?>? opOf = null)
    {
        (_apply, _wake, Context, OpOf) = (apply, wake, context, opOf);
        Store = store ?? Nodes.NewStore();
        Offers = op =>
        {
            if (Context is not { } ops) return true;
            foreach (var field in op.Context)
                if (IsNode(field) && ops.Lacks(_stack[_top], field.Name)) return false;
            return true;
        };
    }

    /// <summary>Whether a context field is a node: given where code is (a press, the wire), never asked for.</summary>
    public static bool IsNode(ArgInfo field) => field.Kind is not null || field.Type == "NodeId";

    /// <summary>Commands are pushed and not yet run: what a test port waits for before it answers.</summary>
    public bool HasPending => _pending.Count > 0;

    //- the context

    /// <summary>
    /// The context on top: what the code running now is about. A copy, as it is when called: read it
    /// where it is used (<c>model.GetCtx() with { … }</c> inside <see cref="ContextScope"/>), never kept
    /// across a scope, or a nested scope built from it drops what the outer one set.
    /// </summary>
    public TCtx GetCtx() => _stack[_top];

    /// <summary>
    /// <paramref name="ctx"/> on top until the scope is disposed: the code inside it, and the commands it
    /// pushes, are in it. Only in a <c>using</c>, so scopes end in the order they began.
    /// </summary>
    public Scope ContextScope(in TCtx ctx)
    {
        if (++_top == _stack.Length) Array.Resize(ref _stack, _stack.Length * 2);
        _stack[_top] = ctx;
        return new(this);
    }

    /// <summary>A context scope: on top until disposed. Only in a <c>using</c>.</summary>
    public readonly ref struct Scope
    {
        private readonly Model<TCtx> _model;
        internal Scope(Model<TCtx> model) => _model = model;
        public void Dispose() => _model._top--;
    }

    //- pushing

    /// <summary>Queues <paramref name="cmd"/> for the next <see cref="Run"/> in the context on top, and wakes the loop for it.</summary>
    public void Push(Cmd cmd) => Push(cmd, _stack[_top]);

    /// <summary>
    /// Queues <paramref name="cmd"/> for the next <see cref="Run"/> in <paramref name="ctx"/> (a client's, read from the
    /// wire; a follow-up's, changed), and wakes the loop for it. One that lacks a value it reads from the context, and
    /// no node, is queued as a <see cref="Query{TCtx}"/> holding it: the one way every command, a person's, an agent's
    /// or a follow-up's, comes to be asked for what it lacks. One lacking a node is queued as it is (nothing can ask
    /// for a node; its apply finds none).
    /// </summary>
    public void Push(Cmd cmd, in TCtx ctx)
    {
        if (Context is { } ops && OpOf?.Invoke(cmd) is { } op && LacksOnlyValues(ops, ctx, op)) cmd = new Query<TCtx>(cmd, ctx);
        _pending.Add((cmd, ctx, 0));
        _wake?.Invoke();
    }

    // Whether ctx lacks a value op reads, and no node.
    static bool LacksOnlyValues(ContextOps<TCtx> ops, in TCtx ctx, OpInfo op)
    {
        bool lacks = false;
        foreach (var field in op.Context)
        {
            if (!ops.Lacks(ctx, field.Name)) continue;
            if (IsNode(field)) return false;
            lacks = true;
        }
        return lacks;
    }

    /// <summary>Queues the built-in node.set: <paramref name="node"/> set to <paramref name="value"/> (a literal, Exprs.Lit, from a drawer; any expression).</summary>
    public void SetNode(NodeId node, Expr? value) => Push(new BuiltinCmd.Node_Set { Node = node, Value = value });

    /// <summary>
    /// Pushes <paramref name="cmd"/> and runs it now, with whatever was pushed before it: for code
    /// that must see its effect in the same frame, such as a drag the layout follows: the drag writes
    /// the model as it moves, rather than keeping a shadow copy until release. NOTE(k): the tree is
    /// written in place, so never call this from inside a loop over it.
    /// </summary>
    public void Do(Cmd cmd)
    {
        Push(cmd);
        Run();
    }

    //- running

    /// <summary>
    /// Runs what is pushed, one command at a time, in the order pushed, each in its context: on top of the
    /// stack while it runs, and given to the apply. Each command publishes a generation and is kept in the log, but a
    /// held query (its command is pushed again when answered, and logged then) and a built-in that was refused (it
    /// wrote nothing). Commands pushed while one runs (its follow-ups) run in the
    /// same Run, after the batch they were pushed in, and remember which generation pushed them; a follow-up of a
    /// command that published nothing inherits that command's cause.
    /// </summary>
    public void Run()
    {
        while (_pending.Count > 0)
        {
            (_pending, _running) = (_running, _pending);
            for (int i = 0; i < _running.Count; i++)
            {
                var (cmd, ctx, cause) = _running[i];
                int pushedBefore = _pending.Count;
                bool logged = false;
                using (ContextScope(ctx))
                {
                    // The library's commands, the app's never seeing them; then the app's.
                    switch (cmd)
                    {
                        case BuiltinCmd.Node_Set set:
                        {
                            var node = Nodes.FromId(Store, set.Node);
                            var why = ModelEval.Set(Store, node, set.Key, set.Value);
                            if (why.Length > 0) Refusals.Add($"node.set {set.Node}: {why}");
                            else logged = true;
                            break;
                        }
                        case BuiltinCmd.Node_New made:
                        {
                            var parent = Nodes.FromId(Store, made.Node);
                            if (!Nodes.IsName(made.Name)) Refusals.Add($"node.new: '{made.Name}' is no name: a letter or _, then letters, digits and _.");
                            else if (Nodes.SubtreeOf(Store, parent) is null || Nodes.InScratch(Store, parent)) Refusals.Add($"node.new: {made.Node} is {Placed(parent)}: a node is made only in a subtree outside scratch.");
                            else
                            {
                                Nodes.ModelNodeFromParent(Store, parent!, made.Name, made.Value);
                                logged = true;
                            }
                            break;
                        }
                        case BuiltinCmd.Node_Delete gone:
                        {
                            var node = Nodes.FromId(Store, gone.Node);
                            if (!InASubtree(node)) Refusals.Add($"node.delete: {gone.Node} is {Placed(node)}: only a node in a subtree outside scratch is deleted, never a subtree itself.");
                            else
                            {
                                Nodes.ReleaseModelNode(Store, node);
                                logged = true;
                            }
                            break;
                        }
                        case BuiltinCmd.Node_Move move:
                        {
                            var (node, to, after) = (Nodes.FromId(Store, move.Node), Nodes.FromId(Store, move.To), Nodes.FromId(Store, move.After));
                            if (node is null || !InASubtree(node))
                            {
                                Refusals.Add($"node.move: {move.Node} is {Placed(node)}: only a node in a subtree outside scratch is moved, never a subtree itself.");
                                break;
                            }
                            // To in the node's subtree and not under the node; After, when given, a child of To and not the node
                            bool under = false;
                            for (var up = to; up is not null; up = up.Parent) under |= up == node;
                            bool sameSubtree = to is not null && Nodes.SubtreeOf(Store, to) == Nodes.SubtreeOf(Store, node);
                            bool afterFits = move.After.IsNone || (after is not null && after != node && after.Parent == to);
                            if (to is null || under || !sameSubtree || !afterFits)
                            {
                                Refusals.Add($"node.move: {move.Node} does not go to {move.To} after {(move.After.IsNone ? "its last" : move.After.ToString())}: To must be in its subtree and not under it, After a child of To.");
                                break;
                            }
                            var from = node.Parent!;
                            Dll.Remove(ref from.First, ref from.Last, node);
                            node.Parent = to;
                            if (after is null) Dll.PushBack(ref to.First, ref to.Last, node);
                            else
                            {
                                // after a child: Dll has no insert in the middle, so its links here
                                var next = after.Next;
                                (node.Prev, node.Next) = (after, next);
                                after.Next = node;
                                if (next is not null) next.Prev = node;
                                else to.Last = node;
                            }
                            logged = true;
                            break;
                        }
                        default:
                        {
                            _apply(Store, cmd, ctx, new Pushes<TCtx>(this));
                            logged = cmd is not Query<TCtx>;
                            break;
                        }
                    }
                }
                long by = cause;
                if (logged) by = Publish(cmd, ctx, cause);
                for (int k = pushedBefore; k < _pending.Count; k++) _pending[k] = _pending[k] with { Cause = by };
            }
            _running.Clear();
        }
    }

    // Whether a built-in may delete or move node: one in a subtree outside scratch, not the subtree itself.
    bool InASubtree(ModelNode? node) =>
        node?.Parent is { } parent && parent != Store.Root && Nodes.SubtreeOf(Store, node) is not null && !Nodes.InScratch(Store, node);

    // Where a node is, for a refusal: gone, the root, a subtree, or in which subtree.
    string Placed(ModelNode? node) =>
        node is null ? "gone"
        : node == Store.Root ? "the root"
        : node.Parent == Store.Root ? $"the subtree {node.Name}"
        : Nodes.SubtreeOf(Store, node) is { } subtree ? $"in {subtree.Name}"
        : "in no tree";

    // Publishes the generation written, logs the command, and opens the next generation.
    private long Publish(Cmd cmd, in TCtx ctx, long cause)
    {
        Gen = Store.Gen;
        Log.Add(new LogEntry<TCtx>(Gen, cause, cmd, ctx));
        Store.Gen = Gen + 1;
        return Gen;
    }
}

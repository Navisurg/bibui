using Bibui.Stdlib;

namespace Bibui.Commands;

/// <summary>
/// A command: the one way a model changes. The library's own (<see cref="BuiltinCmd"/>) and each app's
/// (its [CommandSet], a record deriving from this, cmdgen's table beside it) are one set to the model, its
/// log and the wire, told apart by their names, as a line writes them (<see cref="CmdText"/>). Not closed: a set
/// is closed in its own assembly, and cmdgen checks the app's against its apply.
/// </summary>
public abstract record Cmd;

/// <summary>
/// A model's one state change: <paramref name="cmd"/> applied to <paramref name="model"/>, in place:
/// the only thing it writes, in the context it was pushed in (<paramref name="ctx"/>: which panel, which
/// case; its arguments say what to do). It may push follow-ups through <paramref name="push"/>; they run
/// in the same <see cref="Commands{TCtx}.Run"/>, after this batch, in this command's context unless given
/// another. It is given the model to write rather than the commands, so it can be run on a model that is not
/// the commands' (a dry run on a fork, a replay, a test), and cannot reach their log. A command that must also act on the app's runtime is the rare one: the app's apply
/// captures what it needs, and says so where it does.
/// </summary>
public delegate void Apply<TCtx>(Model model, Cmd cmd, in TCtx ctx, Pushes<TCtx> push) where TCtx : struct;

/// <summary>
/// Where commands are pushed, and what they answer: what an apply is given for its follow-ups and
/// its output, and what <c>model.Cmds</c> pushes through (cmdgen's push methods:
/// <c>push.Cmds.PanelSpawn()</c>). Onto a model's queue, in the context on top of its stack (inside an
/// apply, the running command's), and its outputs; or into a list (a dry run, a test), in the context
/// it was made with, where an output goes nowhere.
/// </summary>
public readonly struct Pushes<TCtx> where TCtx : struct
{
    private readonly Commands<TCtx>? _model;
    private readonly List<(Cmd Cmd, TCtx Ctx)>? _into;
    private readonly TCtx _ctx;   // the list's: what a push without one is queued with

    public Pushes(Commands<TCtx> model) => _model = model;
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
    /// model's <see cref="Commands{TCtx}.Outputs"/> until whoever asked takes them. A command has no return value
    /// (it is queued and runs later), so this is how a read answers its caller.
    /// </summary>
    public void Output(string text) => _model?.Outputs.Add(text);

    /// <summary>
    /// Why the command running did nothing (a node it may not touch, one gone), as text: kept with the model's
    /// <see cref="Commands{TCtx}.Refusals"/> until whoever asked takes them (a test port answers it as an error).
    /// </summary>
    public void Refuse(string why) => _model?.Refusals.Add(why);
}

/// <summary>
/// The commands every model runs itself, beside its app's: the library's, so an app neither declares
/// nor applies them (Commands.Run runs them; the app's apply never sees one). Pushed as any command is
/// (<see cref="Commands{TCtx}.SetNode"/> pushes one), logged as any is, and on the wire by their names, beside the
/// app's (<see cref="CmdText"/>).
/// </summary>
public abstract record BuiltinCmd : Cmd
{
    private BuiltinCmd() { }

    /// <summary>
    /// Sets a node's value to <see cref="Value"/>, kept as written: the node itself, or with <see cref="Key"/> its child
    /// of that name (made when it has none). Refused, nothing made, for a node gone (ModelEval.Set). The generic setter, for what knows a node
    /// only by its place (a drawer, an agent): code that knows what it writes pushes a command of its own.
    /// </summary>
    public sealed record Node_Set : BuiltinCmd
    {
        public NodeId Node;        // the node, or its parent when Key names a child
        public Expr? Value;        // what it says: an expression, its text on the wire
        public string Key = "";    // a child's name; empty: the node itself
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

    /// <summary>The built-in commands as a client lists them and a line writes them, beside the app's: node.set($9, 5, "fps").</summary>
    public static readonly OpInfo[] Ops =
    [
        new("node.set", "Set node",
            "Sets a node's value, kept as written: the node itself, or with Key its child of that name (made when it has none). Nothing for a node gone.",
            OpKind.Command, OpFlags.None, typeof(Node_Set),
            [new("Node", "NodeId", "The node, or its parent when Key names a child."),
             new("Value", "Expr", "An expression: a literal (2, \"text\", true, $7) or any other, kept as written."),
             new("Key", "string?", "A child's name (title); left out: the node itself.")])
        {
            FromArgs = (ReadOnlySpan<Expr> a, ref string why) => new Node_Set { Node = CmdArgs.Node(a, 0, ref why), Value = CmdArgs.Expr(a, 1), Key = CmdArgs.Text(a, 2, ref why) },
            ArgsOf = c => c is Node_Set set ? (set.Key.Length > 0 ? [CmdArgs.Of(set.Node), CmdArgs.Of(set.Value), CmdArgs.Of(set.Key)] : [CmdArgs.Of(set.Node), CmdArgs.Of(set.Value)]) : [],
        },
        new("node.new", "New node", "Makes a node, the last child of Node: named Name (letters, digits and _), saying Value. Only in a subtree outside scratch.",
            OpKind.Command, OpFlags.None, typeof(Node_New),
            [new("Node", "NodeId", "Its parent."), new("Name", "string", "What it is: view, title."), new("Value", "Expr?", "What it says; left out for a container.")])
        {
            FromArgs = (ReadOnlySpan<Expr> a, ref string why) => new Node_New { Node = CmdArgs.Node(a, 0, ref why), Name = CmdArgs.Text(a, 1, ref why), Value = CmdArgs.Expr(a, 2) },
            ArgsOf = c => c is Node_New made ? (made.Value is null ? [CmdArgs.Of(made.Node), CmdArgs.Of(made.Name)] : [CmdArgs.Of(made.Node), CmdArgs.Of(made.Name), made.Value]) : [],
        },
        new("node.delete", "Delete node", "Releases a node and everything under it; not a subtree itself, and only outside scratch.",
            OpKind.Command, OpFlags.None, typeof(Node_Delete), [new("Node", "NodeId", "The node.")])
        {
            FromArgs = (ReadOnlySpan<Expr> a, ref string why) => new Node_Delete { Node = CmdArgs.Node(a, 0, ref why) },
            ArgsOf = c => c is Node_Delete gone ? [CmdArgs.Of(gone.Node)] : [],
        },
        new("node.move", "Move node", "Moves a node, all under it, to be To's child after After (a child of To; left out: last), in the same subtree, outside scratch.",
            OpKind.Command, OpFlags.None, typeof(Node_Move),
            [new("Node", "NodeId", "The node."), new("To", "NodeId", "Its new parent."), new("After", "NodeId?", "The child it goes after; left out: last.")])
        {
            FromArgs = (ReadOnlySpan<Expr> a, ref string why) => new Node_Move { Node = CmdArgs.Node(a, 0, ref why), To = CmdArgs.Node(a, 1, ref why), After = CmdArgs.Node(a, 2, ref why) },
            ArgsOf = c => c is Node_Move move ? (move.After.IsNone ? [CmdArgs.Of(move.Node), CmdArgs.Of(move.To)] : [CmdArgs.Of(move.Node), CmdArgs.Of(move.To), CmdArgs.Of(move.After)]) : [],
        },
    ];
}

/// <summary>
/// One logged command, as the model's log holds it: the command (the app's or the library's), the context it ran in, the
/// generation it made, and the generation of the command that pushed it (0 when it came from outside: a key, a click, a
/// client). What it changed is not kept: the log is what a replay runs again; what a command changed, a reader sees by
/// reading the tree before it and after.
/// </summary>
public readonly record struct LogEntry<TCtx>(long Gen, long CauseGen, Cmd Cmd, TCtx Ctx) where TCtx : struct;

/// <summary>
/// An app's commands: the one place its model (<see cref="Model"/>, the tree of facts) changes. Commands
/// are pushed from anywhere on the owner thread (the build, key bindings, a test port) and run
/// together, in the order pushed, when the loop calls <see cref="Run"/>, usually at the top of a
/// frame. Every command publishes a generation and is kept in the log, in order, so a replay runs them again:
/// one that writes only scratch (a menu opened, a player sought) too. The tree is one, written in place. The app's runtime
/// (what it derives from the tree and keeps to draw it) is not here: the app holds the commands, not
/// the other way round. One thread runs them; nothing here is shared.
/// <para>
/// It also keeps the context stack: what the code running now is about (which panel, which case: the
/// app's <typeparamref name="TCtx"/>, cmdgen's Context). Code says where it is in a scope
/// (<see cref="ContextScope"/>), and a command is queued with a copy of the top. Nothing here reads a field of it: it stores, copies and hands
/// it back, so it needs nothing of <typeparamref name="TCtx"/> but that it is a value.
/// </para>
/// <code>
/// var ui = new Commands&lt;Context&gt;(App.Apply, wake: runtime.RequestFrame, context: Context.Ops);
/// using (ui.ContextScope(ui.GetCtx() with { Panel = p }))
///     ui.Push(new AppCmd.Panel_Close());   // queued with { Panel = p }
/// ui.Run();                                // applied in that context, published and logged
/// </code>
/// </summary>
public sealed class Commands<TCtx> where TCtx : struct
{
    /// <summary>The model, the tree: read by anyone on the owner thread; outside scratch written only by the apply, inside <see cref="Run"/>. Its generation (Model.Gen) is the one: one per command run.</summary>
    public readonly Model Model;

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
    /// Whether a command is offered where code is now: the top holds every node it reads. Made once, so a row asking
    /// every frame makes no garbage.
    /// </summary>
    public readonly Func<OpInfo, bool> Offers;

    private readonly Apply<TCtx> _apply;
    private readonly Action? _wake;   // asks the loop for a frame, so what is pushed gets run (runtime.RequestFrame)
    private List<(Cmd Cmd, TCtx Ctx, long Cause)> _pending = new(64), _running = new(64);   // each in its context, with the generation that pushed it
    private TCtx[] _stack = new TCtx[64];   // the context scopes open now; [0] the app's, set from its tree (SetContext), never popped
    private int _top;

    /// <summary>
    /// The commands of a model. <paramref name="wake"/> is called on every push. They change <paramref name="model"/>
    /// (Nodes.NewModel with the app's names), or an empty one. <paramref name="context"/> is the app's context functions
    /// (cmdgen's Context.Ops): what a command lacks, so a row offers only what can run where it is drawn.
    /// </summary>
    public Commands(Apply<TCtx> apply, Action? wake = null, Model? model = null, ContextOps<TCtx>? context = null)
    {
        (_apply, _wake, Context) = (apply, wake, context);
        Model = model ?? Nodes.NewModel();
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
        private readonly Commands<TCtx> _model;
        internal Scope(Commands<TCtx> model) => _model = model;
        public void Dispose() => _model._top--;
    }

    //- pushing

    /// <summary>Queues <paramref name="cmd"/> for the next <see cref="Run"/> in the context on top, and wakes the loop for it.</summary>
    public void Push(Cmd cmd) => Push(cmd, _stack[_top]);

    /// <summary>
    /// Queues <paramref name="cmd"/> for the next <see cref="Run"/> in <paramref name="ctx"/> (a follow-up's, changed), and
    /// wakes the loop for it. One lacking what it reads is queued as it is: its apply finds nothing, and does nothing.
    /// </summary>
    public void Push(Cmd cmd, in TCtx ctx)
    {
        _pending.Add((cmd, ctx, 0));
        _wake?.Invoke();
    }

    /// <summary>
    /// The context at the bottom of the stack: what a command pushed with no scope (a line from a client) runs in. The
    /// app sets it each frame from its tree (the page on screen, the panel that is selected): a context never comes
    /// from outside.
    /// </summary>
    public void SetContext(in TCtx ctx) => _stack[0] = ctx;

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
    /// built-in that was refused (it wrote nothing). Commands pushed while one runs (its follow-ups) run in the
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
                            var node = Model.FromId(set.Node);
                            var why = ModelEval.Set(Model, node, set.Key, set.Value);
                            if (why.Length > 0) Refusals.Add($"node.set {set.Node}: {why}");
                            else logged = true;
                            break;
                        }
                        case BuiltinCmd.Node_New made:
                        {
                            var parent = Model.FromId(made.Node);
                            if (!Nodes.IsName(made.Name)) Refusals.Add($"node.new: '{made.Name}' is no name: a letter or _, then letters, digits and _.");
                            else if (Nodes.SubtreeOf(Model, parent) is null || Nodes.InScratch(Model, parent)) Refusals.Add($"node.new: {made.Node} is {Placed(parent)}: a node is made only in a subtree outside scratch.");
                            else
                            {
                                Model.ModelNodeFromParent(parent!, made.Name, made.Value);
                                logged = true;
                            }
                            break;
                        }
                        case BuiltinCmd.Node_Delete gone:
                        {
                            var node = Model.FromId(gone.Node);
                            if (!InASubtree(node)) Refusals.Add($"node.delete: {gone.Node} is {Placed(node)}: only a node in a subtree outside scratch is deleted, never a subtree itself.");
                            else
                            {
                                Model.ReleaseModelNode(node);
                                logged = true;
                            }
                            break;
                        }
                        case BuiltinCmd.Node_Move move:
                        {
                            var (node, to, after) = (Model.FromId(move.Node), Model.FromId(move.To), Model.FromId(move.After));
                            if (node is null || !InASubtree(node))
                            {
                                Refusals.Add($"node.move: {move.Node} is {Placed(node)}: only a node in a subtree outside scratch is moved, never a subtree itself.");
                                break;
                            }
                            // To in the node's subtree and not under the node; After, when given, a child of To and not the node
                            bool under = false;
                            for (var up = to; up is not null; up = up.Parent) under |= up == node;
                            bool sameSubtree = to is not null && Nodes.SubtreeOf(Model, to) == Nodes.SubtreeOf(Model, node);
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
                            _apply(Model, cmd, ctx, new Pushes<TCtx>(this));
                            logged = true;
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
        node?.Parent is { } parent && parent != Model.Root && Nodes.SubtreeOf(Model, node) is not null && !Nodes.InScratch(Model, node);

    // Where a node is, for a refusal: gone, the root, a subtree, or in which subtree.
    string Placed(ModelNode? node) =>
        node is null ? "gone"
        : node == Model.Root ? "the root"
        : node.Parent == Model.Root ? $"the subtree {Nodes.NameOf(node)}"
        : Nodes.SubtreeOf(Model, node) is { } subtree ? $"in {Nodes.NameOf(subtree)}"
        : "in no tree";

    // The model's generation moved on by one, and the command logged with it.
    private long Publish(Cmd cmd, in TCtx ctx, long cause)
    {
        Model.Gen += 1;
        Log.Add(new LogEntry<TCtx>(Model.Gen, cause, cmd, ctx));
        return Model.Gen;
    }
}

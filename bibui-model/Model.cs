using Bibui.Stdlib;

namespace Bibui.Models;

/// <summary>
/// A command: the one way a model changes. The library's own (<see cref="BuiltinCmd"/>) and each app's
/// (its [CommandSet], a record deriving from this, cmdgen's table beside it) are one set to the model, its
/// log and the wire, told apart by their names, as a line writes them (<see cref="Parse"/>). Not closed: a set
/// is closed in its own assembly, and cmdgen checks the app's against its apply.
/// </summary>
public abstract record Cmd;

/// <summary>
/// A model's one state change: <paramref name="cmd"/> applied to <paramref name="model"/>'s tree
/// (<c>model.Tree</c>), in place: the only thing it writes, in the context it was pushed in
/// (<paramref name="ctx"/>: which panel, which case; its arguments say what to do). It may push follow-ups
/// through <paramref name="push"/>; they run in the same <see cref="Model{TCtx}.Run"/>, after this batch, in
/// this command's context unless given another. A command that must also act on the app's runtime is the rare
/// one: the app's apply captures what it needs, and says so where it does.
/// </summary>
public delegate void Apply<TCtx>(Model<TCtx> model, Cmd cmd, in TCtx ctx, Pushes<TCtx> push) where TCtx : struct;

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
    /// What the command running answers, as text: a read's result, kept with the
    /// model's <see cref="Model{TCtx}.Outputs"/> until whoever asked takes them. A command has no return value
    /// (it is queued and runs later), so this is how a read answers its caller.
    /// </summary>
    public void Output(string text) => _model?.Outputs.Add(text);

    /// <summary>
    /// Why the command running did nothing (a node it may not touch, one gone), as text: a line's answer, or for a
    /// command pushed from code kept with the model's <see cref="Model{TCtx}.Refusals"/> until whoever reads them takes them.
    /// </summary>
    public void Refuse(string why) => _model?.Refusals.Add(why);

    /// <summary>
    /// The command running is not done: it runs again in the next <see cref="Model{TCtx}.Run"/>, after what was pushed
    /// before that Run, and the loop is woken for it. For one that spreads over frames (a click: a move, a press, a
    /// release, each in a frame of its own) or waits for what a frame does (a screenshot read after Draw). It publishes
    /// nothing, and a line's answer waits, until a run of it does not call this.
    /// </summary>
    public void Again()
    {
        if (_model is not null) _model.Again = true;
    }
}

/// <summary>
/// The commands every model runs itself, beside its app's: the library's, so an app neither declares
/// nor applies them (Model.Run runs them; no listener's apply sees one). Pushed as any command is
/// (<see cref="Model{TCtx}.SetNode"/> pushes one), logged as any is, and on the wire by their names, beside the
/// app's (<see cref="Parse"/>).
/// </summary>
public abstract record BuiltinCmd : Cmd
{
    private BuiltinCmd() { }

    /// <summary>
    /// Sets the string of the node <see cref="Node"/> names (#16) to <see cref="Value"/>: a named value's is its atom's,
    /// its own id after it in an outline (title #16: nir #17). Refused for a node gone, the root or a subtree itself
    /// (the app's setup names them). The generic setter, for what knows a node only by its place (a drawer, an agent):
    /// code that knows what it writes pushes a command of its own.
    /// </summary>
    public sealed record Node_Set : BuiltinCmd
    {
        public string Node = "";     // the node's id, as the outline writes it: #16
        public string Value = "";    // its string from here on
    }

    /// <summary>Makes a node holding <see cref="Name"/>, the last child of <see cref="Node"/>, and under it an atom holding <see cref="Value"/> when that is not "". Refused under a node gone, the root itself (its subtrees are the app's setup's) or scratch (drawing's).</summary>
    public sealed record Node_New : BuiltinCmd
    {
        public string Node = "";     // its parent's id
        public string Name = "";
        public string Value = "";    // "": none, a flag or a container to fill
    }

    /// <summary>Releases a node and everything under it. Refused for a node gone, a subtree itself (the root's child), or one in scratch.</summary>
    public sealed record Node_Delete : BuiltinCmd
    {
        public string Node = "";
    }

    /// <summary>Moves a node, everything under it with it, to be <see cref="To"/>'s child after <see cref="After"/> (its last when ""). Refused for a node gone, a subtree itself, one in scratch, a place under the node itself or in another subtree, or an After that is no child of To.</summary>
    public sealed record Node_Move : BuiltinCmd
    {
        public string Node = "";
        public string To = "";
        public string After = "";
    }

    /// <summary>The built-in commands as a client lists them and a line writes them, beside the app's: node.set #9 5.</summary>
    public static readonly OpInfo[] Ops =
    [
        new("node.set", "Set node",
            "Sets a node's string: a named value's is its atom's (title #16: nir #17: node.set #17 bob). Not the root or a subtree itself.",
            OpKind.Command, OpFlags.None, typeof(Node_Set),
            [new("Node", "string", "The node's id: #17."), new("Value", "string", "Its string from here on.")])
        {
            FromArgs = a => new Node_Set { Node = a[0], Value = a[1] },
            ArgsOf = c => c is Node_Set set ? [set.Node, set.Value] : [],
        },
        new("node.new", "New node", "Makes a node holding Name, the last child of Node, and under it an atom holding Value when given. Only in a subtree outside scratch.",
            OpKind.Command, OpFlags.None, typeof(Node_New),
            [new("Node", "string", "Its parent's id: #15."), new("Name", "string", "What it holds: view, title."), new("Value", "string?", "What it says, an atom under it; left out for a flag or a container.")])
        {
            FromArgs = a => new Node_New { Node = a[0], Name = a[1], Value = a[2] },
            ArgsOf = c => c is Node_New made ? (made.Value.Length == 0 ? [made.Node, made.Name] : [made.Node, made.Name, made.Value]) : [],
        },
        new("node.delete", "Delete node", "Releases a node and everything under it; not a subtree itself, and only outside scratch.",
            OpKind.Command, OpFlags.None, typeof(Node_Delete), [new("Node", "string", "The node's id.")])
        {
            FromArgs = a => new Node_Delete { Node = a[0] },
            ArgsOf = c => c is Node_Delete gone ? [gone.Node] : [],
        },
        new("node.move", "Move node", "Moves a node, all under it, to be To's child after After (a child of To; left out: last), in the same subtree, outside scratch.",
            OpKind.Command, OpFlags.None, typeof(Node_Move),
            [new("Node", "string", "The node's id."), new("To", "string", "Its new parent's id."), new("After", "string?", "The id of the child it goes after; left out: last.")])
        {
            FromArgs = a => new Node_Move { Node = a[0], To = a[1], After = a[2] },
            ArgsOf = c => c is Node_Move move ? (move.After.Length == 0 ? [move.Node, move.To] : [move.Node, move.To, move.After]) : [],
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
/// An app's model: its tree of facts (<see cref="Tree"/>, a <see cref="ModelTree"/>) and the commands that change
/// it, the one place it changes outside scratch. Commands are pushed from anywhere on the owner thread (the build, key bindings, a client's line) and run
/// together, in the order pushed, when the loop calls <see cref="Run"/>, usually at the top of a
/// frame. Every command publishes a generation and is kept in the log, in order, so a replay runs them again:
/// one that writes only scratch (a menu opened, a player sought) too. The tree is one, written in place. The app's runtime
/// (what it derives from the tree and keeps to draw it) is not here: the app's state holds the model as a field, not
/// the other way round. One thread runs them; nothing here is shared.
/// <para>
/// It also keeps the context stack: what the code running now is about (which panel, which case: the
/// app's <typeparamref name="TCtx"/>, cmdgen's Context). Code says where it is in a scope
/// (<see cref="ContextScope"/>), and a command is queued with a copy of the top. Nothing here reads a field of it: it stores, copies and hands
/// it back, so it needs nothing of <typeparamref name="TCtx"/> but that it is a value.
/// </para>
/// <code>
/// var ui = new Model&lt;Context&gt;(wake: runtime.RequestFrame, context: Context.Ops);
/// ui.Listen(AppCmdOps.All, App.Apply);
/// using (ui.ContextScope(ui.GetCtx() with { Panel = p }))
///     ui.Push(new AppCmd.Panel_Close());   // queued with { Panel = p }
/// ui.Run();                                // applied in that context, published and logged
/// </code>
/// </summary>
public sealed class Model<TCtx> where TCtx : struct
{
    /// <summary>The tree: read by anyone on the owner thread; outside scratch written only by the apply, inside <see cref="Run"/>.</summary>
    public readonly ModelTree Tree;

    /// <summary>The app's one generation: one per command run, 0 before any (<see cref="Run"/>); readers compare it.</summary>
    public long Gen;

    /// <summary>The logged commands, in the order they ran: what a replay runs again. Written by <see cref="Run"/>.</summary>
    public readonly List<LogEntry<TCtx>> Log = new();

    /// <summary>
    /// What the commands pushed from code answered, in the order they ran (<see cref="Pushes{TCtx}.Output"/>):
    /// written by the apply, inside <see cref="Run"/>; taken and cleared by whoever reads them. What a line
    /// outputs is its answer's, and never stays here.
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

    /// <summary>
    /// Every command the model runs, by its name: the built-in node.* (no apply: Run runs them itself) and each set
    /// <see cref="Listen"/> was given, with the set's table a line naming it is read by and its handler. Written by
    /// the constructor and Listen, before the loop; read by Run and by whatever lists the commands.
    /// </summary>
    public readonly Dictionary<string, (OpInfo Op, OpInfo[] Set, Apply<TCtx>? Apply)> Listening = new();

    /// <summary>
    /// The answers to the lines pushed from outside (<see cref="PushCmdString"/>), in the order they finished: written
    /// by Run, taken by whoever sent the lines (<see cref="TryTakeAnswer"/>), so the caller decides how to answer.
    /// </summary>
    public readonly Queue<string> Answers = new();

    /// <summary>Set by <see cref="Pushes{TCtx}.Again"/> while a command runs; read and cleared by Run after it.</summary>
    internal bool Again;

    private readonly Action? _wake;   // asks the loop for a frame, so what is pushed gets run (runtime.RequestFrame)
    // Each entry a typed command (Line "") or a line from outside (Cmd null, read when it runs), in its context, with the
    // generation that pushed it; a line's answer goes to Answers.
    private List<Entry> _pending = new(64), _running = new(64), _held = new(8);   // held: ran and called Again, for the next Run
    private record struct Entry(Cmd? Cmd, string Line, TCtx Ctx, long Cause);
    private TCtx[] _stack = new TCtx[64];   // the context scopes open now; [0] the app's, set from its tree (SetContext), never popped
    private int _top;

    /// <summary>
    /// A model, running the built-in node.* only until <see cref="Listen"/> gives it more. <paramref name="wake"/> is
    /// called on every push. Its commands change <paramref name="tree"/> (made by the app, its subtrees set up), or a
    /// new one. <paramref name="context"/> is the app's context functions (cmdgen's Context.Ops): what a command lacks,
    /// so a row offers only what can run where it is drawn.
    /// </summary>
    public Model(Action? wake = null, ModelTree? tree = null, ContextOps<TCtx>? context = null)
    {
        (_wake, Context) = (wake, context);
        foreach (var op in BuiltinCmd.Ops) Listening.Add(op.Wire, (op, BuiltinCmd.Ops, null));
        Tree = tree ?? new ModelTree();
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

    /// <summary>Commands are pushed and not yet run.</summary>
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

    /// <summary>
    /// Runs <paramref name="ops"/>' commands (a set's table, cmdgen's <c>&lt;Set&gt;Ops.All</c>) with
    /// <paramref name="apply"/>: each name goes into <see cref="Listening"/>. Before the loop. Throws for a name
    /// another set, or the built-ins, already has: two handlers for one command is the app's mistake, found at start.
    /// </summary>
    public void Listen(OpInfo[] ops, Apply<TCtx> apply)
    {
        foreach (var op in ops)
            if (!Listening.TryAdd(op.Wire, (op, ops, apply)))
                throw new InvalidOperationException($"{op.Wire} is listened to twice: one handler runs a command.");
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
        _pending.Add(new Entry(cmd, "", ctx, 0));
        _wake?.Invoke();
    }

    /// <summary>
    /// Queues a command line from outside (a client's: its name and its arguments, <see cref="Parse"/>'s grammar) as
    /// text, in the context on top, and wakes the loop. Read when it runs, by the table of the set that listens to its
    /// name. Its answer goes to <see cref="Answers"/> once it has run: <c>gen 41</c>, the generation it left the
    /// model at, and after it what it output (model.get's tree); or <c>refused: </c> and why, for a line that does not
    /// read, names no command listened to, or that its handler refused.
    /// </summary>
    public void PushCmdString(string line)
    {
        _pending.Add(new Entry(null, line, _stack[_top], 0));
        _wake?.Invoke();
    }

    /// <summary>The next answer to a line pushed from outside, once: false when there is none.</summary>
    public bool TryTakeAnswer(out string text) => Answers.TryDequeue(out text!);

    /// <summary>
    /// The context at the bottom of the stack: what a command pushed with no scope (a line from a client) runs in. The
    /// app sets it each frame from its tree (the page on screen, the panel that is selected): a context never comes
    /// from outside.
    /// </summary>
    public void SetContext(in TCtx ctx) => _stack[0] = ctx;

    /// <summary>Queues the built-in node.set: <paramref name="node"/>'s string set to <paramref name="value"/> (from a drawer).</summary>
    public void SetNode(NodeId node, string value) => Push(new BuiltinCmd.Node_Set { Node = Parse.StringFromNodeId(node), Value = value });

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
    /// Runs what is pushed, one command at a time, in the order pushed, each in its context: on top of the stack while
    /// it runs, and given to its handler. A built-in node.* is run here; any other goes to the apply that listens to its
    /// name, a line read first by that set's table; one nobody listens to is refused. Each command publishes a generation
    /// and is kept in the log, but a built-in that was refused (it wrote nothing), a [ReadsOnly] one (it changes no
    /// model: a read, or the UI driven), and a run that called Again. Commands pushed while one runs (its follow-ups) run
    /// in the same Run, after the batch they were pushed in, and remember which generation pushed them; a follow-up of
    /// a command that published nothing inherits that command's cause. Commands held by Again run first after what was
    /// pushed before this Run.
    /// </summary>
    public void Run()
    {
        _pending.AddRange(_held);
        _held.Clear();
        while (_pending.Count > 0)
        {
            (_pending, _running) = (_running, _pending);
            for (int i = 0; i < _running.Count; i++)
            {
                var entry = _running[i];
                var ctx = entry.Ctx;
                int pushedBefore = _pending.Count, outputsBefore = Outputs.Count, refusalsBefore = Refusals.Count;
                bool logged = false;
                Again = false;

                //- the command and its handler: a line read by the table of the set listening to its name
                var cmd = entry.Cmd;
                (OpInfo Op, OpInfo[] Set, Apply<TCtx>? Apply) listener = default;
                bool known = false;
                if (cmd is null)
                {
                    var trimmed = entry.Line.AsSpan().TrimStart();
                    int space = trimmed.IndexOfAny(' ', '\t');
                    var name = (space < 0 ? trimmed : trimmed[..space]).ToString();
                    known = Listening.TryGetValue(name, out listener);
                    if (!known) Refusals.Add($"{name}: no such command.");
                    else
                    {
                        cmd = Parse.CmdFromString(entry.Line, listener.Set, out var why);
                        if (cmd is null) Refusals.Add(why);
                    }
                }
                else
                {
                    var type = cmd.GetType();
                    foreach (var each in Listening.Values)
                        if (each.Op.Type == type) { (listener, known) = (each, true); break; }
                    if (!known) Refusals.Add($"{type.Name}: no such command.");
                }

                if (cmd is not null && known)
                {
                    using (ContextScope(ctx))
                    {
                        // The built-ins, no app's handler seeing them; then the listener's.
                        switch (cmd)
                        {
                            case BuiltinCmd.Node_Set set:
                            {
                                var node = Tree.FromId(Parse.NodeIdFromString(set.Node));
                                if (node is null) Refusals.Add($"node.set {set.Node}: no such node: it is gone, or never was.");
                                else if (node == Tree.Root || node.Parent == Tree.Root) Refusals.Add($"node.set {set.Node}: it is {Placed(node)}: the app's setup names it.");
                                else
                                {
                                    Tree.SetValue(node, set.Value);
                                    logged = true;
                                }
                                break;
                            }
                            case BuiltinCmd.Node_New made:
                            {
                                var parent = Tree.FromId(Parse.NodeIdFromString(made.Node));
                                if (Tree.SubtreeOf(parent) is null || Tree.InScratch(parent)) Refusals.Add($"node.new: {made.Node} is {Placed(parent)}: a node is made only in a subtree outside scratch.");
                                else
                                {
                                    var node = Tree.ModelNodeFromParent(parent!, made.Name);
                                    if (made.Value.Length > 0) Tree.ModelNodeFromParent(node, made.Value);
                                    logged = true;
                                }
                                break;
                            }
                            case BuiltinCmd.Node_Delete gone:
                            {
                                var node = Tree.FromId(Parse.NodeIdFromString(gone.Node));
                                if (!InASubtree(node)) Refusals.Add($"node.delete: {gone.Node} is {Placed(node)}: only a node in a subtree outside scratch is deleted, never a subtree itself.");
                                else
                                {
                                    Tree.ReleaseModelNode(node);
                                    logged = true;
                                }
                                break;
                            }
                            case BuiltinCmd.Node_Move move:
                            {
                                var node = Tree.FromId(Parse.NodeIdFromString(move.Node));
                                var to = Tree.FromId(Parse.NodeIdFromString(move.To));
                                var after = Tree.FromId(Parse.NodeIdFromString(move.After));
                                if (node is null || !InASubtree(node))
                                {
                                    Refusals.Add($"node.move: {move.Node} is {Placed(node)}: only a node in a subtree outside scratch is moved, never a subtree itself.");
                                    break;
                                }
                                // To in the node's subtree and not under the node; After, when given, a child of To and not the node
                                bool under = false;
                                for (var up = to; up is not null; up = up.Parent) under |= up == node;
                                bool sameSubtree = to is not null && Tree.SubtreeOf(to) == Tree.SubtreeOf(node);
                                bool afterFits = move.After.Length == 0 || (after is not null && after != node && after.Parent == to);
                                if (to is null || under || !sameSubtree || !afterFits)
                                {
                                    var where = move.After.Length == 0 ? "its last" : move.After;
                                    Refusals.Add($"node.move: {move.Node} does not go to {move.To} after {where}: To must be in its subtree and not under it, After a child of To.");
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
                                listener.Apply!(this, cmd, ctx, new Pushes<TCtx>(this));
                                logged = (listener.Op!.Flags & OpFlags.ReadOnly) == 0;
                                break;
                            }
                        }
                    }
                }

                //- held for the next Run, or done: published, and a line answered
                if (Again)
                {
                    Again = false;
                    _held.Add(entry with { Cmd = cmd });
                    continue;
                }
                long by = entry.Cause;
                if (logged) by = Publish(cmd!, ctx, entry.Cause);
                for (int k = pushedBefore; k < _pending.Count; k++) _pending[k] = _pending[k] with { Cause = by };
                if (entry.Line.Length > 0)
                {
                    // What this line output and why it was refused are its asker's: taken from the model's lists.
                    int refused = Refusals.Count - refusalsBefore, said = Outputs.Count - outputsBefore;
                    string text = refused > 0
                        ? "refused: " + string.Join("; ", Refusals.GetRange(refusalsBefore, refused))
                        : $"gen {Gen}\n" + string.Concat(Outputs.GetRange(outputsBefore, said));
                    Refusals.RemoveRange(refusalsBefore, refused);
                    Outputs.RemoveRange(outputsBefore, said);
                    Answers.Enqueue(text);
                }
            }
            _running.Clear();
        }
        if (_held.Count > 0) _wake?.Invoke();
    }

    // Whether a built-in may delete or move node: one in a subtree outside scratch, not the subtree itself.
    bool InASubtree(ModelNode? node) =>
        node?.Parent is { } parent && parent != Tree.Root && Tree.SubtreeOf(node) is not null && !Tree.InScratch(node);

    // Where a node is, for a refusal: gone, the root, a subtree, or in which subtree.
    string Placed(ModelNode? node) =>
        node is null ? "gone"
        : node == Tree.Root ? "the root"
        : node.Parent == Tree.Root ? $"the subtree {node.Value}"
        : Tree.SubtreeOf(node) is { } subtree ? $"in {subtree.Value}"
        : "in no tree";

    // The model's generation moved on by one, and the command logged with it.
    private long Publish(Cmd cmd, in TCtx ctx, long cause)
    {
        Gen += 1;
        Log.Add(new LogEntry<TCtx>(Gen, cause, cmd, ctx));
        return Gen;
    }
}

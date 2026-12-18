using System.Globalization;
using Bibui.Stdlib;

namespace Bibui.Commands;

// The model: a tree of one kind of node, an S-expression. A node is who it is (its id), what it is (its value, an
// expression, never none), and where it sits (its links). A node with no children is an atom; structure is children.
// A node whose value is a symbol is named by it (its name: "view", "title"; NameOf). So:
//
//   a flag          an atom, a symbol: selected. There, it is true; not there, false.
//   a named value   a symbol with one atom child: title, under it "nir" (written title: "nir")
//   a container     a symbol with children: panel { … }; its first child an atom that is no symbol is what it is
//                   about (player_time, under it $9, then its fields: written player_time: $9 { … })
//
// Nothing else: what a name means is the app's metadata (NodeMeta), looked up by the name, and the shape a tree has is
// what the commands that write it give it. Code reads a node by following its links (ExprOf: a named value's
// expression) and writes it (SetExpr); an expression reads it by name ($50.title: ModelEval).
//
// The tree has one root, the model's: every child of it is a subtree of its own, a path's first step. scratch is the
// one built in: what is drawn and not kept (UI state, the views of what is drawn at a place that is no view), written
// by drawing every frame, and the one the built-in commands keep out of. Every other child is the app's, made at its
// setup: its document, its settings, each saved to a file of the app's choosing (ModelText on that subtree). The
// library knows none of their names, and treats them all alike.
//
// A parent's children are a doubly linked list (bibui-stdlib's Dll: PushBack, PushFront, Remove, on the parent's
// First and Last); "no node" is null. Ids are the one thing the library keeps for the code that writes the tree: a
// node comes from the model (ModelNodeFromParent: fresh or off the free list, the caller need not know which, made its parent's last child) with an id
// never given before, and goes back to it (ReleaseModelNode: its id, and its subtree's, find nothing from then on). One id space over the
// whole tree: a node in scratch may name one elsewhere by its id ($50). Scratch's ids count down from -1, the rest's
// up from 1: what drawing makes never takes an id a command's node would have had, so a replay of the log, after the
// same setup, gives the nodes outside scratch the ids they had.
//
// Generations (rule S6) are the commands': each command run is one, and the log's entry is stamped with it
// (Commands.Run). A node keeps none: who wants to know what a command changed reads the tree before it and after.

// A call is reflected into a node (ModelNodeFromCall): named as its callee, its first argument its expression, each
// other argument a child named by the parameter names given (bitmap's w, h, fmt), a last one that repeats once per
// argument. What such a child is comes from its parent name's metadata (NodeMeta.Params), not its own name's.
// A whole expression is reflected into a subtree all the way down (WriteExprIntoModelNode), and read back
// (ExprFromModelNode): under a node, one child: a call a node named by its callee, its arguments its children, each
// named by its parameter and holding its argument so again; anything that is no call (a literal, a name, a member, an
// index) an atom: range { values: x  lo: 0  hi: 0.03 }.

/// <summary>
/// One node. Written on the model's thread, by a command or by drawing (scratch's): its fields
/// directly, its links with bibui-stdlib's Dll on its parent's First and Last (and its Parent beside), its id only by
/// the store (ModelNodeFromParent, ReleaseModelNode). Read by anyone on that thread. "No node" is null.
/// </summary>
public sealed class ModelNode : IDllClassNode<ModelNode>
{
    public NodeId Id;                     // given when taken from the model, never again: a stale NodeId finds nothing
    public Expr Value = Nodes.Nothing;    // what it is: a symbol names it (view, title; its metadata looked up by that), any other expression is an atom's
    public ModelNode? Parent, First, Last;          // the tree's: its parent, and its children's list
    public ModelNode? Next { get; set; }            // its siblings' list (Dll); Next also links the free list (Sll)
    public ModelNode? Prev { get; set; }
}

/// <summary>
/// The model's state behind one handle, and the tree's functions: its tree, its clock, its ids and its pool, and the
/// app's metadata. On the model's thread: its ids and pool written only by its functions below, its clock by the model
/// (Commands.Run). The tree is read by following links and through the functions here, which are the ordinary tree's:
/// a node by its id, a child by its name, the children of a name, the state kept for an owner, a literal; a node in
/// and out. A lookup that finds a node directly under scratch stamps it touched: what nothing looks up in a frame is
/// let go at its end (PruneScratch).
/// </summary>
public sealed class Model
{
    public ModelNode Root = null!;                               // the tree: its children each a subtree (scratch first, the app's); never released
    public long Gen;                                             // the app's one generation: one per command run, 0 before any (Commands.Run); readers compare it
    public long NextId = 1;                                      // the id the next node outside scratch gets
    public long NextScratchId = -1;                              // the id the next node in scratch gets: down from -1
    public ModelNode? FreeFirst;                                 // released nodes, linked through Next
    public readonly Dictionary<NodeId, ModelNode> ById = new();  // a live node's id → the node
    public readonly HashSet<NodeId> Touched = new();             // scratch's top-level nodes looked up or made since the last prune: the rest go at it
    public NodeMeta[] Meta = [];                                 // the app's names, written by hand
    public readonly Dictionary<string, NodeMeta> MetaByName = new();
    public readonly Dictionary<string, Expr.Name> Symbols = new();    // a name's one symbol: what names a node, made once (SymbolOf)

    //- reading: null in, null out

    /// <summary>The node <paramref name="id"/> names; null for none, or one released.</summary>
    public ModelNode? FromId(NodeId id)
    {
        var node = ById.GetValueOrDefault(id);
        Stamp(node);
        return node;
    }

    /// <summary>The first child of <paramref name="parent"/> named <paramref name="name"/>; null for none, or a null parent.</summary>
    public ModelNode? Child(ModelNode? parent, string name)
    {
        for (var c = parent?.First; c is not null; c = c.Next)
            if (Nodes.NameOf(c) == name)
            {
                Stamp(c);
                return c;
            }
        return null;
    }

    /// <summary>Every child of <paramref name="parent"/> named <paramref name="name"/>, in order, for a foreach (no garbage); one released while met is passed safely.</summary>
    public NamedChildren Children(ModelNode? parent, string name) => new(parent?.First, name);

    /// <summary>
    /// The child of <paramref name="parent"/> named <paramref name="name"/> whose value is the node <paramref name="owner"/>
    /// ($50): state kept for another node (a panel's player time, its menu, in scratch); null for none.
    /// </summary>
    public ModelNode? ChildFor(ModelNode? parent, string name, NodeId owner)
    {
        for (var c = parent?.First; c is not null; c = c.Next)
            if (Nodes.NameOf(c) == name && LiteralOf(c).AsNodeId == owner)
            {
                Stamp(c);
                return c;
            }
        return null;
    }

    /// <summary>The literal a named value says (its atom child's: Nodes.ExprOf); none for null, none said, or an expression that is no literal: read as what it holds (AsInt, AsText, AsNodeId).</summary>
    public Value LiteralOf(ModelNode? node) => Nodes.ExprOf(node) is Expr.Lit lit ? lit.Value : Value.None;

    /// <summary>
    /// <paramref name="node"/> made to say <paramref name="value"/>: its first child, an atom, holds it (made first when
    /// there is none); none lets that atom go, leaving the node as it is (a flag, a container). Nothing for null.
    /// </summary>
    public void SetExpr(ModelNode? node, Expr? value)
    {
        if (node is null) return;
        var atom = Nodes.AtomOf(node);
        if (value is null)
        {
            if (atom is not null) ReleaseModelNode(atom);
            return;
        }
        if (atom is not null)
        {
            atom.Value = value;
            return;
        }
        atom = Nodes.Take(this, value, scratch: Nodes.InScratch(this, node));
        Dll.PushFront(ref node.First, ref node.Last, atom);
        atom.Parent = node;
    }

    /// <summary>The symbol <paramref name="name"/> is: one per name, made the first time (no garbage after).</summary>
    public Expr.Name SymbolOf(string name)
    {
        if (!Symbols.TryGetValue(name, out var symbol))
        {
            symbol = new Expr.Name(name);
            Symbols[name] = symbol;
        }
        return symbol;
    }

    //- writing: a node in and out, by id

    /// <summary>
    /// A node taken from the model (fresh or off the free list: the caller need not know which), named
    /// <paramref name="name"/> (its symbol), saying <paramref name="value"/> (an atom child; none: a flag, or a container
    /// to fill), given its id (scratch's from its own count), and made <paramref name="parent"/>'s last child; stamped
    /// when that is scratch. Any other place (first, after a sibling) is the caller's: Dll on the parent's children, and
    /// the node's Parent.
    /// </summary>
    public ModelNode ModelNodeFromParent(ModelNode parent, string name, Expr? value = null)
    {
        var node = AtomFromParent(parent, SymbolOf(name));
        if (value is not null) AtomFromParent(node, value);
        return node;
    }

    /// <summary>A node with no children, saying <paramref name="value"/>, made <paramref name="parent"/>'s last child (as ModelNodeFromParent): an atom, a symbol or any other expression.</summary>
    public ModelNode AtomFromParent(ModelNode parent, Expr value)
    {
        var node = Nodes.Take(this, value, scratch: Nodes.InScratch(this, parent));
        Dll.PushBack(ref parent.First, ref parent.Last, node);
        node.Parent = parent;
        Stamp(node);
        return node;
    }

    /// <summary>
    /// <paramref name="node"/> back to the model, everything under it with it: taken out of its parent's children, their
    /// ids find nothing from here on, and the nodes go on the free list. Nothing for null, or the root.
    /// </summary>
    public void ReleaseModelNode(ModelNode? node)
    {
        if (node?.Parent is not { } parent) return;
        Dll.Remove(ref parent.First, ref parent.Last, node);
        node.Parent = null;
        // Leaves first, without a stack: down first children to a leaf, release it (its parent's First moves to its
        // next), then on from its next sibling, or its parent once that has no children left.
        var at = node;
        while (true)
        {
            while (at.First is { } first) at = first;
            var up = at.Parent;
            bool top = at == node;
            if (!top) Dll.Remove(ref up!.First, ref up.Last, at);
            ById.Remove(at.Id);
            (at.Id, at.Value, at.Parent) = (default, Nodes.Nothing, null);
            Sll.Push(ref FreeFirst, at);
            if (top) break;
            at = up!.First ?? up;
        }
    }

    /// <summary>
    /// Once a frame, at its end: scratch's top-level nodes no lookup touched since the last prune let go, their subtrees
    /// with them; the touched forgotten. What is kept in scratch lives while something looks it up.
    /// </summary>
    public void PruneScratch()
    {
        var scratch = Root.First;
        for (var kept = scratch?.First; kept is not null;)
        {
            var next = kept.Next;
            if (!Touched.Contains(kept.Id)) ReleaseModelNode(kept);
            kept = next;
        }
        Touched.Clear();
    }

    // Stamps node touched when it stands directly under scratch (the root's first child): what a prune keeps.
    void Stamp(ModelNode? node)
    {
        if (node?.Parent is { } parent && parent == Root.First && parent.Parent == Root) Touched.Add(node.Id);
    }
}

/// <summary>The children of a parent that have a name, met by a foreach: a value, no garbage. The next is read before the one met is handed out, so it may be released.</summary>
public struct NamedChildren(ModelNode? first, string name)
{
    ModelNode? _next = first;
    public ModelNode Current { get; private set; } = null!;
    public readonly NamedChildren GetEnumerator() => this;

    public bool MoveNext()
    {
        while (_next is { } at)
        {
            _next = at.Next;
            if (Nodes.NameOf(at) != name) continue;
            Current = at;
            return true;
        }
        return false;
    }
}

/// <summary>Who a node is: an id given once and never reused, so a handle to a node that is gone never names another. 0 is none; scratch's are below it. Written <c>#42</c>, <c>#-7</c>.</summary>
public readonly record struct NodeId(long Value)
{
    public static readonly NodeId None = default;
    public bool IsNone => Value == 0;
    public override string ToString() => $"#{Value}";

    /// <summary>Reads <c>#42</c> (or <c>42</c>, <c>#-7</c>); false for anything else.</summary>
    public static bool TryParse(ReadOnlySpan<char> s, out NodeId id)
    {
        if (s.Length > 0 && s[0] == '#') s = s[1..];
        bool ok = long.TryParse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long v) && v != 0;
        id = ok ? new(v) : default;
        return ok;
    }
}


public static class Nodes
{
    /// <summary>What a node is before it is anything (taken, or let go): the symbol with no name.</summary>
    public static readonly Expr.Name Nothing = new("");

    /// <summary>The name a node is: its value's, when that is a symbol; "" for null, or an atom that is no symbol (a literal, a call).</summary>
    public static string NameOf(ModelNode? node) => node?.Value is Expr.Name symbol ? symbol.Id : "";

    /// <summary>Whether <paramref name="node"/> is a flag: an atom (no children) that is a symbol (selected).</summary>
    public static bool IsFlag(ModelNode node) => node.First is null && node.Value is Expr.Name;

    /// <summary>
    /// The expression a named value says: its first child when that is an atom and no flag (title, under it "nir":
    /// "nir"); null for null, a flag, a container with no such child. A symbol a named value says (fmt: RGBA8) is its
    /// only child, so it is read when it is the only one.
    /// </summary>
    public static Expr? ExprOf(ModelNode? node) => AtomOf(node)?.Value;

    /// <summary>Whether <paramref name="node"/> is a value, not a container: an atom, or a named value (its atom and nothing else).</summary>
    public static bool IsLeaf(ModelNode node) => node.First is null || AtomOf(node) is { Next: null };

    /// <summary>A container's first part: its first child after what it is about (player_time: $9 { … }: after $9); its first child when it is about nothing.</summary>
    public static ModelNode? FirstPart(ModelNode? node) => AtomOf(node) is { } about ? about.Next : node?.First;

    /// <summary>The atom that holds what a named value says (ExprOf's); null for none.</summary>
    public static ModelNode? AtomOf(ModelNode? node)
    {
        if (node?.First is not { First: null } first) return null;
        return IsFlag(first) && first.Next is not null ? null : first;
    }

    /// <summary>The tree's root: the model's, never released.</summary>
    public const string Root = "root";

    /// <summary>What is drawn and not kept: UI state, the views of what is drawn at a place that is no view. Built in, the root's first child: never saved, kept out of by the built-in commands, its ids its own.</summary>
    public const string Scratch = "scratch";

    /// <summary>What a node reflected from a call is over: the call's first argument (ModelNodeFromCall).</summary>
    public const string Expression = "expression";

    /// <summary>
    /// A model: its root, and under it scratch, built in; nothing else (the app makes its own subtrees under the root at
    /// its setup, before any command runs and in the same order every time, so a replay finds the ids it logged).
    /// Knowing the app's names by <paramref name="meta"/>.
    /// </summary>
    public static Model NewModel(NodeMeta[]? meta = null)
    {
        var m = new Model { Meta = meta ?? [] };
        foreach (var each in m.Meta) m.MetaByName[each.Name] = each;
        m.Root = Take(m, m.SymbolOf(Root), scratch: false);
        var scratch = Take(m, m.SymbolOf(Scratch), scratch: true);   // not ModelNodeFromParent: the root is not scratch, its child is
        Dll.PushBack(ref m.Root.First, ref m.Root.Last, scratch);
        scratch.Parent = m.Root;
        return m;
    }

    //- where a node is: the library's (the built-ins' guards, the port)

    /// <summary>The root's child <paramref name="node"/> is under, or is (scratch, an app's subtree); null for null, the root, or a node not in the tree.</summary>
    internal static ModelNode? SubtreeOf(Model m, ModelNode? node)
    {
        for (; node is not null; node = node.Parent)
            if (node.Parent == m.Root) return node;
        return null;
    }

    /// <summary>Whether <paramref name="node"/> is scratch or under it.</summary>
    internal static bool InScratch(Model m, ModelNode? node) => NameOf(SubtreeOf(m, node)) == Scratch;

    /// <summary>The metadata of <paramref name="node"/>'s name; <see cref="NodeMeta.None"/> for null, or a name the app has none for.</summary>
    public static NodeMeta MetaOf(Model m, ModelNode? node) => node is null ? NodeMeta.None : MetaOfChild(m, node.Parent, NameOf(node));

    /// <summary>
    /// The metadata of a child of <paramref name="parent"/> named <paramref name="name"/>, there or not: one of the
    /// parameters its parent says it has (by its name: a drawer's, bitmap's w; or, for a call reflected whole, by its
    /// callee: range's lo) that parameter's; any other its name's, the app's; <see cref="NodeMeta.None"/> for a name the
    /// app has none for.
    /// </summary>
    public static NodeMeta MetaOfChild(Model m, ModelNode? parent, string name)
    {
        if (ParamFrom(m.MetaByName.GetValueOrDefault(NameOf(parent)), name) is { } named) return named;
        return m.MetaByName.GetValueOrDefault(name) ?? NodeMeta.None;
    }

    // meta's parameter named name; none when it has none so named.
    static NodeMeta? ParamFrom(NodeMeta? meta, string name)
    {
        foreach (var param in meta?.Params ?? [])
            if (param.Name == name) return param;
        return null;
    }

    //- a call and the node it is reflected into, each way

    /// <summary>
    /// <paramref name="call"/> reflected into a node, the last child of <paramref name="parent"/>, saying
    /// <paramref name="value"/>: named as its callee (bitmap), its first argument its <c>expression</c>, each other
    /// argument a child named by <paramref name="names"/> in order (w, h, fmt), the last name again for any past them (a
    /// last parameter that repeats). Only the call itself: what is inside its arguments stays an expression.
    /// </summary>
    public static ModelNode ModelNodeFromCall(Model m, ModelNode parent, Expr.Call call, ReadOnlySpan<string> names, Expr? value = null)
    {
        var name = call.Callee is Expr.Name callee ? callee.Id : "";
        var node = m.ModelNodeFromParent(parent, name, value);
        if (call.Args.Length > 0) m.ModelNodeFromParent(node, Expression, call.Args[0]);
        for (int i = 1; i < call.Args.Length && names.Length > 0; i++)
            m.ModelNodeFromParent(node, names[Math.Min(i - 1, names.Length - 1)], call.Args[i]);
        return node;
    }

    /// <summary>
    /// The call <paramref name="node"/> reads back as: its name called on its <c>expression</c>, then its children named
    /// by <paramref name="names"/>, in that order, each name's in the order they stand. What ModelNodeFromCall made gives
    /// the call it was made from.
    /// </summary>
    public static Expr.Call CallFromModelNode(ModelNode node, ReadOnlySpan<string> names)
    {
        int n = 1;
        foreach (var name in names)
            for (var c = node.First; c is not null; c = c.Next) if (NameOf(c) == name) n++;
        var args = new Expr[n];
        args[0] = ExprOf(FirstNamed(node, Expression)) ?? None;
        n = 1;
        foreach (var name in names)
            for (var c = node.First; c is not null; c = c.Next) if (NameOf(c) == name) args[n++] = ExprOf(c) ?? None;
        return new Expr.Call(node.Value, args);
    }

    /// <summary>
    /// <paramref name="node"/> made to say <paramref name="call"/> again, in place (as ModelNodeFromCall makes one): named as
    /// its callee, its expression its first argument, each other argument the next child named by
    /// <paramref name="names"/>, written over the children that are there (their ids kept), made where there are fewer,
    /// released where there are more. Its children of other names are left as they are.
    /// </summary>
    public static void WriteCallIntoModelNode(Model m, ModelNode node, Expr.Call call, ReadOnlySpan<string> names)
    {
        if (call.Callee is Expr.Name callee) node.Value = m.SymbolOf(callee.Id);
        var expression = m.Child(node, Expression) ?? m.ModelNodeFromParent(node, Expression);
        m.SetExpr(expression, call.Args.Length > 0 ? call.Args[0] : null);
        var at = node.First;
        for (int i = 1; i < call.Args.Length && names.Length > 0; i++)
        {
            var name = names[Math.Min(i - 1, names.Length - 1)];
            while (at is not null && NameOf(at) != name) at = at.Next;
            if (at is null) m.ModelNodeFromParent(node, name, call.Args[i]);
            else
            {
                m.SetExpr(at, call.Args[i]);
                at = at.Next;
            }
        }
        while (at is not null)   // arguments past the call's: released
        {
            var next = at.Next;
            if (names.IndexOf(NameOf(at)) >= 0) m.ReleaseModelNode(at);
            at = next;
        }
    }

    //- an expression and the subtree it is reflected into, each way, all the way down

    /// <summary>
    /// <paramref name="node"/> made to hold <paramref name="e"/>, in place, all the way down: one child, an atom for
    /// anything that is no call (a literal, a name, a member, an index), or a call (range(x, 0, 0.03)) a node named by
    /// its callee with a child per argument, named by the callee's parameters (its metadata's Params: values, lo, hi;
    /// arg1, arg2 … for a function the app says nothing of; the last name again past them), each holding its argument
    /// so. The nodes there are written over (their ids kept), made where there are fewer, released where there are more.
    /// The atoms hold <paramref name="e"/>'s own parts, shared: nothing is copied.
    /// </summary>
    public static void WriteExprIntoModelNode(Model m, ModelNode node, Expr? e)
    {
        var held = node.First ?? m.AtomFromParent(node, Nothing);
        while (held.Next is { } extra) m.ReleaseModelNode(extra);
        if (e is not Expr.Call { Callee: Expr.Name callee, Args.Length: > 0 } call)
        {
            held.Value = e ?? None;
            while (held.First is { } child) m.ReleaseModelNode(child);
            return;
        }
        held.Value = m.SymbolOf(callee.Id);
        var meta = m.MetaByName.GetValueOrDefault(callee.Id);
        var at = held.First;
        for (int i = 0; i < call.Args.Length; i++)
        {
            var name = ParamNameOf(meta, i);
            at ??= m.ModelNodeFromParent(held, name);
            if (NameOf(at) != name) at.Value = m.SymbolOf(name);
            WriteExprIntoModelNode(m, at, call.Args[i]);
            at = at.Next;
        }
        while (at is not null)   // arguments past the call's: released
        {
            var next = at.Next;
            m.ReleaseModelNode(at);
            at = next;
        }
    }

    /// <summary>
    /// The expression <paramref name="node"/> holds (what WriteExprIntoModelNode made gives what it was made from): its
    /// child a call node, its name called on what its children hold, in order; an atom its value; none, the name none.
    /// </summary>
    public static Expr ExprFromModelNode(ModelNode node)
    {
        if (node.First is not { } held) return None;
        if (held.First is null) return held.Value;
        int n = 0;
        for (var c = held.First; c is not null; c = c.Next) n++;
        var args = new Expr[n];
        n = 0;
        for (var c = held.First; c is not null; c = c.Next) args[n++] = ExprFromModelNode(c);
        return new Expr.Call(held.Value, args);
    }

    // The name none: what a node that says nothing reads back as.
    static readonly Expr None = new Expr.Name("none");

    // The name of argument i, as meta's parameters say; the last again past them; arg1, arg2 … for none.
    static string ParamNameOf(NodeMeta? meta, int i) =>
        meta is { Params.Length: > 0 } ? meta.Params[Math.Min(i, meta.Params.Length - 1)].Name : ArgNames[Math.Min(i, ArgNames.Length - 1)];

    static readonly string[] ArgNames = ["arg1", "arg2", "arg3", "arg4", "arg5", "arg6", "arg7", "arg8"];

    // node's first child named name, not stamped: a call read back from its node (no model at hand).
    internal static ModelNode? FirstNamed(ModelNode node, string name)
    {
        foreach (var c in new NamedChildren(node.First, name)) return c;
        return null;
    }

    /// <summary><paramref name="node"/> and everything under it, copied as the last child of <paramref name="parent"/>. The copy.</summary>
    public static ModelNode CopyModelNode(Model m, ModelNode node, ModelNode parent)
    {
        var copy = m.AtomFromParent(parent, node.Value);
        for (var c = node.First; c is not null; c = c.Next) CopyModelNode(m, c, copy);
        return copy;
    }

    /// <summary>Whether <paramref name="name"/> reads back from text as a node's name: a letter or _, then letters, digits and _.</summary>
    public static bool IsName(string name)
    {
        if (name.Length == 0 || !(char.IsAsciiLetter(name[0]) || name[0] == '_')) return false;
        foreach (var c in name)
            if (!(char.IsAsciiLetterOrDigit(c) || c == '_')) return false;
        return true;
    }

    // A node from the free list, or a new one: an id never given before (scratch's from its own count), no links.
    internal static ModelNode Take(Model m, Expr value, bool scratch)
    {
        var node = Sll.NodeFromFreeList(ref m.FreeFirst);
        node.Id = new NodeId(scratch ? m.NextScratchId-- : m.NextId++);
        node.Value = value;
        (node.Parent, node.First, node.Last, node.Next, node.Prev) = (null, null, null, null, null);
        m.ById[node.Id] = node;
        return node;
    }
}

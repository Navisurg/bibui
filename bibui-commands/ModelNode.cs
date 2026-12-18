using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Bibui.Stdlib;

namespace Bibui.Commands;

// The model: a tree of one kind of node. A node is who it is (its id), what it is (its name: "view", "title"),
// what it says (its value, an expression), and where it sits (its links).
// Nothing else: what a name means is the app's metadata (NodeMeta), looked up by the name, and the shape a tree
// has is what the commands that write it give it. Code reads a node by following its links and writes its fields
// directly; an expression reads it by name ($50.title: ModelEval).
//
// The tree has one root, the store's: every child of it is a subtree of its own, a path's first step. scratch is the
// one built in: what is drawn and not kept (UI state, the views of what is drawn at a place that is no view), written
// by drawing every frame, and the one the built-in commands keep out of. Every other child is the app's, made at its
// setup: its document, its settings, each saved to a file of the app's choosing (ModelText on that subtree). The
// library knows none of their names, and treats them all alike.
//
// A parent's children are a doubly linked list (bibui-stdlib's Dll: PushBack, PushFront, Remove, on the parent's
// First and Last); "no node" is null. Ids are the one thing the library keeps for the code that writes the tree: a
// node comes from the store (ModelNodeFromParent: fresh or off the free list, the caller need not know which, made its parent's last child) with an id
// never given before, and goes back to it (ReleaseModelNode: its id, and its subtree's, find nothing from then on). One id space over the
// whole tree: a node in scratch may name one elsewhere by its id ($50). Scratch's ids count down from -1, the rest's
// up from 1: what drawing makes never takes an id a command's node would have had, so a replay of the log, after the
// same setup, gives the nodes outside scratch the ids they had.
//
// Generations (rule S6) are the commands': each command run is one, and the log's entry is stamped with it
// (Model.Run). A node keeps none: who wants to know what a command changed reads the tree before it and after.

// A call is reflected into a node (ModelNodeFromCall): named as its callee, its first argument its expression, each
// other argument a child named by the parameter names given (bitmap's w, h, fmt), a last one that repeats once per
// argument. What such a child is comes from its parent name's metadata (NodeMeta.Params), not its own name's.

/// <summary>
/// One node. Written on the model's thread, by a command or by drawing (scratch's): its fields
/// directly, its links with bibui-stdlib's Dll on its parent's First and Last (and its Parent beside), its id only by
/// the store (ModelNodeFromParent, ReleaseModelNode). Read by anyone on that thread. "No node" is null.
/// </summary>
public sealed class ModelNode : IDllClassNode<ModelNode>
{
    public NodeId Id;               // given when taken from the store, never again: a stale NodeId finds nothing
    public string Name = "";        // what it is: its metadata is looked up by it (NodeMeta)
    public Expr? Value;             // what it says: an expression; none for a container (a page, a panel)
    public ModelNode? Parent, First, Last;          // the tree's: its parent, and its children's list
    public ModelNode? Next { get; set; }            // its siblings' list (Dll); Next also links the free list (Sll)
    public ModelNode? Prev { get; set; }
}

/// <summary>
/// The model's state behind one handle: its tree, its clock, its ids and its pool, and the app's metadata. On the
/// model's thread: its ids and pool written only by <see cref="Nodes"/>, its clock by the model (Model.Run).
/// </summary>
public sealed class ModelStore
{
    public ModelNode Root = null!;                               // the tree: its children each a subtree (scratch, the app's); never released
    public long Gen = 1;                                         // the generation being written: the next command's (Model.Run)
    public long NextId = 1;                                      // the id the next node outside scratch gets
    public long NextScratchId = -1;                              // the id the next node in scratch gets: down from -1
    public ModelNode? FreeFirst;                                 // released nodes, linked through Next
    public readonly Dictionary<NodeId, ModelNode> ById = new();  // a live node's id → the node
    public NodeMeta[] Meta = [];                                 // the app's names, written by hand
    public readonly Dictionary<string, NodeMeta> MetaByName = new();
}

/// <summary>Who a node is: an id given once and never reused, so a handle to a node that is gone never names another. 0 is none; scratch's are below it. Written <c>#42</c>, <c>#-7</c>.</summary>
[JsonConverter(typeof(NodeIdJson))]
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

/// <summary>A <see cref="NodeId"/> in JSON: the string <c>"#42"</c>.</summary>
public sealed class NodeIdJson : JsonConverter<NodeId>
{
    public override NodeId Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
        reader.TokenType == JsonTokenType.String && NodeId.TryParse(reader.GetString(), out var id) ? id
        : reader.TokenType == JsonTokenType.Number && reader.TryGetInt64(out long n) && n != 0 ? new(n)
        : throw new JsonException("A node id is a string like \"#42\".");

    public override void Write(Utf8JsonWriter writer, NodeId value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.ToString());
}

public static class Nodes
{
    /// <summary>The tree's root: the store's, never released.</summary>
    public const string Root = "root";

    /// <summary>What is drawn and not kept: UI state, the views of what is drawn at a place that is no view. Built in, the root's first child: never saved, kept out of by the built-in commands, its ids its own.</summary>
    public const string Scratch = "scratch";

    /// <summary>What a node reflected from a call is over: the call's first argument (ModelNodeFromCall).</summary>
    public const string Expression = "expression";

    /// <summary>
    /// A store: its root, and under it scratch, built in; nothing else (the app makes its own subtrees under the root at
    /// its setup, before any command runs and in the same order every time, so a replay finds the ids it logged).
    /// Knowing the app's names by <paramref name="meta"/>.
    /// </summary>
    public static ModelStore NewStore(NodeMeta[]? meta = null)
    {
        var m = new ModelStore { Meta = meta ?? [] };
        foreach (var each in m.Meta) m.MetaByName[each.Name] = each;
        m.Root = Take(m, Root, null, scratch: false);
        var scratch = Take(m, Scratch, null, scratch: true);   // not ModelNodeFromParent: the root is not scratch, its child is
        Dll.PushBack(ref m.Root.First, ref m.Root.Last, scratch);
        scratch.Parent = m.Root;
        return m;
    }

    /// <summary>The root's child scratch: what is drawn and not kept.</summary>
    public static ModelNode ScratchOf(ModelStore m) => Child(m.Root, Scratch)!;

    //- the store's: a node in and out, by id

    /// <summary>
    /// A node taken from the store (fresh or off the free list: the caller need not know which), named
    /// <paramref name="name"/>, saying <paramref name="value"/>, given its id (scratch's from its own count), and made
    /// <paramref name="parent"/>'s last child. Any other place (first, after a sibling) is the caller's: Dll on the
    /// parent's children, and the node's Parent.
    /// </summary>
    public static ModelNode ModelNodeFromParent(ModelStore m, ModelNode parent, string name, Expr? value = null)
    {
        var node = Take(m, name, value, scratch: InScratch(m, parent));
        Dll.PushBack(ref parent.First, ref parent.Last, node);
        node.Parent = parent;
        return node;
    }

    /// <summary>
    /// <paramref name="node"/> back to the store, everything under it with it: taken out of its parent's children, their
    /// ids find nothing from here on, and the nodes go on the free list. Nothing for null, or the root.
    /// </summary>
    public static void ReleaseModelNode(ModelStore m, ModelNode? node)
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
            m.ById.Remove(at.Id);
            (at.Id, at.Name, at.Value, at.Parent) = (default, "", null, null);
            Sll.Push(ref m.FreeFirst, at);
            if (top) break;
            at = up!.First ?? up;
        }
    }

    /// <summary>The node <paramref name="id"/> names; null for none, or one released.</summary>
    public static ModelNode? FromId(ModelStore m, NodeId id) => m.ById.GetValueOrDefault(id);

    /// <summary>Whether the tree holds the node <paramref name="id"/>.</summary>
    public static bool Holds(ModelStore m, NodeId id) => m.ById.ContainsKey(id);

    //- reading: null in, null out

    /// <summary>The first child of <paramref name="parent"/> named <paramref name="name"/>; null for none, or a null parent.</summary>
    public static ModelNode? Child(ModelNode? parent, string name)
    {
        for (var c = parent?.First; c is not null; c = c.Next)
            if (c.Name == name) return c;
        return null;
    }

    /// <summary>
    /// The child of <paramref name="parent"/> named <paramref name="name"/> whose value is the node <paramref name="key"/>
    /// ($50): state kept for another node (a view's player time, a panel's menu, in scratch); null for none.
    /// </summary>
    public static ModelNode? ChildFor(ModelNode? parent, string name, NodeId key)
    {
        for (var c = parent?.First; c is not null; c = c.Next)
            if (c.Name == name && LiteralOf(c).AsNodeId == key) return c;
        return null;
    }

    /// <summary>The literal a node's value is; none for null, no value, or an expression that is no literal: read as what it holds (AsInt, AsText, AsNodeId).</summary>
    public static Value LiteralOf(ModelNode? node) => node?.Value is Expr.Lit lit ? lit.Value : Value.None;

    /// <summary>The root's child <paramref name="node"/> is under, or is (scratch, an app's subtree); null for null, the root, or a node not in the tree.</summary>
    public static ModelNode? SubtreeOf(ModelStore m, ModelNode? node)
    {
        for (; node is not null; node = node.Parent)
            if (node.Parent == m.Root) return node;
        return null;
    }

    /// <summary>Whether <paramref name="node"/> is scratch or under it.</summary>
    public static bool InScratch(ModelStore m, ModelNode? node) => SubtreeOf(m, node)?.Name == Scratch;

    /// <summary>The metadata of <paramref name="node"/>'s name; <see cref="NodeMeta.None"/> for null, or a name the app has none for.</summary>
    public static NodeMeta MetaOf(ModelStore m, ModelNode? node) => node is null ? NodeMeta.None : MetaOfChild(m, node.Parent, node.Name);

    /// <summary>
    /// The metadata of a child of <paramref name="parent"/> named <paramref name="name"/>, there or not: one of the
    /// parameters its parent's name says it has (a drawer's: bitmap's w) that parameter's; any other its name's, the
    /// app's; <see cref="NodeMeta.None"/> for a name the app has none for.
    /// </summary>
    public static NodeMeta MetaOfChild(ModelStore m, ModelNode? parent, string name)
    {
        if (parent is not null && m.MetaByName.GetValueOrDefault(parent.Name) is { } of)
            foreach (var param in of.Params)
                if (param.Name == name) return param;
        return m.MetaByName.GetValueOrDefault(name) ?? NodeMeta.None;
    }

    //- a call and the node it is reflected into, each way

    /// <summary>
    /// <paramref name="call"/> reflected into a node, the last child of <paramref name="parent"/>, saying
    /// <paramref name="value"/>: named as its callee (bitmap), its first argument its <c>expression</c>, each other
    /// argument a child named by <paramref name="names"/> in order (w, h, fmt), the last name again for any past them (a
    /// last parameter that repeats). Only the call itself: what is inside its arguments stays an expression.
    /// </summary>
    public static ModelNode ModelNodeFromCall(ModelStore m, ModelNode parent, Expr.Call call, ReadOnlySpan<string> names, Expr? value = null)
    {
        var name = call.Callee is Expr.Name callee ? callee.Id : "";
        var node = ModelNodeFromParent(m, parent, name, value);
        if (call.Args.Length > 0) ModelNodeFromParent(m, node, Expression, call.Args[0]);
        for (int i = 1; i < call.Args.Length && names.Length > 0; i++)
            ModelNodeFromParent(m, node, names[Math.Min(i - 1, names.Length - 1)], call.Args[i]);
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
            for (var c = node.First; c is not null; c = c.Next) if (c.Name == name) n++;
        var args = new Expr[n];
        args[0] = Child(node, Expression)?.Value ?? new Expr.Name("none");
        n = 1;
        foreach (var name in names)
            for (var c = node.First; c is not null; c = c.Next) if (c.Name == name) args[n++] = c.Value ?? new Expr.Name("none");
        return new Expr.Call(new Expr.Name(node.Name), args);
    }

    /// <summary>
    /// <paramref name="node"/> made to say <paramref name="call"/> again, in place (as ModelNodeFromCall makes one): named as
    /// its callee, its expression its first argument, each other argument the next child named by
    /// <paramref name="names"/>, written over the children that are there (their ids kept), made where there are fewer,
    /// released where there are more. Its children of other names are left as they are.
    /// </summary>
    public static void WriteCallIntoModelNode(ModelStore m, ModelNode node, Expr.Call call, ReadOnlySpan<string> names)
    {
        node.Name = call.Callee is Expr.Name callee ? callee.Id : "";
        var expression = Child(node, Expression) ?? ModelNodeFromParent(m, node, Expression);
        expression.Value = call.Args.Length > 0 ? call.Args[0] : null;
        var at = node.First;
        for (int i = 1; i < call.Args.Length && names.Length > 0; i++)
        {
            var name = names[Math.Min(i - 1, names.Length - 1)];
            while (at is not null && at.Name != name) at = at.Next;
            if (at is null) ModelNodeFromParent(m, node, name, call.Args[i]);
            else
            {
                at.Value = call.Args[i];
                at = at.Next;
            }
        }
        while (at is not null)   // arguments past the call's: released
        {
            var next = at.Next;
            if (names.IndexOf(at.Name) >= 0) ReleaseModelNode(m, at);
            at = next;
        }
    }

    //- the flat reflection: the values in an expression one may edit, a row each, and back

    /// <summary>
    /// The arguments of the calls in <paramref name="e"/> that can be edited, into <paramref name="into"/> in the order
    /// they stand: an argument of a function whose parameter's metadata has a Cell, written as a literal or a name
    /// (range(x, 0, 0.03)'s 0 and 0.03, heat's Viridis), each with its path, the call's name and the parameter's
    /// (range.lo; a call met again, numbered from the second: range#2.lo). <paramref name="calls"/> counts the calls
    /// met: given empty. What is computed is left out (range(x, a + 1, …)'s a + 1): it is no value to set.
    /// </summary>
    public static void FlatArgsOfExpr(ModelStore m, Expr e, Dictionary<string, int> calls, List<(string Path, Expr Arg, NodeMeta Param)> into)
    {
        switch (e)
        {
            case Expr.Member member: FlatArgsOfExpr(m, member.Of, calls, into); return;
            case Expr.Index index: FlatArgsOfExpr(m, index.Of, calls, into); return;
            case Expr.Call { Callee: Expr.Name callee } call:
            {
                var at = CallPathOf(callee.Id, calls);
                var meta = m.MetaByName.GetValueOrDefault(callee.Id);
                for (int i = 0; i < call.Args.Length; i++)
                {
                    var arg = call.Args[i];
                    if (ParamOf(meta, i) is { Cell: not null } param && arg is Expr.Lit or Expr.Name) into.Add(($"{at}.{param.Name}", arg, param));
                    else FlatArgsOfExpr(m, arg, calls, into);
                }
                return;
            }
        }
    }

    /// <summary>
    /// <paramref name="e"/> with the argument at <paramref name="path"/> (FlatArgsOfExpr's) made <paramref name="value"/>;
    /// the rest as it is, shared. <paramref name="e"/> itself when no argument is at the path.
    /// </summary>
    public static Expr ExprWithFlatArg(ModelStore m, Expr e, string path, Expr value, Dictionary<string, int> calls)
    {
        switch (e)
        {
            case Expr.Member member:
                return ExprWithFlatArg(m, member.Of, path, value, calls) is var of && !ReferenceEquals(of, member.Of) ? member with { Of = of } : e;
            case Expr.Index index:
                return ExprWithFlatArg(m, index.Of, path, value, calls) is var indexed && !ReferenceEquals(indexed, index.Of) ? index with { Of = indexed } : e;
            case Expr.Call { Callee: Expr.Name callee } call:
            {
                var at = CallPathOf(callee.Id, calls);
                var meta = m.MetaByName.GetValueOrDefault(callee.Id);
                Expr[]? args = null;
                for (int i = 0; i < call.Args.Length; i++)
                {
                    var arg = call.Args[i];
                    var next = ParamOf(meta, i) is { Cell: not null } param && arg is Expr.Lit or Expr.Name
                        ? (path.Length == at.Length + 1 + param.Name.Length && path.StartsWith(at) && path.EndsWith(param.Name) && path[at.Length] == '.' ? value : arg)
                        : ExprWithFlatArg(m, arg, path, value, calls);
                    if (ReferenceEquals(next, arg)) continue;
                    args ??= (Expr[])call.Args.Clone();
                    args[i] = next;
                }
                return args is null ? e : call with { Args = args };
            }
        }
        return e;
    }

    // A call's path among those met: its name; met before, its name and how many times (range#2).
    static string CallPathOf(string name, Dictionary<string, int> calls)
    {
        int k = calls.GetValueOrDefault(name) + 1;
        calls[name] = k;
        return k == 1 ? name : $"{name}#{k}";
    }

    // The parameter of argument i (past the first, what the call is over), as meta says; none for the first or past the last.
    static NodeMeta? ParamOf(NodeMeta? meta, int i) => meta is not null && i > 0 && i - 1 < meta.Params.Length ? meta.Params[i - 1] : null;

    /// <summary><paramref name="node"/> and everything under it, copied as the last child of <paramref name="parent"/>, saying <paramref name="value"/>. The copy.</summary>
    public static ModelNode CopyModelNode(ModelStore m, ModelNode node, ModelNode parent, Expr? value)
    {
        var copy = ModelNodeFromParent(m, parent, node.Name, value);
        for (var c = node.First; c is not null; c = c.Next) CopyModelNode(m, c, copy, c.Value);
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
    static ModelNode Take(ModelStore m, string name, Expr? value, bool scratch)
    {
        var node = Sll.NodeFromFreeList(ref m.FreeFirst);
        node.Id = new NodeId(scratch ? m.NextScratchId-- : m.NextId++);
        (node.Name, node.Value) = (name, value);
        (node.Parent, node.First, node.Last, node.Next, node.Prev) = (null, null, null, null, null);
        m.ById[node.Id] = node;
        return node;
    }
}

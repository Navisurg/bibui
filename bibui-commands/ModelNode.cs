using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Bibui.Commands;

// The model: a tree of one kind of node. A node is who it is (its id), what it is (its name: "view", "title"),
// what it says (its value, an expression), where it sits (its links), and when it last changed (its generations).
// Nothing else: what a name means is the app's metadata (NodeMeta), looked up by the name, and the shape a tree
// has is what the commands that write it give it. Code reads a node by name (Nodes.Child(view, N.Title)) and
// writes it with Nodes.Set; an expression reads it the same way ($50.title: ModelEval).
//
// The tree has several roots, each a ModelRoot: its name is a path's first step, and it says whether what is
// written under it is logged (a command that wrote it is in the log) and where it is saved. retained holds the
// document (pages, panels, views, their lens calls), logged and saved; scratch what is drawn and not kept (UI
// state, the views of what is drawn at a place that is no view), neither. An app may add its own (a theme).
//
// Nodes come from a pool: a released node goes on the free list, through Next, and is taken again before a new one
// is made. An id is never given twice, so a stale NodeId finds nothing, never the node its object holds next. The
// ids are the store's, one space over all roots: a node in scratch may name one in retained by its id ($50).
//
// Generations (rule S6): the store's Gen is the generation being written; every write stamps the node it changes
// with it (Gen) and lifts TreeGen up through its parents, so "has anything under here changed since g" is one
// comparison, and a cache over a subtree (a theme's resolved colours) keys on its root's TreeGen.

/// <summary>
/// One node. Written only through <see cref="Nodes"/>, on the model's thread, by a command (a logged root's) or by
/// drawing (scratch's); read by anyone on that thread. Its links point at <see cref="Nodes.Nil"/> for none, never null.
/// </summary>
public sealed class ModelNode
{
    public NodeId Id;               // given when taken from the pool, never again: a stale NodeId finds nothing
    public string Name = "";        // what it is: its metadata is looked up by it (NodeMeta)
    public Expr? Value;             // what it says: an expression; none for a container (a page, a panel)
    public ModelNode Parent = null!, First = null!, Last = null!, Next = null!, Prev = null!;   // the tree's; Next also links the free list
    public long Gen;                // the generation its name, value or children last changed in
    public long TreeGen;            // the newest Gen in its subtree, its own included
}

/// <summary>A root of the tree: its node, its name (a path's first step), whether a write under it is logged, and its file.</summary>
public sealed class ModelRoot
{
    public string Name = "";
    public ModelNode Node = null!;
    public bool Logged;             // a command that wrote under it is kept in the log, and publishes
    public string? File;            // where it is saved and loaded from (ModelText); null: never saved
}

/// <summary>
/// The model's state behind one handle: its roots, its clock, its ids and its pool, and the app's metadata. Written only
/// through <see cref="Nodes"/>, on the model's thread.
/// </summary>
public sealed class ModelStore
{
    public readonly List<ModelRoot> Roots = new();
    public long Gen = 1;                                         // the generation being written: what a write stamps a node with
    public long Writes;                                          // every write counted: whether a command changed anything
    public long LoggedWrites;                                    // the writes under a logged root: whether a command is logged
    public long NextId = 1;                                      // the id the next node gets
    public ModelNode? FreeFirst;                                 // released nodes, linked through Next
    public readonly Dictionary<NodeId, ModelNode> ById = new();  // a live node's id → the node
    public NodeMeta[] Meta = [];                                 // the app's names (cmdgen's, from its [NodeNames])
    public readonly Dictionary<string, NodeMeta> MetaByName = new();
}

/// <summary>Who a node is: an id given once and never reused, so a handle to a node that is gone never names another. 0 is none. Written <c>#42</c>.</summary>
[JsonConverter(typeof(NodeIdJson))]
public readonly record struct NodeId(long Value)
{
    public static readonly NodeId None = default;
    public bool IsNone => Value == 0;
    public override string ToString() => $"#{Value}";

    /// <summary>Reads <c>#42</c> (or <c>42</c>); false for anything else.</summary>
    public static bool TryParse(ReadOnlySpan<char> s, out NodeId id)
    {
        if (s.Length > 0 && s[0] == '#') s = s[1..];
        bool ok = long.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out long v) && v > 0;
        id = ok ? new(v) : default;
        return ok;
    }
}

/// <summary>A <see cref="NodeId"/> in JSON: the string <c>"#42"</c>.</summary>
public sealed class NodeIdJson : JsonConverter<NodeId>
{
    public override NodeId Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
        reader.TokenType == JsonTokenType.String && NodeId.TryParse(reader.GetString(), out var id) ? id
        : reader.TokenType == JsonTokenType.Number && reader.TryGetInt64(out long n) && n > 0 ? new(n)
        : throw new JsonException("A node id is a string like \"#42\".");

    public override void Write(Utf8JsonWriter writer, NodeId value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.ToString());
}

public static class Nodes
{
    /// <summary>The document's root: logged and saved.</summary>
    public const string Retained = "retained";

    /// <summary>What is drawn and not kept: UI state, the views of what is drawn at a place that is no view. Not logged, not saved.</summary>
    public const string Scratch = "scratch";

    /// <summary>
    /// No node: what a read finds for none. Its links are itself and it has no name, id or value, so a walk from it
    /// ends at once and a read of it gives the zero value; a write to it, or under it, is nothing.
    /// </summary>
    public static readonly ModelNode Nil = NilNode();

    static ModelNode NilNode()
    {
        var nil = new ModelNode();
        (nil.Parent, nil.First, nil.Last, nil.Next, nil.Prev) = (nil, nil, nil, nil, nil);
        return nil;
    }

    /// <summary>A store with its two roots (retained, logged; scratch, not), knowing the app's names by <paramref name="meta"/>.</summary>
    public static ModelStore NewStore(NodeMeta[]? meta = null)
    {
        var m = new ModelStore { Meta = meta ?? [] };
        foreach (var each in m.Meta) m.MetaByName[each.Name] = each;
        AddRoot(m, Retained, logged: true);
        AddRoot(m, Scratch, logged: false);
        return m;
    }

    /// <summary>A root of its own (a theme, saved to its file), its node empty; the one there when it has one already.</summary>
    public static ModelNode AddRoot(ModelStore m, string name, bool logged, string? file = null)
    {
        foreach (var r in m.Roots)
            if (r.Name == name) return r.Node;
        var node = Take(m, name, null);
        node.Parent = Nil;
        m.Roots.Add(new ModelRoot { Name = name, Node = node, Logged = logged, File = file });
        return node;
    }

    //- reading: total, the nil node for none

    /// <summary>The root named <paramref name="name"/>'s node; nil for none.</summary>
    public static ModelNode Root(ModelStore m, string name)
    {
        foreach (var r in m.Roots)
            if (r.Name == name) return r.Node;
        return Nil;
    }

    /// <summary>The root <paramref name="node"/> is under, or is; null for nil, or a node not in the tree.</summary>
    public static ModelRoot? RootOf(ModelStore m, ModelNode node)
    {
        while (node.Parent != Nil) node = node.Parent;
        foreach (var r in m.Roots)
            if (r.Node == node) return r;
        return null;
    }

    /// <summary>The node <paramref name="id"/> names; nil for none, or one released.</summary>
    public static ModelNode FromId(ModelStore m, NodeId id) => m.ById.TryGetValue(id, out var node) ? node : Nil;

    /// <summary>Whether the tree holds the node <paramref name="id"/>.</summary>
    public static bool Holds(ModelStore m, NodeId id) => m.ById.ContainsKey(id);

    /// <summary>The first child of <paramref name="parent"/> named <paramref name="name"/>; nil for none.</summary>
    public static ModelNode Child(ModelNode parent, string name)
    {
        for (var c = parent.First; c != Nil; c = c.Next)
            if (c.Name == name) return c;
        return Nil;
    }

    /// <summary>
    /// The child of <paramref name="parent"/> named <paramref name="name"/> whose value is the node <paramref name="key"/>
    /// ($50): state kept for another node (a view's player time, a panel's menu, in scratch); nil for none.
    /// </summary>
    public static ModelNode ChildFor(ModelNode parent, string name, NodeId key)
    {
        for (var c = parent.First; c != Nil; c = c.Next)
            if (c.Name == name && IdOf(c) == key) return c;
        return Nil;
    }

    /// <summary>The next sibling of <paramref name="node"/> with its name: a list's next; nil past the last.</summary>
    public static ModelNode NextNamed(ModelNode node)
    {
        for (var c = node.Next; c != Nil; c = c.Next)
            if (c.Name == node.Name) return c;
        return Nil;
    }

    /// <summary>The nearest of <paramref name="node"/> and those above it named <paramref name="name"/>; nil under none.</summary>
    public static ModelNode Above(ModelNode node, string name)
    {
        for (; node != Nil; node = node.Parent)
            if (node.Name == name) return node;
        return Nil;
    }

    /// <summary>How many children <paramref name="node"/> has.</summary>
    public static int ChildCount(ModelNode node)
    {
        int n = 0;
        for (var c = node.First; c != Nil; c = c.Next) n++;
        return n;
    }

    /// <summary>The metadata of <paramref name="node"/>'s name; null for a name the app has none for.</summary>
    public static NodeMeta? MetaOf(ModelStore m, ModelNode node) => m.MetaByName.GetValueOrDefault(node.Name);

    //- a node's value, read as what it holds: a literal's; the zero value for none, an expression, or another kind

    /// <summary>The literal a node's value is; none for none, or an expression that is no literal.</summary>
    public static Value LiteralOf(ModelNode node) => node.Value is Expr.Lit lit ? lit.Value : Value.None;

    public static long IntOf(ModelNode node) => LiteralOf(node) is { Kind: EvalKind.Int or EvalKind.Bool } v ? v.AsInt : LiteralOf(node) is { Kind: EvalKind.Real } r ? (long)r.AsReal : 0;
    public static double RealOf(ModelNode node) => LiteralOf(node) is { Kind: EvalKind.Real } v ? v.AsReal : IntOf(node);
    public static bool BoolOf(ModelNode node) => LiteralOf(node) is { Kind: EvalKind.Bool } v && v.AsBool;
    public static string TextOf(ModelNode node) => LiteralOf(node) is { Kind: EvalKind.Text } v ? v.AsText : "";

    /// <summary>The node a node's value names ($50); none for any other value.</summary>
    public static NodeId IdOf(ModelNode node) => LiteralOf(node) is { Type: var t } v && t == EvalTypes.Node ? v.AsNodeId : default;

    //- writing: each stamps what it changes with the generation being written, and lifts TreeGen to the root

    /// <summary>A new node named <paramref name="name"/>, saying <paramref name="value"/>, the last child of <paramref name="parent"/>; nil, and nothing made, under nil.</summary>
    public static ModelNode New(ModelStore m, ModelNode parent, string name, Expr? value = null)
    {
        if (parent == Nil) return Nil;
        var node = Take(m, name, value);
        Link(parent, parent.Last, node);
        Touch(m, parent);   // its children changed; the node itself is stamped as it is taken
        return node;
    }

    /// <summary>The first child of <paramref name="parent"/> named <paramref name="name"/>, made when it has none.</summary>
    public static ModelNode ChildOrNew(ModelStore m, ModelNode parent, string name)
    {
        var child = Child(parent, name);
        return child != Nil ? child : New(m, parent, name);
    }

    /// <summary>The child of <paramref name="parent"/> named <paramref name="name"/> kept for <paramref name="key"/> (<see cref="ChildFor"/>), made when it has none.</summary>
    public static ModelNode ChildForOrNew(ModelStore m, ModelNode parent, string name, NodeId key)
    {
        var child = ChildFor(parent, name, key);
        return child != Nil ? child : New(m, parent, name, new Expr.Lit(Bibui.Commands.Value.Of(key)));
    }

    /// <summary><paramref name="node"/> says <paramref name="value"/> from here on: written again whatever it said, nothing compared.</summary>
    public static void Set(ModelStore m, ModelNode node, Expr? value)
    {
        if (node == Nil) return;
        node.Value = value;
        Touch(m, node);
    }

    /// <summary>The child of <paramref name="parent"/> named <paramref name="name"/> says <paramref name="value"/>: made when there is none. The child.</summary>
    public static ModelNode SetChild(ModelStore m, ModelNode parent, string name, Expr? value)
    {
        var child = ChildOrNew(m, parent, name);
        Set(m, child, value);
        return child;
    }

    /// <summary>
    /// Moves <paramref name="node"/>, all under it with it, to be <paramref name="parent"/>'s child after
    /// <paramref name="after"/> (its last when nil). Nothing for nil, a root, or a parent under the node itself.
    /// </summary>
    public static void Move(ModelStore m, ModelNode node, ModelNode parent, ModelNode? after = null)
    {
        if (node == Nil || parent == Nil || node.Parent == Nil) return;
        for (var up = parent; up != Nil; up = up.Parent)
            if (up == node) return;
        Touch(m, node.Parent);
        Unlink(node);
        Link(parent, after ?? parent.Last, node);
        Touch(m, parent);
        node.Gen = m.Gen;
    }

    /// <summary>
    /// Releases <paramref name="node"/> and everything under it: their ids find nothing from here on, and the nodes go
    /// on the free list. Nothing for nil, or a root.
    /// </summary>
    public static void Release(ModelStore m, ModelNode node)
    {
        if (node == Nil || node.Parent == Nil) return;
        Touch(m, node.Parent);
        Unlink(node);
        // Leaves first, without a stack: down first children to a leaf, release it (its parent's First moves to its
        // next), then on from its next sibling, or its parent once that has no children left.
        var at = node;
        while (true)
        {
            while (at.First != Nil) at = at.First;
            var parent = at.Parent;
            var next = at.Next;
            bool top = at == node;
            if (!top)
            {
                parent.First = next;
                if (next == Nil) parent.Last = Nil;
                else next.Prev = Nil;
            }
            m.ById.Remove(at.Id);
            (at.Id, at.Name, at.Value, at.Parent, at.First, at.Last, at.Prev) = (default, "", null, Nil, Nil, Nil, Nil);
            at.Next = m.FreeFirst ?? Nil;
            m.FreeFirst = at;
            if (top) break;
            at = next != Nil ? next : parent;
        }
    }

    /// <summary>Releases every child of <paramref name="node"/>, keeping the node.</summary>
    public static void ReleaseChildren(ModelStore m, ModelNode node)
    {
        while (node.First != Nil) Release(m, node.First);
    }

    /// <summary>
    /// The node after <paramref name="at"/> in depth-first order under <paramref name="top"/>: its first child, else its
    /// next sibling, else its nearest ancestor's below top; nil past the last.
    /// </summary>
    public static ModelNode NextInTree(ModelNode at, ModelNode top)
    {
        if (at.First != Nil) return at.First;
        while (at != top && at.Next == Nil) at = at.Parent;
        return at == top ? Nil : at.Next;
    }

    // A node from the pool, or a new one: an id never given before, no links yet.
    static ModelNode Take(ModelStore m, string name, Expr? value)
    {
        var node = m.FreeFirst;
        if (node is null) node = new ModelNode();
        else m.FreeFirst = node.Next == Nil ? null : node.Next;
        node.Id = new NodeId(m.NextId++);
        (node.Name, node.Value) = (name, value);
        (node.Parent, node.First, node.Last, node.Next, node.Prev) = (Nil, Nil, Nil, Nil, Nil);
        (node.Gen, node.TreeGen) = (m.Gen, m.Gen);
        m.ById[node.Id] = node;
        return node;
    }

    // node, a child of parent after `after` (first when nil).
    static void Link(ModelNode parent, ModelNode after, ModelNode node)
    {
        var next = after != Nil ? after.Next : parent.First;
        (node.Parent, node.Prev, node.Next) = (parent, after, next);
        if (after != Nil) after.Next = node;
        else parent.First = node;
        if (next != Nil) next.Prev = node;
        else parent.Last = node;
    }

    // node, out of its parent's children, its own with it.
    static void Unlink(ModelNode node)
    {
        var parent = node.Parent;
        if (node.Prev != Nil) node.Prev.Next = node.Next;
        else parent.First = node.Next;
        if (node.Next != Nil) node.Next.Prev = node.Prev;
        else parent.Last = node.Prev;
        (node.Parent, node.Prev, node.Next) = (Nil, Nil, Nil);
    }

    // A write to node: its Gen, and TreeGen up to its root; counted, and as logged when its root is.
    static void Touch(ModelStore m, ModelNode node)
    {
        if (node == Nil) return;
        node.Gen = m.Gen;
        var at = node;
        for (; at != Nil; at = at.Parent)
        {
            at.TreeGen = m.Gen;
            if (at.Parent == Nil) break;
        }
        m.Writes++;
        foreach (var r in m.Roots)
            if (r.Node == at && r.Logged) m.LoggedWrites++;
    }
}

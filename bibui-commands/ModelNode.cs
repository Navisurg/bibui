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
// written under it is logged (a command that wrote it is in the log) and where it is saved. scratch is the one
// built in: what is drawn and not kept (UI state, the views of what is drawn at a place that is no view), written by
// drawing every frame: not logged, not saved, and outside the clock (below). Every other root is the app's, added by
// name at its setup (AddRoot) and found by name (Root): its document, its settings, each logged or not, each with its
// file or none. The library knows none of their names, and treats them all alike.
//
// Nodes come from a pool: a released node goes on the free list, through Next, and is taken again before a new one
// is made. An id is never given twice, so a stale NodeId finds nothing, never the node its object holds next. The
// ids are the store's, one space over all roots: a node in scratch may name one in another root by its id ($50).
// Scratch's ids count down from -1, the other roots' up from 1: what drawing makes never takes an id a command's
// node would have had, so a replay of the log, after the same setup, gives the logged roots' nodes the ids they had.
//
// Generations (rule S6): the store's Gen is the generation being written; every write stamps the node it changes
// with it (Gen) and lifts TreeGen up through its parents, so "has anything under here changed since g" is one
// comparison, and a cache over a subtree (a theme's resolved colours) keys on its root's TreeGen. Not under
// scratch: a write there stamps nothing and counts as no write, so a command that writes only scratch (a menu opened,
// a player sought) publishes no generation, and drawing never moves the clock.
//
// A lens call is a node named lens_call, its value the lens's name; its arguments are its children, each named by its
// parameter (range's lo, hi), a parameter that repeats once per argument. What an argument's name is comes from the
// lens's parameter (the store's lens table), not the app's names: a player's shows is editable, a view's is not.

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

    /// <summary>No root: what <see cref="Nodes.RootOf"/> finds for nil, or a node not in the tree.</summary>
    public static readonly ModelRoot None = new() { Node = Nodes.Nil };
}

/// <summary>
/// The model's state behind one handle: its roots, its clock, its ids and its pool, and the app's metadata. Written only
/// through <see cref="Nodes"/>, on the model's thread.
/// </summary>
public sealed class ModelStore
{
    public readonly List<ModelRoot> Roots = new();               // every root, scratch first
    public ModelRoot Scratch = ModelRoot.None;                   // the built-in one: not logged, not saved, no generations
    public long Gen = 1;                                         // the generation being written: what a write stamps a node with
    public long Writes;                                          // every write outside scratch counted: whether a command changed anything
    public long LoggedWrites;                                    // the writes under a logged root: whether a command is logged
    public long NextId = 1;                                      // the id the next node outside scratch gets
    public long NextScratchId = -1;                              // the id the next node in scratch gets: down from -1
    public ModelNode? FreeFirst;                                 // released nodes, linked through Next
    public readonly Dictionary<NodeId, ModelNode> ById = new();  // a live node's id → the node
    public NodeMeta[] Meta = [];                                 // the app's names (cmdgen's, from its [NodeNames])
    public readonly Dictionary<string, NodeMeta> MetaByName = new();
    public LensTable Lenses = new();                             // the app's lenses: what a lens call's arguments are (set at startup)
    public readonly Dictionary<LensParam, NodeMeta> ArgMeta = new();   // a lens parameter's NodeMeta, made the first time it is asked for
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
    /// <summary>What is drawn and not kept: UI state, the views of what is drawn at a place that is no view. Built in: not logged, not saved, no generations.</summary>
    public const string Scratch = "scratch";

    /// <summary>A lens call: its value the lens's name, its children its arguments, each named by its parameter.</summary>
    public const string LensCall = "lens_call";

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

    /// <summary>A store with scratch, built in, and no other root (the app adds its own: <see cref="AddRoot"/>), knowing the app's names by <paramref name="meta"/>.</summary>
    public static ModelStore NewStore(NodeMeta[]? meta = null)
    {
        var m = new ModelStore { Meta = meta ?? [] };
        foreach (var each in m.Meta) m.MetaByName[each.Name] = each;
        m.Scratch = new ModelRoot { Name = Scratch, Node = Take(m, Scratch, null, scratch: true) };
        m.Roots.Add(m.Scratch);
        return m;
    }

    /// <summary>
    /// An app's root (its document, its settings, saved to its file), its node empty; the one there when it has one
    /// already. Added at the app's setup, before any command runs and in the same order every time: a root's node takes
    /// an id as any node does, so a replay finds the ids it logged.
    /// </summary>
    public static ModelNode AddRoot(ModelStore m, string name, bool logged, string? file = null)
    {
        foreach (var r in m.Roots)
            if (r.Name == name) return r.Node;
        var node = Take(m, name, null, scratch: false);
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

    /// <summary>The root <paramref name="node"/> is under, or is; <see cref="ModelRoot.None"/> for nil, or a node not in the tree.</summary>
    public static ModelRoot RootOf(ModelStore m, ModelNode node)
    {
        var top = TopOf(node);
        foreach (var r in m.Roots)
            if (r.Node == top) return r;
        return ModelRoot.None;
    }

    /// <summary>Whether <paramref name="node"/> is under scratch, or is it.</summary>
    public static bool InScratch(ModelStore m, ModelNode node) => node != Nil && TopOf(node) == m.Scratch.Node;

    /// <summary>Whether <paramref name="node"/> is a root's node.</summary>
    public static bool IsRoot(ModelNode node) => node != Nil && node.Parent == Nil;

    // The node at the top of node's tree: its root's, for a node in the tree.
    static ModelNode TopOf(ModelNode node)
    {
        while (node.Parent != Nil) node = node.Parent;
        return node;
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

    /// <summary>The metadata of <paramref name="node"/>'s name; <see cref="NodeMeta.None"/> for a name the app has none for.</summary>
    public static NodeMeta MetaOf(ModelStore m, ModelNode node) => MetaOfChild(m, node.Parent, node.Name);

    /// <summary>
    /// The metadata of a child of <paramref name="parent"/> named <paramref name="name"/>, there or not: an argument of a
    /// lens call (its parent a lens_call of a lens in the store's table, its name a parameter's) its parameter's; any
    /// other its name's, the app's; <see cref="NodeMeta.None"/> for a name the app has none for.
    /// </summary>
    public static NodeMeta MetaOfChild(ModelStore m, ModelNode parent, string name)
    {
        if (parent.Name == LensCall && parent.Value is Expr.Name lens && m.Lenses.ByName.TryGetValue(lens.Id, out var func))
            foreach (var param in func.Params)
                if (param.Name == name) return ArgMetaOf(m, param);
        return m.MetaByName.GetValueOrDefault(name) ?? NodeMeta.None;
    }

    // A lens parameter as a name: what it is, editable, any expression (an argument is evaluated with `it` what its
    // lens is over: count(it[0])). Made once per parameter, kept with the store.
    static NodeMeta ArgMetaOf(ModelStore m, LensParam param)
    {
        if (m.ArgMeta.TryGetValue(param, out var meta)) return meta;
        meta = new NodeMeta { Name = param.Name, Label = param.Name, Description = param.Description, Editable = true };
        m.ArgMeta[param] = meta;
        return meta;
    }

    /// <summary>Whether <paramref name="name"/> reads back from text as a node's name: a letter or _, then letters, digits and _.</summary>
    public static bool IsName(string name)
    {
        if (name.Length == 0 || !(char.IsAsciiLetter(name[0]) || name[0] == '_')) return false;
        foreach (var c in name)
            if (!(char.IsAsciiLetterOrDigit(c) || c == '_')) return false;
        return true;
    }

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
        var node = Take(m, name, value, scratch: InScratch(m, parent));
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
    /// <paramref name="after"/> (its last when null; first when nil). False, and nothing moved, for nil, a root, a
    /// parent under the node itself or under another root (an id is its root's: scratch's are its own), or an
    /// <paramref name="after"/> that is no child of the parent, or the node itself.
    /// </summary>
    public static bool Move(ModelStore m, ModelNode node, ModelNode parent, ModelNode? after = null)
    {
        if (node == Nil || parent == Nil || IsRoot(node) || TopOf(node) != TopOf(parent)) return false;
        for (var up = parent; up != Nil; up = up.Parent)
            if (up == node) return false;
        if (after is { } a && (a == node || (a != Nil && a.Parent != parent))) return false;
        Touch(m, node.Parent);
        Unlink(node);
        Link(parent, after ?? parent.Last, node);
        Touch(m, node);   // the node itself (Gen), and its new parent and theirs (TreeGen)
        return true;
    }

    /// <summary>
    /// Releases <paramref name="node"/> and everything under it: their ids find nothing from here on, and the nodes go
    /// on the free list. Nothing for nil, or a root.
    /// </summary>
    public static void Release(ModelStore m, ModelNode node)
    {
        if (node == Nil || IsRoot(node)) return;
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

    // A node from the pool, or a new one: an id never given before (scratch's from its own count), no links yet;
    // stamped with the generation being written, or none in scratch.
    static ModelNode Take(ModelStore m, string name, Expr? value, bool scratch)
    {
        var node = m.FreeFirst;
        if (node is null) node = new ModelNode();
        else m.FreeFirst = node.Next == Nil ? null : node.Next;
        node.Id = new NodeId(scratch ? m.NextScratchId-- : m.NextId++);
        (node.Name, node.Value) = (name, value);
        (node.Parent, node.First, node.Last, node.Next, node.Prev) = (Nil, Nil, Nil, Nil, Nil);
        long gen = scratch ? 0 : m.Gen;
        (node.Gen, node.TreeGen) = (gen, gen);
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

    // A write to node: its Gen, and TreeGen up to its root; counted, and as logged when its root is. Nothing under
    // scratch: no generation, no count.
    static void Touch(ModelStore m, ModelNode node)
    {
        if (node == Nil) return;
        var root = RootOf(m, node);
        if (root == m.Scratch || root == ModelRoot.None) return;
        node.Gen = m.Gen;
        for (var at = node; at != Nil; at = at.Parent) at.TreeGen = m.Gen;
        m.Writes++;
        if (root.Logged) m.LoggedWrites++;
    }
}

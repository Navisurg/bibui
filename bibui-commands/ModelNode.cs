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
// The tree has several roots, each a ModelRoot: its name is a path's first step, and it says whether what is
// written under it is logged and where it is saved. scratch is the one built in: what is drawn and not kept (UI
// state, the views of what is drawn at a place that is no view), written by drawing every frame: not logged, not
// saved. Every other root is the app's, added by name at its setup (AddRoot): its document, its settings, each logged
// or not, each with its file or none. The library knows none of their names, and treats them all alike.
//
// A parent's children are a doubly linked list (bibui-stdlib's Dll: PushBack, PushFront, Remove, on the parent's
// First and Last); "no node" is null. Ids are the one thing the library keeps for the code that writes the tree: a
// node comes from the store (ModelNodeFromStore: fresh or off the free list, the caller need not know which) with an id
// never given before, and goes back to it (ReleaseModelNode: its id, and its subtree's, find nothing from then on). One id space over all
// roots: a node in scratch may name one in another root by its id ($50). Scratch's ids count down from -1, the other
// roots' up from 1: what drawing makes never takes an id a command's node would have had, so a replay of the log,
// after the same setup, gives the logged roots' nodes the ids they had.
//
// Generations (rule S6) are the commands': each command run is one, and the log's entry is stamped with it
// (Model.Run). A node keeps none: who wants to know what a command changed reads the tree before it and after.

// A lens call is a node named lens_call, its value the lens's name; its arguments are its children, each named by its
// parameter (range's lo, hi), a parameter that repeats once per argument. What an argument's name is comes from the
// lens's parameter (the store's lens table), not the app's names: a player's shows is editable, a view's is not.

/// <summary>
/// One node. Written on the model's thread, by a command (a logged root's) or by drawing (scratch's): its fields
/// directly, its links with bibui-stdlib's Dll on its parent's First and Last (and its Parent beside), its id only by
/// the store (ModelNodeFromStore, ReleaseModelNode). Read by anyone on that thread. "No node" is null.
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

/// <summary>A root of the tree: its node, its name (a path's first step), whether a write under it is logged, and its file.</summary>
public sealed class ModelRoot
{
    public string Name = "";
    public ModelNode Node = null!;  // never released
    public bool Logged;             // what is under it is the commands' to write, and kept by the log
    public string? File;            // where it is saved and loaded from (ModelText); null: never saved

    /// <summary>No root: what <see cref="Nodes.RootOf"/> finds for null, or a node not in the tree.</summary>
    public static readonly ModelRoot None = new() { Node = new ModelNode() };
}

/// <summary>
/// The model's state behind one handle: its roots, its clock, its ids and its pool, and the app's metadata. On the
/// model's thread: its ids and pool written only by <see cref="Nodes"/>, its clock by the model (Model.Run).
/// </summary>
public sealed class ModelStore
{
    public readonly List<ModelRoot> Roots = new();               // every root, scratch first
    public ModelRoot Scratch = ModelRoot.None;                   // the built-in one: not logged, not saved, no generations
    public long Gen = 1;                                         // the generation being written: the next command's (Model.Run)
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

    //- the store's: a node in and out, by id

    /// <summary>
    /// A node from the store, named <paramref name="name"/>, saying <paramref name="value"/>, for the tree
    /// <paramref name="under"/> is in: an id never given before (scratch's from its own count), no links. The
    /// caller places it (Dll.PushBack on the parent's children, and its Parent).
    /// </summary>
    public static ModelNode ModelNodeFromStore(ModelStore m, ModelNode under, string name, Expr? value = null) =>
        Take(m, name, value, scratch: TopOf(under) == m.Scratch.Node);

    /// <summary>
    /// <paramref name="node"/> back to the store, everything under it with it: taken out of its parent's children, their
    /// ids find nothing from here on, and the nodes go on the free list. Nothing for null, or a root.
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

    /// <summary>The root <paramref name="node"/> is under, or is; <see cref="ModelRoot.None"/> for null, or a node not in the tree.</summary>
    public static ModelRoot RootOf(ModelStore m, ModelNode? node)
    {
        if (node is null) return ModelRoot.None;
        var top = TopOf(node);
        foreach (var r in m.Roots)
            if (r.Node == top) return r;
        return ModelRoot.None;
    }

    // The node at the top of node's tree: its root's, for a node in the tree.
    static ModelNode TopOf(ModelNode node)
    {
        while (node.Parent is { } up) node = up;
        return node;
    }

    /// <summary>The metadata of <paramref name="node"/>'s name; <see cref="NodeMeta.None"/> for null, or a name the app has none for.</summary>
    public static NodeMeta MetaOf(ModelStore m, ModelNode? node) => node is null ? NodeMeta.None : MetaOfChild(m, node.Parent, node.Name);

    /// <summary>
    /// The metadata of a child of <paramref name="parent"/> named <paramref name="name"/>, there or not: an argument of a
    /// lens call (its parent a lens_call of a lens in the store's table, its name a parameter's) its parameter's; any
    /// other its name's, the app's; <see cref="NodeMeta.None"/> for a name the app has none for.
    /// </summary>
    public static NodeMeta MetaOfChild(ModelStore m, ModelNode? parent, string name)
    {
        if (parent is { Name: LensCall, Value: Expr.Name lens } && m.Lenses.ByName.TryGetValue(lens.Id, out var func))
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

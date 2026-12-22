using System.Globalization;
using Bibui.Stdlib;

namespace Bibui.Commands;

// The model: a tree of one kind of node. A node is who it is (its id), what it holds (a string, never null: "" for
// nothing), and where it sits (its links). A node with no children is an atom; structure is children; a name is just a
// container's string. So:
//
//   a flag          an atom: selected. There, it is true; not there, false.
//   a named value   a node with one atom child: title, under it nir (written title: nir)
//   a container     a node with children: panel { … }
//
// Nothing else: what a string means is the app's (its metadata, NodeMeta, looked up by a node's string; the types it
// reads a subtree into), and the shape a tree has is what the commands that write it give it. Code reads a node by
// following its links and comparing strings (Child, Children, ChildFor), and writes a node's string directly.
//
// The tree has one root, the model's: every child of it is a subtree of its own, a path's first step. scratch is the
// one built in: what is drawn and not kept (UI state), written by drawing every frame, and the one the built-in
// commands keep out of. Every other child is the app's, made at its setup: its document, its settings, each saved to a
// file of the app's choosing (ModelText on that subtree). The library knows none of their names, and treats them all
// alike.
//
// A parent's children are a doubly linked list (bibui-stdlib's Dll: PushBack, PushFront, Remove, on the parent's
// First and Last); "no node" is null. Ids are the one thing the library keeps for the code that writes the tree: a
// node comes from the model (ModelNodeFromParent: fresh or off the free list, the caller need not know which, made its
// parent's last child) with an id never given before, and goes back to it (ReleaseModelNode: its id, and its
// subtree's, find nothing from then on). One id space over the whole tree: a node in scratch may name one elsewhere by
// its id (an atom #50). Scratch's ids count down from -1, the rest's up from 1: what drawing makes never takes an id a
// command's node would have had, so a replay of the log, after the same setup, gives the nodes outside scratch the ids
// they had.
//
// Generations (rule S6) are the commands': each command run is one, and the log's entry is stamped with it
// (Commands.Run). A node keeps none: who wants to know what a command changed reads the tree before it and after.

/// <summary>
/// One node. Written on the model's thread, by a command or by drawing (scratch's): its string directly, its links
/// with bibui-stdlib's Dll on its parent's First and Last (and its Parent beside), its id only by the store
/// (ModelNodeFromParent, ReleaseModelNode). Read by anyone on that thread. "No node" is null.
/// </summary>
public sealed class ModelNode : IDllClassNode<ModelNode>
{
    public NodeId Id;                     // given when taken from the model, never again: a stale NodeId finds nothing
    public string Value = "";             // what it holds: a container's name, an atom's text; never null
    public ModelNode? Parent, First, Last;          // the tree's: its parent, and its children's list
    public ModelNode? Next { get; set; }            // its siblings' list (Dll); Next also links the free list (Sll)
    public ModelNode? Prev { get; set; }
}

/// <summary>
/// The model's state behind one handle, and the tree's functions: its tree, its clock, its ids and its pool, and the
/// app's metadata. On the model's thread: its ids and pool written only by its functions below, its clock by the model
/// (Commands.Run). The tree is read by following links and through the functions here, which are the ordinary tree's:
/// a node by its id, a child by its string, the children of a string, the state kept for another node, an atom's
/// string; a node in and out. A lookup that finds a node directly under scratch stamps it touched: what nothing looks
/// up in a frame is let go at its end (PruneScratch).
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

    //- reading: null in, null out

    /// <summary>The node <paramref name="id"/> names; null for none, or one released.</summary>
    public ModelNode? FromId(NodeId id)
    {
        var node = ById.GetValueOrDefault(id);
        Stamp(node);
        return node;
    }

    /// <summary>The first child of <paramref name="parent"/> whose string is <paramref name="name"/>; null for none, or a null parent.</summary>
    public ModelNode? Child(ModelNode? parent, string name)
    {
        for (var c = parent?.First; c is not null; c = c.Next)
            if (c.Value == name)
            {
                Stamp(c);
                return c;
            }
        return null;
    }

    /// <summary>Every child of <paramref name="parent"/> whose string is <paramref name="name"/>, in order, for a foreach (no garbage); one released while met is passed safely.</summary>
    public NamedChildren Children(ModelNode? parent, string name) => new(parent?.First, name);

    /// <summary>
    /// The child of <paramref name="parent"/> named <paramref name="name"/> whose first child holds <paramref name="about"/>:
    /// state kept for another thing (a panel's player time, under it the panel's id #50, in scratch); null for none.
    /// </summary>
    public ModelNode? ChildFor(ModelNode? parent, string name, string about)
    {
        for (var c = parent?.First; c is not null; c = c.Next)
            if (c.Value == name && c.First is { } first && first.Value == about)
            {
                Stamp(c);
                return c;
            }
        return null;
    }

    /// <summary>
    /// The string an atom holds; "" for null. A named value's is its atom's:
    /// <c>m.ValueOf(m.Child(panel, "width")?.First)</c>.
    /// </summary>
    public string ValueOf(ModelNode? node) => node?.Value ?? "";

    /// <summary>The string of the named value <paramref name="name"/> under <paramref name="parent"/>: <c>background: "#ffaaffff"</c> gives "#ffaaffff"; "" when it is missing.</summary>
    public string ValueOfChild(ModelNode? parent, string name) => ValueOf(Child(parent, name)?.First);

    public long LongOfChild(ModelNode? parent, string name) => CmdArgs.LongFromString(ValueOfChild(parent, name));
    public double DoubleOfChild(ModelNode? parent, string name) => CmdArgs.DoubleFromString(ValueOfChild(parent, name));
    public bool BoolOfChild(ModelNode? parent, string name) => CmdArgs.BoolFromString(ValueOfChild(parent, name));
    public uint U32HexOfChild(ModelNode? parent, string name) => CmdArgs.U32HexFromString(ValueOfChild(parent, name));

    //- writing: a node in and out, by id

    /// <summary>
    /// A node taken from the model (fresh or off the free list: the caller need not know which), holding
    /// <paramref name="value"/>, given its id (scratch's from its own count), and made <paramref name="parent"/>'s last
    /// child; stamped when that is scratch. A named value is two: the name, then its atom under it. Any other place
    /// (first, after a sibling) is the caller's: Dll on the parent's children, and the node's Parent.
    /// </summary>
    public ModelNode ModelNodeFromParent(ModelNode parent, string value)
    {
        var node = Nodes.Take(this, value, scratch: Nodes.InScratch(this, parent));
        Dll.PushBack(ref parent.First, ref parent.Last, node);
        node.Parent = parent;
        Stamp(node);
        return node;
    }

    /// <summary>
    /// Sets the named value <paramref name="name"/> under <paramref name="parent"/> to <paramref name="value"/>: its
    /// first child's string, the name and its atom made when missing. A direct write, not a command: not logged, for
    /// what a person drags live (a colour, a size), as a command's apply writes. A write that changes the tree outside
    /// scratch counts the generation, so readers that compare it rebuild; one that changes nothing, or writes scratch
    /// (derived, rewritten every frame), does not.
    /// </summary>
    public void SetValueOfChild(ModelNode parent, string name, string value)
    {
        var child = Child(parent, name);
        var atom = child?.First;
        if (atom is not null && atom.Value == value) return;

        child ??= ModelNodeFromParent(parent, name);
        if (atom is null) ModelNodeFromParent(child, value);
        else atom.Value = value;

        bool derived = Nodes.InScratch(this, parent);
        if (!derived) Gen += 1;
    }

    public void SetLongOfChild(ModelNode parent, string name, long n) => SetValueOfChild(parent, name, CmdArgs.StringFromLong(n));
    public void SetDoubleOfChild(ModelNode parent, string name, double d) => SetValueOfChild(parent, name, CmdArgs.StringFromDouble(d));
    public void SetBoolOfChild(ModelNode parent, string name, bool b) => SetValueOfChild(parent, name, CmdArgs.StringFromBool(b));
    public void SetU32HexOfChild(ModelNode parent, string name, uint u) => SetValueOfChild(parent, name, CmdArgs.StringFromU32Hex(u));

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
            (at.Id, at.Value, at.Parent) = (default, "", null);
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

/// <summary>The children of a parent that hold a string, met by a foreach: a value, no garbage. The next is read before the one met is handed out, so it may be released.</summary>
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
            if (at.Value != name) continue;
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
    /// <summary>The tree's root: the model's, never released.</summary>
    public const string Root = "root";

    /// <summary>What is drawn and not kept: UI state. Built in, the root's first child: never saved, kept out of by the built-in commands, its ids its own.</summary>
    public const string Scratch = "scratch";

    /// <summary>
    /// A model: its root, and under it scratch, built in; nothing else (the app makes its own subtrees under the root at
    /// its setup, before any command runs and in the same order every time, so a replay finds the ids it logged).
    /// Knowing the app's names by <paramref name="meta"/>.
    /// </summary>
    public static Model NewModel(NodeMeta[]? meta = null)
    {
        var m = new Model { Meta = meta ?? [] };
        foreach (var each in m.Meta) m.MetaByName[each.Name] = each;
        m.Root = Take(m, Root, scratch: false);
        var scratch = Take(m, Scratch, scratch: true);   // not ModelNodeFromParent: the root is not scratch, its child is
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

    /// <summary>Whether <paramref name="node"/> is scratch or under it: scratch is the root's first child.</summary>
    internal static bool InScratch(Model m, ModelNode? node) => SubtreeOf(m, node) is { } subtree && subtree == m.Root.First;

    /// <summary>The metadata of <paramref name="node"/>'s string; <see cref="NodeMeta.None"/> for null, or a string the app has none for.</summary>
    public static NodeMeta MetaOf(Model m, ModelNode? node) => node is null ? NodeMeta.None : MetaOfChild(m, node.Parent, node.Value);

    /// <summary>
    /// The metadata of a child of <paramref name="parent"/> named <paramref name="name"/>, there or not: one of the
    /// parameters its parent's metadata says it has (by its name: bitmap's w) that parameter's; any other its name's,
    /// the app's; <see cref="NodeMeta.None"/> for a name the app has none for.
    /// </summary>
    public static NodeMeta MetaOfChild(Model m, ModelNode? parent, string name)
    {
        var parentMeta = parent is null ? null : m.MetaByName.GetValueOrDefault(parent.Value);
        foreach (var param in parentMeta?.Params ?? [])
            if (param.Name == name) return param;
        return m.MetaByName.GetValueOrDefault(name) ?? NodeMeta.None;
    }

    // A node from the free list, or a new one: an id never given before (scratch's from its own count), no links.
    internal static ModelNode Take(Model m, string value, bool scratch)
    {
        var node = Sll.NodeFromFreeList(ref m.FreeFirst);
        node.Id = new NodeId(scratch ? m.NextScratchId-- : m.NextId++);
        node.Value = value;
        (node.Parent, node.First, node.Last, node.Next, node.Prev) = (null, null, null, null, null);
        m.ById[node.Id] = node;
        return node;
    }
}

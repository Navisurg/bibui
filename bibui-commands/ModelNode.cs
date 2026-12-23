using Bibui.Stdlib;

namespace Bibui.Commands;

// The model's tree: one kind of node. A node is who it is (its id), what it holds (a string, never null: "" for
// nothing), and where it sits (its links). A node with no children is an atom; structure is children; a name is just a
// container's string. So:
//
//   a flag          an atom: selected. There, it is true; not there, false.
//   a named value   a node with one atom child: title, under it nir (written title: nir)
//   a container     a node with children: panel { … }
//
// Nothing else: what a string means is the app's (the types it reads a subtree into), and the shape a tree has is what
// the commands that write it give it. Code reads a node by following its links and comparing strings (Child, Children,
// ChildFor), and writes a node's string directly.
//
// The tree has one root, the tree's (its string root): every child of it is a subtree of its own. scratch is the one
// built in, the root's first child, found as any other is (tree.Child(tree.Root, "scratch")): what is drawn and not
// kept (UI state), written by drawing every frame, and the one the built-in commands keep out of. Every other child is
// the app's, made at its setup: its document, its settings, each saved to a file of the app's choosing (Parse on that
// subtree). The library knows none of their names, and treats them all alike.
//
// A parent's children are a doubly linked list (bibui-stdlib's Dll: PushBack, PushFront, Remove, on the parent's
// First and Last); "no node" is null. Ids are the one thing the library keeps for the code that writes the tree: a
// node comes from the tree (ModelNodeFromParent: fresh or off the free list, the caller need not know which, made its
// parent's last child) with an id never given before, and goes back to it (ReleaseModelNode: its id, and its
// subtree's, find nothing from then on). One id space and one count over the whole tree, scratch's nodes too: a node in
// scratch may name one elsewhere by its id (an atom #50).
//
// The tree is written two ways: mostly by commands, in Model.Run (the apply is given the model, and the tree is its
// Tree); and inline, only what is UI: drawing in scratch, and view state written back at the frame's end (a scroll, a
// slider while it is held). ModelTree is all that writing needs, and knows nothing of
// commands, contexts or generations: code that only reads or writes the tree takes a ModelTree.
//
// Generations (rule S6) are the model's: each command run is one, and the log's entry is stamped with it (Model.Run).
// The tree keeps none, and a node none: who wants to know what a command changed reads the tree before it and after.

/// <summary>
/// One node. Written on the model's thread, by a command or inline by the UI (scratch, view state): its string directly, its links
/// with bibui-stdlib's Dll on its parent's First and Last (and its Parent beside), its id only by the tree
/// (ModelNodeFromParent, ReleaseModelNode). Read by anyone on that thread. "No node" is null.
/// </summary>
public sealed class ModelNode : IDllClassNode<ModelNode>
{
    public NodeId Id;                     // given when taken from the tree, never again: a stale NodeId finds nothing
    public string Value = "";             // what it holds: a container's name, an atom's text; never null
    public ModelNode? Parent, First, Last;          // the tree's: its parent, and its children's list
    public ModelNode? Next { get; set; }            // its siblings' list (Dll); Next also links the free list (Sll)
    public ModelNode? Prev { get; set; }
}

/// <summary>
/// The tree's data behind one handle, and its functions: its root, its ids, its pool and the scratch nodes touched. On
/// the model's thread: its ids, pool and touched written only by its functions below. The tree is read by following
/// links and through the functions here, which are the ordinary tree's: a node by its id, a child by its string, the
/// children of a string, the state kept for another node, an atom's string; a node in and out. A lookup that finds a
/// node directly under scratch stamps it touched: what nothing looks up in a frame is let go at its end (PruneScratch).
/// It only updates the tree: commands, contexts and the generation are the model's (Model).
/// </summary>
public sealed class ModelTree
{
    public readonly ModelNode Root;                              // the tree: its children each a subtree (scratch first, the app's); never released
    public long NextId = 1;                                      // the id the next node gets
    public ModelNode? FreeFirst;                                 // released nodes, linked through Next
    public readonly Dictionary<NodeId, ModelNode> ById = new();  // a live node's id → the node
    public readonly HashSet<NodeId> Touched = new();             // scratch's top-level nodes looked up or made since the last prune: the rest go at it

    /// <summary>
    /// A tree: its root, and under it scratch, built in; nothing else (the app makes its own subtrees under the root at
    /// its setup, before any command runs and in the same order every time, so a replay finds the ids it logged).
    /// </summary>
    public ModelTree()
    {
        Root = Take("root");
        ModelNodeFromParent(Root, "scratch");
    }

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

    //- writing: a node in and out, by id

    /// <summary>
    /// A node taken from the tree (fresh or off the free list: the caller need not know which), holding
    /// <paramref name="value"/>, given its id, and made <paramref name="parent"/>'s last
    /// child; stamped when that is scratch. A named value is two: the name, then its atom under it. Any other place
    /// (first, after a sibling) is the caller's: Dll on the parent's children, and the node's Parent.
    /// </summary>
    public ModelNode ModelNodeFromParent(ModelNode parent, string value)
    {
        var node = Take(value);
        Dll.PushBack(ref parent.First, ref parent.Last, node);
        node.Parent = parent;
        Stamp(node);
        return node;
    }

    /// <summary>
    /// Sets <paramref name="node"/>'s string to <paramref name="value"/>, and nothing else: the bottom of every write to
    /// the tree (node.set's apply, a view state written back). Written whether or not it differs: what reads the tree
    /// reads it again next frame, nothing tracks a change.
    /// </summary>
    public void SetValue(ModelNode node, string value) => node.Value = value;

    /// <summary>
    /// Writes the named value <paramref name="name"/> under <paramref name="parent"/>: its first child's string set to
    /// <paramref name="value"/>, the child <paramref name="name"/> and its atom added when missing. A value of another
    /// type is made a string by the caller (Parse.StringFromBool and its kin).
    /// </summary>
    public void AddChildOrWrite(ModelNode parent, string name, string value)
    {
        var child = Child(parent, name) ?? ModelNodeFromParent(parent, name);
        if (child.First is { } atom) SetValue(atom, value);
        else ModelNodeFromParent(child, value);
    }

    /// <summary>
    /// <paramref name="node"/> back to the tree, everything under it with it: taken out of its parent's children, their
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

    //- where a node is: the library's (the built-ins' guards)

    // The root's child node is under, or is (scratch, an app's subtree); null for null, the root, or a node not in the tree.
    internal ModelNode? SubtreeOf(ModelNode? node)
    {
        for (; node is not null; node = node.Parent)
            if (node.Parent == Root) return node;
        return null;
    }

    // Whether node is scratch or under it: scratch is the root's first child.
    internal bool InScratch(ModelNode? node) => SubtreeOf(node) is { } subtree && subtree == Root.First;

    // A node from the free list, or a new one: an id never given before, no links.
    ModelNode Take(string value)
    {
        var node = Sll.NodeFromFreeList(ref FreeFirst);
        node.Id = new NodeId(NextId++);
        node.Value = value;
        (node.Parent, node.First, node.Last, node.Next, node.Prev) = (null, null, null, null, null);
        ById[node.Id] = node;
        return node;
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

/// <summary>Who a node is: an id given once and never reused, so a handle to a node that is gone never names another. 0 is none. Written <c>#42</c>.</summary>
public readonly record struct NodeId(long Value)
{
    public static readonly NodeId None = default;
    public bool IsNone => Value == 0;
    public override string ToString() => $"#{Value}";
}

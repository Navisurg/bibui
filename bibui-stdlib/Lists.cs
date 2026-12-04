using System.Diagnostics;

namespace Bibui.Stdlib;

// Intrusive lists over indices (class nodes linked by reference are in
// ClassLists.cs). Nodes are structs in one span (an arena slice,
// an array), and a node's links are int indices into that span. Index 0 is
// nil, "no node": slot 0 of the span is a nil node that stays zeroed and is
// never on a list. So a link of 0 ends a list, a list whose first is 0 is
// empty, and the zero of everything here (a node, a list's heads, a free
// list) is valid and empty (rule A8).
//
// A list is its first node (a stack, such as a free list) or its first and
// last nodes (a doubly linked list). The heads are ints wherever the owner
// keeps them: fields of a parent node, of a table, or locals. The functions
// below take the span, the heads by ref and the node by index, so a list is
// never wrapped in a collection and nothing is allocated.
//
// A node type says where its links are through the interfaces below. They
// are used only as type constraints: each function is compiled for the node
// type it is called with, and the link accessors inline to a field access.
//
// A node is on at most one list through a given link at a time. A freed node
// goes on a free list through the same Next it had on its live list, and
// Sll.NodeFromFreeList hands it out again, zeroed.

/// <summary>
/// A node with a <c>Next</c> link, an index into the span of its kind (0: none),
/// so it can be on a singly linked list, such as a free list. The node type
/// implements <see cref="NextOf"/> as
/// <c>static ref int NextOf(ref Node node) =&gt; ref node.Next;</c>
/// </summary>
public interface ISllNode<T> where T : struct, ISllNode<T>
{
    /// <summary>The node's <c>Next</c> link, by reference.</summary>
    static abstract ref int NextOf(ref T node);
}

/// <summary>
/// A node with <c>Next</c> and <c>Prev</c> links, so it can be on a doubly
/// linked list and removed from it without walking it.
/// </summary>
public interface IDllNode<T> : ISllNode<T> where T : struct, IDllNode<T>
{
    /// <summary>The node's <c>Prev</c> link, by reference.</summary>
    static abstract ref int PrevOf(ref T node);
}

/// <summary>A singly linked stack, by its first node: what a free list is.</summary>
public static partial class Sll
{
    /// <summary>Puts node <paramref name="node"/> in front of <paramref name="first"/>.</summary>
    public static void Push<T>(Span<T> nodes, ref int first, int node) where T : struct, ISllNode<T>
    {
        Debug.Assert(node != 0, "the nil node is never on a list");
        T.NextOf(ref nodes[node]) = first;
        first = node;
    }

    /// <summary>Takes the first node off the stack and returns it, its <c>Next</c> cleared; 0 when the stack is empty.</summary>
    public static int Pop<T>(Span<T> nodes, ref int first) where T : struct, ISllNode<T>
    {
        int node = first;
        if (node != 0)
        {
            ref int next = ref T.NextOf(ref nodes[node]);
            first = next;
            next = 0;
        }
        return node;
    }

    /// <summary>
    /// A zeroed node: the first of the free list <paramref name="free"/> when
    /// there is one, otherwise the next slot never handed out.
    /// <paramref name="used"/> is how many slots after the nil node have been
    /// handed out, starting at 0. Free a node with <c>Sll.Push(nodes, ref free, node)</c>.
    /// Throws <see cref="OutOfMemoryException"/> when every slot is in use: the
    /// span's length is the owner's choice, so running past it is a fault of
    /// the program, as for an arena.
    /// </summary>
    public static int NodeFromFreeList<T>(Span<T> nodes, ref int free, ref int used) where T : struct, ISllNode<T>
    {
        int node = Pop(nodes, ref free);
        if (node == 0)
        {
            if (used + 1 >= nodes.Length)
                throw new OutOfMemoryException($"NodeFromFreeList: all {nodes.Length - 1} nodes are in use.");
            node = ++used;
        }
        nodes[node] = default;
        return node;
    }

    /// <summary>
    /// The nodes from <paramref name="first"/> on, in order, of any list (a
    /// doubly linked one too), as indices: <c>foreach (int i in Sll.Each(nodes, first))</c>.
    /// The loop reads a node's <c>Next</c> before handing the node out, so the
    /// body may move the node it is given to another list (a free list, say).
    /// </summary>
    public static NodeEnumerator<T> Each<T>(Span<T> nodes, int first) where T : struct, ISllNode<T> => new(nodes, first);
}

/// <summary>A doubly linked list, by its first and last nodes.</summary>
public static partial class Dll
{
    /// <summary>Appends node <paramref name="node"/> after <paramref name="last"/>.</summary>
    public static void PushBack<T>(Span<T> nodes, ref int first, ref int last, int node) where T : struct, IDllNode<T>
    {
        Debug.Assert(node != 0, "the nil node is never on a list");
        ref T n = ref nodes[node];
        T.NextOf(ref n) = 0;
        T.PrevOf(ref n) = last;
        if (last != 0) T.NextOf(ref nodes[last]) = node;
        else first = node;
        last = node;
    }

    /// <summary>Unlinks node <paramref name="node"/>, which is on this list, and clears its links.</summary>
    public static void Remove<T>(Span<T> nodes, ref int first, ref int last, int node) where T : struct, IDllNode<T>
    {
        Debug.Assert(node != 0, "the nil node is never on a list");
        ref T n = ref nodes[node];
        int prev = T.PrevOf(ref n), next = T.NextOf(ref n);
        if (prev != 0) T.NextOf(ref nodes[prev]) = next;
        else first = next;
        if (next != 0) T.PrevOf(ref nodes[next]) = prev;
        else last = prev;
        T.NextOf(ref n) = 0;
        T.PrevOf(ref n) = 0;
    }
}

/// <summary>Walks a list by <c>Next</c> for <c>foreach</c>, giving indices; allocates nothing.</summary>
public ref struct NodeEnumerator<T> where T : struct, ISllNode<T>
{
    private readonly Span<T> _nodes;
    private int _next;

    internal NodeEnumerator(Span<T> nodes, int first)
    {
        _nodes = nodes;
        _next = first;
        Current = 0;
    }

    /// <summary>The index of the node the loop is on.</summary>
    public int Current { readonly get; private set; }

    public readonly NodeEnumerator<T> GetEnumerator() => this;

    public bool MoveNext()
    {
        if (_next == 0) return false;
        Current = _next;
        _next = T.NextOf(ref _nodes[_next]);
        return true;
    }
}

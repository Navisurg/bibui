namespace Bibui.Stdlib;

// Intrusive lists: a node carries its own links, and a list is its first node
// (a stack, such as a free list) or its first and last nodes (a doubly linked
// list). The heads are wherever the owner keeps them: fields of a parent node,
// of a table, or locals. The functions below take the heads by ref and the
// node by pointer, so a list is never wrapped in a collection and nothing is
// allocated.
//
// Nodes are unmanaged structs, so they can live on an arena and be handed to
// native code. A node type says where its links are through the interfaces
// below. They are used only as type constraints: each function is compiled
// for the node type it is called with, and the link accessors inline to a
// field access.
//
// A node is on at most one list through a given link at a time. A freed node
// goes on a free list through the same Next it had on its live list, and
// Sll.NodeFromFreeList hands it out again, zeroed.

/// <summary>
/// A node with a <c>Next</c> link: one that can be on a singly linked list, such
/// as a free list. The node type implements <see cref="NextOf"/> as
/// <c>static ref Node* NextOf(Node* node) =&gt; ref node-&gt;Next;</c>
/// </summary>
public unsafe interface ISllNode<T> where T : unmanaged, ISllNode<T>
{
    /// <summary>The node's <c>Next</c> link, by reference.</summary>
    static abstract ref T* NextOf(T* node);
}

/// <summary>
/// A node with <c>Next</c> and <c>Prev</c> links: one that can be on a doubly
/// linked list, and removed from it without walking it.
/// </summary>
public unsafe interface IDllNode<T> : ISllNode<T> where T : unmanaged, IDllNode<T>
{
    /// <summary>The node's <c>Prev</c> link, by reference.</summary>
    static abstract ref T* PrevOf(T* node);
}

/// <summary>A singly linked stack, by its first node: what a free list is.</summary>
public static unsafe class Sll
{
    /// <summary>Puts <paramref name="node"/> in front of <paramref name="first"/>.</summary>
    public static void Push<T>(ref T* first, T* node) where T : unmanaged, ISllNode<T>
    {
        T.NextOf(node) = first;
        first = node;
    }

    /// <summary>Takes the first node off the stack and returns it, its <c>Next</c> cleared; null when the stack is empty.</summary>
    public static T* Pop<T>(ref T* first) where T : unmanaged, ISllNode<T>
    {
        T* node = first;
        if (node != null)
        {
            first = T.NextOf(node);
            T.NextOf(node) = null;
        }
        return node;
    }

    /// <summary>
    /// A zeroed node: the first of the free list <paramref name="free"/> when
    /// there is one, otherwise a new one pushed on <paramref name="arena"/>.
    /// Free a node with <c>Sll.Push(ref free, node)</c>; a free list holds nodes
    /// of one arena.
    /// </summary>
    public static T* NodeFromFreeList<T>(ref T* free, Arena arena) where T : unmanaged, ISllNode<T>
    {
        T* node = Pop(ref free);
        if (node == null) return arena.Push<T>(1);
        *node = default;
        return node;
    }

    /// <summary>
    /// The nodes from <paramref name="first"/> on, in order, of any list
    /// (a doubly linked one too): <c>foreach (Node* node in Sll.Each(first))</c>. The loop reads a node's
    /// <c>Next</c> before handing the node out, so the body may move the node
    /// it is given to another list (a free list, say).
    /// </summary>
    public static NodeEnumerator<T> Each<T>(T* first) where T : unmanaged, ISllNode<T> => new(first);
}

/// <summary>A doubly linked list, by its first and last nodes.</summary>
public static unsafe class Dll
{
    /// <summary>Appends <paramref name="node"/> after <paramref name="last"/>.</summary>
    public static void PushBack<T>(ref T* first, ref T* last, T* node) where T : unmanaged, IDllNode<T>
    {
        T.NextOf(node) = null;
        T.PrevOf(node) = last;
        if (last != null) T.NextOf(last) = node;
        else first = node;
        last = node;
    }

    /// <summary>Unlinks <paramref name="node"/>, which is on this list, and clears its links.</summary>
    public static void Remove<T>(ref T* first, ref T* last, T* node) where T : unmanaged, IDllNode<T>
    {
        T* prev = T.PrevOf(node), next = T.NextOf(node);
        if (prev != null) T.NextOf(prev) = next;
        else first = next;
        if (next != null) T.PrevOf(next) = prev;
        else last = prev;
        T.NextOf(node) = null;
        T.PrevOf(node) = null;
    }
}

/// <summary>Walks a list by <c>Next</c> for <c>foreach</c>; allocates nothing.</summary>
public unsafe ref struct NodeEnumerator<T> where T : unmanaged, ISllNode<T>
{
    private T* _next;

    internal NodeEnumerator(T* first)
    {
        _next = first;
        Current = null;
    }

    /// <summary>The node the loop is on.</summary>
    public T* Current { readonly get; private set; }

    public readonly NodeEnumerator<T> GetEnumerator() => this;

    public bool MoveNext()
    {
        if (_next == null) return false;
        Current = _next;
        _next = T.NextOf(_next);
        return true;
    }
}

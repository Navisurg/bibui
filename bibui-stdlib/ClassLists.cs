using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace Bibui.Stdlib;

// Intrusive lists of class nodes, beside the index lists in Lists.cs. A node
// is a sealed class whose Next (and Prev) are references to other nodes of
// its kind, as auto-properties, so node.Next.Next reads directly. "No node"
// is null, and a list is its first node (a stack, such as a free list) or its
// first and last nodes, as fields or locals wherever the owner keeps them.
//
// Class nodes are for objects that are reused: a freed node goes on a free
// list through the same Next it had on its live list, and
// Sll.NodeFromFreeList hands it out again. The only allocation is a new node
// when the free list is empty. Struct nodes with index links (Lists.cs) are
// for memory on an arena and for native interop.
//
// The interfaces are used only as type constraints. A node class is sealed,
// and the functions below inline into the caller, so at the call site the
// node's type is exact: the property calls devirtualise and inline to a field
// access.

/// <summary>
/// A class node with a <c>Next</c> link (null: none), so it can be on a singly
/// linked list such as a free list. Implement it with an auto-property,
/// <c>public Node? Next { get; set; }</c>, on a <c>sealed</c> class: sealed is
/// what lets the constrained calls devirtualise, so the property costs what a
/// field does.
/// </summary>
public interface ISllClassNode<T> where T : class, ISllClassNode<T>
{
    /// <summary>The next node; null at the end.</summary>
    T? Next { get; set; }
}

/// <summary>
/// A class node with <c>Next</c> and <c>Prev</c> links, so it can be on a doubly
/// linked list and removed from it without walking it. Implemented with
/// auto-properties on a <c>sealed</c> class, as <see cref="ISllClassNode{T}"/> is.
/// </summary>
public interface IDllClassNode<T> : ISllClassNode<T> where T : class, IDllClassNode<T>
{
    /// <summary>The previous node; null at the start.</summary>
    T? Prev { get; set; }
}

public static partial class Sll
{
    /// <summary>Puts <paramref name="node"/> in front of <paramref name="first"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Push<T>(ref T? first, T node) where T : class, ISllClassNode<T>
    {
        node.Next = first;
        first = node;
    }

    /// <summary>Takes the first node off the stack and returns it, its <c>Next</c> cleared; null when the stack is empty.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static T? Pop<T>(ref T? first) where T : class, ISllClassNode<T>
    {
        T? node = first;
        if (node is not null)
        {
            first = node.Next;
            node.Next = null;
        }
        return node;
    }

    /// <summary>
    /// A node: the first of the free list <paramref name="free"/> when there is
    /// one, otherwise a new one, the only allocation. A reused node's links are
    /// cleared; its other fields are as it was freed, for the caller to set.
    /// Free a node with <c>Sll.Push(ref free, node)</c>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static T NodeFromFreeList<T>(ref T? free) where T : class, ISllClassNode<T>, new()
    {
        T? node = Pop(ref free);
        return node ?? new T();
    }

    /// <summary>
    /// The nodes from <paramref name="first"/> on, in order, of any list (a
    /// doubly linked one too): <c>foreach (Node node in Sll.Each(first))</c>.
    /// The loop reads a node's <c>Next</c> before handing the node out, so the
    /// body may move the node it is given to another list (a free list, say).
    /// </summary>
    public static ClassNodeEnumerator<T> Each<T>(T? first) where T : class, ISllClassNode<T> => new(first);
}

public static partial class Dll
{
    /// <summary>Appends <paramref name="node"/> after <paramref name="last"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void PushBack<T>(ref T? first, ref T? last, T node) where T : class, IDllClassNode<T>
    {
        node.Next = null;
        node.Prev = last;
        if (last is not null) last.Next = node;
        else first = node;
        last = node;
    }

    /// <summary>Puts <paramref name="node"/> before <paramref name="first"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void PushFront<T>(ref T? first, ref T? last, T node) where T : class, IDllClassNode<T>
    {
        node.Prev = null;
        node.Next = first;
        if (first is not null) first.Prev = node;
        else last = node;
        first = node;
    }

    /// <summary>Unlinks <paramref name="node"/>, which is on this list, and clears its links.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Remove<T>(ref T? first, ref T? last, T node) where T : class, IDllClassNode<T>
    {
        Debug.Assert(node.Prev is not null || first == node, "the node is not on this list");
        T? prev = node.Prev, next = node.Next;
        if (prev is not null) prev.Next = next;
        else first = next;
        if (next is not null) next.Prev = prev;
        else last = prev;
        node.Next = null;
        node.Prev = null;
    }
}

/// <summary>Walks a list of class nodes by <c>Next</c> for <c>foreach</c>; allocates nothing.</summary>
public ref struct ClassNodeEnumerator<T> where T : class, ISllClassNode<T>
{
    private T? _next;

    internal ClassNodeEnumerator(T? first)
    {
        _next = first;
        Current = null!;
    }

    /// <summary>The node the loop is on.</summary>
    public T Current { readonly get; private set; }

    public readonly ClassNodeEnumerator<T> GetEnumerator() => this;

    public bool MoveNext()
    {
        if (_next is null) return false;
        Current = _next;
        _next = _next.Next;
        return true;
    }
}

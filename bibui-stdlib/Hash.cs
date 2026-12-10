using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace Bibui.Stdlib;

// Intrusive hash chains, beside the intrusive lists in Lists.cs and
// ClassLists.cs: how a node is found by a 64-bit key that is not where it
// lives, such as a hash of content or two numbers packed into one.
//
// There is no table type. The owner keeps an array of chain heads, a power of
// two of them, with the lifetime of the nodes they find; each head is the first
// node of a chain, and each node carries its own link to the next node of its
// chain and its key. The functions below find, insert and remove over those
// heads, as Sll and Dll do over a list's first and last nodes. The key lives
// only in the node, a removed node leaves nothing behind, and the hash link is
// a link of its own: a node can be on its chain, on an LRU list through
// Next/Prev and, once evicted, on a free list, all at once.
//
// A node's slot is the top bits of its key times 2^64 divided by the golden
// ratio (Fibonacci hashing), so keys that differ only in their low bits (small
// numbers packed together) still spread. The slot count is the owner's choice
// and does not change: chains grow longer if the nodes outgrow it. The owner
// that bounds its nodes (an LRU that evicts) picks a count near that bound.
//
// Only class nodes are served: every node found by key in bibui is a sealed
// class (rules C4, M5). Struct nodes linked by index would take an
// IHashNode<T> with static HashNextOf/KeyOf, as ISllNode<T> does; it is left
// out until a struct node needs finding by key (rule E6).

/// <summary>
/// A class node on a hash chain: its link to the next node of the chain (null:
/// none) and the 64-bit key it is found by. Implement both with auto-properties
/// on a <c>sealed</c> class, <c>public Node? HashNext { get; set; }</c> and
/// <c>public ulong Key { get; set; }</c>, as <see cref="ISllClassNode{T}"/> is:
/// sealed lets the constrained calls devirtualise to a field access. Used only
/// as a type constraint.
/// </summary>
public interface IHashClassNode<T> where T : class, IHashClassNode<T>
{
    /// <summary>The next node on this node's chain; null at the end.</summary>
    T? HashNext { get; set; }

    /// <summary>The key the node is found by. It does not change while the node is on a chain.</summary>
    ulong Key { get; }
}

/// <summary>
/// Find, insert and remove over an array of chain heads the caller owns.
/// <code>
/// Node?[] heads = new Node?[1024];          // a power of two, with the nodes' lifetime
/// Node? found = Hash.Find&lt;Node&gt;(heads, key); // null: no node has the key
/// Hash.Insert&lt;Node&gt;(heads, node);            // node.Key set, not on a chain
/// Hash.Remove&lt;Node&gt;(heads, node);            // false: it was not on its chain
/// </code>
/// Empty heads hold no node: <see cref="Find"/> answers null and
/// <see cref="Remove"/> false. Used from one thread at a time.
/// </summary>
public static class Hash
{
    /// <summary>
    /// Where <paramref name="key"/>'s chain starts among <paramref name="slotCount"/>
    /// heads, a power of two: the top bits of key × 2^64/φ.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int SlotFromKey(ulong key, int slotCount)
    {
        Debug.Assert(BitOperations.IsPow2(slotCount), "the slot count is a power of two");
        int bits = BitOperations.Log2((uint)slotCount);
        // The shift is 64 - bits, made in two steps: a ulong shift counts mod
        // 64, so one step of 64, for a single slot, would shift by 0.
        return (int)((key * 0x9E3779B97F4A7C15UL) >> 1 >> (63 - bits));
    }

    /// <summary>The node whose key is <paramref name="key"/>; null when none on the chains has it.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static T? Find<T>(ReadOnlySpan<T?> heads, ulong key) where T : class, IHashClassNode<T>
    {
        if (heads.Length == 0) return null;
        for (T? node = heads[SlotFromKey(key, heads.Length)]; node is not null; node = node.HashNext)
            if (node.Key == key) return node;
        return null;
    }

    /// <summary>
    /// Puts <paramref name="node"/> at the front of its key's chain. It is on no
    /// chain, and no node on the chains has its key: a key finds one node.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Insert<T>(Span<T?> heads, T node) where T : class, IHashClassNode<T>
    {
        Debug.Assert(Find<T>(heads, node.Key) is null, "a node with this key is already on the chains");
        ref T? head = ref heads[SlotFromKey(node.Key, heads.Length)];
        node.HashNext = head;
        head = node;
    }

    /// <summary>
    /// Unlinks <paramref name="node"/> from its key's chain and clears its
    /// <c>HashNext</c>. Returns false, changing nothing, when it is not on the chain.
    /// </summary>
    public static bool Remove<T>(Span<T?> heads, T node) where T : class, IHashClassNode<T>
    {
        if (heads.Length == 0) return false;
        ref T? head = ref heads[SlotFromKey(node.Key, heads.Length)];
        if (head == node)
        {
            head = node.HashNext;
            node.HashNext = null;
            return true;
        }
        for (T? prev = head; prev is not null; prev = prev.HashNext)
        {
            if (prev.HashNext == node)
            {
                prev.HashNext = node.HashNext;
                node.HashNext = null;
                return true;
            }
        }
        return false;
    }
}

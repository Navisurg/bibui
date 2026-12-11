using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace Bibui.Stdlib;

// Intrusive hash chains: a node found by a 64-bit key. There is no table type:
// the owner keeps a power-of-two array of chain heads with its nodes' lifetime,
// and each node carries its key and its chain link, a link of its own, so a node
// can be on its chain, an LRU and a free list at once. The slot count never
// changes; an owner that bounds its nodes picks a count near that bound.
//
// Fibonacci hashing (top bits of key × 2^64/φ) spreads keys that differ only in
// low bits. Only class nodes are served until a struct node needs it (rule E6).

/// <summary>
/// A class node on a hash chain. Implement with auto-properties on a
/// <c>sealed</c> class, so constrained calls devirtualise to a field access.
/// Used only as a type constraint.
/// </summary>
public interface IHashClassNode<T> where T : class, IHashClassNode<T>
{
    /// <summary>The next node on this node's chain; null at the end.</summary>
    T? HashNext { get; set; }

    /// <summary>The key the node is found by. It does not change while the node is on a chain.</summary>
    ulong Key { get; }
}

/// <summary>
/// Find, insert and remove over an array of chain heads the caller owns. Empty
/// heads hold no node. Used from one thread at a time.
/// </summary>
public static class Hash
{
    /// <summary>Where <paramref name="key"/>'s chain starts among <paramref name="slotCount"/> heads, a power of two.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int SlotFromKey(ulong key, int slotCount)
    {
        Debug.Assert(BitOperations.IsPow2(slotCount), "the slot count is a power of two");
        int bits = BitOperations.Log2((uint)slotCount);
        // Two steps: a ulong shift counts mod 64, so a single slot's shift of 64 would be 0.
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

    /// <summary>Puts <paramref name="node"/>, on no chain, at the front of its key's chain. A key finds one node.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Insert<T>(Span<T?> heads, T node) where T : class, IHashClassNode<T>
    {
        Debug.Assert(Find<T>(heads, node.Key) is null, "a node with this key is already on the chains");
        ref T? head = ref heads[SlotFromKey(node.Key, heads.Length)];
        node.HashNext = head;
        head = node;
    }

    /// <summary>Unlinks <paramref name="node"/> from its chain; false, changing nothing, when it is not on it.</summary>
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

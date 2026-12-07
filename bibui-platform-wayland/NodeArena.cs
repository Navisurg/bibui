using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Bibui.Stdlib;

namespace Bibui.Platform.Wayland;

/// <summary>
/// Struct nodes on an arena of their own: a new node is the first of the free
/// list, or, when that is empty, pushed at the end of the arena. Nothing else
/// pushes on it, so the nodes are one contiguous span and their index links
/// hold; slot 0 is the nil node. The arena never shrinks: it stays at its
/// high-water mark, and freed nodes are reused. Its memory never moves, so a
/// node's address may be handed to native code for as long as the node is
/// not freed. Only the pages nodes touch are committed.
/// </summary>
internal sealed unsafe class NodeArena<T> where T : unmanaged, ISllNode<T>
{
    private readonly Arena _arena;
    private readonly T* _base;

    /// <summary>Slots handed out so far, the nil node included.</summary>
    public int Count;

    /// <summary>Freed nodes, to reuse.</summary>
    public int Free;

    public NodeArena(nuint capacity)
    {
        _arena = Arena.Create(capacity);
        _base = (T*)Unsafe.AsPointer(ref MemoryMarshal.GetReference(_arena.Push<T>(1))); // the nil node
        Count = 1;
    }

    // NOTE: a span taken before New grows the arena ends at the old count:
    // take it again after New (an argument list evaluates it before a later New in it).
    public Span<T> Nodes => new(_base, Count);

    public T* At(int node) => _base + node;

    /// <summary>The index of the node at <paramref name="node"/>, an address <see cref="At"/> gave; 0 for null.</summary>
    public int IndexOf(void* node) => node == null ? 0 : (int)((T*)node - _base);

    /// <summary>A zeroed node, on no list.</summary>
    public int New()
    {
        int node = Sll.Pop(Nodes, ref Free);
        if (node == 0)
        {
            var pushed = _arena.Push<T>(1);
            Debug.Assert(Unsafe.AsPointer(ref MemoryMarshal.GetReference(pushed)) == _base + Count, "only nodes are pushed on a node arena");
            node = Count++;
        }
        Nodes[node] = default;
        return node;
    }

    /// <summary>The node is done with, and on no list: it goes on the free list.</summary>
    public void Delete(int node) => Sll.Push(Nodes, ref Free, node);

    public void Release() => _arena.Release();
}

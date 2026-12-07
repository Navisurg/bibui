using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Bibui.Stdlib;

namespace Bibui.Platform.Wayland;

/// <summary>
/// A listener's data that names a node: its store's address plus the node's
/// index. A store is a struct of list heads and an inline array of nodes,
/// pushed on an arena aligned to <see cref="Align"/>, and holds fewer nodes
/// than that, so the index is the address's low bits. A listener reads both
/// back: no handle to free, no table, no search, and no back-pointer kept in
/// the node. The store's memory never moves, so its address may be handed to
/// libwayland for as long as the arena lives.
/// </summary>
internal static unsafe class NodeData
{
    public const int Align = 64;

    /// <summary>A zeroed <typeparamref name="T"/> on <paramref name="arena"/>, aligned so its nodes can be named by <see cref="From"/>.</summary>
    public static T* Push<T>(Arena arena) where T : unmanaged =>
        (T*)Unsafe.AsPointer(ref MemoryMarshal.GetReference(arena.Push<T>(1, Align)));

    public static void* From(void* store, int index)
    {
        Debug.Assert(index is > 0 and < Align, "a node of a store, never the nil node");
        return (byte*)store + index;
    }

    public static T* Store<T>(void* data) where T : unmanaged => (T*)((nint)data & ~(nint)(Align - 1));

    /// <summary>The node <paramref name="data"/> names; 0 for null data (a proxy nobody listens on).</summary>
    public static int Index(void* data) => (int)((nint)data & (Align - 1));
}

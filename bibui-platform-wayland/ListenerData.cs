using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Bibui.Stdlib;

namespace Bibui.Platform.Wayland;

/// <summary>
/// What a node's listener gets as its data: the address of the node's store
/// and the node's index in it. A store pushes one record per node on its own
/// arena, beside itself, when it is made (<see cref="Push"/>); the records
/// live as long as the store, and the store's owner owns both. libwayland
/// keeps a record's address, which never moves, and a listener reads the
/// store and the index back from it.
/// </summary>
internal unsafe struct ListenerData
{
    public void* Store;
    public int Index;

    /// <summary><paramref name="count"/> records for <paramref name="store"/>, record i naming node i.</summary>
    public static ListenerData* Push(Arena arena, void* store, int count)
    {
        var records = arena.Push<ListenerData>(count);
        for (int i = 0; i < count; i++) records[i] = new ListenerData { Store = store, Index = i };
        return Pointer(records);
    }

    /// <summary>A zeroed <typeparamref name="T"/> on <paramref name="arena"/>, by its address, which never moves: a store's memory.</summary>
    public static T* PushStore<T>(Arena arena) where T : unmanaged => Pointer(arena.Push<T>(1));

    public static T* StoreOf<T>(void* data) where T : unmanaged => (T*)((ListenerData*)data)->Store;

    /// <summary>The node <paramref name="data"/> names; 0 for null data (a proxy nobody listens on).</summary>
    public static int IndexOf(void* data) => data == null ? 0 : ((ListenerData*)data)->Index;

    // Arena memory never moves, so its address may be kept.
    private static T* Pointer<T>(Span<T> span) where T : unmanaged => (T*)Unsafe.AsPointer(ref MemoryMarshal.GetReference(span));
}

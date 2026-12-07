using System.Runtime.CompilerServices;
using Bibui.Stdlib;

namespace Bibui.Platform.Wayland;

/// <summary>The pool's nodes; slot 0 is the nil node, so it holds <see cref="BufferPool.Capacity"/> − 1 buffers.</summary>
[InlineArray(BufferPool.Capacity)]
internal struct BufferNodes
{
    private ShmBuffer _node;
}

/// <summary>
/// The buffers a surface is presented from, as struct nodes in the pool
/// itself, on the window's arena (<see cref="NodeData.Push{T}"/>). A buffer is
/// named by its index, and its state is the list it is on:
/// <list type="bullet">
/// <item><b>free</b>: the window's size, ready to draw into;</item>
/// <item><b>busy</b>: attached and committed, the compositor's until its
/// <c>wl_buffer.release</c>;</item>
/// <item><b>dead</b>: to destroy;</item>
/// <item><b>unused</b>: a node with nothing in it, to reuse (rule M5). Every
/// node starts here, so the pool never allocates.</item>
/// </list>
/// A buffer of another size than <see cref="Width"/> × <see cref="Height"/> is
/// retired: a free one dies at once, a busy one when it is released, since
/// destroying a buffer the compositor may still be reading is undefined.
/// Nothing records that a buffer is retired; its size says so.
///
/// <para>The pool makes and destroys nothing: when no free buffer is left it
/// hands out an unused node, on no list, which the caller makes
/// (<see cref="ShmBuffer.Make"/>) and gives back with <see cref="Made"/>; and
/// the caller destroys the dead (<see cref="ShmBuffer.DestroyDead"/>). So every
/// buffer on free or busy is made, and the pool is tested without a
/// compositor. Loop thread only.</para>
/// </summary>
internal struct BufferPool
{
    /// <summary>Room for 15 buffers of every size at once; past that a frame gets none, as when the compositor holds them all.</summary>
    public const int Capacity = 16;

    /// <summary>Buffers of the current size kept in rotation: 2 is double buffering, 3 triple.</summary>
    public int Depth;

    /// <summary>How many more than <see cref="Depth"/> may exist when the compositor holds them all for too long.</summary>
    public int MaxExtra;

    /// <summary>The size buffers are drawn at now, as last asked for by <see cref="Acquire"/>.</summary>
    public int Width, Height;

    // Free and busy are doubly linked, since a submit or a release takes a
    // given buffer out; dead and unused are stacks.
    public int FreeFirst, FreeLast;
    public int BusyFirst, BusyLast;
    public int Dead;
    public int Unused;

    public BufferNodes Nodes;

    public static unsafe BufferPool* Push(Arena arena, int depth, int maxExtra = 2)
    {
        if (depth < 1 || depth + maxExtra >= Capacity) throw new ArgumentOutOfRangeException(nameof(depth));
        var pool = NodeData.Push<BufferPool>(arena);
        pool->Depth = depth;
        pool->MaxExtra = maxExtra;
        Span<ShmBuffer> nodes = pool->Nodes;
        for (int i = Capacity - 1; i > 0; i--) Sll.Push(nodes, ref pool->Unused, i);
        return pool;
    }

    /// <summary>
    /// A buffer of <paramref name="width"/> × <paramref name="height"/> to draw
    /// into, which stays free until <see cref="Submit"/>: the one freed last;
    /// else, while fewer than <paramref name="most"/> of that size are busy, an
    /// unused node of that size, on no list, for the caller to make and hand
    /// to <see cref="Made"/>; else 0.
    /// </summary>
    public static int Acquire(ref BufferPool pool, int width, int height, int most)
    {
        Span<ShmBuffer> nodes = pool.Nodes;
        if (width != pool.Width || height != pool.Height)
        {
            pool.Width = width;
            pool.Height = height;
            while (pool.FreeFirst != 0) Die(ref pool, nodes, ref pool.FreeFirst, ref pool.FreeLast, pool.FreeFirst);
        }
        // The one freed last: its memory is still in the CPU's cache. Cycling
        // through all of them costs the renderer about 300 µs a frame.
        if (pool.FreeLast != 0) return pool.FreeLast;

        int busy = 0;
        foreach (int b in Sll.Each(nodes, pool.BusyFirst))
            if (nodes[b].Width == width && nodes[b].Height == height) busy++;
        if (busy >= most) return 0;

        int made = Sll.Pop(nodes, ref pool.Unused); // 0: every node is in use
        if (made != 0) (nodes[made].Width, nodes[made].Height) = (width, height);
        return made;
    }

    /// <summary>A node <see cref="Acquire"/> handed out was made: it is free, to draw into.</summary>
    public static void Made(ref BufferPool pool, int buffer) => Dll.PushBack<ShmBuffer>(pool.Nodes, ref pool.FreeFirst, ref pool.FreeLast, buffer);

    /// <summary>The buffer was attached and committed: the compositor's until it releases it.</summary>
    public static void Submit(ref BufferPool pool, int buffer)
    {
        Span<ShmBuffer> nodes = pool.Nodes;
        Dll.Remove(nodes, ref pool.FreeFirst, ref pool.FreeLast, buffer);
        Dll.PushBack(nodes, ref pool.BusyFirst, ref pool.BusyLast, buffer);
    }

    public static void Release(ref BufferPool pool, int buffer)
    {
        Span<ShmBuffer> nodes = pool.Nodes;
        Dll.Remove(nodes, ref pool.BusyFirst, ref pool.BusyLast, buffer);
        if (nodes[buffer].Width == pool.Width && nodes[buffer].Height == pool.Height) Dll.PushBack(nodes, ref pool.FreeFirst, ref pool.FreeLast, buffer);
        else Sll.Push(nodes, ref pool.Dead, buffer);
    }

    /// <summary>Every buffer dies, busy or not: the surface is going away.</summary>
    public static void Clear(ref BufferPool pool)
    {
        Span<ShmBuffer> nodes = pool.Nodes;
        while (pool.FreeFirst != 0) Die(ref pool, nodes, ref pool.FreeFirst, ref pool.FreeLast, pool.FreeFirst);
        while (pool.BusyFirst != 0) Die(ref pool, nodes, ref pool.BusyFirst, ref pool.BusyLast, pool.BusyFirst);
        pool.Width = pool.Height = 0;
    }

    private static void Die(ref BufferPool pool, Span<ShmBuffer> nodes, ref int first, ref int last, int buffer)
    {
        Dll.Remove(nodes, ref first, ref last, buffer);
        Sll.Push(nodes, ref pool.Dead, buffer);
    }
}

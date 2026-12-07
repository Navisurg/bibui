using Bibui.Stdlib;

namespace Bibui.Platform.Wayland;

/// <summary>
/// The buffers a surface is presented from. A buffer's state is the list it
/// is on:
/// <list type="bullet">
/// <item><b>free</b>: the window's size, ready to draw into;</item>
/// <item><b>busy</b>: attached and committed, the compositor's until its
/// <c>wl_buffer.release</c>;</item>
/// <item><b>dead</b>: to destroy;</item>
/// <item><b>unused</b>: a node with nothing in it, to reuse (rule M5).</item>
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
internal sealed class BufferPool
{
    /// <summary>Buffers of the current size kept in rotation: 2 is double buffering, 3 triple.</summary>
    public readonly int Depth;

    /// <summary>How many more than <see cref="Depth"/> may exist when the compositor holds them all for too long.</summary>
    public readonly int MaxExtra;

    /// <summary>
    /// The nodes for <paramref name="depth"/> + <paramref name="maxExtra"/>
    /// buffers are made with the pool, so a frame that needs one more
    /// allocates nothing.
    /// </summary>
    public BufferPool(int depth, int maxExtra = 2)
    {
        Depth = depth >= 1 ? depth : throw new ArgumentOutOfRangeException(nameof(depth));
        MaxExtra = maxExtra;
        for (int i = 0; i < depth + maxExtra; i++) Sll.Push(ref Unused, new ShmBuffer());
    }

    /// <summary>The size buffers are drawn at now, as last asked for by <see cref="Acquire"/>.</summary>
    public int Width, Height;

    // Free and busy are doubly linked, since a submit or a release takes a
    // given buffer out; dead and unused are stacks.
    public ShmBuffer? FreeFirst, FreeLast;
    public ShmBuffer? BusyFirst, BusyLast;
    public ShmBuffer? Dead;
    public ShmBuffer? Unused;

    /// <summary>
    /// A buffer of <paramref name="width"/> × <paramref name="height"/> to draw
    /// into, which stays free until <see cref="Submit"/>: the one freed last;
    /// else, while fewer than <paramref name="most"/> of that size are busy, an
    /// unused node of that size, on no list, for the caller to make and hand
    /// to <see cref="Made"/>; else null.
    /// </summary>
    public ShmBuffer? Acquire(int width, int height, int most)
    {
        if (width != Width || height != Height)
        {
            Width = width;
            Height = height;
            while (FreeFirst is { } old) Die(ref FreeFirst, ref FreeLast, old);
        }
        // The one freed last: its memory is still in the CPU's cache. Cycling
        // through all of them costs the renderer about 300 µs a frame.
        if (FreeLast is { } free) return free;

        int busy = 0;
        foreach (var b in Sll.Each(BusyFirst))
            if (b.Width == width && b.Height == height) busy++;
        if (busy >= most) return null;

        var made = Sll.NodeFromFreeList(ref Unused);
        made.Width = width;
        made.Height = height;
        made.Pool = this;
        return made;
    }

    /// <summary>A node <see cref="Acquire"/> handed out was made: it is free, to draw into.</summary>
    public void Made(ShmBuffer buffer) => Dll.PushBack(ref FreeFirst, ref FreeLast, buffer);

    /// <summary>The buffer was attached and committed: the compositor's until it releases it.</summary>
    public void Submit(ShmBuffer buffer)
    {
        Dll.Remove(ref FreeFirst, ref FreeLast, buffer);
        Dll.PushBack(ref BusyFirst, ref BusyLast, buffer);
    }

    public static void Release(BufferPool pool, ShmBuffer buffer)
    {
        Dll.Remove(ref pool.BusyFirst, ref pool.BusyLast, buffer);
        if (buffer.Width == pool.Width && buffer.Height == pool.Height) Dll.PushBack(ref pool.FreeFirst, ref pool.FreeLast, buffer);
        else Sll.Push(ref pool.Dead, buffer);
    }

    /// <summary>Every buffer dies, busy or not: the surface is going away.</summary>
    public void Clear()
    {
        while (FreeFirst is { } free) Die(ref FreeFirst, ref FreeLast, free);
        while (BusyFirst is { } busy) Die(ref BusyFirst, ref BusyLast, busy);
        Width = Height = 0;
    }

    private void Die(ref ShmBuffer? first, ref ShmBuffer? last, ShmBuffer buffer)
    {
        Dll.Remove(ref first, ref last, buffer);
        Sll.Push(ref Dead, buffer);
    }
}

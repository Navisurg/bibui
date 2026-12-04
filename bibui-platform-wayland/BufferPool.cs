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
/// retired: on a resize the free ones die at once, and a busy one dies when it
/// is released, since destroying a buffer the compositor may still be reading
/// is undefined. Resizing back before then brings a busy one back, since its
/// size matches again. Nothing records that a buffer is retired; its size says so.
///
/// <para>Bookkeeping only: the pool makes and destroys nothing. A buffer it
/// hands out unmade (<see cref="ShmBuffer.Wl"/> null) is the caller's to make
/// (<see cref="ShmBuffer.Make"/>), and the dead ones are the caller's to destroy
/// (<see cref="ShmBuffer.DestroyDead"/>). So it is tested without a compositor.
/// Everything happens on the loop thread.</para>
/// </summary>
internal sealed class BufferPool
{
    /// <summary>Buffers of the current size kept in rotation: 2 is double buffering, 3 triple.</summary>
    public readonly int Depth;

    /// <summary>How many more than <see cref="Depth"/> may exist when the compositor holds them all for too long.</summary>
    public readonly int MaxExtra;

    /// <summary>
    /// A pool whose nodes for <paramref name="depth"/> + <paramref name="maxExtra"/>
    /// buffers are made now, on the unused list: a frame that needs a buffer
    /// more takes a node rather than allocating one. Only a resize while old
    /// buffers are still busy can need more, and those are kept for reuse too.
    /// </summary>
    public BufferPool(int depth, int maxExtra = 2)
    {
        Depth = depth >= 1 ? depth : throw new ArgumentOutOfRangeException(nameof(depth));
        MaxExtra = maxExtra;
        for (int i = 0; i < depth + maxExtra; i++) Sll.Push(ref Unused, new ShmBuffer());
    }

    /// <summary>The size buffers are drawn at now, as last asked for by <see cref="Acquire"/>.</summary>
    public int Width, Height;

    // The lists. Free and busy are doubly linked, since a submit or a release
    // takes a given buffer out; dead and unused are stacks.
    public ShmBuffer? FreeFirst, FreeLast;
    public ShmBuffer? BusyFirst, BusyLast;
    public ShmBuffer? Dead;
    public ShmBuffer? Unused;

    /// <summary>
    /// A buffer of <paramref name="width"/> × <paramref name="height"/> to draw
    /// into: the free one freed last, or, while fewer than <paramref name="most"/> of that
    /// size are busy, a new one, unmade; null when there are that many. It stays
    /// on the free list until it is <see cref="Submit"/>ted. A new size first
    /// retires the old one's buffers.
    /// </summary>
    public ShmBuffer? Acquire(int width, int height, int most)
    {
        if (width != Width || height != Height)
        {
            Width = width;
            Height = height;
            while (FreeFirst is { } old) Move(ref FreeFirst, ref FreeLast, old); // every free one was the old size
        }
        // The most recently freed first: its memory is the likeliest to be in
        // the CPU's cache, and a frame drawn into the same buffer each time
        // costs the renderer far less than one cycling through all of them.
        if (FreeLast is { } free) return free;

        int busy = 0;
        foreach (var b in Sll.Each(BusyFirst))
            if (b.Width == width && b.Height == height) busy++;
        if (busy >= most) return null;

        var made = Sll.NodeFromFreeList(ref Unused);
        made.Width = width;
        made.Height = height;
        made.Pool = this;
        Dll.PushBack(ref FreeFirst, ref FreeLast, made);
        return made;
    }

    /// <summary>The buffer <see cref="Acquire"/> gave was attached and committed: it is the compositor's until it releases it.</summary>
    public void Submit(ShmBuffer buffer)
    {
        Dll.Remove(ref FreeFirst, ref FreeLast, buffer);
        Dll.PushBack(ref BusyFirst, ref BusyLast, buffer);
    }

    /// <summary>The compositor released <paramref name="buffer"/>, which is busy: free again if it is the current size, else dead.</summary>
    public static void Release(BufferPool pool, ShmBuffer buffer)
    {
        Dll.Remove(ref pool.BusyFirst, ref pool.BusyLast, buffer);
        if (buffer.Width == pool.Width && buffer.Height == pool.Height) Dll.PushBack(ref pool.FreeFirst, ref pool.FreeLast, buffer);
        else Sll.Push(ref pool.Dead, buffer);
    }

    /// <summary>Every buffer dies, busy or not: the surface is going away.</summary>
    public void Clear()
    {
        while (FreeFirst is { } free) Move(ref FreeFirst, ref FreeLast, free);
        while (BusyFirst is { } busy) Move(ref BusyFirst, ref BusyLast, busy);
        Width = Height = 0;
    }

    // Takes buffer off the list first..last and onto dead.
    private void Move(ref ShmBuffer? first, ref ShmBuffer? last, ShmBuffer buffer)
    {
        Dll.Remove(ref first, ref last, buffer);
        Sll.Push(ref Dead, buffer);
    }
}

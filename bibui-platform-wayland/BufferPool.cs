using Bibui.Stdlib;

namespace Bibui.Platform.Wayland;

/// <summary>
/// The buffers a surface is presented from: <see cref="WaylandUserData"/>
/// nodes of kind <see cref="UserDataKind.Buffer"/> on the window's node
/// arena, on one list, the least recently submitted first. Temporary: the
/// pool goes with EGL rendering (#141), where the driver owns the buffers.
///
/// <para>A buffer's state is derived, not stored: it is <b>busy</b> (the
/// compositor's) while its submitted and released generations differ, and
/// <b>retired</b> when its size is not the window's. A retired buffer that is
/// not busy is destroyed; destroying one the compositor may still be reading
/// is undefined. The pool makes and destroys nothing itself: the window does,
/// as it says. Loop thread only.</para>
/// </summary>
internal struct BufferPool
{
    /// <summary>Buffers of the current size kept in rotation: 2 is double buffering, 3 triple.</summary>
    public int Depth;

    /// <summary>How many more than <see cref="Depth"/> may exist when the compositor holds them all for too long.</summary>
    public int MaxExtra;

    /// <summary>The size buffers are drawn at now, as last asked for by <see cref="Acquire"/>.</summary>
    public int Width, Height;

    /// <summary>The made buffers, the least recently submitted first.</summary>
    public int First, Last;

    public static bool Busy(in WaylandUserData buffer) => buffer.SubmittedGen != buffer.ReleasedGen;

    /// <summary>
    /// A buffer of <paramref name="width"/> × <paramref name="height"/> that is
    /// not busy, to draw into: the one submitted last, whose memory is still in
    /// the CPU's cache (cycling through them costs the renderer about 300 µs a
    /// frame); 0 when there is none. The window's size is now that.
    /// </summary>
    public static int Acquire(ref BufferPool pool, Span<WaylandUserData> nodes, int width, int height)
    {
        pool.Width = width;
        pool.Height = height;
        int free = 0;
        foreach (int b in Sll.Each(nodes, pool.First))
            if (!Busy(nodes[b]) && nodes[b].Width == width && nodes[b].Height == height) free = b;
        return free;
    }

    /// <summary>Whether another buffer of the window's size may be made: fewer than <paramref name="most"/> of that size are busy.</summary>
    public static bool MayMake(ref BufferPool pool, Span<WaylandUserData> nodes, int most)
    {
        int busy = 0;
        foreach (int b in Sll.Each(nodes, pool.First))
            if (Busy(nodes[b]) && nodes[b].Width == pool.Width && nodes[b].Height == pool.Height) busy++;
        return busy < most;
    }

    /// <summary>A retired buffer the compositor no longer reads, taken off the list for the window to destroy; 0 when there is none.</summary>
    public static int TakeRetired(ref BufferPool pool, Span<WaylandUserData> nodes)
    {
        foreach (int b in Sll.Each(nodes, pool.First))
            if (!Busy(nodes[b]) && (nodes[b].Width != pool.Width || nodes[b].Height != pool.Height))
            {
                Dll.Remove(nodes, ref pool.First, ref pool.Last, b);
                return b;
            }
        return 0;
    }

    /// <summary>A buffer the window made: on the list, to draw into.</summary>
    public static void Made(ref BufferPool pool, Span<WaylandUserData> nodes, int buffer) => Dll.PushBack(nodes, ref pool.First, ref pool.Last, buffer);

    /// <summary>The buffer was attached and committed: the compositor's until it releases it, and the one submitted last.</summary>
    public static void Submit(ref BufferPool pool, Span<WaylandUserData> nodes, int buffer)
    {
        nodes[buffer].SubmittedGen++;
        Dll.Remove(nodes, ref pool.First, ref pool.Last, buffer);
        Dll.PushBack(nodes, ref pool.First, ref pool.Last, buffer);
    }
}

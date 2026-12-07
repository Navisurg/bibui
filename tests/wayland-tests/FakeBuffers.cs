using Bibui.Platform.Wayland;
using Bibui.Platform.Wayland.Protocol;
using Bibui.Stdlib;

namespace Bibui.WaylandTests;

/// <summary>
/// Plays the window's thin steps for a <see cref="BufferPool"/> without a
/// compositor, as <c>WaylandWindow.Acquire</c> does them: makes a node the
/// pool hands out unmade (a handle, no memory) and hands it back made, takes
/// the dead off their list, and plays the compositor's release. What it
/// records as destroyed is what the pool put on its dead list: the pool's
/// data. The decisions are all the pool's.
/// </summary>
internal sealed class FakeBuffers
{
    public readonly List<ShmBuffer> Live = [];
    public readonly List<ShmBuffer> Destroyed = [];
    private nint _next = 1;

    /// <summary>A buffer of the size, made if new; null when <paramref name="most"/> of that size are busy.</summary>
    public ShmBuffer? Take(BufferPool pool, int width, int height, int? most = null)
    {
        var buffer = pool.Acquire(width, height, most ?? pool.Depth);
        DestroyDead(pool);
        if (buffer is { Wl.IsNull: true })
        {
            buffer.Wl = new WlBuffer(_next++);
            Live.Add(buffer);
            pool.Made(buffer);
        }
        return buffer;
    }

    /// <summary>Takes a buffer and submits it, as a frame's commit does.</summary>
    public ShmBuffer Show(BufferPool pool, int width, int height, int? most = null)
    {
        var buffer = Take(pool, width, height, most) ?? throw new Exception("no buffer to show");
        pool.Submit(buffer);
        return buffer;
    }

    /// <summary>The compositor released <paramref name="buffer"/>.</summary>
    public void Released(BufferPool pool, ShmBuffer buffer)
    {
        BufferPool.Release(pool, buffer);
        DestroyDead(pool);
    }

    public void DestroyDead(BufferPool pool)
    {
        while (Sll.Pop(ref pool.Dead) is { } dead)
        {
            if (!Live.Remove(dead)) throw new Exception($"buffer {dead.Wl.Handle} destroyed twice");
            // Kept off the unused list, so a node a test holds is never handed
            // out again as another buffer; "pool: a dead buffer's node is reused" covers reuse.
            Destroyed.Add(dead);
        }
    }

    public bool WasDestroyed(ShmBuffer buffer) => Destroyed.Contains(buffer);

    public static int Count(ShmBuffer? first)
    {
        int n = 0;
        foreach (var _ in Sll.Each(first)) n++;
        return n;
    }

    /// <summary>Busy buffers of another size than the pool's: retired, to die on release.</summary>
    public static int Retired(BufferPool pool)
    {
        int n = 0;
        foreach (var b in Sll.Each(pool.BusyFirst)) if (b.Width != pool.Width || b.Height != pool.Height) n++;
        return n;
    }
}

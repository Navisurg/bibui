using Bibui.Platform.Wayland;
using Bibui.Platform.Wayland.Protocol;

namespace Bibui.WaylandTests;

/// <summary>
/// Plays the window's part for a <see cref="BufferPool"/> without a
/// compositor: makes a buffer when the pool asks for one (a handle and a size,
/// no memory), and destroys the ones it hands back, recording both, as the
/// window does with shm buffers.
/// </summary>
internal sealed class FakeBuffers
{
    public readonly List<ShmBuffer> Live = [];
    public readonly List<ShmBuffer> Destroyed = [];
    private nint _next = 1;

    /// <summary>A free buffer of the size, made when the pool says to; null when every one is busy.</summary>
    public ShmBuffer? Take(BufferPool pool, int width, int height, bool allowExtra = false)
    {
        int slot = pool.Acquire(width, height, allowExtra);
        DestroyDead(pool);
        if (slot == BufferPool.Allocate)
        {
            var b = new ShmBuffer { Wl = new WlBuffer(_next++), Width = width, Height = height };
            Live.Add(b);
            slot = pool.Add(b);
        }
        return slot < 0 ? null : pool.BufferAt(slot);
    }

    /// <summary>The compositor released <paramref name="buffer"/>.</summary>
    public bool Released(BufferPool pool, ShmBuffer buffer)
    {
        bool known = pool.Released(buffer.Wl);
        DestroyDead(pool);
        return known;
    }

    public void DestroyDead(BufferPool pool)
    {
        foreach (var b in pool.TakeDead())
        {
            int i = Live.FindIndex(l => l.Wl == b.Wl);
            if (i < 0) throw new Exception($"buffer {b.Wl.Handle} destroyed twice");
            Live.RemoveAt(i);
            Destroyed.Add(b);
        }
    }

    public bool WasDestroyed(ShmBuffer buffer) => Destroyed.Exists(d => d.Wl == buffer.Wl);
}

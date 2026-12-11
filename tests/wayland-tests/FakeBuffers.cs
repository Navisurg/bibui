using Bibui.Platform.Wayland;
using Bibui.Stdlib;

namespace Bibui.WaylandTests;

/// <summary>
/// Plays the window's thin steps for a <see cref="BufferPool"/> without a
/// compositor, as <c>WaylandWindow.Acquire</c> does them: takes a free
/// buffer, destroys the retired ones the compositor has let go of, and makes
/// a new node (a handle, no memory) when the pool says one may be made. It
/// plays the compositor's release as the release callback does, bumping the
/// node's generation, and then looks, as the loop does next. What it records
/// as destroyed is what the pool handed back: the pool's data. The decisions
/// are all the pool's. Buffers are named by their node's index.
/// </summary>
internal sealed class FakeBuffers(int depth, int maxExtra = 2)
{
    public readonly NodeArena<WaylandUserData> Nodes = new(1 << 20);
    public BufferPool Pool = new() { Depth = depth, MaxExtra = maxExtra };
    public readonly List<int> Live = [];
    public readonly List<int> Destroyed = [];
    private nint _next = 1;

    public ref WaylandUserData this[int buffer] => ref Nodes.Nodes[buffer];

    /// <summary>A buffer of the size, made if new; 0 when <paramref name="most"/> of that size are busy.</summary>
    public int Take(int width, int height, int? most = null)
    {
        int buffer = BufferPool.Acquire(ref Pool, Nodes.Nodes, width, height);
        DestroyRetired();
        if (buffer != 0 || !BufferPool.MayMake(ref Pool, Nodes.Nodes, most ?? Pool.Depth)) return buffer;
        buffer = Nodes.New();
        this[buffer].Kind = UserDataKind.Buffer;
        (this[buffer].Width, this[buffer].Height, this[buffer].Proxy) = (width, height, _next++);
        Live.Add(buffer);
        BufferPool.Made(ref Pool, Nodes.Nodes, buffer);
        return buffer;
    }

    /// <summary>Takes a buffer and submits it, as a frame's commit does.</summary>
    public int Show(int width, int height, int? most = null)
    {
        int buffer = Take(width, height, most);
        if (buffer == 0) throw new Exception("no buffer to show");
        BufferPool.Submit(ref Pool, Nodes.Nodes, buffer);
        return buffer;
    }

    /// <summary>The compositor released <paramref name="buffer"/> (the callback's write), and the loop looked.</summary>
    public void Released(int buffer)
    {
        this[buffer].ReleasedGen++;
        DestroyRetired();
    }

    public void DestroyRetired()
    {
        for (int dead; (dead = BufferPool.TakeRetired(ref Pool, Nodes.Nodes)) != 0;)
        {
            if (!Live.Remove(dead)) throw new Exception($"buffer {dead} destroyed twice");
            this[dead].Proxy = 0;
            // Not freed, so a node a test holds is never handed out again as
            // another buffer; "node arena: a freed node is reused" covers reuse.
            Destroyed.Add(dead);
        }
    }

    public bool WasDestroyed(int buffer) => Destroyed.Contains(buffer);

    public int Busy()
    {
        int n = 0;
        foreach (int b in Sll.Each(Nodes.Nodes, Pool.First)) if (BufferPool.Busy(this[b])) n++;
        return n;
    }

    /// <summary>Busy buffers of another size than the pool's: retired, to die once released.</summary>
    public int Retired()
    {
        int n = 0;
        foreach (int b in Sll.Each(Nodes.Nodes, Pool.First))
            if (BufferPool.Busy(this[b]) && (this[b].Width != Pool.Width || this[b].Height != Pool.Height)) n++;
        return n;
    }
}

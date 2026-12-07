using Bibui.Platform.Wayland;
using Bibui.Platform.Wayland.Protocol;
using Bibui.Stdlib;

namespace Bibui.WaylandTests;

/// <summary>
/// The stores the tests make, on one arena that lives as long as the test
/// program, as the window's live as long as its connection.
/// </summary>
internal static unsafe class TestNodes
{
    public static readonly Arena Arena = Arena.Create(4 << 20);

    public static BufferPool* Pool(int depth, int maxExtra = 2) => BufferPool.Push(Arena, depth, maxExtra);
}

/// <summary>
/// Plays the window's thin steps for a <see cref="BufferPool"/> without a
/// compositor, as <c>WaylandWindow.Acquire</c> does them: makes a node the
/// pool hands out unmade (a handle, no memory) and hands it back made, takes
/// the dead off their list, and plays the compositor's release. What it
/// records as destroyed is what the pool put on its dead list: the pool's
/// data. The decisions are all the pool's. Buffers are named by their index.
/// </summary>
internal sealed unsafe class FakeBuffers(BufferPool* pool)
{
    public readonly BufferPool* Pool = pool;
    public readonly List<int> Live = [];
    public readonly List<int> Destroyed = [];
    private nint _next = 1;

    public FakeBuffers(int depth, int maxExtra = 2) : this(TestNodes.Pool(depth, maxExtra)) { }

    public ref ShmBuffer this[int buffer] => ref ((Span<ShmBuffer>)Pool->Nodes)[buffer];

    /// <summary>A buffer of the size, made if new; 0 when <paramref name="most"/> of that size are busy.</summary>
    public int Take(int width, int height, int? most = null)
    {
        int buffer = BufferPool.Acquire(ref *Pool, width, height, most ?? Pool->Depth);
        DestroyDead();
        if (buffer != 0 && this[buffer].Wl.IsNull)
        {
            this[buffer].Wl = new WlBuffer(_next++);
            Live.Add(buffer);
            BufferPool.Made(ref *Pool, buffer);
        }
        return buffer;
    }

    /// <summary>Takes a buffer and submits it, as a frame's commit does.</summary>
    public int Show(int width, int height, int? most = null)
    {
        int buffer = Take(width, height, most);
        if (buffer == 0) throw new Exception("no buffer to show");
        BufferPool.Submit(ref *Pool, buffer);
        return buffer;
    }

    /// <summary>The compositor released <paramref name="buffer"/>.</summary>
    public void Released(int buffer)
    {
        BufferPool.Release(ref *Pool, buffer);
        DestroyDead();
    }

    public void DestroyDead()
    {
        Span<ShmBuffer> nodes = Pool->Nodes;
        for (int dead; (dead = Sll.Pop(nodes, ref Pool->Dead)) != 0;)
        {
            if (!Live.Remove(dead)) throw new Exception($"buffer {dead} destroyed twice");
            nodes[dead].Wl = default;
            // Kept off the unused list, so a node a test holds is never handed
            // out again as another buffer; "pool: a dead buffer's node is reused" covers reuse.
            Destroyed.Add(dead);
        }
    }

    public bool WasDestroyed(int buffer) => Destroyed.Contains(buffer);

    public int Count(int first)
    {
        int n = 0;
        foreach (int _ in Sll.Each<ShmBuffer>(Pool->Nodes, first)) n++;
        return n;
    }

    public bool Contains(int first, int buffer)
    {
        foreach (int b in Sll.Each<ShmBuffer>(Pool->Nodes, first)) if (b == buffer) return true;
        return false;
    }

    /// <summary>Busy buffers of another size than the pool's: retired, to die on release.</summary>
    public int Retired()
    {
        int n = 0;
        foreach (int b in Sll.Each<ShmBuffer>(Pool->Nodes, Pool->BusyFirst))
            if (this[b].Width != Pool->Width || this[b].Height != Pool->Height) n++;
        return n;
    }
}

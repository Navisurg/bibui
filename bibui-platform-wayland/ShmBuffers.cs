using System.Runtime.InteropServices;
using Bibui.Platform.Wayland.Protocol;
using Bibui.Core.Draw;
using Bibui.Stdlib;

namespace Bibui.Platform.Wayland;

/// <summary>
/// One wl_shm buffer: shared memory the compositor reads, drawn into where it
/// lies, so a frame is drawn where it is presented from — no copy. BGRA8888
/// premultiplied is wl_shm's ARGB8888 on a little-endian machine.
///
/// <para>A node of a <see cref="BufferPool"/>, whose list is its state. The
/// pool gives it its size; <see cref="Make"/> gives it a memfd of its own,
/// shared as a one-buffer wl_shm_pool, so a buffer retired by a resize frees
/// its memory on its own release without moving any other.</para>
/// </summary>
internal unsafe struct ShmBuffer : IDllNode<ShmBuffer>
{
    public int Next, Prev;

    public int Width, Height;

    /// <summary>Null and 0 until <see cref="Make"/>, and again after <see cref="Destroy"/>.</summary>
    public WlBuffer Wl;
    public nint Map;

    public static ref int NextOf(ref ShmBuffer node) => ref node.Next;
    public static ref int PrevOf(ref ShmBuffer node) => ref node.Prev;

    public readonly nuint Size => (nuint)Width * (nuint)Height * 4;

    public readonly RasterPixels Pixels => new(Map, Width, Height, Width * 4);

    /// <summary>
    /// Makes node <paramref name="buffer"/> of <paramref name="pool"/>, at the
    /// size the pool gave it. Its release names it by its pool and index
    /// (<see cref="ListenerData"/>). Throws when the OS refuses the memory: a
    /// failure at the process's boundary.
    /// </summary>
    public static void Make(BufferPool* pool, int buffer, WlShm shm)
    {
        ref var node = ref ((Span<ShmBuffer>)pool->Nodes)[buffer];
        int stride = node.Width * 4;
        nuint size = node.Size;

        int fd = Libc.memfd_create("bibui-wl-shm\0"u8, Libc.MFD_CLOEXEC);
        if (fd < 0) throw new InvalidOperationException($"memfd_create failed: errno {Libc.Errno}");
        nint map = 0;
        try
        {
            if (Libc.ftruncate(fd, (long)size) != 0) throw new InvalidOperationException($"ftruncate failed: errno {Libc.Errno}");
            map = Libc.mmap(0, size, Libc.PROT_READ | Libc.PROT_WRITE, Libc.MAP_SHARED, fd, 0);
            if (map == Libc.MAP_FAILED) { map = 0; throw new InvalidOperationException($"mmap failed: errno {Libc.Errno}"); }

            // libwayland dups the fd while marshalling create_pool, so ours closes below.
            var shmPool = shm.CreatePool(fd, (int)size);
            var wl = shmPool.CreateBuffer(0, node.Width, node.Height, stride, WlShm.Format.Argb8888);
            shmPool.Destroy(); // the buffer keeps the memory; the pool object is done
            wl.AddListener(ReleaseListener, &pool->Listeners[buffer]);
            node.Wl = wl;
            node.Map = map;
        }
        catch
        {
            if (map != 0) Libc.munmap(map, size);
            throw;
        }
        finally
        {
            Libc.close(fd);
        }
    }

    public static void Destroy(ref ShmBuffer buffer)
    {
        if (!buffer.Wl.IsNull) buffer.Wl.Destroy();
        if (buffer.Map != 0) Libc.munmap(buffer.Map, buffer.Size);
        buffer.Wl = default;
        buffer.Map = 0;
    }

    public static void DestroyDead(ref BufferPool pool)
    {
        Span<ShmBuffer> nodes = pool.Nodes;
        for (int dead; (dead = Sll.Pop(nodes, ref pool.Dead)) != 0;)
        {
            Destroy(ref nodes[dead]);
            Sll.Push(nodes, ref pool.Unused, dead);
        }
    }

    // A retired buffer dies on its release, at once: the compositor has just
    // said it no longer reads it.

    private static readonly WlBuffer.Listener* ReleaseListener = WlBuffer.Listener.Create(new() { Release = &OnRelease });

    [UnmanagedCallersOnly]
    private static void OnRelease(void* data, WlBuffer wl)
    {
        // Only a made buffer has a listener, and only its pool's Acquire hands one out to make.
        ref var pool = ref *ListenerData.StoreOf<BufferPool>(data);
        BufferPool.Release(ref pool, ListenerData.IndexOf(data));
        DestroyDead(ref pool);
    }
}

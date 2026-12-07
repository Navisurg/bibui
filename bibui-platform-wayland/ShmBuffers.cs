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
internal sealed unsafe class ShmBuffer : IDllClassNode<ShmBuffer>
{
    public ShmBuffer? Next { get; set; }
    public ShmBuffer? Prev { get; set; }

    public int Width, Height;

    /// <summary>Null and 0 until <see cref="Make"/>, and again after <see cref="Destroy"/>.</summary>
    public WlBuffer Wl;
    public nint Map;

    /// <summary>The pool whose node it is, set when the pool hands it out: where its release goes.</summary>
    public BufferPool Pool = null!;

    // The listener's data, so a release names its node. Freed with the pool (FreeNodes).
    private GCHandle _self;

    public nuint Size => (nuint)Width * (nuint)Height * 4;

    public RasterPixels Pixels => new(Map, Width, Height, Width * 4);

    /// <summary>Throws when the OS refuses the memory: a failure at the process's boundary.</summary>
    public static void Make(ShmBuffer buffer, WlShm shm)
    {
        int stride = buffer.Width * 4;
        nuint size = buffer.Size;

        int fd = Libc.memfd_create("bibui-wl-shm\0"u8, Libc.MFD_CLOEXEC);
        if (fd < 0) throw new InvalidOperationException($"memfd_create failed: errno {Libc.Errno}");
        nint map = 0;
        try
        {
            if (Libc.ftruncate(fd, (long)size) != 0) throw new InvalidOperationException($"ftruncate failed: errno {Libc.Errno}");
            map = Libc.mmap(0, size, Libc.PROT_READ | Libc.PROT_WRITE, Libc.MAP_SHARED, fd, 0);
            if (map == Libc.MAP_FAILED) { map = 0; throw new InvalidOperationException($"mmap failed: errno {Libc.Errno}"); }

            // libwayland dups the fd while marshalling create_pool, so ours closes below.
            var pool = shm.CreatePool(fd, (int)size);
            var wl = pool.CreateBuffer(0, buffer.Width, buffer.Height, stride, WlShm.Format.Argb8888);
            pool.Destroy(); // the buffer keeps the memory; the pool object is done
            if (!buffer._self.IsAllocated) buffer._self = GCHandle.Alloc(buffer);
            wl.AddListener(ReleaseListener, (void*)GCHandle.ToIntPtr(buffer._self));
            buffer.Wl = wl;
            buffer.Map = map;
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

    public static void Destroy(ShmBuffer buffer)
    {
        if (!buffer.Wl.IsNull) buffer.Wl.Destroy();
        if (buffer.Map != 0) Libc.munmap(buffer.Map, buffer.Size);
        buffer.Wl = default;
        buffer.Map = 0;
    }

    public static void DestroyDead(BufferPool pool)
    {
        while (Sll.Pop(ref pool.Dead) is { } dead)
        {
            Destroy(dead);
            Sll.Push(ref pool.Unused, dead);
        }
    }

    /// <summary>The pool is going. After <see cref="BufferPool.Clear"/> and <see cref="DestroyDead"/>: every node is unused.</summary>
    public static void FreeNodes(BufferPool pool)
    {
        foreach (var node in Sll.Each(pool.Unused))
            if (node._self.IsAllocated) node._self.Free();
        pool.Unused = null;
    }

    // A retired buffer dies on its release, at once: the compositor has just
    // said it no longer reads it.

    private static readonly WlBuffer.Listener* ReleaseListener = WlBuffer.Listener.Create(new() { Release = &OnRelease });

    [UnmanagedCallersOnly]
    private static void OnRelease(void* data, WlBuffer wl)
    {
        // Only a made buffer has a listener, and only the pool's Acquire hands one out to make.
        var buffer = (ShmBuffer)GCHandle.FromIntPtr((nint)data).Target!;
        BufferPool.Release(buffer.Pool, buffer);
        DestroyDead(buffer.Pool);
    }
}

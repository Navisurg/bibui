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
/// <para>A node of a <see cref="BufferPool"/>: which of the pool's lists it is
/// on is its state (free, busy, dead, unused). The pool gives it its size;
/// <see cref="Make"/> gives it memory and a protocol object, a memfd of its own
/// shared with the compositor as a one-buffer wl_shm_pool, so a buffer retired
/// by a resize frees its memory on its own release without moving any other;
/// <see cref="Destroy"/> takes both away again, and the node is reused.</para>
/// </summary>
internal sealed unsafe class ShmBuffer : IDllClassNode<ShmBuffer>
{
    public ShmBuffer? Next { get; set; }
    public ShmBuffer? Prev { get; set; }

    /// <summary>The size the pool handed it out at.</summary>
    public int Width, Height;

    /// <summary>The protocol object and the mapped memory: null and 0 until <see cref="Make"/>, and again after <see cref="Destroy"/>.</summary>
    public WlBuffer Wl;
    public nint Map;

    /// <summary>The pool whose lists it is on: where its release goes.</summary>
    public BufferPool? Pool;

    // This node, as the data of its wl_buffer's listener, so a release names
    // its node without a search. Made the first time the node is made, freed
    // with the pool (FreeNodes).
    private GCHandle _self;

    public nuint Size => (nuint)Width * (nuint)Height * 4;

    /// <summary>The mapped memory, as a renderer draws into it.</summary>
    public RasterPixels Pixels => new(Map, Width, Height, Width * 4);

    /// <summary>
    /// Gives <paramref name="buffer"/> memory of its size on <paramref name="shm"/>
    /// and a wl_buffer whose release returns it to its pool. Throws when the OS
    /// refuses the memory: a failure at the process's boundary.
    /// </summary>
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

    /// <summary>Destroys the protocol object and unmaps the memory; the node keeps nothing. Nothing for a node never made.</summary>
    public static void Destroy(ShmBuffer buffer)
    {
        if (!buffer.Wl.IsNull) buffer.Wl.Destroy();
        if (buffer.Map != 0) Libc.munmap(buffer.Map, buffer.Size);
        buffer.Wl = default;
        buffer.Map = 0;
    }

    /// <summary>Destroys every buffer on <paramref name="pool"/>'s dead list, and keeps its node for reuse.</summary>
    public static void DestroyDead(BufferPool pool)
    {
        while (Sll.Pop(ref pool.Dead) is { } dead)
        {
            Destroy(dead);
            Sll.Push(ref pool.Unused, dead);
        }
    }

    /// <summary>
    /// The pool is going: frees what its nodes hold of their own. Call after
    /// <see cref="BufferPool.Clear"/> and <see cref="DestroyDead"/>, when every
    /// node is unused.
    /// </summary>
    public static void FreeNodes(BufferPool pool)
    {
        foreach (var node in Sll.Each(pool.Unused))
            if (node._self.IsAllocated) node._self.Free();
        pool.Unused = null;
    }

    // ── The release listener ─────────────────────────────────────────────────
    // On the loop thread, inside dispatch. A release moves the buffer back to
    // free, or to dead when it is of an old size, which is destroyed at once:
    // destroying a buffer the compositor may still read is undefined, and it
    // has just said it no longer does.

    private static readonly WlBuffer.Listener* ReleaseListener = WlBuffer.Listener.Create(new() { Release = &OnRelease });

    [UnmanagedCallersOnly]
    private static void OnRelease(void* data, WlBuffer wl)
    {
        var buffer = (ShmBuffer)GCHandle.FromIntPtr((nint)data).Target!;
        if (buffer.Pool is not { } pool) return;
        BufferPool.Release(pool, buffer);
        DestroyDead(pool);
    }
}

using System.Runtime.InteropServices;
using Bibui.Platform.Wayland.Protocol;
using Bibui.Core.Draw;

namespace Bibui.Platform.Wayland;

/// <summary>
/// wl_shm buffers: shared memory the compositor reads, drawn into where it
/// lies, so a frame is drawn where it is presented from — no copy. BGRA8888
/// premultiplied is wl_shm's ARGB8888 on a little-endian machine. Each is a
/// <see cref="WaylandUserData"/> node of a <see cref="BufferPool"/> with a
/// memfd of its own, shared as a one-buffer wl_shm_pool, so a buffer retired
/// by a resize frees its memory without moving any other.
/// </summary>
internal static unsafe class ShmBuffer
{
    public static nuint Size(in WaylandUserData buffer) => (nuint)buffer.Width * (nuint)buffer.Height * 4;

    public static RasterPixels Pixels(in WaylandUserData buffer) => new(buffer.Map, buffer.Width, buffer.Height, buffer.Width * 4);

    /// <summary>
    /// Makes node <paramref name="buffer"/> a wl_shm buffer of its size; its
    /// release is written into it. Throws when the OS refuses the memory: a
    /// failure at the process's boundary.
    /// </summary>
    public static void Make(NodeArena<WaylandUserData> nodes, int buffer, WlShm shm)
    {
        ref var node = ref nodes.Nodes[buffer];
        int stride = node.Width * 4;
        nuint size = Size(node);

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
            wl.AddListener(ReleaseListener, nodes.At(buffer));
            node.Kind = UserDataKind.Buffer;
            node.Proxy = wl.Handle;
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

    public static void Destroy(ref WaylandUserData buffer)
    {
        if (buffer.Proxy != 0) new WlBuffer(buffer.Proxy).Destroy();
        if (buffer.Map != 0) Libc.munmap(buffer.Map, Size(buffer));
        buffer.Proxy = 0;
        buffer.Map = 0;
    }

    private static readonly WlBuffer.Listener* ReleaseListener = WlBuffer.Listener.Create(new() { Release = &OnRelease });

    // What happened, into its own node: the loop sees the buffer is no longer busy.
    [UnmanagedCallersOnly]
    private static void OnRelease(void* data, WlBuffer wl) => ((WaylandUserData*)data)->ReleasedGen++;
}

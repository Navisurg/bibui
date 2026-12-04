using Bibui.Platform.Wayland.Protocol;
using Bibui.Core.Draw;

namespace Bibui.Platform.Wayland;

/// <summary>
/// One wl_shm buffer: shared memory the compositor reads, drawn into where it
/// lies, so a frame is drawn where it is presented from — no copy. BGRA8888
/// premultiplied is wl_shm's ARGB8888 on a little-endian machine.
///
/// <para>Made by <see cref="FromShm"/>, a memfd per buffer, mapped, shared with
/// the compositor as a one-buffer wl_shm_pool. One pool per buffer rather than
/// one shared pool, so a buffer retired by a resize frees its memory on its own
/// release without moving any other. <see cref="BufferPool"/> says when one is
/// made and when one is destroyed; the window does both.</para>
/// </summary>
internal struct ShmBuffer
{
    public WlBuffer Wl;
    public nint Map;
    public nuint Size;
    public int Width, Height;

    /// <summary>The mapped memory, as a renderer draws into it.</summary>
    public readonly RasterPixels Pixels => new(Map, Width, Height, Width * 4);

    /// <summary>
    /// A buffer of <paramref name="width"/> × <paramref name="height"/> on
    /// <paramref name="shm"/>, listened on with <paramref name="listener"/>.
    /// Throws when the OS refuses the memory: a failure at the process's boundary.
    /// </summary>
    public static unsafe ShmBuffer FromShm(WlShm shm, int width, int height, WlBuffer.Listener* listener, void* data)
    {
        int stride = width * 4;
        nuint size = (nuint)stride * (nuint)height;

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
            var wl = pool.CreateBuffer(0, width, height, stride, WlShm.Format.Argb8888);
            pool.Destroy(); // the buffer keeps the memory; the pool object is done
            wl.AddListener(listener, data);

            return new ShmBuffer { Wl = wl, Map = map, Size = size, Width = width, Height = height };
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

    /// <summary>Destroys the protocol object and unmaps the memory.</summary>
    public static void Destroy(in ShmBuffer buffer)
    {
        buffer.Wl.Destroy();
        Libc.munmap(buffer.Map, buffer.Size);
    }
}

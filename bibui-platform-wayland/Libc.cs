using System.Runtime.InteropServices;

namespace Bibui.Platform.Wayland;

/// <summary>
/// The libc calls a wl_shm buffer and a wakeable event loop need. Blittable,
/// no SetLastError (runtime marshalling is disabled in this assembly): errno is
/// read with <see cref="Marshal.GetLastSystemError"/> straight after a failure.
/// A call that takes memory takes it as a span (<c>LibraryImport</c> makes the
/// pointer); the rest pass a value or a pointer to the caller's stack.
/// </summary>
internal static unsafe partial class Libc
{
    private const string C = "libc";

    [LibraryImport(C)] public static partial int memfd_create(ReadOnlySpan<byte> name, uint flags);
    [DllImport(C, ExactSpelling = true)] public static extern int ftruncate(int fd, long length);
    [DllImport(C, ExactSpelling = true)] public static extern nint mmap(nint addr, nuint length, int prot, int flags, int fd, long offset);
    [DllImport(C, ExactSpelling = true)] public static extern int munmap(nint addr, nuint length);
    [DllImport(C, ExactSpelling = true)] public static extern int close(int fd);
    [DllImport(C, ExactSpelling = true)] public static extern int poll(PollFd* fds, nuint nfds, int timeout);
    [DllImport(C, ExactSpelling = true)] public static extern int eventfd(uint initval, int flags);
    [DllImport(C, ExactSpelling = true)] public static extern nint read(int fd, void* buf, nuint count);
    [DllImport(C, ExactSpelling = true)] public static extern nint write(int fd, void* buf, nuint count);
    [LibraryImport(C, EntryPoint = "write")] public static partial nint WriteFrom(int fd, ReadOnlySpan<byte> buf, nuint count);

    public const uint MFD_CLOEXEC = 1;
    public const int PROT_READ = 1, PROT_WRITE = 2, MAP_SHARED = 1, MAP_PRIVATE = 2, MAP_ANONYMOUS = 0x20;
    public static readonly nint MAP_FAILED = -1;
    public const short POLLIN = 1, POLLOUT = 4, POLLERR = 8, POLLHUP = 0x10;
    public const int EFD_CLOEXEC = 0x80000, EFD_NONBLOCK = 0x800;
    public const int EINTR = 4, EAGAIN = 11;

    [StructLayout(LayoutKind.Sequential)]
    public struct PollFd { public int Fd; public short Events; public short Revents; }

    public static int Errno => Marshal.GetLastSystemError();
}

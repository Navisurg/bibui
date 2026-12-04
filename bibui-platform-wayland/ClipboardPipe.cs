using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Bibui.Stdlib;

namespace Bibui.Platform.Wayland;

/// <summary>How a <see cref="PipeRead"/> stands after <see cref="ClipboardPipe.Read"/>.</summary>
internal enum PipeStatus
{
    /// <summary>Nothing arrived within a slice: the caller does its waiting work and reads again.</summary>
    Waiting,

    /// <summary>End of file: every byte is in <see cref="ClipboardPipe.Bytes"/>.</summary>
    Done,

    /// <summary>Timed out, grew past its limit, or the read failed.</summary>
    Failed,
}

/// <summary>
/// A read of a pipe to end of file, a slice of waiting at a time, into memory
/// pushed on an arena. Made by <see cref="ClipboardPipe.BeginRead"/>; the
/// bytes it has read are contiguous on the arena from where it began, and live
/// until the arena is popped back past them.
/// </summary>
internal struct PipeRead
{
    public int Fd;
    public long Deadline;   // Stopwatch timestamp
    public int MaxBytes;
    public int SliceMs;
    public nint Start;      // the first byte's address on the arena, 0 before any
    public int Length;
}

/// <summary>
/// The two ends of a clipboard transfer, on plain fds: reading what another
/// client sends through a pipe we created (paste), and writing our text into
/// the fd a reader handed the compositor (copy). Neither blocks without a
/// bound: a reader that never reads, or a source that never writes, costs a
/// timeout, never the loop.
///
/// <para>A read is a step function (<see cref="Read"/>) the caller loops on,
/// doing its own waiting work (the window dispatches its display) between
/// steps, rather than a callback handed down.</para>
///
/// <para>Its P/Invokes live here rather than in <see cref="Libc"/>, so the
/// clipboard's edits stay in its own files.</para>
/// </summary>
internal static unsafe partial class ClipboardPipe
{
    private const string C = "libc";

    [DllImport(C, ExactSpelling = true)] private static extern int pipe2(int* fds, int flags);
    // fcntl is variadic in C; with int arguments only, the fixed-argument call
    // is what it receives on every Linux ABI .NET runs on.
    [DllImport(C, ExactSpelling = true)] private static extern int fcntl(int fd, int cmd, int arg);
    [LibraryImport(C, EntryPoint = "read")] private static partial nint ReadInto(int fd, Span<byte> buf, nuint count);
    [LibraryImport(C, EntryPoint = "write")] private static partial nint WriteFrom(int fd, ReadOnlySpan<byte> buf, nuint count);

    private const int O_CLOEXEC = 0x80000, O_NONBLOCK = 0x800;
    private const int F_GETFL = 3, F_SETFL = 4;
    private const short POLLERR = 8, POLLHUP = 0x10;
    public const int EPIPE = 32;

    /// <summary>The most a paste reads before giving up on it: 64 MiB.</summary>
    public const int DefaultMaxBytes = 64 << 20;

    // How much a read pushes on the arena at a time.
    private const int Chunk = 16 * 1024;

    /// <summary>
    /// A close-on-exec pipe, both ends blocking. The write end goes to another
    /// client, which may well write to it naively; ours is only ever read after
    /// poll says so.
    /// </summary>
    public static bool TryCreate(out int readFd, out int writeFd)
    {
        int* fds = stackalloc int[2];
        if (pipe2(fds, O_CLOEXEC) != 0)
        {
            readFd = writeFd = -1;
            return false;
        }
        readFd = fds[0];
        writeFd = fds[1];
        return true;
    }

    public static bool SetNonBlocking(int fd)
    {
        int flags = fcntl(fd, F_GETFL, 0);
        return flags >= 0 && fcntl(fd, F_SETFL, flags | O_NONBLOCK) == 0;
    }

    public static void Close(int fd)
    {
        if (fd >= 0) Libc.close(fd);
    }

    /// <summary>
    /// A read of <paramref name="fd"/> to end of file, which fails when it
    /// takes longer than <paramref name="timeout"/> in all or grows past
    /// <paramref name="maxBytes"/>. Each <see cref="Read"/> waits at most
    /// <paramref name="sliceMs"/>. The read does not close <paramref name="fd"/>.
    /// </summary>
    public static PipeRead BeginRead(int fd, TimeSpan timeout, int maxBytes = DefaultMaxBytes, int sliceMs = 10) => new()
    {
        Fd = fd,
        Deadline = Stopwatch.GetTimestamp() + (long)(timeout.TotalSeconds * Stopwatch.Frequency),
        MaxBytes = maxBytes,
        SliceMs = sliceMs,
    };

    /// <summary>
    /// Reads what has arrived onto <paramref name="arena"/>, after the bytes
    /// read before: <see cref="PipeStatus.Done"/> at end of file,
    /// <see cref="PipeStatus.Waiting"/> when a slice passed with nothing to
    /// read, <see cref="PipeStatus.Failed"/> on timeout, past the limit, or on
    /// an error. Nothing else may be left pushed on <paramref name="arena"/>
    /// between two reads of one <see cref="PipeRead"/>: its bytes stay
    /// contiguous.
    /// </summary>
    public static PipeStatus Read(ref PipeRead read, Arena arena)
    {
        while (true)
        {
            long left = (read.Deadline - Stopwatch.GetTimestamp()) * 1000 / Stopwatch.Frequency;
            if (left <= 0) return PipeStatus.Failed;

            var pfd = new Libc.PollFd { Fd = read.Fd, Events = Libc.POLLIN };
            int n = Libc.poll(&pfd, 1, (int)Math.Min(left, read.SliceMs));
            if (n < 0)
            {
                if (Libc.Errno == Libc.EINTR) continue;
                return PipeStatus.Failed;
            }
            if (n == 0 || (pfd.Revents & (Libc.POLLIN | POLLHUP | POLLERR)) == 0) return PipeStatus.Waiting;

            // Readable: a pipe's read returns what is there without blocking.
            // Room for the next chunk goes on the arena right after what was
            // read; what the read does not fill is popped again. At the limit,
            // one byte more is read onto the stack, to tell end of file from too much.
            int room = Math.Min(Chunk, read.MaxBytes - read.Length);
            byte probe;
            nuint pos = arena.Pos;
            Span<byte> into = room > 0 ? arena.Push<byte>(room) : new Span<byte>(&probe, 1);
            if (read.Length == 0 && room > 0) read.Start = (nint)Unsafe.AsPointer(ref MemoryMarshal.GetReference(into));
            Debug.Assert(room == 0 || read.Start + read.Length == (nint)Unsafe.AsPointer(ref MemoryMarshal.GetReference(into)),
                         "a pipe read's bytes are contiguous on its arena");
            nint got = ReadInto(read.Fd, into, (nuint)into.Length);
            if (room > 0) arena.PopTo(pos + (nuint)Math.Max(got, 0));
            if (got < 0)
            {
                int errno = Libc.Errno;
                if (errno is Libc.EINTR or Libc.EAGAIN) continue;
                return PipeStatus.Failed;
            }
            if (got == 0) return PipeStatus.Done; // end of file: the source closed its end
            if (room == 0) return PipeStatus.Failed;
            read.Length += (int)got;
        }
    }

    /// <summary>What <paramref name="read"/> has read, on the arena it read onto.</summary>
    public static ReadOnlySpan<byte> Bytes(in PipeRead read) =>
        read.Length == 0 ? default : new ReadOnlySpan<byte>((void*)read.Start, read.Length);

    /// <summary>
    /// Writes all of <paramref name="data"/> to <paramref name="fd"/>, which is
    /// made non-blocking. Gives up (false) when the reader has gone (EPIPE) or
    /// has taken nothing for <paramref name="stall"/>. Does not close
    /// <paramref name="fd"/>.
    /// </summary>
    public static bool WriteAll(int fd, ReadOnlySpan<byte> data, TimeSpan stall)
    {
        if (!SetNonBlocking(fd)) return false;
        int stallMs = (int)Math.Clamp(stall.TotalMilliseconds, 0, int.MaxValue);
        int off = 0;
        while (off < data.Length)
        {
            nint wrote = WriteFrom(fd, data[off..], (nuint)(data.Length - off));
            if (wrote > 0)
            {
                off += (int)wrote;
                continue;
            }
            int errno = Libc.Errno;
            if (wrote < 0 && errno == Libc.EINTR) continue;
            if (wrote < 0 && errno != Libc.EAGAIN) return false; // EPIPE: the reader closed its end

            // Full: wait until the reader takes some, or until it has stalled too long.
            var pfd = new Libc.PollFd { Fd = fd, Events = Libc.POLLOUT };
            int n = Libc.poll(&pfd, 1, stallMs);
            if (n < 0 && Libc.Errno == Libc.EINTR) continue;
            if (n <= 0) return false;
            if ((pfd.Revents & (POLLERR | POLLHUP)) != 0 && (pfd.Revents & Libc.POLLOUT) == 0) return false;
        }
        return true;
    }
}

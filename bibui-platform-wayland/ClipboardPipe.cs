using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Bibui.Stdlib;

namespace Bibui.Platform.Wayland;

/// <summary>How a <see cref="PipeRead"/> stands after <see cref="ClipboardPipe.Read"/>.</summary>
internal enum PipeStatus
{
    /// <summary>Nothing arrived within a slice: the caller does its waiting work and reads again.</summary>
    Waiting,

    /// <summary>End of file: every byte is in the read's chunks (<see cref="ClipboardPipe.TextFrom"/>).</summary>
    Done,

    /// <summary>Timed out, grew past its limit, or the read failed.</summary>
    Failed,
}

/// <summary>
/// Bytes a <see cref="PipeRead"/> has read, a chunk at a time: a node on the
/// arena, linked to the next by its slice (empty: none).
/// </summary>
internal struct PipeChunk
{
    public ArenaSlice<byte> Bytes;
    public int Used;
    public ArenaSlice<PipeChunk> Next;
}

/// <summary>
/// A read of a pipe to end of file, a slice of waiting at a time, into chunks
/// pushed on an arena: the bytes are the list from <see cref="First"/> to
/// <see cref="Last"/>, and live until the arena is popped back past them. Made
/// by <see cref="ClipboardPipe.BeginRead"/>.
///
/// <para>Chunks, not one run of bytes: <c>bibui-stdlib</c>'s arena has no way
/// to grow its last push, and pushing a larger copy each time it fills would
/// take up to twice the room, so a 64 MiB paste would not fit the scratch
/// arena.</para>
/// </summary>
internal struct PipeRead
{
    public int Fd;
    public long Deadline;   // Stopwatch timestamp
    public int MaxBytes;
    public int SliceMs;
    public ArenaSlice<PipeChunk> First, Last;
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

    // The bytes in a chunk.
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
    /// Reads what has arrived into <paramref name="read"/>'s last chunk, or a
    /// new one pushed on <paramref name="arena"/>: <see cref="PipeStatus.Done"/>
    /// at end of file, <see cref="PipeStatus.Waiting"/> when a slice passed with
    /// nothing to read, <see cref="PipeStatus.Failed"/> on timeout, past the
    /// limit, or on an error.
    /// </summary>
    public static PipeStatus Read(ref PipeRead read, Arena arena)
    {
        Span<byte> probe = stackalloc byte[1];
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
            // At the limit, one byte more is read onto the stack, to tell end
            // of file from too much.
            Span<byte> into = probe;
            if (read.Length < read.MaxBytes)
            {
                if (read.Last.Count == 0 || arena.Span(read.Last)[0].Used == Chunk) PushChunk(ref read, arena);
                ref var last = ref arena.Span(read.Last)[0];
                into = arena.Span(last.Bytes)[last.Used..];
                if (into.Length > read.MaxBytes - read.Length) into = into[..(read.MaxBytes - read.Length)];
            }
            nint got = ReadInto(read.Fd, into, (nuint)into.Length);
            if (got < 0)
            {
                int errno = Libc.Errno;
                if (errno is Libc.EINTR or Libc.EAGAIN) continue;
                return PipeStatus.Failed;
            }
            if (got == 0) return PipeStatus.Done; // end of file: the source closed its end
            if (read.Length == read.MaxBytes) return PipeStatus.Failed;
            arena.Span(read.Last)[0].Used += (int)got;
            read.Length += (int)got;
        }
    }

    private static void PushChunk(ref PipeRead read, Arena arena)
    {
        var node = arena.PushSlice<PipeChunk>(1);
        arena.Span(node)[0].Bytes = arena.PushSlice<byte>(Chunk);
        if (read.Last.Count == 0) read.First = node;
        else arena.Span(read.Last)[0].Next = node;
        read.Last = node;
    }

    /// <summary>
    /// The UTF-8 text <paramref name="read"/> has read onto <paramref name="arena"/>,
    /// decoded across its chunks as one run of bytes would be.
    /// </summary>
    public static string TextFrom(in PipeRead read, Arena arena)
    {
        var decoder = Encoding.UTF8.GetDecoder();
        int chars = 0;
        for (var c = read.First; c.Count != 0; c = arena.Span(c)[0].Next)
        {
            ref var chunk = ref arena.Span(c)[0];
            chars += decoder.GetCharCount(arena.Span(chunk.Bytes)[..chunk.Used], flush: chunk.Next.Count == 0);
        }
        decoder.Reset();
        return string.Create(chars, (read.First, arena, decoder), static (text, s) =>
        {
            for (var c = s.First; c.Count != 0; c = s.arena.Span(c)[0].Next)
            {
                ref var chunk = ref s.arena.Span(c)[0];
                int n = s.decoder.GetChars(s.arena.Span(chunk.Bytes)[..chunk.Used], text, flush: chunk.Next.Count == 0);
                text = text[n..];
            }
        });
    }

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

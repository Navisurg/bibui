using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Bibui.Stdlib;

namespace Bibui.Platform.Wayland;

/// <summary>What the window's loop hands the worker. The zero value is nothing.</summary>
internal enum WorkKind
{
    None,

    /// <summary><see cref="Work.Text"/> is the copied text now: what a send queued after it writes.</summary>
    Text,

    /// <summary>Write the text current when it was queued into <see cref="Work.Fd"/>.</summary>
    Send,
}

/// <summary>One piece of work, handed over through <see cref="WorkerState.Queue"/>.</summary>
internal struct Work
{
    public WorkKind Kind;

    /// <summary>
    /// Text: the copied text's UTF-8, everything pushed on this arena (default:
    /// we hold none). The worker's from here on: it releases the arena when a
    /// newer text has replaced it and no send in flight writes it.
    /// </summary>
    public Arena Text;

    /// <summary>Send: the reader's fd, the worker's from here on to close.</summary>
    public int Fd;
}

/// <summary>
/// A send in flight: a reader's fd, how much of its text is written, and
/// until when the reader may take nothing before the send gives up. A node on
/// the worker's own <see cref="NodeArena{T}"/>, on the in-flight list from its
/// <c>send</c> to its last byte or its failure, then freed for reuse.
/// </summary>
internal struct Send : IDllNode<Send>
{
    public int Next, Prev;
    public int Fd;
    public int Written;
    public long Deadline; // a Stopwatch timestamp; pushed on by each write that takes some
    public Arena Text;    // the text it writes: kept by the worker until no send writes it

    public static ref int NextOf(ref Send node) => ref node.Next;
    public static ref int PrevOf(ref Send node) => ref node.Prev;
}

/// <summary>How a send stands after <see cref="WaylandWorker.Write"/>.</summary>
internal enum SendStatus
{
    /// <summary>The reader's pipe is full: wait until it takes some.</summary>
    Writing,

    /// <summary>Every byte is written.</summary>
    Done,

    /// <summary>The reader has gone (EPIPE), or the write failed.</summary>
    Failed,
}

[InlineArray(WaylandWorker.QueueLength)]
internal struct WorkQueue
{
    private Work _work;
}

/// <summary>The worker's data, beside its sends: one block on its arena.</summary>
internal struct WorkerState
{
    // ── The queue: single producer (the window's loop), single consumer (the worker) ──
    // The loop writes Queue[Written % QueueLength], then Written (Volatile.Write);
    // the worker reads a slot only below Written (Volatile.Read), then writes
    // Taken (Volatile.Write); the loop writes a slot only above Taken − QueueLength.
    // So each slot has one writer at a time, and a side that sees the other's
    // counter sees the slots it covers.

    /// <summary>The loop's: how many pieces of work it has handed over.</summary>
    public int Written;

    /// <summary>The worker's: how many it has taken.</summary>
    public int Taken;

    public WorkQueue Queue;

    // ── The worker's alone ──

    /// <summary>The text a send taken now writes; default: none.</summary>
    public Arena Current;

    public int InFlightFirst, InFlightLast;
}

/// <summary>
/// The Wayland platform's worker: one thread, made with the window and stopped
/// with it, for the OS work that must not block the window's loop. Today that
/// is answering <c>wl_data_source.send</c>: writing our copied text to
/// another client that pastes it.
///
/// <para>The loop hands work over as data (<see cref="Push"/>): the copied
/// text when it changes, and each send's fd. The worker waits on every send in
/// flight with one <c>poll</c>, and writes to each, without blocking, when its
/// reader has room (<see cref="Tick"/>). A reader that never reads stalls only
/// its own send, for <see cref="SendStall"/>, never the worker or the
/// window.</para>
///
/// <para>Its memory is its own: the state and the queue are one block on its
/// arena, and the sends are nodes on a node arena of its own, which grows to
/// as many as are ever in flight at once and reuses them. The bytes a send writes are its copied text's, kept
/// once: the loop makes the text's arena when the person copies and hands it
/// over, reading it only until it hands over a newer one; the worker releases
/// it once it is replaced and no send in flight writes it. So a text outlives
/// a newer copy exactly as long as its sends do, and is never copied
/// again.</para>
/// </summary>
internal sealed unsafe class WaylandWorker
{
    /// <summary>
    /// Pieces of work handed over and not yet taken: the queue is a ring, so
    /// its length is fixed (a power of two). The worker takes them all
    /// whenever it wakes, so a few are ever waiting; when it is full, a send's
    /// fd is closed and a copy stays in-process.
    /// </summary>
    public const int QueueLength = 1024;

    /// <summary>How long a send waits for a reader that takes nothing.</summary>
    public static readonly TimeSpan SendStall = TimeSpan.FromSeconds(5);

    private static readonly long StallTicks = (long)(SendStall.TotalSeconds * Stopwatch.Frequency);

    // The worker's arena, holding State. Made by Make, released by Stop, on the loop's thread.
    private Arena _arena;

    public WorkerState* State;

    /// <summary>The sends: the worker's, made by Make and released by Stop.</summary>
    public NodeArena<Send> Sends = null!;

    // Wakes the worker's poll: written by Push (the loop) and Stop, drained by the worker.
    private int _wakeFd = -1;

    // Written by Stop (the loop), read by the worker after each tick.
    private volatile bool _stopping;

    private Thread? _thread;

    /// <summary>A worker with nothing to do, and no thread yet (<see cref="Start"/>). Throws when the OS gives no eventfd.</summary>
    public static WaylandWorker Make()
    {
        var w = new WaylandWorker { _arena = Arena.Create((nuint)sizeof(WorkerState) + 64) };
        w.State = (WorkerState*)Unsafe.AsPointer(ref MemoryMarshal.GetReference(w._arena.Push<WorkerState>(1)));
        w.Sends = new NodeArena<Send>(16 << 20); // 16 MiB of address space; a send is 32 bytes
        w._wakeFd = Libc.eventfd(0, Libc.EFD_CLOEXEC | Libc.EFD_NONBLOCK);
        if (w._wakeFd < 0)
        {
            w._arena.Release();
            w.Sends.Release();
            throw new InvalidOperationException($"eventfd failed: errno {Libc.Errno}");
        }
        return w;
    }

    /// <summary>Runs <see cref="Tick"/> on a thread of its own until <see cref="Stop"/>.</summary>
    public static void Start(WaylandWorker w)
    {
        w._thread = new Thread(Run) { IsBackground = true, Name = "bibui wayland worker" };
        w._thread.Start(w);
    }

    private static void Run(object? worker)
    {
        var w = (WaylandWorker)worker!;
        while (!w._stopping) Tick(w, -1);
    }

    /// <summary>
    /// Stops the thread, then ends what is left on the caller's thread: every
    /// send's fd is closed, every text released, and the worker's memory with
    /// them.
    /// </summary>
    public static void Stop(WaylandWorker w)
    {
        if (w.State == null) return;
        w._stopping = true;
        Wake(w);
        w._thread?.Join();
        w._thread = null;

        ref var s = ref *w.State;
        Take(ref s, w.Sends, Stopwatch.GetTimestamp());
        while (s.InFlightFirst != 0) End(ref s, w.Sends, s.InFlightFirst);
        s.Current.Release();
        Libc.close(w._wakeFd);
        w._wakeFd = -1;
        w._arena.Release();
        w.Sends.Release();
        w.State = null;
    }

    /// <summary>
    /// Hands <paramref name="work"/> to the worker. False when the queue is full,
    /// which a live worker drains whenever it wakes; the caller decides what a
    /// refused piece means (a send's fd is closed, a copy stays in-process).
    /// The loop's thread only.
    /// </summary>
    public static bool Push(WaylandWorker w, in Work work)
    {
        ref var s = ref *w.State;
        int written = s.Written;
        if (written - Volatile.Read(ref s.Taken) == QueueLength) return false;
        s.Queue[written & (QueueLength - 1)] = work;
        Volatile.Write(ref s.Written, written + 1);
        Wake(w);
        return true;
    }

    private static void Wake(WaylandWorker w)
    {
        ulong one = 1;
        Libc.write(w._wakeFd, &one, sizeof(ulong)); // EAGAIN when the counter is full: already awake
    }

    /// <summary>
    /// One round: takes what the loop handed over, waits until a reader has
    /// room, more work comes, a send's stall bound passes, or
    /// <paramref name="timeoutMs"/> (-1: no bound), then writes to every reader
    /// with room and gives up on every send that stalled. The worker's thread,
    /// or a test's.
    /// </summary>
    public static void Tick(WaylandWorker w, int timeoutMs)
    {
        ref var s = ref *w.State;

        // ── Take what the loop handed over ──
        Take(ref s, w.Sends, Stopwatch.GetTimestamp());
        Span<Send> sends = w.Sends.Nodes;

        // ── Wait: the wake fd, then each send in flight, in list order ──
        int count = 1;
        foreach (int _ in Sll.Each(sends, s.InFlightFirst)) count++;
        using var scratch = Scratch.Begin();
        var fds = scratch.Arena.Push<Libc.PollFd>(count);
        fds[0] = new Libc.PollFd { Fd = w._wakeFd, Events = Libc.POLLIN };
        count = 1;
        long due = long.MaxValue;
        foreach (int i in Sll.Each(sends, s.InFlightFirst))
        {
            fds[count++] = new Libc.PollFd { Fd = sends[i].Fd, Events = Libc.POLLOUT };
            due = Math.Min(due, sends[i].Deadline);
        }
        int wait = timeoutMs;
        if (due != long.MaxValue)
        {
            long untilDue = Math.Max(0, (due - Stopwatch.GetTimestamp()) * 1000 / Stopwatch.Frequency + 1);
            wait = (int)Math.Min(untilDue, wait < 0 ? int.MaxValue : wait);
        }
        int ready;
        fixed (Libc.PollFd* p = fds) ready = Libc.poll(p, (nuint)count, wait);
        if (ready > 0 && (fds[0].Revents & Libc.POLLIN) != 0)
        {
            ulong drained;
            Libc.read(w._wakeFd, &drained, sizeof(ulong));
        }

        // ── Write to each reader with room; give up on each that stalled ──
        long now = Stopwatch.GetTimestamp();
        int fd = 1;
        foreach (int i in Sll.Each(sends, s.InFlightFirst))
        {
            bool hasRoom = fds[fd++].Revents != 0 && ready > 0; // POLLERR or POLLHUP too: the write says EPIPE
            var status = hasRoom ? Write(ref sends[i], now) : SendStatus.Writing;
            if (status == SendStatus.Writing && now >= sends[i].Deadline) status = SendStatus.Failed;
            if (status != SendStatus.Writing) End(ref s, w.Sends, i);
        }
    }

    /// <summary>
    /// Writes as much of <paramref name="send"/>'s text as its reader has room
    /// for, without blocking, from where it left off. Each write that takes
    /// some moves the stall bound on from <paramref name="now"/>.
    /// </summary>
    public static SendStatus Write(ref Send send, long now)
    {
        ReadOnlySpan<byte> text = send.Text.Span(send.Text.BytesSince(0));
        while (send.Written < text.Length)
        {
            nint wrote = Libc.WriteFrom(send.Fd, text[send.Written..], (nuint)(text.Length - send.Written));
            if (wrote > 0)
            {
                send.Written += (int)wrote;
                send.Deadline = now + StallTicks;
                continue;
            }
            int errno = Libc.Errno;
            if (wrote < 0 && errno == Libc.EINTR) continue;
            return wrote < 0 && errno == Libc.EAGAIN ? SendStatus.Writing : SendStatus.Failed;
        }
        return SendStatus.Done;
    }

    private static void Take(ref WorkerState s, NodeArena<Send> sends, long now)
    {
        for (int written = Volatile.Read(ref s.Written); s.Taken != written;)
        {
            var work = s.Queue[s.Taken & (QueueLength - 1)];
            Volatile.Write(ref s.Taken, s.Taken + 1);
            if (work.Kind == WorkKind.Text)
            {
                var replaced = s.Current;
                s.Current = work.Text;
                ReleaseUnlessWritten(ref s, sends.Nodes, replaced);
            }
            else if (work.Kind == WorkKind.Send)
            {
                // An fd that will not go non-blocking: the reader gets nothing.
                if (!ClipboardPipe.SetNonBlocking(work.Fd))
                {
                    Libc.close(work.Fd);
                    continue;
                }
                int send = sends.New();
                sends.Nodes[send] = new Send { Fd = work.Fd, Text = s.Current, Deadline = now + StallTicks };
                Dll.PushBack(sends.Nodes, ref s.InFlightFirst, ref s.InFlightLast, send);
            }
        }
    }

    // A send is over, written or not: its fd closes, its node is free, and its text goes if nothing needs it now.
    private static void End(ref WorkerState s, NodeArena<Send> sends, int send)
    {
        Libc.close(sends.Nodes[send].Fd);
        Dll.Remove(sends.Nodes, ref s.InFlightFirst, ref s.InFlightLast, send);
        var text = sends.Nodes[send].Text;
        sends.Delete(send);
        ReleaseUnlessWritten(ref s, sends.Nodes, text);
    }

    // A text is released when it is not the current one and no send in flight writes it: derived from the lists, not counted.
    private static void ReleaseUnlessWritten(ref WorkerState s, Span<Send> sends, Arena text)
    {
        if (text.Is(s.Current)) return;
        foreach (int i in Sll.Each(sends, s.InFlightFirst))
            if (sends[i].Text.Is(text)) return;
        text.Release();
    }
}

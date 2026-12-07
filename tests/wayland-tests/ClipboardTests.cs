using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Bibui.Platform.Wayland;
using Bibui.Platform.Wayland.Protocol;
using Bibui.Stdlib;

namespace Bibui.WaylandTests;

/// <summary>
/// The clipboard without the session's selection, on its data: offers to the
/// mime pasted, the clipboard's state to what a paste, copy, send or selection
/// change does, and bytes to text; the pipe reader, and the worker's sends,
/// on real pipes. One live probe binds wl_data_device_manager and a seat,
/// makes the data device and tears it down; it sets no selection and reads
/// none.
/// </summary>
internal static unsafe class ClipboardTests
{
    [DllImport("libc")] private static extern nint write(int fd, byte* buf, nuint count);
    [DllImport("libc")] private static extern nint read(int fd, byte* buf, nuint count);

    private static void Write(int fd, string s)
    {
        var b = Encoding.UTF8.GetBytes(s);
        fixed (byte* p = b) Assert.Eq((nint)b.Length, write(fd, p, (nuint)b.Length), "write");
    }

    private static (int r, int w) Pipe()
    {
        Assert.True(ClipboardPipe.TryCreate(out int r, out int w), "pipe2");
        return (r, w);
    }

    private static SelectionOffers* Offers() => SelectionOffers.Push(TestNodes.Arena);

    private static ref SelectionOffer Node(SelectionOffers* o, int offer) => ref ((Span<SelectionOffer>)o->Nodes)[offer];

    private static void Mime(SelectionOffers* o, int offer, string mime) => SelectionOffers.MimeOffered(ref Node(o, offer), Encoding.UTF8.GetBytes(mime));

    /// <summary>An offer listing <paramref name="mimes"/>, as the compositor introduces one.</summary>
    private static int Offer(SelectionOffers* o, nint handle, params string[] mimes)
    {
        int offer = SelectionOffers.Introduced(ref *o, handle);
        foreach (var m in mimes) Mime(o, offer, m);
        return offer;
    }

    /// <summary>The selection's best text mime; empty when it offers no text, or there is none.</summary>
    private static string PasteMime(SelectionOffers* o) => Encoding.UTF8.GetString(SelectionOffer.PasteMime(ref Node(o, o->Current)));

    private static SelectionOffer Selection(SelectionOffers* o) => Node(o, o->Current);

    /// <summary>A copied text on an arena of its own, as a copy makes it.</summary>
    private static Arena Text(string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        var arena = Arena.Create((nuint)bytes.Length);
        bytes.CopyTo(arena.Push<byte>(bytes.Length));
        return arena;
    }

    private static OwnSelection Own(string text, nint source) => new() { Text = Text(text), Source = source };

    private static string Describe(Paste p) => p.Kind == PasteKind.Receive ? $"receive {p.Offer:x} {p.Mime}" : p.Kind.ToString();

    /// <summary>The handles of the offers that died, in order, taken off the dead list.</summary>
    private static string Dead(SelectionOffers* o)
    {
        var handles = new List<nint>();
        Span<SelectionOffer> nodes = o->Nodes;
        for (int dead; (dead = Sll.Pop(nodes, ref o->Dead)) != 0;)
        {
            handles.Add(nodes[dead].Handle);
            Sll.Push(nodes, ref o->Unused, dead);
        }
        return string.Join(",", handles.Order());
    }

    /// <summary>
    /// Reads <paramref name="fd"/> to end of file as the clipboard does, one
    /// <see cref="ClipboardPipe.Read"/> at a time onto an arena of its own, calling
    /// <paramref name="whileWaiting"/> between waits; null when the read fails.
    /// </summary>
    private static byte[]? ReadAll(int fd, TimeSpan timeout, int maxBytes = ClipboardPipe.DefaultMaxBytes, Action? whileWaiting = null)
    {
        var arena = Arena.Create((nuint)maxBytes);
        try
        {
            var read = ClipboardPipe.BeginRead(fd, arena, timeout, maxBytes);
            PipeStatus status;
            while ((status = ClipboardPipe.Read(ref read, arena)) == PipeStatus.Waiting) whileWaiting?.Invoke();
            return status == PipeStatus.Done ? arena.Span(ClipboardPipe.Bytes(read, arena)).ToArray() : null;
        }
        finally { arena.Release(); }
    }

    /// <summary>One read into <paramref name="into"/>: what has arrived; 0 at end of file, -1 when nothing has (a non-blocking fd).</summary>
    private static int ReadSome(int fd, Span<byte> into)
    {
        fixed (byte* p = into) return (int)read(fd, p, (nuint)into.Length);
    }

    /// <summary>Reads a blocking fd to end of file, keeping nothing; how many bytes.</summary>
    private static int Drain(int fd)
    {
        Span<byte> sink = stackalloc byte[4096];
        int total = 0;
        for (int n; (n = ReadSome(fd, sink)) > 0;) total += n;
        return total;
    }

    private static int InFlight(WaylandWorker w)
    {
        int n = 0;
        foreach (int _ in Sll.Each<Send>(w.State->Sends, w.State->InFlightFirst)) n++;
        return n;
    }

    private static ref Send FirstInFlight(WaylandWorker w) => ref ((Span<Send>)w.State->Sends)[w.State->InFlightFirst];

    private static void Hand(WaylandWorker w, Arena text) => Assert.True(WaylandWorker.Push(w, new Work { Kind = WorkKind.Text, Text = text }), "text handed over");

    private static void Send(WaylandWorker w, int fd) => Assert.True(WaylandWorker.Push(w, new Work { Kind = WorkKind.Send, Fd = fd }), "send handed over");

    public static void Register(Harness t)
    {
        // ── Offers and mime types ────────────────────────────────────────────

        t.Run("clipboard offers: the best text mime is pasted, matched without case", () =>
        {
            var o = Offers();
            int one = SelectionOffers.Introduced(ref *o, 1);
            Mime(o, one, "text/html");
            Mime(o, one, "text/plain");
            Mime(o, one, "TEXT/PLAIN;CHARSET=UTF-8");
            Mime(o, one, "text/plain"); // listed again, and worse: the best stays
            SelectionOffers.Selection(ref *o, one);
            Assert.Eq("", Dead(o), "nothing superseded");
            Assert.Eq(one, o->Current, "current");
            Assert.Eq("TEXT/PLAIN;CHARSET=UTF-8", PasteMime(o), "utf-8 first");

            int two = SelectionOffers.Introduced(ref *o, 2);
            Mime(o, two, "UTF8_STRING");
            Mime(o, two, "text/plain");
            SelectionOffers.Selection(ref *o, two);
            Assert.Eq("UTF8_STRING", PasteMime(o), "UTF8_STRING over text/plain");
        });

        t.Run("clipboard offers: a new selection supersedes the old; empty selection pastes nothing", () =>
        {
            var o = Offers();
            SelectionOffers.Selection(ref *o, Offer(o, 1, "text/plain"));
            SelectionOffers.Selection(ref *o, Offer(o, 2, "image/png"));
            Assert.Eq("1", Dead(o), "the old selection is destroyed");
            Assert.Eq("", PasteMime(o), "no text in an image-only offer");
            SelectionOffers.Selection(ref *o, 0);
            Assert.Eq("2", Dead(o), "an empty selection supersedes too");
            Assert.Eq(0, o->Current, "empty");
            Assert.Eq("", PasteMime(o), "nothing to paste");
            Assert.Eq(0, o->AliveFirst, "no offer left alive");
        });

        t.Run("clipboard offers: a drag's offer survives a selection and dies on leave", () =>
        {
            var o = Offers();
            SelectionOffers.Enter(ref *o, Offer(o, 5, "text/plain"));
            Assert.Eq("", Dead(o), "enter");
            int six = Offer(o, 6, "text/plain");
            SelectionOffers.Selection(ref *o, six);
            Assert.Eq("", Dead(o), "the drag offer is not superseded by a selection");
            Assert.Eq(six, o->Current, "selection");
            SelectionOffers.Leave(ref *o);
            Assert.Eq("5", Dead(o), "leave destroys the drag's offer");
            Assert.True(o->AliveFirst == six && o->AliveFirst == o->AliveLast, "the selection lives on");
            SelectionOffers.Enter(ref *o, Offer(o, 7));
            SelectionOffers.Enter(ref *o, Offer(o, 8));
            Assert.Eq("7", Dead(o), "a second enter replaces the first drag");
            SelectionOffers.Clear(ref *o);
            Assert.Eq("6,8", Dead(o), "teardown destroys every live offer");
        });

        t.Run("clipboard offers: a dead offer's node is reused for the next, as new", () =>
        {
            var o = Offers();
            int one = Offer(o, 1, "text/plain");
            SelectionOffers.Selection(ref *o, 0);
            Dead(o); // destroyed, as the clipboard does
            int two = SelectionOffers.Introduced(ref *o, 2);
            Assert.True(one == two && Node(o, two).Handle == 2 && Node(o, two).MimeLength == 0, "the same node, as new");
        });

        t.Run("clipboard offers: with every node alive, the next offer gets none", () =>
        {
            var o = Offers();
            for (int i = 1; i < SelectionOffers.Capacity; i++) Assert.True(SelectionOffers.Introduced(ref *o, i) != 0, "room");
            Assert.Eq(0, SelectionOffers.Introduced(ref *o, 99), "no room: none, not an exception");
        });

        // ── The pipe ─────────────────────────────────────────────────────────

        t.Run("clipboard pipe: reads to end of file", () =>
        {
            var (r, w) = Pipe();
            Write(w, "hello");
            ClipboardPipe.Close(w);
            var got = ReadAll(r, TimeSpan.FromSeconds(1));
            ClipboardPipe.Close(r);
            Assert.Eq("hello", got is null ? null : Encoding.UTF8.GetString(got), "text");
        });

        t.Run("clipboard pipe: partial reads are joined, and the wait dispatches", () =>
        {
            var (r, w) = Pipe();
            var writer = new Thread(() =>
            {
                for (int i = 0; i < 8; i++) { Write(w, $"part{i};"); Thread.Sleep(15); }
                ClipboardPipe.Close(w);
            });
            writer.Start();
            int waits = 0;
            var got = ReadAll(r, TimeSpan.FromSeconds(2), whileWaiting: () => waits++);
            writer.Join();
            ClipboardPipe.Close(r);
            Assert.Eq("part0;part1;part2;part3;part4;part5;part6;part7;", Encoding.UTF8.GetString(got!), "joined");
            Assert.True(waits > 0, "dispatched while waiting");
        });

        t.Run("clipboard pipe: a source that never writes times out, bounded", () =>
        {
            var (r, w) = Pipe();
            var sw = Stopwatch.StartNew();
            var got = ReadAll(r, TimeSpan.FromMilliseconds(150));
            long ms = sw.ElapsedMilliseconds;
            ClipboardPipe.Close(w);
            ClipboardPipe.Close(r);
            Assert.True(got is null, "null on timeout");
            Assert.True(ms is >= 140 and < 1000, $"timed out after {ms} ms");
        });

        t.Run("clipboard pipe: a partial write then a stall is a timeout, not half the text", () =>
        {
            var (r, w) = Pipe();
            Write(w, "half");
            var got = ReadAll(r, TimeSpan.FromMilliseconds(100));
            ClipboardPipe.Close(w);
            ClipboardPipe.Close(r);
            Assert.True(got is null, "null");
        });

        // ── The clipboard's state → what it does ─────────────────────────────

        t.Run("clipboard: a paste receives the selection's best text mime, when there is a device", () =>
        {
            var o = Offers();
            SelectionOffers.Selection(ref *o, Offer(o, 0x60, "text/html", "text/plain", "UTF8_STRING"));
            Assert.Eq("receive 60 UTF8_STRING", Describe(WaylandClipboard.PasteFromState(default, true, Selection(o))), "receive");
            Assert.Eq("Nothing", Describe(WaylandClipboard.PasteFromState(default, false, Selection(o))), "no device: nothing");
        });

        t.Run("clipboard: no text offered, or nothing selected, pastes nothing", () =>
        {
            var o = Offers();
            Assert.Eq("Nothing", Describe(WaylandClipboard.PasteFromState(default, true, Selection(o))), "empty selection");
            SelectionOffers.Selection(ref *o, Offer(o, 0x80, "image/png"));
            Assert.Eq("Nothing", Describe(WaylandClipboard.PasteFromState(default, true, Selection(o))), "image only");
        });

        t.Run("clipboard: pasting our own selection decodes our bytes, with no receive", () =>
        {
            var o = Offers();
            // The compositor announces our own source back to us as an offer.
            SelectionOffers.Selection(ref *o, Offer(o, 0x50, SelectionOffers.TextMimes));
            var own = Own("ünïcode ✓", 0x1000);
            own = WaylandClipboard.OwnFromSelectionChange(own);
            Assert.Eq("Own", Describe(WaylandClipboard.PasteFromState(own, true, Selection(o))), "own, not received");
            Assert.Eq("ünïcode ✓", WaylandClipboard.TextFromUtf8(OwnSelection.Bytes(own)), "the text, from its one form");
            own.Text.Release();
        });

        t.Run("clipboard: without a serial a copy stays in-process until the selection changes", () =>
        {
            var o = Offers();
            var own = Own("local", 0);
            Assert.Eq("Own", Describe(WaylandClipboard.PasteFromState(own, true, Selection(o))), "pasted in-process");
            SelectionOffers.Selection(ref *o, Offer(o, 0x90, "text/plain"));
            var next = WaylandClipboard.OwnFromSelectionChange(own);
            Assert.True(!OwnSelection.Holds(next), "gave way");
            Assert.Eq("receive 90 text/plain", Describe(WaylandClipboard.PasteFromState(next, true, Selection(o))), "the session's selection wins");
            own.Text.Release();
        });

        t.Run("clipboard: cancelled ends our selection; another source's cancel does not", () =>
        {
            var own = Own("ours", 0x1000);
            Assert.True(OwnSelection.Holds(WaylandClipboard.OwnFromCancelled(own, 0x999)), "an old source of ours: we still hold the text");
            var next = WaylandClipboard.OwnFromCancelled(own, 0x1000);
            Assert.True(!OwnSelection.Holds(next) && next.Source == 0, "no longer ours");
            own.Text.Release();
        });

        t.Run("clipboard: a send is ours only for the source serving our text", () =>
        {
            var own = Own("grüße", 0x1000);
            Assert.True(WaylandClipboard.IsOurs(own, 0x1000), "ours: written");
            Assert.True(!WaylandClipboard.IsOurs(own, 0x999), "not ours (any more): closed");
            Assert.True(!WaylandClipboard.IsOurs(default, 0x1000), "we hold nothing");
            Assert.True(!WaylandClipboard.IsOurs(new OwnSelection { Text = own.Text }, 0), "in-process text has no source to send for");
            own.Text.Release();
        });

        t.Run("clipboard: bytes to text is UTF-8; invalid bytes become U+FFFD", () =>
        {
            Assert.Eq("grüße ✓", WaylandClipboard.TextFromUtf8(Encoding.UTF8.GetBytes("grüße ✓")), "utf-8");
            Assert.Eq("", WaylandClipboard.TextFromUtf8([]), "empty");
            Assert.Eq("a\uFFFDb", WaylandClipboard.TextFromUtf8([(byte)'a', 0xff, (byte)'b']), "invalid");
        });

        // ── The worker's sends, on real pipes ────────────────────────────────

        t.Run("worker: a send's progress follows its pipe's readiness", () =>
        {
            var w = WaylandWorker.Make();
            var (r, fd) = Pipe();
            var into = new byte[1 << 20];
            try
            {
                Assert.True(ClipboardPipe.SetNonBlocking(r), "the test reads without waiting");
                Hand(w, Text(new string('x', 1 << 20)));
                Send(w, fd);
                WaylandWorker.Tick(w, 0);
                Assert.Eq(1, InFlight(w), "taken, in flight");
                int first = FirstInFlight(w).Written;
                Assert.True(first is > 0 and < 1 << 20, $"as much as the pipe holds: {first}");
                WaylandWorker.Tick(w, 0);
                Assert.Eq(first, FirstInFlight(w).Written, "a full pipe: nothing more, and no wait");
                int got = ReadSome(r, into.AsSpan(0, 32 << 10));
                WaylandWorker.Tick(w, 0);
                Assert.True(FirstInFlight(w).Written > first, "room: written on from where it left off");
                var deadline = Stopwatch.StartNew();
                for (int n; got < into.Length && deadline.ElapsedMilliseconds < 5000;)
                {
                    if ((n = ReadSome(r, into.AsSpan(got))) > 0) got += n;
                    WaylandWorker.Tick(w, 10);
                }
                Assert.Eq(1 << 20, got, "every byte");
                Assert.True(into.All(b => b == (byte)'x'), "the text");
                Assert.Eq(0, InFlight(w), "done: ended");
                Assert.Eq(0, ReadSome(r, into), "and its fd closed: end of file");
            }
            finally
            {
                WaylandWorker.Stop(w);
                ClipboardPipe.Close(r);
            }
        });

        t.Run("worker: a reader that never reads stalls only its own send", () =>
        {
            var w = WaylandWorker.Make();
            var (r1, fd1) = Pipe();
            var (r2, fd2) = Pipe();
            try
            {
                Hand(w, Text(new string('y', 1 << 20)));
                Send(w, fd1); // never read
                Send(w, fd2);
                var got = ReadAll(r2, TimeSpan.FromSeconds(5), whileWaiting: () => WaylandWorker.Tick(w, 0));
                Assert.Eq(1 << 20, got?.Length ?? -1, "the reader that reads gets it all");
                Assert.Eq(1, InFlight(w), "the stalled one is still in flight, alone");
                ClipboardPipe.Close(r1); // the reader goes: its send sees EPIPE
                WaylandWorker.Tick(w, 100);
                Assert.Eq(0, InFlight(w), "and ends");
            }
            finally
            {
                WaylandWorker.Stop(w);
                ClipboardPipe.Close(r2);
            }
        });

        t.Run("worker: a newer copy does not take the text from a send in flight", () =>
        {
            var w = WaylandWorker.Make();
            var (r1, fd1) = Pipe();
            var (r2, fd2) = Pipe();
            try
            {
                Hand(w, Text(new string('a', 1 << 20)));
                Send(w, fd1);
                WaylandWorker.Tick(w, 0); // part of the first text is written
                Hand(w, Text("b")); // a newer copy
                Send(w, fd2);
                var second = ReadAll(r2, TimeSpan.FromSeconds(5), whileWaiting: () => WaylandWorker.Tick(w, 0));
                Assert.Eq("b", second is null ? null : Encoding.UTF8.GetString(second), "a send after the copy writes the new text");
                var first = ReadAll(r1, TimeSpan.FromSeconds(5), whileWaiting: () => WaylandWorker.Tick(w, 0));
                Assert.True(first is { Length: 1 << 20 } && first.All(b => b == (byte)'a'), "the send before it writes the old text to its end");
                Assert.Eq(0, InFlight(w), "both ended");
            }
            finally
            {
                WaylandWorker.Stop(w);
                ClipboardPipe.Close(r1);
                ClipboardPipe.Close(r2);
            }
        });

        t.Run("worker: sends past the free nodes are closed unwritten; stopping closes every send and releases every text", () =>
        {
            var w = WaylandWorker.Make();
            var readers = new List<int>();
            Hand(w, Text(new string('z', 1 << 20)));
            for (int i = 0; i < WaylandWorker.MaxSends + 8; i++)
            {
                var (r, fd) = Pipe();
                readers.Add(r);
                Send(w, fd);
            }
            WaylandWorker.Tick(w, 0);
            Assert.Eq(WaylandWorker.MaxSends - 1, InFlight(w), "as many in flight as there are nodes");
            Span<byte> one = stackalloc byte[1];
            for (int i = WaylandWorker.MaxSends - 1; i < readers.Count; i++)
                Assert.Eq(0, ReadSome(readers[i], one), "the rest: closed unwritten, end of file at once");
            WaylandWorker.Stop(w);
            foreach (int r in readers)
            {
                Drain(r); // ends: every fd is closed
                ClipboardPipe.Close(r);
            }
            Assert.True(w.State == null, "its memory is gone");
        });

        t.Run("worker: a full queue refuses, for the loop to decide", () =>
        {
            var w = WaylandWorker.Make();
            try
            {
                // Sends of no fd: the worker closes nothing that is open when it takes them.
                for (int i = 0; i < WaylandWorker.QueueLength; i++) Send(w, -1);
                Assert.True(!WaylandWorker.Push(w, new Work { Kind = WorkKind.Send, Fd = -1 }), "full: refused");
                WaylandWorker.Tick(w, 0);
                Assert.True(WaylandWorker.Push(w, new Work { Kind = WorkKind.Text }), "taken: room again");
                Assert.Eq(0, InFlight(w), "an fd that will not go non-blocking is no send");
            }
            finally { WaylandWorker.Stop(w); }
        });

        t.Run("worker: on its thread, a multi-MiB text reaches the reader byte for byte", () =>
        {
            var text = new StringBuilder();
            var rng = new Random(13);
            while (text.Length < 4 << 20) text.Append("æøå ✓ line ").Append(rng.Next()).Append('\n');
            var bytes = Encoding.UTF8.GetBytes(text.ToString());
            var w = WaylandWorker.Make();
            WaylandWorker.Start(w);
            var (r, fd) = Pipe();
            try
            {
                Hand(w, Text(text.ToString()));
                Send(w, fd);
                var got = ReadAll(r, TimeSpan.FromSeconds(10));
                Assert.True(got is not null && got.AsSpan().SequenceEqual(bytes), "bytes equal");
            }
            finally
            {
                WaylandWorker.Stop(w);
                ClipboardPipe.Close(r);
            }
        });

        t.Run("worker: sends reuse nodes and memory: none allocates in a steady state", () =>
        {
            var w = WaylandWorker.Make();
            try
            {
                Hand(w, Text("steady"));
                long before = 0;
                for (int i = 0; i < 300; i++)
                {
                    if (i == 100) before = GC.GetAllocatedBytesForCurrentThread();
                    ClipboardPipe.TryCreate(out int r, out int fd);
                    WaylandWorker.Push(w, new Work { Kind = WorkKind.Send, Fd = fd });
                    WaylandWorker.Tick(w, 0);
                    Drain(r);
                    ClipboardPipe.Close(r);
                }
                Assert.Eq(0L, GC.GetAllocatedBytesForCurrentThread() - before, "bytes allocated over 200 sends");
                Assert.Eq(0, InFlight(w), "every send ended");
            }
            finally { WaylandWorker.Stop(w); }
        });

        t.Run("clipboard: a send for our source goes to the worker; another's fd is closed at once", () =>
        {
            var w = WaylandWorker.Make();
            var c = new WaylandClipboard { Own = Own("grüße", 0x1000), Worker = w };
            try
            {
                Hand(w, c.Own.Text); // as a copy with a source does
                var (r, fd) = Pipe();
                c.OnSend(0x1000, fd); // the worker owns fd now
                var got = ReadAll(r, TimeSpan.FromSeconds(2), whileWaiting: () => WaylandWorker.Tick(w, 0));
                ClipboardPipe.Close(r);
                Assert.Eq("grüße", got is null ? null : Encoding.UTF8.GetString(got), "sent");

                (r, fd) = Pipe();
                c.OnSend(0x999, fd); // a source that is not ours (any more)
                got = ReadAll(r, TimeSpan.FromSeconds(1));
                ClipboardPipe.Close(r);
                Assert.Eq(0, got?.Length ?? -1, "closed at once, nothing written");
                Assert.Eq(0, InFlight(w), "nothing handed over for it");
            }
            finally { WaylandWorker.Stop(w); } // the text was handed over: the worker releases it
        });

        // ── Live, with no surface and no selection ───────────────────────────

        t.Run("clipboard live probe: bind the data device manager, make the device on a seat, tear down", () =>
        {
            if (!WaylandWindow.IsSupported) throw new SkipException("no Wayland session");
            Probe();
        });
    }

    private static WaylandClipboard? _probe;
    private static WlSeat _probeSeat;

    // The probe binds the seat as input would, and hands it to the clipboard as the window does.
    [UnmanagedCallersOnly]
    private static void OnGlobal(void* data, WlRegistry registry, uint name, byte* iface, uint version)
    {
        var i = WlUtf8.Read(iface)!;
        if (i == WlSeat.InterfaceName && _probeSeat.IsNull) _probeSeat = registry.Bind<WlSeat>(name, 1);
        else _probe!.TryBind(registry, name, i, version);
        _probe!.MakeDevice(_probeSeat);
    }

    private static void Probe()
    {
        var display = WaylandNative.wl_display_connect(null);
        Assert.True(display != 0, "connect");
        var listener = WlRegistry.Listener.Create(new() { Global = &OnGlobal });
        GCHandle handle = default;
        try
        {
            // The live clipboard. It copies nothing, so it never reaches the session's selection.
            // Its listener data is a handle to it, as the window's PartHandles give it.
            _probe = new WaylandClipboard();
            handle = GCHandle.Alloc(_probe);
            _probe.Data = (void*)GCHandle.ToIntPtr(handle);
            _probeSeat = default;
            var registry = new WlDisplay(display).GetRegistry();
            registry.AddListener(listener);
            Assert.True(WaylandNative.wl_display_roundtrip(display) >= 0, "roundtrip");
            if (_probeSeat.IsNull) throw new SkipException("the compositor has no wl_seat");
            Assert.True(_probe.HasDevice, "wl_data_device made on the seat");
            // The compositor would send a selection only on keyboard focus, which a client with no surface never has.
            Assert.True(WaylandNative.wl_display_roundtrip(display) >= 0, "the compositor accepted the data device");
            _probe.Destroy();
            _probeSeat.DestroyProxy();
            registry.DestroyProxy();
            Assert.True(WaylandNative.wl_display_roundtrip(display) >= 0, "clean teardown");
        }
        finally
        {
            _probe = null;
            _probeSeat = default;
            WaylandNative.wl_display_disconnect(display);
            if (handle.IsAllocated) handle.Free();
            WlRegistry.Listener.Free(listener);
        }
    }
}

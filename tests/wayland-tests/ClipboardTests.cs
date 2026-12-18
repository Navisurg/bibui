using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Bibui.Core.Runtime.Platform;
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

    /// <summary>The clipboard's offers and the node arena they are on, as the window gives them.</summary>
    private sealed class Book
    {
        public readonly Arena Nodes = Arena.Create(1 << 20);
        public SelectionOffers O;
        public Span<WaylandUserData> N => WaylandUserData.Nodes(Nodes);

        public Book() => Nodes.Push<WaylandUserData>(1); // slot 0: the nil node
    }

    private static Book Offers() => new();

    private static ref WaylandUserData Node(Book o, int offer) => ref o.N[offer];

    private static void Mime(Book o, int offer, string mime) => SelectionOffers.MimeOffered(ref Node(o, offer), Encoding.UTF8.GetBytes(mime));

    /// <summary>An offer listing <paramref name="mimes"/>, as the compositor introduces one.</summary>
    private static int Offer(Book o, nint handle, params string[] mimes)
    {
        int offer = SelectionOffers.Introduced(ref o.O, o.Nodes, handle);
        foreach (var m in mimes) Mime(o, offer, m);
        return offer;
    }

    /// <summary>The selection's best text mime; empty when it offers no text, or there is none.</summary>
    private static string PasteMime(Book o) => Encoding.UTF8.GetString(SelectionOffers.PasteMime(ref Node(o, o.O.Current)));

    private static WaylandUserData Selection(Book o) => Node(o, o.O.Current);

    /// <summary>A copied text on an arena of its own, as a copy makes it.</summary>
    private static Arena Text(string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        var arena = Arena.Create((nuint)bytes.Length);
        bytes.CopyTo(arena.Push<byte>(bytes.Length));
        return arena;
    }

    private static OwnSelection Own(string text, int source) => new() { Text = Text(text), Source = source };

    private static string Describe(Paste p) => p.Kind == PasteKind.Receive ? $"receive {p.Offer:x} {p.Mime}" : p.Kind.ToString();

    /// <summary>The handles of the offers that died, in order, taken off the dead list.</summary>
    private static string Dead(Book o)
    {
        var handles = new List<nint>();
        for (int dead; (dead = Sll.Pop(o.N, ref o.O.Dead)) != 0;)
        {
            handles.Add(o.N[dead].Proxy);
            o.N[dead].Mimes.Release();
            Sll.Push(o.N, ref o.O.Free, dead);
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
        foreach (int _ in Sll.Each(Bibui.Platform.Wayland.Send.Nodes(w.Sends), w.InFlightFirst)) n++;
        return n;
    }

    private static ref Send FirstInFlight(WaylandWorker w) => ref Bibui.Platform.Wayland.Send.Nodes(w.Sends)[w.InFlightFirst];

    private static void Hand(WaylandWorker w, Arena text) => Assert.True(WaylandWorker.Push(w, new Work { Kind = WorkKind.Text, Text = text }), "text handed over");

    private static void Send(WaylandWorker w, int fd) => Assert.True(WaylandWorker.Push(w, new Work { Kind = WorkKind.Send, Fd = fd }), "send handed over");

    public static void Register(Harness t)
    {
        // ── Offers and mime types ────────────────────────────────────────────

        t.Run("clipboard offers: the best text mime is pasted, matched without case", () =>
        {
            var o = Offers();
            int one = SelectionOffers.Introduced(ref o.O, o.Nodes, 1);
            Mime(o, one, "text/html");
            Mime(o, one, "text/plain");
            Mime(o, one, "TEXT/PLAIN;CHARSET=UTF-8");
            Mime(o, one, "text/plain"); // listed again, and worse: the best stays
            SelectionOffers.Selection(ref o.O, o.N, one);
            Assert.Eq("", Dead(o), "nothing superseded");
            Assert.Eq(one, o.O.Current, "current");
            Assert.Eq("TEXT/PLAIN;CHARSET=UTF-8", PasteMime(o), "utf-8 first");

            int two = SelectionOffers.Introduced(ref o.O, o.Nodes, 2);
            Mime(o, two, "UTF8_STRING");
            Mime(o, two, "text/plain");
            SelectionOffers.Selection(ref o.O, o.N, two);
            Assert.Eq("UTF8_STRING", PasteMime(o), "UTF8_STRING over text/plain");
        });

        t.Run("clipboard offers: a new selection supersedes the old; empty selection pastes nothing", () =>
        {
            var o = Offers();
            int introduced1 = Offer(o, 1, "text/plain");
            SelectionOffers.Selection(ref o.O, o.N, introduced1);
            int introduced2 = Offer(o, 2, "image/png");
            SelectionOffers.Selection(ref o.O, o.N, introduced2);
            Assert.Eq("1", Dead(o), "the old selection is destroyed");
            Assert.Eq("", PasteMime(o), "no text in an image-only offer");
            SelectionOffers.Selection(ref o.O, o.N, 0);
            Assert.Eq("2", Dead(o), "an empty selection supersedes too");
            Assert.Eq(0, o.O.Current, "empty");
            Assert.Eq("", PasteMime(o), "nothing to paste");
            Assert.Eq(0, o.O.AliveFirst, "no offer left alive");
        });

        t.Run("clipboard offers: a drag's offer survives a selection and dies on leave", () =>
        {
            var o = Offers();
            int introduced3 = Offer(o, 5, "text/plain");
            SelectionOffers.Enter(ref o.O, o.N, introduced3);
            Assert.Eq("", Dead(o), "enter");
            int six = Offer(o, 6, "text/plain");
            SelectionOffers.Selection(ref o.O, o.N, six);
            Assert.Eq("", Dead(o), "the drag offer is not superseded by a selection");
            Assert.Eq(six, o.O.Current, "selection");
            SelectionOffers.Leave(ref o.O, o.N);
            Assert.Eq("5", Dead(o), "leave destroys the drag's offer");
            Assert.True(o.O.AliveFirst == six && o.O.AliveFirst == o.O.AliveLast, "the selection lives on");
            int introduced4 = Offer(o, 7);
            SelectionOffers.Enter(ref o.O, o.N, introduced4);
            int introduced5 = Offer(o, 8);
            SelectionOffers.Enter(ref o.O, o.N, introduced5);
            Assert.Eq("7", Dead(o), "a second enter replaces the first drag");
            SelectionOffers.Clear(ref o.O, o.N);
            Assert.Eq("6,8", Dead(o), "teardown destroys every live offer");
        });

        t.Run("drag: enter and motion are the pointer's; a drop reads the URI list, then its "
            + "offer goes; leave clears", () =>
        {
            var o = Offers();
            var events = new List<WindowEvent>();
            var c = new WaylandClipboard { Nodes = o.Nodes, Events = events };
            string Events() => string.Join(",", events.Select(e =>
                e.Kind == WindowEventKind.MouseMove ? $"move {e.X} {e.Y}" : e.Kind.ToString()));
            int Drag(nint handle, params string[] mimes)
            {
                int offer = SelectionOffers.Introduced(ref c.Offers, c.Nodes, handle);
                foreach (var m in mimes) Mime(o, offer, m);
                SelectionOffers.Enter(ref c.Offers, o.N, offer);
                return offer;
            }
            string Gone()
            {
                o.O = c.Offers;
                string dead = Dead(o);
                c.Offers = o.O;
                return dead;
            }

            // A file manager's drag, as the compositor lists it, entered then moved.
            int files = Drag(7, "x-special/gnome-icon-list", "text/uri-list",
                "text/plain;charset=utf-8");
            c.DragEntered(10f, 20f);
            c.DragMoved(30.5f, 40f);
            Assert.Eq("DragEnter,move 10 20,move 30.5 40", Events(), "enter and motion");
            Assert.Eq("x-special/gnome-icon-list,text/uri-list,text/plain;charset=utf-8",
                string.Join(",", c.DropTypes), "its types, in order");

            // Dropped: the loop reads its URI list; the leave after says nothing.
            events.Clear();
            c.Dropped();
            c.DragLeft();
            SelectionOffers.Leave(ref c.Offers, o.N);
            Assert.Eq("Drop", Events(), "the drop, and nothing of the leave");
            Assert.True(c.Offers.Dropped == files && c.Offers.Dead == 0, "kept until read");
            string Read(int offer, string[] types)
                => Describe(WaylandClipboard.DropFromOffer(o.N[offer], types));
            Assert.Eq("receive 7 text/uri-list", Read(files, c.DropTypes), "what the loop reads");
            SelectionOffers.DropRead(ref c.Offers, o.N);
            Assert.Eq("7", Gone(), "read and finished: it goes");
            c.BeginFrame(taken: false);
            Assert.Eq(3, c.DropTypes.Length, "its types until the runtime has taken the drop");
            c.BeginFrame(taken: true);
            Assert.Eq(0, c.DropTypes.Length, "then none");

            // A drag of text only reads the text; one of a picture alone reads
            // nothing. A drag that leaves says so, and its offer goes.
            events.Clear();
            int text = Drag(8, "TEXT/plain");
            Assert.Eq("receive 8 TEXT/plain", Read(text, ["TEXT/plain"]), "text only");
            int picture = Drag(9, "image/png");
            Assert.Eq("Nothing", Read(picture, ["image/png"]), "no text");
            c.DragEntered(1f, 2f);
            c.DragLeft();
            SelectionOffers.Leave(ref c.Offers, o.N);
            Assert.Eq("DragEnter,move 1 2,DragLeave", Events(), "a drag that leaves");
            Assert.Eq("8,9", Gone(), "its offers go");
            c.BeginFrame(taken: true);
            Assert.Eq(0, c.DropTypes.Length, "no drag, no types");
        });

        t.Run("clipboard offers: a dead offer's node is reused for the next, as new", () =>
        {
            var o = Offers();
            int one = Offer(o, 1, "text/plain");
            SelectionOffers.Selection(ref o.O, o.N, 0);
            Dead(o); // destroyed, as the clipboard does
            int two = SelectionOffers.Introduced(ref o.O, o.Nodes, 2);
            Assert.True(one == two && Node(o, two).Proxy == 2 && Node(o, two).MimeLength == 0, "the same node, as new");
        });

        t.Run("clipboard types: the selection's in its order, our own text's while it is ours, none without", () =>
        {
            var o = Offers();
            string Types(in OwnSelection own) => string.Join(",",
                WaylandClipboard.TypesFromState(own, WaylandClipboard.TypesFromOffer(Selection(o))).ToArray());
            Assert.Eq("", Types(default), "no selection: none");

            // A browser's picture, as its owner listed it, spelling kept.
            int picture = Offer(o, 1, "image/png", "text/html", "TEXT/plain;charset=utf-8",
                "UTF8_STRING");
            SelectionOffers.Selection(ref o.O, o.N, picture);
            Assert.Eq("image/png,text/html,TEXT/plain;charset=utf-8,UTF8_STRING", Types(default),
                "the offer's, in order");

            var own = Own("ours", 3);
            Assert.Eq(string.Join(",", SelectionOffers.TextMimes), Types(own),
                "our own text: the types we offer it as");
            own.Text.Release();

            SelectionOffers.Selection(ref o.O, o.N, 0);
            Dead(o);
            Assert.Eq("", Types(default), "the selection emptied: none");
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
            int introduced6 = Offer(o, 0x60, "text/html", "text/plain", "UTF8_STRING");
            SelectionOffers.Selection(ref o.O, o.N, introduced6);
            Assert.Eq("receive 60 UTF8_STRING", Describe(WaylandClipboard.PasteFromState(default, true, Selection(o))), "receive");
            Assert.Eq("Nothing", Describe(WaylandClipboard.PasteFromState(default, false, Selection(o))), "no device: nothing");
        });

        t.Run("clipboard: no text offered, or nothing selected, pastes nothing", () =>
        {
            var o = Offers();
            Assert.Eq("Nothing", Describe(WaylandClipboard.PasteFromState(default, true, Selection(o))), "empty selection");
            int introduced7 = Offer(o, 0x80, "image/png");
            SelectionOffers.Selection(ref o.O, o.N, introduced7);
            Assert.Eq("Nothing", Describe(WaylandClipboard.PasteFromState(default, true, Selection(o))), "image only");
        });

        t.Run("clipboard: pasting our own selection decodes our bytes, with no receive", () =>
        {
            var o = Offers();
            // The compositor announces our own source back to us as an offer.
            int introduced8 = Offer(o, 0x50, SelectionOffers.TextMimes);
            SelectionOffers.Selection(ref o.O, o.N, introduced8);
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
            int introduced9 = Offer(o, 0x90, "text/plain");
            SelectionOffers.Selection(ref o.O, o.N, introduced9);
            var next = WaylandClipboard.OwnFromSelectionChange(own);
            Assert.True(!OwnSelection.Holds(next), "gave way");
            Assert.Eq("receive 90 text/plain", Describe(WaylandClipboard.PasteFromState(next, true, Selection(o))), "the session's selection wins");
            own.Text.Release();
        });

        t.Run("clipboard: our source's cancel, written into its node, ends our selection", () =>
        {
            var own = Own("ours", 3);
            var source = new WaylandUserData { Kind = UserDataKind.Source };
            Assert.True(OwnSelection.Holds(WaylandClipboard.OwnFromSource(own, source)), "not cancelled: we hold the text");
            source.CancelledGen++; // the cancelled callback's only write
            var next = WaylandClipboard.OwnFromSource(own, source);
            Assert.True(!OwnSelection.Holds(next) && next.Source == 0, "cancelled: no longer ours");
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

        t.Run("worker: as many sends as are asked for are in flight at once; stopping closes every one and releases every text", () =>
        {
            var w = WaylandWorker.Make();
            var readers = new List<int>();
            Hand(w, Text(new string('z', 1 << 20)));
            for (int i = 0; i < 300; i++)
            {
                var (r, fd) = Pipe();
                readers.Add(r);
                Send(w, fd);
            }
            WaylandWorker.Tick(w, 0);
            Assert.Eq(300, InFlight(w), "every one in flight: the node arena grew to hold them");
            WaylandWorker.Stop(w);
            foreach (int r in readers)
            {
                Drain(r); // ends: every fd is closed
                ClipboardPipe.Close(r);
            }
            Assert.True(w.Sends.Capacity == 0, "its memory is gone");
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

        t.Run("clipboard: our source's sends wait in its node, and the loop hands them to the worker", () =>
        {
            var w = WaylandWorker.Make();
            var source = new WaylandUserData { Kind = UserDataKind.Source };
            var readers = new List<int>();
            try
            {
                Hand(w, Text("grüße")); // as a copy with a source does
                for (int i = 0; i < 3; i++)
                {
                    var (r, fd) = Pipe();
                    readers.Add(r);
                    WaylandClipboard.SendAsked(ref source, fd); // the send callback: into its node, nothing else
                }
                Assert.Eq(0, InFlight(w), "nothing handed over by the callbacks");
                WaylandClipboard.TakeSends(ref source, w); // the loop, after dispatch
                Assert.True(source.SendsTaken == source.SendsQueued, "all taken");
                foreach (int r in readers)
                {
                    var got = ReadAll(r, TimeSpan.FromSeconds(2), whileWaiting: () => WaylandWorker.Tick(w, 0));
                    Assert.Eq("grüße", got is null ? null : Encoding.UTF8.GetString(got), "sent");
                }
            }
            finally
            {
                WaylandWorker.Stop(w);
                foreach (int r in readers) ClipboardPipe.Close(r);
            }
        });

        t.Run("clipboard: a send past the pending room is closed at once", () =>
        {
            var source = new WaylandUserData { Kind = UserDataKind.Source };
            var readers = new List<int>();
            for (int i = 0; i <= WaylandUserData.PendingSends; i++)
            {
                var (r, fd) = Pipe();
                readers.Add(r);
                WaylandClipboard.SendAsked(ref source, fd);
            }
            Span<byte> one = stackalloc byte[1];
            Assert.Eq(0, ReadSome(readers[^1], one), "the one past the room: end of file at once");
            Assert.Eq((uint)WaylandUserData.PendingSends, source.SendsQueued - source.SendsTaken, "the rest wait for the loop");
            var w = WaylandWorker.Make();
            WaylandClipboard.TakeSends(ref source, w);
            WaylandWorker.Stop(w); // no text: each is closed unwritten
            foreach (int r in readers) { Drain(r); ClipboardPipe.Close(r); }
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

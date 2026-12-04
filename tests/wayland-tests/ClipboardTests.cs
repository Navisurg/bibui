using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Bibui.Platform.Wayland;
using Bibui.Platform.Wayland.Protocol;
using Bibui.Stdlib;

namespace Bibui.WaylandTests;

/// <summary>
/// The clipboard without the session's selection: offer and mime
/// bookkeeping as state, the pipe reader and writer on real pipes, and the
/// clipboard over a fake wire — so set_selection never reaches the
/// compositor. One live probe binds wl_data_device_manager and a seat, makes
/// the data device and tears it down; it sets no selection and reads none.
/// </summary>
internal static unsafe class ClipboardTests
{
    [DllImport("libc")] private static extern int dup(int fd);
    [DllImport("libc")] private static extern int close(int fd);
    [DllImport("libc")] private static extern nint write(int fd, byte* buf, nuint count);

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

    /// <summary>
    /// The protocol as the clipboard sees it, recorded. <see cref="Remote"/>
    /// plays the client that owns the selection: it gets a duplicate of the
    /// pipe's write end, as libwayland gives the compositor one.
    /// </summary>
    private sealed class FakeWire
    {
        public bool Ready { get; set; } = true;
        public readonly List<string> Log = [];
        public readonly List<nint> DestroyedOffers = [], DestroyedSources = [];
        public int Receives, Dispatches;
        public Action<string, int>? Remote; // (mime, fd it must close)
        private nint _next = 0x1000;

        /// <summary>The clipboard's hooks, bound to this fake.</summary>
        public ClipboardWire Hooks => new()
        {
            CreateSource = CreateSource, SetSelection = SetSelection, DestroySource = DestroySource,
            Receive = Receive, DestroyOffer = DestroyOffer, Flush = Flush, Dispatch = Dispatch,
        };

        /// <summary>A clipboard over this fake, with a data device unless <see cref="Ready"/> is false.</summary>
        public WaylandClipboard Clipboard() => new(Hooks, Ready);

        public nint CreateSource(ReadOnlySpan<string> mimes)
        {
            var s = _next++;
            Log.Add($"source {s:x} [{string.Join(",", mimes.ToArray())}]");
            return s;
        }

        public void SetSelection(nint source, uint serial) => Log.Add($"set_selection {source:x} {serial}");
        public void DestroySource(nint source) => DestroyedSources.Add(source);
        public void DestroyOffer(nint offer) => DestroyedOffers.Add(offer);
        public void Flush() { }
        public void Dispatch() => Dispatches++;

        public void Receive(nint offer, string mime, int fd)
        {
            Receives++;
            Log.Add($"receive {offer:x} {mime}");
            int mine = dup(fd);
            if (Remote is { } r) r(mime, mine);
            else close(mine);
        }
    }

    private static SelectionOffer Offer(WaylandClipboard c, nint handle, params string[] mimes)
    {
        var offer = c.OnDataOffer(handle);
        foreach (var m in mimes) WaylandClipboard.OnOfferMime(offer, m);
        return offer;
    }

    /// <summary>The handles of the offers that died, in order, taken off the dead list.</summary>
    private static string Dead(SelectionOffers o)
    {
        var handles = new List<nint>();
        while (Sll.Pop(ref o.Dead) is { } dead)
        {
            handles.Add(dead.Handle);
            Sll.Push(ref o.Unused, dead);
        }
        return string.Join(",", handles.Order());
    }

    /// <summary>
    /// Reads <paramref name="fd"/> to end of file as the clipboard does, one
    /// <see cref="ClipboardPipe.Read"/> at a time on the scratch arena, calling
    /// <paramref name="whileWaiting"/> between waits; null when the read fails.
    /// </summary>
    private static byte[]? ReadAll(int fd, TimeSpan timeout, int maxBytes = ClipboardPipe.DefaultMaxBytes, Action? whileWaiting = null)
    {
        using var scratch = Bibui.Stdlib.Scratch.Begin();
        var read = ClipboardPipe.BeginRead(fd, timeout, maxBytes);
        PipeStatus status;
        while ((status = ClipboardPipe.Read(ref read, scratch.Arena)) == PipeStatus.Waiting) whileWaiting?.Invoke();
        if (status != PipeStatus.Done) return null;
        var bytes = new List<byte>();
        for (var c = read.First; c.Count != 0; c = scratch.Arena.Span(c)[0].Next)
        {
            var chunk = scratch.Arena.Span(c)[0];
            bytes.AddRange(scratch.Arena.Span(chunk.Bytes)[..chunk.Used]);
        }
        return bytes.ToArray();
    }

    private static void WaitSends(WaylandClipboard c)
    {
        var until = Stopwatch.StartNew();
        while (c.SendsInFlight > 0 && until.ElapsedMilliseconds < 5000) Thread.Sleep(5);
        Assert.Eq(0, c.SendsInFlight, "writers finished");
    }

    public static void Register(Harness t)
    {
        // ── Offers and mime types ────────────────────────────────────────────

        t.Run("clipboard offers: the best text mime is pasted, matched without case", () =>
        {
            var o = new SelectionOffers();
            var one = o.Introduced(1);
            SelectionOffers.MimeOffered(one, "text/html");
            SelectionOffers.MimeOffered(one, "text/plain");
            SelectionOffers.MimeOffered(one, "TEXT/PLAIN;CHARSET=UTF-8");
            SelectionOffers.MimeOffered(one, "text/plain"); // listed again, and worse: the best stays
            o.Selection(one);
            Assert.Eq("", Dead(o), "nothing superseded");
            Assert.True(ReferenceEquals(one, o.Current), "current");
            Assert.Eq("TEXT/PLAIN;CHARSET=UTF-8", o.PasteMime(), "utf-8 first");

            var two = o.Introduced(2);
            SelectionOffers.MimeOffered(two, "UTF8_STRING");
            SelectionOffers.MimeOffered(two, "text/plain");
            o.Selection(two);
            Assert.Eq("UTF8_STRING", o.PasteMime(), "UTF8_STRING over text/plain");
        });

        t.Run("clipboard offers: a new selection supersedes the old; empty selection pastes nothing", () =>
        {
            var o = new SelectionOffers();
            var one = o.Introduced(1); SelectionOffers.MimeOffered(one, "text/plain"); o.Selection(one);
            var two = o.Introduced(2); SelectionOffers.MimeOffered(two, "image/png");
            o.Selection(two);
            Assert.Eq("1", Dead(o), "the old selection is destroyed");
            Assert.True(o.PasteMime() == "", "no text in an image-only offer");
            o.Selection(null);
            Assert.Eq("2", Dead(o), "an empty selection supersedes too");
            Assert.True(o.Current is null, "empty");
            Assert.True(o.PasteMime() == "", "nothing to paste");
            Assert.True(o.AliveFirst is null, "no offer left alive");
        });

        t.Run("clipboard offers: a drag's offer survives a selection and dies on leave", () =>
        {
            var o = new SelectionOffers();
            var five = o.Introduced(5); SelectionOffers.MimeOffered(five, "text/plain");
            o.Enter(five);
            Assert.Eq("", Dead(o), "enter");
            var six = o.Introduced(6); SelectionOffers.MimeOffered(six, "text/plain");
            o.Selection(six);
            Assert.Eq("", Dead(o), "the drag offer is not superseded by a selection");
            Assert.True(ReferenceEquals(six, o.Current), "selection");
            o.Leave();
            Assert.Eq("5", Dead(o), "leave destroys the drag's offer");
            Assert.True(ReferenceEquals(six, o.AliveFirst) && o.AliveFirst == o.AliveLast, "the selection lives on");
            var seven = o.Introduced(7);
            o.Enter(seven);
            var eight = o.Introduced(8);
            o.Enter(eight);
            Assert.Eq("7", Dead(o), "a second enter replaces the first drag");
            o.Clear();
            Assert.Eq("6,8", Dead(o), "teardown destroys every live offer");
        });

        t.Run("clipboard offers: a dead offer's node is reused for the next", () =>
        {
            var o = new SelectionOffers();
            var one = o.Introduced(1);
            SelectionOffers.MimeOffered(one, "text/plain");
            o.Selection(null);
            Sll.Push(ref o.Unused, Sll.Pop(ref o.Dead)!); // destroyed, as the clipboard does
            var two = o.Introduced(2);
            Assert.True(ReferenceEquals(one, two) && two.Handle == 2 && two.PasteMime == "", "the same node, as new");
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

        t.Run("clipboard pipe: multi-MiB UTF-8 round trip through the writer and reader", () =>
        {
            var text = new StringBuilder();
            var rng = new Random(13);
            while (text.Length < 4 << 20) text.Append("æøå ✓ line ").Append(rng.Next()).Append('\n');
            var bytes = Encoding.UTF8.GetBytes(text.ToString());
            Assert.True(bytes.Length > 4 << 20, "large");
            var (r, w) = Pipe();
            bool ok = false;
            var writer = new Thread(() => { ok = ClipboardPipe.WriteAll(w, bytes, TimeSpan.FromSeconds(5)); ClipboardPipe.Close(w); });
            writer.Start();
            var got = ReadAll(r, TimeSpan.FromSeconds(10));
            writer.Join();
            ClipboardPipe.Close(r);
            Assert.True(ok, "writer finished");
            Assert.True(got is not null && got.AsSpan().SequenceEqual(bytes), "bytes equal");
        });

        t.Run("clipboard pipe: more than the limit is refused", () =>
        {
            var (r, w) = Pipe();
            var writer = new Thread(() => { ClipboardPipe.WriteAll(w, new byte[200_000], TimeSpan.FromSeconds(2)); ClipboardPipe.Close(w); });
            writer.Start();
            var got = ReadAll(r, TimeSpan.FromSeconds(2), maxBytes: 100_000);
            ClipboardPipe.Close(r); // the writer sees EPIPE and stops
            writer.Join();
            Assert.True(got is null, "null over the limit");
        });

        t.Run("clipboard pipe: the writer gives up on a closed reader (EPIPE) and on a stalled one", () =>
        {
            var (r, w) = Pipe();
            ClipboardPipe.Close(r);
            var sw = Stopwatch.StartNew();
            Assert.True(!ClipboardPipe.WriteAll(w, new byte[10], TimeSpan.FromSeconds(5)), "EPIPE is a failure");
            Assert.True(sw.ElapsedMilliseconds < 1000, "at once");
            ClipboardPipe.Close(w);

            (r, w) = Pipe();
            sw.Restart();
            // A pipe holds 64 KiB; nobody reads, so the rest of 1 MiB never goes.
            Assert.True(!ClipboardPipe.WriteAll(w, new byte[1 << 20], TimeSpan.FromMilliseconds(100)), "stall is a failure");
            long ms = sw.ElapsedMilliseconds;
            Assert.True(ms is >= 90 and < 2000, $"gave up after {ms} ms");
            ClipboardPipe.Close(w);
            ClipboardPipe.Close(r);
        });

        // ── The clipboard over a fake wire ───────────────────────────────────

        t.Run("clipboard: copy offers the text mimes and sets the selection with the input serial", () =>
        {
            var wire = new FakeWire();
            var c = wire.Clipboard();
            c.SetText("hi", 42u);
            Assert.Eq("source 1000 [text/plain;charset=utf-8,UTF8_STRING,text/plain] | set_selection 1000 42",
                      string.Join(" | ", wire.Log), "requests");
            Assert.True(c.OwnsSelection, "owns");
        });

        t.Run("clipboard: pasting our own selection returns the text with no receive", () =>
        {
            var wire = new FakeWire { Remote = (_, fd) => throw new Exception("received from ourselves") };
            var c = wire.Clipboard();
            c.SetText("ünïcode ✓", 1u);
            // The compositor announces our own source back to us as an offer.
            var offer0x50 = Offer(c, 0x50, SelectionOffers.TextMimes);
            c.OnSelection(offer0x50);
            Assert.Eq("ünïcode ✓", c.GetText(), "own text");
            Assert.Eq(0, wire.Receives, "no receive");
        });

        t.Run("clipboard: a send is served off the loop, in UTF-8, and its fd closed", () =>
        {
            var wire = new FakeWire();
            var c = wire.Clipboard();
            c.SetText("grüße", 1u);
            var (r, w) = Pipe();
            c.OnSend(0x1000, "text/plain;charset=utf-8", w); // the clipboard owns w now
            var got = ReadAll(r, TimeSpan.FromSeconds(2)); // end of file: the writer closed w
            ClipboardPipe.Close(r);
            WaitSends(c);
            Assert.Eq("grüße", got is null ? null : Encoding.UTF8.GetString(got), "sent");

            (r, w) = Pipe();
            c.OnSend(0x999, "text/plain", w); // a source that is not ours (any more)
            got = ReadAll(r, TimeSpan.FromSeconds(1));
            ClipboardPipe.Close(r);
            Assert.Eq(0, got?.Length ?? -1, "closed at once, nothing written");
        });

        t.Run("clipboard: a reader that never reads stalls only its writer", () =>
        {
            var wire = new FakeWire();
            var c = new WaylandClipboard(wire.Hooks, wire.Ready) { SendStall = TimeSpan.FromMilliseconds(100) };
            c.SetText(new string('x', 1 << 20), 1u);
            var (r, w) = Pipe();
            var sw = Stopwatch.StartNew();
            c.OnSend(0x1000, "text/plain", w);
            Assert.True(sw.ElapsedMilliseconds < 50, "OnSend returns at once");
            WaitSends(c);
            ClipboardPipe.Close(r);
        });

        t.Run("clipboard: cancelled ends our selection, and paste then reads the other client", () =>
        {
            var wire = new FakeWire();
            var c = wire.Clipboard();
            c.SetText("ours", 1u);
            c.OnCancelled(0x1000);
            Assert.True(!c.OwnsSelection, "no longer ours");
            Assert.Eq("1000", string.Join(",", wire.DestroyedSources.Select(s => s.ToString("x"))), "source destroyed once");

            wire.Remote = (mime, fd) => new Thread(() =>
            {
                Thread.Sleep(40);
                Write(fd, "the");
                Thread.Sleep(20);
                Write(fd, "irs");
                close(fd);
            }).Start();
            var offer0x60 = Offer(c, 0x60, "text/html", "text/plain", "UTF8_STRING");
            c.OnSelection(offer0x60);
            Assert.Eq("theirs", c.GetText(), "pasted");
            Assert.Eq("receive 60 UTF8_STRING", wire.Log[^1], "asked for the best text mime");
            Assert.True(wire.Dispatches > 0, "dispatched while waiting");
        });

        t.Run("clipboard: a paste the source never answers is null after the timeout", () =>
        {
            var held = new List<int>();
            var wire = new FakeWire { Remote = (_, fd) => held.Add(fd) };
            var c = new WaylandClipboard(wire.Hooks, wire.Ready) { PasteTimeout = TimeSpan.FromMilliseconds(120) };
            var offer0x70 = Offer(c, 0x70, "text/plain");
            c.OnSelection(offer0x70);
            var sw = Stopwatch.StartNew();
            Assert.True(c.GetText() == "", "null");
            Assert.True(sw.ElapsedMilliseconds is >= 110 and < 1000, $"after {sw.ElapsedMilliseconds} ms");
            foreach (var fd in held) close(fd);
        });

        t.Run("clipboard: no text offered, or nothing selected, pastes null without a receive", () =>
        {
            var wire = new FakeWire();
            var c = wire.Clipboard();
            Assert.True(c.GetText() == "", "empty selection");
            var offer0x80 = Offer(c, 0x80, "image/png");
            c.OnSelection(offer0x80);
            Assert.True(c.GetText() == "", "image only");
            Assert.Eq(0, wire.Receives, "no receive");
        });

        t.Run("clipboard: without a serial a copy stays in-process until the selection changes", () =>
        {
            var wire = new FakeWire();
            var c = wire.Clipboard();
            c.SetText("local", null);
            Assert.Eq(0, wire.Log.Count, "nothing sent to the compositor");
            Assert.Eq("local", c.GetText(), "pasted in-process");
            var offer0x90 = Offer(c, 0x90, "text/plain");
            wire.Remote = (_, fd) => { Write(fd, "session"); close(fd); };
            c.OnSelection(offer0x90);
            Assert.Eq("session", c.GetText(), "the session's selection wins once it changes");
        });

        t.Run("clipboard: before a data device, copy is in-process and paste of nothing is null", () =>
        {
            var wire = new FakeWire { Ready = false };
            var c = wire.Clipboard();
            Assert.True(c.GetText() == "", "null");
            c.SetText("x", 5u);
            Assert.Eq("x", c.GetText(), "in-process");
            Assert.Eq(0, wire.Log.Count, "no requests");
        });

        t.Run("clipboard: a second copy destroys the first source; teardown destroys what is left", () =>
        {
            var wire = new FakeWire();
            var c = wire.Clipboard();
            c.SetText("a", 3u);
            c.SetText("b", 3u);
            Assert.Eq("1000", string.Join(",", wire.DestroyedSources.Select(s => s.ToString("x"))), "first source");
            Assert.Eq("b", c.GetText(), "latest");
            var offer0xa0 = Offer(c, 0xa0, "text/plain");
            c.OnSelection(offer0xa0);
            c.Destroy();
            Assert.Eq("1000,1001", string.Join(",", wire.DestroyedSources.Select(s => s.ToString("x"))), "both sources");
            Assert.Eq("a0", string.Join(",", wire.DestroyedOffers.Select(s => s.ToString("x"))), "the offer");
            Assert.True(c.GetText() == "" && !c.OwnsSelection, "nothing left");
        });

        // ── Live, with no surface and no selection ───────────────────────────

        t.Run("clipboard live probe: bind the data device manager and a seat, make the device, tear down", () =>
        {
            if (!WaylandWindow.IsSupported) throw new SkipException("no Wayland session");
            Probe();
        });
    }

    private static WaylandClipboard? _probe;
    private static int _probeBound;

    [UnmanagedCallersOnly]
    private static void OnGlobal(void* data, WlRegistry registry, uint name, byte* iface, uint version)
    {
        var i = WlUtf8.Read(iface)!;
        if (i is WlDataDeviceManager.InterfaceName or WlSeat.InterfaceName)
        {
            _probe!.TryBind(registry, name, i, version);
            _probeBound++;
        }
    }

    private static void Probe()
    {
        var display = WaylandNative.wl_display_connect(null);
        Assert.True(display != 0, "connect");
        var listener = WlRegistry.Listener.Create(new() { Global = &OnGlobal });
        try
        {
            // The live clipboard, with this probe's flush and dispatch. It
            // copies nothing, so it never reaches the session's selection.
            _probe = new WaylandClipboard();
            _probe.Wire.Dispatch = () => WaylandNative.wl_display_dispatch_pending(display);
            _probe.Wire.Flush = () => WaylandNative.wl_display_flush(display);
            _probeBound = 0;
            var registry = new WlDisplay(display).GetRegistry();
            registry.AddListener(listener);
            Assert.True(WaylandNative.wl_display_roundtrip(display) >= 0, "roundtrip");
            if (_probeBound < 2) throw new SkipException("the compositor has no wl_data_device_manager or wl_seat");
            Assert.True(_probe.HasDevice, "wl_data_device made on our own seat proxy");
            // The compositor would send a selection only on keyboard focus, which a client with no surface never has.
            Assert.True(WaylandNative.wl_display_roundtrip(display) >= 0, "the compositor accepted the data device");
            _probe.Destroy();
            registry.DestroyProxy();
            Assert.True(WaylandNative.wl_display_roundtrip(display) >= 0, "clean teardown");
        }
        finally
        {
            _probe = null;
            WaylandNative.wl_display_disconnect(display);
            WlRegistry.Listener.Free(listener);
        }
    }
}

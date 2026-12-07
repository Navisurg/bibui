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
/// change does, and bytes to text; the pipe reader and writer, and a send's
/// writer thread, on real pipes. One live probe binds wl_data_device_manager
/// and a seat, makes the data device and tears it down; it sets no selection
/// and reads none.
/// </summary>
internal static unsafe class ClipboardTests
{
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

    /// <summary>An offer listing <paramref name="mimes"/>, as the compositor introduces one.</summary>
    private static SelectionOffer Offer(SelectionOffers o, nint handle, params string[] mimes)
    {
        var offer = o.Introduced(handle);
        foreach (var m in mimes) SelectionOffers.MimeOffered(offer, m);
        return offer;
    }

    private static OwnSelection Own(string text, nint source) => new() { Bytes = Encoding.UTF8.GetBytes(text), Source = source };

    private static string Describe(Paste p) => p.Kind == PasteKind.Receive ? $"receive {p.Offer:x} {p.Mime}" : p.Kind.ToString();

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

        // ── The clipboard's state → what it does ─────────────────────────────

        t.Run("clipboard: a paste receives the selection's best text mime, when there is a device", () =>
        {
            var o = new SelectionOffers();
            var offer = Offer(o, 0x60, "text/html", "text/plain", "UTF8_STRING");
            o.Selection(offer);
            Assert.Eq("receive 60 UTF8_STRING", Describe(WaylandClipboard.PasteFromState(default, true, o.Current)), "receive");
            Assert.Eq("Nothing", Describe(WaylandClipboard.PasteFromState(default, false, o.Current)), "no device: nothing");
        });

        t.Run("clipboard: no text offered, or nothing selected, pastes nothing", () =>
        {
            var o = new SelectionOffers();
            Assert.Eq("Nothing", Describe(WaylandClipboard.PasteFromState(default, true, o.Current)), "empty selection");
            o.Selection(Offer(o, 0x80, "image/png"));
            Assert.Eq("Nothing", Describe(WaylandClipboard.PasteFromState(default, true, o.Current)), "image only");
        });

        t.Run("clipboard: pasting our own selection decodes our bytes, with no receive", () =>
        {
            var o = new SelectionOffers();
            // The compositor announces our own source back to us as an offer.
            o.Selection(Offer(o, 0x50, SelectionOffers.TextMimes));
            var own = Own("ünïcode ✓", 0x1000);
            own = WaylandClipboard.OwnFromSelectionChange(own);
            Assert.Eq("Own", Describe(WaylandClipboard.PasteFromState(own, true, o.Current)), "own, not received");
            Assert.Eq("ünïcode ✓", WaylandClipboard.TextFromUtf8(own.Bytes), "the text, from its one form");
        });

        t.Run("clipboard: a copy goes to the session only with a device and a serial", () =>
        {
            var copy = WaylandClipboard.CopyFromState(true, 42u);
            Assert.True(copy.ToSession && copy.Serial == 42u, "quotes the input serial");
            Assert.True(!WaylandClipboard.CopyFromState(true, null).ToSession, "no serial yet: in-process");
            Assert.True(!WaylandClipboard.CopyFromState(false, 5u).ToSession, "no device: in-process");
        });

        t.Run("clipboard: without a serial a copy stays in-process until the selection changes", () =>
        {
            var o = new SelectionOffers();
            var own = Own("local", 0);
            Assert.Eq("Own", Describe(WaylandClipboard.PasteFromState(own, true, o.Current)), "pasted in-process");
            o.Selection(Offer(o, 0x90, "text/plain"));
            own = WaylandClipboard.OwnFromSelectionChange(own);
            Assert.True(own.Bytes is null, "gave way");
            Assert.Eq("receive 90 text/plain", Describe(WaylandClipboard.PasteFromState(own, true, o.Current)), "the session's selection wins");
        });

        t.Run("clipboard: cancelled ends our selection; another source's cancel does not", () =>
        {
            var own = Own("ours", 0x1000);
            Assert.True(WaylandClipboard.OwnFromCancelled(own, 0x999).Bytes is not null, "an old source of ours: we still hold the text");
            own = WaylandClipboard.OwnFromCancelled(own, 0x1000);
            Assert.True(own.Bytes is null && own.Source == 0, "no longer ours");
        });

        t.Run("clipboard: a send writes our bytes for our source, and nothing for another", () =>
        {
            var own = Own("grüße", 0x1000);
            Assert.True(ReferenceEquals(own.Bytes, WaylandClipboard.SendFromSource(own, 0x1000)), "ours: our bytes");
            Assert.True(WaylandClipboard.SendFromSource(own, 0x999) is null, "not ours (any more): closed");
            Assert.True(WaylandClipboard.SendFromSource(default, 0x1000) is null, "we hold nothing");
        });

        t.Run("clipboard: bytes to text is UTF-8; invalid bytes become U+FFFD", () =>
        {
            Assert.Eq("grüße ✓", WaylandClipboard.TextFromUtf8(Encoding.UTF8.GetBytes("grüße ✓")), "utf-8");
            Assert.Eq("", WaylandClipboard.TextFromUtf8([]), "empty");
            Assert.Eq("a\uFFFDb", WaylandClipboard.TextFromUtf8([(byte)'a', 0xff, (byte)'b']), "invalid");
        });

        // ── A send, on a real pipe ───────────────────────────────────────────

        t.Run("clipboard: a send is served off the loop, in UTF-8, and its fd closed", () =>
        {
            var c = new WaylandClipboard { Own = Own("grüße", 0x1000) };
            try
            {
                var (r, w) = Pipe();
                c.OnSend(0x1000, w); // the clipboard owns w now
                var got = ReadAll(r, TimeSpan.FromSeconds(2)); // end of file: the writer closed w
                ClipboardPipe.Close(r);
                WaitSends(c);
                Assert.Eq("grüße", got is null ? null : Encoding.UTF8.GetString(got), "sent");

                (r, w) = Pipe();
                c.OnSend(0x999, w); // a source that is not ours (any more)
                got = ReadAll(r, TimeSpan.FromSeconds(1));
                ClipboardPipe.Close(r);
                Assert.Eq(0, got?.Length ?? -1, "closed at once, nothing written");
            }
            finally { c.Arena.Release(); }
        });

        t.Run("clipboard: a reader that never reads stalls only its writer", () =>
        {
            var c = new WaylandClipboard { Own = Own(new string('x', 1 << 20), 0x1000), SendStall = TimeSpan.FromMilliseconds(100) };
            try
            {
                var (r, w) = Pipe();
                var sw = Stopwatch.StartNew();
                c.OnSend(0x1000, w);
                Assert.True(sw.ElapsedMilliseconds < 50, "OnSend returns at once");
                WaitSends(c);
                ClipboardPipe.Close(r);
            }
            finally { c.Arena.Release(); }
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
            // The live clipboard. It copies nothing, so it never reaches the session's selection.
            _probe = new WaylandClipboard();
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
            _probe?.Arena.Release();
            _probe = null;
            WaylandNative.wl_display_disconnect(display);
            WlRegistry.Listener.Free(listener);
        }
    }
}

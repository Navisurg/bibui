using System.Runtime.InteropServices;
using Bibui.Stdlib;
using Bibui.Core;
using Bibui.Platform.Wayland;
using Bibui.Platform.Wayland.Protocol;
using Bibui.Core.Runtime;
using Bibui.Core.Runtime.Platform;
using Bibui.Raster.Skia;

namespace Bibui.WaylandTests;

/// <summary>
/// The host's logic without a compositor: the buffer pool's lists, with
/// the window's thin steps played by the test, the configure handshake as state, and the host's contract before
/// it is opened. One live probe connects to the session's compositor when there
/// is one, binds globals and draws into a real shm buffer — and creates no
/// surface, so nothing appears on screen.
/// </summary>
internal static unsafe class HostTests
{
    public static void Register(Harness t)
    {
        // ── Buffer pool ──────────────────────────────────────────────────────

        t.Run("pool: a free buffer is reused rather than allocating", () =>
        {
            var a = new FakeBuffers(depth: 3);
            int b0 = a.Take(100, 50);
            Assert.Eq(b0, a.Take(100, 50), "same buffer while it is free");
            Assert.Eq(1, a.Live.Count, "allocated");
        });

        t.Run("pool: triple buffering holds three busy buffers, then has none", () =>
        {
            var a = new FakeBuffers(depth: 3);
            for (int i = 0; i < 3; i++) a.Show(100, 50);
            Assert.Eq(3, a.Busy(), "busy");
            Assert.Eq(0, a.Take(100, 50), "none free at depth 3");
            Assert.Eq(3, a.Live.Count, "never more than depth");
        });

        t.Run("pool: double buffering alternates as the compositor releases", () =>
        {
            var a = new FakeBuffers(depth: 2);
            int first = a.Show(10, 10);
            int second = a.Show(10, 10);
            Assert.True(first != second, "two buffers");
            Assert.Eq(0, a.Take(10, 10), "both held");
            a.Released(first);
            Assert.Eq(first, a.Take(10, 10), "the released one comes back");
        });

        t.Run("pool: busy is derived from the generations: submitted and released", () =>
        {
            var a = new FakeBuffers(depth: 2);
            int b = a.Show(10, 10);
            Assert.True(BufferPool.Busy(a[b]), "submitted, not released: busy");
            a[b].ReleasedGen++; // the release callback's only write
            Assert.True(!BufferPool.Busy(a[b]), "released: free, with no list moved by the callback");
            BufferPool.Submit(ref a.Pool, a.Nodes.Nodes, b);
            Assert.True(BufferPool.Busy(a[b]), "submitted again: busy again");
        });

        t.Run("pool: extra buffers only when asked, up to the cap", () =>
        {
            var a = new FakeBuffers(depth: 2, maxExtra: 1);
            a.Show(10, 10);
            a.Show(10, 10);
            int extra = a.Take(10, 10, most: a.Pool.Depth + a.Pool.MaxExtra);
            Assert.True(extra != 0, "one extra");
            BufferPool.Submit(ref a.Pool, a.Nodes.Nodes, extra);
            Assert.Eq(0, a.Take(10, 10, most: a.Pool.Depth + a.Pool.MaxExtra), "cap reached");
        });

        t.Run("pool: a resize destroys free buffers now and busy ones once released", () =>
        {
            var a = new FakeBuffers(depth: 2);
            int busy = a.Show(100, 50);
            int free = a.Take(100, 50);
            Assert.True(busy != free, "two buffers");

            int resized = a.Take(200, 80);
            Assert.Eq(200, a[resized].Width, "new size");
            Assert.True(a.WasDestroyed(free), "the free old buffer went at once");
            Assert.True(!a.WasDestroyed(busy), "the busy one waits for its release");
            Assert.Eq(1, a.Retired(), "retired");

            a.Released(busy);
            Assert.True(a.WasDestroyed(busy), "destroyed once released");
            Assert.Eq(0, a.Retired(), "nothing retired");
            Assert.Eq(1, a.Live.Count, "only the new-size buffer is left");
        });

        t.Run("pool: retired buffers do not count against the new size's depth", () =>
        {
            var a = new FakeBuffers(depth: 2);
            a.Show(10, 10);
            a.Show(10, 10);
            a.Show(20, 20);
            Assert.True(a.Take(20, 20) != 0, "a second buffer at the new size although two old ones are held");
        });

        t.Run("pool: resizing back un-retires a held buffer of that size", () =>
        {
            var a = new FakeBuffers(depth: 2);
            int held = a.Show(10, 10);
            a.Take(20, 20);
            Assert.Eq(1, a.Retired(), "retired by the resize");
            a.Take(10, 10);
            Assert.Eq(0, a.Retired(), "back in rotation: its size matches again");
            a.Released(held);
            Assert.True(!a.WasDestroyed(held) && !BufferPool.Busy(a[held]), "kept, not destroyed, and free to draw into");
        });

        t.Run("pool: it makes nothing and destroys nothing itself", () =>
        {
            var a = new FakeBuffers(depth: 2);
            Assert.Eq(0, BufferPool.Acquire(ref a.Pool, a.Nodes.Nodes, 10, 10), "no buffer yet");
            Assert.True(BufferPool.MayMake(ref a.Pool, a.Nodes.Nodes, a.Pool.Depth), "one may be made, by the caller");
            Assert.True(a.Pool.First == 0 && a.Nodes.Count == 1, "nothing made, no node taken");
        });

        // ── The node arena ───────────────────────────────────────────────────

        t.Run("node arena: nodes are pushed one after another, and a freed node is reused, zeroed", () =>
        {
            var nodes = new NodeArena<WaylandUserData>(16 << 20);
            try
            {
                int one = nodes.New(), two = nodes.New();
                Assert.True(one == 1 && two == 2 && nodes.Count == 3, "contiguous after the nil node");
                Assert.Eq(two, nodes.IndexOf(nodes.At(two)), "a node's address names it");
                Assert.Eq(0, nodes.IndexOf(null), "null names none");
                nodes.Nodes[one].Scale = 2;
                nodes.Delete(one);
                int again = nodes.New();
                Assert.True(again == one && nodes.Nodes[again].Scale == 0 && nodes.Count == 3, "reused from the free list, zeroed; the arena did not grow");
                for (int i = 0; i < 10_000; i++) nodes.New();
                Assert.Eq(10_003, nodes.Count, "grows past any size given up front");
            }
            finally { nodes.Release(); }
        });

        // ── Configure handshake ──────────────────────────────────────────────

        t.Run("configure: nothing is pending until xdg_surface.configure completes the sequence", () =>
        {
            var c = new ToplevelConfigure();
            c.OnToplevelConfigure(800, 600, []);
            Assert.True(!c.HasPending && !c.EverConfigured, "toplevel.configure alone");
            c.OnSurfaceConfigure(7);
            Assert.True(c.HasPending && c.EverConfigured, "completed");
            var r = c.Take(100, 100, 10, 10);
            Assert.Eq(new ResolvedConfigure(800, 600, 7, ToplevelStates.None), r);
            Assert.True(!c.HasPending, "taken");
        });

        t.Run("configure: zero means keep the current size", () =>
        {
            var c = new ToplevelConfigure();
            c.OnToplevelConfigure(0, 0, []);
            c.OnSurfaceConfigure(1);
            var r = c.Take(720, 420, 10, 10);
            Assert.Eq((720, 420), (r.Width, r.Height), "kept");
            c.OnToplevelConfigure(0, 300, []);
            c.OnSurfaceConfigure(2);
            r = c.Take(720, 420, 10, 10);
            Assert.Eq((720, 300), (r.Width, r.Height), "one axis");
        });

        t.Run("configure: the minimum size holds whatever the compositor asks", () =>
        {
            var c = new ToplevelConfigure();
            c.OnToplevelConfigure(100, 50, []);
            c.OnSurfaceConfigure(3);
            var r = c.Take(720, 420, 240, 160);
            Assert.Eq((240, 160), (r.Width, r.Height), "clamped");
        });

        t.Run("configure: only the latest of several sequences is acked", () =>
        {
            var c = new ToplevelConfigure();
            c.OnToplevelConfigure(500, 400, []);
            c.OnSurfaceConfigure(10);
            c.OnToplevelConfigure(900, 700, []);
            c.OnSurfaceConfigure(11);
            var r = c.Take(1, 1, 1, 1);
            Assert.Eq(11u, r.Serial, "latest serial");
            Assert.Eq((900, 700), (r.Width, r.Height), "latest size");
            Assert.Throws<InvalidOperationException>(() => c.Take(1, 1, 1, 1));
        });

        t.Run("configure: states arrive as an array and become flags", () =>
        {
            var c = new ToplevelConfigure();
            c.OnToplevelConfigure(10, 10, [(uint)XdgToplevel.State.Activated, (uint)XdgToplevel.State.Resizing, 99]);
            c.OnSurfaceConfigure(1);
            Assert.Eq(ToplevelStates.Activated | ToplevelStates.Resizing, c.Take(1, 1, 1, 1).States, "states");
        });

        // ── The host before it is opened ─────────────────────────────────────

        t.Run("window: closed and inert until opened; Wake is a no-op", () =>
        {
            var host = new WaylandWindow();
            Assert.True(host.IsClosing, "closing before open");
            Assert.Eq(1f, host.Scale, "scale");
            Assert.Eq(KeyModifiers.None, host.HeldModifiers, "modifiers");
            Assert.Eq("", host.GetClipboardText(), "no clipboard: empty, not null");
            host.SetClipboardText("x");
            host.SetCursor(CursorShape.Text);
            host.Wake();
            // Its OS layer is bound to those same methods, and as inert.
            Assert.True(host.OS.GetClipboardText is not null && host.OS.SetClipboardText is not null
                && host.OS.SetCursor is not null && host.OS.Wake is not null, "every hook bound");
            Assert.Eq("x", host.OS.GetClipboardText!(), "the hook reads the same clipboard the method wrote");
            host.OS.SetClipboardText!("x");
            host.OS.SetCursor!(CursorShape.Text);
            host.OS.Wake!();
            var events = host.GetEvents(wait: true);
            Assert.Eq(0, events.Count, "GetEvents on a closed window returns nothing at once");
            host.Dispose(); // copes with never having opened
            Assert.Throws<ArgumentOutOfRangeException>(() => new WaylandWindow(new WaylandHostOptions { Buffers = 1 }));
        });

        // ── Live, with no surface ────────────────────────────────────────────

        t.Run("live probe: bind globals, draw a frame into a real wl_shm buffer (no surface)", () =>
        {
            if (!WaylandWindow.IsSupported) throw new SkipException("no Wayland session");
            Probe();
        });
    }

    // ── The probe ───────────────────────────────────────────────────────────

    private static WlShm _shm;
    private static int _formats;

    [UnmanagedCallersOnly]
    private static void OnGlobal(void* data, WlRegistry registry, uint name, byte* iface, uint version)
    {
        if (WlUtf8.Read(iface) == WlShm.InterfaceName) _shm = registry.Bind<WlShm>(name, 1);
    }

    [UnmanagedCallersOnly]
    private static void OnFormat(void* data, WlShm shm, WlShm.Format format)
    {
        if (format == WlShm.Format.Argb8888) _formats++;
    }

    private static void Probe()
    {
        var display = WaylandNative.wl_display_connect(null);
        Assert.True(display != 0, "connect");
        var registryListener = WlRegistry.Listener.Create(new() { Global = &OnGlobal });
        var shmListener = WlShm.Listener.Create(new() { Format = &OnFormat });
        var nodes = new NodeArena<WaylandUserData>(1 << 20);
        int made = 0;
        try
        {
            _shm = default;
            _formats = 0;
            var registry = new WlDisplay(display).GetRegistry();
            registry.AddListener(registryListener);
            Assert.True(WaylandNative.wl_display_roundtrip(display) >= 0, "roundtrip");
            Assert.True(!_shm.IsNull, "wl_shm bound through the generated generic Bind");
            _shm.AddListener(shmListener);
            Assert.True(WaylandNative.wl_display_roundtrip(display) >= 0, "roundtrip");
            Assert.Eq(1, _formats, "ARGB8888 advertised (enum-typed event)");

            // A real buffer — memfd, mmap, fd passed in create_pool — drawn
            // into by a renderer, and compared with the same frame drawn packed.
            var runtime = BibuiRuntime.Create();
            using var skia = new SkiaCpuRenderer();
            runtime.SetBuild(() =>
                {
                    var box = runtime.Box().Sized(Bibui.Core.Size.Fill, Bibui.Core.Size.Fill);
                    box.Style = new Bibui.Core.Style { BackgroundColor = Bibui.Core.UiColor.Accent, CornerRadius = 8f };
                    return box;
                },
                new WindowFrame(64, 48, 1f, 60f));
            // A node of an arena of its own: its release is written into it.
            made = nodes.New();
            (nodes.Nodes[made].Width, nodes.Nodes[made].Height) = (64, 48);
            ShmBuffer.Make(nodes, made, _shm);
            ref var buffer = ref nodes.Nodes[made];
            runtime.Step();
            skia.Draw(runtime.DrawList, ShmBuffer.Pixels(buffer));
            var shmPixels = new ReadOnlySpan<byte>((void*)buffer.Map, 64 * 48 * 4).ToArray();
            var reference = new byte[64 * 48 * 4];
            fixed (byte* p = reference) skia.Draw(runtime.DrawList, new Bibui.Core.Draw.RasterPixels((nint)p, 64, 48, 64 * 4));
            Assert.True(shmPixels.AsSpan().SequenceEqual(reference), "shm pixels equal the frame drawn packed");
            Assert.True(WaylandNative.wl_display_roundtrip(display) >= 0, "the compositor accepted pool and buffer");
            ShmBuffer.Destroy(ref buffer);
            made = 0;
            _shm.DestroyProxy();
            registry.DestroyProxy();
            Assert.True(WaylandNative.wl_display_roundtrip(display) >= 0, "clean teardown");
        }
        finally
        {
            if (made != 0) ShmBuffer.Destroy(ref nodes.Nodes[made]);
            nodes.Release();
            WaylandNative.wl_display_disconnect(display);
            WlRegistry.Listener.Free(registryListener);
            WlShm.Listener.Free(shmListener);
        }
    }
}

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
/// The host's logic without a compositor: the buffer pool against a fake
/// allocator, the configure handshake as state, and the host's contract before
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
            var a = new FakeBuffers();
            var pool = new BufferPool(depth: 3);
            var b0 = a.Take(pool, 100, 50)!;
            Assert.True(ReferenceEquals(b0, a.Take(pool, 100, 50)), "same buffer while it is free");
            Assert.Eq(1, a.Live.Count, "allocated");
        });

        t.Run("pool: triple buffering holds three busy buffers, then has none", () =>
        {
            var a = new FakeBuffers();
            var pool = new BufferPool(depth: 3);
            for (int i = 0; i < 3; i++) a.Show(pool, 100, 50);
            Assert.Eq(3, FakeBuffers.Count(pool.BusyFirst), "busy");
            Assert.True(a.Take(pool, 100, 50) is null, "none free at depth 3");
            Assert.Eq(3, a.Live.Count, "never more than depth");
        });

        t.Run("pool: double buffering alternates as the compositor releases", () =>
        {
            var a = new FakeBuffers();
            var pool = new BufferPool(depth: 2);
            var first = a.Show(pool, 10, 10);
            var second = a.Show(pool, 10, 10);
            Assert.True(!ReferenceEquals(first, second), "two buffers");
            Assert.True(a.Take(pool, 10, 10) is null, "both held");
            a.Released(pool, first);
            Assert.True(ReferenceEquals(first, a.Take(pool, 10, 10)), "the released one comes back");
        });

        t.Run("pool: extra buffers only when asked, up to the cap", () =>
        {
            var a = new FakeBuffers();
            var pool = new BufferPool(depth: 2, maxExtra: 1);
            a.Show(pool, 10, 10);
            a.Show(pool, 10, 10);
            var extra = a.Take(pool, 10, 10, most: pool.Depth + pool.MaxExtra);
            Assert.True(extra is not null, "one extra");
            pool.Submit(extra!);
            Assert.True(a.Take(pool, 10, 10, most: pool.Depth + pool.MaxExtra) is null, "cap reached");
        });

        t.Run("pool: a resize destroys free buffers now and busy ones on release", () =>
        {
            var a = new FakeBuffers();
            var pool = new BufferPool(depth: 2);
            var busy = a.Show(pool, 100, 50);
            var free = a.Take(pool, 100, 50)!;
            Assert.True(!ReferenceEquals(busy, free), "two buffers");

            var resized = a.Take(pool, 200, 80)!;
            Assert.Eq(200, resized.Width, "new size");
            Assert.True(a.WasDestroyed(free), "the free old buffer went at once");
            Assert.True(!a.WasDestroyed(busy), "the busy one waits for its release");
            Assert.Eq(1, FakeBuffers.Retired(pool), "retired");

            a.Released(pool, busy);
            Assert.True(a.WasDestroyed(busy), "destroyed on release");
            Assert.Eq(0, FakeBuffers.Retired(pool), "nothing retired");
            Assert.Eq(1, a.Live.Count, "only the new-size buffer is left");
        });

        t.Run("pool: retired buffers do not count against the new size's depth", () =>
        {
            var a = new FakeBuffers();
            var pool = new BufferPool(depth: 2);
            a.Show(pool, 10, 10);
            a.Show(pool, 10, 10);
            a.Show(pool, 20, 20);
            var n2 = a.Take(pool, 20, 20);
            Assert.True(n2 is not null, "a second buffer at the new size although two old ones are held");
        });

        t.Run("pool: resizing back un-retires a held buffer of that size", () =>
        {
            var a = new FakeBuffers();
            var pool = new BufferPool(depth: 2);
            var held = a.Show(pool, 10, 10);
            a.Take(pool, 20, 20);
            Assert.Eq(1, FakeBuffers.Retired(pool), "retired by the resize");
            a.Take(pool, 10, 10);
            Assert.Eq(0, FakeBuffers.Retired(pool), "back in rotation: its size matches again");
            a.Released(pool, held);
            Assert.True(!a.WasDestroyed(held), "kept, not destroyed");
            Assert.True(Contains(pool.FreeFirst, held), "and free to draw into");
        });

        t.Run("pool: clear destroys every buffer, busy or not", () =>
        {
            var a = new FakeBuffers();
            var pool = new BufferPool(depth: 3);
            a.Show(pool, 10, 10);
            a.Take(pool, 10, 10);
            pool.Clear();
            a.DestroyDead(pool);
            Assert.Eq(0, a.Live.Count, "everything destroyed, busy or not");
            Assert.True(pool.FreeFirst is null && pool.BusyFirst is null, "empty");
        });

        t.Run("pool: it makes nothing and destroys nothing itself; an unmade node is on no list", () =>
        {
            var pool = new BufferPool(depth: 2);
            var made = pool.Acquire(10, 10, pool.Depth)!;
            Assert.True(made.Wl.IsNull && made.Width == 10 && made.Height == 10, "handed out unmade, at the size asked");
            Assert.True(pool.FreeFirst is null && pool.BusyFirst is null, "on no list until made");
            pool.Made(made);
            Assert.True(ReferenceEquals(made, pool.FreeFirst), "made: free");
            Assert.True(ReferenceEquals(made, pool.Acquire(10, 10, pool.Depth)), "free until submitted");
            pool.Acquire(20, 20, pool.Depth);
            Assert.True(ReferenceEquals(made, pool.Dead), "a new size hands the old free one back to destroy");
        });

        t.Run("pool: a dead buffer's node is reused for the next one", () =>
        {
            var pool = new BufferPool(depth: 2);
            var first = pool.Acquire(10, 10, pool.Depth)!;
            pool.Made(first);
            pool.Acquire(20, 20, pool.Depth); // first is dead now
            var dead = Sll.Pop(ref pool.Dead)!;
            Sll.Push(ref pool.Unused, dead); // destroyed, as ShmBuffer.DestroyDead does
            var next = pool.Acquire(30, 30, pool.Depth)!;
            Assert.True(ReferenceEquals(first, next) && next.Width == 30, "the same node, at the new size");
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

    private static bool Contains(ShmBuffer? first, ShmBuffer node)
    {
        foreach (var b in Sll.Each(first)) if (ReferenceEquals(b, node)) return true;
        return false;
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
        ShmBuffer? made = null;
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
            var buffer = new ShmBuffer { Width = 64, Height = 48 }; // on no pool: its release goes nowhere
            ShmBuffer.Make(buffer, _shm);
            made = buffer;
            runtime.Step();
            skia.Draw(runtime.DrawList, buffer.Pixels);
            var shmPixels = new ReadOnlySpan<byte>((void*)buffer.Map, 64 * 48 * 4).ToArray();
            var reference = new byte[64 * 48 * 4];
            fixed (byte* p = reference) skia.Draw(runtime.DrawList, new Bibui.Core.Draw.RasterPixels((nint)p, 64, 48, 64 * 4));
            Assert.True(shmPixels.AsSpan().SequenceEqual(reference), "shm pixels equal the frame drawn packed");
            Assert.True(WaylandNative.wl_display_roundtrip(display) >= 0, "the compositor accepted pool and buffer");
            ShmBuffer.Destroy(buffer);
            made = null;
            _shm.DestroyProxy();
            registry.DestroyProxy();
            Assert.True(WaylandNative.wl_display_roundtrip(display) >= 0, "clean teardown");
        }
        finally
        {
            if (made is { } b) ShmBuffer.Destroy(b);
            WaylandNative.wl_display_disconnect(display);
            WlRegistry.Listener.Free(registryListener);
            WlShm.Listener.Free(shmListener);
        }
    }
}

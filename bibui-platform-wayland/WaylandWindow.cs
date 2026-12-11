using System.Diagnostics;
using System.Runtime.InteropServices;
using Bibui.Core;
using Bibui.Platform.Wayland.Protocol;
using Bibui.Core.Runtime.Platform;
using Bibui.Stdlib;

namespace Bibui.Platform.Wayland;

/// <summary>
/// The listener data of the window and of its parts: a handle to each, so a
/// listener's <c>void*</c> finds the object it was set for. One per object,
/// not per node (a node's listener data is its own address). The window's:
/// made once by <c>Open</c>, before the first listener is set, and freed once
/// by <c>Dispose</c>, after the connection is gone and no listener can run.
/// </summary>
internal unsafe struct PartHandles
{
    public GCHandle Window, Input, Clipboard, Scale;

    public static void* Data(GCHandle handle) => (void*)GCHandle.ToIntPtr(handle);

    /// <summary>A handle to the window and to each part, and each part told its own.</summary>
    public static PartHandles Alloc(WaylandWindow window, WaylandInput input, WaylandClipboard clipboard, WaylandScaleAndCursor scale)
    {
        var h = new PartHandles
        {
            Window = GCHandle.Alloc(window),
            Input = GCHandle.Alloc(input),
            Clipboard = GCHandle.Alloc(clipboard),
            Scale = GCHandle.Alloc(scale),
        };
        input.Data = Data(h.Input);
        clipboard.Data = Data(h.Clipboard);
        scale.Data = Data(h.Scale);
        return h;
    }

    /// <summary>Frees what <see cref="Alloc"/> made; nothing when it made nothing.</summary>
    public static void Free(ref PartHandles h)
    {
        if (!h.Window.IsAllocated) return;
        h.Window.Free();
        h.Input.Free();
        h.Clipboard.Free();
        h.Scale.Free();
        h = default;
    }
}

/// <summary>How a <see cref="WaylandWindow"/> is set up, beyond its title and size.</summary>
public sealed record WaylandHostOptions
{
    /// <summary>xdg_toplevel app id — what the compositor's window rules match. Default "bibui".</summary>
    public string AppId { get; init; } = "bibui";

    /// <summary>Minimum logical width the compositor may give the window.</summary>
    public int MinWidth { get; init; } = 240;

    /// <summary>Minimum logical height the compositor may give the window.</summary>
    public int MinHeight { get; init; } = 160;

    /// <summary>Buffers in rotation: 2 is double buffering, 3 (the default) triple.</summary>
    public int Buffers { get; init; } = 3;

    /// <summary>
    /// How long <see cref="WaylandWindow.GetEvents"/> waits for the compositor's
    /// frame callback, or for a buffer to come back, before drawing anyway. A
    /// compositor sends no frame callbacks to a window it is not showing
    /// (another workspace); the bound keeps the loop from stalling on one, at
    /// the cost of drawing a hidden window this often while it animates.
    /// </summary>
    public TimeSpan FrameWait { get; init; } = TimeSpan.FromMilliseconds(100);
}

/// <summary>
/// A window on raw Wayland: libwayland-client and the generated bindings, an
/// xdg-shell toplevel, and frames drawn on the CPU straight into wl_shm
/// buffers. No GLFW, no GL, no Silk.NET windowing. Linux under a Wayland
/// compositor only (Hyprland is the one it is built for). It knows no runtime:
/// the loop hands the runtime <see cref="Frame"/> and <see cref="Events"/>, and
/// wires <see cref="Wake"/> and the clipboard to it.
///
/// <list type="bullet">
/// <item><b>Drawing</b>: <see cref="Cpu"/> holds a free shm buffer from
/// <see cref="BeginDraw"/> to <see cref="EndDraw"/>; a renderer bound to it
/// (<c>new ManagedRenderer(window.Cpu)</c>) draws there, with no copy.
/// <c>EndDraw</c> attaches it, damages it whole, and commits it with a frame
/// callback, whether or not the renderer repainted all of it.</item>
/// <item><b>Pacing</b>: <see cref="GetEvents"/> without waiting waits for the
/// previous frame's callback, so the compositor sets the frame rate, as vsync
/// would (<see cref="PacesFrames"/>). A pending configure skips the wait: a
/// resize is drawn at once. <see cref="Frame"/>'s refresh rate is the output's
/// the window is on.</item>
/// <item><b>Buffers</b>: triple-buffered by default, each tracked from commit
/// to wl_buffer.release (<see cref="BufferPool"/>); a resize retires
/// the old ones as the compositor lets go of them.</item>
/// <item><b>Configure</b>: the xdg handshake is state
/// (<see cref="ToplevelConfigure"/>); the new size is in <see cref="Frame"/>,
/// <see cref="OnRefresh"/> draws it, and the serial is acked just before the
/// commit of the first frame drawn for it.</item>
/// <item><b>Ping/pong</b> is answered inside dispatch, which runs while
/// <see cref="GetEvents"/> waits, for events or for the compositor, so a busy
/// or hidden window never trips the compositor's not-responding check.</item>
/// <item><b>Wake</b> is an eventfd polled beside the display's fd.</item>
/// </list>
///
/// <para>Input, the clipboard, and HiDPI and cursors are parts of the window,
/// each a field of it that binds its own globals when the registry offers
/// them (<see cref="OnGlobal"/> asks each in turn). Input
/// (<see cref="WaylandInput"/>) adds to the window's queue, and its key-repeat
/// timerfd is polled by <see cref="Pump"/> beside the display; the clipboard
/// is <see cref="WaylandClipboard"/>; scale and the cursor are
/// <see cref="WaylandScaleAndCursor"/>, which input tells of the pointer.</para>
///
/// <code>
/// using var window = WaylandWindow.Open(new("My app", 960, 640));
/// runtime.OS = window.OS;
/// window.OnRefresh = runtime.RequestFrame;
/// using var managed = new ManagedRenderer(window.Cpu);
/// while (!window.IsClosing)
/// {
///     bool idle = runtime.FramesRequested == 0 &amp;&amp; window.Events.Count == 0;
///     var events = window.GetEvents(wait: idle);
///     if (runtime.FramesRequested == 0 &amp;&amp; events.Count == 0) continue;
///     runtime.ConsumeFrame();
///     runtime.BeginBuild(window.Frame, events);
///     // ... build ...
///     runtime.EndBuild();
///     WaylandWindow.BeginDraw(window);
///     managed.Draw(runtime.DrawList);
///     WaylandWindow.EndDraw(window);
/// }
/// </code>
///
/// <para>Scale (<see cref="WaylandScaleAndCursor"/>): the buffer is
/// round(logical × scale) at the compositor's preferred fractional scale, shown
/// at the logical size through wp_viewport; positions stay logical.</para>
/// </summary>
public sealed unsafe class WaylandWindow : IDisposable
{
    private readonly WaylandHostOptions _options;

    /// <summary>
    /// The shm buffer this frame is drawn into, from <see cref="BeginDraw"/>
    /// to <see cref="EndDraw"/>: for a renderer bound to it. Buffers are
    /// in rotation, so it holds a different one from frame to frame.
    /// </summary>
    public Bibui.Core.Draw.CpuTarget Cpu { get; } = new();

    // The buffer Cpu points at, between BeginDraw and EndDraw; 0 when every
    // buffer was the compositor's and Cpu points at memory nothing shows.
    private int _drawing;

    /// <summary>
    /// What the keyboard and mouse did since the last frame, in order, handed over
    /// from the listeners' queue by <see cref="GetEvents"/>. The loop hands it to
    /// the runtime (<c>runtime.BeginBuild(window.Frame, window.Events)</c>), which empties it.
    /// </summary>
    public readonly List<WindowEvent> Events = [];

    // Connection and globals
    private nint _display;
    private WlRegistry _registry;
    private WlCompositor _compositor;
    private WlShm _shm;
    private XdgWmBase _wmBase;
    private ZxdgDecorationManagerV1 _decorationManager;

    // The window
    private WlSurface _surface;
    private XdgSurface _xdgSurface;
    private XdgToplevel _toplevel;
    private ZxdgToplevelDecorationV1 _decoration;
    private WlCallback _frameCallback;

    // Every Wayland object the platform tracks (buffers, outputs, offers, our
    // source) is a node on this arena, from connecting to Dispose; its
    // listener data is its node's address. Null without a connection.
    private NodeArena<WaylandUserData>? _nodes;
    private BufferPool _pool;

    // The platform's worker: serves the clipboard's sends off this loop. Made
    // when the window connects, stopped by Dispose.
    private WaylandWorker? _worker;

    // What the compositor asked for, and what is drawn.
    private ToplevelConfigure _configure = new();
    private uint? _ackSerial;
    private int _logicalW, _logicalH;

    // A frame the window owes: a configure to answer, a new size or scale, a
    // frame that found no buffer free. OnRefresh is called for it from GetEvents.
    private bool _redraw;
    private PartHandles _handles;
    private int _wakeFd = -1;
    private volatile bool _open;
    private bool _closing;
    private Exception? _listenerError;

    // Everything that happened, queued by listeners during dispatch and handed
    // over by WaitEvents to Events. Listeners do nothing else.
    private readonly List<WindowEvent> _queue = [];

    // The window's parts. Each binds its own globals; the clipboard makes its
    // data device on input's seat once both are bound (OnGlobal).
    private readonly WaylandScaleAndCursor _scale = new();
    private readonly WaylandInput _input;
    private readonly WaylandClipboard _clipboard = new();

    internal WaylandWindow(WaylandHostOptions? options = null)
    {
        _options = options ?? new WaylandHostOptions();
        if (_options.Buffers is < 2 or > 4) throw new ArgumentOutOfRangeException(nameof(options), "Buffers must be 2, 3 or 4");
        // Input adds to the queue, and tells the cursor of its pointer's life and enters.
        _input = new WaylandInput(_queue, _scale);
        OS = new OSWindow
        {
            GetClipboardText = GetClipboardText,
            SetClipboardText = SetClipboardText,
            SetCursor = SetCursor,
            Wake = Wake,
        };
    }

    /// <summary>
    /// This window's OS layer, bound once here to its own methods: what the app
    /// hands the runtime (<c>runtime.OS = window.OS</c>).
    /// </summary>
    public readonly OSWindow OS;

    // ── The clipboard ────────────────────────────────────────────────────────────

    /// <summary>
    /// The serial of the latest input event the seat delivered to this window
    /// (wl_keyboard.enter / key, wl_pointer.button), or 0 before any: the
    /// input's. The clipboard needs it for wl_data_device.set_selection, which
    /// a compositor ignores without a recent serial. Until there is one, a copy
    /// stays in-process.
    /// </summary>
    internal uint LastInputSerial => _input.LastSerial;

    /// <summary>True when this process can reach a Wayland compositor: libwayland-client loads and WAYLAND_DISPLAY is set.</summary>
    public static bool IsSupported =>
        OperatingSystem.IsLinux()
        && !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"))
        && WaylandNative.IsAvailable;

    /// <summary>Framebuffer size in physical px.</summary>
    public int FramebufferWidth => FramebufferSize(_logicalW, _logicalH, _scale120).W;

    /// <inheritdoc cref="FramebufferWidth"/>
    public int FramebufferHeight => FramebufferSize(_logicalW, _logicalH, _scale120).H;

    /// <summary>Physical px per logical px: the scale the frame is drawn at.</summary>
    public float Scale => SurfaceScale.ToFactor(_scale120);

    /// <summary>The refresh rate of the output the window is on, in Hz; 60 when the compositor told none.</summary>
    public float RefreshRate => _scale.RefreshHz is > 0f and var hz ? hz : 60f;

    /// <summary>This frame's window, for <c>runtime.BeginBuild(window.Frame, window.Events)</c>.</summary>
    public WindowFrame Frame => new(Math.Max(1, FramebufferWidth), Math.Max(1, FramebufferHeight), Scale, RefreshRate);

    /// <summary>
    /// True: <see cref="GetEvents"/> without waiting waits for the compositor's
    /// frame callback, which paces the loop as vsync would, so the loop needs no
    /// sleep of its own.
    /// </summary>
    public bool PacesFrames => true;

    /// <summary>
    /// Called from <see cref="GetEvents"/> when the window must be drawn without
    /// input asking: a configure to answer, a new size or scale, a frame that was
    /// drawn and not shown. The app's frame, or a request for one
    /// (<c>runtime.RequestFrame</c>).
    /// </summary>
    public Action? OnRefresh { get; set; }

    /// <summary>True once the compositor or <see cref="Close"/> has asked the window to close.</summary>
    public bool IsClosing => _closing || !_open;

    /// <summary>The modifiers held now, asked of the keyboard rather than accumulated.</summary>
    public KeyModifiers HeldModifiers => _input.HeldModifiers;

    /// <summary>
    /// The selection's text now; empty when it holds none, no text, or the
    /// read failed or timed out. Another client's text is read here, a step at
    /// a time, pumping the display between steps so the compositor's pings are
    /// answered. A failure of the connection or of a listener during that pump
    /// is thrown, as <see cref="GetEvents"/> throws it.
    /// </summary>
    public string GetClipboardText()
    {
        var paste = WaylandClipboard.PasteFromState(_clipboard.Own, _clipboard.HasDevice, _clipboard.Selection);
        if (paste.Kind == PasteKind.Own) return WaylandClipboard.TextFromUtf8(OwnSelection.Bytes(_clipboard.Own));
        if (paste.Kind == PasteKind.Nothing) return "";
        var read = _clipboard.BeginReceive(paste);
        if (read.Fd < 0) return "";
        try
        {
            PipeStatus status;
            while ((status = ClipboardPipe.Read(ref read, _clipboard.Arena)) == PipeStatus.Waiting) Pump(0);
            return status == PipeStatus.Done ? WaylandClipboard.TextFromUtf8(_clipboard.Arena.Span(ClipboardPipe.Bytes(read, _clipboard.Arena))) : "";
        }
        finally { ClipboardPipe.Close(read.Fd); }
    }

    /// <summary>Takes the selection with <paramref name="text"/>, offered as UTF-8 text.</summary>
    public void SetClipboardText(ReadOnlySpan<char> text)
    {
        _clipboard.SetText(text, LastInputSerial);
        if (_display != 0) WaylandNative.wl_display_flush(_display);
    }
    /// <summary>Shows <paramref name="shape"/> while the pointer is over the window.</summary>
    public void SetCursor(CursorShape shape) => _scale.SetCursor(shape, _input.Pointer, _input.Frame);

    // ── Open / Shutdown ──────────────────────────────────────────────────────

    internal void Open(PlatformWindowOptions options)
    {
        if (_open) throw new InvalidOperationException("The window is already open.");
        _closing = false;
        _listenerError = null;
        _configure = new ToplevelConfigure();
        _scale120 = SurfaceScale.One;
        _queue.Clear();
        _handles = PartHandles.Alloc(this, _input, _clipboard, _scale);
        void* data = PartHandles.Data(_handles.Window);

        _display = WaylandNative.wl_display_connect(null);
        if (_display == 0)
            throw new InvalidOperationException("wl_display_connect failed: no Wayland compositor (is WAYLAND_DISPLAY set?)");
        if (_wakeFd < 0)
        {
            // One per host for its whole life, never closed: Wake may run on
            // any thread at any time, and a closed fd number can be reused.
            _wakeFd = Libc.eventfd(0, Libc.EFD_CLOEXEC | Libc.EFD_NONBLOCK);
            if (_wakeFd < 0) throw new InvalidOperationException($"eventfd failed: errno {Libc.Errno}");
        }

        // The stores, before the registry announces outputs; the worker, before a copy can reach the session.
        // 64 MiB of address space, a few KiB touched: only touched pages are committed.
        _nodes = new NodeArena<WaylandUserData>(64 << 20);
        _pool = new BufferPool { Depth = _options.Buffers, MaxExtra = 2 };
        _scale.Nodes = _nodes;
        _clipboard.Nodes = _nodes;
        _worker = WaylandWorker.Make();
        WaylandWorker.Start(_worker);
        _clipboard.Worker = _worker;

        _registry = new WlDisplay(_display).GetRegistry();
        _registry.AddListener(RegistryListener, data);
        Roundtrip(); // globals → binds
        if (_compositor.IsNull || _shm.IsNull || _wmBase.IsNull)
            throw new InvalidOperationException("The compositor lacks wl_compositor, wl_shm or xdg_wm_base.");

        _surface = _compositor.CreateSurface();
        _scale.Attach(_compositor, _shm, _surface); // scale listeners and the viewport
        _xdgSurface = _wmBase.GetXdgSurface(_surface);
        _xdgSurface.AddListener(XdgSurfaceListener, data);
        _toplevel = _xdgSurface.GetToplevel();
        _toplevel.AddListener(ToplevelListener, data);
        _toplevel.SetTitle(options.Title);
        _toplevel.SetAppId(_options.AppId);
        _toplevel.SetMinSize(_options.MinWidth, _options.MinHeight);
        if (!_decorationManager.IsNull)
        {
            _decoration = _decorationManager.GetToplevelDecoration(_toplevel);
            _decoration.SetMode(ZxdgToplevelDecorationV1.Mode.ServerSide);
        }

        // Asked for, before the first configure: a tiling compositor decides
        // otherwise, and a zero in the configure means "keep this".
        _logicalW = Math.Max(options.Width, _options.MinWidth);
        _logicalH = Math.Max(options.Height, _options.MinHeight);
        _scale.SurfaceSized(_logicalW, _logicalH, _scale120); // the viewport's destination, before the first configure
        _open = true;

        // The initial commit, with no buffer, asks for the first configure;
        // nothing may be attached before it arrives.
        _surface.Commit();
        var deadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 5;
        while (!_configure.EverConfigured && !_closing)
        {
            if (Stopwatch.GetTimestamp() > deadline)
                throw new InvalidOperationException("The compositor sent no configure within 5 s.");
            Pump(100);
        }
        ApplyConfigure();
    }

    /// <summary>Destroys the window and disconnects from the compositor.</summary>
    public void Dispose()
    {
        _open = false;
        try
        {
            if (_display != 0)
            {
                // Every buffer goes, busy or not: the surface is going away.
                for (int b; _nodes is not null && (b = _pool.First) != 0;)
                {
                    Dll.Remove(_nodes.Nodes, ref _pool.First, ref _pool.Last, b);
                    ShmBuffer.Destroy(ref _nodes.Nodes[b]);
                }
                if (!_frameCallback.IsNull) _frameCallback.DestroyProxy();
                if (!_decoration.IsNull) _decoration.Destroy();
                if (!_toplevel.IsNull) _toplevel.Destroy();
                if (!_xdgSurface.IsNull) _xdgSurface.Destroy();
                if (!_surface.IsNull) _surface.Destroy();
                _clipboard.Destroy();
                _input.Destroy();
                _scale.Destroy();
                if (!_decorationManager.IsNull) _decorationManager.Destroy();
                if (!_wmBase.IsNull) _wmBase.Destroy();
                if (!_shm.IsNull) _shm.DestroyProxy();
                if (!_compositor.IsNull) _compositor.DestroyProxy();
                if (!_registry.IsNull) _registry.DestroyProxy();
                WaylandNative.wl_display_flush(_display);
                WaylandNative.wl_display_disconnect(_display);
            }
        }
        finally
        {
            _display = 0;
            _drawing = 0;
            // Text copied without a connection is the clipboard's; with one, the worker's until it stops.
            _clipboard.Disown();
            if (_worker is not null) WaylandWorker.Stop(_worker);
            _clipboard.Worker = _worker = null;
            _clipboard.Nodes = null;
            _scale.Nodes = null;
            _pool = default;
            _nodes?.Release();
            _nodes = null;
            _frameCallback = default; _decoration = default; _toplevel = default; _xdgSurface = default; _surface = default;
            _decorationManager = default; _wmBase = default; _shm = default; _compositor = default; _registry = default;
            _ackSerial = null;
            UnmapUnshown();
            _clipboard.Arena.Release();
            _clipboard.Arena = default;
            PartHandles.Free(ref _handles);
            _input.Data = _clipboard.Data = _scale.Data = null;
        }
    }

    // ── The loop ─────────────────────────────────────────────────────────────

    /// <summary>
    /// Takes what the compositor has queued into <see cref="Events"/> and returns
    /// them. With <paramref name="wait"/>, for when nothing else is happening, it
    /// first waits until something does: input, a configure, a
    /// <see cref="Wake"/> (from any thread), or the window closing. Without, a
    /// frame is wanted: it waits until the compositor wants one too (the last
    /// frame's callback), and takes a configure that came meanwhile, so the frame
    /// is built at the size it will be shown at. A resize is not an event: it is
    /// in <see cref="Frame"/>, and <see cref="OnRefresh"/> is called for it.
    /// </summary>
    public List<WindowEvent> GetEvents(bool wait)
    {
        if (_display == 0) return Events;
        bool haveWork = !wait || _queue.Count > 0 || _configure.HasPending || _closing || ScaleChanged || _redraw;
        _clipboard.BeginFrame();
        Pump(haveWork ? 0 : -1);
        ApplyConfigure();
        if (ScaleChanged && _configure.EverConfigured) ApplySize(); // moved to an output of another scale
        if (!wait) WaitForCompositor();
        Events.AddRange(_queue);
        _queue.Clear();
        if (_redraw)
        {
            _redraw = false;
            OnRefresh?.Invoke();
        }
        return Events;
    }

    /// <summary>Makes a waiting <see cref="GetEvents"/> return. Safe from any thread.</summary>
    public void Wake()
    {
        int fd = _wakeFd;
        if (!_open || fd < 0) return;
        ulong one = 1;
        Libc.write(fd, &one, sizeof(ulong)); // EAGAIN when the counter is full: already awake
    }

    /// <summary>Asks the window to close: <see cref="IsClosing"/> turns true.</summary>
    public void Close()
    {
        _closing = true;
        Wake();
    }

    // ── A frame's buffer ─────────────────────────────────────────────────────

    /// <summary>
    /// Waits until the compositor wants a frame, and takes a configure that came
    /// meanwhile, so the frame is built at the size it will be shown at. Nothing
    /// to wait for when there is nothing to draw into (closing, not configured yet).
    /// </summary>
    private void WaitForCompositor()
    {
        if (_display == 0 || _closing || _nodes is null || !_configure.EverConfigured) return;

        // Pace: draw when the compositor wants a frame. A configure waiting to
        // be acked does not wait — the new size should appear at once.
        if (!_frameCallback.IsNull && _ackSerial is null)
        {
            WaitFor(Until.FrameCallback);
            ApplyConfigure();
            if (!_frameCallback.IsNull)
            {
                // Not shown (another workspace), or the compositor is slow:
                // stop waiting for this callback and draw anyway.
                _frameCallback.DestroyProxy();
                _frameCallback = default;
            }
        }
    }

    /// <summary>
    /// Takes a free buffer and points <see cref="Cpu"/> at it. When every buffer
    /// is still the compositor's (or the window is closing), <see cref="Cpu"/> is
    /// memory of the window's own that nothing shows, the commit is skipped, and
    /// the window owes a frame again (<see cref="OnRefresh"/>): the frame is drawn,
    /// never dropped half-way.
    /// </summary>
    internal void AcquireBuffer()
    {
        _drawing = _nodes is null || _closing ? 0 : Acquire(_pool.Depth);
        if (_drawing == 0 && _nodes is not null && !_closing)
        {
            WaitFor(Until.FreeBuffer);
            _drawing = Acquire(_pool.Depth + _pool.MaxExtra);
        }
        if (_closing) _drawing = 0;
        if (_drawing == 0)
        {
            Cpu.Pixels = Unshown(FramebufferWidth, FramebufferHeight);
            _redraw = true;
            return;
        }
        Cpu.Pixels = ShmBuffer.Pixels(_nodes!.Nodes[_drawing]);
    }

    // A free buffer of the frame's size; else, while fewer than most of that
    // size are busy, a new one; else 0. Retired buffers the compositor has let
    // go of are destroyed on the way.
    private int Acquire(int most)
    {
        var nodes = _nodes!;
        int buffer = BufferPool.Acquire(ref _pool, nodes.Nodes, FramebufferWidth, FramebufferHeight);
        for (int retired; (retired = BufferPool.TakeRetired(ref _pool, nodes.Nodes)) != 0;)
        {
            ShmBuffer.Destroy(ref nodes.Nodes[retired]);
            nodes.Delete(retired);
        }
        if (buffer != 0 || !BufferPool.MayMake(ref _pool, nodes.Nodes, most)) return buffer;
        buffer = nodes.New();
        (nodes.Nodes[buffer].Width, nodes.Nodes[buffer].Height) = (_pool.Width, _pool.Height);
        try { ShmBuffer.Make(nodes, buffer, _shm); }
        catch { nodes.Delete(buffer); throw; }
        BufferPool.Made(ref _pool, nodes.Nodes, buffer);
        return buffer;
    }

    // Memory the size of a frame that is drawn into and not shown: what a
    // renderer gets when no buffer is free. Mapped per frame size, unmapped
    // with the window; the GC never sees it.
    private nint _unshownMap;
    private nuint _unshownSize;
    private Bibui.Core.Draw.RasterPixels Unshown(int w, int h)
    {
        w = Math.Max(1, w); h = Math.Max(1, h);
        nuint size = (nuint)w * (nuint)h * 4;
        if (size != _unshownSize)
        {
            UnmapUnshown();
            nint map = Libc.mmap(0, size, Libc.PROT_READ | Libc.PROT_WRITE, Libc.MAP_PRIVATE | Libc.MAP_ANONYMOUS, -1, 0);
            if (map == Libc.MAP_FAILED) throw new InvalidOperationException($"mmap failed: errno {Libc.Errno}");
            _unshownMap = map;
            _unshownSize = size;
        }
        return new Bibui.Core.Draw.RasterPixels(_unshownMap, w, h, w * 4);
    }

    private void UnmapUnshown()
    {
        if (_unshownMap != 0) Libc.munmap(_unshownMap, _unshownSize);
        _unshownMap = 0;
        _unshownSize = 0;
    }


    /// <summary>Shows the buffer <see cref="AcquireBuffer"/> took: acks a configure, attaches, damages and commits. Nothing when it took none.</summary>
    internal void Commit()
    {
        int drawn = _drawing;
        if (drawn == 0 || _display == 0 || _nodes is null) return;
        _drawing = 0;
        ref var buffer = ref _nodes.Nodes[drawn];
        if (_ackSerial is uint serial)
        {
            _xdgSurface.AckConfigure(serial);
            _ackSerial = null;
        }
        _surface.Attach(new WlBuffer(buffer.Proxy), 0, 0);
        // The whole buffer is damaged on every commit. The compositor's copy
        // of it costs less than finding which pixels changed would.
        if (_surface.Version >= WlSurface.DamageBufferSince) _surface.DamageBuffer(0, 0, buffer.Width, buffer.Height);
        else _surface.Damage(0, 0, _logicalW, _logicalH);
        _frameCallback = _surface.Frame();
        _frameCallback.AddListener(FrameListener, PartHandles.Data(_handles.Window));
        _surface.Commit();
        BufferPool.Submit(ref _pool, _nodes.Nodes, drawn);
        WaylandNative.wl_display_flush(_display);
    }

    // ── Configure ────────────────────────────────────────────────────────────

    /// <summary>
    /// Resolves a completed configure: the new size is taken, the window owes a
    /// frame (a configure of the same size, a focus change say, is still answered
    /// with a commit), and the serial waits to be acked by the commit that shows
    /// it. Runs on the loop, never inside dispatch.
    /// </summary>
    private void ApplyConfigure()
    {
        if (!_configure.HasPending) return;
        var c = _configure.Take(_logicalW, _logicalH, _options.MinWidth, _options.MinHeight);
        _ackSerial = c.Serial;
        bool resized = c.Width != _logicalW || c.Height != _logicalH;
        _logicalW = c.Width;
        _logicalH = c.Height;
        if (resized || ScaleChanged) ApplySize();
        _redraw = true;
    }

    // ── Buffer size and scale ─────────────────────────────────────────────────
    // The one place the framebuffer is sized. Logical size from the configure,
    // scale from WaylandScaleAndCursor (fractional, else integer, else 1); the
    // buffer is round(logical × scale), derived from the two, and presented at
    // the logical size through the viewport, which is told on every change of
    // either and takes it with the next commit. A change owes a frame.

    private uint _scale120 = SurfaceScale.One;

    private bool ScaleChanged => _scale.Wanted120 != _scale120;

    /// <summary>The buffer for a logical size at a scale in 120ths.</summary>
    internal static (int W, int H) FramebufferSize(int logicalW, int logicalH, uint scale120) =>
        (SurfaceScale.Physical(logicalW, scale120), SurfaceScale.Physical(logicalH, scale120));

    private void ApplySize()
    {
        bool scaleChanged = ScaleChanged;
        _scale120 = _scale.Wanted120;
        _scale.SurfaceSized(_logicalW, _logicalH, _scale120);
        if (scaleChanged) _scale.OnScaleApplied(_input.Pointer, _input.Frame);
        _redraw = true;
    }

    // ── Dispatch ─────────────────────────────────────────────────────────────

    /// <summary>
    /// One round of libwayland's prepare_read / poll / read_events / dispatch,
    /// waiting at most <paramref name="timeoutMs"/> (-1: until something
    /// arrives) on the display and the wake fd. Waits not at all when events
    /// were already queued.
    /// </summary>
    private void Pump(int timeoutMs)
    {
        int dispatched = 0;
        while (WaylandNative.wl_display_prepare_read(_display) != 0)
            dispatched += Check(WaylandNative.wl_display_dispatch_pending(_display));
        if (dispatched > 0 || _closing) timeoutMs = 0;

        short displayEvents = Libc.POLLIN;
        if (WaylandNative.wl_display_flush(_display) < 0 && Libc.Errno == Libc.EAGAIN)
            displayEvents |= Libc.POLLOUT; // the socket is full: wake when it drains

        var fds = stackalloc Libc.PollFd[3];
        fds[0] = new Libc.PollFd { Fd = WaylandNative.wl_display_get_fd(_display), Events = displayEvents };
        fds[1] = new Libc.PollFd { Fd = _wakeFd, Events = Libc.POLLIN };
        // The key-repeat timer, so a repeat runs on this thread (-1, ignored by poll, while there is none).
        fds[2] = new Libc.PollFd { Fd = _input.RepeatFd, Events = Libc.POLLIN };
        int n = Libc.poll(fds, 3, timeoutMs);
        if (n > 0 && (fds[0].Revents & Libc.POLLIN) != 0) Check(WaylandNative.wl_display_read_events(_display));
        else WaylandNative.wl_display_cancel_read(_display);
        if (n > 0 && (fds[1].Revents & Libc.POLLIN) != 0)
        {
            ulong drained;
            Libc.read(_wakeFd, &drained, sizeof(ulong));
        }
        Check(WaylandNative.wl_display_dispatch_pending(_display));
        _clipboard.TakeSourceEvents(); // what our source's callbacks wrote: sends to the worker, a cancel
        if (n > 0 && (fds[2].Revents & Libc.POLLIN) != 0) _input.OnRepeatTimer();

        if (_listenerError is { } e)
        {
            _listenerError = null;
            throw new InvalidOperationException("A Wayland event handler failed.", e);
        }
    }

    // What WaitFor waits for, besides the window closing: Reached says when.
    private enum Until { FrameCallback, FreeBuffer }

    private bool Reached(Until until) => _closing || until switch
    {
        Until.FrameCallback => _frameCallback.IsNull || _configure.HasPending,
        _ => _nodes is null || BufferPool.Acquire(ref _pool, _nodes.Nodes, FramebufferWidth, FramebufferHeight) != 0,
    };

    /// <summary>Dispatches until <paramref name="until"/> is reached or <see cref="WaylandHostOptions.FrameWait"/> has passed.</summary>
    private void WaitFor(Until until)
    {
        long deadline = Stopwatch.GetTimestamp() + (long)(_options.FrameWait.TotalSeconds * Stopwatch.Frequency);
        while (!Reached(until))
        {
            long left = (deadline - Stopwatch.GetTimestamp()) * 1000 / Stopwatch.Frequency;
            if (left <= 0) return;
            Pump((int)Math.Min(left, int.MaxValue));
        }
    }

    private void Roundtrip() => Check(WaylandNative.wl_display_roundtrip(_display));

    private int Check(int rc)
    {
        if (rc >= 0) return rc;
        int err = _display == 0 ? 0 : WaylandNative.wl_display_get_error(_display);
        _closing = true;
        throw new InvalidOperationException($"The Wayland connection failed: {Marshal.GetPInvokeErrorMessage(err)} (errno {err}).");
    }

    // ── Listeners ────────────────────────────────────────────────────────────
    // Static [UnmanagedCallersOnly] functions in tables built once per process.
    // The data pointer is a GCHandle to the host. They record what happened,
    // send what the protocol requires at once (pong), and nothing else.

    private static WaylandWindow Host(void* data) => (WaylandWindow)GCHandle.FromIntPtr((nint)data).Target!;

    private static readonly WlRegistry.Listener* RegistryListener =
        WlRegistry.Listener.Create(new() { Global = &OnGlobal, GlobalRemove = &OnGlobalRemove });
    private static readonly XdgWmBase.Listener* WmBaseListener =
        XdgWmBase.Listener.Create(new() { Ping = &OnPing });
    private static readonly XdgSurface.Listener* XdgSurfaceListener =
        XdgSurface.Listener.Create(new() { Configure = &OnSurfaceConfigure });
    private static readonly XdgToplevel.Listener* ToplevelListener =
        XdgToplevel.Listener.Create(new() { Configure = &OnToplevelConfigure, Close = &OnClose, ConfigureBounds = &OnConfigureBounds });
    private static readonly WlCallback.Listener* FrameListener =
        WlCallback.Listener.Create(new() { Done = &OnFrameDone });

    [UnmanagedCallersOnly]
    private static void OnGlobal(void* data, WlRegistry registry, uint name, byte* ifacePtr, uint version)
    {
        var h = Host(data);
        try
        {
            var iface = WlUtf8.Read(ifacePtr)!;
            switch (iface)
            {
                case WlCompositor.InterfaceName:
                    h._compositor = registry.Bind<WlCompositor>(name, Math.Min(version, 6u));
                    return;
                case WlShm.InterfaceName:
                    h._shm = registry.Bind<WlShm>(name, 1);
                    return;
                case XdgWmBase.InterfaceName:
                    h._wmBase = registry.Bind<XdgWmBase>(name, Math.Min(version, XdgWmBase.InterfaceVersion));
                    h._wmBase.AddListener(WmBaseListener, data);
                    return;
                case ZxdgDecorationManagerV1.InterfaceName:
                    h._decorationManager = registry.Bind<ZxdgDecorationManagerV1>(name, 1);
                    return;
            }
            // The window's parts; the clipboard's device needs input's seat, whichever came first.
            if (!h._clipboard.TryBind(registry, name, iface, version) && !h._input.TryBind(registry, name, iface, version))
                h._scale.TryBind(registry, name, iface, version);
            h._clipboard.MakeDevice(h._input.Seat);
        }
        catch (Exception e) { h._listenerError ??= e; }
    }

    [UnmanagedCallersOnly]
    private static void OnGlobalRemove(void* data, WlRegistry registry, uint name)
    {
        var h = Host(data);
        try
        {
            if (h._input.IsSeat(name)) h._clipboard.DropDevice(); // before input releases the seat it is on
            h._input.OnGlobalRemove(name);
            h._scale.OnGlobalRemove(name);
        }
        catch (Exception e) { h._listenerError ??= e; }
    }

    [UnmanagedCallersOnly]
    private static void OnPing(void* data, XdgWmBase wmBase, uint serial) => wmBase.Pong(serial);

    [UnmanagedCallersOnly]
    private static void OnSurfaceConfigure(void* data, XdgSurface surface, uint serial) =>
        Host(data)._configure.OnSurfaceConfigure(serial);

    [UnmanagedCallersOnly]
    private static void OnToplevelConfigure(void* data, XdgToplevel toplevel, int width, int height, WlArray* states) =>
        Host(data)._configure.OnToplevelConfigure(width, height, states->As<uint>());

    [UnmanagedCallersOnly]
    private static void OnConfigureBounds(void* data, XdgToplevel toplevel, int width, int height) =>
        Host(data)._configure.OnConfigureBounds(width, height);

    [UnmanagedCallersOnly]
    private static void OnClose(void* data, XdgToplevel toplevel) => Host(data)._closing = true;

    [UnmanagedCallersOnly]
    private static void OnFrameDone(void* data, WlCallback callback, uint time)
    {
        var h = Host(data);
        if (h._frameCallback == callback) h._frameCallback = default;
        callback.DestroyProxy(); // done is a destructor event
    }

    // ── The module: open, then bracket every frame's drawing ────────────────

    /// <summary>
    /// Opens a window: connects, makes the toplevel and waits for its first
    /// configure, so <see cref="Frame"/> has its size.
    /// </summary>
    public static WaylandWindow Open(PlatformWindowOptions options, WaylandHostOptions? wayland = null)
    {
        var window = new WaylandWindow(wayland);
        try { window.Open(options); }
        catch { window.Dispose(); throw; }
        return window;
    }

    /// <summary>
    /// Points <see cref="Cpu"/> at a free <c>wl_shm</c> buffer, to draw this
    /// frame into: after the build, before the renderer draws.
    /// </summary>
    public static void BeginDraw(WaylandWindow window) => window.AcquireBuffer();

    /// <summary>Shows what was drawn into <see cref="Cpu"/>: attaches, damages and commits the buffer.</summary>
    public static void EndDraw(WaylandWindow window) => window.Commit();
}

using System.Diagnostics;
using System.Runtime.InteropServices;
using Bibui.Core;
using Bibui.Gl;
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
}

/// <summary>What the window does with the frame that waits (<see cref="WaylandWindow.PresentStepFor"/>).</summary>
internal enum PresentStep
{
    /// <summary>Nothing now: no frame waits to be swapped, the compositor has not answered the last swap, or the window is closing.</summary>
    Skip,

    /// <summary>Swap it: the compositor has answered every swap, or a configure waits to be acked.</summary>
    Show,
}

/// <summary>
/// A frame's way to the screen, as three generations (rule S6), each at most
/// one ahead of the next: <see cref="ProducedGen"/>, the app has drawn a
/// frame; <see cref="SwapGen"/>, the window has swapped it; and
/// <see cref="ShownGen"/>, the compositor has answered that swap with its
/// <c>wl_surface.frame</c> callback, its ask for the next frame. A frame waits
/// to be shown while <see cref="ProducedGen"/> and <see cref="ShownGen"/>
/// differ (<see cref="FrameWaits"/>); when they are equal the compositor has
/// used the last one. <see cref="SwapGen"/> tells the two kinds of waiting
/// apart: drawn and not swapped is swapped on the compositor's ask; swapped
/// and not answered waits for it.
///
/// <para><b>Who writes what.</b> <see cref="ProducedGen"/>: the loop, in
/// <c>Present</c> (<see cref="Drawn"/>). <see cref="SwapGen"/>: the loop, after
/// a swap that succeeded and asked for its callback (<see cref="AfterSwap"/>),
/// in <c>Present</c> or, on the compositor's ask, in <c>GetEvents</c>.
/// <see cref="ShownGen"/>: that callback's <c>done</c> listener
/// (<see cref="Answered"/>, P15: its data is the window); or the loop, in the
/// one place a pending callback is dropped (<see cref="Answered"/> too). All
/// run on the loop's thread, inside dispatch or beside it.</para>
///
/// <para><b>The guarantees that keep them in step.</b> (1) A frame drawn while
/// one already waits replaces it in the framebuffer and counts nothing more,
/// so at most one frame waits to be swapped. (2) At most one callback is
/// pending: one is asked for only with a swap, and <see cref="SwapGen"/> counts
/// it only when that swap succeeded; a failed swap counts nothing, and its
/// request, never committed, is destroyed. (3) A pending callback the window
/// drops (a frame shown for a configure before the last was answered, or
/// <c>Dispose</c>) counts as answered then, so nothing waits for an answer that
/// cannot come.</para>
/// </summary>
internal struct FramePacing
{
    public uint ProducedGen; // the loop's (Present)
    public uint SwapGen;     // the loop's (a swap)
    public uint ShownGen;    // the done listener's, or the loop's when it drops the pending callback

    /// <summary>Whether a frame the app drew is not yet shown: unswapped, or swapped and unanswered.</summary>
    public static bool FrameWaits(in FramePacing p) => p.ProducedGen != p.ShownGen;

    /// <summary>Whether a callback is pending: a swap not yet answered.</summary>
    public static bool Pending(in FramePacing p) => p.SwapGen != p.ShownGen;

    /// <summary>Counts a frame <c>Present</c> drew, unless one already waits to be swapped.</summary>
    public static void Drawn(ref FramePacing p)
    {
        if (p.ProducedGen == p.SwapGen) p.ProducedGen++;
    }

    /// <summary>
    /// Counts a swap of the frame that waits: only when it succeeded, having
    /// asked for its callback. Nothing may be pending then (the pending
    /// callback, if any, was dropped first).
    /// </summary>
    public static void AfterSwap(ref FramePacing p, bool succeeded)
    {
        if (!succeeded) return;
        Debug.Assert(!Pending(p), "a swap with a frame callback still pending: two would be pending");
        Debug.Assert(p.ProducedGen != p.SwapGen, "a swap with no frame drawn for it");
        p.SwapGen++;
    }

    /// <summary>
    /// The pending callback is answered (<c>done</c>) or dropped. Never past
    /// <see cref="SwapGen"/>: an answer with nothing pending breaks a
    /// guarantee, is asserted, and counts nothing.
    /// </summary>
    public static void Answered(ref FramePacing p)
    {
        Debug.Assert(Pending(p), "a frame callback answered with none pending");
        if (Pending(p)) p.ShownGen++;
    }
}

/// <summary>
/// A window on raw Wayland: libwayland-client and the generated bindings, an
/// xdg-shell toplevel, and frames presented on the GPU through EGL and OpenGL.
/// No GLFW, no Silk.NET, no Skia. Linux under a Wayland compositor only
/// (Hyprland is the one it is built for). It knows no runtime: the loop hands
/// the runtime <see cref="Frame"/> and <see cref="Events"/>, and wires
/// <see cref="Wake"/> and the clipboard to it.
///
/// <list type="bullet">
/// <item><b>Drawing</b>: <see cref="Gl"/> is the window's GL framebuffer, on
/// an OpenGL ES 3.0 context made with the window (<see cref="EglWindow"/>). A renderer
/// bound to it draws there between <see cref="BeginDraw"/> and
/// <see cref="EndDraw"/> (the swap, which attaches the driver's buffer and
/// commits). The context is current on the loop's thread from <c>Open</c> on,
/// and <see cref="Gl"/> is sized when the window's size or scale changes.</item>
/// <item><b>Presenting</b>: the compositor asks for a frame with the
/// <c>wl_surface.frame</c> callback of the last swap. A frame drawn before the
/// ask waits in <see cref="Gl"/> and is swapped when it comes, with no build
/// (<see cref="PresentStepFor"/>); a frame drawn after it, or for a configure,
/// is swapped at once. <see cref="FrameWaits"/> says a frame is not yet shown,
/// so the loop holds a frame the build asked for (an animation's next) until
/// the ask, and draws at the compositor's pace. Nothing waits for the
/// compositor to build: <see cref="GetEvents"/> dispatches and returns, and the
/// swap interval is 0. A hidden window gets no callbacks: it builds for input
/// and outside requests, and shows nothing until it is shown.</item>
/// <item><b>Configure</b>: the xdg handshake is state
/// (<see cref="ToplevelConfigure"/>); the new size is in <see cref="Frame"/>,
/// <see cref="OnRefresh"/> draws it, and the serial is acked just before the
/// commit of the first frame drawn for it.</item>
/// <item><b>Ping/pong</b> is answered inside dispatch, which runs in every
/// <see cref="GetEvents"/>, so a busy or hidden window never trips the
/// compositor's not-responding check.</item>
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
/// using var renderer = new GlRenderer(window.Gl);
/// while (!window.IsClosing)
/// {
///     // Input or an outside request draws at once; the build's own request
///     // (an animation's next frame) once the last frame is shown.
///     bool Owed() => window.Events.Count > 0 || runtime.RequestedFromOutside
///         || runtime.FramesRequested > 0 &amp;&amp; !window.FrameWaits;
///     window.GetEvents(wait: !Owed());
///     if (!Owed()) continue;
///     runtime.ConsumeFrame();
///     runtime.BeginBuild(window.Frame, window.Events);
///     // ... build ...
///     runtime.EndBuild();
///     WaylandWindow.BeginDraw(window);
///     renderer.Draw(runtime.DrawList);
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
    /// The window's GL framebuffer (the default one, 0), on its EGL context: for
    /// a renderer bound to it. Its loader is libEGL's <c>eglGetProcAddress</c>;
    /// <see cref="BeginDraw"/> keeps its size the framebuffer's. Set by
    /// <see cref="Open(PlatformWindowOptions, WaylandHostOptions?)"/>.
    /// </summary>
    public readonly GlTarget Gl = new();

    // The window's EGL objects: made by Open once the first configure has
    // sized the window, destroyed by Dispose before the surface. The loop's.
    private EglWindow _egl;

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
    private XdgWmBase _wmBase;
    private ZxdgDecorationManagerV1 _decorationManager;

    // The window
    private WlSurface _surface;
    private XdgSurface _xdgSurface;
    private XdgToplevel _toplevel;
    private ZxdgToplevelDecorationV1 _decoration;
    private WlCallback _frameCallback;

    // Every Wayland object the platform tracks (outputs, offers, our source)
    // is a WaylandUserData node on this arena, which holds nothing else, from
    // connecting to Dispose; its listener data is its node's address. The
    // window's: it makes and releases it, and the scale and the clipboard push
    // their nodes on it and keep their own free lists. The zero arena without
    // a connection.
    private Arena _nodes;

    // The platform's worker: serves the clipboard's sends off this loop. Made
    // when the window connects, stopped by Dispose.
    private WaylandWorker? _worker;

    // What the compositor asked for, and what is drawn.
    private ToplevelConfigure _configure = new();
    private uint? _ackSerial;
    private int _logicalW, _logicalH;

    // A frame the window owes: a configure to answer, a new size or scale.
    // OnRefresh is called for it from GetEvents.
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
        // Input adds to the queue, and tells the cursor of its pointer's life and enters.
        _input = new WaylandInput(_queue, _scale);
        _clipboard.Events = _queue;
        OS = new OSWindow
        {
            GetClipboardText = GetClipboardText,
            GetClipboardTypes = GetClipboardTypes,
            GetDropTypes = GetDropTypes,
            GetDropText = GetDropText,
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

    /// <summary>
    /// True when this process can reach a Wayland compositor and present on it:
    /// WAYLAND_DISPLAY is set, and libwayland-client, libwayland-egl and libEGL
    /// load. Whether EGL has what the window needs is checked when it opens.
    /// </summary>
    public static bool IsSupported =>
        OperatingSystem.IsLinux()
        && !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"))
        && WaylandNative.IsAvailable
        && EglWindow.IsAvailable;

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
    /// Called from <see cref="GetEvents"/> when the window must be drawn without
    /// input asking: a configure to answer, a new size or scale. It draws the
    /// frame, or asks the loop for one (<c>runtime.RequestFrame</c>); the window
    /// never draws a frame itself.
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
        return ReceiveText(paste);
    }

    // Another client's text, read through a pipe within the paste's timeout.
    private string ReceiveText(in Paste paste)
    {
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

    /// <summary>
    /// The types the selection offers now, in the order its owner listed them,
    /// as the compositor announced them: no round trip. While the selection is
    /// our own text, the text types we offer it as.
    /// </summary>
    public ReadOnlySpan<string> GetClipboardTypes()
        => WaylandClipboard.TypesFromState(_clipboard.Own, _clipboard.SelectionTypes);

    /// <summary>The types the drag over the window offers, as its enter listed them.</summary>
    public ReadOnlySpan<string> GetDropTypes() => _clipboard.DropTypes;

    /// <summary>The last drop's text, read as it was dropped.</summary>
    public string GetDropText() => _clipboard.DropText;

    // After dispatch, never in it: the read dispatches while it waits. It is
    // finished with or without text: it was accepted.
    private void ReceiveDrop()
    {
        var dropped = WaylandUserData.Nodes(_clipboard.Nodes)[_clipboard.Offers.Dropped];
        var paste = WaylandClipboard.DropFromOffer(dropped, _clipboard.DropTypes);
        _clipboard.DropText = ReceiveText(paste);
        var offer = new WlDataOffer(dropped.Proxy);
        if (offer.Version >= WlDataOffer.FinishSince) offer.Finish();
        _clipboard.DropRead();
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

        // The nodes, before the registry announces outputs; the worker, before a copy can reach the session.
        // 64 MiB of address space, a few KiB touched: only touched pages are committed.
        _nodes = Arena.Create(64 << 20);
        _nodes.Push<WaylandUserData>(1); // slot 0: the nil node
        _scale.Nodes = _nodes;
        _clipboard.Nodes = _nodes;
        _worker = WaylandWorker.Make();
        WaylandWorker.Start(_worker);
        _clipboard.Worker = _worker;

        _registry = new WlDisplay(_display).GetRegistry();
        _registry.AddListener(RegistryListener, data);
        Roundtrip(); // globals → binds
        if (_compositor.IsNull || _wmBase.IsNull)
            throw new InvalidOperationException("The compositor lacks wl_compositor or xdg_wm_base.");

        _surface = _compositor.CreateSurface();
        _scale.Attach(_compositor, _surface); // scale listeners and the viewport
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

        // EGL on the surface, at the size the configure gave: nothing is
        // attached until the first swap. Checked here, once: a machine whose
        // EGL lacks what the window needs fails at this entry, saying what.
        _egl = EglWindow.Open(_display, _surface, FramebufferWidth, FramebufferHeight);
        Gl.GetProcAddress = EglContext.Loader();
        Gl.Framebuffer = 0;
        Gl.StencilBits = EglContext.StencilBits;
        (Gl.Width, Gl.Height) = (FramebufferWidth, FramebufferHeight);
    }

    /// <summary>Destroys the window and disconnects from the compositor.</summary>
    public void Dispose()
    {
        _open = false;
        try
        {
            if (_display != 0)
            {
                // EGL goes before the surface it is on. Whatever was made on its
                // context (a renderer's textures) went before the window did.
                EglWindow.Destroy(ref _egl);
                if (FramePacing.Pending(_pacing)) DropPendingCallback();
                if (!_decoration.IsNull) _decoration.Destroy();
                if (!_toplevel.IsNull) _toplevel.Destroy();
                if (!_xdgSurface.IsNull) _xdgSurface.Destroy();
                if (!_surface.IsNull) _surface.Destroy();
                _clipboard.Destroy();
                _input.Destroy();
                _scale.Destroy();
                if (!_decorationManager.IsNull) _decorationManager.Destroy();
                if (!_wmBase.IsNull) _wmBase.Destroy();
                if (!_compositor.IsNull) _compositor.DestroyProxy();
                if (!_registry.IsNull) _registry.DestroyProxy();
                WaylandNative.wl_display_flush(_display);
                WaylandNative.wl_display_disconnect(_display);
            }
        }
        finally
        {
            _display = 0;
            _egl = default;
            _swapError = 0;
            _pacing = default;
            (Gl.GetProcAddress, Gl.Width, Gl.Height) = (0, 0, 0);
            // Text copied without a connection is the clipboard's; with one, the worker's until it stops.
            _clipboard.Disown();
            if (_worker is not null) WaylandWorker.Stop(_worker);
            _clipboard.Worker = _worker = null;
            // The parts' lists and free lists name slots on the arena: they go with it.
            _clipboard.Nodes = _scale.Nodes = default;
            _clipboard.Offers = default;
            _scale.State = default;
            _nodes.Release();
            _nodes = default;
            _frameCallback = default; _decoration = default; _toplevel = default; _xdgSurface = default; _surface = default;
            _decorationManager = default; _wmBase = default; _compositor = default; _registry = default;
            _ackSerial = null;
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
    /// <see cref="Wake"/> (from any thread), the compositor's frame callback,
    /// or the window closing. Without, it dispatches what has come and returns:
    /// it never waits for the compositor. A frame callback that came is the
    /// compositor's ask: a frame that waits is swapped, with no build, or else
    /// <see cref="FrameWaits"/> turns false. It takes a configure that came, so
    /// the frame is built at the size it will be shown at. A resize is not an
    /// event: it is in <see cref="Frame"/>, and <see cref="OnRefresh"/> is
    /// called for it.
    /// </summary>
    public List<WindowEvent> GetEvents(bool wait)
    {
        if (_display == 0) return Events;
        if (_swapError != 0)
        {
            int error = _swapError;
            _swapError = 0;
            throw new InvalidOperationException($"eglSwapBuffers failed: EGL error 0x{error:X4}. Nothing was shown.");
        }
        bool haveWork = !wait || _queue.Count > 0 || _configure.HasPending || _closing || ScaleChanged || _redraw;
        _clipboard.BeginFrame(taken: Events.Count == 0);
        Pump(haveWork ? 0 : -1);
        // The compositor's ask: a frame that waits is shown, before a configure
        // that came resizes the framebuffer it was drawn at.
        ShowWaiting();
        ApplyConfigure();
        if (ScaleChanged && _configure.EverConfigured) ApplySize(); // moved to an output of another scale
        if (_clipboard.Offers.Dropped != 0) ReceiveDrop();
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

    // ── A frame ──────────────────────────────────────────────────────────────

    // ── When a frame is shown ───────────────────────────────────────────────

    // A frame's way to the screen as three generations; see FramePacing for
    // who writes each and the guarantees that keep them in step.
    // _frameCallback is the one pending callback's proxy (null when none is),
    // kept so it can be dropped.
    private FramePacing _pacing;

    /// <summary>
    /// A frame the app drew is not shown yet: it waits for the compositor's
    /// ask, or was swapped and the compositor has not answered. A frame the
    /// build asks for waits until this is false; on Wayland the frame callback
    /// makes it so, and ends a waiting <see cref="GetEvents"/>.
    /// </summary>
    public bool FrameWaits => FramePacing.FrameWaits(_pacing);

    /// <summary>
    /// Whether the window swaps the frame that waits, from the generations,
    /// whether a configure waits to be acked, and whether the window is
    /// closing. Asked when a frame is drawn and when the compositor answers. A
    /// frame waits for the compositor's answer to the last swap, so a hidden
    /// window, which gets none, swaps nothing; a configure is answered at once.
    /// A closing frame is drawn and not shown.
    /// </summary>
    internal static PresentStep PresentStepFor(uint producedGen, uint swapGen, uint shownGen,
        bool configureToAck, bool closing) =>
        closing || producedGen == swapGen ? PresentStep.Skip
        : configureToAck || swapGen == shownGen ? PresentStep.Show
        : PresentStep.Skip;

    /// <summary>
    /// Hands the window what was drawn into <see cref="Gl"/>: it is shown now
    /// if the compositor has answered the last swap or a configure waits to be
    /// acked, else it waits in <see cref="Gl"/>, where a read-back sees it, for
    /// the compositor's answer (<see cref="GetEvents"/>). Nothing without EGL
    /// (closed, or never opened).
    /// </summary>
    internal void Present()
    {
        if (_display == 0 || _egl.Surface == 0) return;
        FramePacing.Drawn(ref _pacing);
        ShowWaiting();
    }

    /// <summary>
    /// Swaps the frame that waits, when <see cref="PresentStepFor"/> says so:
    /// acks a configure, asks for the next frame callback, and swaps, which
    /// attaches the driver's buffer, damages it and commits the surface with
    /// all of that.
    /// </summary>
    private void ShowWaiting()
    {
        if (PresentStepFor(_pacing.ProducedGen, _pacing.SwapGen, _pacing.ShownGen,
            _ackSerial is not null, _closing) == PresentStep.Skip) return;
        if (_ackSerial is uint serial)
        {
            _xdgSurface.AckConfigure(serial);
            _ackSerial = null;
        }
        // At most one pending callback: a frame shown for a configure before
        // the last was answered drops that one first, counted as answered.
        if (FramePacing.Pending(_pacing)) DropPendingCallback();
        // The one place a frame callback is asked for: for the commit this swap makes.
        var callback = _surface.Frame();
        callback.AddListener(FrameListener, PartHandles.Data(_handles.Window));
        int error = EglWindow.Swap(_egl);
        bool swapped = error == EglContext.Success;
        if (swapped) _frameCallback = callback;
        else
        {
            // Nothing was committed, so this request will never be answered: it
            // is destroyed and counts nothing. GetEvents throws the error.
            _swapError = error;
            callback.DestroyProxy();
        }
        FramePacing.AfterSwap(ref _pacing, swapped);
        WaylandNative.wl_display_flush(_display);
    }

    // The one place a pending frame callback is dropped: destroyed, and counted
    // as answered, so nothing waits for it.
    private void DropPendingCallback()
    {
        if (!_frameCallback.IsNull) _frameCallback.DestroyProxy();
        _frameCallback = default;
        FramePacing.Answered(ref _pacing);
    }

    // The EGL error of the last swap, 0 when it showed the frame. Written by
    // Present, thrown and cleared by the next GetEvents (rule C6): a failed
    // swap is a failure of the window, as a lost connection is.
    private int _swapError;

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
        // The driver's next buffer, and the GL target a renderer reads, at the
        // derived size. Before EGL exists (the first configure, in Open) there
        // is nothing to resize, and Open makes it at this size.
        EglWindow.Resize(_egl, FramebufferWidth, FramebufferHeight);
        (Gl.Width, Gl.Height) = (FramebufferWidth, FramebufferHeight);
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
        // Only the pending callback is alive: one the window dropped was destroyed and gets no done.
        if (h._frameCallback == callback)
        {
            h._frameCallback = default;
            FramePacing.Answered(ref h._pacing);
        }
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
    /// Opens this frame's drawing into <see cref="Gl"/>, after the build and
    /// before the renderer draws. There is nothing to do on Wayland: the
    /// context is current on the loop's thread from <c>Open</c> to
    /// <c>Dispose</c>, nothing unbinds it, and <see cref="Gl"/> is sized when
    /// the window's size or scale changes. It stays so the drawing is
    /// bracketed the same way on every platform.
    /// </summary>
    public static void BeginDraw(WaylandWindow window) { }

    /// <summary>Shows what was drawn into <see cref="Gl"/>: swaps, with the frame's configure ack and frame callback.</summary>
    public static void EndDraw(WaylandWindow window) => window.Present();
}

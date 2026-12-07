using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Bibui.Core;
using Bibui.Platform.Wayland.Protocol;
using Bibui.Core.Runtime.Platform;
using Bibui.Stdlib;

namespace Bibui.Platform.Wayland;

// HiDPI and cursors.
//
// Coordinates. Everything the window reports is logical — surface-local, the
// same units xdg_toplevel.configure sizes the window in, and what the Silk host
// reports. wl_pointer's surface_x/surface_y already are that: with a viewport
// the surface is the logical size whatever the buffer is, so input passes them
// through unscaled. Only the buffer is physical: round(logical × scale).

/// <summary>
/// Scale arithmetic in wp_fractional_scale_v1's unit, 120ths: 150 is 1.25.
/// An integer scale from the fallbacks is n × 120.
/// </summary>
internal static class SurfaceScale
{
    public const uint One = 120;

    public static float ToFactor(uint scale120) => scale120 / (float)One;

    /// <summary>
    /// Physical pixels for a logical extent: round half away from zero, as the
    /// protocol asks. The runtime sizes its frame by the same function
    /// (<see cref="WindowFrame.PhysicalSize"/>), so the buffer the host draws
    /// into and the frame the runtime lays out are always the same size.
    /// </summary>
    public static int Physical(int logical, uint scale120) => WindowFrame.PhysicalSize(logical, ToFactor(scale120));
}

/// <summary>
/// An output (a monitor) the compositor announced: its scale and refresh rate
/// as it last said (0: not said yet). A node of <see cref="ScaleState"/>:
/// whether the window's surface is on it is which list it is on.
/// </summary>
internal struct Output : IDllNode<Output>
{
    public int Next, Prev;

    public WlOutput Wl;

    public uint Name; // the registry's, which a global's removal names

    public int Scale;
    public int RefreshMilliHz;

    public static ref int NextOf(ref Output node) => ref node.Next;
    public static ref int PrevOf(ref Output node) => ref node.Prev;
}

/// <summary>The outputs' nodes; slot 0 is the nil node.</summary>
[InlineArray(ScaleState.Capacity)]
internal struct OutputNodes
{
    private Output _node;
}

/// <summary>
/// Which scale the surface wants, from whatever the compositor offers, best first:
/// <list type="number">
/// <item>wp_fractional_scale_v1.preferred_scale (needs wp_viewporter to present it);</item>
/// <item>wl_surface.preferred_buffer_scale (wl_surface v6), an integer;</item>
/// <item>the largest wl_output.scale among the outputs the surface is on;</item>
/// <item>1.</item>
/// </list>
/// And the refresh rate of those outputs (<see cref="RefreshHz"/>), which the
/// compositor's frame callbacks pace the window at.
///
/// <para>The outputs are struct nodes in the state itself, on the window's
/// arena, on one of two lists: <b>entered</b>, the ones the surface is on, and
/// <b>elsewhere</b>; a removed one goes on <b>unused</b>, to be reused. An
/// output's listener data is its node's <see cref="ListenerData"/> record. The wanted
/// scale and the refresh rate are derived from the entered list each time they
/// are asked. Pure state: the listeners feed it, the host reads
/// <see cref="Wanted120"/> and <see cref="RefreshHz"/>.</para>
/// </summary>
internal unsafe struct ScaleState
{
    /// <summary>
    /// Room for 63 outputs at once: monitors plugged in now (an unplugged one's
    /// node is reused). Past that an output is not bound, and the scale
    /// ignores it.
    /// </summary>
    public const int Capacity = 64;

    // What the compositor prefers; 0 while it has said nothing (or nonsense).
    public uint Fractional;
    public int PreferredBuffer;

    public int EnteredFirst, EnteredLast;
    public int ElsewhereFirst, ElsewhereLast;
    public int Unused;

    public OutputNodes Nodes;

    /// <summary>One per node, beside the state on its arena: a bound output's listener data.</summary>
    public ListenerData* Listeners;

    public static ScaleState* Push(Arena arena)
    {
        var state = ListenerData.PushStore<ScaleState>(arena);
        state->Listeners = ListenerData.Push(arena, state, Capacity);
        Span<Output> nodes = state->Nodes;
        for (int i = Capacity - 1; i > 0; i--) Sll.Push(nodes, ref state->Unused, i);
        return state;
    }

    public static void OnFractional(ref ScaleState s, uint scale120) => s.Fractional = scale120;
    public static void OnPreferredBufferScale(ref ScaleState s, int factor) => s.PreferredBuffer = Math.Max(0, factor);

    /// <summary>A node for a new output, elsewhere; 0 when there is no room.</summary>
    public static int AddOutput(ref ScaleState s, WlOutput wl, uint name)
    {
        Span<Output> nodes = s.Nodes;
        int output = Sll.Pop(nodes, ref s.Unused);
        if (output == 0) return 0;
        nodes[output] = new Output { Wl = wl, Name = name };
        Dll.PushBack(nodes, ref s.ElsewhereFirst, ref s.ElsewhereLast, output);
        return output;
    }

    public static void OnOutputScale(ref Output output, int factor) => output.Scale = Math.Max(1, factor);

    /// <summary>wl_output.mode: only the current mode says what the output runs at.</summary>
    public static void OnOutputMode(ref Output output, bool current, int refreshMilliHz)
    {
        if (current && refreshMilliHz > 0) output.RefreshMilliHz = refreshMilliHz;
    }

    /// <summary>The surface entered <paramref name="output"/>. Again is nothing.</summary>
    public static void OnEnter(ref ScaleState s, int output)
    {
        if (IsEntered(ref s, output)) return;
        Span<Output> nodes = s.Nodes;
        Dll.Remove(nodes, ref s.ElsewhereFirst, ref s.ElsewhereLast, output);
        Dll.PushBack(nodes, ref s.EnteredFirst, ref s.EnteredLast, output);
    }

    /// <summary>The surface left <paramref name="output"/>. Leaving one it is not on is nothing.</summary>
    public static void OnLeave(ref ScaleState s, int output)
    {
        if (!IsEntered(ref s, output)) return;
        Span<Output> nodes = s.Nodes;
        Dll.Remove(nodes, ref s.EnteredFirst, ref s.EnteredLast, output);
        Dll.PushBack(nodes, ref s.ElsewhereFirst, ref s.ElsewhereLast, output);
    }

    /// <summary>The output was unplugged: off its list, its node kept for reuse.</summary>
    public static void OnOutputGone(ref ScaleState s, int output)
    {
        Span<Output> nodes = s.Nodes;
        if (IsEntered(ref s, output)) Dll.Remove(nodes, ref s.EnteredFirst, ref s.EnteredLast, output);
        else Dll.Remove(nodes, ref s.ElsewhereFirst, ref s.ElsewhereLast, output);
        Sll.Push(nodes, ref s.Unused, output);
    }

    /// <summary>The output the registry calls <paramref name="name"/>; 0 when none is.</summary>
    public static int OutputNamed(ref ScaleState s, uint name)
    {
        Span<Output> nodes = s.Nodes;
        foreach (int o in Sll.Each(nodes, s.EnteredFirst)) if (nodes[o].Name == name) return o;
        foreach (int o in Sll.Each(nodes, s.ElsewhereFirst)) if (nodes[o].Name == name) return o;
        return 0;
    }

    private static bool IsEntered(ref ScaleState s, int output)
    {
        foreach (int o in Sll.Each<Output>(s.Nodes, s.EnteredFirst)) if (o == output) return true;
        return false;
    }

    public static uint Wanted120(ref ScaleState s)
    {
        if (s.Fractional > 0) return s.Fractional;
        if (s.PreferredBuffer > 0) return (uint)s.PreferredBuffer * SurfaceScale.One;
        int max = 0;
        Span<Output> nodes = s.Nodes;
        foreach (int o in Sll.Each(nodes, s.EnteredFirst)) max = Math.Max(max, nodes[o].Scale);
        return max > 0 ? (uint)max * SurfaceScale.One : SurfaceScale.One;
    }

    /// <summary>
    /// The fastest refresh rate among the outputs the surface is on, in Hz; 0
    /// while none is known (not shown yet, or the compositor sent no mode).
    /// </summary>
    public static float RefreshHz(ref ScaleState s)
    {
        int max = 0;
        Span<Output> nodes = s.Nodes;
        foreach (int o in Sll.Each(nodes, s.EnteredFirst)) max = Math.Max(max, nodes[o].RefreshMilliHz);
        return max / 1000f;
    }
}

/// <summary>bibui's <see cref="CursorShape"/> in cursor-shape-v1 and in an XCursor theme.</summary>
internal static class CursorShapes
{
    public static WpCursorShapeDeviceV1.Shape ToProtocol(CursorShape shape) => shape switch
    {
        CursorShape.Pointer          => WpCursorShapeDeviceV1.Shape.Pointer,
        CursorShape.Text             => WpCursorShapeDeviceV1.Shape.Text,
        CursorShape.Crosshair        => WpCursorShapeDeviceV1.Shape.Crosshair,
        CursorShape.ResizeHorizontal => WpCursorShapeDeviceV1.Shape.EwResize,
        CursorShape.ResizeVertical   => WpCursorShapeDeviceV1.Shape.NsResize,
        CursorShape.ResizeAll        => WpCursorShapeDeviceV1.Shape.Move,
        CursorShape.NotAllowed       => WpCursorShapeDeviceV1.Shape.NotAllowed,
        CursorShape.Wait             => WpCursorShapeDeviceV1.Shape.Wait,
        _                            => WpCursorShapeDeviceV1.Shape.Default,
    };

    /// <summary>Theme names to try, CSS name first (what current themes ship), then the X11 legacy name.</summary>
    public static (string Css, string Legacy) ThemeNames(CursorShape shape) => shape switch
    {
        CursorShape.Pointer          => ("pointer", "hand2"),
        CursorShape.Text             => ("text", "xterm"),
        CursorShape.Crosshair        => ("crosshair", "cross"),
        CursorShape.ResizeHorizontal => ("ew-resize", "sb_h_double_arrow"),
        CursorShape.ResizeVertical   => ("ns-resize", "sb_v_double_arrow"),
        CursorShape.ResizeAll        => ("move", "fleur"),
        CursorShape.NotAllowed       => ("not-allowed", "crossed_circle"),
        CursorShape.Wait             => ("wait", "watch"),
        _                            => ("default", "left_ptr"),
    };
}

/// <summary>
/// A cursor to show: <see cref="Shape"/> under the serial of the pointer's
/// latest enter. The zero value shows nothing.
/// </summary>
internal struct CursorShow
{
    public bool Show;
    public uint Serial;
    public CursorShape Shape;
}

/// <summary>
/// When to show a cursor. Wayland lets a client set the pointer's image only
/// with the serial of the enter that brought the pointer in, and the image
/// is undefined after an enter until the client sets one — so every enter
/// shows the wanted shape, and a change while inside shows it again with the
/// same serial. Outside the window nothing is shown. Whether the pointer is
/// inside, and its enter's serial, are the pointer's (<see cref="PointerFrame"/>):
/// each call is given them. Each returns what to show, which the caller sends
/// however the compositor lets it.
/// </summary>
internal sealed class CursorState
{
    public CursorShape Wanted;

    // What was shown since the pointer's latest enter: read only while it is inside.
    private CursorShape _shown;

    public CursorShow Enter(uint serial)
    {
        _shown = Wanted;
        return new CursorShow { Show = true, Serial = serial, Shape = Wanted };
    }

    public CursorShow Set(CursorShape shape, bool inside, uint enterSerial)
    {
        Wanted = shape;
        if (!inside || _shown == shape) return default;
        _shown = shape;
        return new CursorShow { Show = true, Serial = enterSerial, Shape = shape };
    }

    /// <summary>The wanted shape again, while inside — the scale the theme was loaded at changed.</summary>
    public CursorShow Reshow(bool inside, uint enterSerial)
    {
        if (!inside) return default;
        _shown = Wanted;
        return new CursorShow { Show = true, Serial = enterSerial, Shape = Wanted };
    }
}

/// <summary>libwayland-cursor: XCursor themes as wl_shm buffers. Only the fallback uses it.</summary>
internal static unsafe partial class WaylandCursorNative
{
    public const string Library = "libwayland-cursor.so.0";

    /// <summary>True when libwayland-cursor can be loaded on this machine: asked once.</summary>
    public static readonly bool IsAvailable = NativeLibrary.TryLoad(Library, out _);

    [StructLayout(LayoutKind.Sequential)]
    public struct Image
    {
        public uint Width, Height, HotspotX, HotspotY, Delay;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Cursor
    {
        public uint ImageCount;
        public Image** Images;
        public byte* Name;
    }

    /// <summary><paramref name="name"/>: NUL-terminated UTF-8, or empty for the default theme.</summary>
    [LibraryImport(Library)] public static partial nint wl_cursor_theme_load(ReadOnlySpan<byte> name, int size, nint shm);
    [DllImport(Library, ExactSpelling = true)] public static extern void wl_cursor_theme_destroy(nint theme);
    [LibraryImport(Library)] public static partial Cursor* wl_cursor_theme_get_cursor(nint theme, ReadOnlySpan<byte> name);
    [DllImport(Library, ExactSpelling = true)] public static extern nint wl_cursor_image_get_buffer(Image* image);
}

/// <summary>How the window's cursor reaches the compositor.</summary>
internal enum CursorRoute
{
    /// <summary>No pointer yet, or no way to set one: the compositor's cursor stays.</summary>
    None,

    /// <summary>cursor-shape-v1: the compositor draws the shape from its own theme, at its own scale.</summary>
    ShapeDevice,

    /// <summary>The XCursor theme through libwayland-cursor, on a cursor surface of our own.</summary>
    Theme,
}

/// <summary>
/// HiDPI and cursors.
///
/// <para><b>Scale.</b> Binds wp_fractional_scale_manager_v1 and wp_viewporter,
/// and wl_output for the integer fallback; listens on the window's surface
/// (<see cref="Attach"/>) for preferred_scale, preferred_buffer_scale and
/// enter/leave. The host reads <see cref="Wanted120"/>, sizes its buffers
/// round(logical × scale), and calls <see cref="SurfaceSized"/> whenever the
/// logical size or the scale changes, so the next commit also says how they
/// map onto the surface: wp_viewport.set_destination(logical) with buffer
/// scale 1, or — without a viewporter — wl_surface.set_buffer_scale(n).
/// A fractional scale is only taken when it can be presented, i.e. with a
/// viewporter.</para>
///
/// <para><b>Cursor.</b> Binds wp_cursor_shape_manager_v1. The pointer, and
/// whether it is inside, are input's: it is passed to each call that shows a
/// cursor (<see cref="AttachPointer"/>, <see cref="OnPointerEnter"/>, the
/// host's <see cref="SetCursor"/>). <see cref="CursorState"/> says what to
/// show and <see cref="RouteFor"/> how: without cursor-shape the
/// XCursor theme is drawn instead, loaded at XCURSOR_SIZE × the integer scale
/// above the surface's and shown at that buffer scale so it is sharp (first
/// frame only, no animation); without libwayland-cursor either, nothing is set
/// and the compositor's cursor stays.</para>
/// </summary>
internal sealed unsafe class WaylandScaleAndCursor
{
    private WpFractionalScaleManagerV1 _fractionalManager;
    private WpViewporter _viewporter;
    private WpCursorShapeManagerV1 _cursorShapeManager;

    private WlCompositor _compositor;
    private WlShm _shm;
    private WlSurface _surface;
    private WpFractionalScaleV1 _fractional;
    private WpViewport _viewport;

    // The cursor: what each route holds.
    private readonly CursorState _cursor = new();
    private WpCursorShapeDeviceV1 _shapeDevice; // ShapeDevice
    private nint _theme;                         // Theme: the loaded theme, its scale and our cursor surface
    private int _themeScale;
    private WlSurface _themeSurface;

    /// <summary>Listener data naming this part: the window's handle to it (<see cref="PartHandles"/>), set before it binds.</summary>
    public void* Data;

    /// <summary>
    /// The outputs and the preferred scales, on the window's arena: set by the
    /// window when it connects, before the registry announces any output, and
    /// null again when it disconnects. Null while there is no connection, when
    /// there is nothing to know.
    /// </summary>
    public ScaleState* State;

    /// <summary>
    /// The scale the surface wants now, in 120ths; 1× with no connection.
    /// Fractional only when it can be presented: the fractional-scale object is
    /// created only beside a viewport.
    /// </summary>
    public uint Wanted120 => State == null ? SurfaceScale.One : ScaleState.Wanted120(ref *State);

    /// <summary>The refresh rate of the outputs the surface is on, in Hz; 0 while unknown.</summary>
    public float RefreshHz => State == null ? 0f : ScaleState.RefreshHz(ref *State);

    /// <summary>The cursor shape asked for last.</summary>
    public CursorShape Cursor => _cursor.Wanted;

    /// <summary>How a cursor is shown on <paramref name="pointer"/> (input's; null while there is none).</summary>
    public CursorRoute RouteFor(WlPointer pointer) =>
        pointer.IsNull ? CursorRoute.None
        : !_shapeDevice.IsNull ? CursorRoute.ShapeDevice
        : WaylandCursorNative.IsAvailable && !_compositor.IsNull && !_shm.IsNull ? CursorRoute.Theme
        : CursorRoute.None;

    public bool TryBind(WlRegistry registry, uint name, string iface, uint version)
    {
        switch (iface)
        {
            case WpFractionalScaleManagerV1.InterfaceName:
                _fractionalManager = registry.Bind<WpFractionalScaleManagerV1>(name, 1);
                return true;
            case WpViewporter.InterfaceName:
                _viewporter = registry.Bind<WpViewporter>(name, 1);
                return true;
            case WpCursorShapeManagerV1.InterfaceName:
                _cursorShapeManager = registry.Bind<WpCursorShapeManagerV1>(name, 1);
                return true;
            case WlOutput.InterfaceName when version >= WlOutput.Listener.ScaleSince:
                // No room for another output: it is not bound, and the scale ignores it.
                if (State->Unused == 0) return true;
                var wl = registry.Bind<WlOutput>(name, Math.Min(version, 4u));
                wl.AddListener(OutputListener, &State->Listeners[ScaleState.AddOutput(ref *State, wl, name)]);
                return true;
        }
        return false;
    }

    public void OnGlobalRemove(uint name)
    {
        int output = ScaleState.OutputNamed(ref *State, name);
        if (output == 0) return;
        ReleaseOutput(((Span<Output>)State->Nodes)[output].Wl);
        ScaleState.OnOutputGone(ref *State, output);
    }

    /// <summary>
    /// The window's surface exists: listen for its scale, and give it a
    /// viewport. Called once by the host, before the first commit.
    /// </summary>
    public void Attach(WlCompositor compositor, WlShm shm, WlSurface surface)
    {
        _compositor = compositor;
        _shm = shm;
        _surface = surface;
        surface.AddListener(SurfaceListener, Data);
        if (!_viewporter.IsNull)
        {
            _viewport = _viewporter.GetViewport(surface);
            if (!_fractionalManager.IsNull)
            {
                _fractional = _fractionalManager.GetFractionalScale(surface);
                _fractional.AddListener(FractionalListener, Data);
            }
        }
    }

    /// <summary>
    /// The window's logical size or scale changed (and once, before the first
    /// configure): says how a buffer drawn for <paramref name="logicalW"/> ×
    /// <paramref name="logicalH"/> at <paramref name="scale120"/> maps onto the
    /// surface — the viewport's destination, or without a viewporter the
    /// integer buffer scale. Both are double-buffered, so they land with the
    /// next commit, which is the first buffer drawn at that size.
    /// </summary>
    public void SurfaceSized(int logicalW, int logicalH, uint scale120)
    {
        if (!_viewport.IsNull) _viewport.SetDestination(logicalW, logicalH);
        else if (_surface.Version >= WlSurface.SetBufferScaleSince) _surface.SetBufferScale((int)(scale120 / SurfaceScale.One));
    }

    /// <summary>The window's scale was applied: a theme-drawn cursor is redrawn for it.</summary>
    public void OnScaleApplied(WlPointer pointer, PointerFrame frame)
    {
        if (RouteFor(pointer) == CursorRoute.Theme) Show(pointer, _cursor.Reshow(frame.Inside, frame.EnterSerial));
    }

    // ── Cursor: what the input calls ─────────────────────────────────────────

    /// <summary>
    /// The seat has a pointer (wl_seat.get_pointer): its cursor-shape device
    /// is made. Call once per pointer, before its first enter.
    /// <see cref="DetachPointer"/> before releasing it.
    /// </summary>
    public void AttachPointer(WlPointer pointer)
    {
        DetachPointer();
        if (!_cursorShapeManager.IsNull) _shapeDevice = _cursorShapeManager.GetPointer(pointer);
    }

    /// <summary>The pointer is going (seat capability lost, or shutdown). Call before wl_pointer.release.</summary>
    public void DetachPointer()
    {
        if (!_shapeDevice.IsNull) _shapeDevice.Destroy();
        _shapeDevice = default;
        if (!_themeSurface.IsNull) _themeSurface.Destroy();
        _themeSurface = default;
        if (_theme != 0) WaylandCursorNative.wl_cursor_theme_destroy(_theme);
        _theme = 0;
        _themeScale = 0;
    }

    /// <summary>
    /// wl_pointer.enter on the window's surface, with its serial. Sets
    /// the wanted cursor, which Wayland requires after every enter. Call from
    /// the enter listener (inside dispatch is fine: it only sends a request).
    /// </summary>
    public void OnPointerEnter(WlPointer pointer, uint serial) => Show(pointer, _cursor.Enter(serial));

    /// <summary>The window's <see cref="WaylandWindow.SetCursor"/>: shown now if the pointer is inside, else on the next enter.</summary>
    public void SetCursor(CursorShape shape, WlPointer pointer, PointerFrame frame) =>
        Show(pointer, _cursor.Set(shape, frame.Inside, frame.EnterSerial));

    private void Show(WlPointer pointer, CursorShow show)
    {
        if (!show.Show) return;
        switch (RouteFor(pointer))
        {
            case CursorRoute.ShapeDevice:
                _shapeDevice.SetShape(show.Serial, CursorShapes.ToProtocol(show.Shape));
                break;
            case CursorRoute.Theme:
                ShowFromTheme(pointer, show.Serial, show.Shape);
                break;
        }
    }

    private void ShowFromTheme(WlPointer pointer, uint serial, CursorShape shape)
    {
        int scale = (int)Math.Ceiling(Wanted120 / (double)SurfaceScale.One);
        if (_theme == 0 || scale != _themeScale) LoadTheme(scale);
        if (_theme == 0) return;

        using var scratch = Scratch.Begin();
        var (css, legacy) = CursorShapes.ThemeNames(shape);
        WaylandCursorNative.Cursor* cursor = null;
        foreach (var name in (ReadOnlySpan<string>)[css, legacy, "default", "left_ptr"])
            if ((cursor = WaylandCursorNative.wl_cursor_theme_get_cursor(_theme, WlUtf8.Push(scratch.Arena, name))) != null) break;
        if (cursor == null || cursor->ImageCount == 0) return;
        var image = cursor->Images[0];
        nint buffer = WaylandCursorNative.wl_cursor_image_get_buffer(image);
        if (buffer == 0) return;

        // A theme without this size hands back the nearest; drawn at a scale it
        // does not divide, it would be a protocol error, so show it unscaled.
        int bufferScale = image->Width % _themeScale == 0 && image->Height % _themeScale == 0 ? _themeScale : 1;
        if (_themeSurface.IsNull) _themeSurface = _compositor.CreateSurface();
        if (_themeSurface.Version >= WlSurface.SetBufferScaleSince) _themeSurface.SetBufferScale(bufferScale);
        else bufferScale = 1;
        _themeSurface.Attach(WlBuffer.FromHandle(buffer), 0, 0);
        _themeSurface.Damage(0, 0, int.MaxValue, int.MaxValue);
        _themeSurface.Commit();
        pointer.SetCursor(serial, _themeSurface, (int)image->HotspotX / bufferScale, (int)image->HotspotY / bufferScale);
    }

    private void LoadTheme(int scale)
    {
        if (_theme != 0) WaylandCursorNative.wl_cursor_theme_destroy(_theme);
        int size = int.TryParse(Environment.GetEnvironmentVariable("XCURSOR_SIZE"), out var s) && s > 0 ? s : 24;
        using var scratch = Scratch.Begin();
        var name = WlUtf8.Push(scratch.Arena, Environment.GetEnvironmentVariable("XCURSOR_THEME"));
        _theme = WaylandCursorNative.wl_cursor_theme_load(name, size * scale, _shm.Handle);
        _themeScale = scale;
    }

    /// <summary>Destroys whatever it bound; copes with having bound nothing.</summary>
    public void Destroy()
    {
        DetachPointer();
        if (!_fractional.IsNull) _fractional.Destroy();
        if (!_viewport.IsNull) _viewport.Destroy();
        _fractional = default;
        _viewport = default;
        _surface = default;
        _compositor = default;
        _shm = default;
        // Every output goes; the window drops the state with its arena.
        if (State != null)
        {
            Span<Output> nodes = State->Nodes;
            for (int o; (o = State->EnteredFirst != 0 ? State->EnteredFirst : State->ElsewhereFirst) != 0;)
            {
                ReleaseOutput(nodes[o].Wl);
                ScaleState.OnOutputGone(ref *State, o);
            }
        }
        if (!_cursorShapeManager.IsNull) _cursorShapeManager.Destroy();
        if (!_viewporter.IsNull) _viewporter.Destroy();
        if (!_fractionalManager.IsNull) _fractionalManager.Destroy();
        _cursorShapeManager = default;
        _viewporter = default;
        _fractionalManager = default;
    }

    private static void ReleaseOutput(WlOutput output)
    {
        if (output.Version >= WlOutput.ReleaseSince) output.Release();
        else output.DestroyProxy();
    }

    // ── Listeners ────────────────────────────────────────────────────────────

    private static WaylandScaleAndCursor Self(void* data) => (WaylandScaleAndCursor)GCHandle.FromIntPtr((nint)data).Target!;

    private static readonly WpFractionalScaleV1.Listener* FractionalListener =
        WpFractionalScaleV1.Listener.Create(new() { PreferredScale = &OnPreferredScale });
    private static readonly WlSurface.Listener* SurfaceListener =
        WlSurface.Listener.Create(new() { Enter = &OnSurfaceEnter, Leave = &OnSurfaceLeave, PreferredBufferScale = &OnPreferredBufferScale });
    private static readonly WlOutput.Listener* OutputListener =
        WlOutput.Listener.Create(new() { Mode = &OnOutputMode, Scale = &OnOutputScale });

    [UnmanagedCallersOnly]
    private static void OnPreferredScale(void* data, WpFractionalScaleV1 self, uint scale) => ScaleState.OnFractional(ref *Self(data).State, scale);

    [UnmanagedCallersOnly]
    private static void OnPreferredBufferScale(void* data, WlSurface self, int factor) => ScaleState.OnPreferredBufferScale(ref *Self(data).State, factor);

    [UnmanagedCallersOnly]
    private static void OnSurfaceEnter(void* data, WlSurface self, WlOutput output)
    {
        if (OutputOf(output) is var o and > 0) ScaleState.OnEnter(ref *Self(data).State, o);
    }

    [UnmanagedCallersOnly]
    private static void OnSurfaceLeave(void* data, WlSurface self, WlOutput output)
    {
        if (OutputOf(output) is var o and > 0) ScaleState.OnLeave(ref *Self(data).State, o);
    }

    // The node an output's listener data names; 0 for one we did not bind (too old to listen on).
    private static int OutputOf(WlOutput output) =>
        output.IsNull ? 0 : ListenerData.IndexOf(WaylandNative.wl_proxy_get_user_data(output.Handle));

    private static ref Output Node(void* data) => ref ((Span<Output>)ListenerData.StoreOf<ScaleState>(data)->Nodes)[ListenerData.IndexOf(data)];

    [UnmanagedCallersOnly]
    private static void OnOutputMode(void* data, WlOutput output, WlOutput.Mode flags, int width, int height, int refresh) =>
        ScaleState.OnOutputMode(ref Node(data), (flags & WlOutput.Mode.Current) != 0, refresh);

    [UnmanagedCallersOnly]
    private static void OnOutputScale(void* data, WlOutput output, int factor) => ScaleState.OnOutputScale(ref Node(data), factor);
}

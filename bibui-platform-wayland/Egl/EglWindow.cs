using System.Runtime.InteropServices;
using Bibui.Gl;
using Bibui.Platform.Wayland.Protocol;

namespace Bibui.Platform.Wayland;

/// <summary>
/// libwayland-egl: the <c>wl_egl_window</c> an EGL window surface is made on,
/// at the size the next buffer is drawn at. Written here, beside
/// libwayland-client's entry points: it is the Wayland-only part of EGL.
/// </summary>
internal static partial class WaylandEglNative
{
    public const string Library = "libwayland-egl.so.1";

    [LibraryImport(Library)] public static partial nint wl_egl_window_create(nint surface, int width, int height);
    [LibraryImport(Library)] public static partial void wl_egl_window_resize(nint window, int width, int height, int dx, int dy);
    [LibraryImport(Library)] public static partial void wl_egl_window_destroy(nint window);
}

/// <summary>
/// The window's EGL: an <see cref="EglContext"/> on the compositor's
/// connection (this platform's EGL layer: the display, config and context, desktop GL 3.3
/// core or OpenGL ES 3.0 as the window was asked), and a window surface on a
/// <c>wl_egl_window</c> on the window's <c>wl_surface</c>, sRGB with ES. What
/// the window presents with: the driver owns the buffers and attaches and
/// commits one at each swap.
///
/// <para><b>Who owns it.</b> The window's loop, on its thread, as one field:
/// made by <see cref="Open"/> once the first configure has given the window a
/// size, resized by <see cref="Resize"/> when the window's size or scale
/// changes (the window's <c>ApplySize</c>, the one place it is sized), swapped
/// by the window's present, and destroyed by <see cref="Destroy"/> before the
/// surface it is on. The context is made current on the loop's thread by
/// <see cref="Open"/>, and nothing unbinds it until <see cref="Destroy"/>.
/// Nothing here has a listener or a callback. It keeps no size: the window
/// derives it. The zero value is no EGL: every handle 0.</para>
///
/// <para><b>Pacing.</b> The swap interval is 0, so a swap never waits for the
/// compositor: with 1, Mesa's swap blocks while the window is hidden, the
/// compositor's pings go unanswered, and the window is marked not responding.
/// The window paces itself on <c>wl_surface.frame</c>, as it always has.</para>
/// </summary>
internal struct EglWindow
{
    public EglContext Egl;  // the display on the window's wl_display, its config and its context
    public nint Surface;    // EGLSurface on Native
    public nint Native;     // wl_egl_window on the window's wl_surface

    /// <summary>True when libEGL and libwayland-egl load: asked once per process.</summary>
    public static readonly bool IsAvailable = EglContext.IsAvailable && NativeLibrary.TryLoad(WaylandEglNative.Library, out _);

    // ── Opening ──────────────────────────────────────────────────────────────

    /// <summary>
    /// The window's EGL on <paramref name="surface"/>, a context of
    /// <paramref name="kind"/>, at <paramref name="width"/> × <paramref name="height"/>
    /// physical px, current on this thread with a swap interval of 0. Throws at
    /// this entry, saying what failed; what it made before the failure is
    /// destroyed.
    /// </summary>
    public static EglWindow Open(nint wlDisplay, WlSurface surface, int width, int height, GlContextKind kind)
    {
        var egl = new EglWindow { Egl = EglContext.Open(EglContext.PlatformWayland, wlDisplay, EglContext.WaylandPlatform, window: true, kind) };
        try
        {
            egl.Native = WaylandEglNative.wl_egl_window_create(surface.Handle, Math.Max(1, width), Math.Max(1, height));
            if (egl.Native == 0) throw new InvalidOperationException("wl_egl_window_create failed.");
            egl.Surface = EglContext.WindowSurface(egl.Egl, egl.Native);
            if (!EglContext.MakeCurrent(egl.Egl, egl.Surface)) throw new InvalidOperationException($"eglMakeCurrent failed: EGL error 0x{EglContext.LastError():X4}.");
            if (!EglContext.SwapInterval(egl.Egl, 0)) throw new InvalidOperationException($"eglSwapInterval(0) failed: EGL error 0x{EglContext.LastError():X4}.");
            return egl;
        }
        catch
        {
            Destroy(ref egl);
            throw;
        }
    }

    // ── Size and frames ──────────────────────────────────────────────────────

    /// <summary>
    /// The size of the driver's next buffer, in physical px: told when the
    /// window's size or scale changes, before that frame is drawn. The driver
    /// takes it with the next buffer it draws into; the same size again costs
    /// nothing. Nothing without EGL.
    /// </summary>
    public static void Resize(in EglWindow egl, int width, int height)
    {
        if (egl.Native != 0) WaylandEglNative.wl_egl_window_resize(egl.Native, Math.Max(1, width), Math.Max(1, height), 0, 0);
    }

    /// <summary>
    /// Shows what was drawn: the driver attaches its buffer, damages it whole and
    /// commits the surface, with whatever else the window set on it this frame.
    /// Returns <see cref="EglContext.Success"/>, or the EGL error of a failed
    /// swap, which committed nothing: the window keeps it and its loop throws it
    /// once (rule C6). Nothing, and success, without EGL.
    /// </summary>
    public static int Swap(in EglWindow egl) => EglContext.Swap(egl.Egl, egl.Surface);

    /// <summary>Destroys what <see cref="Open"/> made, in reverse, and leaves the zero value; nothing when it made nothing.</summary>
    public static void Destroy(ref EglWindow egl)
    {
        EglContext.DestroySurface(egl.Egl, egl.Surface);
        if (egl.Native != 0) WaylandEglNative.wl_egl_window_destroy(egl.Native);
        EglContext.Destroy(ref egl.Egl);
        egl = default;
    }
}

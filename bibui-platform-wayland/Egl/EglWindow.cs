using System.Runtime.InteropServices;
using Bibui.Gl;
using Bibui.Platform.Wayland.Protocol;

namespace Bibui.Platform.Wayland;

/// <summary>libwayland-egl: the <c>wl_egl_window</c> an EGL window surface is made on.</summary>
internal static partial class WaylandEglNative
{
    public const string Library = "libwayland-egl.so.1";

    [LibraryImport(Library)] public static partial nint wl_egl_window_create(nint surface, int width, int height);
    [LibraryImport(Library)] public static partial void wl_egl_window_resize(nint window, int width, int height, int dx, int dy);
    [LibraryImport(Library)] public static partial void wl_egl_window_destroy(nint window);
}

/// <summary>
/// The window's EGL: an OpenGL ES 3.0 <see cref="EglContext"/> and a window
/// surface on the window's <c>wl_surface</c>. The driver owns the buffers and
/// attaches and commits one at each swap.
///
/// <para><b>Who owns it.</b> The window's loop, on its thread: opened after the
/// first configure, resized only from <c>ApplySize</c>, destroyed before the
/// surface. The context stays current until <see cref="Destroy"/>. It keeps no
/// size. The zero value is no EGL.</para>
///
/// <para><b>Pacing.</b> The swap interval is 0: with 1, Mesa's swap blocks
/// while the window is hidden and the compositor marks it not responding. The
/// window paces itself on <c>wl_surface.frame</c>.</para>
/// </summary>
internal struct EglWindow
{
    public EglContext Egl;  // on the window's wl_display
    public nint Surface;    // EGLSurface on Native
    public nint Native;     // wl_egl_window on the window's wl_surface

    /// <summary>True when libEGL and libwayland-egl load: asked once per process.</summary>
    public static readonly bool IsAvailable = EglContext.IsAvailable && NativeLibrary.TryLoad(WaylandEglNative.Library, out _);

    // ── Opening ──────────────────────────────────────────────────────────────

    /// <summary>
    /// The window's EGL on <paramref name="surface"/>, current on this thread.
    /// Throws saying what failed, having destroyed what it made.
    /// </summary>
    public static EglWindow Open(nint wlDisplay, WlSurface surface, int width, int height)
    {
        var egl = new EglWindow { Egl = EglContext.Open(EglContext.PlatformWayland, wlDisplay, EglContext.WaylandPlatform, window: true) };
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

    /// <summary>The size of the driver's next buffer, physical px, told before that frame is drawn.</summary>
    public static void Resize(in EglWindow egl, int width, int height)
    {
        if (egl.Native != 0) WaylandEglNative.wl_egl_window_resize(egl.Native, Math.Max(1, width), Math.Max(1, height), 0, 0);
    }

    /// <summary>
    /// Commits what was drawn, with whatever else the window set this frame.
    /// Returns <see cref="EglContext.Success"/> or the failed swap's EGL error,
    /// which the window's loop throws once (rule C6).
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

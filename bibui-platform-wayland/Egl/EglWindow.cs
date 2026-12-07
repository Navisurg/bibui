using System.Runtime.InteropServices;
using System.Text;
using Bibui.Platform.Wayland.Protocol;
using static Bibui.Platform.Wayland.Egl;

namespace Bibui.Platform.Wayland;

/// <summary>
/// libwayland-egl: the <c>wl_egl_window</c> an EGL window surface is made on,
/// at the size the next buffer is drawn at. Not in Khronos' registry, so
/// written here, beside libwayland-client's entry points.
/// </summary>
internal static partial class WaylandEglNative
{
    public const string Library = "libwayland-egl.so.1";

    [LibraryImport(Library)] public static partial nint wl_egl_window_create(nint surface, int width, int height);
    [LibraryImport(Library)] public static partial void wl_egl_window_resize(nint window, int width, int height, int dx, int dy);
    [LibraryImport(Library)] public static partial void wl_egl_window_destroy(nint window);
}

/// <summary>
/// The window's EGL objects: a display on the compositor's connection, a
/// desktop GL 3.3 core context, and a window surface on a <c>wl_egl_window</c>
/// on the window's <c>wl_surface</c>. What the window presents with: the driver
/// owns the buffers and attaches and commits one at each swap.
///
/// <para><b>Who owns it.</b> The window's loop, on its thread, as one field:
/// made by <see cref="Open"/> once the first configure has given the window a
/// size, resized by <see cref="BeginDraw"/>, swapped by the window's commit,
/// and destroyed by <see cref="Destroy"/> before the surface it is on. The
/// context is current on that thread from <see cref="Open"/> on. Nothing here
/// has a listener or a callback. The zero value is no EGL: every handle 0.</para>
///
/// <para><b>Pacing.</b> The swap interval is 0, so a swap never waits for the
/// compositor: with 1, Mesa's swap blocks while the window is hidden, the
/// compositor's pings go unanswered, and the window is marked not responding.
/// The window paces itself on <c>wl_surface.frame</c>, as it always has.</para>
/// </summary>
internal unsafe struct EglWindow
{
    public nint Display;  // EGLDisplay on the window's wl_display
    public nint Config;   // EGLConfig: 8-bit RGBA, a window surface, desktop GL
    public nint Context;  // EGLContext: GL 3.3 core
    public nint Surface;  // EGLSurface on Native
    public nint Native;   // wl_egl_window on the window's wl_surface
    public int Width, Height; // the size Native was made or last resized to: the next buffer's

    /// <summary>The client extension a display on the Wayland connection needs.</summary>
    public static ReadOnlySpan<byte> WaylandPlatform => "EGL_KHR_platform_wayland"u8;

    /// <summary>The client extension a display with no window system needs (a test's).</summary>
    public static ReadOnlySpan<byte> SurfacelessPlatform => "EGL_MESA_platform_surfaceless"u8;

    /// <summary>True when libEGL and libwayland-egl load: asked once per process.</summary>
    public static readonly bool IsAvailable =
        NativeLibrary.TryLoad(Library, out _) && NativeLibrary.TryLoad(WaylandEglNative.Library, out _);

    /// <summary>
    /// The address of libEGL's <c>eglGetProcAddress</c>: the loader a
    /// <c>GlTarget</c> hands bibui-gl (and Skia), as a native function.
    /// </summary>
    public static nint Loader() => NativeLibrary.GetExport(NativeLibrary.Load(Library), "eglGetProcAddress");

    // ── What EGL must have, checked once at start-up ─────────────────────────

    /// <summary>
    /// What the client side of EGL lacks, given its extensions (an
    /// <c>eglQueryString(EGL_NO_DISPLAY, EGL_EXTENSIONS)</c>, empty when it
    /// answers nothing) and the platform extension wanted: "" when it has it.
    /// </summary>
    public static string ClientMissing(ReadOnlySpan<byte> clientExtensions, ReadOnlySpan<byte> platform) =>
        clientExtensions.IsEmpty ? "EGL lists no client extensions: it is older than 1.5 and has no EGL_EXT_client_extensions"
        : !HasWord(clientExtensions, platform) ? $"EGL lacks the client extension {Encoding.ASCII.GetString(platform)}"
        : "";

    /// <summary>What an initialised display lacks, given its version and client APIs: "" when it has EGL 1.5 and desktop OpenGL.</summary>
    public static string DisplayMissing(int major, int minor, ReadOnlySpan<byte> clientApis) =>
        major < 1 || (major == 1 && minor < 5) ? $"EGL {major}.{minor} is older than 1.5"
        : !HasWord(clientApis, "OpenGL"u8) ? $"EGL offers no desktop OpenGL (its client APIs: {Encoding.ASCII.GetString(clientApis)})"
        : "";

    /// <summary>Whether a space-separated list, as EGL writes them, has <paramref name="word"/> as one of its words.</summary>
    public static bool HasWord(ReadOnlySpan<byte> list, ReadOnlySpan<byte> word)
    {
        foreach (var range in list.Split((byte)' '))
            if (list[range].SequenceEqual(word)) return true;
        return false;
    }

    // ── Opening ──────────────────────────────────────────────────────────────

    /// <summary>
    /// An initialised display for <paramref name="platform"/> on
    /// <paramref name="native"/> (the <c>wl_display</c>, or 0 surfaceless), with
    /// desktop GL bound. Throws at this entry, saying what is missing, when EGL
    /// cannot do what the platform needs (rule C6).
    /// </summary>
    public static nint DisplayFor(int platform, nint native, ReadOnlySpan<byte> platformExtension)
    {
        string missing = ClientMissing(Utf8(eglQueryString(EGL_NO_DISPLAY, EGL_EXTENSIONS)), platformExtension);
        if (missing.Length > 0) throw new InvalidOperationException(missing + ".");
        nint display = eglGetPlatformDisplay((uint)platform, (void*)native, null);
        if (display == EGL_NO_DISPLAY) throw Failed("eglGetPlatformDisplay");
        int major, minor;
        if (eglInitialize(display, &major, &minor) == EGL_FALSE) throw Failed("eglInitialize");
        missing = DisplayMissing(major, minor, Utf8(eglQueryString(display, EGL_CLIENT_APIS)));
        if (missing.Length == 0 && eglBindAPI(EGL_OPENGL_API) == EGL_FALSE) missing = "eglBindAPI(EGL_OPENGL_API) failed";
        if (missing.Length > 0)
        {
            eglTerminate(display);
            throw new InvalidOperationException(missing + ".");
        }
        return display;
    }

    /// <summary>
    /// A config of 8-bit RGBA for <paramref name="surfaceType"/> (0: any, for a
    /// context with no surface), and a GL 3.3 core context on it. Throws at
    /// this entry when the display has neither.
    /// </summary>
    public static (nint Config, nint Context) ContextFor(nint display, int surfaceType)
    {
        int* configAttribs = stackalloc int[]
        {
            EGL_SURFACE_TYPE, surfaceType, EGL_RENDERABLE_TYPE, EGL_OPENGL_BIT,
            EGL_RED_SIZE, 8, EGL_GREEN_SIZE, 8, EGL_BLUE_SIZE, 8, EGL_ALPHA_SIZE, 8,
            EGL_NONE,
        };
        nint config;
        int count;
        if (eglChooseConfig(display, configAttribs, &config, 1, &count) == EGL_FALSE || count < 1)
            throw new InvalidOperationException("EGL has no config of 8-bit RGBA for desktop OpenGL.");
        int* contextAttribs = stackalloc int[]
        {
            EGL_CONTEXT_MAJOR_VERSION, 3, EGL_CONTEXT_MINOR_VERSION, 3,
            EGL_CONTEXT_OPENGL_PROFILE_MASK, EGL_CONTEXT_OPENGL_CORE_PROFILE_BIT,
            EGL_NONE,
        };
        nint context = eglCreateContext(display, config, EGL_NO_CONTEXT, contextAttribs);
        if (context == EGL_NO_CONTEXT) throw Failed("eglCreateContext (OpenGL 3.3 core)");
        return (config, context);
    }

    /// <summary>
    /// The window's EGL on <paramref name="surface"/>, at <paramref name="width"/>
    /// × <paramref name="height"/> physical px, current on this thread with a swap
    /// interval of 0. Throws at this entry, saying what failed; what it made
    /// before the failure is destroyed.
    /// </summary>
    public static EglWindow Open(nint wlDisplay, WlSurface surface, int width, int height)
    {
        var egl = new EglWindow { Display = DisplayFor(EGL_PLATFORM_WAYLAND_KHR, wlDisplay, WaylandPlatform) };
        try
        {
            (egl.Config, egl.Context) = ContextFor(egl.Display, EGL_WINDOW_BIT);
            (egl.Width, egl.Height) = (Math.Max(1, width), Math.Max(1, height));
            egl.Native = WaylandEglNative.wl_egl_window_create(surface.Handle, egl.Width, egl.Height);
            if (egl.Native == 0) throw new InvalidOperationException("wl_egl_window_create failed.");
            egl.Surface = eglCreatePlatformWindowSurface(egl.Display, egl.Config, (void*)egl.Native, null);
            if (egl.Surface == EGL_NO_SURFACE) throw Failed("eglCreatePlatformWindowSurface");
            if (eglMakeCurrent(egl.Display, egl.Surface, egl.Surface, egl.Context) == EGL_FALSE) throw Failed("eglMakeCurrent");
            if (eglSwapInterval(egl.Display, 0) == EGL_FALSE) throw Failed("eglSwapInterval(0)");
            return egl;
        }
        catch
        {
            Destroy(ref egl);
            throw;
        }
    }

    // ── Each frame ───────────────────────────────────────────────────────────

    /// <summary>
    /// Makes the context current here, when it is not, and the next buffer
    /// <paramref name="width"/> × <paramref name="height"/>: before anything
    /// is drawn this frame, so the driver takes the size with its next buffer.
    /// </summary>
    public static void BeginDraw(ref EglWindow egl, int width, int height)
    {
        if (egl.Surface == EGL_NO_SURFACE) return;
        if (eglGetCurrentContext() != egl.Context) eglMakeCurrent(egl.Display, egl.Surface, egl.Surface, egl.Context);
        (width, height) = (Math.Max(1, width), Math.Max(1, height));
        if (width == egl.Width && height == egl.Height) return;
        WaylandEglNative.wl_egl_window_resize(egl.Native, width, height, 0, 0);
        (egl.Width, egl.Height) = (width, height);
    }

    /// <summary>
    /// Shows what was drawn: the driver attaches its buffer, damages it whole and
    /// commits the surface, with whatever else the window set on it this frame.
    /// A failed swap shows nothing; a lost connection is thrown by the window's
    /// next dispatch.
    /// </summary>
    public static void Swap(in EglWindow egl)
    {
        if (egl.Surface != EGL_NO_SURFACE) eglSwapBuffers(egl.Display, egl.Surface);
    }

    /// <summary>Destroys what <see cref="Open"/> made, in reverse, and leaves the zero value; nothing when it made nothing.</summary>
    public static void Destroy(ref EglWindow egl)
    {
        if (egl.Display != EGL_NO_DISPLAY)
        {
            eglMakeCurrent(egl.Display, EGL_NO_SURFACE, EGL_NO_SURFACE, EGL_NO_CONTEXT);
            if (egl.Surface != EGL_NO_SURFACE) eglDestroySurface(egl.Display, egl.Surface);
            if (egl.Context != EGL_NO_CONTEXT) eglDestroyContext(egl.Display, egl.Context);
        }
        if (egl.Native != 0) WaylandEglNative.wl_egl_window_destroy(egl.Native);
        if (egl.Display != EGL_NO_DISPLAY)
        {
            eglTerminate(egl.Display);
            eglReleaseThread();
        }
        egl = default;
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    // A string EGL returns, as its bytes; empty for null.
    private static ReadOnlySpan<byte> Utf8(byte* s) => s == null ? default : MemoryMarshal.CreateReadOnlySpanFromNullTerminated(s);

    private static InvalidOperationException Failed(string call) => new($"{call} failed: EGL error 0x{eglGetError():X4}.");
}

using System.Runtime.InteropServices;
using System.Text;
using static Bibui.Gl.Egl;

namespace Bibui.Gl;

/// <summary>
/// Which GL a context is, and how its window surface stores colour: what a
/// platform makes (<see cref="EglContext.Open"/>) and tells the renderer on it
/// through <see cref="GlTarget.Kind"/>. The zero kind is the context every
/// host has made so far.
/// </summary>
public enum GlContextKind : byte
{
    /// <summary>
    /// Desktop OpenGL 3.3 core, its window surface linear: bytes written are
    /// the bytes shown. What a renderer that draws on the CPU shows its frame on
    /// (<see cref="GlCpuFramebuffer"/>), and what Skia draws on.
    /// </summary>
    DesktopGl33,

    /// <summary>
    /// OpenGL ES 3.0 and GLSL ES 3.00, its window surface sRGB
    /// (<c>EGL_GL_COLORSPACE_SRGB</c>), with an 8-bit stencil: the GPU decodes
    /// what it reads and encodes what it writes, so blending is in linear
    /// light. What the GL renderer draws on (#144, sections 8 and 11).
    /// </summary>
    Gles30Srgb,
}

/// <summary>
/// An EGL display, a config and a context on it: what a window presents with,
/// and what a test draws with when it has no window (a surfaceless display).
/// The generic part of EGL, shared by every caller; a platform adds its own
/// native window (Wayland's <c>wl_egl_window</c>) and the window surface on it
/// (<see cref="WindowSurface"/>).
///
/// <para><b>Who owns it.</b> Whoever <see cref="Open"/>s it, on one thread:
/// that thread makes it current, swaps its surfaces and <see cref="Destroy"/>s
/// it, after every surface it made and everything made on its context. The
/// handles are EGL's, opaque: a value to hand back to these functions. The
/// zero value is no EGL: every handle 0, and every call does nothing.</para>
/// </summary>
public unsafe struct EglContext
{
    /// <summary>The EGLDisplay; 0 for none.</summary>
    public nint Display;

    /// <summary>The EGLConfig the context and its window surfaces are made with.</summary>
    public nint Config;

    /// <summary>The EGLContext; 0 for none.</summary>
    public nint Context;

    /// <summary>What the context is, as asked at <see cref="Open"/>.</summary>
    public GlContextKind Kind;

    /// <summary><c>EGL_PLATFORM_WAYLAND_KHR</c>: a display on a <c>wl_display</c>.</summary>
    public const int PlatformWayland = EGL_PLATFORM_WAYLAND_KHR;

    /// <summary><c>EGL_PLATFORM_SURFACELESS_MESA</c>: a display with no window system (a test's).</summary>
    public const int PlatformSurfaceless = EGL_PLATFORM_SURFACELESS_MESA;

    /// <summary><c>EGL_SUCCESS</c>: what <see cref="Swap"/> returns when it showed the frame.</summary>
    public const int Success = EGL_SUCCESS;

    /// <summary>The client extension a display on the Wayland connection needs.</summary>
    public static ReadOnlySpan<byte> WaylandPlatform => "EGL_KHR_platform_wayland"u8;

    /// <summary>The client extension a display with no window system needs (a test's).</summary>
    public static ReadOnlySpan<byte> SurfacelessPlatform => "EGL_MESA_platform_surfaceless"u8;

    // libEGL's handle, loaded once per process; 0 when it does not load.
    private static readonly nint LibEgl = NativeLibrary.TryLoad(Library, out var handle) ? handle : 0;

    /// <summary>True when libEGL loads: asked once per process.</summary>
    public static bool IsAvailable => LibEgl != 0;

    /// <summary>
    /// The address of libEGL's <c>eglGetProcAddress</c>: the loader a
    /// <see cref="GlTarget"/> hands bibui-gl (and Skia), as a native function.
    /// 0 when libEGL does not load.
    /// </summary>
    public static nint Loader() =>
        LibEgl != 0 && NativeLibrary.TryGetExport(LibEgl, "eglGetProcAddress", out var at) ? at : 0;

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

    /// <summary>
    /// What an initialised display lacks, given its version and client APIs,
    /// for a context of <paramref name="kind"/>: "" when it has EGL 1.5 and
    /// desktop OpenGL (<see cref="GlContextKind.DesktopGl33"/>) or OpenGL ES
    /// (<see cref="GlContextKind.Gles30Srgb"/>).
    /// </summary>
    public static string DisplayMissing(int major, int minor, ReadOnlySpan<byte> clientApis, GlContextKind kind) =>
        major < 1 || (major == 1 && minor < 5) ? $"EGL {major}.{minor} is older than 1.5"
        : kind == GlContextKind.DesktopGl33 && !HasWord(clientApis, "OpenGL"u8) ? $"EGL offers no desktop OpenGL (its client APIs: {Encoding.ASCII.GetString(clientApis)})"
        : kind == GlContextKind.Gles30Srgb && !HasWord(clientApis, "OpenGL_ES"u8) ? $"EGL offers no OpenGL ES (its client APIs: {Encoding.ASCII.GetString(clientApis)})"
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
    /// A display for <paramref name="platform"/> (<see cref="PlatformWayland"/>,
    /// <see cref="PlatformSurfaceless"/>) on <paramref name="native"/> (the
    /// <c>wl_display</c>, or 0), initialised, with a config of 8-bit RGBA for a
    /// window surface when <paramref name="window"/> (any surface type
    /// otherwise, for a context with none), and a context of
    /// <paramref name="kind"/> on it. Not made current. Throws at this entry,
    /// saying what is missing, when EGL cannot make it (rule C6); what it made
    /// before the failure is destroyed.
    /// </summary>
    public static EglContext Open(int platform, nint native, ReadOnlySpan<byte> platformExtension, bool window, GlContextKind kind)
    {
        string missing = ClientMissing(Utf8(eglQueryString(EGL_NO_DISPLAY, EGL_EXTENSIONS)), platformExtension);
        if (missing.Length > 0) throw new InvalidOperationException(missing + ".");
        var egl = new EglContext { Kind = kind, Display = eglGetPlatformDisplay((uint)platform, (void*)native, null) };
        if (egl.Display == EGL_NO_DISPLAY) throw Failed("eglGetPlatformDisplay");
        try
        {
            int major, minor;
            if (eglInitialize(egl.Display, &major, &minor) == EGL_FALSE) throw Failed("eglInitialize");
            missing = DisplayMissing(major, minor, Utf8(eglQueryString(egl.Display, EGL_CLIENT_APIS)), kind);
            if (missing.Length > 0) throw new InvalidOperationException(missing + ".");
            bool es = kind == GlContextKind.Gles30Srgb;
            if (eglBindAPI((uint)(es ? EGL_OPENGL_ES_API : EGL_OPENGL_API)) == EGL_FALSE) throw Failed(es ? "eglBindAPI(EGL_OPENGL_ES_API)" : "eglBindAPI(EGL_OPENGL_API)");

            int* configAttribs = stackalloc int[]
            {
                EGL_SURFACE_TYPE, window ? EGL_WINDOW_BIT : 0, EGL_RENDERABLE_TYPE, es ? EGL_OPENGL_ES3_BIT : EGL_OPENGL_BIT,
                EGL_RED_SIZE, 8, EGL_GREEN_SIZE, 8, EGL_BLUE_SIZE, 8, EGL_ALPHA_SIZE, 8,
                EGL_STENCIL_SIZE, es ? 8 : 0,
                EGL_NONE,
            };
            nint config;
            int count;
            if (eglChooseConfig(egl.Display, configAttribs, &config, 1, &count) == EGL_FALSE || count < 1)
                throw new InvalidOperationException(es
                    ? "EGL has no config of 8-bit RGBA and 8-bit stencil for OpenGL ES 3."
                    : "EGL has no config of 8-bit RGBA for desktop OpenGL.");
            egl.Config = config;
            int* desktop = stackalloc int[]
            {
                EGL_CONTEXT_MAJOR_VERSION, 3, EGL_CONTEXT_MINOR_VERSION, 3,
                EGL_CONTEXT_OPENGL_PROFILE_MASK, EGL_CONTEXT_OPENGL_CORE_PROFILE_BIT,
                EGL_NONE,
            };
            int* gles = stackalloc int[] { EGL_CONTEXT_MAJOR_VERSION, 3, EGL_CONTEXT_MINOR_VERSION, 0, EGL_NONE };
            egl.Context = eglCreateContext(egl.Display, config, EGL_NO_CONTEXT, es ? gles : desktop);
            if (egl.Context == EGL_NO_CONTEXT) throw Failed(es ? "eglCreateContext (OpenGL ES 3.0)" : "eglCreateContext (OpenGL 3.3 core)");
            return egl;
        }
        catch
        {
            Destroy(ref egl);
            throw;
        }
    }

    /// <summary>
    /// A window surface on <paramref name="nativeWindow"/> (the platform's:
    /// a <c>wl_egl_window</c>), with the context's config; sRGB when the
    /// context is <see cref="GlContextKind.Gles30Srgb"/>, linear otherwise.
    /// Throws at this entry when EGL makes none. The caller destroys it with
    /// <see cref="DestroySurface"/> before the context.
    /// </summary>
    public static nint WindowSurface(in EglContext egl, nint nativeWindow)
    {
        nint* srgb = stackalloc nint[] { EGL_GL_COLORSPACE, EGL_GL_COLORSPACE_SRGB, EGL_NONE };
        nint surface = eglCreatePlatformWindowSurface(egl.Display, egl.Config, (void*)nativeWindow,
            egl.Kind == GlContextKind.Gles30Srgb ? srgb : null);
        if (surface == EGL_NO_SURFACE)
            throw Failed(egl.Kind == GlContextKind.Gles30Srgb ? "eglCreatePlatformWindowSurface (sRGB)" : "eglCreatePlatformWindowSurface");
        return surface;
    }

    /// <summary>
    /// Makes the context current on this thread, drawing to and reading from
    /// <paramref name="surface"/> (0: none, a surfaceless context). False when
    /// EGL refuses; nothing without EGL.
    /// </summary>
    public static bool MakeCurrent(in EglContext egl, nint surface) =>
        egl.Display == EGL_NO_DISPLAY || eglMakeCurrent(egl.Display, surface, surface, egl.Context) != EGL_FALSE;

    /// <summary>Sets the swap interval of the surface current on this thread; false when EGL refuses.</summary>
    public static bool SwapInterval(in EglContext egl, int interval) =>
        egl.Display == EGL_NO_DISPLAY || eglSwapInterval(egl.Display, interval) != EGL_FALSE;

    /// <summary>
    /// Shows what was drawn into <paramref name="surface"/>. Returns
    /// <see cref="Success"/>, or the EGL error of a failed swap, which the
    /// caller keeps and reports (rule C6). <see cref="Success"/> without EGL
    /// or without a surface.
    /// </summary>
    public static int Swap(in EglContext egl, nint surface) =>
        surface == EGL_NO_SURFACE || eglSwapBuffers(egl.Display, surface) != EGL_FALSE ? EGL_SUCCESS : eglGetError();

    /// <summary>Unbinds the context and destroys <paramref name="surface"/>; nothing for none.</summary>
    public static void DestroySurface(in EglContext egl, nint surface)
    {
        if (egl.Display == EGL_NO_DISPLAY || surface == EGL_NO_SURFACE) return;
        eglMakeCurrent(egl.Display, EGL_NO_SURFACE, EGL_NO_SURFACE, EGL_NO_CONTEXT);
        eglDestroySurface(egl.Display, surface);
    }

    /// <summary>
    /// Unbinds and destroys the context, terminates the display and leaves the
    /// zero value; nothing when there is none. Every surface made on it goes
    /// first (<see cref="DestroySurface"/>).
    /// </summary>
    public static void Destroy(ref EglContext egl)
    {
        if (egl.Display != EGL_NO_DISPLAY)
        {
            eglMakeCurrent(egl.Display, EGL_NO_SURFACE, EGL_NO_SURFACE, EGL_NO_CONTEXT);
            if (egl.Context != EGL_NO_CONTEXT) eglDestroyContext(egl.Display, egl.Context);
            eglTerminate(egl.Display);
            eglReleaseThread();
        }
        egl = default;
    }

    /// <summary>The context current on this thread, 0 for none: for a check that <see cref="MakeCurrent"/> took.</summary>
    public static nint Current() => LibEgl == 0 ? 0 : eglGetCurrentContext();

    /// <summary>The thread's last EGL error, <see cref="Success"/> for none.</summary>
    public static int LastError() => LibEgl == 0 ? EGL_SUCCESS : eglGetError();

    // A string EGL returns, as its bytes; empty for null.
    private static ReadOnlySpan<byte> Utf8(byte* s) => s == null ? default : MemoryMarshal.CreateReadOnlySpanFromNullTerminated(s);

    private static InvalidOperationException Failed(string call) => new($"{call} failed: EGL error 0x{eglGetError():X4}.");
}

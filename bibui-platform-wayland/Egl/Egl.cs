using System.Runtime.InteropServices;

namespace Bibui.Platform.Wayland;

// libEGL: the EGL functions and constants bibui uses, written by hand, one
// line each. The signatures are Khronos' EGL/egl.h, and the platform constants
// EGL/eglext.h, from KhronosGroup/EGL-Registry at commit
// aa39a34729e6d20b0b982e279c351976a5c91075 (Apache-2.0). The C types map as:
// EGLBoolean, EGLenum → uint; EGLint → int; EGLAttrib and the handles
// (EGLDisplay, EGLConfig, EGLContext, EGLSurface) → nint; const char* → byte*.
// Every function is core EGL 1.5, exported by libEGL. Internal: EglContext is
// the safe face of it, and the window (EglWindow) reaches EGL through that.
// The Wayland platform's EGL layer (#164): the only user of EGL, so it lives
// here; the GL layer (bibui-gl) knows only the loader EGL hands it.
internal static unsafe class Egl
{
    public const string Library = "libEGL.so.1";

    public const int EGL_FALSE = 0;
    public const int EGL_TRUE = 1;
    public const int EGL_NONE = 0x3038;
    public const int EGL_SUCCESS = 0x3000;
    public const nint EGL_NO_DISPLAY = 0;
    public const nint EGL_NO_CONTEXT = 0;
    public const nint EGL_NO_SURFACE = 0;
    public const int EGL_VERSION = 0x3054;
    public const int EGL_EXTENSIONS = 0x3055;
    public const int EGL_CLIENT_APIS = 0x308D;
    public const int EGL_PLATFORM_WAYLAND_KHR = 0x31D8;      // eglext.h
    public const int EGL_PLATFORM_SURFACELESS_MESA = 0x31DD; // eglext.h
    public const int EGL_OPENGL_API = 0x30A2;
    public const int EGL_OPENGL_ES_API = 0x30A0;
    public const int EGL_SURFACE_TYPE = 0x3033;
    public const int EGL_WINDOW_BIT = 0x0004;
    public const int EGL_RENDERABLE_TYPE = 0x3040;
    public const int EGL_OPENGL_BIT = 0x0008;
    public const int EGL_OPENGL_ES3_BIT = 0x0040;
    public const int EGL_RED_SIZE = 0x3024;
    public const int EGL_GREEN_SIZE = 0x3023;
    public const int EGL_BLUE_SIZE = 0x3022;
    public const int EGL_ALPHA_SIZE = 0x3021;
    public const int EGL_STENCIL_SIZE = 0x3026;
    public const int EGL_CONTEXT_MAJOR_VERSION = 0x3098;
    public const int EGL_CONTEXT_MINOR_VERSION = 0x30FB;
    public const int EGL_CONTEXT_OPENGL_PROFILE_MASK = 0x30FD;
    public const int EGL_CONTEXT_OPENGL_CORE_PROFILE_BIT = 0x00000001;
    public const int EGL_GL_COLORSPACE = 0x309D;
    public const int EGL_GL_COLORSPACE_SRGB = 0x3089;

    [DllImport(Library, ExactSpelling = true)] public static extern int eglGetError();
    [DllImport(Library, ExactSpelling = true)] public static extern byte* eglQueryString(nint dpy, int name);
    [DllImport(Library, ExactSpelling = true)] public static extern nint eglGetPlatformDisplay(uint platform, void* native_display, nint* attrib_list);
    [DllImport(Library, ExactSpelling = true)] public static extern uint eglInitialize(nint dpy, int* major, int* minor);
    [DllImport(Library, ExactSpelling = true)] public static extern uint eglTerminate(nint dpy);
    [DllImport(Library, ExactSpelling = true)] public static extern uint eglBindAPI(uint api);
    [DllImport(Library, ExactSpelling = true)] public static extern uint eglChooseConfig(nint dpy, int* attrib_list, nint* configs, int config_size, int* num_config);
    [DllImport(Library, ExactSpelling = true)] public static extern nint eglCreateContext(nint dpy, nint config, nint share_context, int* attrib_list);
    [DllImport(Library, ExactSpelling = true)] public static extern nint eglCreatePlatformWindowSurface(nint dpy, nint config, void* native_window, nint* attrib_list);
    [DllImport(Library, ExactSpelling = true)] public static extern uint eglMakeCurrent(nint dpy, nint draw, nint read, nint ctx);
    [DllImport(Library, ExactSpelling = true)] public static extern nint eglGetCurrentContext();
    [DllImport(Library, ExactSpelling = true)] public static extern uint eglSwapInterval(nint dpy, int interval);
    [DllImport(Library, ExactSpelling = true)] public static extern uint eglSwapBuffers(nint dpy, nint surface);
    [DllImport(Library, ExactSpelling = true)] public static extern uint eglDestroySurface(nint dpy, nint surface);
    [DllImport(Library, ExactSpelling = true)] public static extern uint eglDestroyContext(nint dpy, nint ctx);
    [DllImport(Library, ExactSpelling = true)] public static extern uint eglReleaseThread();
    [DllImport(Library, ExactSpelling = true)] public static extern nint eglGetProcAddress(byte* procname);
}

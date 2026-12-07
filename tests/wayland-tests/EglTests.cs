using System.Runtime.InteropServices;
using Bibui.Core.Draw;
using Bibui.Gl;
using Bibui.Platform.Wayland;
using Bibui.Platform.Wayland.Protocol;
using static Bibui.Platform.Wayland.Egl;

namespace Bibui.WaylandTests;

/// <summary>
/// What the window presents with: what EGL must have, decided from the strings
/// it answers; bibui-gl's loader; and, where libEGL loads, a surfaceless display
/// (<c>EGL_PLATFORM_SURFACELESS_MESA</c>) with a GL 3.3 core context, on which
/// every EGL and GL function bibui binds is called with no window. One live probe
/// makes the window's display and context on the session's compositor, with no
/// surface.
/// </summary>
internal static unsafe class EglTests
{
    public static void Register(Harness t)
    {
        // ── What EGL must have ───────────────────────────────────────────────

        t.Run("egl: a list's words are matched whole", () =>
        {
            Assert.True(EglWindow.HasWord("EGL_EXT_a EGL_KHR_platform_wayland EGL_b"u8, "EGL_KHR_platform_wayland"u8), "in the middle");
            Assert.True(EglWindow.HasWord("OpenGL OpenGL_ES"u8, "OpenGL"u8), "first");
            Assert.True(!EglWindow.HasWord("OpenGL_ES"u8, "OpenGL"u8), "a prefix of a word is not the word");
            Assert.True(!EglWindow.HasWord(""u8, "OpenGL"u8), "an empty list has nothing");
        });

        t.Run("egl: the client side needs its extensions listed, and the platform's among them", () =>
        {
            Assert.Eq("", EglWindow.ClientMissing("EGL_EXT_client_extensions EGL_KHR_platform_wayland"u8, EglWindow.WaylandPlatform), "has it");
            Assert.Contains(EglWindow.ClientMissing(""u8, EglWindow.WaylandPlatform), "older than 1.5");
            Assert.Contains(EglWindow.ClientMissing("EGL_EXT_platform_wayland"u8, EglWindow.WaylandPlatform), "EGL_KHR_platform_wayland");
            Assert.Contains(EglWindow.ClientMissing("EGL_KHR_platform_wayland"u8, EglWindow.SurfacelessPlatform), "EGL_MESA_platform_surfaceless");
        });

        t.Run("egl: a display needs EGL 1.5 and desktop OpenGL", () =>
        {
            Assert.Eq("", EglWindow.DisplayMissing(1, 5, "OpenGL OpenGL_ES"u8), "1.5 with OpenGL");
            Assert.Eq("", EglWindow.DisplayMissing(2, 0, "OpenGL"u8), "a later major");
            Assert.Contains(EglWindow.DisplayMissing(1, 4, "OpenGL"u8), "EGL 1.4 is older than 1.5");
            Assert.Contains(EglWindow.DisplayMissing(1, 5, "OpenGL_ES"u8), "no desktop OpenGL");
        });

        // ── bibui-gl's loader ────────────────────────────────────────────────

        t.Run("gl: a target with no loader, or a loader without a function, fails at the entry", () =>
        {
            Assert.Throws<ArgumentException>(() => GlFunctions.FromTarget(new GlTarget()));
            var e = Assert.Throws<InvalidOperationException>(() => GlFunctions.FromTarget(new GlTarget { GetProcAddress = (nint)(delegate* unmanaged<byte*, nint>)&NoFunction }));
            Assert.Contains(e.Message, "glGenTextures");
            Assert.Eq((nint)0, GlFunctions.ProcAddress(new GlTarget(), "glGenTextures"), "no loader: no address");
        });

        // ── On a real EGL, with no window ────────────────────────────────────

        t.Run("egl: a surfaceless display, a GL 3.3 core context, and every bound function called", () =>
        {
            if (!NativeLibrary.TryLoad(Library, out _)) throw new SkipException("no libEGL");
            Surfaceless();
        });

        t.Run("live probe: the window's EGL display and context on the session's compositor (no surface)", () =>
        {
            if (!WaylandWindow.IsSupported) throw new SkipException("no Wayland session, or no libEGL / libwayland-egl");
            OnCompositor();
        });
    }

    [UnmanagedCallersOnly]
    private static nint NoFunction(byte* name) => 0;

    private static void Surfaceless()
    {
        nint display = EglWindow.DisplayFor(EGL_PLATFORM_SURFACELESS_MESA, 0, EglWindow.SurfacelessPlatform);
        nint context = 0;
        try
        {
            (_, context) = EglWindow.ContextFor(display, surfaceType: 0);
            Assert.True(eglMakeCurrent(display, EGL_NO_SURFACE, EGL_NO_SURFACE, context) == EGL_TRUE, "current with no surface");
            Assert.Eq(context, eglGetCurrentContext(), "the context is current");

            // bibui-gl's table through eglGetProcAddress, as the window hands it over.
            var target = new GlTarget { GetProcAddress = EglWindow.Loader(), Width = 8, Height = 4 };
            var gl = GlFunctions.FromTarget(target);
            Assert.True(GlFunctions.ProcAddress(target, "glClear") != 0, "the same loader serves a function bibui-gl does not bind (Skia's)");

            uint texture = GlTextures.Create(gl, TextureFormat.R8, 3, 2);
            Assert.True(texture != 0, "a texture name");
            GlTextures.Upload(gl, texture, TextureFormat.R8, 3, 2, new byte[] { 1, 2, 3, 4, 5, 6 }, rowBytes: 3);
            GlTextures.Delete(gl, texture);

            // The CPU frame's memory, texture, read framebuffer and blit. With no
            // surface the blit has no framebuffer to land on, and GL ignores it.
            using (var shown = new GlCpuFramebuffer(target))
            {
                shown.BeginDraw();
                Assert.Eq((8, 4, 32), (shown.Cpu.Pixels.Width, shown.Cpu.Pixels.Height, shown.Cpu.Pixels.RowBytes), "memory at the target's size");
                shown.EndDraw();
                (target.Width, target.Height) = (5, 3);
                shown.BeginDraw();
                Assert.Eq((5, 3), (shown.Cpu.Pixels.Width, shown.Cpu.Pixels.Height), "remade at the new size");
                shown.EndDraw();
            }
            Assert.Eq(EGL_SUCCESS, eglGetError(), "no EGL error");
        }
        finally
        {
            eglMakeCurrent(display, EGL_NO_SURFACE, EGL_NO_SURFACE, EGL_NO_CONTEXT);
            if (context != 0) eglDestroyContext(display, context);
            eglTerminate(display);
            eglReleaseThread();
        }
    }

    private static void OnCompositor()
    {
        nint wl = WaylandNative.wl_display_connect(null);
        Assert.True(wl != 0, "connect");
        nint display = 0, context = 0;
        try
        {
            display = EglWindow.DisplayFor(EGL_PLATFORM_WAYLAND_KHR, wl, EglWindow.WaylandPlatform);
            (_, context) = EglWindow.ContextFor(display, EGL_WINDOW_BIT);
            Assert.True(context != 0, "a GL 3.3 core context for a window surface");
        }
        finally
        {
            if (context != 0) eglDestroyContext(display, context);
            if (display != 0) eglTerminate(display);
            eglReleaseThread();
            WaylandNative.wl_display_disconnect(wl);
        }
    }
}

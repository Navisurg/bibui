using System.Runtime.InteropServices;
using Bibui.Core.Draw;
using Bibui.Gl;
using Bibui.Platform.Wayland;
using Bibui.Platform.Wayland.Protocol;

namespace Bibui.WaylandTests;

/// <summary>
/// What the window presents with: what EGL must have, decided from the strings
/// it answers (bibui-gl's <see cref="EglContext"/>); bibui-gl's loader; and,
/// where libEGL loads, a surfaceless display (<c>EGL_PLATFORM_SURFACELESS_MESA</c>)
/// with a GL 3.3 core context, on which the EGL and GL functions the CPU frame's
/// route binds are called with no window. One live probe makes the window's
/// display and context of each kind on the session's compositor, with no surface.
/// </summary>
internal static unsafe class EglTests
{
    public static void Register(Harness t)
    {
        // ── What EGL must have ───────────────────────────────────────────────

        t.Run("egl: a list's words are matched whole", () =>
        {
            Assert.True(EglContext.HasWord("EGL_EXT_a EGL_KHR_platform_wayland EGL_b"u8, "EGL_KHR_platform_wayland"u8), "in the middle");
            Assert.True(EglContext.HasWord("OpenGL OpenGL_ES"u8, "OpenGL"u8), "first");
            Assert.True(!EglContext.HasWord("OpenGL_ES"u8, "OpenGL"u8), "a prefix of a word is not the word");
            Assert.True(!EglContext.HasWord(""u8, "OpenGL"u8), "an empty list has nothing");
        });

        t.Run("egl: the client side needs its extensions listed, and the platform's among them", () =>
        {
            Assert.Eq("", EglContext.ClientMissing("EGL_EXT_client_extensions EGL_KHR_platform_wayland"u8, EglContext.WaylandPlatform), "has it");
            Assert.Contains(EglContext.ClientMissing(""u8, EglContext.WaylandPlatform), "older than 1.5");
            Assert.Contains(EglContext.ClientMissing("EGL_EXT_platform_wayland"u8, EglContext.WaylandPlatform), "EGL_KHR_platform_wayland");
            Assert.Contains(EglContext.ClientMissing("EGL_KHR_platform_wayland"u8, EglContext.SurfacelessPlatform), "EGL_MESA_platform_surfaceless");
        });

        t.Run("egl: a display needs EGL 1.5, and desktop OpenGL or OpenGL ES as the context asks", () =>
        {
            Assert.Eq("", EglContext.DisplayMissing(1, 5, "OpenGL OpenGL_ES"u8, GlContextKind.DesktopGl33), "1.5 with OpenGL");
            Assert.Eq("", EglContext.DisplayMissing(2, 0, "OpenGL"u8, GlContextKind.DesktopGl33), "a later major");
            Assert.Contains(EglContext.DisplayMissing(1, 4, "OpenGL"u8, GlContextKind.DesktopGl33), "EGL 1.4 is older than 1.5");
            Assert.Contains(EglContext.DisplayMissing(1, 5, "OpenGL_ES"u8, GlContextKind.DesktopGl33), "no desktop OpenGL");
            Assert.Eq("", EglContext.DisplayMissing(1, 5, "OpenGL OpenGL_ES"u8, GlContextKind.Gles30Srgb), "1.5 with OpenGL ES");
            Assert.Contains(EglContext.DisplayMissing(1, 5, "OpenGL"u8, GlContextKind.Gles30Srgb), "no OpenGL ES");
        });

        // ── bibui-gl's loader ────────────────────────────────────────────────

        t.Run("gl: a target with no loader, or a loader without a function, fails at the entry", () =>
        {
            Assert.Throws<ArgumentException>(() => GlFunctions.FromTarget(new GlTarget()));
            var e = Assert.Throws<InvalidOperationException>(() => GlFunctions.FromTarget(new GlTarget { GetProcAddress = (nint)(delegate* unmanaged<byte*, nint>)&NoFunction }));
            Assert.Contains(e.Message, "glGenTextures");
            Assert.Eq((nint)0, GlFunctions.ProcAddress(new GlTarget(), "glGenTextures"), "no loader: no address");
        });

        t.Run("gl: the zero table is valid: no texture is made, and upload and delete do nothing", () =>
        {
            var none = default(GlFunctions);
            Assert.True(!GlFunctions.Loaded(none), "nothing loaded");
            Assert.Eq(0u, GlTextures.Create(none, TextureFormat.BGRA8, 4, 4), "no texture");
            GlTextures.Upload(none, 7, TextureFormat.BGRA8, 1, 1, new byte[4], 4);
            GlTextures.Delete(none, 7);
        });

        // ── On a real EGL, with no window ────────────────────────────────────

        t.Run("egl: a surfaceless display, a GL 3.3 core context, and every bound function called", () =>
        {
            if (!EglContext.IsAvailable) throw new SkipException("no libEGL");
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
        var egl = EglContext.Open(EglContext.PlatformSurfaceless, 0, EglContext.SurfacelessPlatform, window: false, GlContextKind.DesktopGl33);
        try
        {
            Assert.True(EglContext.MakeCurrent(egl, 0), "current with no surface");
            Assert.Eq(egl.Context, EglContext.Current(), "the context is current");

            // bibui-gl's table through eglGetProcAddress, as the window hands it over.
            var target = new GlTarget { GetProcAddress = EglContext.Loader(), Width = 8, Height = 4 };
            var gl = GlFunctions.FromTarget(target);
            Assert.True(GlFunctions.ProcAddress(target, "glClear") != 0, "the same loader serves a function bibui-gl does not bind (Skia's)");

            uint texture = GlTextures.Create(gl, TextureFormat.R8, 3, 2);
            Assert.True(texture != 0, "a texture name");
            GlTextures.Upload(gl, texture, TextureFormat.R8, 3, 2, new byte[] { 1, 2, 3, 4, 5, 6 }, rowBytes: 3);
            GlTextures.Delete(gl, texture);

            // The CPU frame's memory, texture, read framebuffer and blit, onto a
            // framebuffer of the test's own (there is no window), read back.
            var get = (delegate* unmanaged<uint>)GlFunctions.ProcAddress(target, "glGetError");
            var genFramebuffers = (delegate* unmanaged<int, uint*, void>)GlFunctions.ProcAddress(target, "glGenFramebuffers");
            var deleteFramebuffers = (delegate* unmanaged<int, uint*, void>)GlFunctions.ProcAddress(target, "glDeleteFramebuffers");
            var bindFramebuffer = (delegate* unmanaged<uint, uint, void>)GlFunctions.ProcAddress(target, "glBindFramebuffer");
            var attach = (delegate* unmanaged<uint, uint, uint, uint, int, void>)GlFunctions.ProcAddress(target, "glFramebufferTexture2D");
            var status = (delegate* unmanaged<uint, uint>)GlFunctions.ProcAddress(target, "glCheckFramebufferStatus");
            var readPixels = (delegate* unmanaged<int, int, int, int, uint, uint, void*, void>)GlFunctions.ProcAddress(target, "glReadPixels");
            Assert.True(get != null && readPixels != null && status != null, "the test's own GL functions");
            const uint FramebufferComplete = 0x8CD5;

            uint screen = GlTextures.Create(gl, TextureFormat.RGBA8, 8, 4), fbo = 0;
            genFramebuffers(1, &fbo);
            bindFramebuffer(GlFunctions.GL_FRAMEBUFFER, fbo);
            attach(GlFunctions.GL_FRAMEBUFFER, GlFunctions.GL_COLOR_ATTACHMENT0, GlFunctions.GL_TEXTURE_2D, screen, 0);
            Assert.Eq(FramebufferComplete, status(GlFunctions.GL_FRAMEBUFFER), "the test's framebuffer is complete");
            target.Framebuffer = fbo;
            try
            {
                using (var shown = new GlCpuFramebuffer(target))
                {
                    shown.BeginDraw();
                    var px = shown.Cpu.Pixels;
                    Assert.Eq((8, 4, 32), (px.Width, px.Height, px.RowBytes), "memory at the target's size");
                    // An asymmetric pattern, every byte of every pixel distinct by
                    // place, in memory order (rows top-down, B G R A).
                    var memory = new Span<byte>((void*)px.Address, px.RowBytes * px.Height);
                    for (int y = 0; y < 4; y++)
                        for (int x = 0; x < 8; x++)
                        {
                            int at = y * px.RowBytes + x * 4;
                            (memory[at], memory[at + 1], memory[at + 2], memory[at + 3]) = ((byte)(x * 16 + y), (byte)(100 + x), (byte)(200 + y), (byte)(255 - x));
                        }
                    shown.EndDraw();
                    Assert.Eq(0u, get(), "no GL error from the upload and the blit");

                    // GL's rows run bottom-up: its row 0 is memory's last row.
                    var back = new byte[8 * 4 * 4];
                    bindFramebuffer(GlFunctions.GL_READ_FRAMEBUFFER, fbo);
                    fixed (byte* b = back) readPixels(0, 0, 8, 4, GlFunctions.GL_BGRA, GlFunctions.GL_UNSIGNED_BYTE, b);
                    Assert.Eq(0u, get(), "no GL error from the read");
                    for (int glRow = 0; glRow < 4; glRow++)
                        Assert.True(back.AsSpan(glRow * 32, 32).SequenceEqual(memory.Slice((3 - glRow) * 32, 32)),
                            $"GL row {glRow} is memory row {3 - glRow}, byte for byte (BGRA order, flipped)");

                    (target.Width, target.Height) = (5, 3);
                    shown.BeginDraw();
                    Assert.Eq((5, 3), (shown.Cpu.Pixels.Width, shown.Cpu.Pixels.Height), "remade at the new size");
                    shown.EndDraw();
                    Assert.Eq(0u, get(), "no GL error at the new size");
                }
            }
            finally
            {
                bindFramebuffer(GlFunctions.GL_FRAMEBUFFER, 0);
                deleteFramebuffers(1, &fbo);
                GlTextures.Delete(gl, screen);
            }
            Assert.Eq(EglContext.Success, EglContext.LastError(), "no EGL error");
        }
        finally
        {
            EglContext.Destroy(ref egl);
        }
    }

    private static void OnCompositor()
    {
        nint wl = WaylandNative.wl_display_connect(null);
        Assert.True(wl != 0, "connect");
        try
        {
            foreach (var kind in (GlContextKind[])[GlContextKind.DesktopGl33, GlContextKind.Gles30Srgb])
            {
                var egl = EglContext.Open(EglContext.PlatformWayland, wl, EglContext.WaylandPlatform, window: true, kind);
                Assert.True(egl.Context != 0, $"a {kind} context for a window surface");
                EglContext.Destroy(ref egl);
            }
        }
        finally
        {
            WaylandNative.wl_display_disconnect(wl);
        }
    }
}

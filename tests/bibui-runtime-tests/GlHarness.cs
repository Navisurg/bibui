using System.Runtime.InteropServices;
using Bibui.Gl;
using Bibui.Platform.Wayland;
using static Bibui.Gl.GlFunctions;

/// <summary>
/// A GL renderer's target with no window (#144, section 13): a surfaceless EGL
/// display, an OpenGL ES 3.0 context current on this thread, and a
/// framebuffer of the test's own whose colour is an RGBA8 texture, storing
/// sRGB values as written, as a window's surface does. What it holds is read back with glReadPixels,
/// top row first: the bytes a window would show. One per test; disposed after it.
///
/// <para>Always on Mesa's software rasterizer (llvmpipe), as in CI, even where
/// a GPU is: the tests check what the renderer computes, byte for byte, and
/// a GPU driver's own nondeterminism is not the renderer's. (On a Radeon 880M
/// with Mesa 26.2.5's radeonsi, overlapping fragments that sample a texture
/// and blend SrcOver are now and then composited out of primitive order: a
/// plain GL program of a few overlapping textured triangles shows it, with
/// no bibui in it; llvmpipe and order-independent blending do not.)</para>
/// </summary>
internal sealed unsafe class GlHarness : IDisposable
{
    [DllImport("libc", EntryPoint = "setenv")]
    private static extern int SetEnv(string name, string value, int overwrite);
    public EglContext Egl;
    public readonly GlTarget Target = new();
    public GlFunctions Gl;
    private uint _framebuffer, _color;

    /// <summary>A target of <paramref name="width"/> × <paramref name="height"/>; null when this machine has no EGL with OpenGL ES 3.</summary>
    public static GlHarness? Open(int width, int height, GlContextKind kind = GlContextKind.Gles30Srgb)
    {
        if (!OperatingSystem.IsLinux() || !EglContext.IsAvailable) return null;
        // Mesa reads it when a display is initialised: the native environment, which .NET's does not reach.
        SetEnv("LIBGL_ALWAYS_SOFTWARE", "1", 1);
        EglContext egl;
        try
        {
            egl = EglContext.Open(EglContext.PlatformSurfaceless, 0, EglContext.SurfacelessPlatform, window: false, kind);
        }
        catch (InvalidOperationException)
        {
            return null;
        }
        var h = new GlHarness { Egl = egl };
        EglContext.MakeCurrent(egl, 0);
        h.Target.GetProcAddress = EglContext.Loader();
        h.Target.Kind = kind;
        h.Gl = GlFunctions.FromTarget(h.Target);
        h.Resize(width, height);
        return h;
    }

    /// <summary>The framebuffer made again at a new size, as a window's is on a resize.</summary>
    public void Resize(int width, int height)
    {
        DeleteFramebuffer();
        uint color, framebuffer;
        Gl.glGenTextures(1, &color);
        Gl.glBindTexture(GL_TEXTURE_2D, color);
        Gl.glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, (int)GL_NEAREST);
        Gl.glTexImage2D(GL_TEXTURE_2D, 0, (int)GL_RGBA8, width, height, 0, GL_RGBA, GL_UNSIGNED_BYTE, null);
        Gl.glGenFramebuffers(1, &framebuffer);
        Gl.glBindFramebuffer(GL_FRAMEBUFFER, framebuffer);
        Gl.glFramebufferTexture2D(GL_FRAMEBUFFER, GL_COLOR_ATTACHMENT0, GL_TEXTURE_2D, color, 0);
        if (Gl.glCheckFramebufferStatus(GL_FRAMEBUFFER) != GL_FRAMEBUFFER_COMPLETE) throw new Exception("the test's framebuffer is not complete");
        (_framebuffer, _color) = (framebuffer, color);
        (Target.Framebuffer, Target.Width, Target.Height) = (framebuffer, width, height);
    }

    /// <summary>The framebuffer's bytes, RGBA, top row first.</summary>
    public byte[] Read()
    {
        int w = Target.Width, h = Target.Height;
        var bottomUp = new byte[w * h * 4];
        Gl.glBindFramebuffer(GL_FRAMEBUFFER, _framebuffer);
        Gl.glPixelStorei(GL_PACK_ALIGNMENT, 1);
        fixed (byte* p = bottomUp) Gl.glReadPixels(0, 0, w, h, GL_RGBA, GL_UNSIGNED_BYTE, p);
        var rgba = new byte[bottomUp.Length];
        for (int y = 0; y < h; y++) bottomUp.AsSpan((h - 1 - y) * w * 4, w * 4).CopyTo(rgba.AsSpan(y * w * 4));
        return rgba;
    }

    /// <summary>A texture's R8 texels, read through a framebuffer of their own: what the GPU holds.</summary>
    public byte[] ReadR8(uint texture, int x, int y, int width, int height)
    {
        uint framebuffer;
        Gl.glGenFramebuffers(1, &framebuffer);
        Gl.glBindFramebuffer(GL_FRAMEBUFFER, framebuffer);
        Gl.glFramebufferTexture2D(GL_FRAMEBUFFER, GL_COLOR_ATTACHMENT0, GL_TEXTURE_2D, texture, 0);
        var rgba = new byte[width * height * 4];
        Gl.glPixelStorei(GL_PACK_ALIGNMENT, 1);
        fixed (byte* p = rgba) Gl.glReadPixels(x, y, width, height, GL_RGBA, GL_UNSIGNED_BYTE, p);
        Gl.glBindFramebuffer(GL_FRAMEBUFFER, 0);
        Gl.glDeleteFramebuffers(1, &framebuffer);
        var r = new byte[width * height];
        for (int i = 0; i < r.Length; i++) r[i] = rgba[i * 4];
        return r;
    }

    /// <summary>A new texture name, deleted again: what GL hands out next.</summary>
    public uint NextTextureName()
    {
        uint t;
        Gl.glGenTextures(1, &t);
        Gl.glDeleteTextures(1, &t);
        return t;
    }

    public uint Error() => Gl.glGetError();

    /// <summary>An sRGB byte's value in linear light.</summary>
    public static double Linear(byte v)
    {
        double c = v / 255.0;
        return c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
    }

    private void DeleteFramebuffer()
    {
        uint framebuffer = _framebuffer, color = _color;
        if (framebuffer != 0) Gl.glDeleteFramebuffers(1, &framebuffer);
        if (color != 0) Gl.glDeleteTextures(1, &color);
        (_framebuffer, _color) = (0, 0);
    }

    public void Dispose()
    {
        DeleteFramebuffer();
        EglContext.Destroy(ref Egl);
    }
}

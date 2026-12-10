namespace Bibui.Gl;

/// <summary>
/// A GL framebuffer a platform presents: what a renderer bound to it draws into.
/// The platform owns it and keeps it current (the size on a resize); the
/// renderer reads it on every draw, on the loop's thread. What
/// <see cref="Bibui.Core.Draw.RasterPixels"/> is to CPU memory.
/// </summary>
public sealed class GlTarget
{
    /// <summary>
    /// The address of the context's native loader, <c>void* getProcAddress(const char* name)</c>
    /// (<c>eglGetProcAddress</c> on Wayland, <c>glfwGetProcAddress</c> on Silk): every
    /// GL function bibui calls is asked of it, once, by <see cref="GlFunctions.FromTarget"/>.
    /// An address, not a delegate, so the loader is data the platform hands over. Fixed for
    /// the window's life; the platform's. 0 is no loader.
    /// </summary>
    public nint GetProcAddress;

    /// <summary>The framebuffer drawn into: 0, the window's default. The platform's.</summary>
    public uint Framebuffer;

    /// <summary>The framebuffer's size in physical px, current from the last resize. The platform's.</summary>
    public int Width, Height;

    /// <summary>Stencil bits the framebuffer was made with: a renderer that clips with the stencil needs them.</summary>
    public int StencilBits;

    /// <summary>
    /// What the context is and how the framebuffer stores colour: desktop GL
    /// 3.3 with a linear framebuffer (the zero kind), or OpenGL ES 3.0 with an
    /// sRGB one, which a renderer blending in linear light needs. Fixed for
    /// the window's life; the platform's.
    /// </summary>
    public GlContextKind Kind;
}

/// <summary>
/// Which GL a context is, and how its window surface stores colour: what a
/// platform makes (the Wayland platform's <c>EglContext.Open</c>) and tells
/// the renderer on it through <see cref="GlTarget.Kind"/>. The zero kind is the context every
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

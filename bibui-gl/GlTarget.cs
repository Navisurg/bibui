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
    /// What the context is: desktop GL 3.3 (the zero kind), or OpenGL ES 3.0.
    /// Either framebuffer stores sRGB values as written. Fixed for the
    /// window's life; the platform's.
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
    /// OpenGL ES 3.0 and GLSL ES 3.00, with an 8-bit stencil: what the GL
    /// renderer draws on (#144, section 11). Its window surface stores sRGB
    /// values as written, as the desktop kind's does (#164: linear light for
    /// text only).
    /// </summary>
    Gles30Srgb,
}

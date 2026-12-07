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

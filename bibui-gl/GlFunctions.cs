using System.Text;

namespace Bibui.Gl;

/// <summary>
/// The GL functions bibui calls, as function pointers asked of the context's
/// loader once. Its fields are internal: a caller holds the table and passes it
/// to <see cref="GlTextures"/>, which makes the calls. Valid while the context
/// it was loaded on lives, on the thread where that context is current. The
/// zero table has nothing loaded, and <see cref="GlTextures"/> does nothing with
/// it (<see cref="Loaded"/>).
/// </summary>
public unsafe struct GlFunctions
{
    // Written by hand, one line each. The signatures are the PFNGL…PROC typedefs,
    // and the constants the #defines, of Khronos' GL/glcorearb.h from
    // KhronosGroup/OpenGL-Registry at commit
    // 6af574a14089ccfee87efe230ebcdd8742859813 (MIT). The C types map as: GLenum,
    // GLuint, GLbitfield → uint; GLint, GLsizei → int; const void* → void*.
    // GL 3.0 core, and BGRA uploads, which desktop GL takes.

    public const uint GL_TEXTURE_2D = 0x0DE1;
    public const uint GL_TEXTURE_MIN_FILTER = 0x2801;
    public const uint GL_TEXTURE_MAG_FILTER = 0x2800;
    public const uint GL_TEXTURE_WRAP_S = 0x2802;
    public const uint GL_TEXTURE_WRAP_T = 0x2803;
    public const uint GL_LINEAR = 0x2601;
    public const uint GL_NEAREST = 0x2600;
    public const uint GL_CLAMP_TO_EDGE = 0x812F;
    public const uint GL_R8 = 0x8229;
    public const uint GL_RG8 = 0x822B;
    public const uint GL_RGBA8 = 0x8058;
    public const uint GL_RED = 0x1903;
    public const uint GL_RG = 0x8227;
    public const uint GL_RGBA = 0x1908;
    public const uint GL_BGRA = 0x80E1;
    public const uint GL_UNSIGNED_BYTE = 0x1401;
    public const uint GL_UNPACK_ALIGNMENT = 0x0CF5;
    public const uint GL_UNPACK_ROW_LENGTH = 0x0CF2;
    public const uint GL_FRAMEBUFFER = 0x8D40;
    public const uint GL_READ_FRAMEBUFFER = 0x8CA8;
    public const uint GL_DRAW_FRAMEBUFFER = 0x8CA9;
    public const uint GL_COLOR_ATTACHMENT0 = 0x8CE0;
    public const uint GL_COLOR_BUFFER_BIT = 0x00004000;

    internal delegate* unmanaged<int, uint*, void> glGenTextures;                                        // (GLsizei n, GLuint *textures)
    internal delegate* unmanaged<int, uint*, void> glDeleteTextures;                                     // (GLsizei n, const GLuint *textures)
    internal delegate* unmanaged<uint, uint, void> glBindTexture;                                        // (GLenum target, GLuint texture)
    internal delegate* unmanaged<uint, uint, int, void> glTexParameteri;                                 // (GLenum target, GLenum pname, GLint param)
    internal delegate* unmanaged<uint, int, int, int, int, int, uint, uint, void*, void> glTexImage2D;    // (target, level, internalformat, width, height, border, format, type, const void *pixels)
    internal delegate* unmanaged<uint, int, int, int, int, int, uint, uint, void*, void> glTexSubImage2D; // (target, level, xoffset, yoffset, width, height, format, type, const void *pixels)
    internal delegate* unmanaged<uint, int, void> glPixelStorei;                                         // (GLenum pname, GLint param)
    internal delegate* unmanaged<int, uint*, void> glGenFramebuffers;                                    // (GLsizei n, GLuint *framebuffers)
    internal delegate* unmanaged<int, uint*, void> glDeleteFramebuffers;                                 // (GLsizei n, const GLuint *framebuffers)
    internal delegate* unmanaged<uint, uint, void> glBindFramebuffer;                                    // (GLenum target, GLuint framebuffer)
    internal delegate* unmanaged<uint, uint, uint, uint, int, void> glFramebufferTexture2D;              // (target, attachment, textarget, GLuint texture, GLint level)
    internal delegate* unmanaged<int, int, int, int, int, int, int, int, uint, uint, void> glBlitFramebuffer; // (srcX0, srcY0, srcX1, srcY1, dstX0, dstY0, dstX1, dstY1, GLbitfield mask, GLenum filter)

    /// <summary>
    /// The table, from <paramref name="target"/>'s loader. Throws, naming the
    /// function, when the context lacks one: a context bibui cannot draw with is
    /// found here, once, at the entry (rule C6).
    /// </summary>
    public static GlFunctions FromTarget(GlTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (target.GetProcAddress == 0) throw new ArgumentException("The GlTarget has no loader (GetProcAddress is 0).", nameof(target));
        var load = (delegate* unmanaged<byte*, nint>)target.GetProcAddress;
        var f = default(GlFunctions);
        string missing =
            (f.glGenTextures = (delegate* unmanaged<int, uint*, void>)Address(load, "glGenTextures\0"u8)) == null ? "glGenTextures"
            : (f.glDeleteTextures = (delegate* unmanaged<int, uint*, void>)Address(load, "glDeleteTextures\0"u8)) == null ? "glDeleteTextures"
            : (f.glBindTexture = (delegate* unmanaged<uint, uint, void>)Address(load, "glBindTexture\0"u8)) == null ? "glBindTexture"
            : (f.glTexParameteri = (delegate* unmanaged<uint, uint, int, void>)Address(load, "glTexParameteri\0"u8)) == null ? "glTexParameteri"
            : (f.glTexImage2D = (delegate* unmanaged<uint, int, int, int, int, int, uint, uint, void*, void>)Address(load, "glTexImage2D\0"u8)) == null ? "glTexImage2D"
            : (f.glTexSubImage2D = (delegate* unmanaged<uint, int, int, int, int, int, uint, uint, void*, void>)Address(load, "glTexSubImage2D\0"u8)) == null ? "glTexSubImage2D"
            : (f.glPixelStorei = (delegate* unmanaged<uint, int, void>)Address(load, "glPixelStorei\0"u8)) == null ? "glPixelStorei"
            : (f.glGenFramebuffers = (delegate* unmanaged<int, uint*, void>)Address(load, "glGenFramebuffers\0"u8)) == null ? "glGenFramebuffers"
            : (f.glDeleteFramebuffers = (delegate* unmanaged<int, uint*, void>)Address(load, "glDeleteFramebuffers\0"u8)) == null ? "glDeleteFramebuffers"
            : (f.glBindFramebuffer = (delegate* unmanaged<uint, uint, void>)Address(load, "glBindFramebuffer\0"u8)) == null ? "glBindFramebuffer"
            : (f.glFramebufferTexture2D = (delegate* unmanaged<uint, uint, uint, uint, int, void>)Address(load, "glFramebufferTexture2D\0"u8)) == null ? "glFramebufferTexture2D"
            : (f.glBlitFramebuffer = (delegate* unmanaged<int, int, int, int, int, int, int, int, uint, uint, void>)Address(load, "glBlitFramebuffer\0"u8)) == null ? "glBlitFramebuffer"
            : "";
        if (missing.Length > 0) throw new InvalidOperationException($"The GL context has no {missing}.");
        return f;
    }

    // A function's address from the loader, by its NUL-terminated name.
    private static nint Address(delegate* unmanaged<byte*, nint> load, ReadOnlySpan<byte> name)
    {
        fixed (byte* p = name) return load(p);
    }

    /// <summary>
    /// Whether <paramref name="f"/> was loaded. A table comes only from
    /// <see cref="FromTarget"/>, whole, or is the zero table, so its first
    /// function says which.
    /// </summary>
    public static bool Loaded(in GlFunctions f) => f.glGenTextures != null;

    /// <summary>
    /// <paramref name="name"/>'s address from <paramref name="target"/>'s loader, 0
    /// when it has none: for a library that loads its own functions through the
    /// same loader (Skia's <c>GRGlInterface</c>).
    /// </summary>
    public static nint ProcAddress(GlTarget target, string name)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (target.GetProcAddress == 0 || name.Length > 255) return 0;
        Span<byte> utf8 = stackalloc byte[256 * 3 + 1];
        int n = Encoding.UTF8.GetBytes(name, utf8);
        utf8[n] = 0;
        fixed (byte* p = utf8) return ((delegate* unmanaged<byte*, nint>)target.GetProcAddress)(p);
    }
}

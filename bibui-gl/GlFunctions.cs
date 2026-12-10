using System.Text;

namespace Bibui.Gl;

/// <summary>
/// The GL functions bibui calls, as function pointers asked of the context's
/// loader once. Its fields are internal: a caller holds the table and passes it
/// to <see cref="GlTextures"/> or a renderer of bibui's, which make the calls.
/// Valid while the context it was loaded on lives, on the thread where that
/// context is current. The zero table has nothing loaded, and
/// <see cref="GlTextures"/> does nothing with it (<see cref="Loaded"/>).
/// </summary>
public unsafe struct GlFunctions
{
    /// <summary>
    /// True when the context is OpenGL ES (its <c>GL_VERSION</c> begins
    /// "OpenGL ES"), false for desktop GL: asked of GL once, when the table is
    /// loaded (<see cref="FromTarget"/>), since a platform tells nothing of
    /// the context it made (#164). The GL renderer's shaders take their
    /// version line from it; BGRA textures are stored by it.
    /// </summary>
    public bool Es;

    // Written by hand, one line each. The signatures are the PFNGL…PROC typedefs,
    // and the constants the #defines, of Khronos' GL/glcorearb.h from
    // KhronosGroup/OpenGL-Registry at commit
    // 6af574a14089ccfee87efe230ebcdd8742859813 (MIT); GLES3/gl3.h at the same
    // commit has every one below with the same name, signature and value. The C
    // types map as: GLenum, GLuint, GLbitfield → uint; GLint, GLsizei → int;
    // GLsizeiptr, GLintptr → nint; GLboolean → byte; GLfloat → float;
    // const void* → void*. GL 3.3 core and GLES 3.0 both, and BGRA uploads:
    // desktop GL's GL_BGRA, which is also GLES' GL_BGRA_EXT
    // (EXT_texture_format_BGRA8888) by the same value (GlTextures; the GL
    // renderer swizzles instead).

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
    public const uint GL_RGBA32F = 0x8814;
    public const uint GL_RED = 0x1903;
    public const uint GL_RG = 0x8227;
    public const uint GL_RGBA = 0x1908;
    public const uint GL_BGRA = 0x80E1;
    public const uint GL_UNSIGNED_BYTE = 0x1401;
    public const uint GL_UNSIGNED_SHORT = 0x1403;
    public const uint GL_SHORT = 0x1402;
    public const uint GL_UNSIGNED_INT = 0x1405;
    public const uint GL_FLOAT = 0x1406;
    public const uint GL_HALF_FLOAT = 0x140B;
    public const uint GL_UNPACK_ALIGNMENT = 0x0CF5;
    public const uint GL_UNPACK_ROW_LENGTH = 0x0CF2;
    public const uint GL_UNPACK_SKIP_ROWS = 0x0CF3;
    public const uint GL_UNPACK_SKIP_PIXELS = 0x0CF4;
    public const uint GL_PACK_ALIGNMENT = 0x0D05;
    public const uint GL_FRAMEBUFFER = 0x8D40;
    public const uint GL_READ_FRAMEBUFFER = 0x8CA8;
    public const uint GL_DRAW_FRAMEBUFFER = 0x8CA9;
    public const uint GL_COLOR_ATTACHMENT0 = 0x8CE0;
    public const uint GL_FRAMEBUFFER_COMPLETE = 0x8CD5;
    public const uint GL_COLOR_BUFFER_BIT = 0x00004000;
    public const uint GL_STENCIL_BUFFER_BIT = 0x00000400;
    public const uint GL_TEXTURE0 = 0x84C0;
    public const uint GL_BLEND = 0x0BE2;
    public const uint GL_DEPTH_TEST = 0x0B71;
    public const uint GL_STENCIL_TEST = 0x0B90;
    public const uint GL_SCISSOR_TEST = 0x0C11;
    public const uint GL_CULL_FACE = 0x0B44;
    public const uint GL_ONE = 1;
    public const uint GL_ONE_MINUS_SRC_ALPHA = 0x0303;
    public const uint GL_ZERO = 0;
    public const uint GL_ONE_MINUS_SRC_COLOR = 0x0301;
    public const uint GL_VERTEX_SHADER = 0x8B31;
    public const uint GL_FRAGMENT_SHADER = 0x8B30;
    public const uint GL_COMPILE_STATUS = 0x8B81;
    public const uint GL_LINK_STATUS = 0x8B82;
    public const uint GL_ARRAY_BUFFER = 0x8892;
    public const uint GL_STREAM_DRAW = 0x88E0;
    public const uint GL_MAP_WRITE_BIT = 0x0002;
    public const uint GL_MAP_INVALIDATE_RANGE_BIT = 0x0004;
    public const uint GL_MAP_INVALIDATE_BUFFER_BIT = 0x0008;
    public const uint GL_MAP_UNSYNCHRONIZED_BIT = 0x0020;
    public const uint GL_TRIANGLE_STRIP = 0x0005;
    public const uint GL_MAX_TEXTURE_SIZE = 0x0D33;
    public const uint GL_TEXTURE_SWIZZLE_R = 0x8E42;
    public const uint GL_NO_ERROR = 0;
    public const uint GL_UNIFORM_BUFFER = 0x8A11;
    public const uint GL_PIXEL_UNPACK_BUFFER = 0x88EC;
    public const uint GL_MAX_UNIFORM_BLOCK_SIZE = 0x8A30;
    public const uint GL_INVALID_INDEX = 0xFFFFFFFF;
    public const uint GL_VERSION = 0x1F02;
    public const uint GL_TRIANGLES = 0x0004;
    public const uint GL_DYNAMIC_DRAW = 0x88E8;
    public const uint GL_COPY_READ_BUFFER = 0x8F36;
    public const uint GL_COPY_WRITE_BUFFER = 0x8F37;
    public const uint GL_RENDERBUFFER = 0x8D41;
    public const uint GL_DEPTH24_STENCIL8 = 0x88F0;
    public const uint GL_DEPTH_STENCIL_ATTACHMENT = 0x821A;
    public const uint GL_MAX_SAMPLES = 0x8D57;
    public const uint GL_FRONT = 0x0404;
    public const uint GL_BACK = 0x0405;
    public const uint GL_FRONT_AND_BACK = 0x0408;
    public const uint GL_ALWAYS = 0x0207;
    public const uint GL_NOTEQUAL = 0x0205;
    public const uint GL_KEEP = 0x1E00;
    public const uint GL_INVERT = 0x150A;
    public const uint GL_INCR_WRAP = 0x8507;
    public const uint GL_DECR_WRAP = 0x8508;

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

    // What a renderer drawing with GL itself calls besides (the GL renderer):
    // state, programs, buffers, vertex arrays, samplers and instanced draws.
    internal delegate* unmanaged<uint> glGetError;                                                       // (void)
    internal delegate* unmanaged<uint, byte*> glGetString;                                               // (GLenum name)
    internal delegate* unmanaged<uint, int*, void> glGetIntegerv;                                        // (GLenum pname, GLint *data)
    internal delegate* unmanaged<int, int, int, int, void> glViewport;                                   // (GLint x, GLint y, GLsizei width, GLsizei height)
    internal delegate* unmanaged<int, int, int, int, void> glScissor;                                    // (GLint x, GLint y, GLsizei width, GLsizei height)
    internal delegate* unmanaged<uint, void> glEnable;                                                   // (GLenum cap)
    internal delegate* unmanaged<uint, void> glDisable;                                                  // (GLenum cap)
    internal delegate* unmanaged<uint, uint, void> glBlendFunc;                                          // (GLenum sfactor, GLenum dfactor)
    internal delegate* unmanaged<float, float, float, float, void> glClearColor;                         // (GLfloat red, GLfloat green, GLfloat blue, GLfloat alpha)
    internal delegate* unmanaged<uint, void> glClear;                                                    // (GLbitfield mask)
    internal delegate* unmanaged<uint, void> glActiveTexture;                                            // (GLenum texture)
    internal delegate* unmanaged<uint, uint> glCheckFramebufferStatus;                                   // (GLenum target)
    internal delegate* unmanaged<int, int, int, int, uint, uint, void*, void> glReadPixels;              // (x, y, width, height, format, type, void *pixels)
    internal delegate* unmanaged<uint, uint> glCreateShader;                                             // (GLenum type)
    internal delegate* unmanaged<uint, int, byte**, int*, void> glShaderSource;                          // (GLuint shader, GLsizei count, const GLchar *const*string, const GLint *length)
    internal delegate* unmanaged<uint, void> glCompileShader;                                            // (GLuint shader)
    internal delegate* unmanaged<uint, uint, int*, void> glGetShaderiv;                                  // (GLuint shader, GLenum pname, GLint *params)
    internal delegate* unmanaged<uint, int, int*, byte*, void> glGetShaderInfoLog;                       // (GLuint shader, GLsizei bufSize, GLsizei *length, GLchar *infoLog)
    internal delegate* unmanaged<uint, void> glDeleteShader;                                             // (GLuint shader)
    internal delegate* unmanaged<uint> glCreateProgram;                                                  // (void)
    internal delegate* unmanaged<uint, uint, void> glAttachShader;                                       // (GLuint program, GLuint shader)
    internal delegate* unmanaged<uint, void> glLinkProgram;                                              // (GLuint program)
    internal delegate* unmanaged<uint, uint, int*, void> glGetProgramiv;                                 // (GLuint program, GLenum pname, GLint *params)
    internal delegate* unmanaged<uint, int, int*, byte*, void> glGetProgramInfoLog;                      // (GLuint program, GLsizei bufSize, GLsizei *length, GLchar *infoLog)
    internal delegate* unmanaged<uint, void> glDeleteProgram;                                            // (GLuint program)
    internal delegate* unmanaged<uint, void> glUseProgram;                                               // (GLuint program)
    internal delegate* unmanaged<uint, byte*, int> glGetUniformLocation;                                 // (GLuint program, const GLchar *name)
    internal delegate* unmanaged<int, int, void> glUniform1i;                                            // (GLint location, GLint v0)
    internal delegate* unmanaged<int, float, float, float, float, void> glUniform4f;                     // (GLint location, GLfloat v0, v1, v2, v3)
    internal delegate* unmanaged<int, uint*, void> glGenBuffers;                                         // (GLsizei n, GLuint *buffers)
    internal delegate* unmanaged<int, uint*, void> glDeleteBuffers;                                      // (GLsizei n, const GLuint *buffers)
    internal delegate* unmanaged<uint, uint, void> glBindBuffer;                                         // (GLenum target, GLuint buffer)
    internal delegate* unmanaged<uint, nint, void*, uint, void> glBufferData;                            // (GLenum target, GLsizeiptr size, const void *data, GLenum usage)
    internal delegate* unmanaged<uint, nint, nint, uint, void*> glMapBufferRange;                        // (GLenum target, GLintptr offset, GLsizeiptr length, GLbitfield access)
    internal delegate* unmanaged<uint, byte> glUnmapBuffer;                                              // (GLenum target)
    internal delegate* unmanaged<int, uint*, void> glGenVertexArrays;                                    // (GLsizei n, GLuint *arrays)
    internal delegate* unmanaged<int, uint*, void> glDeleteVertexArrays;                                 // (GLsizei n, const GLuint *arrays)
    internal delegate* unmanaged<uint, void> glBindVertexArray;                                          // (GLuint array)
    internal delegate* unmanaged<uint, void> glEnableVertexAttribArray;                                  // (GLuint index)
    internal delegate* unmanaged<uint, int, uint, byte, int, void*, void> glVertexAttribPointer;         // (index, size, type, GLboolean normalized, stride, const void *pointer)
    internal delegate* unmanaged<uint, int, uint, int, void*, void> glVertexAttribIPointer;              // (index, size, type, stride, const void *pointer)
    internal delegate* unmanaged<uint, uint, void> glVertexAttribDivisor;                                // (GLuint index, GLuint divisor)
    internal delegate* unmanaged<uint, nint, nint, void*, void> glBufferSubData;                         // (GLenum target, GLintptr offset, GLsizeiptr size, const void *data)
    internal delegate* unmanaged<uint, uint, uint, void> glBindBufferBase;                               // (GLenum target, GLuint index, GLuint buffer)
    internal delegate* unmanaged<uint, byte*, uint> glGetUniformBlockIndex;                              // (GLuint program, const GLchar *uniformBlockName)
    internal delegate* unmanaged<uint, uint, uint, void> glUniformBlockBinding;                          // (GLuint program, GLuint uniformBlockIndex, GLuint uniformBlockBinding)
    internal delegate* unmanaged<uint, int, int, int, void> glDrawArraysInstanced;                       // (GLenum mode, GLint first, GLsizei count, GLsizei instancecount)
    internal delegate* unmanaged<int, uint*, void> glGenSamplers;                                        // (GLsizei count, GLuint *samplers)
    internal delegate* unmanaged<int, uint*, void> glDeleteSamplers;                                     // (GLsizei count, const GLuint *samplers)
    internal delegate* unmanaged<uint, uint, void> glBindSampler;                                        // (GLuint unit, GLuint sampler)
    internal delegate* unmanaged<uint, uint, int, void> glSamplerParameteri;                             // (GLuint sampler, GLenum pname, GLint param)

    // What the GL renderer's path module calls besides (stencil-then-cover into
    // a multisampled target, resolved into a cell): the stencil, colour writes,
    // plain draws, renderbuffers and a buffer copy to grow its vertex buffer.
    internal delegate* unmanaged<uint, int, uint, void> glStencilFunc;                                   // (GLenum func, GLint ref, GLuint mask)
    internal delegate* unmanaged<uint, uint, uint, uint, void> glStencilOpSeparate;                      // (GLenum face, GLenum sfail, GLenum dpfail, GLenum dppass)
    internal delegate* unmanaged<byte, byte, byte, byte, void> glColorMask;                              // (GLboolean red, green, blue, alpha)
    internal delegate* unmanaged<uint, int, int, void> glDrawArrays;                                     // (GLenum mode, GLint first, GLsizei count)
    internal delegate* unmanaged<int, uint*, void> glGenRenderbuffers;                                   // (GLsizei n, GLuint *renderbuffers)
    internal delegate* unmanaged<int, uint*, void> glDeleteRenderbuffers;                                // (GLsizei n, const GLuint *renderbuffers)
    internal delegate* unmanaged<uint, uint, void> glBindRenderbuffer;                                   // (GLenum target, GLuint renderbuffer)
    internal delegate* unmanaged<uint, int, uint, int, int, void> glRenderbufferStorageMultisample;      // (GLenum target, GLsizei samples, GLenum internalformat, GLsizei width, GLsizei height)
    internal delegate* unmanaged<uint, uint, uint, uint, void> glFramebufferRenderbuffer;                // (GLenum target, GLenum attachment, GLenum renderbuffertarget, GLuint renderbuffer)
    internal delegate* unmanaged<uint, uint, nint, nint, nint, void> glCopyBufferSubData;                // (GLenum readTarget, GLenum writeTarget, GLintptr readOffset, GLintptr writeOffset, GLsizeiptr size)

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
        string missing = "";
        f.glGenTextures = (delegate* unmanaged<int, uint*, void>)Need(load, "glGenTextures\0"u8, ref missing);
        f.glDeleteTextures = (delegate* unmanaged<int, uint*, void>)Need(load, "glDeleteTextures\0"u8, ref missing);
        f.glBindTexture = (delegate* unmanaged<uint, uint, void>)Need(load, "glBindTexture\0"u8, ref missing);
        f.glTexParameteri = (delegate* unmanaged<uint, uint, int, void>)Need(load, "glTexParameteri\0"u8, ref missing);
        f.glTexImage2D = (delegate* unmanaged<uint, int, int, int, int, int, uint, uint, void*, void>)Need(load, "glTexImage2D\0"u8, ref missing);
        f.glTexSubImage2D = (delegate* unmanaged<uint, int, int, int, int, int, uint, uint, void*, void>)Need(load, "glTexSubImage2D\0"u8, ref missing);
        f.glPixelStorei = (delegate* unmanaged<uint, int, void>)Need(load, "glPixelStorei\0"u8, ref missing);
        f.glGenFramebuffers = (delegate* unmanaged<int, uint*, void>)Need(load, "glGenFramebuffers\0"u8, ref missing);
        f.glDeleteFramebuffers = (delegate* unmanaged<int, uint*, void>)Need(load, "glDeleteFramebuffers\0"u8, ref missing);
        f.glBindFramebuffer = (delegate* unmanaged<uint, uint, void>)Need(load, "glBindFramebuffer\0"u8, ref missing);
        f.glFramebufferTexture2D = (delegate* unmanaged<uint, uint, uint, uint, int, void>)Need(load, "glFramebufferTexture2D\0"u8, ref missing);
        f.glBlitFramebuffer = (delegate* unmanaged<int, int, int, int, int, int, int, int, uint, uint, void>)Need(load, "glBlitFramebuffer\0"u8, ref missing);
        f.glGetError = (delegate* unmanaged<uint>)Need(load, "glGetError\0"u8, ref missing);
        f.glGetString = (delegate* unmanaged<uint, byte*>)Need(load, "glGetString\0"u8, ref missing);
        f.glGetIntegerv = (delegate* unmanaged<uint, int*, void>)Need(load, "glGetIntegerv\0"u8, ref missing);
        f.glViewport = (delegate* unmanaged<int, int, int, int, void>)Need(load, "glViewport\0"u8, ref missing);
        f.glScissor = (delegate* unmanaged<int, int, int, int, void>)Need(load, "glScissor\0"u8, ref missing);
        f.glEnable = (delegate* unmanaged<uint, void>)Need(load, "glEnable\0"u8, ref missing);
        f.glDisable = (delegate* unmanaged<uint, void>)Need(load, "glDisable\0"u8, ref missing);
        f.glBlendFunc = (delegate* unmanaged<uint, uint, void>)Need(load, "glBlendFunc\0"u8, ref missing);
        f.glClearColor = (delegate* unmanaged<float, float, float, float, void>)Need(load, "glClearColor\0"u8, ref missing);
        f.glClear = (delegate* unmanaged<uint, void>)Need(load, "glClear\0"u8, ref missing);
        f.glActiveTexture = (delegate* unmanaged<uint, void>)Need(load, "glActiveTexture\0"u8, ref missing);
        f.glCheckFramebufferStatus = (delegate* unmanaged<uint, uint>)Need(load, "glCheckFramebufferStatus\0"u8, ref missing);
        f.glReadPixels = (delegate* unmanaged<int, int, int, int, uint, uint, void*, void>)Need(load, "glReadPixels\0"u8, ref missing);
        f.glCreateShader = (delegate* unmanaged<uint, uint>)Need(load, "glCreateShader\0"u8, ref missing);
        f.glShaderSource = (delegate* unmanaged<uint, int, byte**, int*, void>)Need(load, "glShaderSource\0"u8, ref missing);
        f.glCompileShader = (delegate* unmanaged<uint, void>)Need(load, "glCompileShader\0"u8, ref missing);
        f.glGetShaderiv = (delegate* unmanaged<uint, uint, int*, void>)Need(load, "glGetShaderiv\0"u8, ref missing);
        f.glGetShaderInfoLog = (delegate* unmanaged<uint, int, int*, byte*, void>)Need(load, "glGetShaderInfoLog\0"u8, ref missing);
        f.glDeleteShader = (delegate* unmanaged<uint, void>)Need(load, "glDeleteShader\0"u8, ref missing);
        f.glCreateProgram = (delegate* unmanaged<uint>)Need(load, "glCreateProgram\0"u8, ref missing);
        f.glAttachShader = (delegate* unmanaged<uint, uint, void>)Need(load, "glAttachShader\0"u8, ref missing);
        f.glLinkProgram = (delegate* unmanaged<uint, void>)Need(load, "glLinkProgram\0"u8, ref missing);
        f.glGetProgramiv = (delegate* unmanaged<uint, uint, int*, void>)Need(load, "glGetProgramiv\0"u8, ref missing);
        f.glGetProgramInfoLog = (delegate* unmanaged<uint, int, int*, byte*, void>)Need(load, "glGetProgramInfoLog\0"u8, ref missing);
        f.glDeleteProgram = (delegate* unmanaged<uint, void>)Need(load, "glDeleteProgram\0"u8, ref missing);
        f.glUseProgram = (delegate* unmanaged<uint, void>)Need(load, "glUseProgram\0"u8, ref missing);
        f.glGetUniformLocation = (delegate* unmanaged<uint, byte*, int>)Need(load, "glGetUniformLocation\0"u8, ref missing);
        f.glUniform1i = (delegate* unmanaged<int, int, void>)Need(load, "glUniform1i\0"u8, ref missing);
        f.glUniform4f = (delegate* unmanaged<int, float, float, float, float, void>)Need(load, "glUniform4f\0"u8, ref missing);
        f.glGenBuffers = (delegate* unmanaged<int, uint*, void>)Need(load, "glGenBuffers\0"u8, ref missing);
        f.glDeleteBuffers = (delegate* unmanaged<int, uint*, void>)Need(load, "glDeleteBuffers\0"u8, ref missing);
        f.glBindBuffer = (delegate* unmanaged<uint, uint, void>)Need(load, "glBindBuffer\0"u8, ref missing);
        f.glBufferData = (delegate* unmanaged<uint, nint, void*, uint, void>)Need(load, "glBufferData\0"u8, ref missing);
        f.glMapBufferRange = (delegate* unmanaged<uint, nint, nint, uint, void*>)Need(load, "glMapBufferRange\0"u8, ref missing);
        f.glUnmapBuffer = (delegate* unmanaged<uint, byte>)Need(load, "glUnmapBuffer\0"u8, ref missing);
        f.glGenVertexArrays = (delegate* unmanaged<int, uint*, void>)Need(load, "glGenVertexArrays\0"u8, ref missing);
        f.glDeleteVertexArrays = (delegate* unmanaged<int, uint*, void>)Need(load, "glDeleteVertexArrays\0"u8, ref missing);
        f.glBindVertexArray = (delegate* unmanaged<uint, void>)Need(load, "glBindVertexArray\0"u8, ref missing);
        f.glEnableVertexAttribArray = (delegate* unmanaged<uint, void>)Need(load, "glEnableVertexAttribArray\0"u8, ref missing);
        f.glVertexAttribPointer = (delegate* unmanaged<uint, int, uint, byte, int, void*, void>)Need(load, "glVertexAttribPointer\0"u8, ref missing);
        f.glVertexAttribIPointer = (delegate* unmanaged<uint, int, uint, int, void*, void>)Need(load, "glVertexAttribIPointer\0"u8, ref missing);
        f.glVertexAttribDivisor = (delegate* unmanaged<uint, uint, void>)Need(load, "glVertexAttribDivisor\0"u8, ref missing);
        f.glBufferSubData = (delegate* unmanaged<uint, nint, nint, void*, void>)Need(load, "glBufferSubData\0"u8, ref missing);
        f.glBindBufferBase = (delegate* unmanaged<uint, uint, uint, void>)Need(load, "glBindBufferBase\0"u8, ref missing);
        f.glGetUniformBlockIndex = (delegate* unmanaged<uint, byte*, uint>)Need(load, "glGetUniformBlockIndex\0"u8, ref missing);
        f.glUniformBlockBinding = (delegate* unmanaged<uint, uint, uint, void>)Need(load, "glUniformBlockBinding\0"u8, ref missing);
        f.glDrawArraysInstanced = (delegate* unmanaged<uint, int, int, int, void>)Need(load, "glDrawArraysInstanced\0"u8, ref missing);
        f.glGenSamplers = (delegate* unmanaged<int, uint*, void>)Need(load, "glGenSamplers\0"u8, ref missing);
        f.glDeleteSamplers = (delegate* unmanaged<int, uint*, void>)Need(load, "glDeleteSamplers\0"u8, ref missing);
        f.glBindSampler = (delegate* unmanaged<uint, uint, void>)Need(load, "glBindSampler\0"u8, ref missing);
        f.glSamplerParameteri = (delegate* unmanaged<uint, uint, int, void>)Need(load, "glSamplerParameteri\0"u8, ref missing);
        f.glStencilFunc = (delegate* unmanaged<uint, int, uint, void>)Need(load, "glStencilFunc\0"u8, ref missing);
        f.glStencilOpSeparate = (delegate* unmanaged<uint, uint, uint, uint, void>)Need(load, "glStencilOpSeparate\0"u8, ref missing);
        f.glColorMask = (delegate* unmanaged<byte, byte, byte, byte, void>)Need(load, "glColorMask\0"u8, ref missing);
        f.glDrawArrays = (delegate* unmanaged<uint, int, int, void>)Need(load, "glDrawArrays\0"u8, ref missing);
        f.glGenRenderbuffers = (delegate* unmanaged<int, uint*, void>)Need(load, "glGenRenderbuffers\0"u8, ref missing);
        f.glDeleteRenderbuffers = (delegate* unmanaged<int, uint*, void>)Need(load, "glDeleteRenderbuffers\0"u8, ref missing);
        f.glBindRenderbuffer = (delegate* unmanaged<uint, uint, void>)Need(load, "glBindRenderbuffer\0"u8, ref missing);
        f.glRenderbufferStorageMultisample = (delegate* unmanaged<uint, int, uint, int, int, void>)Need(load, "glRenderbufferStorageMultisample\0"u8, ref missing);
        f.glFramebufferRenderbuffer = (delegate* unmanaged<uint, uint, uint, uint, void>)Need(load, "glFramebufferRenderbuffer\0"u8, ref missing);
        f.glCopyBufferSubData = (delegate* unmanaged<uint, uint, nint, nint, nint, void>)Need(load, "glCopyBufferSubData\0"u8, ref missing);
        if (missing.Length > 0) throw new InvalidOperationException($"The GL context has no {missing}.");
        f.Es = EsFromVersion(Utf8(f.glGetString(GL_VERSION)));
        return f;
    }

    /// <summary>
    /// Whether a <c>GL_VERSION</c> string names OpenGL ES: GLES answers
    /// "OpenGL ES 3.0 …", desktop GL "3.3 …" (or "4.6 (Core Profile) …").
    /// </summary>
    public static bool EsFromVersion(ReadOnlySpan<byte> version) => version.StartsWith("OpenGL ES"u8);

    // A string GL returns, as its bytes; empty for null (no context current).
    private static ReadOnlySpan<byte> Utf8(byte* s) => s == null ? default : System.Runtime.InteropServices.MemoryMarshal.CreateReadOnlySpanFromNullTerminated(s);

    // A function's address from the loader, by its NUL-terminated name; the
    // first name the loader has no address for is kept in missing.
    private static nint Need(delegate* unmanaged<byte*, nint> load, ReadOnlySpan<byte> name, ref string missing)
    {
        nint at;
        fixed (byte* p = name) at = load(p);
        if (at == 0 && missing.Length == 0) missing = Encoding.ASCII.GetString(name[..^1]);
        return at;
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

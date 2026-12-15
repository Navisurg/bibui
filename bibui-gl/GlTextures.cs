using Bibui.Core.Draw;
using static Bibui.Gl.GlFunctions;

namespace Bibui.Gl;

/// <summary>
/// GL textures, made, filled and deleted: what a renderer on a GL context makes
/// its textures with. The renderer keeps the ids in its own table and hands out
/// handles; this knows nothing of handles.
///
/// <para>On the thread where the context is current, with the context's
/// <see cref="GlFunctions"/>. Each call moves the texture binding and the pixel
/// store: a renderer that caches GL state (Skia) resets it before it draws
/// again.</para>
///
/// <para>The zero table (<c>default(GlFunctions)</c>, nothing loaded) is a
/// valid argument (rule A8): <see cref="Create"/> makes no texture and returns
/// 0, and <see cref="Upload"/> and <see cref="Delete"/> do nothing. Each checks
/// it once, at its entry.</para>
/// </summary>
public static unsafe class GlTextures
{
    /// <summary>
    /// A new <paramref name="width"/> × <paramref name="height"/> texture of
    /// <paramref name="format"/>, sampled linearly and clamped, its pixels zero,
    /// and its GL name.
    /// </summary>
    public static uint Create(in GlFunctions gl, TextureFormat format, int width, int height)
    {
        if (!GlFunctions.Loaded(gl)) return 0;
        uint id;
        gl.glGenTextures(1, &id);
        gl.glBindTexture(GL_TEXTURE_2D, id);
        // Without mipmaps a texture is complete only with a non-mipmap filter.
        gl.glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, (int)GL_LINEAR);
        gl.glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MAG_FILTER, (int)GL_LINEAR);
        gl.glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_S, (int)GL_CLAMP_TO_EDGE);
        gl.glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_T, (int)GL_CLAMP_TO_EDGE);
        gl.glTexImage2D(GL_TEXTURE_2D, 0, (int)(gl.Es && format == TextureFormat.BGRA8 ? GL_BGRA : InternalFormat(format)), width, height, 0,
            PixelFormat(format), GL_UNSIGNED_BYTE, null);
        return id;
    }

    /// <summary>Overwrites the whole texture with <paramref name="pixels"/>, rows <paramref name="rowBytes"/> apart.</summary>
    public static void Upload(in GlFunctions gl, uint texture, TextureFormat format, int width, int height, ReadOnlySpan<byte> pixels, int rowBytes)
    {
        if (!GlFunctions.Loaded(gl)) return;
        gl.glBindTexture(GL_TEXTURE_2D, texture);
        // Rows of a 1-, 2- or 3-byte format need not start on 4 bytes.
        gl.glPixelStorei(GL_UNPACK_ALIGNMENT, 1);
        gl.glPixelStorei(GL_UNPACK_ROW_LENGTH, rowBytes / format.BytesPerPixel());
        fixed (byte* p = pixels)
            gl.glTexSubImage2D(GL_TEXTURE_2D, 0, 0, 0, width, height, PixelFormat(format), GL_UNSIGNED_BYTE, p);
        gl.glPixelStorei(GL_UNPACK_ROW_LENGTH, 0);
        gl.glPixelStorei(GL_UNPACK_ALIGNMENT, 4);
    }

    public static void Delete(in GlFunctions gl, uint texture)
    {
        if (GlFunctions.Loaded(gl)) gl.glDeleteTextures(1, &texture);
    }

    /// <summary>
    /// The sized format a texture of <paramref name="format"/> is stored as on
    /// desktop GL (a GL enum). A8 is one red channel, read as alpha by whoever
    /// samples it. On OpenGL ES a BGRA8 texture is stored as GL_BGRA_EXT
    /// (EXT_texture_format_BGRA8888, unsized), the only internal format ES
    /// takes BGRA bytes into.
    /// </summary>
    public static uint InternalFormat(TextureFormat format) => format switch
    {
        TextureFormat.R8 or TextureFormat.A8 => GL_R8,
        TextureFormat.RG8 => GL_RG8,
        TextureFormat.RGB8 => GL_RGB8,   // the driver keeps it as it likes, alpha 1
        _ => GL_RGBA8,   // RGBA8 and BGRA8: the driver swizzles BGRA on upload
    };

    // The layout a format's bytes are handed over in.
    private static uint PixelFormat(TextureFormat format) => format switch
    {
        TextureFormat.R8 or TextureFormat.A8 => GL_RED,
        TextureFormat.RG8 => GL_RG,
        TextureFormat.RGB8 => GL_RGB,
        TextureFormat.BGRA8 => GL_BGRA,
        _ => GL_RGBA,
    };
}

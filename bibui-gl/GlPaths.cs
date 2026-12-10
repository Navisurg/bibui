using System.Numerics;
using Bibui.Core.Draw;
using static Bibui.Gl.GlFunctions;

namespace Bibui.Gl;

/// <summary>
/// The path pass's GL objects and the three commands it carries out for the
/// submit (#144, section 9; #164): a path's vertices uploaded, the vertex
/// buffer grown, and covers. What is covered where, and every cache, is the
/// build's (<see cref="GpuPaths"/>); this file is only its GL.
///
/// <para><b>A cover</b> (<see cref="GpuCover"/>) is stencil-then-cover: the
/// fan's triangles are drawn into the stencil of a 4× multisampled R8 target
/// with colour writes off (even-odd by inverting, non-zero by incrementing
/// front faces and decrementing back faces); one quad over the tile then
/// writes the cover's coverage where the stencil is not 0, and the target is
/// resolved with <c>glBlitFramebuffer</c>: in place, into a single-sampled
/// texture of its size (GLES 3.0 resolves only to the same rectangle), then
/// copied into the tile of the path page or of the transient texture. The
/// antialiasing is the multisampling's.</para>
///
/// <para><b>GL objects</b>, all made at first use and deleted in
/// <see cref="Dispose"/>: the stencil program, a vertex array and the vertex
/// buffer (grown by copying on the GPU, never shrunk), the multisampled target
/// (two renderbuffers, grown to the largest tile, at most
/// <see cref="GpuPaths.TileSide"/> a side) and its resolve texture, the page
/// (an R8 texture of <see cref="GpuPaths.PageSide"/>²) and the transient
/// texture (R8, grown to the largest region drawn), each with its framebuffer.
/// The renderer's, on its thread; a cover changes the framebuffer, viewport,
/// program and vertex array, which the submit sets again.</para>
/// </summary>
internal sealed unsafe class GlPaths
{
    public uint Program;
    public int LinearAt, OffsetAt, CoverAt;             // the program's uniforms
    public uint Array, Vertices;                        // the fans' vertex array and buffer: two floats a vertex, local px
    public int VertexCapacity;                          // vertices the buffer holds
    public int Samples = -1;                            // the target's: 4, or what the context has; -1 until asked
    public uint Target, TargetColor, TargetStencil;     // the multisampled target: a framebuffer and its renderbuffers
    public uint Resolved, ResolvedFramebuffer;          // the target resolved in place: R8, its size
    public int TargetWidth, TargetHeight;
    public uint Page, PageFramebuffer;                  // the path page, R8, made at the first cover into it
    public uint Transient, TransientFramebuffer;        // the transient texture, R8, made at the first transient cover
    public int TransientWidth, TransientHeight;

    /// <summary>The stencil program's vertex stage, after the version line.</summary>
    public const string VertexSource = """
        precision highp float;
        layout(location = 0) in vec2 a_pos;     // local px
        uniform vec4 u_linear;                  // the transform's linear part: m11, m12, m21, m22
        uniform vec4 u_offset;                  // xy: where local 0 lands in the tile; zw: 2 / the tile's size
        uniform vec4 u_cover;                   // x: 1 for the cover quad; y: the coverage it writes; zw: the tile's size
        void main()
        {
            vec2 p = u_cover.x != 0.0
                ? vec2(float(gl_VertexID & 1), float(gl_VertexID >> 1)) * u_cover.zw
                : vec2(a_pos.x * u_linear.x + a_pos.y * u_linear.z, a_pos.x * u_linear.y + a_pos.y * u_linear.w) + u_offset.xy;
            gl_Position = vec4(p * u_offset.zw - 1.0, 0.0, 1.0);
        }
        """;

    /// <summary>The stencil program's fragment stage: the cover's coverage; the fans write no colour.</summary>
    public const string FragmentSource = """
        precision highp float;
        uniform vec4 u_cover;
        out vec4 o_color;
        void main() { o_color = vec4(u_cover.y); }
        """;

    /// <summary>The pass on <paramref name="gl"/>'s context, drawing with <paramref name="program"/>, its stencil program (the renderer's to compile).</summary>
    public static void Make(GlPaths p, in GlFunctions gl, uint program)
    {
        p.Program = program;
        p.LinearAt = Uniform(gl, program, "u_linear\0"u8);
        p.OffsetAt = Uniform(gl, program, "u_offset\0"u8);
        p.CoverAt = Uniform(gl, program, "u_cover\0"u8);
        uint a;
        gl.glGenVertexArrays(1, &a);
        p.Array = a;
        gl.glGenBuffers(1, &a);
        p.Vertices = a;
        gl.glBindVertexArray(p.Array);
        gl.glBindBuffer(GL_ARRAY_BUFFER, p.Vertices);
        gl.glEnableVertexAttribArray(0);
        gl.glVertexAttribPointer(0, 2, GL_FLOAT, 0, 8, null);
        gl.glBindVertexArray(0);
    }

    private static int Uniform(in GlFunctions gl, uint program, ReadOnlySpan<byte> name)
    {
        fixed (byte* n = name) return gl.glGetUniformLocation(program, n);
    }

    // ── The commands ─────────────────────────────────────────────────────────

    /// <summary>The vertex buffer made <paramref name="capacity"/> vertices, its first <paramref name="keep"/> copied over on the GPU.</summary>
    public static void Grow(GlPaths p, in GlFunctions gl, int capacity, int keep)
    {
        uint grown;
        gl.glGenBuffers(1, &grown);
        gl.glBindBuffer(GL_COPY_WRITE_BUFFER, grown);
        gl.glBufferData(GL_COPY_WRITE_BUFFER, (nint)capacity * 8, null, GL_DYNAMIC_DRAW);
        if (keep > 0 && p.VertexCapacity > 0)
        {
            gl.glBindBuffer(GL_COPY_READ_BUFFER, p.Vertices);
            gl.glCopyBufferSubData(GL_COPY_READ_BUFFER, GL_COPY_WRITE_BUFFER, 0, 0, (nint)Math.Min(keep, p.VertexCapacity) * 8);
        }
        uint old = p.Vertices;
        gl.glDeleteBuffers(1, &old);
        (p.Vertices, p.VertexCapacity) = (grown, capacity);
        gl.glBindVertexArray(p.Array);
        gl.glBindBuffer(GL_ARRAY_BUFFER, p.Vertices);
        gl.glVertexAttribPointer(0, 2, GL_FLOAT, 0, 8, null);
        gl.glBindVertexArray(0);
    }

    /// <summary><paramref name="vertices"/> into the vertex buffer from vertex <paramref name="first"/>.</summary>
    public static void Upload(GlPaths p, in GlFunctions gl, int first, ReadOnlySpan<Vector2> vertices)
    {
        gl.glBindBuffer(GL_ARRAY_BUFFER, p.Vertices);
        fixed (Vector2* v = vertices) gl.glBufferSubData(GL_ARRAY_BUFFER, (nint)first * 8, (nint)vertices.Length * 8, v);
    }

    /// <summary>
    /// Stencil, then cover, the cover's fan into its tile of the multisampled
    /// target, resolved into the page or the transient texture at the tile's
    /// place. Leaves blending on, the stencil test off and colour writes on, as
    /// the submit draws; the framebuffer, viewport, program and vertex array
    /// are the submit's to set again.
    /// </summary>
    public static void Cover(GlPaths p, in GlFunctions gl, in GpuCover c)
    {
        int w = c.W, h = c.H;
        if (w > p.TargetWidth || h > p.TargetHeight) GrowTarget(p, gl, w, h);
        uint into;
        if (c.Transient)
        {
            if (c.NeedW > p.TransientWidth || c.NeedH > p.TransientHeight) GrowTransient(p, gl, c.NeedW, c.NeedH);
            into = p.TransientFramebuffer;
        }
        else
        {
            if (p.Page == 0) (p.Page, p.PageFramebuffer) = R8Target(gl, GpuPaths.PageSide, GpuPaths.PageSide);
            into = p.PageFramebuffer;
        }
        gl.glBindFramebuffer(GL_FRAMEBUFFER, p.Target);
        gl.glViewport(0, 0, w, h);
        gl.glEnable(GL_SCISSOR_TEST);
        gl.glScissor(0, 0, w, h);
        gl.glClearColor(0f, 0f, 0f, 0f);
        gl.glClear(GL_COLOR_BUFFER_BIT | GL_STENCIL_BUFFER_BIT);
        gl.glDisable(GL_SCISSOR_TEST);
        gl.glDisable(GL_BLEND);
        gl.glUseProgram(p.Program);
        gl.glBindVertexArray(p.Array);
        gl.glUniform4f(p.LinearAt, c.M11, c.M12, c.M21, c.M22);
        gl.glUniform4f(p.OffsetAt, c.OffsetX, c.OffsetY, 2f / w, 2f / h);

        // The stencil: each fan's triangles count their winding into it.
        gl.glUniform4f(p.CoverAt, 0f, c.Coverage, w, h);
        gl.glColorMask(0, 0, 0, 0);
        gl.glEnable(GL_STENCIL_TEST);
        gl.glStencilFunc(GL_ALWAYS, 0, 0xFF);
        if (c.Rule == PathFillRule.EvenOdd) gl.glStencilOpSeparate(GL_FRONT_AND_BACK, GL_KEEP, GL_KEEP, GL_INVERT);
        else
        {
            gl.glStencilOpSeparate(GL_FRONT, GL_KEEP, GL_KEEP, GL_INCR_WRAP);
            gl.glStencilOpSeparate(GL_BACK, GL_KEEP, GL_KEEP, GL_DECR_WRAP);
        }
        gl.glDrawArrays(GL_TRIANGLES, c.VertexStart, c.VertexCount);

        // The cover: the tile's quad, its coverage where the stencil is not 0.
        gl.glColorMask(1, 1, 1, 1);
        gl.glStencilFunc(GL_NOTEQUAL, 0, 0xFF);
        gl.glStencilOpSeparate(GL_FRONT_AND_BACK, GL_KEEP, GL_KEEP, GL_KEEP);
        gl.glUniform4f(p.CoverAt, 1f, c.Coverage, w, h);
        gl.glDrawArrays(GL_TRIANGLE_STRIP, 0, 4);
        gl.glDisable(GL_STENCIL_TEST);
        gl.glEnable(GL_BLEND);
        gl.glBindVertexArray(0);

        // The resolve: the samples averaged in place, then copied into the tile.
        gl.glBindFramebuffer(GL_READ_FRAMEBUFFER, p.Target);
        gl.glBindFramebuffer(GL_DRAW_FRAMEBUFFER, p.ResolvedFramebuffer);
        gl.glBlitFramebuffer(0, 0, w, h, 0, 0, w, h, GL_COLOR_BUFFER_BIT, GL_NEAREST);
        gl.glBindFramebuffer(GL_READ_FRAMEBUFFER, p.ResolvedFramebuffer);
        gl.glBindFramebuffer(GL_DRAW_FRAMEBUFFER, into);
        gl.glBlitFramebuffer(0, 0, w, h, c.X, c.Y, c.X + w, c.Y + h, GL_COLOR_BUFFER_BIT, GL_NEAREST);
    }

    // ── The targets ──────────────────────────────────────────────────────────

    // The multisampled target, made again at least w × h (sides in powers of
    // two, at most TileSide): an R8 colour and a stencil, Samples each, and
    // the texture it resolves into. A context that cannot multisample R8 gets
    // one sample, and aliased paths.
    private static void GrowTarget(GlPaths p, in GlFunctions gl, int w, int h)
    {
        if (p.Samples < 0)
        {
            int max;
            gl.glGetIntegerv(GL_MAX_SAMPLES, &max);
            p.Samples = Math.Clamp(max, 0, 4);
        }
        int tw = Math.Max(p.TargetWidth, (int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(w, 64)));
        int th = Math.Max(p.TargetHeight, (int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(h, 64)));
        uint framebuffer = p.Target, color = p.TargetColor, stencil = p.TargetStencil;
        if (color != 0) gl.glDeleteRenderbuffers(1, &color);
        if (stencil != 0) gl.glDeleteRenderbuffers(1, &stencil);
        if (framebuffer == 0) gl.glGenFramebuffers(1, &framebuffer);
        gl.glGenRenderbuffers(1, &color);
        gl.glGenRenderbuffers(1, &stencil);
        gl.glBindFramebuffer(GL_FRAMEBUFFER, framebuffer);
        while (true)
        {
            gl.glBindRenderbuffer(GL_RENDERBUFFER, color);
            gl.glRenderbufferStorageMultisample(GL_RENDERBUFFER, p.Samples, GL_R8, tw, th);
            gl.glBindRenderbuffer(GL_RENDERBUFFER, stencil);
            gl.glRenderbufferStorageMultisample(GL_RENDERBUFFER, p.Samples, GL_DEPTH24_STENCIL8, tw, th);
            gl.glFramebufferRenderbuffer(GL_FRAMEBUFFER, GL_COLOR_ATTACHMENT0, GL_RENDERBUFFER, color);
            gl.glFramebufferRenderbuffer(GL_FRAMEBUFFER, GL_DEPTH_STENCIL_ATTACHMENT, GL_RENDERBUFFER, stencil);
            if (gl.glCheckFramebufferStatus(GL_FRAMEBUFFER) == GL_FRAMEBUFFER_COMPLETE || p.Samples == 0) break;
            p.Samples = 0;
        }
        gl.glBindRenderbuffer(GL_RENDERBUFFER, 0);
        (p.Target, p.TargetColor, p.TargetStencil, p.TargetWidth, p.TargetHeight) = (framebuffer, color, stencil, tw, th);
        uint resolved = p.Resolved, resolvedFramebuffer = p.ResolvedFramebuffer;
        if (resolved != 0) gl.glDeleteTextures(1, &resolved);
        if (resolvedFramebuffer != 0) gl.glDeleteFramebuffers(1, &resolvedFramebuffer);
        (p.Resolved, p.ResolvedFramebuffer) = R8Target(gl, tw, th);
    }

    // The transient texture, made again at least w × h (sides in powers of two).
    private static void GrowTransient(GlPaths p, in GlFunctions gl, int w, int h)
    {
        int tw = Math.Max(p.TransientWidth, (int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(w, 64)));
        int th = Math.Max(p.TransientHeight, (int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(h, 64)));
        uint texture = p.Transient, framebuffer = p.TransientFramebuffer;
        if (texture != 0) gl.glDeleteTextures(1, &texture);
        if (framebuffer != 0) gl.glDeleteFramebuffers(1, &framebuffer);
        (p.Transient, p.TransientFramebuffer) = R8Target(gl, tw, th);
        (p.TransientWidth, p.TransientHeight) = (tw, th);
    }

    private static (uint Texture, uint Framebuffer) R8Target(in GlFunctions gl, int w, int h)
    {
        uint texture, framebuffer;
        gl.glGenTextures(1, &texture);
        gl.glBindTexture(GL_TEXTURE_2D, texture);
        gl.glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, (int)GL_NEAREST);
        gl.glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MAG_FILTER, (int)GL_NEAREST);
        gl.glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_S, (int)GL_CLAMP_TO_EDGE);
        gl.glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_T, (int)GL_CLAMP_TO_EDGE);
        gl.glTexImage2D(GL_TEXTURE_2D, 0, (int)GL_R8, w, h, 0, GL_RED, GL_UNSIGNED_BYTE, null);
        gl.glGenFramebuffers(1, &framebuffer);
        gl.glBindFramebuffer(GL_FRAMEBUFFER, framebuffer);
        gl.glFramebufferTexture2D(GL_FRAMEBUFFER, GL_COLOR_ATTACHMENT0, GL_TEXTURE_2D, texture, 0);
        return (texture, framebuffer);
    }

    /// <summary>Deletes the pass's GL objects, its program among them.</summary>
    public static void Dispose(GlPaths p, in GlFunctions gl)
    {
        foreach (uint o in (ReadOnlySpan<uint>)[p.Page, p.Transient, p.Resolved])
        {
            uint texture = o;
            if (texture != 0) gl.glDeleteTextures(1, &texture);
        }
        foreach (uint o in (ReadOnlySpan<uint>)[p.Target, p.PageFramebuffer, p.TransientFramebuffer, p.ResolvedFramebuffer])
        {
            uint framebuffer = o;
            if (framebuffer != 0) gl.glDeleteFramebuffers(1, &framebuffer);
        }
        foreach (uint o in (ReadOnlySpan<uint>)[p.TargetColor, p.TargetStencil])
        {
            uint renderbuffer = o;
            if (renderbuffer != 0) gl.glDeleteRenderbuffers(1, &renderbuffer);
        }
        uint vertices = p.Vertices, array = p.Array;
        if (vertices != 0) gl.glDeleteBuffers(1, &vertices);
        if (array != 0) gl.glDeleteVertexArrays(1, &array);
        if (p.Program != 0) gl.glDeleteProgram(p.Program);
        (p.Page, p.Transient, p.Resolved, p.Target, p.PageFramebuffer, p.TransientFramebuffer, p.ResolvedFramebuffer) = (0, 0, 0, 0, 0, 0, 0);
        (p.TargetColor, p.TargetStencil, p.Vertices, p.Array, p.Program, p.VertexCapacity) = (0, 0, 0, 0, 0, 0);
        (p.TargetWidth, p.TargetHeight, p.TransientWidth, p.TransientHeight) = (0, 0, 0, 0);
    }
}

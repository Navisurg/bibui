using Bibui.Gl;

namespace BibuiBench;

/// <summary>
/// The GL calls the runner makes itself, on the window's context (or the
/// unpaced mode's surfaceless one), through its loader
/// (<see cref="GlTarget.GetProcAddress"/>): timer queries for the GPU's time
/// per frame, reading the framebuffer back, and the unpaced mode's offscreen
/// framebuffer and the name of the GPU it runs on. Written from
/// <c>GL/glcorearb.h</c>; the queries are GL 3.3 core (ARB_timer_query) on the
/// desktop contexts, and <c>EXT_disjoint_timer_query</c> on OpenGL ES 3.0
/// (Mesa has it), whose 64-bit result is the EXT name: which one is asked of
/// GL (<c>GL_VERSION</c>), as the GL renderer asks it. Zero is valid: with no
/// loader, or a context without timer queries, nothing is timed and every GPU
/// time reads 0.
///
/// <para>Queries: a ring of <see cref="Ring"/> query objects, one per frame
/// in flight. A frame's result is read when its slot comes round again,
/// <see cref="Ring"/> frames later, so the read does not wait on the GPU;
/// if it is not done by then, it waits, which only delays that frame.</para>
/// </summary>
internal unsafe struct BenchGl : IDisposable
{
    private const uint GL_TIME_ELAPSED = 0x88BF, GL_QUERY_RESULT = 0x8866;
    private const uint GL_READ_FRAMEBUFFER = 0x8CA8, GL_RGBA = 0x1908, GL_UNSIGNED_BYTE = 0x1401, GL_PACK_ALIGNMENT = 0x0D05;
    private const uint GL_FRAMEBUFFER = 0x8D40, GL_RENDERBUFFER = 0x8D41, GL_COLOR_ATTACHMENT0 = 0x8CE0, GL_FRAMEBUFFER_COMPLETE = 0x8CD5, GL_RENDERER = 0x1F01;
    public const int Ring = 4;

    private delegate* unmanaged<int, uint*, void> _genQueries;        // glGenQueries(GLsizei n, GLuint *ids)
    private delegate* unmanaged<int, uint*, void> _deleteQueries;     // glDeleteQueries(GLsizei n, const GLuint *ids)
    private delegate* unmanaged<uint, uint, void> _beginQuery;        // glBeginQuery(GLenum target, GLuint id)
    private delegate* unmanaged<uint, void> _endQuery;                // glEndQuery(GLenum target)
    private delegate* unmanaged<uint, uint, ulong*, void> _queryU64;  // glGetQueryObjectui64v(GLuint id, GLenum pname, GLuint64 *params)
    private delegate* unmanaged<int, int, int, int, uint, uint, void*, void> _readPixels; // glReadPixels(x, y, w, h, format, type, pixels)
    private delegate* unmanaged<uint, uint, void> _bindFramebuffer;   // glBindFramebuffer(GLenum target, GLuint framebuffer)
    private delegate* unmanaged<uint, int, void> _pixelStorei;        // glPixelStorei(GLenum pname, GLint param)
    private delegate* unmanaged<uint, byte*> _getString;              // glGetString(GLenum name)
    private delegate* unmanaged<int, uint*, void> _genFramebuffers;   // glGenFramebuffers(GLsizei n, GLuint *framebuffers)
    private delegate* unmanaged<int, uint*, void> _deleteFramebuffers; // glDeleteFramebuffers(GLsizei n, const GLuint *framebuffers)
    private delegate* unmanaged<int, uint*, void> _genRenderbuffers;  // glGenRenderbuffers(GLsizei n, GLuint *renderbuffers)
    private delegate* unmanaged<int, uint*, void> _deleteRenderbuffers; // glDeleteRenderbuffers(GLsizei n, const GLuint *renderbuffers)
    private delegate* unmanaged<uint, uint, void> _bindRenderbuffer;  // glBindRenderbuffer(GLenum target, GLuint renderbuffer)
    private delegate* unmanaged<uint, uint, int, int, void> _renderbufferStorage;          // glRenderbufferStorage(target, internalformat, width, height)
    private delegate* unmanaged<uint, uint, uint, uint, void> _framebufferRenderbuffer;    // glFramebufferRenderbuffer(target, attachment, renderbuffertarget, renderbuffer)
    private delegate* unmanaged<uint, uint> _checkFramebufferStatus;  // glCheckFramebufferStatus(GLenum target)

    // The ring's query objects; 0 where there is none. Made by FromTarget, freed by Dispose.
    private fixed uint _queries[Ring];
    // Which slots have a query in flight, and the frame index each was begun for.
    private fixed long _frameOf[Ring];

    public static BenchGl FromTarget(GlTarget target)
    {
        var gl = new BenchGl();
        if (target.GetProcAddress == 0) return gl;
        var load = (delegate* unmanaged<byte*, nint>)target.GetProcAddress;
        fixed (byte* n = "glGenQueries\0"u8) gl._genQueries = (delegate* unmanaged<int, uint*, void>)load(n);
        fixed (byte* n = "glDeleteQueries\0"u8) gl._deleteQueries = (delegate* unmanaged<int, uint*, void>)load(n);
        fixed (byte* n = "glBeginQuery\0"u8) gl._beginQuery = (delegate* unmanaged<uint, uint, void>)load(n);
        fixed (byte* n = "glEndQuery\0"u8) gl._endQuery = (delegate* unmanaged<uint, void>)load(n);
        byte* version = null;
        fixed (byte* n = "glGetString\0"u8) gl._getString = (delegate* unmanaged<uint, byte*>)load(n);
        if (gl._getString != null) version = gl._getString(GlFunctions.GL_VERSION);
        if (version != null && GlFunctions.EsFromVersion(System.Runtime.InteropServices.MemoryMarshal.CreateReadOnlySpanFromNullTerminated(version)))
            fixed (byte* n = "glGetQueryObjectui64vEXT\0"u8) gl._queryU64 = (delegate* unmanaged<uint, uint, ulong*, void>)load(n);
        else
            fixed (byte* n = "glGetQueryObjectui64v\0"u8) gl._queryU64 = (delegate* unmanaged<uint, uint, ulong*, void>)load(n);
        fixed (byte* n = "glReadPixels\0"u8) gl._readPixels = (delegate* unmanaged<int, int, int, int, uint, uint, void*, void>)load(n);
        fixed (byte* n = "glBindFramebuffer\0"u8) gl._bindFramebuffer = (delegate* unmanaged<uint, uint, void>)load(n);
        fixed (byte* n = "glPixelStorei\0"u8) gl._pixelStorei = (delegate* unmanaged<uint, int, void>)load(n);
        fixed (byte* n = "glGenFramebuffers\0"u8) gl._genFramebuffers = (delegate* unmanaged<int, uint*, void>)load(n);
        fixed (byte* n = "glDeleteFramebuffers\0"u8) gl._deleteFramebuffers = (delegate* unmanaged<int, uint*, void>)load(n);
        fixed (byte* n = "glGenRenderbuffers\0"u8) gl._genRenderbuffers = (delegate* unmanaged<int, uint*, void>)load(n);
        fixed (byte* n = "glDeleteRenderbuffers\0"u8) gl._deleteRenderbuffers = (delegate* unmanaged<int, uint*, void>)load(n);
        fixed (byte* n = "glBindRenderbuffer\0"u8) gl._bindRenderbuffer = (delegate* unmanaged<uint, uint, void>)load(n);
        fixed (byte* n = "glRenderbufferStorage\0"u8) gl._renderbufferStorage = (delegate* unmanaged<uint, uint, int, int, void>)load(n);
        fixed (byte* n = "glFramebufferRenderbuffer\0"u8) gl._framebufferRenderbuffer = (delegate* unmanaged<uint, uint, uint, uint, void>)load(n);
        fixed (byte* n = "glCheckFramebufferStatus\0"u8) gl._checkFramebufferStatus = (delegate* unmanaged<uint, uint>)load(n);
        if (gl._genQueries != null && gl._queryU64 != null) gl._genQueries(Ring, gl._queries);
        for (int i = 0; i < Ring; i++) gl._frameOf[i] = -1;
        return gl;
    }

    /// <summary>Starts timing frame <paramref name="frame"/>'s GPU work. Returns the frame whose time is now known and writes it to <paramref name="ns"/>, or -1.</summary>
    public long Begin(long frame, out long ns)
    {
        ns = 0;
        int slot = (int)(frame % Ring);
        long done = -1;
        if (_queries[slot] == 0) return -1;
        if (_frameOf[slot] >= 0)
        {
            ulong result;
            _queryU64(_queries[slot], GL_QUERY_RESULT, &result);
            ns = (long)result;
            done = _frameOf[slot];
        }
        _beginQuery(GL_TIME_ELAPSED, _queries[slot]);
        _frameOf[slot] = frame;
        return done;
    }

    public void End()
    {
        if (_queries[0] != 0) _endQuery(GL_TIME_ELAPSED);
    }

    /// <summary>The GPU time of a frame still in the ring, waiting for it; -1 when the slot holds another frame.</summary>
    public long Drain(long frame)
    {
        int slot = (int)(frame % Ring);
        if (_queries[slot] == 0 || _frameOf[slot] != frame) return -1;
        ulong result;
        _queryU64(_queries[slot], GL_QUERY_RESULT, &result);
        _frameOf[slot] = -1;
        return (long)result;
    }

    /// <summary>
    /// The default framebuffer's pixels, RGBA8, top row first, into
    /// <paramref name="rgba"/> (width × height × 4): what the window shows once
    /// swapped. Called after the frame is drawn and before the swap.
    /// </summary>
    public void ReadBack(GlTarget target, Span<byte> rgba)
    {
        if (_readPixels == null) return;
        int w = target.Width, h = target.Height, row = w * 4;
        _bindFramebuffer(GL_READ_FRAMEBUFFER, target.Framebuffer);
        _pixelStorei(GL_PACK_ALIGNMENT, 4);
        fixed (byte* p = rgba) _readPixels(0, 0, w, h, GL_RGBA, GL_UNSIGNED_BYTE, p);
        // GL's rows go bottom up.
        var tmp = new byte[row];
        for (int y = 0; y < h / 2; y++)
        {
            var a = rgba.Slice(y * row, row);
            var b = rgba.Slice((h - 1 - y) * row, row);
            a.CopyTo(tmp);
            b.CopyTo(a);
            tmp.CopyTo(b);
        }
    }

    /// <summary>
    /// The unpaced mode's framebuffer: <paramref name="width"/> × <paramref name="height"/>
    /// RGBA8 colour and 24/8 depth-stencil renderbuffers, as a window's surface
    /// has them (GLES 3.0 has both formats). Its name, and the renderbuffers'
    /// in <paramref name="names"/> (framebuffer, colour, depth-stencil), for
    /// <see cref="DeleteFramebuffer"/>; 0 when GL cannot make it complete.
    /// </summary>
    public uint MakeFramebuffer(int width, int height, Span<uint> names)
    {
        uint framebuffer, color, stencil;
        _genFramebuffers(1, &framebuffer);
        _genRenderbuffers(1, &color);
        _genRenderbuffers(1, &stencil);
        _bindRenderbuffer(GL_RENDERBUFFER, color);
        _renderbufferStorage(GL_RENDERBUFFER, GlFunctions.GL_RGBA8, width, height);
        _bindRenderbuffer(GL_RENDERBUFFER, stencil);
        _renderbufferStorage(GL_RENDERBUFFER, GlFunctions.GL_DEPTH24_STENCIL8, width, height);
        _bindRenderbuffer(GL_RENDERBUFFER, 0);
        _bindFramebuffer(GL_FRAMEBUFFER, framebuffer);
        _framebufferRenderbuffer(GL_FRAMEBUFFER, GL_COLOR_ATTACHMENT0, GL_RENDERBUFFER, color);
        _framebufferRenderbuffer(GL_FRAMEBUFFER, GlFunctions.GL_DEPTH_STENCIL_ATTACHMENT, GL_RENDERBUFFER, stencil);
        bool complete = _checkFramebufferStatus(GL_FRAMEBUFFER) == GL_FRAMEBUFFER_COMPLETE;
        (names[0], names[1], names[2]) = (framebuffer, color, stencil);
        if (complete) return framebuffer;
        DeleteFramebuffer(names);
        return 0;
    }

    /// <summary>Deletes what <see cref="MakeFramebuffer"/> made; nothing for zeros.</summary>
    public void DeleteFramebuffer(Span<uint> names)
    {
        if (_deleteFramebuffers == null) return;
        uint framebuffer = names[0], color = names[1], stencil = names[2];
        if (framebuffer != 0) _deleteFramebuffers(1, &framebuffer);
        if (color != 0) _deleteRenderbuffers(1, &color);
        if (stencil != 0) _deleteRenderbuffers(1, &stencil);
        names.Clear();
    }

    /// <summary>GL's names for the GPU and its driver (GL_RENDERER, GL_VERSION): which GPU the numbers are of.</summary>
    public string RendererName()
    {
        if (_getString == null) return "";
        byte* renderer = _getString(GL_RENDERER), version = _getString(GlFunctions.GL_VERSION);
        return $"{System.Runtime.InteropServices.Marshal.PtrToStringUTF8((nint)renderer)}, {System.Runtime.InteropServices.Marshal.PtrToStringUTF8((nint)version)}";
    }

    public void Dispose()
    {
        fixed (uint* q = _queries)
            if (q[0] != 0 && _deleteQueries != null) _deleteQueries(Ring, q);
        for (int i = 0; i < Ring; i++) _queries[i] = 0;
    }
}

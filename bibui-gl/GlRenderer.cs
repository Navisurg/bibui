using System.Numerics;
using System.Text;
using Bibui.Core.Draw;
using Bibui.Stdlib;
using static Bibui.Gl.GlFunctions;

namespace Bibui.Gl;

/// <summary>
/// Draws a <see cref="DrawList"/> with OpenGL ES 3.0 itself, into a window's
/// GL framebuffer (<see cref="GlTarget"/>): one broad rect program for shapes,
/// textures and glyphs, a few instanced draws a frame (#144).
///
/// <para><b>Two steps</b> (#164). The draw list becomes the frame's GPU work
/// as data, a <see cref="GpuFrame"/>: instances, batches, the frame table,
/// uploads and layers, made with no GL call (<see cref="GpuFrame.Build"/>).
/// Then a thin submit carries out its commands with GL: the only part written
/// again for another graphics API, with the shaders. What the frame draws,
/// and text from the text layer's glyph nodes through the atlas, is
/// <see cref="GpuFrame"/>'s.</para>
///
/// <para><b>Colour: linear light for text only</b> (#144;
/// #164). The framebuffer stores sRGB values, and everything blends
/// in them, as browsers and Skia blend: alpha, fades, gradients (interpolated
/// in sRGB values) and opacity layers. Text alone gets linear-light
/// blending, through a coverage correction from its colour in the text
/// shader (<see cref="GlShaders"/>). No sRGB framebuffer, surface or
/// texture is used.</para>
///
/// <para><b>Which GL.</b> Whatever context is current, through the target's
/// loader: OpenGL ES 3.0 or desktop GL 3.3 core. GL is asked once which it is
/// (<see cref="GlFunctions.Es"/>), and the shaders' version line follows.</para>
///
/// <para><b>Who owns what</b>. Every GL object is the submit's,
/// made in one place and deleted in <see cref="Dispose"/>: the two rect
/// programs and the blur program, three vertex arrays, two instance buffers
/// (given the frame's instances whole each frame), two samplers, the frame
/// table's uniform buffer, the ramp texture, the atlas page and the big-glyph
/// texture (grown, never shrunk), the pooled targets of the frame's layers
/// (deleted after 120 frames unused), the app's textures (the app's to
/// release), and the path pass's (<see cref="GlPaths"/>: its program, vertex
/// buffer, multisampled target, page and transient texture). The frame's data is the
/// <see cref="GpuFrame"/>'s arenas. A steady frame allocates nothing managed.
/// On the thread where the GL context is current, one frame at a time;
/// dispose it before the context goes.</para>
///
/// <para>The zero target (no loader) makes a renderer that draws nothing and
/// makes no texture (rule A8).</para>
/// </summary>
public sealed unsafe partial class GlRenderer : IDisposable
{
    /// <summary>
    /// A renderer on <paramref name="target"/>, whose context must be current on
    /// this thread. Its programs are compiled here: a context that cannot run
    /// them is found at this entry, which throws saying why (rule C6).
    /// </summary>
    public GlRenderer(GlTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        _target = target;
        if (target.GetProcAddress == 0) return;
        _gl = GlFunctions.FromTarget(target);
        Make();
    }

    private readonly GlTarget _target;
    private readonly GlFunctions _gl;
    private int _maxTextureSize;

    // The frame's GPU work, rebuilt each frame; its atlas is kept between frames. The tests read both.
    internal readonly GpuFrame _frame = new();
    internal GpuAtlas _atlas => _frame.Atlas;

    // The app's textures: their GL names and what they were made as.
    private readonly TextureTable<GpuTexture> _textures = new();

    // The path pass's GL objects: covers carried out for the frame's CoverPaths commands.
    internal readonly GlPaths _paths = new();

    // ── GL objects: made by Make, deleted by Dispose ─────────────────────────

    // The rect program's three compiles, by what a batch draws:
    // shapes, glyphs of the coverage page, glyphs of the colour page.
    private readonly uint[] _programs = new uint[3];
    private readonly int[] _views = new int[3];     // u_view in each
    private uint _shapeArray, _glyphArray;          // vertex arrays: the instance attributes
    private uint _shapeBuffer, _glyphBuffer;        // the instance streams: given the frame's instances whole
    private uint _linear, _nearest;                 // samplers
    private uint _tableBuffer;                      // the frame table's uniform buffer: orphaned and written at each table upload
    private uint _unpackBuffer;                     // the frame's Bytes, given whole at its first texture upload: what atlas and big-glyph uploads read
    private uint _rampTexture;
    private int _rampRows;
    private PageTexture _coverage = new() { Index = 0 }, _color = new() { Index = 1 };   // by atlas page (GpuAtlasPage.Index)

    // An atlas page's GL textures: the page, and the one glyphs of its format
    // too large for a cell are drawn from. Both grow, never shrink; deleted by Dispose.
    private struct PageTexture
    {
        public int Index;               // GpuAtlasPage.Index: 0 coverage (R8), 1 colour (RGBA8, premultiplied)
        public uint Page, Big;
        public int Side, BigWidth, BigHeight;

        public readonly uint Format() => Index == 0 ? GL_R8 : GL_RGBA8;
        public readonly uint Layout() => Index == 0 ? GL_RED : GL_RGBA;
    }

    private ref PageTexture PageTextureOf(int page) => ref page == 0 ? ref _coverage : ref _color;

    // The pooled targets: class nodes linked by reference (C4, M5), each on one
    // list: in use this frame, pooled (least recently used first), or dead (a
    // node with no GL objects, to reuse).
    private RenderTarget? _usedFirst, _usedLast, _pooledFirst, _pooledLast, _dead;
    private RenderTarget?[] _frameTargets = [];     // the pooled target of each of the frame's GpuTargets: grown by doubling, never shrunk
    private RenderTarget?[] _layerTargets = [];     // the pooled target of each of the frame's layers: the same

    // The submit's state within a frame.
    private ulong _frameIndex;
    private Vector4 _view;                          // the target's device rect, for u_view
    private uint _viewGen;                          // counted up when the target drawn into changes
    private readonly uint[] _viewGens = new uint[3];   // the view each program was last given
    private int _targetHeight;                      // the target's height, for a scissor's or a copy's bottom-up y
    private uint _targetFramebuffer;                // the target's framebuffer, bound again after a cover binds its own
    private bool _targetLost;                       // a cover bound another framebuffer since the target was bound

    // Counted for the tests and the benchmark.
    internal long Draws, LastFrameDraws;
    internal long Flushes => _frame.Flushes;

    private const ulong KeepTargetFrames = 120;

    // ── Making the GL objects ────────────────────────────────────────────────

    private void Make()
    {
        int max;
        _gl.glGetIntegerv(GL_MAX_TEXTURE_SIZE, &max);
        _maxTextureSize = max;
        _frame.RampRows = max;
        _frame.MaxTextureSize = max;
        _gl.glGetIntegerv(GL_MAX_UNIFORM_BLOCK_SIZE, &max);
        // As many rows as the context's uniform blocks hold (GLES 3.0 promises 16 KiB: 1,024), at most 4,096.
        _frame.TableRows = Math.Clamp(max / 16, 1024, 4096);
        // The one difference between GLES 3.0 and desktop GL 3.3 the source sees: its version line, from what GL answered (rule S1).
        string version = GlShaders.VersionFor(_gl.Es) + $"#define TABLE_ROWS {_frame.TableRows}\n";
        _programs[0] = Program(version + GlShaders.Common, out _views[0]);
        _programs[1] = Program(version + "#define GLYPH_STREAM\n" + GlShaders.Common, out _views[1]);
        _programs[2] = Program(version + "#define GLYPH_STREAM\n#define COLOR_PAGE\n" + GlShaders.Common, out _views[2]);
        string line = GlShaders.VersionFor(_gl.Es);
        GlPaths.Make(_paths, _gl, Linked(line + GlPaths.VertexSource, line + GlPaths.FragmentSource));
        MakeBlur(version);

        uint a;
        _gl.glGenBuffers(1, &a);
        _tableBuffer = a;
        _gl.glGenBuffers(1, &a);
        _unpackBuffer = a;
        _gl.glGenVertexArrays(1, &a);
        _shapeArray = a;
        _gl.glGenVertexArrays(1, &a);
        _glyphArray = a;
        _shapeBuffer = Stream(_shapeArray, 6);
        _glyphBuffer = Stream(_glyphArray, 5);
        _gl.glBindVertexArray(0);

        _gl.glGenSamplers(1, &a);
        _linear = a;
        _gl.glGenSamplers(1, &a);
        _nearest = a;
        foreach (var (sampler, filter) in ((uint, uint)[])[(_linear, GL_LINEAR), (_nearest, GL_NEAREST)])
        {
            _gl.glSamplerParameteri(sampler, GL_TEXTURE_MIN_FILTER, (int)filter);
            _gl.glSamplerParameteri(sampler, GL_TEXTURE_MAG_FILTER, (int)filter);
            _gl.glSamplerParameteri(sampler, GL_TEXTURE_WRAP_S, (int)GL_CLAMP_TO_EDGE);
            _gl.glSamplerParameteri(sampler, GL_TEXTURE_WRAP_T, (int)GL_CLAMP_TO_EDGE);
        }
        _rampTexture = Remake(0, GL_RGBA8, 256, _rampRows = 1, GL_RGBA, GL_UNSIGNED_BYTE, GL_LINEAR);
    }

    // A program of the rect source, its samplers on their units: 0 the glyph
    // page, 2 the ramps, 3 to 10 a batch's texture slots; the frame table on
    // uniform buffer binding 0.
    private uint Program(string source, out int view)
    {
        uint p = Linked(source + GlShaders.Vertex, source + GlShaders.Fragment);
        _gl.glUseProgram(p);
        _gl.glUniform1i(Uniform(p, "u_atlas\0"u8), 0);
        fixed (byte* block = "FrameTable\0"u8)
        {
            uint index = _gl.glGetUniformBlockIndex(p, block);
            if (index != GL_INVALID_INDEX) _gl.glUniformBlockBinding(p, index, 0);
        }
        _gl.glUniform1i(Uniform(p, "u_ramp\0"u8), 2);
        Span<byte> name = stackalloc byte[8];
        for (int i = 0; i < GpuBatch.MaxSlots; i++)
        {
            "u_tex"u8.CopyTo(name);
            name[5] = (byte)('0' + i);
            name[6] = 0;
            _gl.glUniform1i(Uniform(p, name), 3 + i);
        }
        view = Uniform(p, "u_view\0"u8);
        _gl.glUseProgram(0);
        return p;
    }

    // A program of the two stages' sources, its shaders deleted once linked: a
    // context that cannot compile or link it is found here, at the entry (C6).
    private uint Linked(string vertex, string fragment)
    {
        uint vs = Shader(GL_VERTEX_SHADER, vertex);
        uint fs = Shader(GL_FRAGMENT_SHADER, fragment);
        uint p = _gl.glCreateProgram();
        _gl.glAttachShader(p, vs);
        _gl.glAttachShader(p, fs);
        _gl.glLinkProgram(p);
        _gl.glDeleteShader(vs);
        _gl.glDeleteShader(fs);
        int ok;
        _gl.glGetProgramiv(p, GL_LINK_STATUS, &ok);
        if (ok == 0)
        {
            string log = Log(p, program: true);
            _gl.glDeleteProgram(p);
            throw new InvalidOperationException($"The GL renderer's program did not link: {log}");
        }
        return p;
    }

    private int Uniform(uint program, ReadOnlySpan<byte> name)
    {
        fixed (byte* n = name) return _gl.glGetUniformLocation(program, n);
    }

    private uint Shader(uint kind, string source)
    {
        uint s = _gl.glCreateShader(kind);
        byte[] utf8 = Encoding.UTF8.GetBytes(source);
        fixed (byte* p = utf8)
        {
            byte* text = p;
            int length = utf8.Length;
            _gl.glShaderSource(s, 1, &text, &length);
        }
        _gl.glCompileShader(s);
        int ok;
        _gl.glGetShaderiv(s, GL_COMPILE_STATUS, &ok);
        if (ok != 0) return s;
        string log = Log(s, program: false);
        _gl.glDeleteShader(s);
        throw new InvalidOperationException($"The GL renderer's {(kind == GL_VERTEX_SHADER ? "vertex" : "fragment")} shader did not compile: {log}");
    }

    private string Log(uint o, bool program)
    {
        var log = new byte[4096];
        int length;
        fixed (byte* p = log)
        {
            if (program) _gl.glGetProgramInfoLog(o, log.Length, &length, p);
            else _gl.glGetShaderInfoLog(o, log.Length, &length, p);
        }
        return Encoding.UTF8.GetString(log, 0, Math.Clamp(length, 0, log.Length));
    }

    // An instance buffer on its vertex array, every attribute instanced.
    private uint Stream(uint array, int attributes)
    {
        uint buffer;
        _gl.glGenBuffers(1, &buffer);
        _gl.glBindVertexArray(array);
        _gl.glBindBuffer(GL_ARRAY_BUFFER, buffer);
        for (uint i = 0; i < attributes; i++)
        {
            _gl.glEnableVertexAttribArray(i);
            _gl.glVertexAttribDivisor(i, 1);
        }
        return buffer;
    }

    // ── Drawing ──────────────────────────────────────────────────────────────

    /// <summary>
    /// Draws <paramref name="list"/> into the target's framebuffer at its size
    /// now, for the swap that follows. Nothing with the zero target or a target
    /// of no size.
    /// </summary>
    public void Draw(DrawList list)
    {
        ArgumentNullException.ThrowIfNull(list);
        if (!GlFunctions.Loaded(_gl) || _target.Width <= 0 || _target.Height <= 0) return;
        GpuFrame.Build(_frame, list, _target.Width, _target.Height, _textures);
        Submit(_frame);
    }

    // ── The submit: the frame's commands, carried out with GL ────────────────

    private void Submit(GpuFrame f)
    {
        _frameIndex++;
        long drawsAtStart = Draws;

        // ---- every target of the frame gets a pooled one, all known up front; each layer is in its target's ----
        var targets = GpuFrame.All<GpuTarget>(f.Targets);
        var layers = GpuFrame.All<GpuLayer>(f.Layers);
        if (_frameTargets.Length < targets.Length) Array.Resize(ref _frameTargets, Math.Max(targets.Length, _frameTargets.Length * 2));
        if (_layerTargets.Length < layers.Length) Array.Resize(ref _layerTargets, Math.Max(layers.Length, _layerTargets.Length * 2));
        for (int i = 0; i < targets.Length; i++) _frameTargets[i] = TakeTarget(targets[i].Width, targets[i].Height);
        for (int i = 0; i < layers.Length; i++) _layerTargets[i] = _frameTargets[layers[i].Target];

        // ---- the state every draw assumes ------------------------------------
        _gl.glDisable(GL_DEPTH_TEST);
        _gl.glDisable(GL_STENCIL_TEST);
        _gl.glDisable(GL_SCISSOR_TEST);
        _gl.glDisable(GL_CULL_FACE);
        _gl.glEnable(GL_BLEND);
        _gl.glBlendFunc(GL_ONE, GL_ONE_MINUS_SRC_ALPHA);

        // ---- the instances, whole: the buffers are orphaned, the GPU keeps what it still reads ----
        StreamData(_shapeBuffer, f.Shapes);
        StreamData(_glyphBuffer, f.Glyphs);

        // ---- the commands, in order --------------------------------------------
        var batches = GpuFrame.All<GpuBatch>(f.Batches);
        bool unpacked = false;      // the frame's Bytes are in the unpack buffer
        foreach (ref readonly var c in GpuFrame.All<GpuCommand>(f.Commands))
        {
            switch (c.Kind)
            {
                case GpuCommandKind.Target:
                {
                    _targetFramebuffer = c.Layer == 0 ? _target.Framebuffer : _layerTargets[c.Layer - 1]!.Framebuffer;
                    _gl.glBindFramebuffer(GL_FRAMEBUFFER, _targetFramebuffer);
                    _gl.glViewport(0, 0, c.W, c.H);
                    _view = new Vector4(c.X, c.Y, c.W, c.H);
                    _viewGen++;
                    _targetHeight = c.H;
                    _targetLost = false;
                    break;
                }
                case GpuCommandKind.Clear:
                {
                    if (_targetLost) BindTarget();
                    // Premultiplied, in sRGB values, as the framebuffer stores colour.
                    float a = c.Color.A / 255f;
                    _gl.glClearColor(c.Color.R / 255f * a, c.Color.G / 255f * a, c.Color.B / 255f * a, a);
                    if (c.W > 0)
                    {
                        _gl.glEnable(GL_SCISSOR_TEST);
                        _gl.glScissor(c.X, _targetHeight - (c.Y + c.H), c.W, c.H);
                    }
                    _gl.glClear(GL_COLOR_BUFFER_BIT | (c.Stencil ? GL_STENCIL_BUFFER_BIT : 0));
                    if (c.W > 0) _gl.glDisable(GL_SCISSOR_TEST);
                    break;
                }
                case GpuCommandKind.UploadAtlas:
                {
                    ref var t = ref PageTextureOf(c.Page);
                    var page = c.Page == 0 ? f.Atlas.Coverage : f.Atlas.Color;
                    if (t.Side != page.Side)
                    {
                        t.Page = Remake(t.Page, t.Format(), page.Side, page.Side, t.Layout(), GL_UNSIGNED_BYTE, GL_NEAREST);
                        t.Side = page.Side;
                    }
                    Unpack(f, ref unpacked);
                    UnpackImage(t.Page, t.Layout(), c.X, c.Y, c.W, c.H, c.Stride, c.Start);
                    break;
                }
                case GpuCommandKind.UploadBig:
                {
                    ref var t = ref PageTextureOf(c.Page);
                    if (c.W > t.BigWidth || c.H > t.BigHeight || t.Big == 0)
                    {
                        (t.BigWidth, t.BigHeight) = (Math.Max(t.BigWidth, (int)BitOperations.RoundUpToPowerOf2((uint)c.W)), Math.Max(t.BigHeight, (int)BitOperations.RoundUpToPowerOf2((uint)c.H)));
                        t.Big = Remake(t.Big, t.Format(), t.BigWidth, t.BigHeight, t.Layout(), GL_UNSIGNED_BYTE, GL_NEAREST);
                    }
                    Unpack(f, ref unpacked);
                    UnpackImage(t.Big, t.Layout(), 0, 0, c.W, c.H, c.Stride, c.Start);
                    break;
                }
                case GpuCommandKind.UploadTable:
                {
                    // Orphaned at the block's size: batches drawn before keep the storage they were drawn with.
                    _gl.glBindBuffer(GL_UNIFORM_BUFFER, _tableBuffer);
                    _gl.glBufferData(GL_UNIFORM_BUFFER, f.TableRows * 16, null, GL_STREAM_DRAW);
                    fixed (Vector4* p = GpuFrame.All<Vector4>(f.Table).Slice(c.Start, c.Count))
                        _gl.glBufferSubData(GL_UNIFORM_BUFFER, 0, c.Count * 16, p);
                    break;
                }
                case GpuCommandKind.UploadRamp:
                {
                    int first = c.First, end = c.First + c.Count;
                    if (end > _rampRows)
                    {
                        // Grown: the run's rows so far go into the new texture too.
                        _rampRows = (int)BitOperations.RoundUpToPowerOf2((uint)end);
                        _rampTexture = Remake(_rampTexture, GL_RGBA8, 256, _rampRows, GL_RGBA, GL_UNSIGNED_BYTE, GL_LINEAR);
                        first = 0;
                    }
                    var rows = GpuFrame.All<uint>(f.Ramp).Slice((c.Start + first) * 256, (end - first) * 256);
                    SubImage(_rampTexture, 0, first, 256, end - first, 256 * 4, GL_RGBA, System.Runtime.InteropServices.MemoryMarshal.AsBytes(rows));
                    break;
                }
                case GpuCommandKind.Draw:
                    if (_targetLost) BindTarget();
                    DrawBatches(batches.Slice(c.First, c.Count));
                    break;
                case GpuCommandKind.GrowPathVertices:
                    GlPaths.Grow(_paths, _gl, c.Count, c.First);
                    break;
                case GpuCommandKind.UploadPathVertices:
                {
                    var bytes = f.Bytes.Span(f.Bytes.BytesSince(0)).Slice(c.Start, c.Count * sizeof(Vector2));
                    GlPaths.Upload(_paths, _gl, c.First, System.Runtime.InteropServices.MemoryMarshal.Cast<byte, Vector2>(bytes));
                    break;
                }
                case GpuCommandKind.CoverPaths:
                {
                    foreach (ref readonly var cover in GpuFrame.All<GpuCover>(f.Covers).Slice(c.First, c.Count)) GlPaths.Cover(_paths, _gl, cover);
                    _targetLost = true;
                    break;
                }
                case GpuCommandKind.Blend:
                    Blend(c.Blend);
                    break;
                case GpuCommandKind.Copy:
                    Copy(c, layers);
                    break;
                case GpuCommandKind.Blur:
                    BlurPass(c);
                    break;
            }
        }

        // ---- the frame's targets go back to the pool; those unused for a while are deleted ----
        LastFrameDraws = Draws - drawsAtStart;
        _gl.glBlendFunc(GL_ONE, GL_ONE_MINUS_SRC_ALPHA);
        Array.Clear(_frameTargets, 0, targets.Length);
        Array.Clear(_layerTargets, 0, layers.Length);
        while (_usedFirst is { } used)
        {
            Dll.Remove(ref _usedFirst, ref _usedLast, used);
            used.LastFrame = _frameIndex;
            Dll.PushBack(ref _pooledFirst, ref _pooledLast, used);
        }
        while (_pooledFirst is { } old && _frameIndex - old.LastFrame > KeepTargetFrames)
        {
            Dll.Remove(ref _pooledFirst, ref _pooledLast, old);
            DeleteTarget(old);
            Sll.Push(ref _dead, old);
        }
    }

    // The target drawn into, bound again with its viewport after a cover bound its own.
    private void BindTarget()
    {
        _gl.glBindFramebuffer(GL_FRAMEBUFFER, _targetFramebuffer);
        _gl.glViewport(0, 0, (int)_view.Z, (int)_view.W);
        _targetLost = false;
    }

    // A buffer given an arena's bytes whole, orphaning what it held.
    private void StreamData(uint buffer, Arena data)
    {
        var bytes = data.Span(data.BytesSince(0));
        if (bytes.IsEmpty) return;
        _gl.glBindBuffer(GL_ARRAY_BUFFER, buffer);
        fixed (byte* p = bytes) _gl.glBufferData(GL_ARRAY_BUFFER, bytes.Length, p, GL_STREAM_DRAW);
    }

    // The frame's Bytes into the unpack buffer, once a frame, at its first
    // texture upload: every upload of the frame then copies from the GPU's
    // buffer, with one copy of the bytes into GL instead of one a call.
    private void Unpack(GpuFrame f, ref bool unpacked)
    {
        if (unpacked) return;
        unpacked = true;
        var bytes = f.Bytes.Span(f.Bytes.BytesSince(0));
        _gl.glBindBuffer(GL_PIXEL_UNPACK_BUFFER, _unpackBuffer);
        fixed (byte* p = bytes) _gl.glBufferData(GL_PIXEL_UNPACK_BUFFER, bytes.Length, p, GL_STREAM_DRAW);
        _gl.glBindBuffer(GL_PIXEL_UNPACK_BUFFER, 0);
    }

    // A rect of an R8 (layout GL_RED) or RGBA8 (GL_RGBA) texture from the
    // unpack buffer, from byte offset, rows stride bytes apart. The buffer is
    // bound only for the call: bound, every texture upload reads it, the
    // app's and the ramps' among them.
    private void UnpackImage(uint texture, uint layout, int x, int y, int w, int h, int stride, int offset)
    {
        _gl.glBindBuffer(GL_PIXEL_UNPACK_BUFFER, _unpackBuffer);
        _gl.glBindTexture(GL_TEXTURE_2D, texture);
        _gl.glPixelStorei(GL_UNPACK_ALIGNMENT, 1);
        _gl.glPixelStorei(GL_UNPACK_ROW_LENGTH, layout == GL_RGBA ? stride / 4 : stride);
        _gl.glTexSubImage2D(GL_TEXTURE_2D, 0, x, y, w, h, layout, GL_UNSIGNED_BYTE, (void*)offset);
        _gl.glPixelStorei(GL_UNPACK_ROW_LENGTH, 0);
        _gl.glPixelStorei(GL_UNPACK_ALIGNMENT, 4);
        _gl.glBindBuffer(GL_PIXEL_UNPACK_BUFFER, 0);
    }

    // A rect of a texture from bytes, rows stride apart.
    private void SubImage(uint texture, int x, int y, int w, int h, int stride, uint layout, ReadOnlySpan<byte> pixels)
    {
        int bytesPerPixel = layout == GL_RGBA ? 4 : 1;
        _gl.glBindTexture(GL_TEXTURE_2D, texture);
        _gl.glPixelStorei(GL_UNPACK_ALIGNMENT, 1);
        _gl.glPixelStorei(GL_UNPACK_ROW_LENGTH, stride / bytesPerPixel);
        fixed (byte* p = pixels) _gl.glTexSubImage2D(GL_TEXTURE_2D, 0, x, y, w, h, layout, GL_UNSIGNED_BYTE, p);
        _gl.glPixelStorei(GL_UNPACK_ROW_LENGTH, 0);
        _gl.glPixelStorei(GL_UNPACK_ALIGNMENT, 4);
    }

    // One instanced draw a batch, after binding the table and the ramps; a
    // glyph batch binds the atlas page it samples.
    private void DrawBatches(ReadOnlySpan<GpuBatch> batches)
    {
        _gl.glActiveTexture(GL_TEXTURE0);
        _gl.glBindTexture(GL_TEXTURE_2D, _coverage.Page);
        _gl.glBindSampler(0, _nearest);
        int bound = 0;      // the page on unit 0
        _gl.glBindBufferBase(GL_UNIFORM_BUFFER, 0, _tableBuffer);
        _gl.glActiveTexture(GL_TEXTURE0 + 2);
        _gl.glBindTexture(GL_TEXTURE_2D, _rampTexture);
        _gl.glBindSampler(2, _linear);

        int program = -1;
        foreach (ref readonly var b in batches)
        {
            // Shapes; glyphs of the coverage page; glyphs of the colour page.
            int p = b.Stream == 0 ? 0 : 1 + b.Page;
            if (p != program)
            {
                program = p;
                _gl.glUseProgram(_programs[p]);
                if (_viewGens[p] != _viewGen)
                {
                    _gl.glUniform4f(_views[p], _view.X, _view.Y, _view.Z, _view.W);
                    _viewGens[p] = _viewGen;
                }
            }
            if (b.Stream == 1 && b.Page != bound)
            {
                bound = b.Page;
                _gl.glActiveTexture(GL_TEXTURE0);
                _gl.glBindTexture(GL_TEXTURE_2D, PageTextureOf(b.Page).Page);
            }
            for (int i = 0; i < b.SlotCount; i++)
            {
                uint slot = b.Slots[i];
                _gl.glActiveTexture(GL_TEXTURE0 + 3 + (uint)i);
                _gl.glBindTexture(GL_TEXTURE_2D, TextureOf(slot));
                _gl.glBindSampler(3 + (uint)i, (slot & GpuTexture.NearestBit) != 0 ? _nearest : _linear);
            }
            if (b.Stream == 0) ShapePointers(b.First * sizeof(ShapeInstance));
            else GlyphPointers(b.First * sizeof(GlyphInstance));
            _gl.glDrawArraysInstanced(GL_TRIANGLE_STRIP, 0, 4, b.Count);
            Draws++;
        }
    }

    // The GL texture a batch's slot names: an app texture's name, a layer's target's, or the big-glyph texture.
    private uint TextureOf(uint slot)
    {
        uint value = slot & ~GpuTexture.NearestBit;
        return (value & GpuTexture.RefKinds) switch
        {
            GpuTexture.RefLayer => _layerTargets[(int)(value & ~GpuTexture.RefKinds)]!.Texture,
            GpuTexture.RefBig => PageTextureOf((int)(value & ~GpuTexture.RefKinds)).Big,
            GpuTexture.RefPath => (value & ~GpuTexture.RefKinds) == 0 ? _paths.Page : _paths.Transient,
            _ => value,
        };
    }

    // The instance attributes at a batch's first byte: GLES 3.0 has no base
    // instance, so each batch points them where it starts.
    private void ShapePointers(int at)
    {
        _gl.glBindVertexArray(_shapeArray);
        _gl.glBindBuffer(GL_ARRAY_BUFFER, _shapeBuffer);
        int stride = sizeof(ShapeInstance);
        _gl.glVertexAttribPointer(0, 4, GL_FLOAT, 0, stride, (void*)at);
        _gl.glVertexAttribPointer(1, 4, GL_HALF_FLOAT, 0, stride, (void*)(at + 16));
        _gl.glVertexAttribPointer(2, 4, GL_UNSIGNED_BYTE, 1, stride, (void*)(at + 24));
        _gl.glVertexAttribIPointer(3, 4, GL_UNSIGNED_SHORT, stride, (void*)(at + 28));
        _gl.glVertexAttribIPointer(4, 4, GL_UNSIGNED_SHORT, stride, (void*)(at + 36));
        _gl.glVertexAttribIPointer(5, 1, GL_UNSIGNED_INT, stride, (void*)(at + 44));
    }

    private void GlyphPointers(int at)
    {
        _gl.glBindVertexArray(_glyphArray);
        _gl.glBindBuffer(GL_ARRAY_BUFFER, _glyphBuffer);
        int stride = sizeof(GlyphInstance);
        _gl.glVertexAttribIPointer(0, 2, GL_SHORT, stride, (void*)at);
        _gl.glVertexAttribIPointer(1, 2, GL_UNSIGNED_SHORT, stride, (void*)(at + 4));
        _gl.glVertexAttribIPointer(2, 2, GL_UNSIGNED_BYTE, stride, (void*)(at + 8));
        _gl.glVertexAttribIPointer(3, 2, GL_UNSIGNED_SHORT, stride, (void*)(at + 10));
        _gl.glVertexAttribIPointer(4, 2, GL_UNSIGNED_BYTE, stride, (void*)(at + 14));
    }

    // A texture of the size, its old one deleted: the frame's textures grow by this, never shrink.
    private uint Remake(uint old, uint internalFormat, int width, int height, uint format, uint type, uint filter)
    {
        if (old != 0) _gl.glDeleteTextures(1, &old);
        uint texture;
        _gl.glGenTextures(1, &texture);
        _gl.glBindTexture(GL_TEXTURE_2D, texture);
        _gl.glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, (int)filter);
        _gl.glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MAG_FILTER, (int)filter);
        _gl.glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_S, (int)GL_CLAMP_TO_EDGE);
        _gl.glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_T, (int)GL_CLAMP_TO_EDGE);
        _gl.glTexImage2D(GL_TEXTURE_2D, 0, (int)internalFormat, width, height, 0, format, type, null);
        return texture;
    }

    // ── Pooled targets ───────────────────────────────────────────────────────

    // A pooled target of width × height (the frame's GpuTarget sizes, powers of two from 64), in use until the frame ends.
    private RenderTarget TakeTarget(int width, int height)
    {
        int w = (int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(width, 64));
        int h = (int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(height, 64));
        for (var t = _pooledFirst; t is not null; t = t.Next)
        {
            if (t.Width != w || t.Height != h) continue;
            Dll.Remove(ref _pooledFirst, ref _pooledLast, t);
            Dll.PushBack(ref _usedFirst, ref _usedLast, t);
            return t;
        }
        // A dead node, or else a new one: more targets live at once than ever before.
        var target = Sll.Pop(ref _dead) ?? new RenderTarget();
        (target.Width, target.Height, target.LastFrame) = (w, h, 0);
        uint texture, framebuffer;
        _gl.glGenTextures(1, &texture);
        _gl.glBindTexture(GL_TEXTURE_2D, texture);
        _gl.glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, (int)GL_NEAREST);
        _gl.glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MAG_FILTER, (int)GL_NEAREST);
        _gl.glTexImage2D(GL_TEXTURE_2D, 0, (int)GL_RGBA8, w, h, 0, GL_RGBA, GL_UNSIGNED_BYTE, null);
        _gl.glGenFramebuffers(1, &framebuffer);
        _gl.glBindFramebuffer(GL_FRAMEBUFFER, framebuffer);
        _gl.glFramebufferTexture2D(GL_FRAMEBUFFER, GL_COLOR_ATTACHMENT0, GL_TEXTURE_2D, texture, 0);
        (target.Texture, target.Framebuffer) = (texture, framebuffer);
        Dll.PushBack(ref _usedFirst, ref _usedLast, target);
        return target;
    }

    // The target's GL objects deleted; the node stays, to be reused.
    private void DeleteTarget(RenderTarget target)
    {
        uint texture = target.Texture, framebuffer = target.Framebuffer;
        if (framebuffer != 0) _gl.glDeleteFramebuffers(1, &framebuffer);
        if (texture != 0) _gl.glDeleteTextures(1, &texture);
        (target.Texture, target.Framebuffer, target.Width, target.Height) = (0, 0, 0, 0);
    }

    // ── Textures ─────────────────────────────────────────────────────────────

    /// <summary>
    /// A <paramref name="width"/> × <paramref name="height"/> texture of
    /// <paramref name="format"/>, from <paramref name="pixels"/> (rows
    /// <paramref name="rowBytes"/> apart, or packed tight when 0; RGBA8 and
    /// BGRA8 are straight alpha). Empty pixels make a Stream texture of zeros.
    /// The caller owns it: <see cref="ReleaseTexture"/> frees it. A texture
    /// larger than the context's <c>GL_MAX_TEXTURE_SIZE</c>, or any texture on
    /// the zero target, is refused: <see cref="TextureHandle.None"/>, which
    /// draws nothing.
    /// </summary>
    public TextureHandle CreateTexture(TextureFormat format, TextureKind kind, int width, int height,
        ReadOnlySpan<byte> pixels, int rowBytes = 0)
    {
        bool blank = pixels.IsEmpty && kind == TextureKind.Stream;
        if (blank && (width <= 0 || height <= 0)) throw new ArgumentException($"A texture is at least 1×1, not {width}×{height}.");
        int stride = blank ? 0 : TexturePixels.RowBytes(format, width, height, pixels, rowBytes);
        if (!GlFunctions.Loaded(_gl) || width > _maxTextureSize || height > _maxTextureSize) return TextureHandle.None;
        uint name;
        _gl.glGenTextures(1, &name);
        _gl.glBindTexture(GL_TEXTURE_2D, name);
        _gl.glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, (int)GL_LINEAR);
        _gl.glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MAG_FILTER, (int)GL_LINEAR);
        var (internalFormat, layout) = FormatsOf(format);
        _gl.glTexImage2D(GL_TEXTURE_2D, 0, (int)internalFormat, width, height, 0, layout, GL_UNSIGNED_BYTE, null);
        var texture = new GpuTexture { Name = name, Format = format, Kind = kind, Width = width, Height = height };
        if (!blank) Upload(texture, pixels, stride);
        return _textures.Add(texture);
    }

    /// <summary>
    /// Overwrites a Stream texture's pixels, the whole texture, at the size and
    /// format it was made with. A Static texture does not change: its update is
    /// ignored. So is a released handle.
    /// </summary>
    public void UpdateTexture(TextureHandle texture, ReadOnlySpan<byte> pixels, int rowBytes = 0)
    {
        if (_textures.Get(texture) is not { Kind: TextureKind.Stream } t) return;
        Upload(t, pixels, TexturePixels.RowBytes(t.Format, t.Width, t.Height, pixels, rowBytes));
        _textures.Touch(texture);
    }

    /// <summary>Frees <paramref name="texture"/>; drawing it afterwards draws nothing.</summary>
    public void ReleaseTexture(TextureHandle texture)
    {
        if (_textures.Remove(texture) is not { } t) return;
        // Between frames only: a frame is built and submitted within one Draw.
        uint name = t.Name;
        _gl.glDeleteTextures(1, &name);
    }

    private void Upload(GpuTexture t, ReadOnlySpan<byte> pixels, int stride)
    {
        var (_, layout) = FormatsOf(t.Format);
        int bytesPerPixel = t.Format.BytesPerPixel();
        _gl.glBindTexture(GL_TEXTURE_2D, t.Name);
        _gl.glPixelStorei(GL_UNPACK_ALIGNMENT, 1);
        _gl.glPixelStorei(GL_UNPACK_ROW_LENGTH, stride / bytesPerPixel);
        fixed (byte* p = pixels) _gl.glTexSubImage2D(GL_TEXTURE_2D, 0, 0, 0, t.Width, t.Height, layout, GL_UNSIGNED_BYTE, p);
        _gl.glPixelStorei(GL_UNPACK_ROW_LENGTH, 0);
        _gl.glPixelStorei(GL_UNPACK_ALIGNMENT, 4);
    }

    // How a format is stored: its bytes as they are, BGRA8 as RGBA (the shader
    // reads it back in order), A8 as one red channel. Sampled raw; the shader
    // gives each format its look.
    private static (uint Internal, uint Layout) FormatsOf(TextureFormat format) => format switch
    {
        TextureFormat.R8 or TextureFormat.A8 => (GL_R8, GL_RED),
        TextureFormat.RG8 => (GL_RG8, GL_RG),
        _ => (GL_RGBA8, GL_RGBA),
    };

    /// <summary>Drops the glyph atlas: every glyph is rasterised again. Changes nothing but speed.</summary>
    internal void DropGlyphAtlas() => GpuAtlas.Drop(_frame.Atlas);

    /// <summary>Drops the path cache: every path is flattened and covered again. Changes nothing but speed.</summary>
    internal void DropPaths() => GpuPaths.DropAll(_frame.Paths);

    /// <summary>GL's error flag, read and cleared: for the tests.</summary>
    internal uint GlError() => GlFunctions.Loaded(_gl) ? _gl.glGetError() : GL_NO_ERROR;

    // ── Disposing ────────────────────────────────────────────────────────────

    /// <summary>Deletes every GL object the renderer made, the app's textures among them, and frees its memory: before the context goes.</summary>
    public void Dispose()
    {
        if (GlFunctions.Loaded(_gl))
        {
            for (var node = _textures.FirstLive; node is not null; node = node.Next)
            {
                uint name = node.Item!.Name;
                _gl.glDeleteTextures(1, &name);
            }
            for (var t = _pooledFirst; t is not null; t = t.Next) DeleteTarget(t);
            for (var t = _usedFirst; t is not null; t = t.Next) DeleteTarget(t);
            foreach (uint b in (ReadOnlySpan<uint>)[_shapeBuffer, _glyphBuffer, _tableBuffer, _unpackBuffer])
            {
                uint buffer = b;
                if (buffer != 0) _gl.glDeleteBuffers(1, &buffer);
            }
            foreach (uint t in (ReadOnlySpan<uint>)[_rampTexture, _coverage.Page, _coverage.Big, _color.Page, _color.Big])
            {
                uint texture = t;
                if (texture != 0) _gl.glDeleteTextures(1, &texture);
            }
            foreach (uint s in (ReadOnlySpan<uint>)[_linear, _nearest])
            {
                uint sampler = s;
                if (sampler != 0) _gl.glDeleteSamplers(1, &sampler);
            }
            foreach (uint a in (ReadOnlySpan<uint>)[_shapeArray, _glyphArray])
            {
                uint array = a;
                if (array != 0) _gl.glDeleteVertexArrays(1, &array);
            }
            GlPaths.Dispose(_paths, _gl);
            foreach (uint program in _programs)
                if (program != 0) _gl.glDeleteProgram(program);
            DisposeBlur();
        }
        (_shapeBuffer, _glyphBuffer, _tableBuffer, _unpackBuffer, _rampTexture) = (0, 0, 0, 0, 0);
        (_linear, _nearest, _shapeArray, _glyphArray) = (0, 0, 0, 0);
        Array.Clear(_programs);
        _rampRows = 0;
        (_coverage, _color) = (new PageTexture { Index = 0 }, new PageTexture { Index = 1 });
        (_usedFirst, _usedLast, _pooledFirst, _pooledLast, _dead) = (null, null, null, null, null);
        GpuFrame.Release(_frame);
    }
}

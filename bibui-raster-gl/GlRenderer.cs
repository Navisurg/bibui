using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Bibui.Core;
using Bibui.Core.Draw;
using Bibui.Gl;
using Bibui.Stdlib;
using Bibui.Text;
using static Bibui.Gl.GlFunctions;

namespace Bibui.Raster.Gl;

/// <summary>
/// Draws a <see cref="DrawList"/> with OpenGL ES 3.0 itself, into a window's
/// GL framebuffer (<see cref="GlTarget"/>): one broad rect program for shapes,
/// textures and glyphs, a few instanced draws a frame (#144, sections 3 to 7).
/// Text is drawn from the text layer's glyph nodes, each rasterised once into
/// this renderer's atlas and checked by generation on every use.
///
/// <para><b>What it draws</b> (section 14, items 7 to 9): rects, rounded
/// rects, borders and shadows, lines, points, gradients, glyphs, textures and
/// texture lookups, clips, transforms; paths and dashed strokes, through the
/// path module (<see cref="PathModule"/>, section 9): stencil-then-cover into
/// coverage cells, drawn as a glyph's are; layers composited at an opacity,
/// through a colour matrix or by any blend mode; backdrop blur and image blur,
/// and a path's mask blur, by the blur program (GlLayers.cs).</para>
///
/// <para><b>Colour.</b> It blends in linear light: the target is an sRGB
/// framebuffer (<see cref="GlContextKind.Gles30Srgb"/>, or desktop GL with
/// <c>GL_FRAMEBUFFER_SRGB</c>), colours are made linear in the shader and
/// glyph coverage is used as it is (#144, "Text policy", item 3).</para>
///
/// <para><b>Who owns what</b> (section 12). Every GL object is this renderer's,
/// made in one place and deleted in <see cref="Dispose"/>: the two programs,
/// two vertex arrays, two instance buffers (orphaned each frame, grown and
/// never shrunk), two samplers, the frame table's uniform buffer and the ramp
/// texture (rewritten each frame), the glyph page, the blur program and its
/// empty vertex array, the pooled targets of layers and blurs (deleted after
/// 120 frames unused), the path module's (its program, vertex buffer,
/// multisampled target, page and transient texture) and the app's textures
/// (the app's to release). Per-frame data
/// (batches, the state stack, the frame table, the ramps, the open layers) is
/// on lists that grow and are popped to empty as each frame starts. A steady
/// frame allocates nothing managed. On the thread where the GL context is
/// current, one frame at a time; dispose it before the context goes.</para>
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
        _desktop = target.Kind == GlContextKind.DesktopGl33;
        Make();
    }

    private readonly GlTarget _target;
    private readonly GlFunctions _gl;
    private readonly bool _desktop;
    private int _maxTextureSize;

    // ── GL objects: made by Make, deleted by Dispose ─────────────────────────

    private uint _shapeProgram, _glyphProgram;
    private int _shapeView, _glyphView;             // u_view in each
    private uint _shapeArray, _glyphArray;          // vertex arrays: the instance attributes
    private InstanceStream _shapes, _glyphs;
    private uint _linear, _nearest;                 // samplers
    private uint _tableBuffer;                      // the frame table's uniform buffer: orphaned and written at each flush that has new rows
    private int _tableRows;                         // the rows the uniform block holds, from the context's limit
    private uint _rampTexture, _bigTexture;
    private int _rampRows, _bigWidth, _bigHeight;

    // The glyph atlas (GlAtlas.cs), the path module (GlPaths.cs) and the app's textures.
    internal GlAtlas _atlas;
    internal PathModule _paths;
    private readonly TextureTable<GlTexture> _textures = new();

    // ── The frame ────────────────────────────────────────────────────────────

    private ulong _frame;
    private ulong _touchEpoch;                      // counted up at each advance of the atlas's packer
    private uint _tableGen;                         // counted up when the frame table starts over (S6): a row of another gen is gone
    private FrameList<Vector4> _table;              // the frame table: clips, transforms, palette, gradient geometry
    private int _tableUploaded;                     // rows of it already on the GPU
    private FrameList<uint> _ramp;                  // gradient ramps, 256 RGBA8 texels a row
    private int _rampUploaded;                      // rows of it already on the GPU
    private FrameList<Batch> _batches;              // since the last flush, in paint order
    private FrameList<DrawState> _stack;            // the states pushes replaced
    private FrameList<OpenLayer> _layers;           // the frame's opacity layers, by DrawState.Layer - 1
    private DrawState _state;
    private uint _viewGen;                          // counted up when the framebuffer drawn into changes
    private uint _shapeViewGen, _glyphViewGen;      // the view each program was last given

    // The palette's direct-mapped cache: a colour's row in the frame table,
    // valid while its gen is the table's.
    private readonly uint[] _paletteKeys = new uint[64];
    private readonly ushort[] _paletteRows = new ushort[64];
    private readonly uint[] _paletteGens = new uint[64];

    // The layer targets: nodes on a list of their own; in use this frame, pooled, or dead (a node to reuse).
    private FrameList<RenderTarget> _targets;
    private int _usedFirst, _usedLast, _pooledFirst, _pooledLast, _deadFirst;

    // Counted for the tests and the benchmark.
    internal long Flushes, Draws, LastFrameDraws, StreamGrows, TableResets, BlurPasses, TargetsMade;
    private long _drawsAtFrameStart;

    private const ulong KeepTargetFrames = 120;

    // ── Making the GL objects ────────────────────────────────────────────────

    private void Make()
    {
        int max;
        _gl.glGetIntegerv(GL_MAX_TEXTURE_SIZE, &max);
        _maxTextureSize = max;
        _gl.glGetIntegerv(GL_MAX_UNIFORM_BLOCK_SIZE, &max);
        // As many rows as the context's uniform blocks hold (GLES 3.0 promises 16 KiB: 1,024), at most 4,096.
        _tableRows = Math.Clamp(max / 16, 1024, 4096);
        string version = GlShaders.VersionFor(_desktop) + $"#define TABLE_ROWS {_tableRows}\n";
        _shapeProgram = Program(version + GlShaders.Common, out _shapeView);
        _glyphProgram = Program(version + "#define GLYPH_STREAM\n" + GlShaders.Common, out _glyphView);
        string line = GlShaders.VersionFor(_desktop);
        PathModule.Make(ref _paths, _gl, Linked(line + PathModule.VertexSource, line + PathModule.FragmentSource));
        MakeBlur(version);

        uint a;
        _gl.glGenBuffers(1, &a);
        _tableBuffer = a;
        _gl.glGenVertexArrays(1, &a);
        _shapeArray = a;
        _gl.glGenVertexArrays(1, &a);
        _glyphArray = a;
        _shapes = Stream(_shapeArray, 6, sizeof(ShapeInstance));
        _glyphs = Stream(_glyphArray, 5, sizeof(GlyphInstance));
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
        for (int i = 0; i < Batch.MaxSlots; i++)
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
    private InstanceStream Stream(uint array, int attributes, int stride)
    {
        uint buffer;
        _gl.glGenBuffers(1, &buffer);
        _gl.glBindVertexArray(array);
        _gl.glBindBuffer(GL_ARRAY_BUFFER, buffer);
        int capacity = 1024 * stride;
        _gl.glBufferData(GL_ARRAY_BUFFER, capacity, null, GL_STREAM_DRAW);
        for (uint i = 0; i < attributes; i++)
        {
            _gl.glEnableVertexAttribArray(i);
            _gl.glVertexAttribDivisor(i, 1);
        }
        return new InstanceStream { Buffer = buffer, Stride = stride, Capacity = capacity, Allocated = capacity };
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
        BeginFrame(list);
        var ops = list.Ops;
        for (int k = 0; k < ops.Length; k++)
        {
            ref readonly var op = ref ops[k];
            switch (op.Kind)
            {
                case DrawOpKind.Clear: Clear(op.Color); break;
                case DrawOpKind.PushClip: PushClip(op.Rect); break;
                case DrawOpKind.PushTransform: PushTransform(op.Matrix); break;
                case DrawOpKind.PushBlendMode:
                    // SrcOver composites as if there were no layer: none is made.
                    Push();
                    if (op.Blend != BlendMode.SrcOver) OpenLayer(255, op.Blend, -1);
                    break;
                case DrawOpKind.PushColorMatrix:
                {
                    var m = list.Floats.Slice(op.Start, op.Count);
                    Push();
                    // The identity is no layer; an opacity is a layer at an alpha; another matrix a layer through it.
                    if (ColorMatrices.IsIdentity(m)) break;
                    if (ColorMatrices.IsOpacity(m, out byte alpha)) { if (alpha < 255) OpenLayer(alpha, BlendMode.SrcOver, -1); }
                    else OpenLayer(Finite(m) ? (byte)255 : (byte)0, BlendMode.SrcOver, op.Start);
                    break;
                }
                case DrawOpKind.Pop: Pop(list); break;
                case DrawOpKind.Rect: Rect(op, list); break;
                case DrawOpKind.Line: Line(op.A, op.B, op.C, op.D, op, list); break;
                case DrawOpKind.Points: Points(op, list); break;
                case DrawOpKind.Texture: Texture(op, list); break;
                case DrawOpKind.Glyphs: Glyphs(op, list); break;
                case DrawOpKind.Path: Path(op, list); break;
                case DrawOpKind.BackdropBlur: BackdropBlur(op); break;
            }
        }
        while (_stack.Count > 0) Pop(list);
        Flush();
        IssueClear();
        EndFrame();
    }

    private void BeginFrame(DrawList list)
    {
        _frame++;
        _tableGen++;
        FrameList<Vector4>.PopTo(ref _table, 0);
        FrameList<Vector4>.Push(ref _table) = new Vector4(-1e7f, -1e7f, 1e7f, 1e7f);   // row 0: no clip
        _tableUploaded = 0;
        FrameList<uint>.PopTo(ref _ramp, 0);
        _rampUploaded = 0;
        FrameList<Batch>.PopTo(ref _batches, 0);
        FrameList<DrawState>.PopTo(ref _stack, 0);
        FrameList<OpenLayer>.PopTo(ref _layers, 0);
        _state = new DrawState { Matrix = Matrix3x2.Identity, Scale = 1f, ClipX1 = _target.Width, ClipY1 = _target.Height };
        _drawsAtFrameStart = Draws;
        _clearPending = false;
        (_shapes.Used, _shapes.MapStart, _glyphs.Used, _glyphs.MapStart) = (0, 0, 0, 0);

        if (list.Fonts is { } fonts) GlAtlas.BindTo(ref _atlas, _gl, fonts);
        _atlas.Packer.Advance();
        _touchEpoch++;
        PathModule.BeginFrame(ref _paths, _frame);

        BindFramebuffer();
        _gl.glDisable(GL_DEPTH_TEST);
        _gl.glDisable(GL_STENCIL_TEST);
        _gl.glDisable(GL_SCISSOR_TEST);
        _gl.glDisable(GL_CULL_FACE);
        _gl.glEnable(GL_BLEND);
        _gl.glBlendFunc(GL_ONE, GL_ONE_MINUS_SRC_ALPHA);
        if (_desktop) _gl.glEnable(GL_FRAMEBUFFER_SRGB);
    }

    private void EndFrame()
    {
        LastFrameDraws = Draws - _drawsAtFrameStart;
        PathModule.EndFrame(ref _paths);
        // The frame's layer targets go back to the pool; those unused for a while are deleted.
        var targets = FrameList<RenderTarget>.Span(_targets);
        while (_usedFirst != 0)
        {
            int t = _usedFirst;
            Dll.Remove(targets, ref _usedFirst, ref _usedLast, t);
            targets[t].LastFrame = _frame;
            Dll.PushBack(targets, ref _pooledFirst, ref _pooledLast, t);
        }
        while (_pooledFirst != 0 && _frame - targets[_pooledFirst].LastFrame > KeepTargetFrames)
        {
            int t = _pooledFirst;
            Dll.Remove(targets, ref _pooledFirst, ref _pooledLast, t);
            DeleteTarget(ref targets[t]);
            Sll.Push(targets, ref _deadFirst, t);
        }
    }

    // ── Clip, transform, layers ──────────────────────────────────────────────

    private void Push() => FrameList<DrawState>.Push(ref _stack) = _state;

    private void Pop(DrawList list)
    {
        if (_stack.Count == 0) return;   // a pop past the pushes does nothing
        var below = FrameList<DrawState>.Span(_stack)[_stack.Count - 1];
        FrameList<DrawState>.PopTo(ref _stack, _stack.Count - 1);
        int layer = _state.Layer;
        _state = below;
        if (layer != below.Layer) CloseLayer(layer, list);
    }

    private void PushClip(RectF rect)
    {
        Push();
        var (x0, y0, x1, y1) = DeviceBounds(rect.Left, rect.Top, rect.Right, rect.Bottom, 0f);
        if (!float.IsFinite(x0 + y0 + x1 + y1)) (x0, y0, x1, y1) = (0f, 0f, 0f, 0f);
        _state.ClipX0 = MathF.Max(_state.ClipX0, x0);
        _state.ClipY0 = MathF.Max(_state.ClipY0, y0);
        _state.ClipX1 = MathF.Max(_state.ClipX0, MathF.Min(_state.ClipX1, x1));
        _state.ClipY1 = MathF.Max(_state.ClipY0, MathF.Min(_state.ClipY1, y1));
        _state.ClipGen = 0;
    }

    private void PushTransform(in Matrix3x2 m)
    {
        Push();
        var t = m * _state.Matrix;
        _state.Matrix = t;
        _state.General = t.M12 != 0f || t.M21 != 0f;
        _state.Scale = MathF.Sqrt(MathF.Abs(t.GetDeterminant()));
        _state.TransformGen = 0;
        if (!(_state.Scale > 0f) || !float.IsFinite(_state.Scale + t.M31 + t.M32))
        {
            // A transform that maps to nothing, or to no number: what it draws is dropped, here, once (C6).
            (_state.Matrix, _state.General, _state.Scale) = (Matrix3x2.Identity, false, 1f);
            (_state.ClipX1, _state.ClipY1, _state.ClipGen) = (_state.ClipX0, _state.ClipY0, 0);
        }
    }

    // A layer over the clip's device rect: what is drawn to its pop goes into
    // a pooled target, composited at the pop at the alpha, through the colour
    // matrix at matrix in the list's floats (-1: none), by the mode.
    private void OpenLayer(byte alpha, BlendMode mode, int matrix)
    {
        var (fx, fy, fw, fh) = FramebufferRect();
        int x0 = Math.Max(fx, (int)MathF.Floor(_state.ClipX0)), y0 = Math.Max(fy, (int)MathF.Floor(_state.ClipY0));
        int x1 = Math.Min(fx + fw, (int)MathF.Ceiling(_state.ClipX1)), y1 = Math.Min(fy + fh, (int)MathF.Ceiling(_state.ClipY1));
        Flush();
        IssueClear();
        int target = TakeTarget(Math.Max(1, x1 - x0), Math.Max(1, y1 - y0));
        FrameList<OpenLayer>.Push(ref _layers) = new OpenLayer
        {
            Target = target, X = x0, Y = y0, W = Math.Max(1, x1 - x0), H = Math.Max(1, y1 - y0),
            Alpha = alpha, Mode = mode, HasMatrix = matrix >= 0, MatrixStart = matrix,
        };
        _state.Layer = _layers.Count;
        BindFramebuffer();
        _gl.glClearColor(0f, 0f, 0f, 0f);
        _gl.glClear(GL_COLOR_BUFFER_BIT);
    }

    // Draws what the layer holds into the framebuffer below it, through the
    // clip below it: at its alpha and through its matrix, batched as SrcOver;
    // by another mode drawn at once with that mode's blending, from a copy of
    // what is under it when the mode reads it. Its target goes back to the
    // pool: a target is taken only after a flush, so it is not written again
    // before the batch that samples it is drawn.
    private void CloseLayer(int layer, DrawList list)
    {
        Flush();
        IssueClear();
        BindFramebuffer();
        var l = FrameList<OpenLayer>.Span(_layers)[layer - 1];
        int under = 0;
        if (Replaces(l.Mode))
        {
            under = TakeTarget(l.W, l.H);
            CopyFramebuffer(CurrentFramebuffer(), FramebufferRect(), l.X, l.Y, l.W, l.H, under, 0, 0);
        }
        if (TableFull(6)) TableReset();   // the matrix's rows and the clip's, in one table
        ushort matrix = l.HasMatrix ? MatrixRows(list.Floats.Slice(l.MatrixStart, 20)) : (ushort)0;
        ushort clip = ClipRow();
        var targets = FrameList<RenderTarget>.Span(_targets);
        Image(l.X, l.Y, l.X + l.W, l.Y + l.H, targets[l.Target].Texture | NearestBit, under == 0 ? 0 : targets[under].Texture | NearestBit,
            0, l.H, l.W, 0, clip, l.Alpha, (uint)l.Mode | (uint)matrix << 8);
        if (l.Mode != BlendMode.SrcOver)
        {
            // Screen is s + d·(1 − s), alpha too; Plus clamps in the framebuffer; a mode that reads d had the shader write the result.
            _gl.glBlendFunc(GL_ONE, l.Mode == BlendMode.Screen ? GL_ONE_MINUS_SRC_COLOR : l.Mode == BlendMode.Plus ? GL_ONE : GL_ZERO);
            Flush();
            _gl.glBlendFunc(GL_ONE, GL_ONE_MINUS_SRC_ALPHA);
        }
        GiveBack(l.Target);
        if (under != 0) GiveBack(under);
    }

    // The framebuffer drawn into now (the window's, or the innermost layer's), as a device rect.
    private (int X, int Y, int W, int H) FramebufferRect()
    {
        if (_state.Layer == 0) return (0, 0, _target.Width, _target.Height);
        var l = FrameList<OpenLayer>.Span(_layers)[_state.Layer - 1];
        return (l.X, l.Y, l.W, l.H);
    }

    // The GL framebuffer drawn into now: the window's, or the innermost layer's.
    private uint CurrentFramebuffer() => _state.Layer == 0 ? _target.Framebuffer
        : FrameList<RenderTarget>.Span(_targets)[FrameList<OpenLayer>.Span(_layers)[_state.Layer - 1].Target].Framebuffer;

    private void BindFramebuffer()
    {
        var (x, y, w, h) = FramebufferRect();
        _gl.glBindFramebuffer(GL_FRAMEBUFFER, CurrentFramebuffer());
        _gl.glViewport(0, 0, w, h);
        _view = new Vector4(x, y, w, h);
        _viewGen++;
    }

    private Vector4 _view;

    // A pooled target of at least width × height, in use until given back
    // (GiveBack) or the frame ends. Taken only after a flush: no batch not
    // yet drawn samples a target in the pool.
    private int TakeTarget(int width, int height)
    {
        int w = (int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(width, 64));
        int h = (int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(height, 64));
        var targets = FrameList<RenderTarget>.Span(_targets);
        for (int t = _pooledFirst; t != 0; t = targets[t].Next)
        {
            if (targets[t].Width != w || targets[t].Height != h) continue;
            Dll.Remove(targets, ref _pooledFirst, ref _pooledLast, t);
            Dll.PushBack(targets, ref _usedFirst, ref _usedLast, t);
            return t;
        }
        if (_targets.Count == 0) FrameList<RenderTarget>.Push(ref _targets);   // the nil node
        int node = Sll.Pop(FrameList<RenderTarget>.Span(_targets), ref _deadFirst);
        if (node == 0)
        {
            FrameList<RenderTarget>.Push(ref _targets);
            node = _targets.Count - 1;
        }
        targets = FrameList<RenderTarget>.Span(_targets);
        ref var target = ref targets[node];
        target = new RenderTarget { Width = w, Height = h };
        TargetsMade++;
        uint texture, framebuffer;
        _gl.glGenTextures(1, &texture);
        _gl.glBindTexture(GL_TEXTURE_2D, texture);
        _gl.glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, (int)GL_NEAREST);
        _gl.glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MAG_FILTER, (int)GL_NEAREST);
        _gl.glTexImage2D(GL_TEXTURE_2D, 0, (int)GL_SRGB8_ALPHA8, w, h, 0, GL_RGBA, GL_UNSIGNED_BYTE, null);
        _gl.glGenFramebuffers(1, &framebuffer);
        _gl.glBindFramebuffer(GL_FRAMEBUFFER, framebuffer);
        _gl.glFramebufferTexture2D(GL_FRAMEBUFFER, GL_COLOR_ATTACHMENT0, GL_TEXTURE_2D, texture, 0);
        (target.Texture, target.Framebuffer) = (texture, framebuffer);
        Dll.PushBack(targets, ref _usedFirst, ref _usedLast, node);
        return node;
    }

    private void DeleteTarget(ref RenderTarget target)
    {
        uint texture = target.Texture, framebuffer = target.Framebuffer;
        if (framebuffer != 0) _gl.glDeleteFramebuffers(1, &framebuffer);
        if (texture != 0) _gl.glDeleteTextures(1, &texture);
        target = default;
    }

    // ── The frame table ──────────────────────────────────────────────────────

    // A row of the table for texels, starting over (after a flush) when the
    // rows an instance can name run out: not a failure, a frame with that many
    // clips and colours is only slower.
    private ushort TableRows(int texels)
    {
        if (TableFull(texels)) TableReset();
        int row = _table.Count;
        for (int i = 0; i < texels; i++) FrameList<Vector4>.Push(ref _table);
        return (ushort)row;
    }

    private bool TableFull(int texels) => _table.Count + texels > _tableRows;

    // What is drawn so far is drawn, and the table starts again: every row
    // made before belongs to the old generation, and is made again when asked.
    private void TableReset()
    {
        Flush();
        TableResets++;
        _tableGen++;
        FrameList<Vector4>.PopTo(ref _table, 1);
        _tableUploaded = 0;
    }

    private ushort ClipRow()
    {
        if (_state.ClipGen == _tableGen) return _state.ClipRow;
        ushort row = TableRows(1);
        FrameList<Vector4>.Span(_table)[row] = new Vector4(_state.ClipX0, _state.ClipY0, _state.ClipX1, _state.ClipY1);
        (_state.ClipRow, _state.ClipGen) = (row, _tableGen);
        return row;
    }

    private ushort TransformRow()
    {
        if (_state.TransformGen == _tableGen) return _state.TransformRow;
        ushort row = TableRows(2);
        var m = _state.Matrix;
        var table = FrameList<Vector4>.Span(_table);
        table[row] = new Vector4(m.M11, m.M12, m.M21, m.M22);
        table[row + 1] = new Vector4(m.M31, m.M32, _state.Scale, 0f);
        (_state.TransformRow, _state.TransformGen) = (row, _tableGen);
        return row;
    }

    // A colour's palette row: linear, straight alpha. Found again through a
    // 64-entry direct-mapped cache keyed by the colour itself.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private ushort PaletteRow(uint argb)
    {
        int slot = (int)((argb * 2654435761u) >> 26);
        if (_paletteGens[slot] == _tableGen && _paletteKeys[slot] == argb) return _paletteRows[slot];
        ushort row = TableRows(1);
        var linear = SrgbTables.Linear;
        FrameList<Vector4>.Span(_table)[row] = new Vector4(linear[(argb >> 16) & 255], linear[(argb >> 8) & 255], linear[argb & 255], (argb >> 24) / 255f);
        (_paletteKeys[slot], _paletteRows[slot], _paletteGens[slot]) = (argb, row, _tableGen);
        return row;
    }

    // ── Instances and batches ────────────────────────────────────────────────

    private const uint NearestBit = 1u << 31;

    // Room for bytes more instances in the stream's mapping, mapping it (the
    // whole buffer, orphaned, at the frame's first write; the rest of it,
    // unsynchronised, after a flush), or flushing and orphaning a buffer twice
    // the size when the frame has outgrown it.
    private void Room(ref InstanceStream s, int bytes)
    {
        if (s.Used + bytes > s.Capacity)
        {
            // Everything written is drawn; the stream starts again on a buffer twice the size.
            Flush();
            s.Capacity *= 2;
            while (bytes > s.Capacity) s.Capacity *= 2;
            s.Used = s.MapStart = 0;
            StreamGrows++;
        }
        if (s.Map != null) return;
        _gl.glBindBuffer(GL_ARRAY_BUFFER, s.Buffer);
        if (s.Used == 0)
        {
            // Orphaned: the GPU keeps what it still reads, and this mapping is new memory.
            if (s.Allocated != s.Capacity) _gl.glBufferData(GL_ARRAY_BUFFER, s.Allocated = s.Capacity, null, GL_STREAM_DRAW);
            s.Map = (byte*)_gl.glMapBufferRange(GL_ARRAY_BUFFER, 0, s.Capacity, GL_MAP_WRITE_BIT | GL_MAP_INVALIDATE_BUFFER_BIT);
        }
        else s.Map = (byte*)_gl.glMapBufferRange(GL_ARRAY_BUFFER, s.Used, s.Capacity - s.Used, GL_MAP_WRITE_BIT | GL_MAP_INVALIDATE_RANGE_BIT | GL_MAP_UNSYNCHRONIZED_BIT);
        s.MapStart = s.Used;
        if (s.Map == null) throw new InvalidOperationException($"glMapBufferRange gave no memory: GL error 0x{_gl.glGetError():X4}.");
    }

    private void Unmap(ref InstanceStream s)
    {
        if (s.Map == null) return;
        _gl.glBindBuffer(GL_ARRAY_BUFFER, s.Buffer);
        _gl.glUnmapBuffer(GL_ARRAY_BUFFER);
        s.Map = null;
    }

    // The batch a shape instance with these device bounds and textures joins:
    // the latest shapes' batch, if nothing issued after it overlaps the bounds
    // (at most the last 8 batches are looked at) and it has slots for the
    // textures; else a new batch. Its slots for the textures come back.
    private ref Batch ShapeBatch(float x0, float y0, float x1, float y1, uint texA, uint texB, out int slotA, out int slotB)
    {
        Room(ref _shapes, sizeof(ShapeInstance));
        int next = _shapes.Used / _shapes.Stride;
        var batches = FrameList<Batch>.Span(_batches);
        for (int i = batches.Length - 1; i >= 0 && i >= batches.Length - 8; i--)
        {
            ref var b = ref batches[i];
            if (b.Stream == 0)
            {
                if (b.First + b.Count == next && Slots(ref b, texA, texB, out slotA, out slotB))
                {
                    Grow(ref b, x0, y0, x1, y1);
                    return ref b;
                }
                break;
            }
            if (b.X0 < x1 && x0 < b.X1 && b.Y0 < y1 && y0 < b.Y1) break;
        }
        ref var fresh = ref FrameList<Batch>.Push(ref _batches);
        fresh.Stream = 0;
        fresh.First = next;
        (fresh.X0, fresh.Y0, fresh.X1, fresh.Y1) = (x0, y0, x1, y1);
        Slots(ref fresh, texA, texB, out slotA, out slotB);
        return ref fresh;
    }

    // The batch's slots for up to two textures (0: none), taking new slots for
    // those it does not hold; false, taking none, when they do not fit.
    private static bool Slots(ref Batch b, uint texA, uint texB, out int slotA, out int slotB)
    {
        slotA = slotB = 0;
        int a = texA == 0 ? 0 : SlotOf(ref b, texA);
        int c = texB == 0 ? 0 : SlotOf(ref b, texB);
        int need = (a < 0 ? 1 : 0) + (c < 0 && texB != texA ? 1 : 0);
        if (b.SlotCount + need > Batch.MaxSlots) return false;
        if (a < 0) a = AddSlot(ref b, texA);
        if (c < 0) c = texB == texA ? a : AddSlot(ref b, texB);
        (slotA, slotB) = (a, c);
        return true;
    }

    private static int SlotOf(ref Batch b, uint texture)
    {
        for (int i = 0; i < b.SlotCount; i++) if (b.Slots[i] == texture) return i;
        return -1;
    }

    private static int AddSlot(ref Batch b, uint texture)
    {
        b.Slots[b.SlotCount] = texture;
        return b.SlotCount++;
    }

    private static void Grow(ref Batch b, float x0, float y0, float x1, float y1)
    {
        b.X0 = MathF.Min(b.X0, x0);
        b.Y0 = MathF.Min(b.Y0, y0);
        b.X1 = MathF.Max(b.X1, x1);
        b.Y1 = MathF.Max(b.Y1, y1);
    }

    // The next shape instance, in the batch ShapeBatch chose (which made room for it).
    private ShapeInstance* NewShape(ref Batch batch)
    {
        var s = (ShapeInstance*)(_shapes.Map + (_shapes.Used - _shapes.MapStart));
        _shapes.Used += _shapes.Stride;
        batch.Count++;
        return s;
    }

    // Glyph instances first .. first + count, just written, joined to the
    // latest glyphs' batch when nothing after it overlaps them, else a batch.
    private void GlyphBatch(int first, int count, float x0, float y0, float x1, float y1)
    {
        if (count == 0) return;
        var batches = FrameList<Batch>.Span(_batches);
        for (int i = batches.Length - 1; i >= 0 && i >= batches.Length - 8; i--)
        {
            ref var b = ref batches[i];
            if (b.Stream == 1)
            {
                if (b.First + b.Count != first) break;
                b.Count += count;
                Grow(ref b, x0, y0, x1, y1);
                return;
            }
            if (b.X0 < x1 && x0 < b.X1 && b.Y0 < y1 && y0 < b.Y1) break;
        }
        ref var fresh = ref FrameList<Batch>.Push(ref _batches);
        fresh.Stream = 1;
        (fresh.First, fresh.Count) = (first, count);
        (fresh.X0, fresh.Y0, fresh.X1, fresh.Y1) = (x0, y0, x1, y1);
    }

    // ── Flushing ─────────────────────────────────────────────────────────────

    /// <summary>
    /// Draws the batches so far into the framebuffer bound now: the buffers
    /// unmapped, the atlas's new cells, the frame table and the ramps
    /// uploaded, then one instanced draw a batch. After it the streams map
    /// again from their first unused byte: within a frame a buffer is
    /// append-only, so nothing the GPU will read is written again.
    /// </summary>
    private void Flush()
    {
        Unmap(ref _shapes);
        Unmap(ref _glyphs);
        if (_batches.Count == 0) return;
        IssueClear();
        Flushes++;
        GlAtlas.Upload(ref _atlas, _gl);
        UploadTable();
        UploadRamp();

        _gl.glActiveTexture(GL_TEXTURE0);
        _gl.glBindTexture(GL_TEXTURE_2D, _atlas.Texture);
        _gl.glBindSampler(0, _nearest);
        _gl.glBindBufferBase(GL_UNIFORM_BUFFER, 0, _tableBuffer);
        _gl.glActiveTexture(GL_TEXTURE0 + 2);
        _gl.glBindTexture(GL_TEXTURE_2D, _rampTexture);
        _gl.glBindSampler(2, _linear);

        int program = -1;
        foreach (ref readonly var b in FrameList<Batch>.Span(_batches))
        {
            if (b.Stream != program)
            {
                program = b.Stream;
                _gl.glUseProgram(program == 0 ? _shapeProgram : _glyphProgram);
                ref uint given = ref program == 0 ? ref _shapeViewGen : ref _glyphViewGen;
                if (given != _viewGen)
                {
                    _gl.glUniform4f(program == 0 ? _shapeView : _glyphView, _view.X, _view.Y, _view.Z, _view.W);
                    given = _viewGen;
                }
            }
            for (int i = 0; i < b.SlotCount; i++)
            {
                _gl.glActiveTexture(GL_TEXTURE0 + 3 + (uint)i);
                _gl.glBindTexture(GL_TEXTURE_2D, b.Slots[i] & ~NearestBit);
                _gl.glBindSampler(3 + (uint)i, (b.Slots[i] & NearestBit) != 0 ? _nearest : _linear);
            }
            if (b.Stream == 0) ShapePointers(b.First * _shapes.Stride);
            else GlyphPointers(b.First * _glyphs.Stride);
            _gl.glDrawArraysInstanced(GL_TRIANGLE_STRIP, 0, 4, b.Count);
            Draws++;
        }
        FrameList<Batch>.PopTo(ref _batches, 0);
    }

    // The instance attributes at a batch's first byte: GLES 3.0 has no base
    // instance, so each batch points them where it starts.
    private void ShapePointers(int at)
    {
        _gl.glBindVertexArray(_shapeArray);
        _gl.glBindBuffer(GL_ARRAY_BUFFER, _shapes.Buffer);
        int stride = _shapes.Stride;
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
        _gl.glBindBuffer(GL_ARRAY_BUFFER, _glyphs.Buffer);
        int stride = _glyphs.Stride;
        _gl.glVertexAttribIPointer(0, 2, GL_SHORT, stride, (void*)at);
        _gl.glVertexAttribIPointer(1, 2, GL_UNSIGNED_SHORT, stride, (void*)(at + 4));
        _gl.glVertexAttribIPointer(2, 2, GL_UNSIGNED_BYTE, stride, (void*)(at + 8));
        _gl.glVertexAttribIPointer(3, 2, GL_UNSIGNED_SHORT, stride, (void*)(at + 10));
        _gl.glVertexAttribIPointer(4, 2, GL_UNSIGNED_BYTE, stride, (void*)(at + 14));
    }

    // The table, when it has rows the GPU has not seen: the uniform buffer
    // orphaned at the block's size and its rows written. Batches drawn before
    // keep the storage they were drawn with.
    private void UploadTable()
    {
        int count = _table.Count;
        if (_tableUploaded == count) return;
        _gl.glBindBuffer(GL_UNIFORM_BUFFER, _tableBuffer);
        _gl.glBufferData(GL_UNIFORM_BUFFER, _tableRows * 16, null, GL_STREAM_DRAW);
        fixed (Vector4* p = FrameList<Vector4>.Span(_table)) _gl.glBufferSubData(GL_UNIFORM_BUFFER, 0, count * 16, p);
        _tableUploaded = count;
    }

    private void UploadRamp()
    {
        int rows = _ramp.Count / 256;
        if (rows > _rampRows || _rampTexture == 0)
        {
            int grown = (int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(rows, 1));
            _rampTexture = Remake(_rampTexture, GL_RGBA8, 256, grown, GL_RGBA, GL_UNSIGNED_BYTE, GL_LINEAR);
            _rampRows = grown;
            _rampUploaded = 0;
        }
        if (_rampUploaded >= rows) return;
        _gl.glBindTexture(GL_TEXTURE_2D, _rampTexture);
        _gl.glPixelStorei(GL_UNPACK_ALIGNMENT, 4);
        fixed (uint* p = FrameList<uint>.Span(_ramp))
            _gl.glTexSubImage2D(GL_TEXTURE_2D, 0, 0, _rampUploaded, 256, rows - _rampUploaded, GL_RGBA, GL_UNSIGNED_BYTE, p + _rampUploaded * 256);
        _rampUploaded = rows;
    }

    // A texture of the size, its old one deleted: the frame tables grow by this, never shrink.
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

    // ── Shapes ───────────────────────────────────────────────────────────────

    // A local rect's device bounds, grown by margin device px.
    private (float X0, float Y0, float X1, float Y1) DeviceBounds(float x0, float y0, float x1, float y1, float margin)
    {
        var m = _state.Matrix;
        if (!_state.General)
        {
            float ax = x0 * m.M11 + m.M31, bx = x1 * m.M11 + m.M31, ay = y0 * m.M22 + m.M32, by = y1 * m.M22 + m.M32;
            return (MathF.Min(ax, bx) - margin, MathF.Min(ay, by) - margin, MathF.Max(ax, bx) + margin, MathF.Max(ay, by) + margin);
        }
        var p0 = Vector2.Transform(new Vector2(x0, y0), m);
        var p1 = Vector2.Transform(new Vector2(x1, y0), m);
        var p2 = Vector2.Transform(new Vector2(x0, y1), m);
        var p3 = Vector2.Transform(new Vector2(x1, y1), m);
        return (MathF.Min(MathF.Min(p0.X, p1.X), MathF.Min(p2.X, p3.X)) - margin, MathF.Min(MathF.Min(p0.Y, p1.Y), MathF.Min(p2.Y, p3.Y)) - margin,
            MathF.Max(MathF.Max(p0.X, p1.X), MathF.Max(p2.X, p3.X)) + margin, MathF.Max(MathF.Max(p0.Y, p1.Y), MathF.Max(p2.Y, p3.Y)) + margin);
    }

    // One shape instance: the rect (or a segment's ends) in local px, folded
    // into device px when the transform is a scale and a translation; its
    // radii, stroke and soft edge in the same units. The paint's gradient, if
    // any, becomes a ramp row and its geometry a table row.
    private void Shape(int kind, int flags, float x0, float y0, float x1, float y1, float rx, float ry, float stroke, float soft,
        Rgba color, in DrawOp op, DrawList list)
    {
        if (!float.IsFinite(x0 + y0 + x1 + y1 + rx + ry + stroke + soft)) return;   // dropped once, at the op (C6)
        float grow = 1f + 3f * soft * _state.Scale + (kind == GlShaders.KindBorder || kind == GlShaders.KindSegment ? stroke * 0.5f * _state.Scale : 0f);
        var (bx0, by0, bx1, by1) = kind == GlShaders.KindSegment
            ? DeviceBounds(MathF.Min(x0, x1), MathF.Min(y0, y1), MathF.Max(x0, x1), MathF.Max(y0, y1), grow)
            : DeviceBounds(x0, y0, x1, y1, grow);
        if (bx1 <= _state.ClipX0 || by1 <= _state.ClipY0 || bx0 >= _state.ClipX1 || by0 >= _state.ClipY1) return;

        // The rows the instance names (its transform, its gradient, its clip), all in one table.
        if (TableFull(4)) TableReset();
        ushort transform = 0;
        if (_state.General) transform = TransformRow();
        else
        {
            var m = _state.Matrix;
            float sx = MathF.Abs(m.M11), sy = MathF.Abs(m.M22);
            (x0, x1) = (x0 * m.M11 + m.M31, x1 * m.M11 + m.M31);
            (y0, y1) = (y0 * m.M22 + m.M32, y1 * m.M22 + m.M32);
            if (kind != GlShaders.KindSegment)
            {
                if (x1 < x0) (x0, x1) = (x1, x0);
                if (y1 < y0) (y0, y1) = (y1, y0);
            }
            (rx, ry) = (rx * sx, ry * sy);
            stroke *= _state.Scale;
            soft *= _state.Scale;
        }

        ushort paint = 0;
        uint extra = 0;
        if (op.Shading is { Present: true, ColorCount: > 0 } shading)
        {
            flags |= shading.Type == GradientType.Radial ? GlShaders.FlagRadial : GlShaders.FlagLinear;
            paint = Ramp(shading, list);
            extra = GradientRow(shading);
        }
        ushort clip = ClipRow();
        ref var batch = ref ShapeBatch(bx0, by0, bx1, by1, 0, 0, out _, out _);
        var s = NewShape(ref batch);
        (s->X0, s->Y0, s->X1, s->Y1) = (x0, y0, x1, y1);
        (s->Rx, s->Ry, s->Stroke, s->Soft) = ((Half)rx, (Half)ry, (Half)stroke, (Half)soft);
        s->Color = Bytes(color);
        s->Kind = (ushort)(kind | flags << 8);
        s->Clip = clip;
        s->Paint = paint;
        s->Transform = transform;
        (s->U0, s->V0, s->U1, s->V1) = (0, 0, 0, 0);
        s->Extra = extra;
    }

    // An Rgba (0xAARRGGBB) as the bytes R, G, B, A.
    private static uint Bytes(Rgba c) => (uint)c.R | (uint)c.G << 8 | (uint)c.B << 16 | (uint)c.A << 24;

    private void Rect(in DrawOp op, DrawList list)
    {
        var r = op.Rect;
        float x0 = MathF.Min(r.Left, r.Right), x1 = MathF.Max(r.Left, r.Right);
        float y0 = MathF.Min(r.Top, r.Bottom), y1 = MathF.Max(r.Top, r.Bottom);
        float rx = op.A, ry = op.B;
        if (!(rx > 0f && ry > 0f)) rx = ry = 0f;
        var paint = op.Paint;
        int flags = paint.IsAntialias ? 0 : GlShaders.FlagAliased;
        float w = paint.StrokeWidth;
        if (op.MaskBlurSigma > 0f)
        {
            // A shadow: the closed-form blur of the rounded rect, sigma as the
            // managed renderer maps it through the transform, capped at 532 device px.
            float sigma = MathF.Min(op.MaskBlurSigma * _state.Scale, 532f) / _state.Scale;
            Clamp(x0, y0, x1, y1, ref rx, ref ry);
            Shape(GlShaders.KindShadow, 0, x0, y0, x1, y1, rx, ry, 0f, sigma, paint.Color, op, list);
            return;
        }
        switch (paint.Style)
        {
            case PaintStyle.Stroke:
            {
                if (op.Dashed)
                {
                    DashedRect(x0, y0, x1, y1, rx, ry, op, list);
                    return;
                }
                // A hairline is a device pixel wide.
                float stroke = w > 0f ? w : 1f / _state.Scale;
                Clamp(x0, y0, x1, y1, ref rx, ref ry);
                Shape(GlShaders.KindBorder, flags, x0, y0, x1, y1, rx, ry, stroke, 0f, paint.Color, op, list);
                return;
            }
            case PaintStyle.StrokeAndFill:
            {
                float h = w * 0.5f;
                (x0, y0, x1, y1) = (x0 - h, y0 - h, x1 + h, y1 + h);
                if (rx > 0f) (rx, ry) = (rx + h, ry + h);
                break;
            }
        }
        if (x1 <= x0 || y1 <= y0) return;
        Clamp(x0, y0, x1, y1, ref rx, ref ry);
        if (rx == 0f && paint.Color.A == 255 && !op.Shading.Present && ClearedOpaque(x0, y0, x1, y1, paint.Color)) return;
        Shape(GlShaders.KindRect, flags, x0, y0, x1, y1, rx, ry, 0f, 0f, paint.Color, op, list);
    }

    // An opaque sharp rect on whole device pixels, drawn when nothing is
    // waiting to be drawn before it (a page's background, as a frame or a
    // layer starts), is a scissored clear: it writes its pixels without
    // reading them, where an instance would blend every one. The same pixels;
    // only the GPU's work differs. False, doing nothing, for any other rect.
    private bool ClearedOpaque(float x0, float y0, float x1, float y1, Rgba color)
    {
        if (_batches.Count != 0 || _state.General) return false;
        var (dx0, dy0, dx1, dy1) = DeviceBounds(x0, y0, x1, y1, 0f);
        var (fx, fy, fw, fh) = FramebufferRect();
        dx0 = MathF.Max(dx0, MathF.Max(_state.ClipX0, fx));
        dy0 = MathF.Max(dy0, MathF.Max(_state.ClipY0, fy));
        dx1 = MathF.Min(dx1, MathF.Min(_state.ClipX1, fx + fw));
        dy1 = MathF.Min(dy1, MathF.Min(_state.ClipY1, fy + fh));
        if (dx1 <= dx0 || dy1 <= dy0) return true;   // nothing of it is inside: nothing to draw
        if (dx0 != MathF.Floor(dx0) || dy0 != MathF.Floor(dy0) || dx1 != MathF.Floor(dx1) || dy1 != MathF.Floor(dy1)) return false;
        if ((dx1 - dx0) * (dy1 - dy0) < 64 * 64) return false;   // a small one is cheaper in a batch
        if (dx0 == fx && dy0 == fy && dx1 == fx + fw && dy1 == fy + fh)
        {
            (_clearPending, _clearColor) = (true, color);   // the whole framebuffer: it replaces a clear not yet made
            return true;
        }
        IssueClear();
        var linear = SrgbTables.Linear;
        _gl.glEnable(GL_SCISSOR_TEST);
        _gl.glScissor((int)dx0 - fx, fh - ((int)dy1 - fy), (int)(dx1 - dx0), (int)(dy1 - dy0));
        _gl.glClearColor(linear[color.R], linear[color.G], linear[color.B], 1f);
        _gl.glClear(GL_COLOR_BUFFER_BIT);
        _gl.glDisable(GL_SCISSOR_TEST);
        return true;
    }

    // Radii no larger than half the rect's sides, scaled down together as
    // Skia's rounded rect scales them (a pill stays a pill), and not negative.
    private static void Clamp(float x0, float y0, float x1, float y1, ref float rx, ref float ry)
    {
        if (!(rx > 0f && ry > 0f)) { rx = ry = 0f; return; }
        float f = MathF.Min(1f, MathF.Min((x1 - x0) * 0.5f / rx, (y1 - y0) * 0.5f / ry));
        (rx, ry) = (rx * f, ry * f);
    }

    // A line, always stroked: an axis-aligned one with butt or square caps is
    // the rect it covers (exact coverage at any fraction); any other is a
    // segment. A hairline is a device pixel wide; a stroke thinner than one
    // device pixel is drawn one wide with its alpha scaled by its width, as
    // Skia draws a thin stroke.
    private void Line(float ax, float ay, float bx, float by, in DrawOp op, DrawList list)
    {
        if (op.Dashed)
        {
            DashedLine(ax, ay, bx, by, op, list);
            return;
        }
        var paint = op.Paint;
        int flags = paint.IsAntialias ? 0 : GlShaders.FlagAliased;
        float w = paint.StrokeWidth > 0f ? paint.StrokeWidth : 1f / _state.Scale;
        var cap = paint.StrokeCap;
        var color = paint.Color;
        if (!_state.General && (ax == bx || ay == by) && cap != StrokeCap.Round)
        {
            float ext = cap == StrokeCap.Square ? w * 0.5f : 0f;
            if (ax == bx && ay == by && ext == 0f) return;
            float x0, y0, x1, y1;
            if (ay == by) (x0, x1, y0, y1) = (MathF.Min(ax, bx) - ext, MathF.Max(ax, bx) + ext, ay - w * 0.5f, ay + w * 0.5f);
            else (x0, x1, y0, y1) = (ax - w * 0.5f, ax + w * 0.5f, MathF.Min(ay, by) - ext, MathF.Max(ay, by) + ext);
            Shape(GlShaders.KindRect, flags, x0, y0, x1, y1, 0f, 0f, 0f, 0f, color, op, list);
            return;
        }
        if (ax == bx && ay == by && cap == StrokeCap.Butt) return;
        float device = w * _state.Scale;
        if (device < 1f)
        {
            color = color.WithAlpha((byte)MathF.Round(color.A * device));
            w = 1f / _state.Scale;
        }
        flags |= cap == StrokeCap.Round ? GlShaders.FlagRound : cap == StrokeCap.Square ? GlShaders.FlagSquare : 0;
        Shape(GlShaders.KindSegment, flags, ax, ay, bx, by, 0f, 0f, w, 0f, color, op, list);
    }

    // Points as the managed renderer draws them: a square or a circle per point
    // (round caps), a segment per pair, or a segment per pair of neighbours.
    private void Points(in DrawOp op, DrawList list)
    {
        var points = list.Points.Slice(op.Start, op.Count);
        var paint = op.Paint;
        switch (op.Mode)
        {
            case PointMode.Points:
            {
                float h = MathF.Max(paint.StrokeWidth, 1f) * 0.5f;
                int flags = paint.IsAntialias ? 0 : GlShaders.FlagAliased;
                float r = paint.StrokeCap == StrokeCap.Round ? h : 0f;
                foreach (var p in points)
                    Shape(GlShaders.KindRect, flags, p.X - h, p.Y - h, p.X + h, p.Y + h, r, r, 0f, 0f, paint.Color, op, list);
                break;
            }
            case PointMode.Lines:
                for (int i = 0; i + 1 < points.Length; i += 2) Line(points[i].X, points[i].Y, points[i + 1].X, points[i + 1].Y, op, list);
                break;
            default:
                for (int i = 0; i + 1 < points.Length; i++) Line(points[i].X, points[i].Y, points[i + 1].X, points[i + 1].Y, op, list);
                break;
        }
    }

    // ── Gradients ────────────────────────────────────────────────────────────

    // A ramp row of 256 texels: the colours and stops interpolated in sRGB,
    // unpremultiplied, clamped at the ends, as Skia does. Stops given one per
    // colour are used; otherwise the colours are spread evenly.
    private ushort Ramp(in Shading s, DrawList list)
    {
        int rows = _ramp.Count / 256;
        if (rows >= Math.Min(_maxTextureSize, 65535))
        {
            Flush();
            FrameList<uint>.PopTo(ref _ramp, 0);
            _rampUploaded = rows = 0;
        }
        var colors = list.Colors.Slice(s.ColorStart, s.ColorCount);
        var stops = list.Floats.Slice(s.StopStart, s.StopCount);
        bool given = stops.Length == colors.Length;
        int n = colors.Length;
        for (int i = 0; i < 256; i++) FrameList<uint>.Push(ref _ramp);
        var row = FrameList<uint>.Span(_ramp).Slice(rows * 256, 256);
        int k = 0;
        for (int i = 0; i < 256; i++)
        {
            float t = i / 255f;
            Rgba c;
            if (n == 1 || t <= Stop(stops, given, 0, n)) c = colors[0];
            else if (t >= Stop(stops, given, n - 1, n)) c = colors[n - 1];
            else
            {
                while (Stop(stops, given, k + 1, n) <= t) k++;
                float a = Stop(stops, given, k, n), b = Stop(stops, given, k + 1, n);
                c = Mix(colors[k], colors[k + 1], b > a ? (t - a) / (b - a) : 1f);
            }
            row[i] = (uint)c.R | (uint)c.G << 8 | (uint)c.B << 16 | (uint)c.A << 24;
        }
        return (ushort)rows;

        static float Stop(ReadOnlySpan<float> stops, bool given, int i, int n) => given ? Math.Clamp(stops[i], 0f, 1f) : i / (float)(n - 1);
        static Rgba Mix(Rgba a, Rgba b, float f) => new(M(a.R, b.R, f), M(a.G, b.G, f), M(a.B, b.B, f), M(a.A, b.A, f));
        static byte M(byte a, byte b, float f) => (byte)MathF.Round(a + (b - a) * f);
    }

    // The gradient's geometry in the instance's units: device px when the
    // transform is folded into the coordinates or the instance is in device px
    // (a coverage cell), local px otherwise.
    private ushort GradientRow(in Shading s, bool device = false)
    {
        Vector2 start = s.Start, end = s.End;
        float radius = s.Radius;
        if (device || !_state.General)
        {
            start = Vector2.Transform(start, _state.Matrix);
            end = Vector2.Transform(end, _state.Matrix);
            radius *= _state.Scale;
        }
        ushort row = TableRows(1);
        FrameList<Vector4>.Span(_table)[row] = s.Type == GradientType.Radial
            ? new Vector4(start.X, start.Y, radius, 0f)
            : new Vector4(start.X, start.Y, end.X, end.Y);
        return row;
    }

    // ── Textures ─────────────────────────────────────────────────────────────

    // A texture into its rect, plainly or through a table; a released texture
    // or table draws nothing. The paint's alpha modulates it. With an image
    // blur, what is drawn is the blur of the texture's look, a pooled target
    // grown by the blur's reach (GlLayers.cs).
    private void Texture(in DrawOp op, DrawList list)
    {
        if (_textures.Get(op.Texture) is not { } texture) return;
        var lookup = list.LookupAt(op.Resource);
        GlTexture? table = null;
        if (!lookup.IsNone && (table = _textures.Get(lookup.Table)) is null) return;
        var r = op.Rect;
        float x0 = MathF.Min(r.Left, r.Right), x1 = MathF.Max(r.Left, r.Right);
        float y0 = MathF.Min(r.Top, r.Bottom), y1 = MathF.Max(r.Top, r.Bottom);
        if (!(x1 > x0 && y1 > y0) || !float.IsFinite(x0 + y0 + x1 + y1)) return;
        var plan = op.ImageBlurSigma > 0f ? BlurPlanFor(op.ImageBlurSigma * texture.Width / (x1 - x0), texture.Width, texture.Height) : default;
        if (plan.Step != 0)
        {
            // The result's rect: the texture's grown by the pad, less one texel of the halved result (nothing is in it).
            float px = (x1 - x0) / texture.Width, py = (y1 - y0) / texture.Height;
            (x0, y0) = (x0 - (plan.Pad - plan.Step) * px, y0 - (plan.Pad - plan.Step) * py);
            (x1, y1) = (x0 + (plan.Width - 2 * plan.Step) * px, y0 + (plan.Height - 2 * plan.Step) * py);
        }
        var (bx0, by0, bx1, by1) = DeviceBounds(x0, y0, x1, y1, 1f);
        if (bx1 <= _state.ClipX0 || by1 <= _state.ClipY0 || bx0 >= _state.ClipX1 || by0 >= _state.ClipY1) return;

        bool nearest = op.Paint.FilterQuality == FilterQuality.None;
        int kind = table is null ? GlShaders.KindImage : GlShaders.KindLookup, format = FormatOf(texture.Format);
        uint source = texture.Name | (nearest ? NearestBit : 0), lookupTable = table is null ? 0 : table.Name | NearestBit;
        uint extra = table is null ? 0u : (uint)lookup.X | (uint)lookup.Y << 8;
        // Its texels across the rect, left to right and top to bottom.
        int ua = 0, va = 0, ub = texture.Width, vb = texture.Height;
        if (plan.Step != 0)
        {
            int result = BlurredTexture(plan, kind, source, lookupTable, format, extra, 0, 0, texture.Width, texture.Height);
            (kind, format, source, lookupTable, extra, nearest) = (GlShaders.KindImage, GlShaders.FormatLayer, FrameList<RenderTarget>.Span(_targets)[result].Texture, 0, 0, false);
            // A target's rows are bottom up; the halved result's outer texel is left out.
            (ua, va, ub, vb) = (1, plan.Height / plan.Step - 1, plan.Width / plan.Step - 1, 1);
            GiveBack(result);
        }

        int flags = (op.Paint.IsAntialias ? 0 : GlShaders.FlagAliased) | (nearest ? GlShaders.FlagNearest : 0);
        if (TableFull(3)) TableReset();   // the transform's rows and the clip's, in one table
        ushort transform = 0;
        if (_state.General) transform = TransformRow();
        else
        {
            var m = _state.Matrix;
            (x0, x1) = (x0 * m.M11 + m.M31, x1 * m.M11 + m.M31);
            (y0, y1) = (y0 * m.M22 + m.M32, y1 * m.M22 + m.M32);
        }
        ushort clip = ClipRow();
        ref var batch = ref ShapeBatch(bx0, by0, bx1, by1, source, lookupTable, out int slot, out int tableSlot);
        var s = NewShape(ref batch);
        // A folded transform that flips an axis flips the texels with it.
        bool flipX = x1 < x0, flipY = y1 < y0;
        (s->X0, s->X1) = flipX ? (x1, x0) : (x0, x1);
        (s->Y0, s->Y1) = flipY ? (y1, y0) : (y0, y1);
        s->Rx = s->Ry = s->Stroke = s->Soft = default;
        s->Color = Bytes(op.Paint.Color);
        s->Kind = (ushort)(kind | flags << 8);
        s->Clip = clip;
        s->Paint = (ushort)(slot | tableSlot << 4 | format << 8);
        s->Transform = transform;
        (s->U0, s->U1) = flipX ? ((ushort)ub, (ushort)ua) : ((ushort)ua, (ushort)ub);
        (s->V0, s->V1) = flipY ? ((ushort)vb, (ushort)va) : ((ushort)va, (ushort)vb);
        s->Extra = extra;
    }

    private static int FormatOf(TextureFormat format) => format switch
    {
        TextureFormat.R8 => GlShaders.FormatR8,
        TextureFormat.RG8 => GlShaders.FormatRg8,
        TextureFormat.A8 => GlShaders.FormatA8,
        TextureFormat.BGRA8 => GlShaders.FormatBgra8,
        _ => GlShaders.FormatRgba8,
    };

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
        var texture = new GlTexture { Name = name, Format = format, Kind = kind, Width = width, Height = height };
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
        // A batch not yet drawn may name it: only between frames is a texture released.
        uint name = t.Name;
        _gl.glDeleteTextures(1, &name);
    }

    private void Upload(GlTexture t, ReadOnlySpan<byte> pixels, int stride)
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
    // gives each format its look and makes it linear.
    private static (uint Internal, uint Layout) FormatsOf(TextureFormat format) => format switch
    {
        TextureFormat.R8 or TextureFormat.A8 => (GL_R8, GL_RED),
        TextureFormat.RG8 => (GL_RG8, GL_RG),
        _ => (GL_RGBA8, GL_RGBA),
    };

    // ── Glyphs ───────────────────────────────────────────────────────────────

    // Half a quarter pixel: a pen lands on the quarter pixel x + 1/8 floors to.
    private const float SubpixelBias = 1f / 8f;

    // Each entry's glyph node drawn from its cell, at the entry's pen: its
    // whole pixel (x + 1/8 floored; y rounded) plus the node's box. Per glyph
    // on a hit: the node's generation compared in the table and in the atlas
    // entry, the cell touched once a frame, and 16 bytes written. An entry
    // whose node has been freed since it was recorded is not drawn (counted as
    // stale): it names a glyph that is gone. The pens are device px, so the
    // transform is not applied; the clip is.
    private void Glyphs(in DrawOp op, DrawList list)
    {
        var entries = list.GlyphEntries.Slice(op.Start, op.Count);
        if (entries.IsEmpty || list.Fonts is not { } fonts) return;
        var nodes = TextLayer.GlyphTableOf(fonts);
        var (fx, fy, fw, fh) = FramebufferRect();
        // What is outside the clip and the framebuffer is not written: a glyph
        // at x is outside when x >= x1 or x + width <= x0, in whole pixels.
        int cx0 = (int)MathF.Floor(MathF.Max(_state.ClipX0, fx)), cy0 = (int)MathF.Floor(MathF.Max(_state.ClipY0, fy));
        int cx1 = (int)MathF.Ceiling(MathF.Min(_state.ClipX1, fx + fw)), cy1 = (int)MathF.Ceiling(MathF.Min(_state.ClipY1, fy + fh));
        if (cx1 <= cx0 || cy1 <= cy0) return;
        ushort clip = ClipRow();
        uint argb = 0, gen = _tableGen;
        ushort color = 0;
        bool colored = false;

        Room(ref _glyphs, entries.Length * sizeof(GlyphInstance));
        int first = _glyphs.Used / sizeof(GlyphInstance), n = 0;
        var at = GlyphsAt();
        int bx0 = int.MaxValue, by0 = int.MaxValue, bx1 = int.MinValue, by1 = int.MinValue;
        ulong epoch = _touchEpoch;
        // An entry for every node the table has, so the loop indexes them unchecked.
        if (_atlas.Entries is null || _atlas.Entries.Length < nodes.Length) GlAtlas.EntryOf(ref _atlas, nodes.Length - 1);
        ref var node0 = ref MemoryMarshal.GetReference(nodes);
        ref var entry0 = ref MemoryMarshal.GetArrayDataReference(_atlas.Entries!);
        uint nodeCount = (uint)nodes.Length;
        for (int g = 0; g < entries.Length; g++)
        {
            ref readonly var e = ref entries[g];
            int index = e.Glyph.Node;
            if (index == 0 || (uint)index >= nodeCount || Unsafe.Add(ref node0, index).Gen != e.Glyph.Gen) { _atlas.Stale++; continue; }
            ref var entry = ref Unsafe.Add(ref entry0, index);
            if (entry.Gen != e.Glyph.Gen || (entry.Cell == 0 && Kept(entry.Box)))
            {
                // A miss: derived from the node, rasterised into a cell. When
                // every cell that could make room is drawn by a batch not yet
                // flushed, what is written so far is drawn, and the packer may
                // take any cell again.
                if (!Miss(fonts, e.Glyph, ref entry))
                {
                    Commit(first, n, bx0, by0, bx1, by1);
                    (bx0, by0, bx1, by1) = (int.MaxValue, int.MaxValue, int.MinValue, int.MinValue);
                    Full(index, ref entry);
                    Room(ref _glyphs, (entries.Length - g) * sizeof(GlyphInstance));
                    (first, n, epoch) = (_glyphs.Used / sizeof(GlyphInstance), 0, _touchEpoch);
                    at = GlyphsAt();
                }
            }
            if (entry.Box.Format == GlyphFormat.Empty) continue;
            int x = float.ConvertToIntegerNative<int>(MathF.Floor(e.Position.X + SubpixelBias)) + entry.Box.Left;
            int y = float.ConvertToIntegerNative<int>(MathF.Floor(e.Position.Y + 0.5f)) - entry.Box.Top;
            int w = entry.Box.Width, h = entry.Box.Height;
            if (x >= cx1 || y >= cy1 || x + w <= cx0 || y + h <= cy0) continue;
            if (entry.Cell == 0)
            {
                // Larger than a cell: drawn from a texture of its own, each time.
                Commit(first, n, bx0, by0, bx1, by1);
                (bx0, by0, bx1, by1) = (int.MaxValue, int.MaxValue, int.MinValue, int.MinValue);
                Big(fonts, e.Glyph, entry.Box, x, y, e.Color);
                Room(ref _glyphs, (entries.Length - g) * sizeof(GlyphInstance));
                (first, n) = (_glyphs.Used / sizeof(GlyphInstance), 0);
                at = GlyphsAt();
                if (gen != _tableGen) (clip, colored, gen) = (ClipRow(), false, _tableGen);
                continue;
            }
            if (!colored || e.Color.Argb != argb)
            {
                if (TableFull(1))
                {
                    // The table starts over: what is written so far is drawn first, with the rows it names.
                    Commit(first, n, bx0, by0, bx1, by1);
                    (bx0, by0, bx1, by1) = (int.MaxValue, int.MaxValue, int.MinValue, int.MinValue);
                    TableReset();
                    (clip, gen) = (ClipRow(), _tableGen);
                    Room(ref _glyphs, (entries.Length - g) * sizeof(GlyphInstance));
                    (first, n) = (_glyphs.Used / sizeof(GlyphInstance), 0);
                    at = GlyphsAt();
                }
                (argb, colored) = (e.Color.Argb, true);
                color = PaletteRow(argb);
            }
            if (entry.Touched != epoch) Touch(ref entry);
            // One 16-byte store into the mapped buffer.
            *at++ = new GlyphInstance
            {
                X = (short)x, Y = (short)y, AtlasX = entry.X, AtlasY = entry.Y,
                W = (byte)w, H = (byte)h, Color = color, Clip = clip,
            };
            n++;
            bx0 = Math.Min(bx0, x);
            by0 = Math.Min(by0, y);
            bx1 = Math.Max(bx1, x + w);
            by1 = Math.Max(by1, y + h);
        }
        Commit(first, n, bx0, by0, bx1, by1);
    }

    // Where the glyph stream's next instance goes in its mapping.
    private GlyphInstance* GlyphsAt() => (GlyphInstance*)(_glyphs.Map + (_glyphs.Used - _glyphs.MapStart));

    // A miss, out of the loop: the entry derived from the node and its raster
    // put in a cell. False when every cell that could make room is drawn by a
    // batch not yet flushed (Full then makes room).
    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool Miss(Fonts fonts, GlyphRef glyph, ref GlAtlasEntry entry) =>
        !GlAtlas.Derive(ref _atlas, _gl, fonts, glyph, ref entry) || GlAtlas.CellFor(ref _atlas, glyph.Node, ref entry);

    // Every cell that could make room is drawn by a batch not yet flushed:
    // what is written so far is drawn, the packer may take any cell again, and
    // the miss gets its cell.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void Full(int node, ref GlAtlasEntry entry)
    {
        _atlas.FullFlushes++;
        Flush();
        _atlas.Packer.Advance();
        _touchEpoch++;
        GlAtlas.CellFor(ref _atlas, node, ref entry);
    }

    // The entry's cell drawn this frame (once a frame): the packer keeps it.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void Touch(ref GlAtlasEntry entry)
    {
        _atlas.Packer.Touch(entry.Cell);
        entry.Touched = _touchEpoch;
    }

    // Whether a raster of the box is kept in a cell: it has pixels and fits one.
    private static bool Kept(in GlyphBox box) =>
        box.Format != GlyphFormat.Empty && box.Width <= ShelfPacker.MaxSide && box.Height <= ShelfPacker.MaxSide;

    // The glyph instances written since first become a batch, or join the last.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void Commit(int first, int n, int bx0, int by0, int bx1, int by1)
    {
        _glyphs.Used += n * sizeof(GlyphInstance);
        GlyphBatch(first, n, bx0, by0, bx1, by1);
    }

    // A glyph larger than any cell (#144, decided): rasterised into scratch
    // memory and uploaded into a texture of the renderer's, grown to the
    // largest, then drawn as a coverage cell. What came before is drawn first,
    // and the cell is drawn at once, so the next such glyph may overwrite it.
    private void Big(Fonts fonts, GlyphRef glyph, GlyphBox box, int x, int y, Rgba color)
    {
        Flush();
        using var scratch = Scratch.Begin();
        int bytesPerPixel = GlyphBox.BytesPerPixel(box.Format), row = box.Width * bytesPerPixel;
        var raster = scratch.Arena.Push<byte>(row * box.Height);
        if (!TextLayer.GlyphRasterInto(fonts, glyph, raster, row)) return;
        var coverage = raster;
        if (box.Format == GlyphFormat.Subpixel)
        {
            coverage = scratch.Arena.Push<byte>(box.Width * box.Height);
            for (int i = 0; i < coverage.Length; i++) coverage[i] = (byte)((raster[3 * i] + raster[3 * i + 1] + raster[3 * i + 2] + 1) / 3);
        }
        if (box.Width > _bigWidth || box.Height > _bigHeight || _bigTexture == 0)
        {
            (_bigWidth, _bigHeight) = (Math.Max(_bigWidth, (int)BitOperations.RoundUpToPowerOf2(box.Width)), Math.Max(_bigHeight, (int)BitOperations.RoundUpToPowerOf2(box.Height)));
            _bigTexture = Remake(_bigTexture, GL_R8, _bigWidth, _bigHeight, GL_RED, GL_UNSIGNED_BYTE, GL_NEAREST);
        }
        _gl.glBindTexture(GL_TEXTURE_2D, _bigTexture);
        _gl.glPixelStorei(GL_UNPACK_ALIGNMENT, 1);
        fixed (byte* p = coverage) _gl.glTexSubImage2D(GL_TEXTURE_2D, 0, 0, 0, box.Width, box.Height, GL_RED, GL_UNSIGNED_BYTE, p);
        _gl.glPixelStorei(GL_UNPACK_ALIGNMENT, 4);

        ushort clip = ClipRow();
        ref var batch = ref ShapeBatch(x, y, x + box.Width, y + box.Height, _bigTexture | NearestBit, 0, out int slot, out _);
        var s = NewShape(ref batch);
        (s->X0, s->Y0, s->X1, s->Y1) = (x, y, x + box.Width, y + box.Height);
        s->Rx = s->Ry = s->Stroke = s->Soft = default;
        s->Color = Bytes(color);
        s->Kind = GlShaders.KindCell;
        s->Clip = clip;
        s->Paint = 0;
        s->Transform = 0;
        (s->U0, s->V0, s->U1, s->V1) = (0, 0, (ushort)box.Width, (ushort)box.Height);
        s->Extra = (uint)slot << 16;
        Flush();
    }

    // ── Paths ────────────────────────────────────────────────────────────────

    // A path, as the path module covers it (#144, section 9): the draw list's
    // path, its fill rule (non-zero: the list carries no other), the paint's
    // stroke and the transform go in; a coverage cell comes out, drawn with the
    // paint, blurred first by the paint's mask blur (section 10).
    private void Path(in DrawOp op, DrawList list)
    {
        var input = new PathInput { Stroke = StrokeOf(op), Transform = _state.Matrix };
        if (op.Resource >= 0) input.Kept = list.PathAt(op.Resource);
        else
        {
            input.Verbs = list.Verbs.Slice(op.Start, op.Count);
            input.Args = list.Floats.Slice(op.Start2, op.Count2);
        }
        Covered(ref input, op, list);
    }

    // A dashed line (section 4: the path module's), as a path from its start,
    // moved there by the transform: every dashed line of one length and angle
    // is one fan, wherever it is.
    private void DashedLine(float ax, float ay, float bx, float by, in DrawOp op, DrawList list)
    {
        ReadOnlySpan<PathVerb> verbs = [PathVerb.Move, PathVerb.Line];
        Span<float> args = [0f, 0f, bx - ax, by - ay];
        var stroke = StrokeOf(op);
        (stroke.Style, stroke.Dashed) = (PaintStyle.Stroke, true);
        var input = new PathInput { Verbs = verbs, Args = args, Stroke = stroke, Transform = Matrix3x2.CreateTranslation(ax, ay) * _state.Matrix };
        Covered(ref input, op, list);
    }

    // A dashed border (section 4: the path module's): the rect's outline,
    // clockwise from its top-left, each corner a quarter of its ellipse, as a
    // path from the top-left corner moved there by the transform.
    private void DashedRect(float x0, float y0, float x1, float y1, float rx, float ry, in DrawOp op, DrawList list)
    {
        Clamp(x0, y0, x1, y1, ref rx, ref ry);
        float w = x1 - x0, h = y1 - y0;
        Span<PathVerb> verbs = stackalloc PathVerb[10];
        Span<float> args = stackalloc float[38];
        int v = 0, a = 0;
        if (rx > 0f)
        {
            Verb(verbs, ref v, args, ref a, PathVerb.Move, rx, 0f);
            Verb(verbs, ref v, args, ref a, PathVerb.Line, w - rx, 0f);
            Corner(verbs, ref v, args, ref a, rx, ry, w, ry);
            Verb(verbs, ref v, args, ref a, PathVerb.Line, w, h - ry);
            Corner(verbs, ref v, args, ref a, rx, ry, w - rx, h);
            Verb(verbs, ref v, args, ref a, PathVerb.Line, rx, h);
            Corner(verbs, ref v, args, ref a, rx, ry, 0f, h - ry);
            Verb(verbs, ref v, args, ref a, PathVerb.Line, 0f, ry);
            Corner(verbs, ref v, args, ref a, rx, ry, rx, 0f);
        }
        else
        {
            Verb(verbs, ref v, args, ref a, PathVerb.Move, 0f, 0f);
            Verb(verbs, ref v, args, ref a, PathVerb.Line, w, 0f);
            Verb(verbs, ref v, args, ref a, PathVerb.Line, w, h);
            Verb(verbs, ref v, args, ref a, PathVerb.Line, 0f, h);
        }
        verbs[v++] = PathVerb.Close;
        var input = new PathInput { Verbs = verbs[..v], Args = args[..a], Stroke = StrokeOf(op), Transform = Matrix3x2.CreateTranslation(x0, y0) * _state.Matrix };
        Covered(ref input, op, list);

        static void Verb(Span<PathVerb> verbs, ref int v, Span<float> args, ref int a, PathVerb verb, float x, float y)
        {
            verbs[v++] = verb;
            (args[a], args[a + 1]) = (x, y);
            a += 2;
        }

        // A clockwise quarter of the corner's ellipse, to (x, y): an SVG arc, small, sweeping.
        static void Corner(Span<PathVerb> verbs, ref int v, Span<float> args, ref int a, float rx, float ry, float x, float y)
        {
            verbs[v++] = PathVerb.Arc;
            (args[a], args[a + 1], args[a + 2], args[a + 3], args[a + 4], args[a + 5], args[a + 6]) = (rx, ry, 0f, 0f, 1f, x, y);
            a += 7;
        }
    }

    // The paint's stroke as the path module takes it; a fill's is the zero stroke.
    private static PathStroke StrokeOf(in DrawOp op)
    {
        var p = op.Paint;
        if (p.Style == PaintStyle.Fill) return default;
        return new PathStroke
        {
            Style = p.Style, Width = p.StrokeWidth, Cap = p.StrokeCap, Join = p.StrokeJoin,
            Dashed = op.Dashed && p.Style == PaintStyle.Stroke, Dash = op.Dash,
        };
    }

    // The input's coverage cell, drawn with the op's paint: one shape instance
    // of the cell kind over its device rect, the paint's gradient in device px.
    // What the input may cover is the clip within the framebuffer, grown by a
    // mask blur's reach: a path larger than a cell is covered only there. A
    // transient cell is drawn at once, as the module's next one overwrites it.
    // With a mask blur (section 10), the cell is blurred into a pooled target
    // grown by the blur's reach, and that is drawn in its place, sampled
    // between its texels (a halved blur's result is drawn scaled up). Sigma is
    // mapped through the transform as a rect's shadow is.
    private void Covered(ref PathInput input, in DrawOp op, DrawList list)
    {
        float sigma = op.MaskBlurSigma > 0f ? op.MaskBlurSigma * _state.Scale : 0f;
        int reach = sigma > 0f && float.IsFinite(sigma) ? (int)MathF.Ceiling(3f * MathF.Min(sigma, 532f)) : 0;
        var (fx, fy, fw, fh) = FramebufferRect();
        int vx0 = Math.Max(fx, (int)MathF.Floor(_state.ClipX0)), vy0 = Math.Max(fy, (int)MathF.Floor(_state.ClipY0));
        int vx1 = Math.Min(fx + fw, (int)MathF.Ceiling(_state.ClipX1)), vy1 = Math.Min(fy + fh, (int)MathF.Ceiling(_state.ClipY1));
        if (vx1 <= vx0 || vy1 <= vy0) return;
        input.Visible = new PixelRect(vx0 - reach, vy0 - reach, vx1 + reach, vy1 + reach);
        long renders = _paths.Renders;
        var cell = PathModule.PathCoverage(ref _paths, _gl, input);
        if (_paths.Renders != renders) BindFramebuffer();   // the module drew into its own target
        if (cell.W <= 0 || cell.H <= 0) return;

        var paint = op.Paint;
        int flags = paint.IsAntialias ? 0 : GlShaders.FlagAliased;
        uint texture = cell.Texture | NearestBit;
        int x0 = cell.X, y0 = cell.Y, x1 = cell.X + cell.W, y1 = cell.Y + cell.H;
        int u0 = cell.U, v0 = cell.V, u1 = cell.U + cell.W, v1 = cell.V + cell.H;
        bool transient = cell.Transient;
        var plan = reach > 0 ? BlurPlanFor(sigma, cell.W, cell.H) : default;
        if (plan.Step != 0)
        {
            int result = BlurredTexture(plan, GlShaders.KindCell, texture, 0, 0, 0, cell.U, cell.V, cell.W, cell.H);
            texture = FrameList<RenderTarget>.Span(_targets)[result].Texture;
            flags |= GlShaders.FlagFiltered;
            // The cell grown by the pad, less one texel of the halved result (nothing is in it); a target's rows are bottom up.
            (x0, y0) = (cell.X - plan.Pad + plan.Step, cell.Y - plan.Pad + plan.Step);
            (x1, y1) = (x0 + plan.Width - 2 * plan.Step, y0 + plan.Height - 2 * plan.Step);
            (u0, v0, u1, v1) = (1, plan.Height / plan.Step - 1, plan.Width / plan.Step - 1, 1);
            transient = false;      // drawn into the target already
            GiveBack(result);
        }

        if (TableFull(4)) TableReset();   // the gradient's row and the clip's, in one table
        ushort ramp = 0;
        uint extra = 0;
        if (op.Shading is { Present: true, ColorCount: > 0 } shading)
        {
            flags |= shading.Type == GradientType.Radial ? GlShaders.FlagRadial : GlShaders.FlagLinear;
            ramp = Ramp(shading, list);
            extra = GradientRow(shading, device: true);
        }
        ushort clip = ClipRow();
        ref var batch = ref ShapeBatch(x0, y0, x1, y1, texture, 0, out int slot, out _);
        var s = NewShape(ref batch);
        (s->X0, s->Y0, s->X1, s->Y1) = (x0, y0, x1, y1);
        s->Rx = s->Ry = s->Stroke = s->Soft = default;
        s->Color = Bytes(paint.Color);
        s->Kind = (ushort)(GlShaders.KindCell | flags << 8);
        s->Clip = clip;
        s->Paint = ramp;
        s->Transform = 0;
        (s->U0, s->V0, s->U1, s->V1) = ((ushort)u0, (ushort)v0, (ushort)u1, (ushort)v1);
        s->Extra = extra | (uint)slot << 16;
        if (transient) Flush();
    }

    /// <summary>Drops the path module's fans and cells: every path is flattened and covered again. Changes nothing but speed.</summary>
    internal void DropPaths() => PathModule.DropAll(ref _paths);


    // ── Clear ────────────────────────────────────────────────────────────────

    // Fills the framebuffer drawn into now (the window's, or a layer's),
    // ignoring the clip: what is drawn before it is drawn first. The clear
    // itself waits until something is drawn after it (IssueClear), so an
    // opaque rect over the whole framebuffer that comes next replaces it
    // rather than clearing twice.
    private void Clear(Rgba c)
    {
        Flush();
        (_clearPending, _clearColor) = (true, c);
    }

    private bool _clearPending;     // a clear asked for and not yet made, of the framebuffer bound now
    private Rgba _clearColor;

    private void IssueClear()
    {
        if (!_clearPending) return;
        _clearPending = false;
        var linear = SrgbTables.Linear;
        float a = _clearColor.A / 255f;
        _gl.glClearColor(linear[_clearColor.R] * a, linear[_clearColor.G] * a, linear[_clearColor.B] * a, a);
        _gl.glClear(GL_COLOR_BUFFER_BIT | GL_STENCIL_BUFFER_BIT);
    }

    /// <summary>Drops the glyph atlas: every glyph is rasterised again. Changes nothing but speed.</summary>
    internal void DropGlyphAtlas() => GlAtlas.Drop(ref _atlas, _gl);

    /// <summary>GL's error flag, read and cleared: for the tests.</summary>
    internal uint GlError() => GlFunctions.Loaded(_gl) ? _gl.glGetError() : GL_NO_ERROR;

    /// <summary>The instance buffers' sizes in bytes: for the tests.</summary>
    internal (int Shapes, int Glyphs) StreamCapacities => (_shapes.Capacity, _glyphs.Capacity);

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
            var targets = FrameList<RenderTarget>.Span(_targets);
            for (int t = 1; t < targets.Length; t++) DeleteTarget(ref targets[t]);
            GlAtlas.Dispose(ref _atlas, _gl);
            if (_paths.Program != 0) _gl.glDeleteProgram(_paths.Program);
            PathModule.Dispose(ref _paths, _gl);
            Unmap(ref _shapes);
            Unmap(ref _glyphs);
            foreach (uint b in (uint[])[_shapes.Buffer, _glyphs.Buffer])
            {
                uint buffer = b;
                if (buffer != 0) _gl.glDeleteBuffers(1, &buffer);
            }
            uint table = _tableBuffer;
            if (table != 0) _gl.glDeleteBuffers(1, &table);
            foreach (uint t in (uint[])[_rampTexture, _bigTexture])
            {
                uint texture = t;
                if (texture != 0) _gl.glDeleteTextures(1, &texture);
            }
            foreach (uint s in (uint[])[_linear, _nearest])
            {
                uint sampler = s;
                if (sampler != 0) _gl.glDeleteSamplers(1, &sampler);
            }
            foreach (uint a in (uint[])[_shapeArray, _glyphArray])
            {
                uint array = a;
                if (array != 0) _gl.glDeleteVertexArrays(1, &array);
            }
            if (_shapeProgram != 0) _gl.glDeleteProgram(_shapeProgram);
            if (_glyphProgram != 0) _gl.glDeleteProgram(_glyphProgram);
            DisposeBlur();
        }
        (_shapes, _glyphs) = (default, default);
        (_tableBuffer, _rampTexture, _bigTexture, _linear, _nearest, _shapeArray, _glyphArray, _shapeProgram, _glyphProgram) = (0, 0, 0, 0, 0, 0, 0, 0, 0);
        FrameList<Vector4>.Release(ref _table);
        FrameList<uint>.Release(ref _ramp);
        FrameList<Batch>.Release(ref _batches);
        FrameList<DrawState>.Release(ref _stack);
        FrameList<OpenLayer>.Release(ref _layers);
        FrameList<RenderTarget>.Release(ref _targets);
        (_usedFirst, _usedLast, _pooledFirst, _pooledLast, _deadFirst) = (0, 0, 0, 0, 0);
    }
}

/// <summary>
/// One instance buffer: its GL buffer, the bytes an instance takes, its size,
/// how many bytes this frame has written, and the mapping being written (from
/// <see cref="MapStart"/>; null while unmapped). The renderer's.
/// </summary>
internal unsafe struct InstanceStream
{
    public uint Buffer;
    public int Stride;
    public int Capacity;    // bytes; the largest frame's so far, doubled when outgrown
    public int Allocated;   // bytes of storage the GL buffer has: Capacity once a mapping has caught up with a growth
    public int Used;        // bytes written since the frame's start (or the orphaning that last grew it)
    public int MapStart;    // the buffer's byte Map points at
    public byte* Map;
}

/// <summary>An app's texture on the GL renderer: its GL name and what it was made as.</summary>
internal sealed class GlTexture
{
    public uint Name;
    public TextureFormat Format;
    public TextureKind Kind;
    public int Width, Height;
}

/// <summary>The sRGB transfer function as a table: a byte's value in linear light, 0 to 1.</summary>
internal static class SrgbTables
{
    public static readonly float[] Linear = Make();

    private static float[] Make()
    {
        var t = new float[256];
        for (int i = 0; i < 256; i++)
        {
            float c = i / 255f;
            t[i] = c <= 0.04045f ? c / 12.92f : MathF.Pow((c + 0.055f) / 1.055f, 2.4f);
        }
        return t;
    }
}

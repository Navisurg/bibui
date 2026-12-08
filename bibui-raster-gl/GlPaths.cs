using System.IO.Hashing;
using System.Numerics;
using System.Runtime.InteropServices;
using Bibui.Core;
using Bibui.Core.Draw;
using Bibui.Gl;
using Bibui.Stdlib;
using static Bibui.Gl.GlFunctions;
using Dasher = Bibui.Raster.Managed.Dasher;
using DashResult = Bibui.Raster.Managed.DashResult;
using FillRule = Bibui.Raster.Managed.FillRule;
using MConic = Bibui.Raster.Managed.Conic;
using MDash = Bibui.Raster.Managed.DashPattern;
using MPaint = Bibui.Raster.Managed.Paint;
using MPath = Bibui.Raster.Managed.Path;
using MStyle = Bibui.Raster.Managed.PaintStyle;
using MVerb = Bibui.Raster.Managed.PathVerb;
using PathStroker = Bibui.Raster.Managed.PathStroker;

namespace Bibui.Raster.Gl;

/// <summary>
/// One path, as the path module takes it (#144, section 9): the path as the
/// draw list carries it, its fill rule, its stroke and the transform in force,
/// and the device pixels drawn into. Nothing of the renderer.
/// </summary>
internal ref struct PathInput
{
    public VectorPath? Kept;                // a kept path: its Id keys the cache, its verbs and args are the path
    public ReadOnlySpan<PathVerb> Verbs;    // else a payload path's verbs and args, keyed by their content
    public ReadOnlySpan<float> Args;
    public FillRule Rule;                   // how a fill's contours enclose; a stroke's outline is always non-zero
    public PathStroke Stroke;               // the zero stroke: a fill
    public Matrix3x2 Transform;             // local to device: its linear part sets the flattening, its translation where the cell lands
    public PixelRect Visible;               // the device px drawn into: a path larger than a cell is covered only there
}

/// <summary>
/// How a path is stroked, in local px: the zero stroke is a fill. A width of
/// 0 is a hairline, a device pixel wide; so is a stroke that maps to less,
/// with its coverage scaled by its width, as Skia draws one.
/// </summary>
internal struct PathStroke
{
    public PaintStyle Style;                // Fill (0), Stroke, or StrokeAndFill
    public float Width;
    public StrokeCap Cap;
    public StrokeJoin Join;
    public float Miter;                     // 0: the default, 4
    public bool Dashed;                     // only a Stroke is dashed
    public DashPattern Dash;
}

/// <summary>
/// What the path module gives for a path: a cell of R8 coverage, drawn by the
/// rect program like a glyph's, with the op's paint. The zero cell (no size)
/// draws nothing. A transient cell (a path larger than a cell, or a page with
/// no cell to spare in this frame) is valid until the next
/// <see cref="PathModule.PathCoverage"/>: it is drawn, and flushed, first.
/// </summary>
internal struct CoverageCell
{
    public uint Texture;                    // R8: the module's page, or its transient texture
    public int X, Y, W, H;                  // device px
    public int U, V;                        // its top-left texel
    public bool Transient;
}

/// <summary>
/// The GL renderer's path module (#144, section 9). All of path drawing is
/// <see cref="PathCoverage"/>: a path in, a coverage cell out. The rest of the
/// renderer knows only that a path became a cell; swapping the method (CPU
/// masks, another GPU technique) changes this file.
///
/// <para><b>Stencil-then-cover, into a cell.</b> A path is flattened on the CPU
/// to a quarter of a device pixel, a stroke first expanded to its outline by
/// the managed rasterizer's stroker and dasher. Each contour is a triangle fan
/// from its first point. The fans are drawn into the stencil of a 4×
/// multisampled R8 target with colour writes off (even-odd by inverting,
/// non-zero by incrementing front faces and decrementing back faces); one quad
/// over the cell then writes coverage where the stencil is not 0, and the
/// target is resolved with <c>glBlitFramebuffer</c>: in place, into a
/// single-sampled texture of its size (GLES 3.0 resolves only to the same
/// rectangle), then copied into the cell. The antialiasing is the
/// multisampling's.</para>
///
/// <para><b>The cache, keyed by the path and its flattening scale</b> (S4).
/// A fan's key is the path (a kept path's <see cref="VectorPath.Id"/>, a
/// payload's 128-bit content hash), the transform's scale quantised to 1/64,
/// the stroke and the fill rule: everything its vertices are made from. They
/// live in one vertex buffer of the module's, in a block of a power-of-two
/// size from a free list per size. A fan's cells are keyed further by the
/// transform's linear part and the translation's quarter pixel, as a glyph's
/// by its phase, and live on a page of their own, cut by
/// <see cref="ShelfPacker"/>. An unchanged path at the same transform, up to a
/// whole-pixel move, is not drawn again: it is one instance, as a glyph is.
/// Dropping the cache changes nothing but time (<see cref="DropAll"/>).</para>
///
/// <para><b>Memory</b> (M4, M5). Fans, cells and vertex blocks are nodes on
/// lists that grow and never shrink, reused through free lists; the key table
/// is on an arena of the module's; a build's vertices are staged on a list
/// emptied after it, and its paths are the module's, rewound for each. A fan unused for <see cref="KeepFrames"/> frames is dropped
/// at a frame's end, and a fan not drawn this frame gives its block up when the
/// buffer is at its budget and needs one. A cell is dropped when the page needs
/// its room (the packer's least recently used), with its fan, or when its fan
/// holds <see cref="CellsPerFan"/> others. Nothing is full: past the budget
/// the buffer grows, and a cell the page cannot give this frame is drawn
/// through the transient texture.</para>
///
/// <para><b>GL objects</b>, all the module's, made in <see cref="Make"/> or at
/// first use and deleted in <see cref="Dispose"/>: the stencil program (the
/// renderer's to compile), a vertex array and the vertex buffer, the
/// multisampled target (two renderbuffers, grown to the largest tile, at most
/// <see cref="TileSide"/> a side) and its resolve texture, the page (an R8 texture of
/// <see cref="PageSide"/>²) and the transient texture (R8, grown to the
/// largest region drawn), each with its framebuffer. Used on the renderer's
/// thread, between its frame's start and end.</para>
/// </summary>
internal unsafe struct PathModule
{
    public const int PageSide = 1024;
    public const int TileSide = 512;
    public const ulong KeepFrames = 120;
    public const int CellsPerFan = 16;   // every quarter-pixel phase of one transform

    /// <summary>How far a flattened curve may be from the curve, in device px.</summary>
    public const float Tolerance = 0.25f;

    // ── GL objects ───────────────────────────────────────────────────────────

    public uint Program;
    public int LinearAt, OffsetAt, CoverAt;             // the program's uniforms
    public uint Array, Vertices;                        // the fans' vertex array and buffer: two floats a vertex, local px
    public int VertexCapacity, VertexTail;              // vertices: the buffer's, and the first never handed out
    public int VertexBudget;                            // past it, fans not drawn this frame give their blocks up before the buffer grows
    public int Samples;                                 // the target's: 4, or what the context has
    public uint Target, TargetColor, TargetStencil;     // the multisampled target: a framebuffer and its renderbuffers
    public uint Resolved, ResolvedFramebuffer;          // the target resolved in place: R8, its size
    public int TargetWidth, TargetHeight;
    public uint Page, PageFramebuffer;                  // the cells' page, R8, made at the first cell
    public ShelfPacker Packer;                          // its cells, made with it
    public uint Transient, TransientFramebuffer;        // the transient texture, R8, made at the first transient cell
    public int TransientWidth, TransientHeight, MaxTextureSize;

    // ── The cache ────────────────────────────────────────────────────────────

    public FrameList<PathFan> Fans;                     // node 0 is nil
    public int FanFirst, FanLast;                       // live fans, least recently drawn first
    public int FanFree;
    public FrameList<PathCell> Cells;                   // node 0 is nil
    public int CellFree;
    public FrameList<VertexBlock> Blocks;               // node 0 is nil; a block is a fan's or on its size's free list
    public int[] FreeBlocks;                            // by size class (log2 of its vertices): the first free block
    public Arena TableArena;                            // the key table's slots: 64 MiB of address space, touched as it grows
    public NodeHashTable Table;                         // a fan's key to its node
    public FrameList<Vector2> Staging;                  // a build's vertices, emptied after the upload
    public ulong Frame;

    // The managed rasterizer's stroker and dasher, and the paths a build reads
    // and writes: made once, rewound for each build, so a build allocates
    // nothing once they have grown. Added paths are built into Added, by depth.
    public MPath Source, Dashed, Stroked;
    public MPath[] Added;
    public PathStroker Stroker;
    public Dasher Dasher;

    // Counted for the tests and the benchmark: fans built, cells covered,
    // stencil passes (a generation the renderer compares, S6), transient cells,
    // cells taken back, fans dropped, buffer growths.
    public long FanMisses, CellMisses, Renders, Transients, CellDrops, FanDrops, BufferGrows;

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

    // ── Life ─────────────────────────────────────────────────────────────────

    /// <summary>The module on <paramref name="gl"/>'s context, drawing with <paramref name="program"/>, its stencil program.</summary>
    public static unsafe void Make(ref PathModule m, in GlFunctions gl, uint program)
    {
        m.Program = program;
        m.LinearAt = Uniform(gl, program, "u_linear\0"u8);
        m.OffsetAt = Uniform(gl, program, "u_offset\0"u8);
        m.CoverAt = Uniform(gl, program, "u_cover\0"u8);
        int max;
        gl.glGetIntegerv(GL_MAX_SAMPLES, &max);
        m.Samples = Math.Clamp(max, 0, 4);
        gl.glGetIntegerv(GL_MAX_TEXTURE_SIZE, &max);
        m.MaxTextureSize = max;
        m.VertexBudget = 1 << 19;   // 4 MiB of vertices

        uint a;
        gl.glGenVertexArrays(1, &a);
        m.Array = a;
        gl.glGenBuffers(1, &a);
        m.Vertices = a;
        m.VertexCapacity = 4096;
        gl.glBindVertexArray(m.Array);
        gl.glBindBuffer(GL_ARRAY_BUFFER, m.Vertices);
        gl.glBufferData(GL_ARRAY_BUFFER, m.VertexCapacity * 8, null, GL_DYNAMIC_DRAW);
        gl.glEnableVertexAttribArray(0);
        gl.glVertexAttribPointer(0, 2, GL_FLOAT, 0, 8, null);
        gl.glBindVertexArray(0);

        FrameList<PathFan>.Push(ref m.Fans);
        FrameList<PathCell>.Push(ref m.Cells);
        FrameList<VertexBlock>.Push(ref m.Blocks);
        m.FreeBlocks = new int[32];
        m.TableArena = Arena.Create(64u << 20);
        m.Table = NodeHashTable.Create(m.TableArena);
        (m.Source, m.Dashed, m.Stroked, m.Added) = (new MPath(), new MPath(), new MPath(), []);
        (m.Stroker, m.Dasher) = (new PathStroker(), new Dasher());
    }

    private static unsafe int Uniform(in GlFunctions gl, uint program, ReadOnlySpan<byte> name)
    {
        fixed (byte* n = name) return gl.glGetUniformLocation(program, n);
    }

    /// <summary>A frame starts: cells drawn before it may be taken again.</summary>
    public static void BeginFrame(ref PathModule m, ulong frame)
    {
        m.Frame = frame;
        m.Packer.Advance();
    }

    /// <summary>A frame has been drawn: fans no frame has drawn for <see cref="KeepFrames"/> frames are dropped.</summary>
    public static void EndFrame(ref PathModule m)
    {
        while (m.FanFirst != 0 && m.Frame - FrameList<PathFan>.Span(m.Fans)[m.FanFirst].LastFrame > KeepFrames)
            DropFan(ref m, m.FanFirst);
    }

    /// <summary>
    /// Drops every fan and cell: the next frame builds and covers each path
    /// again, into the same GL objects. Changes nothing but time (S4).
    /// Between frames only.
    /// </summary>
    public static void DropAll(ref PathModule m)
    {
        while (m.FanFirst != 0) DropFan(ref m, m.FanFirst);
    }

    /// <summary>Deletes the module's GL objects and frees its memory; the program is the renderer's to delete.</summary>
    public static unsafe void Dispose(ref PathModule m, in GlFunctions gl)
    {
        foreach (uint o in (uint[])[m.Page, m.Transient, m.Resolved])
        {
            uint texture = o;
            if (texture != 0) gl.glDeleteTextures(1, &texture);
        }
        foreach (uint o in (uint[])[m.Target, m.PageFramebuffer, m.TransientFramebuffer, m.ResolvedFramebuffer])
        {
            uint framebuffer = o;
            if (framebuffer != 0) gl.glDeleteFramebuffers(1, &framebuffer);
        }
        foreach (uint o in (uint[])[m.TargetColor, m.TargetStencil])
        {
            uint renderbuffer = o;
            if (renderbuffer != 0) gl.glDeleteRenderbuffers(1, &renderbuffer);
        }
        uint vertices = m.Vertices, array = m.Array;
        if (vertices != 0) gl.glDeleteBuffers(1, &vertices);
        if (array != 0) gl.glDeleteVertexArrays(1, &array);
        m.Packer.Release();
        FrameList<PathFan>.Release(ref m.Fans);
        FrameList<PathCell>.Release(ref m.Cells);
        FrameList<VertexBlock>.Release(ref m.Blocks);
        m.TableArena.Release();
        FrameList<Vector2>.Release(ref m.Staging);
        m = default;
    }

    // ── The one function ─────────────────────────────────────────────────────

    /// <summary>
    /// The coverage of <paramref name="input"/>, as a cell to draw with the
    /// op's paint; the zero cell when it covers nothing that is visible. A
    /// cached cell costs a key, a lookup and a touch; a miss flattens (if its
    /// fan is new) and covers it with the stencil, which binds the module's
    /// own framebuffer: the caller binds its own again when
    /// <see cref="Renders"/> has changed.
    /// </summary>
    public static CoverageCell PathCoverage(ref PathModule m, in GlFunctions gl, in PathInput input)
    {
        // ---- The transform: what flattening depends on, and where the cell lands ----

        var t = input.Transform;
        float scale = MathF.Max(MathF.Sqrt(t.M11 * t.M11 + t.M12 * t.M12), MathF.Sqrt(t.M21 * t.M21 + t.M22 * t.M22));
        if (!(scale > 0f) || !float.IsFinite(scale + t.M31 + t.M32) || MathF.Abs(t.M31) > 1e7f || MathF.Abs(t.M32) > 1e7f) return default;
        if (input.Visible.Width <= 0 || input.Visible.Height <= 0) return default;
        int scale64 = (int)MathF.Max(1f, MathF.Min(MathF.Round(scale * 64f), 1 << 24));

        // ---- The fan: found by its key, else built ----

        int fan = FanFor(ref m, gl, input, scale64);
        if (fan == 0) return default;
        ref var f = ref FrameList<PathFan>.Span(m.Fans)[fan];
        if (f.Count == 0) return default;

        // ---- Where its cell lands: the translation's whole pixel, its quarter pixel, the fan's bounds ----

        float qx = MathF.Round(t.M31 * 4f) * 0.25f, qy = MathF.Round(t.M32 * 4f) * 0.25f;
        int wx = (int)MathF.Floor(qx), wy = (int)MathF.Floor(qy);
        float sx = qx - wx, sy = qy - wy;
        float bx0 = float.MaxValue, by0 = float.MaxValue, bx1 = float.MinValue, by1 = float.MinValue;
        for (int c = 0; c < 4; c++)
        {
            float lx = (c & 1) == 0 ? f.X0 : f.X1, ly = (c & 2) == 0 ? f.Y0 : f.Y1;
            float dx = lx * t.M11 + ly * t.M21 + sx, dy = lx * t.M12 + ly * t.M22 + sy;
            (bx0, by0, bx1, by1) = (MathF.Min(bx0, dx), MathF.Min(by0, dy), MathF.Max(bx1, dx), MathF.Max(by1, dy));
        }
        if (!float.IsFinite(bx0 + by0 + bx1 + by1) || bx1 - bx0 > 1e6f || by1 - by0 > 1e6f) return default;
        int ox = (int)MathF.Floor(bx0), oy = (int)MathF.Floor(by0);
        int w = (int)MathF.Ceiling(bx1) - ox, h = (int)MathF.Ceiling(by1) - oy;
        if (w <= 0 || h <= 0) return default;
        var visible = input.Visible;
        if (wx + ox >= visible.Right || wy + oy >= visible.Bottom || wx + ox + w <= visible.Left || wy + oy + h <= visible.Top) return default;
        int phase = (int)(sx * 4f) | (int)(sy * 4f) << 2;

        // ---- A cell of the page: found among the fan's, else covered into one ----

        if (m.Page == 0) MakePage(ref m, gl);
        if (m.Packer.Holds(w, h))
        {
            var cells = FrameList<PathCell>.Span(m.Cells);
            for (int c = f.FirstCell; c != 0; c = cells[c].Next)
            {
                ref var cell = ref cells[c];
                if (cell.Phase != phase || cell.M11 != t.M11 || cell.M12 != t.M12 || cell.M21 != t.M21 || cell.M22 != t.M22) continue;
                if (c != f.FirstCell)
                {
                    Dll.Remove(cells, ref f.FirstCell, ref f.LastCell, c);
                    PushFront(cells, ref f.FirstCell, ref f.LastCell, c);
                }
                m.Packer.Touch(cell.Packed);
                cell.LastFrame = m.Frame;
                return new CoverageCell { Texture = m.Page, X = wx + cell.X, Y = wy + cell.Y, W = cell.W, H = cell.H, U = cell.U, V = cell.V };
            }
            int made = CellFor(ref m, fan, w, h);
            if (made != 0)
            {
                m.CellMisses++;
                ref var cell = ref FrameList<PathCell>.Span(m.Cells)[made];
                (cell.M11, cell.M12, cell.M21, cell.M22, cell.Phase) = (t.M11, t.M12, t.M21, t.M22, phase);
                (cell.X, cell.Y, cell.W, cell.H) = (ox, oy, w, h);
                var at = m.Packer.Cell(cell.Packed);
                (cell.U, cell.V) = (at.X, at.Y);
                f = ref FrameList<PathFan>.Span(m.Fans)[fan];
                Cover(ref m, gl, fan, t, sx - ox, sy - oy, w, h, m.PageFramebuffer, at.X, at.Y);
                return new CoverageCell { Texture = m.Page, X = wx + ox, Y = wy + oy, W = w, H = h, U = at.X, V = at.Y };
            }
        }

        // ---- Else the transient texture: the visible part only, in tiles ----

        int rx0 = Math.Max(wx + ox, visible.Left), ry0 = Math.Max(wy + oy, visible.Top);
        int rw = Math.Min(Math.Min(wx + ox + w, visible.Right) - rx0, m.MaxTextureSize);
        int rh = Math.Min(Math.Min(wy + oy + h, visible.Bottom) - ry0, m.MaxTextureSize);
        if (rw <= 0 || rh <= 0) return default;
        m.Transients++;
        if (rw > m.TransientWidth || rh > m.TransientHeight) GrowTransient(ref m, gl, rw, rh);
        for (int ty = 0; ty < rh; ty += TileSide)
            for (int tx = 0; tx < rw; tx += TileSide)
                Cover(ref m, gl, fan, t, wx + sx - (rx0 + tx), wy + sy - (ry0 + ty), Math.Min(TileSide, rw - tx), Math.Min(TileSide, rh - ty),
                    m.TransientFramebuffer, tx, ty);
        return new CoverageCell { Texture = m.Transient, X = rx0, Y = ry0, W = rw, H = rh, Transient = true };
    }

    // ── Fans ─────────────────────────────────────────────────────────────────

    // The fan of the input at the scale: found under its key and checked
    // against all of it, else a new node, built and uploaded (a node whose
    // path draws nothing has no vertices). Drawn this frame: the most recent.
    private static int FanFor(ref PathModule m, in GlFunctions gl, in PathInput input, int scale64)
    {
        int keptId = input.Kept is { } kept ? kept.Id : -1;
        UInt128 content = 0;
        if (keptId < 0)
        {
            if (input.Verbs.IsEmpty) return 0;
            ulong verbs = XxHash3.HashToUInt64(MemoryMarshal.AsBytes(input.Verbs));
            content = XxHash128.HashToUInt128(MemoryMarshal.AsBytes(input.Args), (long)verbs);
        }
        var stroke = input.Stroke;
        if (stroke.Style == PaintStyle.Fill) stroke = default;
        else if (!stroke.Dashed || stroke.Style != PaintStyle.Stroke) (stroke.Dashed, stroke.Dash) = (false, default);
        var rule = stroke.Style == PaintStyle.Fill ? input.Rule : FillRule.NonZero;
        ulong key = KeyOf(keptId, content, scale64, stroke, rule);

        int found = NodeHashTable.NodeFromKey(m.Table, key);
        if (found != 0)
        {
            ref var hit = ref FrameList<PathFan>.Span(m.Fans)[found];
            if (hit.KeptId == keptId && hit.Content == content && hit.Scale64 == scale64 && hit.Rule == rule && Same(hit.Stroke, stroke))
            {
                Touch(ref m, found);
                return found;
            }
        }

        // A miss (or a key another fan holds, which this one now takes).
        m.FanMisses++;
        int fan = Sll.Pop(FrameList<PathFan>.Span(m.Fans), ref m.FanFree);
        if (fan == 0)
        {
            FrameList<PathFan>.Push(ref m.Fans);
            fan = m.Fans.Count - 1;
        }
        var fans = FrameList<PathFan>.Span(m.Fans);
        fans[fan] = new PathFan
        {
            Key = key, KeptId = keptId, Content = content, Scale64 = scale64, Stroke = stroke, Rule = rule,
            LastFrame = m.Frame,
        };
        Dll.PushBack(fans, ref m.FanFirst, ref m.FanLast, fan);
        NodeHashTable.Set(ref m.Table, key, fan);
        Build(ref m, gl, fan, input, scale64 / 64f);
        return fan;
    }

    private static void Touch(ref PathModule m, int fan)
    {
        var fans = FrameList<PathFan>.Span(m.Fans);
        if (fans[fan].LastFrame == m.Frame) return;
        fans[fan].LastFrame = m.Frame;
        Dll.Remove(fans, ref m.FanFirst, ref m.FanLast, fan);
        Dll.PushBack(fans, ref m.FanFirst, ref m.FanLast, fan);
    }

    // A fan's 64-bit key: every input its vertices are made from, mixed.
    private static ulong KeyOf(int keptId, UInt128 content, int scale64, in PathStroke s, FillRule rule)
    {
        ulong h = Mix(0x9E3779B97F4A7C15UL, (ulong)(uint)keptId);
        h = Mix(h, (ulong)content);
        h = Mix(h, (ulong)(content >> 64));
        h = Mix(h, (ulong)(uint)scale64 | (ulong)(byte)rule << 32 | (ulong)(byte)s.Style << 40 | (ulong)(byte)s.Cap << 48 | (ulong)(byte)s.Join << 56);
        h = Mix(h, Bits(s.Width) | (ulong)Bits(s.Miter) << 32);
        if (s.Dashed) h = Mix(Mix(h, Bits(s.Dash.On) | (ulong)Bits(s.Dash.Off) << 32), Bits(s.Dash.Phase));
        return h;

        static ulong Mix(ulong h, ulong v)
        {
            h ^= v * 0xC2B2AE3D27D4EB4FUL;
            h = BitOperations.RotateLeft(h, 31);
            return h * 0x9E3779B185EBCA87UL + 0x27D4EB2F165667C5UL;
        }
    }

    private static uint Bits(float f) => BitConverter.SingleToUInt32Bits(f);

    private static bool Same(in PathStroke a, in PathStroke b) =>
        a.Style == b.Style && Bits(a.Width) == Bits(b.Width) && a.Cap == b.Cap && a.Join == b.Join && Bits(a.Miter) == Bits(b.Miter)
        && a.Dashed == b.Dashed && Bits(a.Dash.On) == Bits(b.Dash.On) && Bits(a.Dash.Off) == Bits(b.Dash.Off) && Bits(a.Dash.Phase) == Bits(b.Dash.Phase);

    // A fan out of the cache: its cells freed, its block on its size's free
    // list, its key out of the table (if the table still names it). Only a fan
    // not drawn this frame, or between frames.
    private static void DropFan(ref PathModule m, int fan)
    {
        m.FanDrops++;
        var fans = FrameList<PathFan>.Span(m.Fans);
        ref var f = ref fans[fan];
        while (f.FirstCell != 0) DropCell(ref m, f.FirstCell, free: true);
        if (f.Block != 0)
        {
            var blocks = FrameList<VertexBlock>.Span(m.Blocks);
            Sll.Push(blocks, ref m.FreeBlocks[blocks[f.Block].Class], f.Block);
        }
        if (NodeHashTable.NodeFromKey(m.Table, f.Key) == fan) NodeHashTable.Remove(ref m.Table, f.Key);
        Dll.Remove(fans, ref m.FanFirst, ref m.FanLast, fan);
        f = default;
        Sll.Push(fans, ref m.FanFree, fan);
    }

    // ── Building a fan ───────────────────────────────────────────────────────

    // The fan's outline (the path, dashed and stroked as it says), flattened
    // at the scale and fanned per contour, uploaded into a block of the
    // buffer. A path with a non-finite number, or verbs past its args, builds
    // nothing (C6: checked once, here).
    private static unsafe void Build(ref PathModule m, in GlFunctions gl, int fan, in PathInput input, float scale)
    {
        var source = m.Source;
        source.Rewind();
        bool built = input.Kept is { } kept
            ? BuildInto(ref m, kept.Verbs, kept.Args, kept, source, 0)
            : BuildInto(ref m, input.Verbs, input.Args, null, source, 0);
        ref var f = ref FrameList<PathFan>.Span(m.Fans)[fan];
        var stroke = f.Stroke;
        if (!built || source.IsEmpty) return;

        // ---- The outline ----

        var outline = source;
        var rule = f.Rule;
        float coverage = 1f;
        float width = stroke.Width;
        if (stroke.Style == PaintStyle.StrokeAndFill && !(width > 0f)) stroke.Style = PaintStyle.Fill;   // no stroke to add: the fill
        if (stroke.Style != PaintStyle.Fill)
        {
            if (!(width >= 0f) || !float.IsFinite(width)) return;
            if (stroke.Style == PaintStyle.Stroke && width * scale <= 1f)
            {
                // A hairline: a device pixel wide, its coverage its width's share of one.
                if (width > 0f) coverage = width * scale;
                width = 1f / scale;
            }
            var paint = new MPaint
            {
                Style = stroke.Style == PaintStyle.Stroke ? MStyle.Stroke : MStyle.StrokeAndFill,
                StrokeWidth = width,
                // The enums share their values: butt, round, square; miter, round, bevel.
                Cap = (Bibui.Raster.Managed.LineCap)stroke.Cap,
                Join = (Bibui.Raster.Managed.LineJoin)stroke.Join,
                MiterLimit = stroke.Miter,
            };
            var toStroke = source;
            bool filled = false;
            if (stroke.Dashed)
            {
                m.Dashed.Rewind();
                switch (m.Dasher.Apply(source, new MDash(stroke.Dash.On, stroke.Dash.Off, stroke.Dash.Phase), paint, scale, null, m.Dashed))
                {
                    case DashResult.Filled: filled = true; break;
                    case DashResult.Path:
                        if (m.Dashed.IsEmpty) return;
                        toStroke = m.Dashed;
                        break;
                }
            }
            if (filled) outline = m.Dashed;
            else
            {
                m.Stroked.Rewind();
                m.Stroker.Stroke(toStroke, paint, scale, m.Stroked);
                outline = m.Stroked;
            }
            rule = FillRule.NonZero;
        }
        f.Coverage = coverage;
        f.Rule = rule;

        // ---- Flattened into fans, on the staging list ----

        FrameList<Vector2>.PopTo(ref m.Staging, 0);
        var bounds = Flatten(outline, Tolerance / scale, ref m.Staging);
        var vertices = FrameList<Vector2>.Span(m.Staging);
        if (vertices.Length < 3 || !float.IsFinite(bounds.X + bounds.Y + bounds.Z + bounds.W)) return;

        // ---- Uploaded into a block ----

        int block = BlockFor(ref m, gl, vertices.Length);
        f = ref FrameList<PathFan>.Span(m.Fans)[fan];
        (f.Block, f.Count) = (block, vertices.Length);
        (f.X0, f.Y0, f.X1, f.Y1) = (bounds.X, bounds.Y, bounds.Z, bounds.W);
        int start = FrameList<VertexBlock>.Span(m.Blocks)[block].Start;
        gl.glBindBuffer(GL_ARRAY_BUFFER, m.Vertices);
        fixed (Vector2* p = vertices) gl.glBufferSubData(GL_ARRAY_BUFFER, (nint)start * 8, (nint)vertices.Length * 8, p);
        FrameList<Vector2>.PopTo(ref m.Staging, 0);
    }

    // The draw list's verbs into a managed path, as the managed renderer
    // builds them; an added path is built on its own first (into the
    // module's path for its depth), then appended through its transform.
    // False, with nothing to draw, for a non-finite number, verbs past the
    // args, an added path without its owner, or nesting past 16.
    private static bool BuildInto(ref PathModule m, ReadOnlySpan<PathVerb> verbs, ReadOnlySpan<float> a, VectorPath? owner, MPath into, int depth)
    {
        if (depth > 16) return false;
        int need = 0;
        foreach (var verb in verbs) need += VectorPath.ArgCount(verb);
        if (need > a.Length) return false;
        foreach (float v in a[..need])
            if (!float.IsFinite(v)) return false;
        int at = 0, added = 0;
        foreach (var verb in verbs)
        {
            switch (verb)
            {
                case PathVerb.Move: into.MoveTo(a[at], a[at + 1]); break;
                case PathVerb.Line: into.LineTo(a[at], a[at + 1]); break;
                case PathVerb.Quad: into.QuadTo(a[at], a[at + 1], a[at + 2], a[at + 3]); break;
                case PathVerb.Cubic: into.CubicTo(a[at], a[at + 1], a[at + 2], a[at + 3], a[at + 4], a[at + 5]); break;
                case PathVerb.Arc: into.ArcTo(a[at], a[at + 1], a[at + 2], a[at + 3] != 0f, a[at + 4] != 0f, a[at + 5], a[at + 6]); break;
                case PathVerb.AddArc: into.AddArc(new Bibui.Raster.Managed.Rect(a[at], a[at + 1], a[at + 2], a[at + 3]), a[at + 4], a[at + 5]); break;
                case PathVerb.Close: into.Close(); break;
                case PathVerb.AddPath:
                {
                    if (owner is null) return false;
                    var (source, transform) = owner.Added(added++);
                    if (depth >= m.Added.Length)
                    {
                        System.Array.Resize(ref m.Added, depth + 1);
                        m.Added[depth] = new MPath();
                    }
                    var built = m.Added[depth];
                    built.Rewind();
                    if (!BuildInto(ref m, source.Verbs, source.Args, source, built, depth + 1)) return false;
                    into.AddPath(built, transform);
                    break;
                }
            }
            at += VectorPath.ArgCount(verb);
        }
        return true;
    }

    // Every contour of the outline (each closed) flattened to within tolerance
    // local px, and fanned from its first point: three vertices a triangle,
    // pushed on into. Returns the points' bounds (x0, y0, x1, y1).
    private static Vector4 Flatten(MPath outline, float tolerance, ref FrameList<Vector2> into)
    {
        var verbs = outline.Verbs;
        var pts = outline.Points;
        var ws = outline.Weights;
        int pi = 0, wi = 0;
        var c = new Contour { Bounds = new Vector4(float.MaxValue, float.MaxValue, float.MinValue, float.MinValue) };
        Span<Vector2> quads = stackalloc Vector2[1 + 2 * (1 << MConic.MaxPow2)];
        foreach (var verb in verbs)
        {
            switch (verb)
            {
                case MVerb.Move:
                    c.Count = 0;
                    Point(ref c, ref into, pts[pi++]);
                    break;
                case MVerb.Line:
                    Point(ref c, ref into, pts[pi++]);
                    break;
                case MVerb.Quad:
                    Quad(ref c, ref into, c.Last, pts[pi], pts[pi + 1], tolerance);
                    pi += 2;
                    break;
                case MVerb.Conic:
                {
                    var p0 = c.Last;
                    float wt = ws[wi++];
                    int pow2 = MConic.QuadPow2(p0, pts[pi], pts[pi + 1], wt, tolerance * 0.25f);
                    int n = MConic.ToQuads(p0, pts[pi], pts[pi + 1], wt, pow2, quads);
                    for (int q = 0; q < n; q++) Quad(ref c, ref into, quads[2 * q], quads[2 * q + 1], quads[2 * q + 2], tolerance);
                    pi += 2;
                    break;
                }
                case MVerb.Cubic:
                {
                    Vector2 p0 = c.Last, p1 = pts[pi], p2 = pts[pi + 1], p3 = pts[pi + 2];
                    pi += 3;
                    // |B''| ≤ 6·max(|p0−2p1+p2|, |p1−2p2+p3|), so the chord error is ≤ 3M/(4n²).
                    float most = MathF.Max((p0 - 2 * p1 + p2).Length(), (p1 - 2 * p2 + p3).Length());
                    int n = Math.Clamp((int)MathF.Ceiling(MathF.Sqrt(3 * most / (4 * tolerance))), 1, 512);
                    for (int i = 1; i < n; i++)
                    {
                        float u = (float)i / n, v = 1 - u;
                        Point(ref c, ref into, v * v * v * p0 + 3 * v * v * u * p1 + 3 * v * u * u * p2 + u * u * u * p3);
                    }
                    Point(ref c, ref into, p3);
                    break;
                }
                case MVerb.Close:
                    c.Count = 0;
                    break;
            }
        }
        c.Count = 0;
        return c.Bounds;
    }

    // A quad in uniform steps: its chord error is |p0 − 2p1 + p2| / (4n²).
    private static void Quad(ref Contour c, ref FrameList<Vector2> into, Vector2 p0, Vector2 p1, Vector2 p2, float tolerance)
    {
        float dd = (p0 - 2 * p1 + p2).Length();
        int n = Math.Clamp((int)MathF.Ceiling(MathF.Sqrt(dd / (4 * tolerance))), 1, 256);
        for (int i = 1; i < n; i++)
        {
            float u = (float)i / n, v = 1 - u;
            Point(ref c, ref into, v * v * p0 + 2 * v * u * p1 + u * u * p2);
        }
        Point(ref c, ref into, p2);
    }

    // A contour being flattened: its first point, its last, how many it has
    // (0 once it has ended), and the bounds of every point so far.
    private struct Contour
    {
        public Vector4 Bounds;
        public Vector2 First, Last;
        public int Count;
    }

    // The contour's next point: from the third on, each makes a triangle with
    // the first and the one before it, so the contour is a fan from its first point.
    private static void Point(ref Contour c, ref FrameList<Vector2> into, Vector2 p)
    {
        if (c.Count > 0 && p == c.Last) return;
        c.Bounds = new Vector4(MathF.Min(c.Bounds.X, p.X), MathF.Min(c.Bounds.Y, p.Y), MathF.Max(c.Bounds.Z, p.X), MathF.Max(c.Bounds.W, p.Y));
        if (c.Count == 0) c.First = p;
        else if (c.Count >= 2)
        {
            FrameList<Vector2>.Push(ref into) = c.First;
            FrameList<Vector2>.Push(ref into) = c.Last;
            FrameList<Vector2>.Push(ref into) = p;
        }
        c.Last = p;
        c.Count++;
    }

    // ── The vertex buffer's blocks ───────────────────────────────────────────

    // A block of at least count vertices: a free one of its size; else from
    // the buffer's unused end; else, once the buffer is at its budget, a block
    // given up by the fans drawn longest ago (not this frame); else the buffer
    // grows, its vertices copied on the GPU. Never fails.
    private static unsafe int BlockFor(ref PathModule m, in GlFunctions gl, int count)
    {
        int size = (int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(count, 64));
        int sizeClass = BitOperations.Log2((uint)size);
        int block = Sll.Pop(FrameList<VertexBlock>.Span(m.Blocks), ref m.FreeBlocks[sizeClass]);
        if (block != 0) return block;
        if (m.VertexTail + size > m.VertexCapacity && m.VertexCapacity >= m.VertexBudget)
        {
            while (m.FanFirst != 0 && FrameList<PathFan>.Span(m.Fans)[m.FanFirst].LastFrame != m.Frame)
            {
                DropFan(ref m, m.FanFirst);
                block = Sll.Pop(FrameList<VertexBlock>.Span(m.Blocks), ref m.FreeBlocks[sizeClass]);
                if (block != 0) return block;
            }
        }
        if (m.VertexTail + size > m.VertexCapacity)
        {
            int capacity = m.VertexCapacity;
            while (m.VertexTail + size > capacity) capacity *= 2;
            uint grown;
            gl.glGenBuffers(1, &grown);
            gl.glBindBuffer(GL_COPY_WRITE_BUFFER, grown);
            gl.glBufferData(GL_COPY_WRITE_BUFFER, (nint)capacity * 8, null, GL_DYNAMIC_DRAW);
            gl.glBindBuffer(GL_COPY_READ_BUFFER, m.Vertices);
            gl.glCopyBufferSubData(GL_COPY_READ_BUFFER, GL_COPY_WRITE_BUFFER, 0, 0, (nint)m.VertexTail * 8);
            uint old = m.Vertices;
            gl.glDeleteBuffers(1, &old);
            (m.Vertices, m.VertexCapacity) = (grown, capacity);
            gl.glBindVertexArray(m.Array);
            gl.glBindBuffer(GL_ARRAY_BUFFER, m.Vertices);
            gl.glVertexAttribPointer(0, 2, GL_FLOAT, 0, 8, null);
            gl.glBindVertexArray(0);
            m.BufferGrows++;
        }
        FrameList<VertexBlock>.Push(ref m.Blocks) = new VertexBlock { Start = m.VertexTail, Class = sizeClass };
        m.VertexTail += size;
        return m.Blocks.Count - 1;
    }

    // ── Cells ────────────────────────────────────────────────────────────────

    // A new cell of the fan, w × h, on the page: its node first among the
    // fan's, and its packer cell. The fan's oldest cell goes when it holds
    // CellsPerFan, unless drawn this frame. 0, taking nothing, when the page
    // has no cell to spare this frame. The cells the packer took for it are
    // their fans' no longer.
    private static int CellFor(ref PathModule m, int fan, int w, int h)
    {
        var fans = FrameList<PathFan>.Span(m.Fans);
        int held = 0;
        for (int c = fans[fan].FirstCell; c != 0; c = FrameList<PathCell>.Span(m.Cells)[c].Next) held++;
        if (held >= CellsPerFan)
        {
            int oldest = fans[fan].LastCell;
            if (FrameList<PathCell>.Span(m.Cells)[oldest].LastFrame != m.Frame) DropCell(ref m, oldest, free: true);
        }
        int cell = Sll.Pop(FrameList<PathCell>.Span(m.Cells), ref m.CellFree);
        if (cell == 0)
        {
            FrameList<PathCell>.Push(ref m.Cells);
            cell = m.Cells.Count - 1;
        }
        int packed = m.Packer.CellFromSize(w, h, cell);
        // The owners of the cells it took lose them, whether or not it found one.
        foreach (int owner in m.Packer.Evicted()) DropCell(ref m, owner, free: false);
        var cells = FrameList<PathCell>.Span(m.Cells);
        if (packed == 0)
        {
            Sll.Push(cells, ref m.CellFree, cell);
            return 0;
        }
        cells[cell] = new PathCell { Fan = fan, Packed = packed, LastFrame = m.Frame };
        fans = FrameList<PathFan>.Span(m.Fans);
        PushFront(cells, ref fans[fan].FirstCell, ref fans[fan].LastCell, cell);
        return cell;
    }

    // A cell out of its fan's list and onto the free list; its packer cell
    // freed too when the packer did not take it itself.
    private static void DropCell(ref PathModule m, int cell, bool free)
    {
        m.CellDrops++;
        var cells = FrameList<PathCell>.Span(m.Cells);
        ref var c = ref cells[cell];
        if (free) m.Packer.Free(c.Packed);
        ref var f = ref FrameList<PathFan>.Span(m.Fans)[c.Fan];
        Dll.Remove(cells, ref f.FirstCell, ref f.LastCell, cell);
        c = default;
        Sll.Push(cells, ref m.CellFree, cell);
    }

    private static void PushFront(Span<PathCell> cells, ref int first, ref int last, int cell)
    {
        cells[cell].Prev = 0;
        cells[cell].Next = first;
        if (first != 0) cells[first].Prev = cell;
        else last = cell;
        first = cell;
    }

    // ── Covering ─────────────────────────────────────────────────────────────

    // Stencil, then cover, a w × h tile of the fan into the multisampled
    // target, the fan's local 0 landing at (ox, oy) of it under t's linear
    // part; resolved into the framebuffer into at (dx, dy). The renderer's
    // state it changes (framebuffer, viewport, program, vertex array, blend,
    // stencil, colour mask, scissor, clear colour) it sets back to the
    // renderer's but for the framebuffer and viewport, which Renders tells of.
    private static void Cover(ref PathModule m, in GlFunctions gl, int fan, in Matrix3x2 t, float ox, float oy, int w, int h, uint into, int dx, int dy)
    {
        var f = FrameList<PathFan>.Span(m.Fans)[fan];
        int start = FrameList<VertexBlock>.Span(m.Blocks)[f.Block].Start;
        if (w > m.TargetWidth || h > m.TargetHeight) GrowTarget(ref m, gl, w, h);
        m.Renders++;
        gl.glBindFramebuffer(GL_FRAMEBUFFER, m.Target);
        gl.glViewport(0, 0, w, h);
        gl.glEnable(GL_SCISSOR_TEST);
        gl.glScissor(0, 0, w, h);
        gl.glClearColor(0f, 0f, 0f, 0f);
        gl.glClear(GL_COLOR_BUFFER_BIT | GL_STENCIL_BUFFER_BIT);
        gl.glDisable(GL_SCISSOR_TEST);
        gl.glDisable(GL_BLEND);
        gl.glUseProgram(m.Program);
        gl.glBindVertexArray(m.Array);
        gl.glUniform4f(m.LinearAt, t.M11, t.M12, t.M21, t.M22);
        gl.glUniform4f(m.OffsetAt, ox, oy, 2f / w, 2f / h);

        // The stencil: each fan's triangles count their winding into it.
        gl.glUniform4f(m.CoverAt, 0f, f.Coverage, w, h);
        gl.glColorMask(0, 0, 0, 0);
        gl.glEnable(GL_STENCIL_TEST);
        gl.glStencilFunc(GL_ALWAYS, 0, 0xFF);
        if (f.Rule == FillRule.EvenOdd) gl.glStencilOpSeparate(GL_FRONT_AND_BACK, GL_KEEP, GL_KEEP, GL_INVERT);
        else
        {
            gl.glStencilOpSeparate(GL_FRONT, GL_KEEP, GL_KEEP, GL_INCR_WRAP);
            gl.glStencilOpSeparate(GL_BACK, GL_KEEP, GL_KEEP, GL_DECR_WRAP);
        }
        gl.glDrawArrays(GL_TRIANGLES, start, f.Count);

        // The cover: the tile's quad, its coverage where the stencil is not 0.
        gl.glColorMask(1, 1, 1, 1);
        gl.glStencilFunc(GL_NOTEQUAL, 0, 0xFF);
        gl.glStencilOpSeparate(GL_FRONT_AND_BACK, GL_KEEP, GL_KEEP, GL_KEEP);
        gl.glUniform4f(m.CoverAt, 1f, f.Coverage, w, h);
        gl.glDrawArrays(GL_TRIANGLE_STRIP, 0, 4);
        gl.glDisable(GL_STENCIL_TEST);
        gl.glEnable(GL_BLEND);
        gl.glBindVertexArray(0);

        // The resolve: the samples averaged in place, then copied into the cell.
        gl.glBindFramebuffer(GL_READ_FRAMEBUFFER, m.Target);
        gl.glBindFramebuffer(GL_DRAW_FRAMEBUFFER, m.ResolvedFramebuffer);
        gl.glBlitFramebuffer(0, 0, w, h, 0, 0, w, h, GL_COLOR_BUFFER_BIT, GL_NEAREST);
        gl.glBindFramebuffer(GL_READ_FRAMEBUFFER, m.ResolvedFramebuffer);
        gl.glBindFramebuffer(GL_DRAW_FRAMEBUFFER, into);
        gl.glBlitFramebuffer(0, 0, w, h, dx, dy, dx + w, dy + h, GL_COLOR_BUFFER_BIT, GL_NEAREST);
    }

    // The multisampled target, made again at least w × h (sides in powers of
    // two, at most TileSide): an R8 colour and a stencil, Samples each, and
    // the texture it resolves into. A context that cannot multisample R8 gets
    // one sample, and aliased paths.
    private static unsafe void GrowTarget(ref PathModule m, in GlFunctions gl, int w, int h)
    {
        int tw = Math.Max(m.TargetWidth, (int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(w, 64)));
        int th = Math.Max(m.TargetHeight, (int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(h, 64)));
        uint framebuffer = m.Target, color = m.TargetColor, stencil = m.TargetStencil;
        if (color != 0) gl.glDeleteRenderbuffers(1, &color);
        if (stencil != 0) gl.glDeleteRenderbuffers(1, &stencil);
        if (framebuffer == 0) gl.glGenFramebuffers(1, &framebuffer);
        gl.glGenRenderbuffers(1, &color);
        gl.glGenRenderbuffers(1, &stencil);
        gl.glBindFramebuffer(GL_FRAMEBUFFER, framebuffer);
        while (true)
        {
            gl.glBindRenderbuffer(GL_RENDERBUFFER, color);
            gl.glRenderbufferStorageMultisample(GL_RENDERBUFFER, m.Samples, GL_R8, tw, th);
            gl.glBindRenderbuffer(GL_RENDERBUFFER, stencil);
            gl.glRenderbufferStorageMultisample(GL_RENDERBUFFER, m.Samples, GL_DEPTH24_STENCIL8, tw, th);
            gl.glFramebufferRenderbuffer(GL_FRAMEBUFFER, GL_COLOR_ATTACHMENT0, GL_RENDERBUFFER, color);
            gl.glFramebufferRenderbuffer(GL_FRAMEBUFFER, GL_DEPTH_STENCIL_ATTACHMENT, GL_RENDERBUFFER, stencil);
            if (gl.glCheckFramebufferStatus(GL_FRAMEBUFFER) == GL_FRAMEBUFFER_COMPLETE || m.Samples == 0) break;
            m.Samples = 0;
        }
        gl.glBindRenderbuffer(GL_RENDERBUFFER, 0);
        (m.Target, m.TargetColor, m.TargetStencil, m.TargetWidth, m.TargetHeight) = (framebuffer, color, stencil, tw, th);
        uint resolved = m.Resolved, resolvedFramebuffer = m.ResolvedFramebuffer;
        if (resolved != 0) gl.glDeleteTextures(1, &resolved);
        if (resolvedFramebuffer != 0) gl.glDeleteFramebuffers(1, &resolvedFramebuffer);
        (m.Resolved, m.ResolvedFramebuffer) = R8Target(gl, tw, th);
    }

    // The page, at the first cell: an R8 texture of PageSide², its framebuffer, and its packer.
    private static unsafe void MakePage(ref PathModule m, in GlFunctions gl)
    {
        m.Packer = ShelfPacker.Create(PageSide, PageSide);
        (m.Page, m.PageFramebuffer) = R8Target(gl, PageSide, PageSide);
    }

    // The transient texture, made again at least w × h (sides in powers of two, at most the context's largest).
    private static unsafe void GrowTransient(ref PathModule m, in GlFunctions gl, int w, int h)
    {
        int tw = Math.Min(m.MaxTextureSize, Math.Max(m.TransientWidth, (int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(w, 64))));
        int th = Math.Min(m.MaxTextureSize, Math.Max(m.TransientHeight, (int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(h, 64))));
        uint texture = m.Transient, framebuffer = m.TransientFramebuffer;
        if (texture != 0) gl.glDeleteTextures(1, &texture);
        if (framebuffer != 0) gl.glDeleteFramebuffers(1, &framebuffer);
        (m.Transient, m.TransientFramebuffer) = R8Target(gl, tw, th);
        (m.TransientWidth, m.TransientHeight) = (tw, th);
    }

    private static unsafe (uint Texture, uint Framebuffer) R8Target(in GlFunctions gl, int w, int h)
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
}

/// <summary>
/// A path's flattened outline at one scale (a cache node of the path module):
/// its key and everything the key stands for, its block of the vertex buffer
/// and its bounds, the coverage its cover writes, the frame that last drew it
/// and its cells. On the live list, least recently drawn first, or the free
/// list. A fan with no vertices draws nothing.
/// </summary>
internal struct PathFan : IDllNode<PathFan>
{
    public int Next, Prev;
    public ulong Key;
    public int KeptId;              // the kept path's Id; -1 for a payload
    public UInt128 Content;         // the payload's content hash; 0 for a kept path
    public int Scale64;             // the scale it was flattened at, × 64
    public PathStroke Stroke;
    public FillRule Rule;           // the input's; a stroke's outline, once built, non-zero
    public int Block, Count;        // its vertex block, and the vertices in it (three a triangle)
    public float X0, Y0, X1, Y1;    // its vertices' bounds, local px
    public float Coverage;          // what its cover writes: 1, or a thin stroke's share of a pixel
    public ulong LastFrame;
    public int FirstCell, LastCell; // its cells, most recently drawn first

    public static ref int NextOf(ref PathFan node) => ref node.Next;
    public static ref int PrevOf(ref PathFan node) => ref node.Prev;
}

/// <summary>
/// A fan's coverage at one transform (a cache node of the path module): the
/// transform's linear part and the translation's quarter pixel it was covered
/// at, its cell of the page, and where it lands from the translation's whole
/// pixel. On its fan's list, or the free list.
/// </summary>
internal struct PathCell : IDllNode<PathCell>
{
    public int Next, Prev;
    public int Fan;
    public float M11, M12, M21, M22;
    public int Phase;               // the translation's quarter pixels: x | y << 2
    public int Packed;              // the page's cell
    public int X, Y, W, H;          // its device rect, from the translation's whole pixel
    public int U, V;                // its top-left on the page
    public ulong LastFrame;

    public static ref int NextOf(ref PathCell node) => ref node.Next;
    public static ref int PrevOf(ref PathCell node) => ref node.Prev;
}

/// <summary>A block of the path module's vertex buffer: a power of two of vertices from Start. A fan's, or on its size's free list.</summary>
internal struct VertexBlock : ISllNode<VertexBlock>
{
    public int Next;
    public int Start;
    public int Class;               // log2 of its vertices

    public static ref int NextOf(ref VertexBlock node) => ref node.Next;
}

using System.IO.Hashing;
using System.Numerics;
using System.Runtime.InteropServices;
using Bibui.Core;
using Bibui.Core.Draw;
using Bibui.Stdlib;

namespace Bibui.Gl;

/// <summary>
/// One path, as the path pass takes it (#144, section 9): the path as the
/// draw list carries it, its fill rule, its stroke, the transform in force,
/// and the device pixels drawn into. Nothing of the renderer.
/// </summary>
internal ref struct PathInput
{
    public VectorPath? Kept;                // a kept path: its Id keys the cache, its verbs and args are the path
    public ReadOnlySpan<PathVerb> Verbs;    // else a payload path's verbs and args, keyed by their content
    public ReadOnlySpan<float> Args;
    public PathFillRule Rule;               // how a fill's contours enclose; a stroke's outline is always non-zero
    public PathStroke Stroke;               // the zero stroke: a fill
    public Matrix3x2 Transform;             // local to device: its linear part sets the flattening, its translation where the cell lands
    public PixelRect Visible;               // the device px drawn into: a path larger than a cell is covered only there
}

/// <summary>
/// What the path pass gives for a path: a cell of coverage, drawn by the rect
/// program with the op's paint (<see cref="GlShaders.KindPath"/>). The zero
/// cell (no size) draws nothing. A transient cell (a path larger than a cell,
/// or a page with no cell to spare in this frame) is in the transient texture
/// until the next transient cover: the frame draws it, and flushes, at once.
/// </summary>
internal struct CoverageCell
{
    public uint Texture;                    // a GpuTexture reference: RefPathPage or RefPathTransient
    public int X, Y, W, H;                  // device px
    public int U, V;                        // its top-left texel
    public bool Transient;
}

/// <summary>
/// One stencil-then-cover pass of the frame (<see cref="GpuCommandKind.CoverPaths"/>):
/// a fan of the path vertex buffer, under a transform's linear part, covered
/// into a tile of the path page or of the transient texture. Bulk data on the
/// frame's arena, read in order by the submit.
/// </summary>
internal struct GpuCover
{
    public int VertexStart, VertexCount;    // the fan's triangles in the path vertex buffer
    public PathFillRule Rule;               // even-odd by inverting the stencil, non-zero by counting faces
    public float Coverage;                  // what the cover writes: 1, or a thin stroke's share of a pixel
    public float M11, M12, M21, M22;        // the transform's linear part: local px to device px
    public float OffsetX, OffsetY;          // where local 0 lands in the tile, device px
    public int W, H;                        // the tile, px: at most GpuPaths.TileSide a side
    public bool Transient;                  // into the transient texture; else the path page
    public int X, Y;                        // where the tile goes in it, px
    public int NeedW, NeedH;                // the transient texture's least size for this path (all its tiles)
}

/// <summary>
/// The GPU renderer's path pass on the CPU (#144, section 9; #164): the cache
/// of flattened paths and their coverage cells, and the build step that turns
/// a path into GPU-frame data. All of path drawing in the build is
/// <see cref="CellFrom"/>: a path in, a coverage cell out, and the uploads and
/// covers that make it pushed on the frame. The GL calls are the submit's
/// (<see cref="GlPaths"/>). Swapping the method changes these two files.
///
/// <para><b>Stencil-then-cover, into a cell.</b> A path's polygons come from
/// core's path geometry (<see cref="PathGeometry"/>): flattened to a quarter of
/// a device pixel, a stroke dashed and outlined first. Each polygon is a
/// triangle fan from its first point, uploaded into a block of the path vertex
/// buffer (<see cref="GpuCommandKind.UploadPathVertices"/>). A cover
/// (<see cref="GpuCover"/>) counts the fan into a 4× multisampled stencil and
/// writes coverage where it is not 0, resolved into the cell.</para>
///
/// <para><b>The cache, keyed by the path and its flattening scale</b> (S4). A
/// fan's key is the path (a kept path's <see cref="VectorPath.Id"/>, a
/// payload's 128-bit content hash), the transform's scale quantised to 1/64,
/// the stroke and the fill rule: everything its vertices are made from. A
/// fan's cells are keyed further by the transform's linear part and the
/// translation's quarter pixel, as a glyph's by its phase, and live on a page
/// of their own (<see cref="PageSide"/>², cut by <see cref="ShelfPacker"/>).
/// An unchanged path at the same transform, up to a whole-pixel move, is one
/// instance and no command. Dropping the cache changes nothing but time
/// (<see cref="DropAll"/>).</para>
///
/// <para><b>No padding between cells</b> (#164: <see cref="ShelfPacker"/>'s
/// padding is the caller's). A cell is asked for at its path's size: it is
/// read only by whole texels (<c>texelFetch</c>) inside its rect, and the
/// path kind's coverage is limited to that rect, so the quad's antialiasing
/// margin reads nothing and a neighbouring cell is never sampled. A reader
/// that filters between texels, or reaches past the rect (a blur), asks for
/// its own margin, as an atlas sampled with filtering would ask the packer
/// for a texel more each way.</para>
///
/// <para><b>Memory</b> (C4, M4, M5, E1). Fans, cells and vertex blocks are
/// <c>sealed</c> class nodes, referred to and reused: fans on an LRU list and
/// their key's hash chain (bibui-stdlib's <see cref="Hash"/>), cells on their
/// fan's list, blocks on their size's free list; a freed node goes on its free
/// list and is taken from it again inline, or else made. Fan vertices are bulk
/// struct data: pushed on the frame's bytes for their upload, and on the
/// GPU's buffer after it. A build's polygons are on an arena of this pass's,
/// popped after it. A fan unused for <see cref="KeepFrames"/> frames is dropped
/// at a frame's end, and one not drawn this frame gives its block up when the
/// buffer is at its budget and needs one. Nothing is full: past the budget the
/// buffer grows (<see cref="GpuCommandKind.GrowPathVertices"/>), and a cell
/// the page cannot give this frame is drawn through the transient texture.</para>
///
/// <para>The GPU frame's, on its renderer's thread, kept between frames;
/// released with it.</para>
/// </summary>
internal sealed class GpuPaths
{
    public const int PageSide = 1024;
    public const int TileSide = 512;
    public const ulong KeepFrames = 120;
    public const int CellsPerFan = 16;   // every quarter-pixel phase of one transform

    /// <summary>How far a flattened curve may be from the curve, in device px: four samples a pixel resolve no finer.</summary>
    public const float Tolerance = 0.25f;

    // ── The cache ────────────────────────────────────────────────────────────

    public PathFan? FanFirst, FanLast;                  // live fans, least recently drawn first
    public PathFan? FanFree;                            // fan nodes to reuse, by Next
    public PathFan?[] FanHeads = new PathFan?[1024];    // a fan's key to its node: the chains' heads
    public int FanNodes;                                // fan nodes made: more live at once than ever before
    public PathCell? CellFree;                          // cell nodes to reuse, by Next
    public PathCell?[] CellById = [];                   // a cell node by its Id, by which the page's packer reports evicted owners; [0] none
    public int CellNodes;                               // cell nodes made: the last Id
    public ShelfPacker? Packer;                         // the page's cells; made at the first cell
    public VertexBlock?[] FreeBlocks = new VertexBlock?[32];   // free blocks by size class (log2 of their vertices)
    public int VertexCapacity, VertexTail;              // vertices: the buffer's, and the first never handed out
    public int VertexBudget = 1 << 19;                  // past it, fans not drawn this frame give their blocks up before the buffer grows: 4 MiB
    public Arena Polygons;                              // PathPoint: a build's outline, from core's path geometry, popped after it
    public ulong Frame;

    // Counted for the tests and the benchmark: fans built, cells covered,
    // covers (stencil passes), transient cells, cells taken back, fans
    // dropped, buffer growths.
    public long FanMisses, CellMisses, Covers, Transients, CellDrops, FanDrops, BufferGrows;

    public GpuPaths() => Polygons = Arena.Create(256u << 20);

    /// <summary>Frees the pass's memory: the frame is done with it.</summary>
    public static void Release(GpuPaths p)
    {
        DropAll(p);
        p.Packer?.Release();
        p.Packer = null;
        p.Polygons.Release();
        p.Polygons = default;
    }

    /// <summary>A frame starts: cells drawn before it may be taken again.</summary>
    public static void BeginFrame(GpuPaths p)
    {
        p.Frame++;
        p.Packer?.Advance();
    }

    /// <summary>A frame has been built: fans no frame has drawn for <see cref="KeepFrames"/> frames are dropped.</summary>
    public static void EndFrame(GpuPaths p)
    {
        while (p.FanFirst is { } oldest && p.Frame - oldest.LastFrame > KeepFrames) DropFan(p, oldest);
    }

    /// <summary>
    /// Drops every fan and cell: the next frame builds and covers each path
    /// again, into the same buffer and page. Changes nothing but time (S4).
    /// Between frames only.
    /// </summary>
    public static void DropAll(GpuPaths p)
    {
        while (p.FanFirst is { } fan) DropFan(p, fan);
    }

    // ── The one function ─────────────────────────────────────────────────────

    /// <summary>
    /// The coverage of <paramref name="input"/>, as a cell to draw with the
    /// op's paint; the zero cell when it covers nothing that is visible. A
    /// cached cell costs a key, a lookup and a touch. A miss pushes on
    /// <paramref name="f"/> what makes it: the fan's vertices and their upload
    /// if the fan is new, and its covers.
    /// </summary>
    public static CoverageCell CellFrom(GpuFrame f, GpuPaths p, in PathInput input)
    {
        // ---- The transform: what flattening depends on, and where the cell lands ----

        var t = input.Transform;
        float scale = MathF.Max(MathF.Sqrt(t.M11 * t.M11 + t.M12 * t.M12), MathF.Sqrt(t.M21 * t.M21 + t.M22 * t.M22));
        if (!(scale > 0f) || !float.IsFinite(scale + t.M31 + t.M32) || MathF.Abs(t.M31) > 1e7f || MathF.Abs(t.M32) > 1e7f) return default;
        if (input.Visible.Width <= 0 || input.Visible.Height <= 0) return default;
        int scale64 = (int)MathF.Max(1f, MathF.Min(MathF.Round(scale * 64f), 1 << 24));

        // ---- The fan: found by its key, else built ----

        PathFan? fan = FanFor(f, p, input, scale64);
        if (fan is null || fan.Count == 0) return default;

        // ---- Where its cell lands: the translation's whole pixel, its quarter pixel, the fan's bounds ----

        float qx = MathF.Round(t.M31 * 4f) * 0.25f, qy = MathF.Round(t.M32 * 4f) * 0.25f;
        int wx = (int)MathF.Floor(qx), wy = (int)MathF.Floor(qy);
        float sx = qx - wx, sy = qy - wy;
        float bx0 = float.MaxValue, by0 = float.MaxValue, bx1 = float.MinValue, by1 = float.MinValue;
        for (int c = 0; c < 4; c++)
        {
            float lx = (c & 1) == 0 ? fan.X0 : fan.X1, ly = (c & 2) == 0 ? fan.Y0 : fan.Y1;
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

        p.Packer ??= ShelfPacker.Create(PageSide, PageSide);
        if (p.Packer.Holds(w, h))
        {
            for (PathCell? cell = fan.FirstCell; cell is not null; cell = cell.Next)
            {
                if (cell.Phase != phase || cell.M11 != t.M11 || cell.M12 != t.M12 || cell.M21 != t.M21 || cell.M22 != t.M22) continue;
                if (cell != fan.FirstCell)
                {
                    Dll.Remove(ref fan.FirstCell, ref fan.LastCell, cell);
                    PushFront(ref fan.FirstCell, ref fan.LastCell, cell);
                }
                p.Packer.Touch(cell.Packed);
                cell.LastFrame = p.Frame;
                return new CoverageCell { Texture = GpuTexture.RefPathPage, X = wx + cell.X, Y = wy + cell.Y, W = cell.W, H = cell.H, U = cell.U, V = cell.V };
            }
            PathCell? made = CellFor(p, fan, w, h);
            if (made is not null)
            {
                p.CellMisses++;
                (made.M11, made.M12, made.M21, made.M22, made.Phase) = (t.M11, t.M12, t.M21, t.M22, phase);
                (made.X, made.Y, made.W, made.H) = (ox, oy, w, h);
                (made.U, made.V) = (made.Packed!.X, made.Packed.Y);
                Cover(f, p, fan, t, sx - ox, sy - oy, w, h, transient: false, made.U, made.V, 0, 0);
                return new CoverageCell { Texture = GpuTexture.RefPathPage, X = wx + ox, Y = wy + oy, W = w, H = h, U = made.U, V = made.V };
            }
        }

        // ---- Else the transient texture: the visible part only, in tiles ----

        int rx0 = Math.Max(wx + ox, visible.Left), ry0 = Math.Max(wy + oy, visible.Top);
        int rw = Math.Min(Math.Min(wx + ox + w, visible.Right) - rx0, f.MaxTextureSize);
        int rh = Math.Min(Math.Min(wy + oy + h, visible.Bottom) - ry0, f.MaxTextureSize);
        if (rw <= 0 || rh <= 0) return default;
        p.Transients++;
        for (int ty = 0; ty < rh; ty += TileSide)
            for (int tx = 0; tx < rw; tx += TileSide)
                Cover(f, p, fan, t, wx + sx - (rx0 + tx), wy + sy - (ry0 + ty), Math.Min(TileSide, rw - tx), Math.Min(TileSide, rh - ty),
                    transient: true, tx, ty, rw, rh);
        return new CoverageCell { Texture = GpuTexture.RefPathTransient, X = rx0, Y = ry0, W = rw, H = rh, Transient = true };
    }

    // A cover of the fan into a tile, pushed on the frame: joined to the
    // frame's last command when that covers too, else a command of its own.
    private static void Cover(GpuFrame f, GpuPaths p, PathFan fan, in Matrix3x2 t, float ox, float oy, int w, int h, bool transient, int x, int y, int needW, int needH)
    {
        p.Covers++;
        int index = GpuFrame.CountOf<GpuCover>(f.Covers);
        f.Covers.Push<GpuCover>(1)[0] = new GpuCover
        {
            VertexStart = fan.Block!.Start, VertexCount = fan.Count, Rule = fan.Rule, Coverage = fan.Coverage,
            M11 = t.M11, M12 = t.M12, M21 = t.M21, M22 = t.M22, OffsetX = ox, OffsetY = oy,
            W = w, H = h, Transient = transient, X = x, Y = y, NeedW = needW, NeedH = needH,
        };
        var commands = GpuFrame.All<GpuCommand>(f.Commands);
        if (commands.Length > 0 && commands[^1].Kind == GpuCommandKind.CoverPaths && commands[^1].First + commands[^1].Count == index)
        {
            commands[^1].Count++;
            return;
        }
        ref var c = ref f.Command(GpuCommandKind.CoverPaths);
        (c.First, c.Count) = (index, 1);
    }

    // ── Fans ─────────────────────────────────────────────────────────────────

    // The fan of the input at the scale: found under its key and checked
    // against all of it, else a node from the free list (or a new one), built
    // and its vertices pushed for upload (a node whose path draws nothing has
    // no vertices). Drawn this frame: the most recent.
    private static PathFan? FanFor(GpuFrame f, GpuPaths p, in PathInput input, int scale64)
    {
        int keptId = input.Kept is { } kept ? kept.Id : -1;
        UInt128 content = 0;
        if (keptId < 0)
        {
            if (input.Verbs.IsEmpty) return null;
            ulong verbs = XxHash3.HashToUInt64(MemoryMarshal.AsBytes(input.Verbs));
            content = XxHash128.HashToUInt128(MemoryMarshal.AsBytes(input.Args), (long)verbs);
        }
        var stroke = input.Stroke;
        if (stroke.Style == PaintStyle.Fill) stroke = default;
        else if (!stroke.Dashed || stroke.Style != PaintStyle.Stroke) (stroke.Dashed, stroke.Dash) = (false, default);
        var rule = stroke.Style == PaintStyle.Fill ? input.Rule : PathFillRule.NonZero;
        ulong key = KeyOf(keptId, content, scale64, stroke, rule);

        PathFan? hit = Hash.Find<PathFan>(p.FanHeads, key);
        if (hit is not null)
        {
            if (hit.KeptId == keptId && hit.Content == content && hit.Scale64 == scale64 && hit.Rule == rule && Same(hit.Stroke, stroke))
            {
                Touch(p, hit);
                return hit;
            }
            // A key another fan holds, which this one now takes.
            DropFan(p, hit);
        }

        p.FanMisses++;
        PathFan? fan = Sll.Pop(ref p.FanFree);
        if (fan is null)
        {
            fan = new PathFan();
            p.FanNodes++;
        }
        (fan.Key, fan.KeptId, fan.Content, fan.Scale64, fan.Stroke, fan.Rule, fan.LastFrame) = (key, keptId, content, scale64, stroke, rule, p.Frame);
        Dll.PushBack(ref p.FanFirst, ref p.FanLast, fan);
        Hash.Insert<PathFan>(p.FanHeads, fan);
        Build(f, p, fan, input, scale64 / 64f);
        return fan;
    }

    private static void Touch(GpuPaths p, PathFan fan)
    {
        if (fan.LastFrame == p.Frame) return;
        fan.LastFrame = p.Frame;
        Dll.Remove(ref p.FanFirst, ref p.FanLast, fan);
        Dll.PushBack(ref p.FanFirst, ref p.FanLast, fan);
    }

    // A fan's 64-bit key: every input its vertices are made from, mixed.
    private static ulong KeyOf(int keptId, UInt128 content, int scale64, in PathStroke s, PathFillRule rule)
    {
        ulong h = Mix(0x9E3779B97F4A7C15UL, (ulong)(uint)keptId);
        h = Mix(h, (ulong)content);
        h = Mix(h, (ulong)(content >> 64));
        h = Mix(h, (ulong)(uint)scale64 | (ulong)(byte)rule << 32 | (ulong)(byte)s.Style << 40 | (ulong)(byte)s.Cap << 48 | (ulong)(byte)s.Join << 56);
        h = Mix(h, Bits(s.Width));
        if (s.Dashed) h = Mix(Mix(h, Bits(s.Dash.On) | (ulong)Bits(s.Dash.Off) << 32), Bits(s.Dash.Phase));
        return h;

        static ulong Mix(ulong h, ulong v)
        {
            h ^= v * 0xC2B2AE3D27D4EB4FUL;
            h = BitOperations.RotateLeft(h, 31);
            return h * 0x9E3779B185EBCA87UL + 0x27D4EB2F165667C5UL;
        }
    }

    private static uint Bits(float v) => BitConverter.SingleToUInt32Bits(v);

    private static bool Same(in PathStroke a, in PathStroke b) =>
        a.Style == b.Style && Bits(a.Width) == Bits(b.Width) && a.Cap == b.Cap && a.Join == b.Join
        && a.Dashed == b.Dashed && Bits(a.Dash.On) == Bits(b.Dash.On) && Bits(a.Dash.Off) == Bits(b.Dash.Off) && Bits(a.Dash.Phase) == Bits(b.Dash.Phase);

    // A fan out of the cache: its cells freed, its block on its size's free
    // list, off its chain and the LRU, onto the free list. Only a fan not
    // drawn this frame, or between frames.
    private static void DropFan(GpuPaths p, PathFan fan)
    {
        p.FanDrops++;
        while (fan.FirstCell is { } cell) DropCell(p, cell, free: true);
        if (fan.Block is { } block) Sll.Push(ref p.FreeBlocks[block.Class], block);
        Hash.Remove<PathFan>(p.FanHeads, fan);
        Dll.Remove(ref p.FanFirst, ref p.FanLast, fan);
        (fan.Block, fan.Count, fan.Coverage) = (null, 0, 0f);
        Sll.Push(ref p.FanFree, fan);
    }

    // ── Building a fan ───────────────────────────────────────────────────────

    // The fan's outline from core's path geometry (the path, dashed and
    // stroked as it says, flattened at the scale), each polygon fanned from
    // its first point into the frame's bytes, and uploaded into a block of
    // the vertex buffer. A path that draws nothing (C6: core's geometry checks
    // it once) builds no vertices.
    private static void Build(GpuFrame f, GpuPaths p, PathFan fan, in PathInput input, float scale)
    {
        p.Polygons.PopTo(0);
        var source = new PathSource { Kept = input.Kept, Verbs = input.Verbs, Args = input.Args };
        var outline = PathGeometry.PolygonsFromPath(source, fan.Rule, fan.Stroke, scale, Tolerance, p.Polygons);
        if (outline.Count == 0) return;
        var points = PathGeometry.Points(p.Polygons, 0, outline.Count);
        int count = 0;
        for (int at = 0; at < points.Length;)
        {
            int n = PathGeometry.Contour(points, at).Length;
            at += n;
            if (n >= 3) count += 3 * (n - 2);
        }
        if (count == 0)
        {
            p.Polygons.PopTo(0);
            return;
        }

        var block = BlockFor(f, p, count);
        var data = f.Bytes.PushSlice<Vector2>(count);
        var triangles = f.Bytes.Span(data);
        int k = 0;
        for (int at = 0; at < points.Length;)
        {
            var c = PathGeometry.Contour(points, at);
            at += c.Length;
            for (int i = 1; i + 1 < c.Length; i++)
            {
                triangles[k++] = c[0].P;
                triangles[k++] = c[i].P;
                triangles[k++] = c[i + 1].P;
            }
        }
        p.Polygons.PopTo(0);
        ref var up = ref f.Command(GpuCommandKind.UploadPathVertices);
        (up.Start, up.Count, up.First) = ((int)data.Offset, count, block.Start);
        (fan.Block, fan.Count, fan.Coverage, fan.Rule) = (block, count, outline.Coverage, outline.Rule);
        (fan.X0, fan.Y0, fan.X1, fan.Y1) = (outline.X0, outline.Y0, outline.X1, outline.Y1);
    }

    // ── The vertex buffer's blocks ───────────────────────────────────────────

    // A block of at least count vertices: a free one of its size; else from
    // the buffer's unused end; else, once the buffer is at its budget, a block
    // given up by the fans drawn longest ago (not this frame); else the buffer
    // grows, by a command the submit carries out before the upload. Never fails.
    private static VertexBlock BlockFor(GpuFrame f, GpuPaths p, int count)
    {
        int size = (int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(count, 64));
        int sizeClass = BitOperations.Log2((uint)size);
        VertexBlock? block = Sll.Pop(ref p.FreeBlocks[sizeClass]);
        if (block is not null) return block;
        if (p.VertexTail + size > p.VertexCapacity && p.VertexCapacity >= p.VertexBudget)
        {
            while (p.FanFirst is { } oldest && oldest.LastFrame != p.Frame)
            {
                DropFan(p, oldest);
                block = Sll.Pop(ref p.FreeBlocks[sizeClass]);
                if (block is not null) return block;
            }
        }
        if (p.VertexTail + size > p.VertexCapacity)
        {
            int capacity = Math.Max(p.VertexCapacity, 4096);
            while (p.VertexTail + size > capacity) capacity *= 2;
            ref var grow = ref f.Command(GpuCommandKind.GrowPathVertices);
            (grow.Count, grow.First) = (capacity, p.VertexTail);
            p.VertexCapacity = capacity;
            p.BufferGrows++;
        }
        // A block never handed out before: the only allocation, while the buffer grows.
        block = new VertexBlock { Start = p.VertexTail, Class = sizeClass };
        p.VertexTail += size;
        return block;
    }

    // ── Cells ────────────────────────────────────────────────────────────────

    // A new cell of the fan, w × h, on the page: its node first among the
    // fan's, and its packer cell. The fan's oldest cell goes when it holds
    // CellsPerFan, unless drawn this frame. Null, taking nothing, when the
    // page has no cell to spare this frame. The cells the packer took for it
    // are their fans' no longer.
    private static PathCell? CellFor(GpuPaths p, PathFan fan, int w, int h)
    {
        int held = 0;
        for (PathCell? c = fan.FirstCell; c is not null; c = c.Next) held++;
        if (held >= CellsPerFan && fan.LastCell is { } oldest && oldest.LastFrame != p.Frame) DropCell(p, oldest, free: true);
        // A node from the free list, or else a new one with the next id: the packer names owners by it.
        PathCell? cell = Sll.Pop(ref p.CellFree);
        if (cell is null)
        {
            cell = new PathCell { Id = ++p.CellNodes };
            if (cell.Id >= p.CellById.Length) Array.Resize(ref p.CellById, Math.Max(64, p.CellById.Length * 2));
            p.CellById[cell.Id] = cell;
        }
        ShelfCell? packed = p.Packer!.CellFromSize(w, h, cell.Id);
        // The owners of the cells it took lose them, whether or not it found one.
        foreach (int owner in p.Packer.Evicted()) DropCell(p, p.CellById[owner]!, free: false);
        if (packed is null)
        {
            Sll.Push(ref p.CellFree, cell);
            return null;
        }
        (cell.Fan, cell.Packed, cell.LastFrame) = (fan, packed, p.Frame);
        PushFront(ref fan.FirstCell, ref fan.LastCell, cell);
        return cell;
    }

    // A cell out of its fan's list and onto the free list; its packer cell
    // freed too when the packer did not take it itself.
    private static void DropCell(GpuPaths p, PathCell cell, bool free)
    {
        p.CellDrops++;
        if (free) p.Packer!.Free(cell.Packed);
        var fan = cell.Fan!;
        Dll.Remove(ref fan.FirstCell, ref fan.LastCell, cell);
        (cell.Fan, cell.Packed) = (null, null);
        Sll.Push(ref p.CellFree, cell);
    }

    private static void PushFront(ref PathCell? first, ref PathCell? last, PathCell cell)
    {
        cell.Prev = null;
        cell.Next = first;
        if (first is not null) first.Prev = cell;
        else last = cell;
        first = cell;
    }
}

/// <summary>
/// A path's flattened outline at one scale (a cache node of the path pass):
/// its key and everything the key stands for, its block of the vertex buffer
/// and its bounds, the coverage its cover writes, the frame that last drew it
/// and its cells. On the live list (least recently drawn first) and its key's
/// hash chain, or on the free list. A fan with no vertices draws nothing.
/// </summary>
internal sealed class PathFan : IDllClassNode<PathFan>, IHashClassNode<PathFan>
{
    public PathFan? Next { get; set; }      // the live list, or the free list
    public PathFan? Prev { get; set; }
    public PathFan? HashNext { get; set; }  // its key's chain, while live
    public ulong Key { get; set; }
    public int KeptId;              // the kept path's Id; -1 for a payload
    public UInt128 Content;         // the payload's content hash; 0 for a kept path
    public int Scale64;             // the scale it was flattened at, × 64
    public PathStroke Stroke;
    public PathFillRule Rule;       // the input's; a stroke's outline, once built, non-zero
    public VertexBlock? Block;      // its vertex block; null with no vertices
    public int Count;               // the vertices in its block (three a triangle)
    public float X0, Y0, X1, Y1;    // its vertices' bounds, local px
    public float Coverage;          // what its cover writes: 1, or a thin stroke's share of a pixel
    public ulong LastFrame;
    public PathCell? FirstCell, LastCell;   // its cells, most recently drawn first
}

/// <summary>
/// A fan's coverage at one transform (a cache node of the path pass): the
/// transform's linear part and the translation's quarter pixel it was covered
/// at, its cell of the page, and where it lands from the translation's whole
/// pixel. On its fan's list, or the free list. Its <see cref="Id"/> is the
/// owner the page's packer reports it by, fixed for the node's life.
/// </summary>
internal sealed class PathCell : IDllClassNode<PathCell>
{
    public PathCell? Next { get; set; }     // its fan's cells, or the free list
    public PathCell? Prev { get; set; }
    public int Id;
    public PathFan? Fan;
    public float M11, M12, M21, M22;
    public int Phase;               // the translation's quarter pixels: x | y << 2
    public ShelfCell? Packed;       // the page's cell
    public int X, Y, W, H;          // its device rect, from the translation's whole pixel
    public int U, V;                // its top-left on the page
    public ulong LastFrame;
}

/// <summary>A block of the path vertex buffer: a power of two of vertices from Start. A fan's, or on its size's free list.</summary>
internal sealed class VertexBlock : ISllClassNode<VertexBlock>
{
    public VertexBlock? Next { get; set; }
    public int Start;
    public int Class;               // log2 of its vertices
}

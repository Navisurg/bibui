using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Bibui.Core;
using Bibui.Core.Draw;
using Bibui.Stdlib;
using Bibui.Text;

namespace Bibui.Gl;

/// <summary>
/// A frame's GPU work, as data (#164): what a GPU draws for one
/// <see cref="DrawList"/>, made by a transformation that knows no graphics
/// API (<see cref="Build"/>) and sent by a thin submit per API (the GL one is
/// <see cref="GlRenderer"/>'s). The layers, top to bottom: the draw list
/// (what to draw), this (how a GPU draws it), the submit (which API).
///
/// <para><b>What it holds</b>, each list on an arena only it pushes onto, in
/// the order the submit reads it:</para>
/// <list type="bullet">
/// <item>the instances of the two streams (<see cref="ShapeInstance"/>,
/// <see cref="GlyphInstance"/>), uploaded whole;</item>
/// <item>the batches (<see cref="GpuBatch"/>): a run of one stream's instances
/// and the textures it binds;</item>
/// <item>the commands (<see cref="GpuCommand"/>), in order: which target is
/// drawn into, clears, uploads (glyph cells, a glyph too large for a cell,
/// the frame table's rows, gradient ramps) and draws of batches;</item>
/// <item>the frame table's rows (clips, transforms, palette, gradient
/// geometry), in runs: a run starts over when the rows an instance can name
/// run out (<see cref="TableRows"/>);</item>
/// <item>the ramps' texels, and the bytes uploads copy from (path vertices
/// among them);</item>
/// <item>the layers (<see cref="GpuLayer"/>): what is drawn into, copied
/// into or blurred off the window (a group composited at an alpha, through
/// a colour matrix or by a blend mode; a copy of what is under one; a blur's
/// source and passes), and the targets that hold them
/// (<see cref="GpuTarget"/>), which the submit gives GPU storage. Layers
/// whose lifetimes in the frame do not overlap share a target;</item>
/// <item>the path covers (<see cref="GpuCover"/>).</item>
/// </list>
///
/// <para><b>Memory.</b> The lists are bulk data, written in order and read in
/// order, thrown away whole: structs on arenas (rules C4, M4), popped to empty
/// as the next frame's build starts, so a steady frame allocates nothing. An
/// arena's capacity is a reservation of address space, whose pages the OS
/// commits as pushes first touch them; a frame past it is a fault, not a path
/// (until arenas grow in place, #146). The frame is its renderer's, on the
/// renderer's thread; <see cref="Release"/> frees it.</para>
///
/// <para><b>Kept between frames:</b> the glyph atlas (<see cref="Atlas"/>:
/// which cell holds which glyph node; the pages' texels are the GPU's only), the
/// path cache (<see cref="Paths"/>: fans and their cells, and where they are
/// in the GPU's buffer and page) and the counts the tests and the benchmark
/// read. Everything else of the build
/// is its cursor, valid while <see cref="Build"/> runs.</para>
///
/// <para><b>What it draws</b>: rects,
/// rounded rects, borders and shadows, lines, points, gradients, glyphs,
/// textures and texture lookups, clips, transforms; layers composited at an
/// opacity, through a colour matrix or by any blend mode; backdrop blur and
/// image blur, as passes of the blur program (GpuFrameLayers.cs); and paths
/// and dashed strokes, through the path pass (<see cref="GpuPaths"/>: covers
/// of fans into coverage cells, drawn with the op's paint), their mask blur
/// a blurred cell.</para>
/// </summary>
internal sealed unsafe partial class GpuFrame
{
    // ── What the GPU can take: the submit's, set once ────────────────────────

    /// <summary>The rows of one table run: what the shaders' uniform block holds.</summary>
    public int TableRows = 1024;

    /// <summary>The rows of one ramp run: what the ramp texture may be high.</summary>
    public int RampRows = 4096;

    /// <summary>The largest side of a texture: what the transient path texture and a blur's targets may be. A blur whose extent passes it is not blurred.</summary>
    public int MaxTextureSize = 4096;

    // ── The frame's data: pushed by Build, read by the submit ────────────────

    public Arena Shapes;        // ShapeInstance, the shape stream
    public Arena Glyphs;        // GlyphInstance, the glyph stream
    public Arena Batches;       // GpuBatch, in paint order
    public Arena Commands;      // GpuCommand, in the order the submit carries them out
    public Arena Table;         // Vector4, the frame table's rows, every run of the frame one after another
    public Arena Ramp;          // uint (R, G, B, A bytes), 256 texels a ramp row, every run one after another
    public Arena Bytes;         // what uploads copy from: atlas rects, big glyphs, path vertices
    public Arena Layers;        // GpuLayer, the frame's layers by GpuCommand.Layer - 1
    public Arena Targets;       // GpuTarget, what holds the layers, by GpuLayer.Target
    public Arena Covers;        // GpuCover, the path covers, by CoverPaths commands
    public int Width, Height;   // the window's framebuffer, px

    // ── Kept between frames ──────────────────────────────────────────────────

    /// <summary>The glyph atlas on the CPU: its pages' cells and an entry per glyph node. Its texels are the GPU's only.</summary>
    public readonly GpuAtlas Atlas = new();

    /// <summary>The path cache on the CPU: fans, their cells, the vertex buffer's blocks and the path page's cells.</summary>
    public readonly GpuPaths Paths = new();

    // Counted for the tests and the benchmark: flushes (draw commands), table
    // runs started over, and the batches of the last frame.
    public long Flushes, TableResets;
    public int LastFrameBatches;

    // The arenas' reservations, in bytes: past any frame bibui draws (#146 makes them grow in place).
    private const nuint InstanceBytes = 256u << 20, ListBytes = 64u << 20, ByteBytes = 256u << 20;

    public GpuFrame()
    {
        Shapes = Arena.Create(InstanceBytes);
        Glyphs = Arena.Create(InstanceBytes);
        Batches = Arena.Create(ListBytes);
        Commands = Arena.Create(ListBytes);
        Table = Arena.Create(ListBytes);
        Ramp = Arena.Create(ListBytes);
        Bytes = Arena.Create(ByteBytes);
        Layers = Arena.Create(ListBytes);
        Covers = Arena.Create(ListBytes);
        Targets = Arena.Create(ListBytes);
        _stack = Arena.Create(ListBytes);
        _runs = Arena.Create(ListBytes);
    }

    /// <summary>Frees the frame's arenas and the atlas's memory: the renderer is done with it.</summary>
    public static void Release(GpuFrame f)
    {
        foreach (var a in (ReadOnlySpan<Arena>)[f.Shapes, f.Glyphs, f.Batches, f.Commands, f.Table, f.Ramp, f.Bytes, f.Layers, f.Targets, f.Covers, f._stack, f._runs]) a.Release();
        (f.Shapes, f.Glyphs, f.Batches, f.Commands, f.Table, f.Ramp, f.Bytes, f.Layers, f.Targets, f.Covers, f._stack, f._runs) = (default, default, default, default, default, default, default, default, default, default, default, default);
        GpuAtlas.Dispose(f.Atlas);
        GpuPaths.Release(f.Paths);
    }

    /// <summary>Everything pushed on <paramref name="a"/>, which holds only <typeparamref name="T"/>s, from its start.</summary>
    public static Span<T> All<T>(Arena a) where T : unmanaged => MemoryMarshal.Cast<byte, T>(a.Span(a.BytesSince(0)));

    /// <summary>How many <typeparamref name="T"/>s are pushed on <paramref name="a"/>.</summary>
    public static int CountOf<T>(Arena a) where T : unmanaged => (int)(a.Pos / (nuint)sizeof(T));

    // ── The build's cursor: valid while Build runs ───────────────────────────

    private DrawList _list = null!;
    private TextureTable<GpuTexture> _textures = null!;
    private DrawState _state;
    private Arena _stack;                   // DrawState: the states pushes replaced
    private Arena _runs;                    // GpuAtlasRun: the atlas's open runs of new cells, in the order their regions were pushed on Bytes
    private int _flushed;                   // batches before this are in a draw command
    private bool _clearPending;             // a clear asked for and not yet in a command, of the target drawn into now
    private Rgba _clearColor;
    private int _tableRun;                  // the current table run's first row in Table
    private int _tableUploaded;             // its rows already in an upload command
    private uint _tableGen;                 // counted up when a table run starts (S6): a row of another gen is gone
    private int _rampRun, _rampUploaded;    // the current ramp run's first row in Ramp, and its rows already uploaded
    private ulong _touchEpoch;              // counted up at each advance of the atlas's packers; kept between frames
    private int _freeTarget;                // the first target no layer holds now, by Targets index + 1; 0: none
    private int _givenBack;                 // targets given back so far this frame: GpuTarget.GivenBack and GpuLayer.Opened count it

    // The palette's direct-mapped cache: a colour's row in the table run, valid while its gen is the run's.
    private readonly uint[] _paletteKeys = new uint[64];
    private readonly ushort[] _paletteRows = new ushort[64];
    private readonly uint[] _paletteGens = new uint[64];

    // ── The build ────────────────────────────────────────────────────────────

    /// <summary>
    /// Makes <paramref name="f"/> the GPU work of <paramref name="list"/>,
    /// drawn into a framebuffer of <paramref name="width"/> × <paramref name="height"/>
    /// px, with the app's textures in <paramref name="textures"/>. What the
    /// frame held before is gone. Makes no call to any graphics API: the
    /// glyphs it misses are rasterised by the text layer into the atlas's
    /// page on the CPU, and their cells uploaded by commands.
    /// </summary>
    public static void Build(GpuFrame f, DrawList list, int width, int height, TextureTable<GpuTexture> textures)
    {
        f._list = list;
        f._textures = textures;
        f.BeginFrame(width, height);
        var ops = list.Ops;
        for (int k = 0; k < ops.Length; k++)
        {
            ref readonly var op = ref ops[k];
            switch (op.Kind)
            {
                case DrawOpKind.Clear: f.Clear(op.Color); break;
                case DrawOpKind.PushClip: f.PushClip(op.Rect); break;
                case DrawOpKind.PushTransform: f.PushTransform(op.Matrix); break;
                case DrawOpKind.PushBlendMode:
                    // SrcOver composites as if there were no layer: none is made.
                    f.Push();
                    if (op.Blend != BlendMode.SrcOver) f.OpenLayer(255, op.Blend, -1);
                    break;
                case DrawOpKind.PushColorMatrix:
                {
                    var m = list.Floats.Slice(op.Start, op.Count);
                    f.Push();
                    // The identity is no layer; an opacity is a layer at an alpha; another
                    // matrix a layer through it. A matrix with no number in it composites
                    // nothing: dropped here, once (C6).
                    if (ColorMatrices.IsIdentity(m)) break;
                    if (ColorMatrices.IsOpacity(m, out byte alpha)) { if (alpha < 255) f.OpenLayer(alpha, BlendMode.SrcOver, -1); }
                    else f.OpenLayer(Finite(m) ? (byte)255 : (byte)0, BlendMode.SrcOver, op.Start);
                    break;
                }
                case DrawOpKind.Pop: f.Pop(); break;
                case DrawOpKind.Rect: f.Rect(op); break;
                case DrawOpKind.Line:
                    if (op.Dashed) f.DashedLine(op);
                    else f.Line(op.A, op.B, op.C, op.D, op);
                    break;
                case DrawOpKind.Points: f.Points(op); break;
                case DrawOpKind.Texture: f.Texture(op); break;
                case DrawOpKind.Glyphs: f.GlyphRun(op); break;
                case DrawOpKind.Path: f.Path(op); break;
                case DrawOpKind.BackdropBlur: f.BackdropBlur(op); break;
            }
        }
        while (CountOf<DrawState>(f._stack) > 0) f.Pop();
        f.Flush();
        // A run whose glyphs were all outside the clip has no draw to flush it.
        f.CloseRuns();
        f.IssueClear();
        f.LastFrameBatches = CountOf<GpuBatch>(f.Batches);
        GpuPaths.EndFrame(f.Paths);
        (f._list, f._textures) = (null!, null!);
    }

    private void BeginFrame(int width, int height)
    {
        foreach (var a in (ReadOnlySpan<Arena>)[Shapes, Glyphs, Batches, Commands, Table, Ramp, Bytes, Layers, Targets, Covers, _stack, _runs]) a.PopTo(0);
        (Width, Height) = (width, height);
        (_freeTarget, _givenBack) = (0, 0);
        _tableGen++;
        (_tableRun, _tableUploaded, _rampRun, _rampUploaded, _flushed) = (0, 0, 0, 0, 0);
        Table.Push<Vector4>(1)[0] = new Vector4(-1e7f, -1e7f, 1e7f, 1e7f);   // the run's row 0: no clip
        _state = new DrawState { Matrix = Matrix3x2.Identity, Scale = 1f, ClipX1 = width, ClipY1 = height };
        _clearPending = false;

        if (_list.Fonts is { } fonts) GpuAtlas.BindTo(Atlas, fonts);
        GpuAtlas.Advance(Atlas);
        _touchEpoch++;
        GpuPaths.BeginFrame(Paths);
        Target();
    }

    /// <summary>A new command of <paramref name="kind"/>, last in the frame's order, zeroed but for its kind.</summary>
    public ref GpuCommand Command(GpuCommandKind kind)
    {
        ref var c = ref Commands.Push<GpuCommand>(1)[0];
        c.Kind = kind;
        return ref c;
    }

    // What is drawn from here on goes into the target of the current state: the window, or its innermost layer.
    private void Target()
    {
        var (x, y, w, h) = FramebufferRect();
        ref var c = ref Command(GpuCommandKind.Target);
        (c.Layer, c.X, c.Y, c.W, c.H) = (_state.Layer, x, y, w, h);
    }

    // ── Clip, transform, layers ──────────────────────────────────────────────

    private void Push() => _stack.Push<DrawState>(1)[0] = _state;

    private void Pop()
    {
        int depth = CountOf<DrawState>(_stack);
        if (depth == 0) return;   // a pop past the pushes does nothing
        var below = All<DrawState>(_stack)[depth - 1];
        _stack.PopTo((nuint)(depth - 1) * (nuint)sizeof(DrawState));
        int layer = _state.Layer;
        _state = below;
        if (layer != below.Layer) CloseLayer(layer);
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

    // The framebuffer drawn into now (the window's, or the innermost layer's), as a device rect.
    private (int X, int Y, int W, int H) FramebufferRect()
    {
        if (_state.Layer == 0) return (0, 0, Width, Height);
        var l = All<GpuLayer>(Layers)[_state.Layer - 1];
        return (l.X, l.Y, l.W, l.H);
    }

    // ── The frame table ──────────────────────────────────────────────────────

    // A row of the run for texels, starting a run over (after a flush) when
    // the rows an instance can name run out: not a failure, a frame with that
    // many clips and colours is only slower.
    private ushort NewRows(int texels)
    {
        if (TableFull(texels)) TableReset();
        int row = CountOf<Vector4>(Table) - _tableRun;
        Table.Push<Vector4>(texels);
        return (ushort)row;
    }

    private bool TableFull(int texels) => CountOf<Vector4>(Table) - _tableRun + texels > TableRows;

    // What is drawn so far is in a draw command, and a run starts: every row
    // made before belongs to the old generation, and is made again when asked.
    private void TableReset()
    {
        Flush();
        TableResets++;
        _tableGen++;
        _tableRun = CountOf<Vector4>(Table);
        _tableUploaded = 0;
        Table.Push<Vector4>(1)[0] = new Vector4(-1e7f, -1e7f, 1e7f, 1e7f);
    }

    private ref Vector4 Row(ushort row) => ref All<Vector4>(Table)[_tableRun + row];

    private ushort ClipRow()
    {
        if (_state.ClipGen == _tableGen) return _state.ClipRow;
        ushort row = NewRows(1);
        Row(row) = new Vector4(_state.ClipX0, _state.ClipY0, _state.ClipX1, _state.ClipY1);
        (_state.ClipRow, _state.ClipGen) = (row, _tableGen);
        return row;
    }

    private ushort TransformRow()
    {
        if (_state.TransformGen == _tableGen) return _state.TransformRow;
        ushort row = NewRows(2);
        var m = _state.Matrix;
        Row(row) = new Vector4(m.M11, m.M12, m.M21, m.M22);
        Row((ushort)(row + 1)) = new Vector4(m.M31, m.M32, _state.Scale, 0f);
        (_state.TransformRow, _state.TransformGen) = (row, _tableGen);
        return row;
    }

    // A colour's palette row: sRGB values, straight alpha. Found again through
    // a 64-entry direct-mapped cache keyed by the colour itself.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private ushort PaletteRow(uint argb)
    {
        int slot = (int)((argb * 2654435761u) >> 26);
        if (_paletteGens[slot] == _tableGen && _paletteKeys[slot] == argb) return _paletteRows[slot];
        ushort row = NewRows(1);
        Row(row) = new Vector4(((argb >> 16) & 255) / 255f, ((argb >> 8) & 255) / 255f, (argb & 255) / 255f, (argb >> 24) / 255f);
        (_paletteKeys[slot], _paletteRows[slot], _paletteGens[slot]) = (argb, row, _tableGen);
        return row;
    }

    // ── Instances and batches ────────────────────────────────────────────────

    // The batch a shape instance with these device bounds and textures joins:
    // the latest shapes' batch since the last flush, if nothing after it
    // overlaps the bounds (at most the last 8 batches are looked at) and it
    // has slots for the textures; else a new batch. Its slots for the
    // textures come back.
    private ref GpuBatch ShapeBatch(float x0, float y0, float x1, float y1, uint texA, uint texB, out int slotA, out int slotB)
    {
        int next = CountOf<ShapeInstance>(Shapes);
        var batches = All<GpuBatch>(Batches);
        for (int i = batches.Length - 1; i >= _flushed && i >= batches.Length - 8; i--)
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
        ref var fresh = ref Batches.Push<GpuBatch>(1)[0];
        fresh.Stream = 0;
        fresh.First = next;
        (fresh.X0, fresh.Y0, fresh.X1, fresh.Y1) = (x0, y0, x1, y1);
        Slots(ref fresh, texA, texB, out slotA, out slotB);
        return ref fresh;
    }

    // The batch's slots for up to two textures (0: none), taking new slots for
    // those it does not hold; false, taking none, when they do not fit.
    private static bool Slots(ref GpuBatch b, uint texA, uint texB, out int slotA, out int slotB)
    {
        slotA = slotB = 0;
        int a = texA == 0 ? 0 : SlotOf(ref b, texA);
        int c = texB == 0 ? 0 : SlotOf(ref b, texB);
        int need = (a < 0 ? 1 : 0) + (c < 0 && texB != texA ? 1 : 0);
        if (b.SlotCount + need > GpuBatch.MaxSlots) return false;
        if (a < 0) a = AddSlot(ref b, texA);
        if (c < 0) c = texB == texA ? a : AddSlot(ref b, texB);
        (slotA, slotB) = (a, c);
        return true;
    }

    private static int SlotOf(ref GpuBatch b, uint texture)
    {
        for (int i = 0; i < b.SlotCount; i++) if (b.Slots[i] == texture) return i;
        return -1;
    }

    private static int AddSlot(ref GpuBatch b, uint texture)
    {
        b.Slots[b.SlotCount] = texture;
        return b.SlotCount++;
    }

    private static void Grow(ref GpuBatch b, float x0, float y0, float x1, float y1)
    {
        b.X0 = MathF.Min(b.X0, x0);
        b.Y0 = MathF.Min(b.Y0, y0);
        b.X1 = MathF.Max(b.X1, x1);
        b.Y1 = MathF.Max(b.Y1, y1);
    }

    // The next shape instance, zeroed, in the batch ShapeBatch chose.
    private ref ShapeInstance NewShape(ref GpuBatch batch)
    {
        batch.Count++;
        return ref Shapes.Push<ShapeInstance>(1)[0];
    }

    // Glyph instances first .. first + count, just written, all sampling one
    // atlas page, joined to the latest glyphs' batch since the last flush when
    // it samples that page and nothing after it overlaps them, else a batch.
    private void GlyphBatch(int first, int count, float x0, float y0, float x1, float y1, byte page)
    {
        if (count == 0) return;
        var batches = All<GpuBatch>(Batches);
        for (int i = batches.Length - 1; i >= _flushed && i >= batches.Length - 8; i--)
        {
            ref var b = ref batches[i];
            if (b.Stream == 1)
            {
                if (b.First + b.Count != first || b.Page != page) break;
                b.Count += count;
                Grow(ref b, x0, y0, x1, y1);
                return;
            }
            if (b.X0 < x1 && x0 < b.X1 && b.Y0 < y1 && y0 < b.Y1) break;
        }
        ref var fresh = ref Batches.Push<GpuBatch>(1)[0];
        (fresh.Stream, fresh.Page) = (1, page);
        (fresh.First, fresh.Count) = (first, count);
        (fresh.X0, fresh.Y0, fresh.X1, fresh.Y1) = (x0, y0, x1, y1);
    }

    // ── Flushing ─────────────────────────────────────────────────────────────

    /// <summary>
    /// The batches since the last flush become a draw command, after the
    /// uploads they need: the atlas's new cells, the table run's new rows and
    /// the ramp run's new rows. Nothing when there are none.
    /// </summary>
    private void Flush()
    {
        int batches = CountOf<GpuBatch>(Batches);
        if (batches == _flushed) return;
        IssueClear();
        Flushes++;
        Uploads();
        ref var draw = ref Command(GpuCommandKind.Draw);
        (draw.First, draw.Count) = (_flushed, batches - _flushed);
        _flushed = batches;
    }

    // Upload commands for what was written since the last ones: the atlas
    // pages' new cells (their open runs closed), the table run's new rows and
    // the ramp run's new rows. For a draw, or a blur pass, that reads them.
    // The frame's uploads all read one buffer, Bytes, which the submit gives
    // the GPU at once.
    private void Uploads()
    {
        CloseRuns();
        int rows = CountOf<Vector4>(Table) - _tableRun;
        if (rows > _tableUploaded)
        {
            ref var up = ref Command(GpuCommandKind.UploadTable);
            (up.Start, up.Count) = (_tableRun, rows);
            _tableUploaded = rows;
        }
        int rampRows = CountOf<uint>(Ramp) / 256 - _rampRun;
        if (rampRows > _rampUploaded)
        {
            ref var up = ref Command(GpuCommandKind.UploadRamp);
            (up.Start, up.First, up.Count) = (_rampRun, _rampUploaded, rampRows - _rampUploaded);
            _rampUploaded = rampRows;
        }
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
        Rgba color, in DrawOp op)
    {
        if (!float.IsFinite(x0 + y0 + x1 + y1 + rx + ry + stroke + soft)) return;   // dropped once, at the op (C6)
        float grow = 1f + 3f * soft * _state.Scale + (kind == GlShaders.KindBorder || kind == GlShaders.KindSegment ? stroke * 0.5f * _state.Scale : 0f);
        var (bx0, by0, bx1, by1) = kind == GlShaders.KindSegment
            ? DeviceBounds(MathF.Min(x0, x1), MathF.Min(y0, y1), MathF.Max(x0, x1), MathF.Max(y0, y1), grow)
            : DeviceBounds(x0, y0, x1, y1, grow);
        if (bx1 <= _state.ClipX0 || by1 <= _state.ClipY0 || bx0 >= _state.ClipX1 || by0 >= _state.ClipY1) return;

        // The rows the instance names (its transform, its gradient, its clip), all in one run.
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

        ref var s = ref PaintedShape(kind, flags, x0, y0, x1, y1, bx0, by0, bx1, by1, color, op, 0, device: false, out _);
        (s.Rx, s.Ry, s.Stroke, s.Soft) = ((Half)rx, (Half)ry, (Half)stroke, (Half)soft);
        s.Transform = transform;
    }

    // What every shape instance has, written once: the paint's gradient (a
    // ramp row, and its geometry a table row, in local px or, for a path's
    // cell, device px), the clip's row, and a batch that holds the instance
    // over its device bounds and binds texture (0: none) in the slot that
    // comes back. The caller has made room for the rows (TableFull), and
    // writes the fields that are its kind's own.
    private ref ShapeInstance PaintedShape(int kind, int flags, float x0, float y0, float x1, float y1,
        float bx0, float by0, float bx1, float by1, Rgba color, in DrawOp op, uint texture, bool device, out int slot)
    {
        ushort paint = 0;
        uint extra = 0;
        if (op.Shading is { Present: true, ColorCount: > 0 } shading)
        {
            flags |= shading.Type == GradientType.Radial ? GlShaders.FlagRadial : GlShaders.FlagLinear;
            paint = RampRow(shading);
            extra = GradientRow(shading, device);
        }
        ushort clip = ClipRow();
        ref var batch = ref ShapeBatch(bx0, by0, bx1, by1, texture, 0, out slot, out _);
        ref var s = ref NewShape(ref batch);
        (s.X0, s.Y0, s.X1, s.Y1) = (x0, y0, x1, y1);
        s.Color = Bytes4(color);
        s.Kind = (ushort)(kind | flags << 8);
        s.Clip = clip;
        s.Paint = paint;
        s.Extra = extra;
        return ref s;
    }

    // An Rgba (0xAARRGGBB) as the bytes R, G, B, A.
    private static uint Bytes4(Rgba c) => (uint)c.R | (uint)c.G << 8 | (uint)c.B << 16 | (uint)c.A << 24;

    private void Rect(in DrawOp op)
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
            Shape(GlShaders.KindShadow, 0, x0, y0, x1, y1, rx, ry, 0f, sigma, paint.Color, op);
            return;
        }
        switch (paint.Style)
        {
            case PaintStyle.Stroke:
            {
                if (op.Dashed)
                {
                    DashedRect(x0, y0, x1, y1, rx, ry, op);
                    return;
                }
                // A hairline is a device pixel wide.
                float stroke = w > 0f ? w : 1f / _state.Scale;
                Clamp(x0, y0, x1, y1, ref rx, ref ry);
                Shape(GlShaders.KindBorder, flags, x0, y0, x1, y1, rx, ry, stroke, 0f, paint.Color, op);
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
        Shape(GlShaders.KindRect, flags, x0, y0, x1, y1, rx, ry, 0f, 0f, paint.Color, op);
    }

    // An opaque sharp rect on whole device pixels, drawn when nothing is
    // waiting to be drawn before it (a page's background, as a frame or a
    // layer starts), is a clear of its rect: it writes its pixels without
    // reading them, where an instance would blend every one. The same pixels;
    // only the GPU's work differs. False, doing nothing, for any other rect.
    private bool ClearedOpaque(float x0, float y0, float x1, float y1, Rgba color)
    {
        if (CountOf<GpuBatch>(Batches) != _flushed || _state.General) return false;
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
        ref var c = ref Command(GpuCommandKind.Clear);
        (c.X, c.Y, c.W, c.H, c.Color) = ((int)dx0 - fx, (int)dy0 - fy, (int)(dx1 - dx0), (int)(dy1 - dy0), color);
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
    private void Line(float ax, float ay, float bx, float by, in DrawOp op)
    {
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
            Shape(GlShaders.KindRect, flags, x0, y0, x1, y1, 0f, 0f, 0f, 0f, color, op);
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
        Shape(GlShaders.KindSegment, flags, ax, ay, bx, by, 0f, 0f, w, 0f, color, op);
    }

    // Points as the managed renderer draws them: a square or a circle per point
    // (round caps), a segment per pair, or a segment per pair of neighbours.
    private void Points(in DrawOp op)
    {
        var points = _list.Points.Slice(op.Start, op.Count);
        var paint = op.Paint;
        switch (op.Mode)
        {
            case PointMode.Points:
            {
                float h = MathF.Max(paint.StrokeWidth, 1f) * 0.5f;
                int flags = paint.IsAntialias ? 0 : GlShaders.FlagAliased;
                float r = paint.StrokeCap == StrokeCap.Round ? h : 0f;
                foreach (var p in points)
                    Shape(GlShaders.KindRect, flags, p.X - h, p.Y - h, p.X + h, p.Y + h, r, r, 0f, 0f, paint.Color, op);
                break;
            }
            case PointMode.Lines:
                for (int i = 0; i + 1 < points.Length; i += 2) Line(points[i].X, points[i].Y, points[i + 1].X, points[i + 1].Y, op);
                break;
            default:
                for (int i = 0; i + 1 < points.Length; i++) Line(points[i].X, points[i].Y, points[i + 1].X, points[i + 1].Y, op);
                break;
        }
    }

    // ── Gradients ────────────────────────────────────────────────────────────

    // A ramp row of 256 texels, in the current ramp run: the colours and stops
    // interpolated in sRGB values, unpremultiplied, clamped at the ends, as
    // Skia does. Stops given one per colour are used; otherwise the colours
    // are spread evenly. A run full to the ramp texture's height is drawn, and
    // a run starts.
    private ushort RampRow(in Shading s)
    {
        int rows = CountOf<uint>(Ramp) / 256 - _rampRun;
        if (rows >= Math.Min(RampRows, 65535))
        {
            Flush();
            (_rampRun, _rampUploaded, rows) = (CountOf<uint>(Ramp) / 256, 0, 0);
        }
        var colors = _list.Colors.Slice(s.ColorStart, s.ColorCount);
        var stops = _list.Floats.Slice(s.StopStart, s.StopCount);
        bool given = stops.Length == colors.Length;
        int n = colors.Length;
        var row = Ramp.Push<uint>(256);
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
            row[i] = Bytes4(c);
        }
        return (ushort)rows;

        static float Stop(ReadOnlySpan<float> stops, bool given, int i, int n) => given ? Math.Clamp(stops[i], 0f, 1f) : i / (float)(n - 1);
        static Rgba Mix(Rgba a, Rgba b, float f) => new(M(a.R, b.R, f), M(a.G, b.G, f), M(a.B, b.B, f), M(a.A, b.A, f));
        static byte M(byte a, byte b, float f) => (byte)MathF.Round(a + (b - a) * f);
    }

    // The gradient's geometry in the instance's units: device px when the
    // transform is folded into the coordinates or the instance is in device
    // px (a path's cell), local px otherwise.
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
        ushort row = NewRows(1);
        Row(row) = s.Type == GradientType.Radial
            ? new Vector4(start.X, start.Y, radius, 0f)
            : new Vector4(start.X, start.Y, end.X, end.Y);
        return row;
    }

    // ── Textures ─────────────────────────────────────────────────────────────

    // A texture into its rect, plainly or through a table; a released texture
    // or table draws nothing. The paint's alpha modulates it. With an image
    // blur, what is drawn is the blur of the texture's look, a layer grown by
    // the blur's reach (GpuFrameLayers.cs).
    private void Texture(in DrawOp op)
    {
        if (_textures.Get(op.Texture) is not { } texture) return;
        var lookup = _list.LookupAt(op.Resource);
        GpuTexture? table = null;
        if (!lookup.IsNone && (table = _textures.Get(lookup.Table)) is null) return;
        var r = op.Rect;
        float x0 = MathF.Min(r.Left, r.Right), x1 = MathF.Max(r.Left, r.Right);
        float y0 = MathF.Min(r.Top, r.Bottom), y1 = MathF.Max(r.Top, r.Bottom);
        if (!(x1 > x0 && y1 > y0) || !float.IsFinite(x0 + y0 + x1 + y1)) return;
        var plan = op.ImageBlurSigma > 0f ? BlurPlanFor(op.ImageBlurSigma * texture.Width / (x1 - x0), texture.Width, texture.Height, MaxTextureSize) : default;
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
        uint source = texture.Name | (nearest ? GpuTexture.NearestBit : 0), lookupTable = table is null ? 0 : table.Name | GpuTexture.NearestBit;
        uint extra = table is null ? 0u : (uint)lookup.X | (uint)lookup.Y << 8;
        // Its texels across the rect, left to right and top to bottom.
        int ua = 0, va = 0, ub = texture.Width, vb = texture.Height;
        if (plan.Step != 0)
        {
            int result = BlurredTexture(plan, kind, source, lookupTable, format, extra, 0, 0, texture.Width, texture.Height);
            (kind, format, source, lookupTable, extra, nearest) = (GlShaders.KindImage, GlShaders.FormatLayer, GpuTexture.RefLayer | (uint)(result - 1), 0, 0, false);
            // A target's rows are bottom up; the halved result's outer texel is left out.
            (ua, va, ub, vb) = (1, plan.Height / plan.Step - 1, plan.Width / plan.Step - 1, 1);
            GiveBack(result);
        }

        int flags = (op.Paint.IsAntialias ? 0 : GlShaders.FlagAliased) | (nearest ? GlShaders.FlagNearest : 0);
        if (TableFull(3)) TableReset();   // the transform's rows and the clip's, in one run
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
        ref var s = ref NewShape(ref batch);
        // A folded transform that flips an axis flips the texels with it.
        bool flipX = x1 < x0, flipY = y1 < y0;
        (s.X0, s.X1) = flipX ? (x1, x0) : (x0, x1);
        (s.Y0, s.Y1) = flipY ? (y1, y0) : (y0, y1);
        s.Color = Bytes4(op.Paint.Color);
        s.Kind = (ushort)(kind | flags << 8);
        s.Clip = clip;
        s.Paint = (ushort)(slot | tableSlot << 4 | format << 8);
        s.Transform = transform;
        (s.U0, s.U1) = flipX ? ((ushort)ub, (ushort)ua) : ((ushort)ua, (ushort)ub);
        (s.V0, s.V1) = flipY ? ((ushort)vb, (ushort)va) : ((ushort)va, (ushort)vb);
        s.Extra = extra;
    }

    private static int FormatOf(TextureFormat format) => format switch
    {
        TextureFormat.R8 => GlShaders.FormatR8,
        TextureFormat.RG8 => GlShaders.FormatRg8,
        TextureFormat.A8 => GlShaders.FormatA8,
        TextureFormat.BGRA8 => GlShaders.FormatBgra8,
        _ => GlShaders.FormatRgba8,
    };

    // ── Glyphs ───────────────────────────────────────────────────────────────

    // Half a quarter pixel: a pen lands on the quarter pixel x + 1/8 floors to.
    private const float SubpixelBias = 1f / 8f;

    // Each entry's glyph node drawn from its cell, at the entry's pen: its
    // whole pixel (x + 1/8 floored, or rounded for a colour glyph; y rounded)
    // plus the node's box. Per glyph
    // on a hit: the node looked up and its generation compared, the atlas
    // entry's compared, the cell touched once a frame, and 16 bytes written.
    // An entry whose node has been freed since it was recorded is not drawn
    // (counted as stale): it names a glyph that is gone. The pens are device
    // px, so the transform is not applied; the clip is. A batch samples one
    // page, so a run with colour glyphs among its text is batched by page
    // (GlyphBatches).
    private void GlyphRun(in DrawOp op)
    {
        var entries = _list.GlyphEntries.Slice(op.Start, op.Count);
        if (entries.IsEmpty || _list.Fonts is not { } fonts) return;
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

        // Room for every entry, written in order; what is not written is popped at the end.
        int first = CountOf<GlyphInstance>(Glyphs), n = 0;
        var at = Glyphs.Push<GlyphInstance>(entries.Length);
        int written = 0;
        int bx0 = int.MaxValue, by0 = int.MaxValue, bx1 = int.MinValue, by1 = int.MinValue;
        ulong epoch = _touchEpoch;
        bool mixed = false;     // a colour glyph is among the instances since first: they are batched by page
        for (int g = 0; g < entries.Length; g++)
        {
            ref readonly var e = ref entries[g];
            if (TextLayer.GlyphNodeOf(fonts, e.Glyph).Gen == 0) { Atlas.Stale++; continue; }
            int index = e.Glyph.Id;
            ref var entry = ref GpuAtlas.EntryOf(Atlas, index);
            if (entry.Gen != e.Glyph.Gen || (entry.Cell is null && Kept(entry.Box)))
            {
                // A miss: derived from the node, rasterised into a cell. When
                // every cell that could make room is drawn by a batch not yet
                // in a draw command, what is written so far is drawn, and the
                // packer may take any cell again.
                if (!Miss(fonts, e.Glyph, ref entry))
                {
                    GlyphBatches(first, n, bx0, by0, bx1, by1, mixed);
                    (first, n) = (first + n, 0);
                    (bx0, by0, bx1, by1) = (int.MaxValue, int.MaxValue, int.MinValue, int.MinValue);
                    Full(fonts, e.Glyph, ref entry);
                    epoch = _touchEpoch;
                }
            }
            GlyphFormat format = entry.Box.Format;
            if (format != GlyphFormat.Coverage)
            {
                if (format == GlyphFormat.Empty) continue;
                mixed = true;
            }
            int x = float.ConvertToIntegerNative<int>(MathF.Floor(e.Position.X + SubpixelBias)) + entry.Box.Left;
            int y = float.ConvertToIntegerNative<int>(MathF.Floor(e.Position.Y + 0.5f)) - entry.Box.Top;
            // A colour glyph's raster has no phase: it sits on the nearer whole pixel, as Skia puts it.
            if (format == GlyphFormat.Color) x = float.ConvertToIntegerNative<int>(MathF.Floor(e.Position.X + 0.5f)) + entry.Box.Left;
            int w = entry.Box.Width, h = entry.Box.Height;
            if (x >= cx1 || y >= cy1 || x + w <= cx0 || y + h <= cy0) continue;
            if (entry.Cell is null)
            {
                // Larger than a cell: drawn from a texture of its own, each time.
                GlyphBatches(first, n, bx0, by0, bx1, by1, mixed);
                (first, n) = (first + n, 0);
                (bx0, by0, bx1, by1) = (int.MaxValue, int.MaxValue, int.MinValue, int.MinValue);
                Big(fonts, e.Glyph, entry.Box, x, y, e.Color);
                if (gen != _tableGen) (clip, colored, gen) = (ClipRow(), false, _tableGen);
                continue;
            }
            if (!colored || e.Color.Argb != argb)
            {
                if (TableFull(1))
                {
                    // The run starts over: what is written so far is drawn first, with the rows it names.
                    GlyphBatches(first, n, bx0, by0, bx1, by1, mixed);
                    (first, n) = (first + n, 0);
                    (bx0, by0, bx1, by1) = (int.MaxValue, int.MaxValue, int.MinValue, int.MinValue);
                    TableReset();
                    (clip, gen) = (ClipRow(), _tableGen);
                }
                (argb, colored) = (e.Color.Argb, true);
                color = PaletteRow(argb);
            }
            if (entry.Touched != epoch) Touch(ref entry);
            at[written++] = new GlyphInstance
            {
                X = (short)x, Y = (short)y, AtlasX = entry.X, AtlasY = entry.Y,
                W = (byte)w, H = (byte)h, Color = color, Clip = clip,
            };
            // The colour page, set apart: a page computed in the initialiser made every glyph's write slower.
            if (format == GlyphFormat.Color) at[written - 1].Page = (byte)Atlas.Color.Index;
            n++;
            bx0 = Math.Min(bx0, x);
            by0 = Math.Min(by0, y);
            bx1 = Math.Max(bx1, x + w);
            by1 = Math.Max(by1, y + h);
        }
        GlyphBatches(first, n, bx0, by0, bx1, by1, mixed);
        Glyphs.PopTo((nuint)(first + n) * (nuint)sizeof(GlyphInstance));
    }

    // Glyph instances first .. first + count, just written, as batches: one,
    // of the coverage page, or where colour glyphs are among them (mixed), a
    // batch for each stretch of one page, since a batch samples one page.
    // Kept out of GlyphRun's loop, which then carries no page of its own.
    private void GlyphBatches(int first, int count, float x0, float y0, float x1, float y1, bool mixed)
    {
        if (!mixed)
        {
            GlyphBatch(first, count, x0, y0, x1, y1, 0);
            return;
        }
        var all = All<GlyphInstance>(Glyphs);
        for (int start = first, end = first + count; start < end;)
        {
            byte page = all[start].Page;
            int bx0 = int.MaxValue, by0 = int.MaxValue, bx1 = int.MinValue, by1 = int.MinValue, i = start;
            for (; i < end && all[i].Page == page; i++)
            {
                ref readonly var g = ref all[i];
                (bx0, by0, bx1, by1) = (Math.Min(bx0, g.X), Math.Min(by0, g.Y), Math.Max(bx1, g.X + g.W), Math.Max(by1, g.Y + g.H));
            }
            GlyphBatch(start, i - start, bx0, by0, bx1, by1, page);
            start = i;
        }
    }

    // A miss, out of the loop: the entry derived from the node and, when it is
    // kept, a cell found and the raster written into its page's run. False
    // when every cell that could make room is drawn by a batch not yet in a
    // draw command (Full then makes room).
    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool Miss(Fonts fonts, GlyphRef glyph, ref GpuAtlasEntry entry)
    {
        if (!GpuAtlas.Derive(Atlas, fonts, glyph, ref entry)) return true;
        if (!GpuAtlas.CellFor(Atlas, glyph.Id, ref entry)) return false;
        IntoRun(fonts, glyph, entry);
        return true;
    }

    // Every cell of the miss's page that could make room is drawn by a batch
    // not yet in a draw command: what is written so far becomes one, after
    // the uploads it names, the packers may take any cell again, and the miss
    // gets its cell. A cell taken now may be one a draw before the flush
    // samples: its upload is a command after that draw, from bytes of its
    // own, and the uploads before the draw read bytes nothing writes again
    // this frame (Bytes is only pushed onto), so each draw samples what was
    // in its cells when it was recorded. The GL submit keeps command order.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void Full(Fonts fonts, GlyphRef glyph, ref GpuAtlasEntry entry)
    {
        Atlas.FullFlushes++;
        Flush();
        GpuAtlas.Advance(Atlas);
        _touchEpoch++;
        GpuAtlas.CellFor(Atlas, glyph.Id, ref entry);
        IntoRun(fonts, glyph, entry);
    }

    // ── Atlas uploads: runs of new cells ─────────────────────────────────────
    //
    // The pages keep no texels on the CPU: a new glyph is rasterised by the
    // text layer straight into Bytes, where its upload reads it. Cells taken
    // side by side on a shelf, as a cold frame's mostly are, share a run
    // (GpuAtlasRun): a region of Bytes reserved with rows as wide as the page
    // from the run's left, each raster written at its cell's column. A shelf
    // can have a run open while others do, so glyphs of several sizes in one
    // line still make about a rect a shelf (#166). An upload covers only new
    // cells, never a cell between them that did not change.
    //
    // The runs close together, before the draw that samples them: each
    // becomes one upload, its rows packed down to its width, the regions one
    // after another, so the bytes the submit gives GL are the rasters' and
    // little else. A region with other bytes pushed after it (a path's
    // vertices) stays where it is: the runs after those bytes pack after them.

    // The entry's raster, whose cell CellFor just found, into a run: the open
    // one of its page that ends where the cell starts on its shelf, else a new one.
    private void IntoRun(Fonts fonts, GlyphRef glyph, in GpuAtlasEntry entry)
    {
        var box = entry.Box;
        var page = GpuAtlas.PageOf(Atlas, box.Format);
        var cell = entry.Cell!;
        int bpp = page.BytesPerPixel;
        var runs = All<GpuAtlasRun>(_runs);
        int k = runs.Length - 1;
        while (k >= 0 && (runs[k].Page != page.Index || runs[k].Y != cell.Y || runs[k].Next != cell.X)) k--;
        if (k < 0)
        {
            k = runs.Length;
            int stride = (page.Side - cell.X) * bpp;
            _runs.Push<GpuAtlasRun>(1)[0] = new GpuAtlasRun
            {
                Page = (byte)page.Index, X = cell.X, Y = cell.Y, Right = cell.X, Bottom = cell.Y,
                Stride = stride, Rows = cell.Height, Start = (int)Bytes.Pos,
            };
            Bytes.Push<byte>(stride * cell.Height);
            runs = All<GpuAtlasRun>(_runs);
        }
        ref var run = ref runs[k];
        var into = All<byte>(Bytes).Slice(run.Start + (cell.X - run.X) * bpp, (box.Height - 1) * run.Stride + box.Width * bpp);
        TextLayer.GlyphRasterInto(fonts, glyph, into, run.Stride);
        run.Next = cell.X + cell.Width;
        run.Right = Math.Max(run.Right, cell.X + box.Width);
        run.Bottom = Math.Max(run.Bottom, cell.Y + box.Height);
    }

    // Every open run becomes its upload command, packed down in Bytes over
    // the width its region reserved. What a rect takes in beyond the rasters
    // (a cell's columns and rows past its glyph) is bytes no draw samples.
    private void CloseRuns()
    {
        var runs = All<GpuAtlasRun>(_runs);
        if (runs.IsEmpty) return;
        var all = All<byte>(Bytes);
        int to = runs[0].Start, reservedEnd = runs[0].Start;
        foreach (ref readonly var run in runs)
        {
            if (run.Start != reservedEnd) to = run.Start;   // other bytes between: they stay, and this run packs after them
            int bpp = run.Page == Atlas.Color.Index ? Atlas.Color.BytesPerPixel : Atlas.Coverage.BytesPerPixel;
            int w = run.Right - run.X, h = run.Bottom - run.Y, rowBytes = w * bpp;
            // Rows move only to lower bytes, in order, so none is overwritten before it is read.
            for (int y = 0; y < h; y++)
                all.Slice(run.Start + y * run.Stride, rowBytes).CopyTo(all.Slice(to + y * rowBytes, rowBytes));
            ref var up = ref Command(GpuCommandKind.UploadAtlas);
            (up.X, up.Y, up.W, up.H) = (run.X, run.Y, w, h);
            (up.Start, up.Stride, up.Page) = (to, rowBytes, run.Page);
            reservedEnd = run.Start + run.Stride * run.Rows;
            to += rowBytes * h;
        }
        if ((int)Bytes.Pos == reservedEnd) Bytes.PopTo((nuint)to);
        _runs.PopTo(0);
    }

    // The entry's cell drawn this frame (once a frame): the packer keeps it.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void Touch(ref GpuAtlasEntry entry)
    {
        GpuAtlas.PageOf(Atlas, entry.Box.Format).Packer!.Touch(entry.Cell);
        entry.Touched = _touchEpoch;
    }

    // Whether a raster of the box is kept in a cell: it has pixels and fits one.
    private static bool Kept(in GlyphBox box) =>
        box.Format != GlyphFormat.Empty && box.Width <= ShelfPacker.MaxSide && box.Height <= ShelfPacker.MaxSide;

    // A glyph larger than any cell (#144, decided): rasterised into the
    // frame's bytes and uploaded into a texture of the submit's for its
    // format, then drawn as a coverage cell, or a colour glyph as a
    // premultiplied image at the text colour's alpha. What came before is
    // drawn first, and the cell is drawn at once, so the next such glyph may
    // overwrite the texture.
    private void Big(Fonts fonts, GlyphRef glyph, GlyphBox box, int x, int y, Rgba color)
    {
        Flush();
        var page = GpuAtlas.PageOf(Atlas, box.Format);
        int stride = box.Width * page.BytesPerPixel;
        using var scratch = Scratch.Begin();
        var raster = scratch.Arena.Push<byte>(stride * box.Height);
        if (!TextLayer.GlyphRasterInto(fonts, glyph, raster, stride)) return;
        int offset = (int)Bytes.Pos;
        raster.CopyTo(Bytes.Push<byte>(stride * box.Height));
        ref var up = ref Command(GpuCommandKind.UploadBig);
        (up.W, up.H, up.Start, up.Stride, up.Page) = (box.Width, box.Height, offset, stride, (byte)page.Index);

        ushort clip = ClipRow();
        ref var batch = ref ShapeBatch(x, y, x + box.Width, y + box.Height, GpuTexture.RefBig | (uint)page.Index | GpuTexture.NearestBit, 0, out int slot, out _);
        ref var s = ref NewShape(ref batch);
        (s.X0, s.Y0, s.X1, s.Y1) = (x, y, x + box.Width, y + box.Height);
        s.Color = Bytes4(color);
        s.Kind = page == Atlas.Color ? (ushort)(GlShaders.KindImage | GlShaders.FlagNearest << 8) : (ushort)GlShaders.KindCell;
        s.Clip = clip;
        s.Paint = (ushort)(slot | (page == Atlas.Color ? GlShaders.FormatLayer << 8 : 0));
        (s.U0, s.V0, s.U1, s.V1) = (0, 0, (ushort)box.Width, (ushort)box.Height);
        Flush();
    }

    // ── Paths ────────────────────────────────────────────────────────────────

    // A path, as the path pass covers it (#144): the draw list's
    // path, its fill rule (non-zero: the list carries no other), the paint's
    // stroke and the transform go in; a coverage cell comes out, drawn with
    // the paint, blurred by the op's mask blur if it has one (Covered).
    private void Path(in DrawOp op)
    {
        var input = new PathInput { Stroke = PathGeometry.StrokeFromPaint(op.Paint, op.Dashed, op.Dash), Transform = _state.Matrix };
        if (op.Resource >= 0) input.Kept = _list.PathAt(op.Resource);
        else
        {
            input.Verbs = _list.Verbs.Slice(op.Start, op.Count);
            input.Args = _list.Floats.Slice(op.Start2, op.Count2);
        }
        Covered(ref input, op);
    }

    // A dashed line (the path pass's), as a path from its start,
    // moved there by the transform: every dashed line of one length and angle
    // is one fan, wherever it is.
    private void DashedLine(in DrawOp op)
    {
        ReadOnlySpan<PathVerb> verbs = [PathVerb.Move, PathVerb.Line];
        ReadOnlySpan<float> args = [0f, 0f, op.C - op.A, op.D - op.B];
        var stroke = PathGeometry.StrokeFromPaint(op.Paint, true, op.Dash);
        (stroke.Style, stroke.Dashed, stroke.Dash) = (PaintStyle.Stroke, true, op.Dash);
        var input = new PathInput { Verbs = verbs, Args = args, Stroke = stroke, Transform = Matrix3x2.CreateTranslation(op.A, op.B) * _state.Matrix };
        Covered(ref input, op);
    }

    // A dashed border (the path pass's): the rect's outline from
    // core's geometry, as a path from its top-left corner moved there by the
    // transform.
    private void DashedRect(float x0, float y0, float x1, float y1, float rx, float ry, in DrawOp op)
    {
        Span<PathVerb> verbs = stackalloc PathVerb[PathGeometry.RoundRectVerbs];
        Span<float> args = stackalloc float[PathGeometry.RoundRectArgs];
        var (v, a) = PathGeometry.RoundRectPath(x1 - x0, y1 - y0, rx, ry, verbs, args);
        var input = new PathInput
        {
            Verbs = verbs[..v], Args = args[..a], Stroke = PathGeometry.StrokeFromPaint(op.Paint, op.Dashed, op.Dash),
            Transform = Matrix3x2.CreateTranslation(x0, y0) * _state.Matrix,
        };
        Covered(ref input, op);
    }

    // The input's coverage cell, drawn with the op's paint: one shape
    // instance of the path kind over its device rect, the paint's gradient in
    // device px. What the input may cover is the clip within the framebuffer:
    // a path larger than a cell is covered only there. A transient cell is
    // drawn at once, as the next transient cover overwrites it.
    //
    // With a mask blur, the cell is drawn as coverage into a
    // layer, pad texels in, and blurred there (BlurredTexture), since path
    // cells have no padding: the blur's margin is its layer's. The result is
    // drawn with the paint as the cell would be, over the cell grown by the
    // blur's reach, read between texels (a halved blur is drawn scaled up).
    // Sigma is mapped through the transform as a rect's shadow is, capped at
    // 532 device px. What the input may cover is then the clip grown by the
    // blur's reach, so a path just outside the clip still blurs into it. An
    // extent past the largest texture is the zero plan: the cell is drawn
    // sharp, as an image blur is (C6).
    private void Covered(ref PathInput input, in DrawOp op)
    {
        float sigma = op.MaskBlurSigma > 0f ? MathF.Min(op.MaskBlurSigma * _state.Scale, 532f) : 0f;
        int reach = sigma > 0f ? (int)MathF.Ceiling(3f * sigma) : 0;
        var (fx, fy, fw, fh) = FramebufferRect();
        int vx0 = Math.Max(fx, (int)MathF.Floor(_state.ClipX0)), vy0 = Math.Max(fy, (int)MathF.Floor(_state.ClipY0));
        int vx1 = Math.Min(fx + fw, (int)MathF.Ceiling(_state.ClipX1)), vy1 = Math.Min(fy + fh, (int)MathF.Ceiling(_state.ClipY1));
        if (vx1 <= vx0 || vy1 <= vy0) return;
        input.Visible = new PixelRect(vx0 - reach, vy0 - reach, vx1 + reach, vy1 + reach);
        var cell = GpuPaths.CellFrom(this, Paths, input);
        if (cell.W <= 0 || cell.H <= 0) return;
        var plan = sigma > 0f ? BlurPlanFor(sigma, cell.W, cell.H, MaxTextureSize) : default;

        // ---- The cell, or its blur: a texture, its texels, and the device rect they cover ----

        uint texture = cell.Texture | GpuTexture.NearestBit;
        int x0 = cell.X, y0 = cell.Y, x1 = cell.X + cell.W, y1 = cell.Y + cell.H;
        int u0 = cell.U, v0 = cell.V, u1 = cell.U + cell.W, v1 = cell.V + cell.H;
        int result = 0;
        if (plan.Step != 0)
        {
            result = BlurredTexture(plan, GlShaders.KindImage, texture, 0, GlShaders.FormatA8, 0, cell.U, cell.V, cell.W, cell.H);
            texture = GpuTexture.RefLayer | (uint)(result - 1);
            // The cell grown by the pad, less the halved result's outer texel; a target's rows are bottom up.
            (x0, y0) = (cell.X - (plan.Pad - plan.Step), cell.Y - (plan.Pad - plan.Step));
            (x1, y1) = (x0 + plan.Width - 2 * plan.Step, y0 + plan.Height - 2 * plan.Step);
            (u0, v0, u1, v1) = (1, plan.Height / plan.Step - 1, plan.Width / plan.Step - 1, 1);
        }

        if (TableFull(4)) TableReset();   // the gradient's row and the clip's, in one run
        var paint = op.Paint;
        int flags = result != 0 ? GlShaders.FlagFiltered : paint.IsAntialias ? 0 : GlShaders.FlagAliased;
        ref var s = ref PaintedShape(GlShaders.KindPath, flags, x0, y0, x1, y1, x0, y0, x1, y1, paint.Color, op, texture, device: true, out int slot);
        (s.U0, s.V0, s.U1, s.V1) = ((ushort)u0, (ushort)v0, (ushort)u1, (ushort)v1);
        s.Extra |= (uint)slot << 16;
        if (result != 0) GiveBack(result);
        else if (cell.Transient) Flush();
    }

    // ── Clear ────────────────────────────────────────────────────────────────

    // Fills the target drawn into now (the window's, or a layer's), ignoring
    // the clip: what is drawn before it is drawn first. The clear itself
    // waits until something is drawn after it (IssueClear), so an opaque rect
    // over the whole target that comes next replaces it rather than clearing
    // twice.
    private void Clear(Rgba c)
    {
        Flush();
        (_clearPending, _clearColor) = (true, c);
    }

    private void IssueClear()
    {
        if (!_clearPending) return;
        _clearPending = false;
        ref var c = ref Command(GpuCommandKind.Clear);
        (c.Color, c.Stencil) = (_clearColor, true);
    }
}

/// <summary>
/// A run of new atlas cells side by side on one shelf of a page, while it is
/// open (GpuFrame.IntoRun): the region of the frame's Bytes their rasters are
/// written into, and the rect they cover. Bulk data on the frame's arena,
/// written and read in order (rule C4).
/// </summary>
internal struct GpuAtlasRun
{
    public byte Page;               // GpuAtlasPage.Index
    public int X, Y;                // its top-left on the page, px
    public int Next;                // where a cell must start to join it: the last cell's right edge, px
    public int Right, Bottom;       // the right and bottom of the rasters in it, px: what its upload covers
    public int Start, Stride, Rows; // its region: first byte in Bytes, bytes a row (to the page's right edge), and the shelf's cell height
}

/// <summary>
/// One command of a <see cref="GpuFrame"/>, a kind and its fields (rule C3):
/// what the submit does, in order. The zero command does nothing.
/// </summary>
internal struct GpuCommand
{
    public GpuCommandKind Kind;
    public bool Stencil;            // Clear: the stencil too
    public GpuBlend Blend;          // Blend: how the draws that follow blend
    public int Layer;               // by GpuFrame.Layers index + 1, 0 the window. Target: drawn into from here on. Copy, Blur: read from
    public int To;                  // Blur: the layer written, by GpuFrame.Layers index + 1
    public int X, Y, W, H;          // Target: the framebuffer's device rect. Clear: the rect cleared, px from the target's top-left; W 0 all of it. UploadAtlas: the rect of the page. UploadBig: the raster's size. Copy: the rect read, px from its layer's top-left. Blur: the source's extent, texels
    public int ToX, ToY;            // Copy: where the rect goes in the target drawn into now, px from its top-left
    public Rgba Color;              // Clear: straight, in sRGB values
    public int Start;               // UploadTable, UploadRamp: the run's first row; UploadAtlas, UploadBig, UploadPathVertices: the first byte in GpuFrame.Bytes
    public int Stride;              // UploadAtlas, UploadBig: bytes from one row to the next
    public byte Page;               // UploadAtlas: the atlas page (GpuAtlasPage.Index); UploadBig: the big texture of that page's format
    public int First, Count;        // UploadTable: the run's rows (First 0); UploadRamp: rows of the run; Draw: batches; CoverPaths: covers; UploadPathVertices: at vertex First, Count vertices; GrowPathVertices: First kept, Count all; Blur: the table rows of its pairs of taps
    public Vector4 Pass;            // Blur: the direction (x, y); source texels per texel written (1, or 2 to halve); the centre tap's weight
}

internal enum GpuCommandKind : byte
{
    None,
    /// <summary>Draw into the window or a layer from here on.</summary>
    Target,
    /// <summary>Fill the target, or a rect of it, with a colour.</summary>
    Clear,
    /// <summary>A rect of one of the glyph atlas's pages: a run of new cells, rasterised into the frame's Bytes.</summary>
    UploadAtlas,
    /// <summary>A glyph too large for the atlas into the texture big glyphs of its format are drawn from.</summary>
    UploadBig,
    /// <summary>The frame table's rows for the draws that follow.</summary>
    UploadTable,
    /// <summary>Gradient ramp rows for the draws that follow.</summary>
    UploadRamp,
    /// <summary>Batches, one instanced draw each.</summary>
    Draw,
    /// <summary>A path's fan into the path vertex buffer: Count vertices from GpuFrame.Bytes at Start, at vertex First.</summary>
    UploadPathVertices,
    /// <summary>The path vertex buffer made Count vertices, its first First kept.</summary>
    GrowPathVertices,
    /// <summary>Path covers First to First + Count of GpuFrame.Covers, in order.</summary>
    CoverPaths,
    /// <summary>How the draws that follow blend into the target.</summary>
    Blend,
    /// <summary>A rect of a layer, or of the window, copied into the target drawn into now.</summary>
    Copy,
    /// <summary>
    /// One pass of the blur program, from one layer into another, over the
    /// written layer's extent: the source's extent divided by the pass's
    /// texels per texel. Leaves which target is drawn into unspecified: a
    /// Target command follows.
    /// </summary>
    Blur,
}

/// <summary>
/// How a draw blends into its target. The zero value is SrcOver, the state
/// every frame starts in: premultiplied colour over what is there.
/// </summary>
internal enum GpuBlend : byte
{
    SrcOver,
    /// <summary>s + d·(1 − s), on every channel, alpha too.</summary>
    Screen,
    /// <summary>s + d, clamped by the target.</summary>
    Plus,
    /// <summary>What the shader wrote replaces what is there: a blend mode it computed from a copy.</summary>
    Replace,
}

/// <summary>
/// A run of instances of one stream drawn by one instanced draw: where it
/// starts in its stream, how many, the textures it binds (each a
/// <see cref="GpuTexture"/> reference) and the device bounds of what it
/// draws.
/// </summary>
internal unsafe struct GpuBatch
{
    public const int MaxSlots = 8;

    public byte Stream;             // 0: shapes, 1: glyphs
    public byte Page;               // glyphs: the atlas page its instances sample (GpuAtlasPage.Index)
    public int First, Count;        // instances of the stream
    public float X0, Y0, X1, Y1;    // device bounds of what its instances draw
    public int SlotCount;
    public fixed uint Slots[MaxSlots];  // texture references: GpuTexture.Ref* | index, or an app texture's name; NearestBit for nearest sampling
}

/// <summary>
/// A layer of the frame: something drawn into, copied into or blurred off
/// the window (#144). A group of the draw list composited at its
/// pop (at an alpha, through a colour matrix, by a blend mode), a copy of what
/// is under such a group, or a blur's source and its passes. It is held by one
/// of the frame's targets, which it shares with layers whose lifetimes in the
/// frame do not overlap its own.
/// </summary>
internal struct GpuLayer
{
    public int X, Y, W, H;          // the device rect it stands for; a blur's: (0, 0) and its extent in texels. A group's: the clip's while open, what it holds from its pop
    public int Target;              // the GpuFrame.Targets index that holds it; a group's, taken at its pop
    public int Opened;              // a group's: the targets given back before its push (GpuFrame._givenBack)
    public int FirstCommand;        // a group's: its first command, the Target into it
    public byte Alpha;              // a group's: the build's, read at its pop
    public BlendMode Mode;          // a group's: SrcOver for an opacity or a matrix
    public bool HasMatrix;
    public int MatrixStart;         // a group's colour matrix: its 20 floats in the draw list's, when HasMatrix
}

/// <summary>
/// What holds layers in a frame: a size, a power of two from 64 a side, which
/// the submit gives GPU storage of at least that size for the whole frame.
/// Bulk data on the frame's arena, linked by index while free (rule M5's
/// contiguous nodes): the build takes a free target of the size a layer
/// needs, or pushes one, and gives it back when the layer's last use is
/// written. A target is taken only after a flush, so every draw that samples
/// its previous layer comes before the commands that write it again. A
/// group's layer takes its target at its pop, sized to what it holds, so it
/// takes only one given back before its push: no other layer was written in
/// it while the group's commands were.
/// </summary>
internal struct GpuTarget
{
    public int Width, Height;
    public int NextFree;            // the build's: the next free target, by index + 1, while this one is free
    public int GivenBack;           // the build's: GpuFrame._givenBack when it was last given back
}

/// <summary>
/// What a push of the draw list changed, to restore at its pop: the transform
/// and the clip in force before it, and the layer it opened, if any. The
/// build's current state is one of these too.
/// </summary>
internal struct DrawState
{
    public Matrix3x2 Matrix;        // local to device
    public bool General;            // a rotation or skew: instances carry a transform row
    public float Scale;             // device px per local px, sqrt |det|
    public ushort TransformRow;     // in the table run, valid while TransformGen is the run's
    public uint TransformGen;
    public float ClipX0, ClipY0, ClipX1, ClipY1;   // device px
    public ushort ClipRow;
    public uint ClipGen;
    public int Layer;               // this push opened layer Layer - 1 of the frame's; 0 for none
}

/// <summary>
/// An app's texture: the API's name for it (the submit's, made by
/// <see cref="GlRenderer.CreateTexture"/>) and what it was made as, which the
/// build reads. A batch names a texture by a reference: an app texture's
/// name, or one of the textures the submit makes for the frame
/// (<see cref="RefLayer"/>, <see cref="RefBig"/>, <see cref="RefPath"/>).
/// </summary>
internal sealed class GpuTexture
{
    /// <summary>A reference to a frame's layer: its index in the bits below.</summary>
    public const uint RefLayer = 1u << 29;

    /// <summary>A reference to a texture glyphs too large for the atlas are drawn from: the index of their format's page in the bits below.</summary>
    public const uint RefBig = 2u << 29;

    /// <summary>A reference to a texture of the path pass's: its index in the bits below (<see cref="RefPathPage"/>, <see cref="RefPathTransient"/>).</summary>
    public const uint RefPath = 3u << 29;

    /// <summary>The path page, whose cells hold paths' coverage from frame to frame.</summary>
    public const uint RefPathPage = RefPath | 0;

    /// <summary>The transient path texture: a path larger than a cell, or one the page had no cell for.</summary>
    public const uint RefPathTransient = RefPath | 1;

    /// <summary>The reference's kind; an app texture's name has none.</summary>
    public const uint RefKinds = 3u << 29;

    /// <summary>Sampled nearest; linear otherwise.</summary>
    public const uint NearestBit = 1u << 31;

    public uint Name;               // the API's name: below RefLayer
    public TextureFormat Format;
    public TextureKind Kind;
    public int Width, Height;
}

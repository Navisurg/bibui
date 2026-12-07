using System.Diagnostics;
using Bibui.Stdlib;
using Bibui.Text.FreeType.Native;

namespace Bibui.Text.FreeType;

// Glyph nodes (#144, section 7): a node per glyph drawn, (strike, glyph id,
// quarter-pixel phase, edges, hinting), with a generation, and its raster's
// box once asked for (GlyphSize), and no pixels. Nodes are on an arena of
// nodes only, so a node's index is its place in GlyphNodes. They live on an LRU while
// recorded and go on a free list, their generation counted up, once no frame
// recorded them in KeepGlyphFrames frames, or when their strike is freed.
//
// A strike finds its nodes without hashing: its directory (StrikeNode.GlyphBlocks)
// has an entry per 256 glyph ids and kind (edges and hinting), the index of a
// block of 1,024 node indices (256 glyph ids by 4 phases) made the first time
// one of them is recorded. Blocks are on an arena of their own and go on a free list
// when their strike is freed. So a font of 65,000 glyphs costs a directory
// entry per 256 of them and kind, and a block only where text is.
public sealed partial class TextEngine
{
    // How many of the engine's frames a glyph node is kept unrecorded before it is freed (#144).
    internal const ulong KeepGlyphFrames = 600;

    // The most nodes EndFrame frees in one frame: a frame that leaves many
    // behind spreads their freeing over the frames after it.
    internal const int GlyphsFreedPerFrame = 4096;

    // A block's node indices: 256 glyph ids, each at 4 phases.
    internal const int BlockGlyphs = 256, Phases = 4, BlockSlots = BlockGlyphs * Phases;

    // The kinds of node of one glyph id and phase, each with its own directory
    // entries: grayscale or subpixel edges (TextAntialias, bit 0), hinted
    // lightly or not at all (GlyphHinting, bit 1). A node's kind is
    // (int)Antialias | (int)Hinting << 1.
    internal const int Kinds = 4;

    // Room for the nodes (40 bytes each) and the blocks (4 KiB each), committed
    // as they are pushed: about 1.6 million nodes and 16,000 blocks, far past
    // what 600 frames record. Running past it is a fault of the program, as for
    // any arena.
    internal const nuint GlyphNodeArenaCapacity = 64 << 20;
    internal const nuint GlyphBlockArenaCapacity = 64 << 20;

    internal Arena GlyphNodeArena;              // the nodes and nothing else, [0] the nil node
    internal unsafe GlyphNode* GlyphNodesFirst; // where its memory starts, which never moves: GlyphNodes' span
    internal int GlyphCount;                    // nodes pushed, the nil node included
    internal int GlyphFirst, GlyphLast;         // the live nodes, least recently recorded first
    internal int GlyphFree;                     // freed nodes, their generation counted up

    internal Arena GlyphBlockArena;             // the blocks and nothing else, block 0 nil
    internal unsafe int* GlyphBlocksFirst;      // where its memory starts, which never moves
    internal int GlyphBlockCount;               // blocks pushed, the nil block included
    internal int GlyphBlockFree;                // freed blocks, zeroed but for their first slot, which links them

    // The length of a strike's directory: an entry per 256 glyph ids, for each kind.
    internal static int GlyphDirectoryLength(int glyphs) => (glyphs + BlockGlyphs - 1) / BlockGlyphs * Kinds;

    // A node's kind: its directory entry among its glyph id's (Kinds).
    private static int KindOf(TextAntialias antialias, GlyphHinting hinting) => (int)antialias | (int)hinting << 1;

    /// <summary>
    /// The hinting of glyphs drawn at <paramref name="scale"/> device px per
    /// logical px (#144's text policy, section 8): light (vertical only) below
    /// 2, none from 2, where hinting no longer changes what is drawn and the
    /// designer's shapes are kept.
    /// </summary>
    internal static GlyphHinting HintingFromScale(float scale) => scale >= 2f ? GlyphHinting.None : GlyphHinting.Light;

    private static unsafe void GlyphsCreate(TextEngine e)
    {
        e.GlyphNodeArena = Arena.Create(GlyphNodeArenaCapacity);
        e.GlyphNodesFirst = GlyphNodePush(e.GlyphNodeArena);   // the nil node
        e.GlyphCount = 1;
        e.GlyphBlockArena = Arena.Create(GlyphBlockArenaCapacity);
        e.GlyphBlocksFirst = GlyphBlockPush(e.GlyphBlockArena);   // the nil block
        e.GlyphBlockCount = 1;
    }

    private static unsafe void GlyphsRelease(TextEngine e)
    {
        // A ref kept past this finds no node (an index past the end), rather than freed memory.
        e.GlyphNodesFirst = null;
        e.GlyphCount = 0;
        e.GlyphBlocksFirst = null;
        e.GlyphBlockCount = 0;
        e.GlyphNodeArena.Release();
        e.GlyphBlockArena.Release();
    }

    /// <summary>
    /// The glyph nodes, by index; [0] is nil. Made from where the arena's memory
    /// starts. A node never moves, but a span taken before a node is made may
    /// end before it: take it again after.
    /// </summary>
    internal static unsafe Span<GlyphNode> GlyphNodes(TextEngine e) => new(e.GlyphNodesFirst, e.GlyphCount);

    private static unsafe Span<int> GlyphBlock(TextEngine e, int block)
    {
        Debug.Assert(block > 0 && block < e.GlyphBlockCount, "a block the engine handed out");
        return new(e.GlyphBlocksFirst + (nint)block * BlockSlots, BlockSlots);
    }

    private static unsafe GlyphNode* GlyphNodePush(Arena arena)
        => (GlyphNode*)System.Runtime.CompilerServices.Unsafe.AsPointer(ref System.Runtime.InteropServices.MemoryMarshal.GetReference(arena.Push<GlyphNode>(1)));

    private static unsafe int* GlyphBlockPush(Arena arena)
        => (int*)System.Runtime.CompilerServices.Unsafe.AsPointer(ref System.Runtime.InteropServices.MemoryMarshal.GetReference(arena.Push<int>(BlockSlots)));

    /// <summary>
    /// The node for <paramref name="glyph"/> of the live strike
    /// <paramref name="strike"/> at <paramref name="phase"/> (0..3) with
    /// <paramref name="antialias"/>'s edges, hinted as glyphs drawn at
    /// <paramref name="scale"/> are, recorded this frame: found, or made. The
    /// nil ref for a glyph id past the strike's font's.
    /// </summary>
    internal static GlyphRef GlyphFromStrike(TextEngine e, int strike, ushort glyph, int phase, TextAntialias antialias, float scale)
    {
        var cursor = new GlyphCursor(e, antialias, scale);
        cursor.InStrike(strike);
        return cursor.Find(glyph, phase);
    }

    /// <summary>
    /// What recording finds a text's glyph nodes through, a glyph at a time:
    /// the engine's node and block memory, which never moves, and its frame,
    /// read once instead of once a glyph, and the directory of the strike the
    /// glyphs are in. Good while the engine records one frame, on its thread.
    /// </summary>
    internal unsafe ref struct GlyphCursor
    {
        private readonly TextEngine _engine;
        private readonly GlyphNode* _nodes;
        private readonly int* _blocks;
        private readonly ulong _frame;
        private readonly int _kind;             // the kind the nodes are found for (KindOf): its directory entries are every Kinds-th
        private Span<int> _directory;           // the strike's (StrikeNode.GlyphBlocks), on its arena
        private int _strike;

        /// <summary>
        /// Finds nodes with <paramref name="antialias"/>'s edges, hinted as
        /// glyphs drawn at <paramref name="scale"/> device px per logical px are
        /// (<see cref="HintingFromScale"/>).
        /// </summary>
        public GlyphCursor(TextEngine e, TextAntialias antialias, float scale)
        {
            Debug.Assert((uint)antialias < 2, "the edges are grayscale or subpixel");
            _engine = e;
            _nodes = e.GlyphNodesFirst;
            _blocks = e.GlyphBlocksFirst;
            (_frame, _kind) = (e.Frame, KindOf(antialias, HintingFromScale(scale)));
        }

        /// <summary>The glyphs found from now on are the live strike <paramref name="strike"/>'s.</summary>
        public void InStrike(int strike)
        {
            ref var s = ref StrikeNodes(_engine)[strike];
            _directory = s.Arena.Span(s.GlyphBlocks);
            _strike = strike;
        }

        /// <summary>
        /// The node for <paramref name="glyph"/> at <paramref name="phase"/>
        /// (0..3), recorded this frame: on a hit, an index into the directory,
        /// its block and the node, and a frame compare; made on a miss. The nil
        /// ref for a glyph id past the strike's font's.
        /// </summary>
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        public GlyphRef Find(ushort glyph, int phase)
        {
            Debug.Assert((uint)phase < Phases, "a phase is 0..3");
            int entry = glyph / BlockGlyphs * Kinds + _kind;
            if ((uint)entry >= (uint)_directory.Length) return default;
            int slot = glyph % BlockGlyphs * Phases + phase;
            int block = _directory[entry];
            int node = block == 0 ? 0 : _blocks[(nint)block * BlockSlots + slot];
            if (node == 0) return GlyphMade(_engine, _strike, ref _directory[entry], slot, glyph, phase, _kind);
            ref var n = ref _nodes[node];
            if (n.LastFrame != _frame) GlyphTouch(_engine, node);
            return new GlyphRef(node, n.Gen);
        }
    }

    // GlyphFromStrike's rare path, kept out of the inlined lookup: the node made.
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static GlyphRef GlyphMade(TextEngine e, int strike, ref int block, int slot, ushort glyph, int phase, int kind)
    {
        int node = GlyphMake(e, strike, ref block, slot, glyph, phase, kind);
        return new GlyphRef(node, GlyphNodes(e)[node].Gen);
    }

    // Marks a live node recorded this frame, not yet marked: the back of the
    // LRU, and its strike used, so a strike outlives the nodes it holds.
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void GlyphTouch(TextEngine e, int node)
    {
        var nodes = GlyphNodes(e);
        ref var n = ref nodes[node];
        n.LastFrame = e.Frame;
        Dll.Remove(nodes, ref e.GlyphFirst, ref e.GlyphLast, node);
        Dll.PushBack(nodes, ref e.GlyphFirst, ref e.GlyphLast, node);
        StrikeTouch(e, n.Strike);
    }

    // A new node for the glyph, of kind (KindOf), in slot of the strike's block
    // (made when the directory entry has none): a freed node, or one pushed at
    // the end of the node arena, at its first generation, unsized, at the back
    // of the LRU.
    private static unsafe int GlyphMake(TextEngine e, int strike, ref int block, int slot, ushort glyph, int phase, int kind)
    {
        if (block == 0)
        {
            block = e.GlyphBlockFree;
            if (block != 0)
            {
                ref int link = ref GlyphBlock(e, block)[0];
                e.GlyphBlockFree = link;
                link = 0;
            }
            else
            {
                int* pushed = GlyphBlockPush(e.GlyphBlockArena);
                Debug.Assert(pushed == e.GlyphBlocksFirst + (nint)e.GlyphBlockCount * BlockSlots, "only blocks are pushed on the block arena");
                block = e.GlyphBlockCount++;
            }
        }

        int node = Sll.Pop(GlyphNodes(e), ref e.GlyphFree);
        if (node == 0)
        {
            GlyphNode* pushed = GlyphNodePush(e.GlyphNodeArena);
            Debug.Assert(pushed == e.GlyphNodesFirst + e.GlyphCount, "only glyph nodes are pushed on the node arena");
            node = e.GlyphCount++;
            pushed->Gen = 1;
        }
        var nodes = GlyphNodes(e);
        ref var n = ref nodes[node];
        n = new GlyphNode
        {
            Gen = n.Gen, Strike = strike, Glyph = glyph, Phase = (byte)phase,
            Antialias = (TextAntialias)(kind & 1), Hinting = (GlyphHinting)(kind >> 1), LastFrame = e.Frame,
        };
        GlyphBlock(e, block)[slot] = node;
        Dll.PushBack(nodes, ref e.GlyphFirst, ref e.GlyphLast, node);
        return node;
    }

    // Frees a live node: its slot in its strike's block is cleared, and it goes
    // on the free list with its generation counted up.
    private static void GlyphFreeNode(TextEngine e, int node)
    {
        var nodes = GlyphNodes(e);
        ref var n = ref nodes[node];
        ref var s = ref StrikeNodes(e)[n.Strike];
        int block = s.Arena.Span(s.GlyphBlocks)[n.Glyph / BlockGlyphs * Kinds + KindOf(n.Antialias, n.Hinting)];
        GlyphBlock(e, block)[n.Glyph % BlockGlyphs * Phases + n.Phase] = 0;
        Dll.Remove(nodes, ref e.GlyphFirst, ref e.GlyphLast, node);
        n.Gen = n.Gen == uint.MaxValue ? 1 : n.Gen + 1;
        Sll.Push(nodes, ref e.GlyphFree, node);
    }

    // Frees every node a strike being freed holds, and gives its blocks back.
    private static void GlyphsOfStrikeFree(TextEngine e, int strike)
    {
        ref var s = ref StrikeNodes(e)[strike];
        var directory = s.Arena.Span(s.GlyphBlocks);
        for (int entry = 0; entry < directory.Length; entry++)
        {
            int block = directory[entry];
            if (block == 0) continue;
            var slots = GlyphBlock(e, block);
            for (int slot = 0; slot < slots.Length; slot++)
                if (slots[slot] != 0) GlyphFreeNode(e, slots[slot]);
            Debug.Assert(slots.IndexOfAnyExcept(0) < 0, "freeing its nodes cleared the block");
            slots[0] = e.GlyphBlockFree;
            e.GlyphBlockFree = block;
            directory[entry] = 0;
        }
    }

    // The nodes no frame recorded in the last KeepGlyphFrames frames are freed,
    // oldest first, at most GlyphsFreedPerFrame of them.
    private static void GlyphsEndFrame(TextEngine e)
    {
        var nodes = GlyphNodes(e);
        for (int freed = 0; freed < GlyphsFreedPerFrame && e.GlyphFirst != 0
             && e.Frame - nodes[e.GlyphFirst].LastFrame >= KeepGlyphFrames; freed++)
            GlyphFreeNode(e, e.GlyphFirst);
    }

    // ── Loading and rasterising ──────────────────────────────────────────────
    //
    // The text policy (#144, section 8), the same for every renderer that
    // draws from these rasters:
    // - x: no horizontal hinting. The outline is moved right by the node's
    //   phase, a quarter pixel at a time, and the advances layout measures
    //   with are the strike's linear ones (StrikeAdvance), so what is measured
    //   is what is drawn.
    // - y: hinted vertically only (FreeType's light target; for subpixel edges
    //   the LCD target, which hints the same way) below a device scale of 2,
    //   not hinted from 2 (HintingFromScale). The baseline's whole pixel is
    //   the renderer's to place.
    // - Stems darkened: the outline is widened on x by ⅛ px at 14 device px
    //   and below, tapering to none at 24 px (DarkeningFromSize), the same for every
    //   colour, since renderers blend in linear light.
    // - No embedded bitmaps.

    private const int LoadFlags = FT.LOAD_NO_BITMAP | FT.LOAD_IGNORE_GLOBAL_ADVANCE_WIDTH;

    // The load target sets the hinting's mode and the box FreeType presets
    // (the LCD target's is padded for its filter), so it follows the edges
    // whether or not the outline is hinted.
    private static int LoadTargetOf(TextAntialias antialias, GlyphHinting hinting)
        => (antialias == TextAntialias.Subpixel ? FT.LOAD_TARGET_LCD : FT.LOAD_TARGET_LIGHT)
           | (hinting == GlyphHinting.None ? FT.LOAD_NO_HINTING : 0);
    private static int RenderModeOf(TextAntialias antialias) => antialias == TextAntialias.Subpixel ? FT.RENDER_MODE_LCD : FT.RENDER_MODE_NORMAL;
    private static int SamplesOf(TextAntialias antialias) => antialias == TextAntialias.Subpixel ? 3 : 1;

    /// <summary>
    /// How much a strike of <paramref name="sizePx"/> device px per em widens
    /// its stems, in 26.6 px on x (#144's text policy): 8 (⅛ px) at 14 px and
    /// below, falling linearly to 0 at 24 px and above.
    /// </summary>
    internal static int DarkeningFromSize(float sizePx)
        => sizePx <= 14f ? 8 : sizePx >= 24f ? 0 : (int)MathF.Round(8f * (24f - sizePx) / 10f);

    // Loads the live node n's glyph into its font's one glyph slot with its
    // strike's size active, hinted as its kind says, its outline moved right
    // by its phase in quarter pixels (26.6: 16 a quarter), and returns the
    // slot; 0 when FreeType cannot load it as an outline. The slot's bitmap
    // box is the one FT_Render_Glyph fills: FreeType presets it from the
    // moved outline, and an outline darkened after that is rendered here, so
    // the box is the rendered one. The slot is the font's: read it before
    // anything else of the engine loads.
    private static unsafe IntPtr GlyphLoad(TextEngine e, ref GlyphNode n)
    {
        ref var s = ref StrikeNodes(e)[n.Strike];
        StrikeActivate(e, ref s);
        IntPtr face = e.FontsByIndex[s.Font].FtFace;
        var delta = new FT.Vector { X = n.Phase * 16 };
        FT.FT_Set_Transform(face, 0, &delta);
        int error = FT.FT_Load_Glyph(face, n.Glyph, LoadFlags | LoadTargetOf(n.Antialias, n.Hinting));
        FT.FT_Set_Transform(face, 0, null);
        if (error != 0) return 0;
        IntPtr slot = FT.Read<IntPtr>(face, FT.Face_Glyph);
        if (FT.Read<int>(slot, FT.Slot_Format) != FT.GLYPH_FORMAT_OUTLINE) return 0;
        int darkening = DarkeningFromSize(s.Size);
        if (darkening == 0) return slot;
        // An outline FreeType cannot widen is drawn as it is.
        FT.FT_Outline_EmboldenXY(slot + FT.Slot_Outline, darkening, 0);
        return FT.FT_Render_Glyph(slot, RenderModeOf(n.Antialias)) == 0 ? slot : 0;
    }

    /// <summary>
    /// Makes the live node <paramref name="node"/>'s box, when it has none: the
    /// glyph slot's bitmap box once <see cref="GlyphLoad"/> has loaded it,
    /// which is the box rendering it fills. Returns the slot it loaded the
    /// glyph into (0 when the node was sized already, or FreeType could not
    /// load it), good until anything else of the engine loads:
    /// <see cref="GlyphRaster"/> renders from it without loading again.
    /// </summary>
    internal static IntPtr GlyphSize(TextEngine e, int node)
    {
        ref var n = ref GlyphNodes(e)[node];
        if (n.Sized) return 0;
        n.Sized = true;
        IntPtr loaded = GlyphLoad(e, ref n);
        if (loaded == 0) return 0;
        IntPtr bitmap = loaded + FT.Slot_Bitmap;
        int rows = (int)FT.Read<uint>(bitmap, FT.Bitmap_Rows);
        int width = (int)FT.Read<uint>(bitmap, FT.Bitmap_Width) / SamplesOf(n.Antialias);
        int left = FT.Read<int>(loaded, FT.Slot_BitmapLeft), top = FT.Read<int>(loaded, FT.Slot_BitmapTop);
        if (rows > 0 && width > 0 && rows <= ushort.MaxValue && width <= ushort.MaxValue
            && left is >= short.MinValue and <= short.MaxValue && top is >= short.MinValue and <= short.MaxValue)
        {
            n.Format = n.Antialias == TextAntialias.Subpixel ? GlyphFormat.Subpixel : GlyphFormat.Coverage;
            (n.Left, n.Top, n.Width, n.Height) = ((short)left, (short)top, (ushort)width, (ushort)rows);
        }
        return loaded;
    }

    /// <summary>
    /// Writes the raster of the live, sized node <paramref name="node"/> into
    /// <paramref name="into"/>, its rows <paramref name="stride"/> bytes apart:
    /// Width × Height samples of coverage, three a pixel for subpixel edges. The
    /// caller has checked that the rows fit. From <paramref name="loaded"/>, the
    /// slot <see cref="GlyphSize"/> just loaded it into, or loaded again when 0.
    /// A glyph FreeType cannot render is written as no coverage.
    /// </summary>
    internal static unsafe void GlyphRaster(TextEngine e, int node, IntPtr loaded, Span<byte> into, int stride)
    {
        ref var n = ref GlyphNodes(e)[node];
        int samples = SamplesOf(n.Antialias);
        int rowBytes = n.Width * samples;
        // A darkened outline was rendered by the load: its slot holds the bitmap already.
        IntPtr slot = loaded != 0 ? loaded : GlyphLoad(e, ref n);
        if (slot == 0 || FT.Read<int>(slot, FT.Slot_Format) == FT.GLYPH_FORMAT_OUTLINE && FT.FT_Render_Glyph(slot, RenderModeOf(n.Antialias)) != 0)
        {
            for (int y = 0; y < n.Height; y++) into.Slice(y * stride, rowBytes).Clear();
            return;
        }

        IntPtr bitmap = slot + FT.Slot_Bitmap;
        int rows = (int)FT.Read<uint>(bitmap, FT.Bitmap_Rows);
        int bytes = (int)FT.Read<uint>(bitmap, FT.Bitmap_Width);
        int pitch = FT.Read<int>(bitmap, FT.Bitmap_Pitch);
        byte* buffer = (byte*)FT.Read<IntPtr>(bitmap, FT.Bitmap_Buffer);
        // The rendered bitmap is the box the node was made with; were it not,
        // what overlaps the box is copied where it lands, the rest left clear.
        int dx = (FT.Read<int>(slot, FT.Slot_BitmapLeft) - n.Left) * samples;
        int dy = n.Top - FT.Read<int>(slot, FT.Slot_BitmapTop);
        bool same = dx == 0 && dy == 0 && rows == n.Height && bytes == rowBytes;
        if (same)
        {
            // Every row lands whole: a copy a row, the rows checked to fit by the caller.
            ref byte to = ref System.Runtime.InteropServices.MemoryMarshal.GetReference(into);
            for (int y = 0; y < rows; y++)
                System.Runtime.CompilerServices.Unsafe.CopyBlockUnaligned(
                    ref System.Runtime.CompilerServices.Unsafe.Add(ref to, (nint)y * stride), ref *(buffer + (nint)y * pitch), (uint)rowBytes);
            return;
        }
        for (int y = 0; y < n.Height; y++)
        {
            var row = into.Slice(y * stride, rowBytes);
            row.Clear();
            int from = y - dy;
            if (from < 0 || from >= rows) continue;
            int start = Math.Max(0, dx), end = Math.Min(rowBytes, dx + bytes);
            if (end > start)
                new ReadOnlySpan<byte>(buffer + (nint)from * pitch + (start - dx), end - start).CopyTo(row[start..end]);
        }
    }
}

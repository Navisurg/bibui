using System.Diagnostics;
using System.Runtime.CompilerServices;
using Bibui.Stdlib;
using Bibui.Text.FreeType.Native;

namespace Bibui.Text.FreeType;

// Glyph nodes (#144, section 7): a node per glyph drawn, (strike, glyph id,
// quarter-pixel phase, edges, hinting), with a generation, and its raster's box once
// asked for (GlyphSize), and no pixels. A node is a sealed class (GlyphNode),
// found by its key on GlyphHeads' hash chains (Hash in bibui-stdlib). It lives
// on the LRU while recorded and goes on the free list, its generation counted
// up, once no frame recorded it in KeepGlyphFrames frames, or when its strike
// is freed. A new glyph takes a freed node, or else a new one: the only
// allocation, so once the free list covers the working set, glyphs come and go
// allocating nothing.
//
// A draw list's entries are native memory, so they name a node by its Id, not
// by reference: GlyphById turns an Id back into the node. It only names nodes;
// they are linked, found and reused by reference.
public sealed partial class TextEngine
{
    // How many of the engine's frames a glyph node is kept unrecorded before it is freed (#144).
    internal const ulong KeepGlyphFrames = 600;

    // The most nodes EndFrame frees in one frame: a frame that leaves many
    // behind spreads their freeing over the frames after it.
    internal const int GlyphsFreedPerFrame = 4096;

    // How many chains find the live glyph nodes: a power of two near what a
    // page of text keeps live (a few thousand glyphs at four phases and a few
    // sizes), so chains stay short. 128 KiB of heads.
    internal const int GlyphSlots = 16384;

    internal readonly GlyphNode?[] GlyphHeads = new GlyphNode?[GlyphSlots];   // the live nodes' chains, by GlyphKey
    internal GlyphNode?[] GlyphById = new GlyphNode?[1024];  // every node made, by Id ([0] none): grown by doubling, never shrunk
    internal int GlyphNodeCount;                // nodes made, live or free: the last Id handed out
    internal int GlyphLive;                     // nodes on the chains
    internal GlyphNode? GlyphFirst, GlyphLast;  // the live nodes, least recently recorded first
    internal GlyphNode? GlyphFree;              // freed nodes, their generation counted up

    // A glyph node's key: its strike's number (unique among live strikes, and a
    // strike's nodes are freed with it), its glyph id, phase, edges and hinting.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ulong GlyphKey(StrikeNode strike, ushort glyph, int phase, TextAntialias antialias, GlyphHinting hinting)
        => (ulong)(uint)strike.Id << 32 | (ulong)glyph << 16 | (ulong)(uint)phase << 8 | (ulong)(byte)hinting << 1 | (byte)antialias;

    private static void GlyphsRelease(TextEngine e)
    {
        // A ref kept past this finds no node, and a node kept past this is stale.
        foreach (GlyphNode n in Sll.Each(e.GlyphFirst)) n.Gen++;
        (e.GlyphFirst, e.GlyphLast, e.GlyphFree) = (null, null, null);
        Array.Clear(e.GlyphHeads);
        e.GlyphById = [];
        e.GlyphLive = 0;
    }

    // The nil node: Id 0, generation 0, which no live node has, an empty
    // glyph of no strike. What a ref that names no live node finds (rule C6).
    // Never written.
    internal static readonly GlyphNode NilGlyph = new(0);

    /// <summary>
    /// The live node <paramref name="glyph"/> names; the nil node
    /// (<see cref="NilGlyph"/>, generation 0) when it names none
    /// (<c>default</c>) or its node has been freed since.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static GlyphNode GlyphNodeOf(TextEngine e, GlyphRef glyph)
    {
        var byId = e.GlyphById;
        if ((uint)glyph.Id >= (uint)byId.Length) return NilGlyph;
        GlyphNode? n = byId[glyph.Id];
        return n is not null && n.Gen == glyph.Gen ? n : NilGlyph;
    }

    // How many glyph slots a strike has (StrikeNode.GlyphSlots): a slot for
    // each phase of each glyph id's low 8 bits. Ids that share their low 8 bits
    // share a slot, the one asked for last holding it.
    internal const int GlyphSlotCount = 256 * 4;

    // A glyph's slot in its strike's table: its id's low 8 bits and its phase.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int GlyphSlotOf(ushort glyph, int phase) => (glyph & 0xFF) << 2 | phase;

    // A glyph node's edges and hinting in one byte, as its key holds them.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static byte EdgesOf(TextAntialias antialias, GlyphHinting hinting) => (byte)((byte)hinting << 1 | (byte)antialias);

    /// <summary>
    /// The node for <paramref name="glyph"/> of the live strike
    /// <paramref name="strike"/> at <paramref name="phase"/> (0..3) with
    /// <paramref name="antialias"/>'s edges, hinted as <paramref name="hinting"/>
    /// says, recorded this frame: found on its chain, or made. <c>default</c> for a glyph id past the strike's font's.
    /// Per glyph, once a frame: a hash, a chain walked, and the node marked
    /// recorded (<see cref="GlyphFromChain"/>). After that, the same glyph, phase
    /// and edges in the same frame read the strike's slot for it (<see cref="GlyphSlot"/>)
    /// and nothing else: text repeats its glyphs, so most of a frame's asks are those.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static GlyphRef GlyphFromStrike(TextEngine e, StrikeNode strike, ushort glyph, int phase, TextAntialias antialias, GlyphHinting hinting)
    {
        Debug.Assert((uint)phase < 4, "a phase is 0..3");
        Debug.Assert((uint)antialias < 2, "the edges are grayscale or subpixel");
        Debug.Assert((uint)hinting < 2, "the hinting is light or none");
        ref GlyphSlot slot = ref strike.Arena.Span(strike.GlyphSlots)[GlyphSlotOf(glyph, phase)];
        if (slot.Frame == e.Frame + 1 && slot.Glyph == glyph && slot.Edges == EdgesOf(antialias, hinting)) return slot.Ref;
        return GlyphFromChain(e, strike, glyph, phase, antialias, hinting, ref slot);
    }

    // GlyphFromStrike's first ask of a frame for a glyph: the node found on its
    // chain and marked recorded, or made, and its slot filled for the rest of
    // the frame. A glyph id past the font's has no node, and fills nothing.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static GlyphRef GlyphFromChain(TextEngine e, StrikeNode strike, ushort glyph, int phase, TextAntialias antialias, GlyphHinting hinting,
        ref GlyphSlot slot)
    {
        ulong key = GlyphKey(strike, glyph, phase, antialias, hinting);
        GlyphNode? n = Hash.Find<GlyphNode>(e.GlyphHeads, key);
        if (n is null)
        {
            if (glyph >= strike.Font.GlyphCount) return default;
            n = GlyphMake(e, strike, key, glyph, phase, antialias, hinting);
        }
        else if (n.LastFrame != e.Frame) GlyphTouch(e, n);
        var glyphRef = new GlyphRef(n.Id, n.Gen);
        slot = new GlyphSlot { Frame = e.Frame + 1, Ref = glyphRef, Glyph = glyph, Edges = EdgesOf(antialias, hinting) };
        return glyphRef;
    }

    // Marks a live node recorded this frame, not yet marked: the back of the
    // LRU, and its strike used, so a strike outlives the nodes it holds.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void GlyphTouch(TextEngine e, GlyphNode n)
    {
        n.LastFrame = e.Frame;
        Dll.Remove(ref e.GlyphFirst, ref e.GlyphLast, n);
        Dll.PushBack(ref e.GlyphFirst, ref e.GlyphLast, n);
        StrikeTouch(e, n.StrikeNode);
    }

    // A new node for the glyph under key: a freed node, or else a new one with
    // the next Id, at its next generation, unsized, on its chain and at the
    // back of the LRU. Its strike is marked used, as GlyphTouch marks it.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static GlyphNode GlyphMake(TextEngine e, StrikeNode strike, ulong key, ushort glyph, int phase, TextAntialias antialias, GlyphHinting hinting)
    {
        GlyphNode? n = Sll.Pop(ref e.GlyphFree);
        if (n is null)
        {
            n = new GlyphNode(++e.GlyphNodeCount) { Gen = 1 };
            if (n.Id >= e.GlyphById.Length) Array.Resize(ref e.GlyphById, e.GlyphById.Length * 2);
            e.GlyphById[n.Id] = n;
        }
        n.Key = key;
        n.Strike = strike.Id;
        n.StrikeNode = strike;
        n.Glyph = glyph;
        n.Phase = (byte)phase;
        n.Antialias = antialias;
        n.Hinting = hinting;
        n.LastFrame = e.Frame;
        (n.Format, n.Left, n.Top, n.Width, n.Height, n.Sized) = (GlyphFormat.Empty, 0, 0, 0, 0, false);
        Hash.Insert<GlyphNode>(e.GlyphHeads, n);
        e.GlyphLive++;
        Dll.PushBack(ref e.GlyphFirst, ref e.GlyphLast, n);
        StrikeTouch(e, strike);
        return n;
    }

    // Frees a live node: it leaves its chain and the LRU, and goes on the free
    // list with its generation counted up (never to 0).
    private static void GlyphFreeNode(TextEngine e, GlyphNode n)
    {
        Hash.Remove<GlyphNode>(e.GlyphHeads, n);
        e.GlyphLive--;
        Dll.Remove(ref e.GlyphFirst, ref e.GlyphLast, n);
        n.Gen = n.Gen == uint.MaxValue ? 1 : n.Gen + 1;
        Sll.Push(ref e.GlyphFree, n);
    }

    // Frees every node a strike being freed holds. Recording or making a node
    // marks its strike used, so a node was last recorded no later than its
    // strike was used: its strike's nodes are all in the LRU's front, among the
    // nodes no newer than the strike. GlyphsEndFrame has freed most of those
    // already; what its limit left is walked here.
    private static void GlyphsOfStrikeFree(TextEngine e, StrikeNode strike)
    {
        for (GlyphNode? n = e.GlyphFirst; n is not null && n.LastFrame <= strike.LastFrame;)
        {
            GlyphNode? next = n.Next;
            if (n.StrikeNode == strike) GlyphFreeNode(e, n);
            n = next;
        }
    }

    // The nodes no frame recorded in the last KeepGlyphFrames frames are freed,
    // oldest first, at most GlyphsFreedPerFrame of them.
    private static void GlyphsEndFrame(TextEngine e)
    {
        for (int freed = 0; freed < GlyphsFreedPerFrame && e.GlyphFirst is { } oldest
             && e.Frame - oldest.LastFrame >= KeepGlyphFrames; freed++)
            GlyphFreeNode(e, oldest);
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
    //   not hinted from 2 (TextLayer.HintingFromScale). The baseline's whole
    //   pixel is the renderer's to place.
    // - Stems darkened: the outline is widened on x by ⅛ px at 14 device px
    //   and below, tapering to none at 24 px (DarkeningFromSize), the same for
    //   every colour, since renderers blend in linear light.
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
    // strike's size active, hinted as its Hinting says, its outline moved
    // right by its phase in quarter pixels (26.6: 16 a quarter), and returns
    // the slot; 0 when FreeType cannot load it as an outline. The slot's
    // bitmap box is the one FT_Render_Glyph fills: FreeType presets it from
    // the moved outline, and an outline darkened after that is rendered here,
    // so the box is the rendered one. The slot is the font's: read it before
    // anything else of the engine loads.
    private static unsafe IntPtr GlyphLoad(GlyphNode n)
    {
        StrikeNode s = n.StrikeNode;
        StrikeActivate(s);
        IntPtr face = s.Font.FtFace;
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
    /// Makes the live node <paramref name="n"/>'s box, when it has none: the
    /// glyph slot's bitmap box once <see cref="GlyphLoad"/> has loaded it,
    /// which is the box rendering it fills. Returns the slot it loaded the
    /// glyph into (0 when the node was sized already, or FreeType could not
    /// load it), good until anything else of the engine loads:
    /// <see cref="GlyphRaster"/> renders from it without loading again.
    /// </summary>
    internal static IntPtr GlyphSize(GlyphNode n)
    {
        if (n.Sized) return 0;
        n.Sized = true;
        IntPtr loaded = GlyphLoad(n);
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
    /// Writes the raster of the live, sized node <paramref name="n"/> into
    /// <paramref name="into"/>, its rows <paramref name="stride"/> bytes apart:
    /// Width × Height samples of coverage, three a pixel for subpixel edges. The
    /// caller has checked that the rows fit. From <paramref name="loaded"/>, the
    /// slot <see cref="GlyphSize"/> just loaded it into, or loaded again when 0.
    /// A glyph FreeType cannot render is written as no coverage.
    /// </summary>
    internal static unsafe void GlyphRaster(GlyphNode n, IntPtr loaded, Span<byte> into, int stride)
    {
        int samples = SamplesOf(n.Antialias);
        int rowBytes = n.Width * samples;
        // A darkened outline was rendered by the load: its slot holds the bitmap already.
        IntPtr slot = loaded != 0 ? loaded : GlyphLoad(n);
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

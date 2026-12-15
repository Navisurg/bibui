using System.Diagnostics;
using System.Runtime.CompilerServices;
using Bibui.Stdlib;
using Bibui.Text.FreeType.Native;

namespace Bibui.Text.FreeType;

// Glyph nodes (#144): a node per glyph drawn, (strike, glyph id,
// quarter-pixel phase, hinting), with a generation, and its raster's box once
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
    internal GlyphNode? LoadedGlyph;            // the node GlyphSize loaded last, still in its font's glyph slot (LoadedSlot); null once anything loads again
    internal IntPtr LoadedSlot;

    // A glyph node's key: its strike's number (unique among live strikes, and a
    // strike's nodes are freed with it), its glyph id, phase and hinting.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ulong GlyphKey(StrikeNode strike, ushort glyph, int phase, GlyphHinting hinting)
        => (ulong)(uint)strike.Id << 32 | (ulong)glyph << 16 | (ulong)(uint)phase << 8 | (byte)hinting;

    private static void GlyphsRelease(TextEngine e)
    {
        // A ref kept past this finds no node, and a node kept past this is stale.
        foreach (GlyphNode n in Sll.Each(e.GlyphFirst)) n.Gen++;
        (e.GlyphFirst, e.GlyphLast, e.GlyphFree, e.LoadedGlyph) = (null, null, null, null);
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

    /// <summary>
    /// The node for <paramref name="glyph"/> of the live strike
    /// <paramref name="strike"/> at <paramref name="phase"/> (0..3), hinted as
    /// <paramref name="hinting"/> says, recorded this frame: found on its chain, or made. <c>default</c> for a glyph id past the strike's font's.
    /// Per glyph, once a frame: a hash, a chain walked, and the node marked
    /// recorded (<see cref="GlyphFromChain"/>). After that, the same glyph, phase
    /// and hinting in the same frame read the strike's slot for it (<see cref="GlyphSlot"/>)
    /// and nothing else: text repeats its glyphs, so most of a frame's asks are those.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static GlyphRef GlyphFromStrike(TextEngine e, StrikeNode strike, ushort glyph, int phase, GlyphHinting hinting)
    {
        Debug.Assert((uint)phase < 4, "a phase is 0..3");
        Debug.Assert((uint)hinting < 2, "the hinting is light or none");
        ref GlyphSlot slot = ref strike.Arena.Span(strike.GlyphSlots)[GlyphSlotOf(glyph, phase)];
        if (slot.Frame == e.Frame + 1 && slot.Glyph == glyph && slot.Hinting == hinting) return slot.Ref;
        return GlyphFromChain(e, strike, glyph, phase, hinting, ref slot);
    }

    // GlyphFromStrike's first ask of a frame for a glyph: the node found on its
    // chain and marked recorded, or made, and its slot filled for the rest of
    // the frame. A glyph id past the font's has no node, and fills nothing.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static GlyphRef GlyphFromChain(TextEngine e, StrikeNode strike, ushort glyph, int phase, GlyphHinting hinting,
        ref GlyphSlot slot)
    {
        // A colour glyph sits on whole pixels: one node, at phase 0, stands
        // for every phase (the slot of the phase asked for names it).
        if (phase != 0 && strike.Font.HasColor && GlyphIsColor(strike, glyph)) phase = 0;
        ulong key = GlyphKey(strike, glyph, phase, hinting);
        GlyphNode? n = Hash.Find<GlyphNode>(e.GlyphHeads, key);
        if (n is null)
        {
            if (glyph >= strike.Font.GlyphCount) return default;
            n = GlyphMake(e, strike, key, glyph, phase, hinting);
        }
        else if (n.LastFrame != e.Frame) GlyphTouch(e, n);
        var glyphRef = new GlyphRef(n.Id, n.Gen);
        slot = new GlyphSlot { Frame = e.Frame + 1, Ref = glyphRef, Glyph = glyph, Hinting = hinting };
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
    private static GlyphNode GlyphMake(TextEngine e, StrikeNode strike, ulong key, ushort glyph, int phase, GlyphHinting hinting)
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
        if (e.LoadedGlyph == n) e.LoadedGlyph = null;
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
    // The text policy (#144), the same for every renderer that
    // draws from these rasters:
    // - x: no horizontal hinting. The outline is moved right by the node's
    //   phase, a quarter pixel at a time, and the advances layout measures
    //   with are the strike's linear ones (StrikeAdvance), so what is measured
    //   is what is drawn.
    // - y: hinted vertically only (FreeType's light target) below a device
    //   scale of 2, not hinted from 2 (TextLayer.HintingFromScale). The baseline's whole
    //   pixel is the renderer's to place.
    // - Stems darkened: the outline is widened on x by ⅛ px at 14 device px
    //   and below, tapering to none at 24 px (DarkeningFromSize), the same for
    //   every colour, since renderers blend in linear light.
    // - No embedded bitmaps. Colour glyphs are not coverage, and the policy
    //   does not apply to them (Colour glyphs, below).

    private const int LoadFlags = FT.LOAD_NO_BITMAP | FT.LOAD_IGNORE_GLOBAL_ADVANCE_WIDTH;

    // The light target sets the hinting's mode, and the box FreeType presets
    // whether or not the outline is hinted.
    private static int LoadTargetOf(GlyphHinting hinting)
        => FT.LOAD_TARGET_LIGHT | (hinting == GlyphHinting.None ? FT.LOAD_NO_HINTING : 0);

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
        s.Font.Engine.LoadedGlyph = null;
        IntPtr face = s.Font.FtFace;
        var delta = new FT.Vector { X = n.Phase * 16 };
        FT.FT_Set_Transform(face, 0, &delta);
        int error = FT.FT_Load_Glyph(face, n.Glyph, LoadFlags | LoadTargetOf(n.Hinting));
        FT.FT_Set_Transform(face, 0, null);
        if (error != 0) return 0;
        IntPtr slot = FT.Read<IntPtr>(face, FT.Face_Glyph);
        if (FT.Read<int>(slot, FT.Slot_Format) != FT.GLYPH_FORMAT_OUTLINE) return 0;
        int darkening = DarkeningFromSize(s.Size);
        if (darkening == 0) return slot;
        // An outline FreeType cannot widen is drawn as it is.
        FT.FT_Outline_EmboldenXY(slot + FT.Slot_Outline, darkening, 0);
        return FT.FT_Render_Glyph(slot, FT.RENDER_MODE_NORMAL) == 0 ? slot : 0;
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
        GlyphFormat format = GlyphFormat.Coverage;
        IntPtr loaded = n.StrikeNode.Font.HasColor ? GlyphLoadColor(n.StrikeNode, n.Glyph) : 0;
        if (loaded != 0) format = GlyphFormat.Color;
        else loaded = GlyphLoad(n);
        if (loaded == 0) return 0;
        IntPtr bitmap = loaded + FT.Slot_Bitmap;
        int rows = (int)FT.Read<uint>(bitmap, FT.Bitmap_Rows);
        int width = (int)FT.Read<uint>(bitmap, FT.Bitmap_Width);
        int left = FT.Read<int>(loaded, FT.Slot_BitmapLeft), top = FT.Read<int>(loaded, FT.Slot_BitmapTop);
        if (format == GlyphFormat.Color)
        {
            float k = n.StrikeNode.BitmapScale;
            if (k != 1f && rows > 0 && width > 0)
            {
                (width, rows) = (Math.Max(1, (int)MathF.Round(width * k)), Math.Max(1, (int)MathF.Round(rows * k)));
                (left, top) = ((int)MathF.Round(left * k), (int)MathF.Round(top * k));
            }
        }
        if (rows > 0 && width > 0 && rows <= ushort.MaxValue && width <= ushort.MaxValue
            && left is >= short.MinValue and <= short.MaxValue && top is >= short.MinValue and <= short.MaxValue)
        {
            n.Format = format;
            (n.Left, n.Top, n.Width, n.Height) = ((short)left, (short)top, (ushort)width, (ushort)rows);
        }
        var e = n.StrikeNode.Font.Engine;
        (e.LoadedGlyph, e.LoadedSlot) = (n, loaded);
        return loaded;
    }

    /// <summary>
    /// Writes the raster of the live, sized node <paramref name="n"/> into
    /// <paramref name="into"/>, its rows <paramref name="stride"/> bytes apart:
    /// Width × Height pixels of its format. The
    /// caller has checked that the rows fit. From <paramref name="loaded"/>, the
    /// slot <see cref="GlyphSize"/> just loaded it into, or loaded again when 0.
    /// A glyph FreeType cannot render is written as no coverage.
    /// </summary>
    internal static unsafe void GlyphRaster(GlyphNode n, IntPtr loaded, Span<byte> into, int stride)
    {
        if (n.Format == GlyphFormat.Color)
        {
            GlyphRasterColor(n, loaded != 0 ? loaded : GlyphLoadColor(n.StrikeNode, n.Glyph), into, stride);
            return;
        }
        int rowBytes = n.Width;
        // A darkened outline was rendered by the load: its slot holds the bitmap already.
        IntPtr slot = loaded != 0 ? loaded : GlyphLoad(n);
        if (slot == 0 || FT.Read<int>(slot, FT.Slot_Format) == FT.GLYPH_FORMAT_OUTLINE && FT.FT_Render_Glyph(slot, FT.RENDER_MODE_NORMAL) != 0)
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
        int dx = FT.Read<int>(slot, FT.Slot_BitmapLeft) - n.Left;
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

    // ── Colour glyphs ────────────────────────────────────────────────────────
    //
    // A face with colour glyphs (Font.HasColor) is asked for each glyph in
    // colour first: a CBDT or sbix bitmap, or COLR layers that FreeType blends
    // as it renders the outline. The text policy is for coverage, and none of
    // it applies: a colour glyph is not hinted, not darkened, not moved by its
    // phase, and its colours are not corrected for the text's. A bitmap strike
    // was drawn at one of the face's fixed sizes, so its rasters are scaled by
    // the strike's BitmapScale. It sits on whole device pixels, as Skia puts
    // it, so a bitmap is never resampled at a quarter pixel: its node is at
    // phase 0 whatever phase it is asked at (GlyphFromChain), and a renderer
    // rounds its pen to the nearer pixel.
    // A glyph the face has no colour for is coverage, loaded as any other.

    private const int ColorLoadFlags = FT.LOAD_COLOR | FT.LOAD_NO_HINTING | FT.LOAD_IGNORE_GLOBAL_ADVANCE_WIDTH;

    // Loads the live node n's glyph in colour, rendered, into its font's glyph
    // slot, and returns the slot: premultiplied BGRA at the strike's size (a
    // bitmap strike's at its fixed size). 0 when the glyph has no colour.
    private static IntPtr GlyphLoadColor(StrikeNode s, ushort glyph)
    {
        StrikeActivate(s);
        s.Font.Engine.LoadedGlyph = null;
        IntPtr face = s.Font.FtFace;
        if (FT.FT_Load_Glyph(face, glyph, ColorLoadFlags) != 0) return 0;
        IntPtr slot = FT.Read<IntPtr>(face, FT.Face_Glyph);
        if (FT.Read<int>(slot, FT.Slot_Format) == FT.GLYPH_FORMAT_OUTLINE && FT.FT_Render_Glyph(slot, FT.RENDER_MODE_NORMAL) != 0) return 0;
        IntPtr bitmap = slot + FT.Slot_Bitmap;
        return FT.Read<byte>(bitmap, FT.Bitmap_PixelMode) == FT.PIXEL_MODE_BGRA
            && FT.Read<int>(bitmap, FT.Bitmap_Pitch) >= 4 * (int)FT.Read<uint>(bitmap, FT.Bitmap_Width) ? slot : 0;
    }

    // Whether the font has the glyph in colour, loaded once a font for each
    // glyph id (Font.ColorGlyphs) the first time it is asked at a phase other
    // than 0. The same at every size: a face's colour tables are by glyph id.
    private static bool GlyphIsColor(StrikeNode s, ushort glyph)
    {
        var known = s.Font.ColorGlyphs ??= new byte[s.Font.GlyphCount];
        if (known[glyph] == 0) known[glyph] = GlyphLoadColor(s, glyph) != 0 ? (byte)1 : (byte)2;
        return known[glyph] == 1;
    }

    /// <summary>
    /// The glyph slot <paramref name="n"/>, sized already, is still loaded in,
    /// or 0: what <see cref="GlyphSize"/> loaded last, while nothing of the
    /// engine has loaded since. A caller that sizes a node and then asks for its
    /// raster (the GL atlas, which needs the box to find a cell before it
    /// rasterises into it) loads the glyph once.
    /// </summary>
    internal static IntPtr LoadedSlotOf(GlyphNode n)
    {
        var e = n.StrikeNode.Font.Engine;
        return e.LoadedGlyph == n ? e.LoadedSlot : 0;
    }

    // Writes the colour node n's raster from slot, which GlyphLoadColor loaded
    // (0: nothing, written as clear), into its box, R, G, B, A: FreeType's
    // B, G, R, A swapped, scaled from the bitmap's size to the box's by area
    // averaging when it shrinks and bilinearly when it grows. Premultiplied
    // stays premultiplied: no channel is written above its alpha.
    private static unsafe void GlyphRasterColor(GlyphNode n, IntPtr slot, Span<byte> into, int stride)
    {
        int dw = n.Width, dh = n.Height;
        IntPtr bitmap = slot + FT.Slot_Bitmap;
        int sh = slot == 0 ? 0 : (int)FT.Read<uint>(bitmap, FT.Bitmap_Rows);
        int sw = slot == 0 ? 0 : (int)FT.Read<uint>(bitmap, FT.Bitmap_Width);
        if (sw == 0 || sh == 0)
        {
            for (int y = 0; y < dh; y++) into.Slice(y * stride, dw * 4).Clear();
            return;
        }
        int pitch = FT.Read<int>(bitmap, FT.Bitmap_Pitch);
        byte* src = (byte*)FT.Read<IntPtr>(bitmap, FT.Bitmap_Buffer);
        float fx = sw / (float)dw, fy = sh / (float)dh;
        bool shrinks = fx >= 1f && fy >= 1f;
        float norm = shrinks ? 1f / (fx * fy) : 1f;
        for (int y = 0; y < dh; y++)
        {
            var row = into.Slice(y * stride, dw * 4);
            for (int x = 0; x < dw; x++)
            {
                float b = 0f, g = 0f, r = 0f, a = 0f;
                if (shrinks)
                {
                    // Every source pixel under the box's pixel, by the share of it inside.
                    float x0 = x * fx, x1 = x0 + fx, y0 = y * fy, y1 = y0 + fy;
                    int sy1 = Math.Min(sh, (int)MathF.Ceiling(y1)), sx1 = Math.Min(sw, (int)MathF.Ceiling(x1));
                    for (int sy = (int)y0; sy < sy1; sy++)
                    {
                        float wy = MathF.Min(y1, sy + 1) - MathF.Max(y0, sy);
                        for (int sx = (int)x0; sx < sx1; sx++)
                        {
                            float w = (MathF.Min(x1, sx + 1) - MathF.Max(x0, sx)) * wy;
                            Tap(src + (nint)sy * pitch + sx * 4, w, ref b, ref g, ref r, ref a);
                        }
                    }
                }
                else
                {
                    float sx = MathF.Max(0f, (x + 0.5f) * fx - 0.5f), sy = MathF.Max(0f, (y + 0.5f) * fy - 0.5f);
                    int ax = Math.Min(sw - 1, (int)sx), ay = Math.Min(sh - 1, (int)sy);
                    int bx = Math.Min(sw - 1, ax + 1), by = Math.Min(sh - 1, ay + 1);
                    float tx = sx - ax, ty = sy - ay;
                    byte* top = src + (nint)ay * pitch, bottom = src + (nint)by * pitch;
                    Tap(top + ax * 4, (1 - tx) * (1 - ty), ref b, ref g, ref r, ref a);
                    Tap(top + bx * 4, tx * (1 - ty), ref b, ref g, ref r, ref a);
                    Tap(bottom + ax * 4, (1 - tx) * ty, ref b, ref g, ref r, ref a);
                    Tap(bottom + bx * 4, tx * ty, ref b, ref g, ref r, ref a);
                }
                byte alpha = ByteOf(a * norm);
                row[x * 4] = Math.Min(alpha, ByteOf(r * norm));
                row[x * 4 + 1] = Math.Min(alpha, ByteOf(g * norm));
                row[x * 4 + 2] = Math.Min(alpha, ByteOf(b * norm));
                row[x * 4 + 3] = alpha;
            }
        }
    }

    // A BGRA source pixel, weighted, into the sums.
    private static unsafe void Tap(byte* p, float w, ref float b, ref float g, ref float r, ref float a)
        => (b, g, r, a) = (b + p[0] * w, g + p[1] * w, r + p[2] * w, a + p[3] * w);

    private static byte ByteOf(float v) => (byte)Math.Clamp((int)MathF.Round(v), 0, 255);
}

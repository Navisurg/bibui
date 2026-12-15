using System.Runtime.CompilerServices;
using Bibui.Core.Draw;
using Bibui.Stdlib;
using Bibui.Text;

namespace Bibui.Gl;

/// <summary>
/// The GPU renderer's glyph atlas (#144), on the CPU: a page per raster
/// format (<see cref="GpuAtlasPage"/>: coverage, R8, and colour, RGBA8),
/// each cut into cells by its own <see cref="ShelfPacker"/> with its texels
/// (its mirror, which uploads copy from), and an entry per glyph node saying
/// which cell holds the node's raster, made for which generation. A node's
/// format says which page its cell is on. It knows no graphics API: the GPU
/// frame's upload commands (<see cref="GpuCommandKind.UploadAtlas"/>) say
/// which rect of which page reaches the GPU's copy of it, which the submit
/// owns.
///
/// <para><b>Derived, and checked per glyph.</b> The text layer's glyph node is
/// the only truth; an entry is a cache of what was made from one node at one
/// generation. A glyph whose entry has another generation, or whose cell was
/// evicted, is a miss (<see cref="Derive"/>): its old cell is freed, the text
/// layer rasterises the node (<see cref="TextLayer.GlyphRasterInto"/>) into the
/// staging area, and the raster is copied into a cell of its page's mirror. The
/// mirror's rects not uploaded yet (<see cref="GpuAtlasPage.Dirty"/>, one a shelf) then
/// become upload commands before the next draw. Dropping the atlas (<see cref="Drop"/>) changes
/// nothing but speed. Nothing flows back: the atlas never writes the glyph
/// table, and the text layer never reads the atlas.</para>
///
/// <para><b>One glyph table.</b> A node index means something only in the
/// <see cref="Fonts"/> it came from: the entries are one Fonts'
/// (<see cref="Of"/>), and a list from another drops them first
/// (<see cref="BindTo"/>).</para>
///
/// <para><b>Full is not a failure.</b> A cell drawn in this frame is drawn by a
/// batch the GPU has not drawn yet, so the packer never takes it; when every
/// cell of its page that could make room was drawn since the last
/// <see cref="ShelfPacker.Advance"/>, <see cref="CellFor"/> returns false and
/// the frame flushes, keeps the texels its uploads so far read, advances and
/// asks again. A glyph larger than a cell is not kept: the
/// frame draws it from a texture of its own each time.</para>
///
/// <para>The GPU frame's, on its renderer's thread; released with it.</para>
///
/// <para><b>Shape</b> (rules C4, M5): long-lived state the frame refers to,
/// so a <c>sealed</c> class. Its entries are a side table of struct values
/// by glyph node id, as the managed atlas's are (#158): derived values, on no
/// list and linked to nothing; the cells they name are the packer's class
/// nodes.</para>
/// </summary>
internal sealed class GpuAtlas
{
    /// <summary>The coverage page's side: 2048 px holds every steady scene's glyphs many times over.</summary>
    public const int PageSide = 2048;

    /// <summary>The colour page's side: 1024 px, at four bytes a texel, holds hundreds of emoji at text sizes.</summary>
    public const int ColorPageSide = 1024;

    // The staging area's rows: the largest cell's, at the largest format's four bytes a pixel.
    public const int StagingStride = 4 * ShelfPacker.MaxSide;

    public readonly GpuAtlasPage Coverage = new() { Index = 0, BytesPerPixel = 1 };
    public readonly GpuAtlasPage Color = new() { Index = 1, BytesPerPixel = 4 };
    public Arena Staging;           // a miss's raster before it is copied into its cell: made at the first miss
    public GpuAtlasEntry[] Entries = [];   // by GlyphNode.Id of Of's nodes: a side table of derived values (no links, on no list), grown by doubling, never shrunk
    public Fonts? Of;               // whose glyph nodes the entries are of

    // Counted for the tests and the benchmark: glyphs rasterised, entries named
    // by a draw-list entry whose node has since been freed, cells taken from a
    // node, flushes made to free cells.
    public long Misses, Stale, Evictions, FullFlushes;

    /// <summary>The page a raster of <paramref name="format"/> is kept on; its index is what a glyph instance names (<see cref="GlyphInstance.Page"/>).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static GpuAtlasPage PageOf(GpuAtlas atlas, GlyphFormat format) => format == GlyphFormat.Color ? atlas.Color : atlas.Coverage;

    /// <summary>
    /// Every page's packer may take any cell again (<see cref="ShelfPacker.Advance"/>):
    /// at a frame's start, and when a full page has made the frame flush, so
    /// that no batch not yet in a draw command samples either page.
    /// </summary>
    public static void Advance(GpuAtlas atlas)
    {
        atlas.Coverage.Packer?.Advance();   // null: no page made yet
        atlas.Color.Packer?.Advance();
    }

    /// <summary>The atlas is for <paramref name="fonts"/>' glyph nodes from now on: when it held another Fonts' cells, they are dropped first.</summary>
    public static void BindTo(GpuAtlas atlas, Fonts fonts)
    {
        if (atlas.Of == fonts) return;
        Drop(atlas);
        atlas.Of = fonts;
    }

    /// <summary>The entry of the glyph node whose id is <paramref name="node"/>: the zero entry, which matches no live node, until one is derived.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ref GpuAtlasEntry EntryOf(GpuAtlas atlas, int node)
    {
        if (node >= atlas.Entries.Length)
            Array.Resize(ref atlas.Entries, Math.Max(node + 1, Math.Max(512, atlas.Entries.Length * 2)));
        return ref atlas.Entries[node];
    }

    /// <summary>
    /// Rasterises <paramref name="glyph"/>, whose node is live, into the staging
    /// area, and makes <paramref name="entry"/> the node's at its generation
    /// with its box: what it holds until a cell is found for it
    /// (<see cref="CellFor"/>). The old cell, if any, is freed. Returns whether
    /// the raster is to be kept in a cell: a glyph that has pixels and fits one.
    /// </summary>
    public static bool Derive(GpuAtlas atlas, Fonts fonts, GlyphRef glyph, ref GpuAtlasEntry entry)
    {
        atlas.Misses++;
        if (entry.Cell is not null) PageOf(atlas, entry.Box.Format).Packer!.Free(entry.Cell);
        if (atlas.Staging.Capacity == 0)
        {
            atlas.Staging = Arena.Create((nuint)(StagingStride * ShelfPacker.MaxSide));
            atlas.Staging.Push<byte>(StagingStride * ShelfPacker.MaxSide);
        }
        var staging = atlas.Staging.Span(atlas.Staging.BytesSince(0));
        bool rasterised = TextLayer.GlyphRasterInto(fonts, glyph, staging, StagingStride);
        var box = TextLayer.GlyphBoxOf(fonts, glyph);
        entry = new GpuAtlasEntry { Gen = glyph.Gen, Box = box };
        // Nothing to keep, or larger than any cell.
        if (box.Format == GlyphFormat.Empty || !rasterised || box.Width > ShelfPacker.MaxSide || box.Height > ShelfPacker.MaxSide) return false;
        var page = PageOf(atlas, box.Format);
        if (page.Packer is null) Make(page, box.Format == GlyphFormat.Color ? ColorPageSide : PageSide);
        return true;
    }

    /// <summary>
    /// A cell for <paramref name="node"/>'s entry on its format's page, holding
    /// the raster <see cref="Derive"/> left in the staging area, copied into
    /// the page's mirror;
    /// false when every cell that could make room was drawn since the last
    /// advance, and nothing was changed: the renderer flushes, advances the
    /// packer and asks again, which then finds one.
    /// </summary>
    public static bool CellFor(GpuAtlas atlas, int node, ref GpuAtlasEntry entry)
    {
        var box = entry.Box;
        var page = PageOf(atlas, box.Format);
        ShelfCell? cell = page.Packer!.CellFromSize(box.Width, box.Height, node);
        // The owners of the cells it took lose them, whether or not it found
        // one: emptying shelves to make room can take cells and still not make
        // enough, and those owners must not keep cells handed out next. They
        // are all this page's: a node's cell is on its format's page.
        foreach (int owner in page.Packer.Evicted())
        {
            atlas.Entries[owner].Cell = null;
            atlas.Evictions++;
        }
        if (cell is null) return false;
        var at = cell;
        // A row at a time, from the staging area's rows into the cell's.
        var mirror = page.Mirror.Span(page.Mirror.BytesSince(0));
        var staging = atlas.Staging.Span(atlas.Staging.BytesSince(0));
        int w = box.Width, bpp = page.BytesPerPixel, rowBytes = page.Side * bpp;
        for (int y = 0; y < box.Height; y++)
        {
            var to = mirror.Slice((at.Y + y) * rowBytes + at.X * bpp, w * bpp);
            staging.Slice(y * StagingStride, w * bpp).CopyTo(to);
        }
        // Dirty: joined to the rect of the cell's shelf, found by its top. One
        // rect for the whole page uploaded megabytes a cold frame, most of it
        // texels that had not changed (#164): a shelf's new cells are mostly
        // side by side, so a rect a shelf is close to what changed, in a
        // few uploads. A rect may take in cells between that did not change:
        // the mirror holds their texels too, so uploading them changes nothing.
        var dirty = GpuFrame.All<PixelRect>(page.Dirty);
        int k = dirty.Length - 1;
        while (k >= 0 && dirty[k].Top != at.Y) k--;
        if (k < 0) page.Dirty.Push<PixelRect>(1)[0] = new PixelRect(at.X, at.Y, at.X + w, at.Y + box.Height);
        else
        {
            var r = dirty[k];
            dirty[k] = new PixelRect(Math.Min(r.Left, at.X), r.Top, Math.Max(r.Right, at.X + w), Math.Max(r.Bottom, at.Y + box.Height));
        }
        (entry.Cell, entry.X, entry.Y) = (cell, (ushort)at.X, (ushort)at.Y);
        return true;
    }

    // A page, at the first glyph of its format that has pixels: its packer and its texels.
    private static void Make(GpuAtlasPage page, int side)
    {
        if (page.Side <= 0) page.Side = side;
        page.Packer = ShelfPacker.Create(page.Side, page.Side);
        int bytes = page.Side * page.Side * page.BytesPerPixel;
        page.Mirror = Arena.Create((nuint)bytes);
        page.Mirror.Push<byte>(bytes);
        // A rect a distinct top, and a top is a row of the page: never more than Side of them.
        page.Dirty = Arena.Create((nuint)(page.Side * Unsafe.SizeOf<PixelRect>()));
    }

    /// <summary>
    /// Drops the pages and every entry: the next glyph of each node misses and
    /// is rasterised again, into a page made again. Changes nothing but speed.
    /// </summary>
    public static void Drop(GpuAtlas atlas)
    {
        foreach (var page in (ReadOnlySpan<GpuAtlasPage>)[atlas.Coverage, atlas.Color])
        {
            page.Packer?.Release();
            page.Packer = null;
            page.Mirror.Release();
            page.Mirror = default;
            page.Dirty.Release();
            page.Dirty = default;
        }
        Array.Clear(atlas.Entries);
    }

    /// <summary>Frees the pages and the staging area: the renderer is done with them.</summary>
    public static void Dispose(GpuAtlas atlas)
    {
        Drop(atlas);
        atlas.Staging.Release();
        atlas.Staging = default;
        atlas.Of = null;
    }
}

/// <summary>
/// One page of the atlas: one raster format's texels, cut into cells by its
/// own packer, with the generations and eviction its packer keeps. Long-lived
/// state the atlas and the frame refer to, so a <c>sealed</c> class (rule C4).
/// Made at the first glyph of its format with pixels; dropped with the atlas.
/// </summary>
internal sealed class GpuAtlasPage
{
    public int Index;               // what a glyph instance and an upload name it by: 0 coverage, 1 colour
    public int BytesPerPixel;       // 1: R8 coverage; 4: RGBA8, premultiplied colour
    public int Side;                // px: GpuAtlas.PageSide or ColorPageSide, unless a test asks for a smaller page before its first glyph
    public ShelfPacker? Packer;     // its cells; made with the page, null until then
    public Arena Mirror;            // its texels on the CPU, Side² pixels, rows Side × BytesPerPixel bytes apart
    public Arena Dirty;             // PixelRect: the mirror's texels in no upload command yet, a rect a shelf top; made with the page, popped by the frame's uploads
}

/// <summary>
/// A glyph node's entry (<see cref="GpuAtlas.Entries"/>[node id]): what was
/// made from the node at generation <see cref="Gen"/>, its box, and the cell
/// holding its raster with where that is on the page of its box's format. No cell (null) when it has
/// none: an empty glyph, one larger than a cell, or one whose cell was
/// evicted. <see cref="Touched"/> is the frame that last touched its cell, so
/// a frame touches it once. The zero entry matches no live node, whose
/// generation is never 0.
/// </summary>
internal struct GpuAtlasEntry
{
    public uint Gen;
    public ShelfCell? Cell;
    public ushort X, Y;         // the cell's top-left on the page
    public GlyphBox Box;
    public ulong Touched;
}

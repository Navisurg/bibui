using Bibui.Stdlib;
using Bibui.Text;

namespace Bibui.Raster.Managed.Backend;

/// <summary>
/// The managed renderer's CPU atlas (#144, section 7): a page for each kind of
/// glyph raster, cut into cells by <see cref="ShelfPacker"/>, and an entry per
/// glyph node saying which cell holds its raster, made for which generation.
///
/// <para><b>Derived, and checked per glyph.</b> The text layer's glyph node is
/// the only truth; an entry is a cache of what was made from one node at one
/// generation: its box, and the cell its raster is in. A glyph whose entry has
/// another generation, or whose cell was evicted, is a miss (<see cref="Derive"/>):
/// its old cell is freed, the text layer rasterises the node
/// (<see cref="TextLayer.GlyphRasterInto"/>, which sizes it from the same
/// load), and the raster goes into a cell of its box. So dropping the atlas
/// (<see cref="Drop"/>) changes nothing but speed, and a node freed and reused
/// for another glyph is never drawn from the old cell. Nothing flows back: the
/// atlas never writes a glyph node.</para>
///
/// <para><b>One Fonts.</b> A node's id means something only in the
/// <see cref="Fonts"/> it came from, so the entries are one Fonts' (<see cref="Of"/>).
/// A list from another (a renderer drawing several runtimes, as a gallery's
/// pages are drawn) drops the atlas first (<see cref="BindTo"/>).</para>
///
/// <para><b>Memory.</b> A page is made at the first glyph of its format, its
/// pixels on an arena of exactly the page, and is never made smaller. Full
/// is not a failure: the packer evicts the least recently drawn cells, and
/// each evicted cell's entry loses it. The managed renderer blends a glyph as
/// soon as its cell is found, so every cell drawn so far is done with: when
/// the packer has nothing left untouched since its last <see cref="ShelfPacker.Advance"/>,
/// the atlas advances it and asks again. A glyph larger than a cell
/// (<see cref="ShelfPacker.MaxSide"/>) is not kept: the caller rasterises it
/// into scratch memory each time it draws it. A miss rasterises into a
/// staging area of the largest cell's size, made once, and copies the raster
/// into its cell: a node is loaded once, for its box and its raster both. The
/// renderer's, on its thread; released with it.</para>
/// </summary>
internal struct GlyphAtlas
{
    // A page's side, as the design sizes it: 2048 px holds every steady
    // scene's glyphs many times over (#144, section 7, "The atlas").
    internal const int PageSide = 2048;

    // The staging area's rows: the largest cell's, at three bytes a pixel.
    private const int StagingStride = ShelfPacker.MaxSide * 3;

    public AtlasPage Coverage;      // GlyphFormat.Coverage's page: made at the first such glyph
    public AtlasPage Subpixel;      // GlyphFormat.Subpixel's: made at the first such glyph
    public Arena Staging;           // a miss's raster, before it is copied into its cell: made at the first miss
    public AtlasEntry[] Entries;    // by GlyphNode.Id of Of's nodes: grown by doubling, never shrunk; null until the first glyph
    public Fonts? Of;               // whose glyph nodes the entries are of

    // Counted for the tests: glyphs rasterised, entries named by a draw-list
    // entry whose node has since been freed, cells taken from a node.
    public long Misses, Stale, Evictions;

    /// <summary>
    /// The atlas is for <paramref name="fonts"/>' glyph nodes from now on: when
    /// it held another Fonts' cells, it is dropped first.
    /// </summary>
    public static void BindTo(ref GlyphAtlas atlas, Fonts fonts)
    {
        if (atlas.Of == fonts) return;
        Drop(ref atlas);
        atlas.Of = fonts;
    }

    /// <summary>The entry of the glyph node whose id is <paramref name="node"/>: the zero entry, which matches no live node, until one is derived.</summary>
    public static ref AtlasEntry EntryOf(ref GlyphAtlas atlas, int node)
    {
        if (atlas.Entries is null || node >= atlas.Entries.Length)
            Array.Resize(ref atlas.Entries, Math.Max(node + 1, (atlas.Entries?.Length ?? 512) * 2));
        return ref atlas.Entries[node];
    }

    /// <summary>
    /// Whether <paramref name="entry"/> holds what <paramref name="glyph"/>
    /// draws: made for its generation, and its raster in a cell, or nothing to
    /// keep (an empty glyph, or one larger than a cell).
    /// </summary>
    public static bool Holds(in AtlasEntry entry, GlyphRef glyph)
        => entry.Gen == glyph.Gen && (entry.Cell is not null || entry.Box.Format == GlyphFormat.Empty || !Fits(entry.Box));

    /// <summary>Whether a raster of <paramref name="box"/> is kept in a cell: both sides at most <see cref="ShelfPacker.MaxSide"/>.</summary>
    public static bool Fits(in GlyphBox box) => box.Width <= ShelfPacker.MaxSide && box.Height <= ShelfPacker.MaxSide;

    /// <summary>
    /// Derives <paramref name="entry"/> for <paramref name="glyph"/>, whose
    /// node is live: its old cell freed, the node rasterised once, into the
    /// staging area, and its box (sized by that load) and, when it fits one, a
    /// cell holding the raster kept in the entry.
    /// </summary>
    public static void Derive(ref GlyphAtlas atlas, Fonts fonts, GlyphRef glyph, ref AtlasEntry entry)
    {
        atlas.Misses++;
        if (entry.Cell is not null) PageOf(ref atlas, entry.Box.Format).Packer.Free(entry.Cell);
        if (atlas.Staging.Capacity == 0)
        {
            atlas.Staging = Arena.Create((nuint)(StagingStride * ShelfPacker.MaxSide));
            atlas.Staging.Push<byte>(StagingStride * ShelfPacker.MaxSide);
        }
        var staging = atlas.Staging.Span(atlas.Staging.BytesSince(0));
        bool rasterised = TextLayer.GlyphRasterInto(fonts, glyph, staging, StagingStride);
        var box = TextLayer.GlyphBoxOf(fonts, glyph);
        entry = new AtlasEntry { Gen = glyph.Gen, Box = box };
        if (box.Format == GlyphFormat.Empty || !rasterised) return;   // nothing to keep, or larger than any cell

        ref var page = ref PageOf(ref atlas, box.Format);
        ShelfCell? cell = page.Packer.CellFromSize(box.Width, box.Height, glyph.Id);
        // NOTE(k): an ask that returns null may have taken cells already (old
        // shelves emptied before it found the room still too short): their
        // owners forget them before the packer is asked again, which reports
        // only its own.
        Forget(ref atlas, page.Packer, box.Format);
        if (cell is null)
        {
            // Every cell that could make room was drawn since the last
            // advance, and has been blended already: they may all be taken.
            page.Packer.Advance();
            cell = page.Packer.CellFromSize(box.Width, box.Height, glyph.Id);
            Forget(ref atlas, page.Packer, box.Format);
            if (cell is null) return;   // no room even so: drawn from scratch memory, as a glyph larger than a cell
        }
        int bytesPerPixel = GlyphBox.BytesPerPixel(box.Format), stride = page.Width * bytesPerPixel, row = box.Width * bytesPerPixel;
        int offset = cell.Y * stride + cell.X * bytesPerPixel;
        // A copy a row: the cell holds the box, and the staging area every cell.
        var pixels = Pixels(page)[offset..];
        ref byte to = ref System.Runtime.InteropServices.MemoryMarshal.GetReference(pixels);
        ref byte from = ref System.Runtime.InteropServices.MemoryMarshal.GetReference(staging);
        for (int y = 0; y < box.Height; y++)
            System.Runtime.CompilerServices.Unsafe.CopyBlockUnaligned(
                ref System.Runtime.CompilerServices.Unsafe.Add(ref to, (nint)y * stride),
                ref System.Runtime.CompilerServices.Unsafe.Add(ref from, (nint)y * StagingStride), (uint)row);
        (entry.Cell, entry.Offset) = (cell, offset);
    }

    // The cells the packer's last ask took from their owners, on the page of
    // format: each owner's entry loses its cell.
    private static void Forget(ref GlyphAtlas atlas, ShelfPacker packer, GlyphFormat format)
    {
        foreach (int owner in packer.Evicted())
        {
            ref var evicted = ref atlas.Entries[owner];
            if (evicted.Box.Format == format) evicted.Cell = null;
            atlas.Evictions++;
        }
    }

    /// <summary>A frame begins: the cells drawn in the last may be taken again.</summary>
    public static void Advance(ref GlyphAtlas atlas)
    {
        atlas.Coverage.Packer?.Advance();   // null: a page not made
        atlas.Subpixel.Packer?.Advance();
    }

    /// <summary>
    /// Drops every page and entry: the next glyph of each node misses and is
    /// rasterised again, into pages made again. Changes nothing but speed.
    /// </summary>
    public static void Drop(ref GlyphAtlas atlas)
    {
        Release(ref atlas.Coverage);
        Release(ref atlas.Subpixel);
        if (atlas.Entries is not null) Array.Clear(atlas.Entries);
    }

    /// <summary>The page of <paramref name="format"/>, made the first time it is asked for.</summary>
    public static ref AtlasPage PageOf(ref GlyphAtlas atlas, GlyphFormat format)
    {
        ref var page = ref format == GlyphFormat.Subpixel ? ref atlas.Subpixel : ref atlas.Coverage;
        if (page.Width == 0)
        {
            int bytesPerPixel = GlyphBox.BytesPerPixel(format);
            page = new AtlasPage
            {
                Packer = ShelfPacker.Create(PageSide, PageSide),
                Pixels = Arena.Create((nuint)(PageSide * PageSide * bytesPerPixel)),
                Width = PageSide, Height = PageSide, BytesPerPixel = bytesPerPixel,
            };
            page.Pixels.Push<byte>(PageSide * PageSide * bytesPerPixel);
        }
        return ref page;
    }

    /// <summary>The page's pixels: everything pushed on its arena, which is exactly the page. Empty for a page not made.</summary>
    internal static Span<byte> Pixels(in AtlasPage page) => page.Pixels.Span(page.Pixels.BytesSince(0));

    private static void Release(ref AtlasPage page)
    {
        page.Packer?.Release();
        page.Pixels.Release();
        page = default;
    }

    /// <summary>Frees the pages and the staging area: the renderer is done with them.</summary>
    public static void Dispose(ref GlyphAtlas atlas)
    {
        Release(ref atlas.Coverage);
        Release(ref atlas.Subpixel);
        atlas.Staging.Release();
        atlas.Staging = default;
    }
}

/// <summary>
/// One page of the atlas: its packer, and its pixels on an arena of exactly the
/// page, <see cref="BytesPerPixel"/> bytes a pixel, rows <c>Width ×
/// BytesPerPixel</c> apart. The zero page has not been made.
/// </summary>
internal struct AtlasPage
{
    public ShelfPacker Packer;      // null on the zero page
    public Arena Pixels;
    public int Width, Height, BytesPerPixel;
}

/// <summary>
/// A glyph node's entry (<see cref="GlyphAtlas.Entries"/>[node id]): what
/// was made from the node at generation <see cref="Gen"/>, its box, and the
/// cell holding its raster on the page of the box's format, with where that
/// cell starts in the page's pixels. No cell (null) when it has none: an empty
/// glyph, one larger than a cell, or one whose cell was evicted. The zero
/// entry matches no live node, whose generation is never 0.
/// </summary>
internal struct AtlasEntry
{
    public uint Gen;
    public ShelfCell? Cell;     // the packer's node holding the raster; dropped when the packer reports it evicted or it is freed
    public int Offset;      // the cell's top-left, in bytes from its page's start
    public GlyphBox Box;
}

using System.Runtime.CompilerServices;
using Bibui.Core.Draw;
using Bibui.Stdlib;
using Bibui.Text;

namespace Bibui.Gl;

/// <summary>
/// The GPU renderer's glyph atlas (#144, section 7), on the CPU: one page of
/// <see cref="PageSide"/>² coverage texels cut into cells by
/// <see cref="ShelfPacker"/>, the page's texels (its mirror: an arena of
/// exactly the page, which uploads copy from), and an entry per glyph node
/// saying which cell holds the node's raster, made for which generation. It
/// knows no graphics API: the GPU frame's upload commands
/// (<see cref="GpuCommandKind.UploadAtlas"/>) say which rect of the page
/// reaches the GPU's copy of it, which the submit owns.
///
/// <para><b>Derived, and checked per glyph.</b> The text layer's glyph node is
/// the only truth; an entry is a cache of what was made from one node at one
/// generation. A glyph whose entry has another generation, or whose cell was
/// evicted, is a miss (<see cref="Derive"/>): its old cell is freed, the text
/// layer rasterises the node (<see cref="TextLayer.GlyphRasterInto"/>) into the
/// staging area, and the raster is copied into a cell of the mirror. The
/// mirror's rects not uploaded yet (<see cref="Dirty"/>, one a shelf) then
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
/// cell that could make room was drawn since the last
/// <see cref="ShelfPacker.Advance"/>, <see cref="CellFor"/> returns false and
/// the frame flushes, keeps the texels its uploads so far read, advances and
/// asks again (design step 5). A glyph larger than a cell is not kept: the
/// frame draws it from a texture of its own each time.</para>
///
/// <para><b>Subpixel nodes</b> (a frame whose text asks for subpixel edges)
/// are drawn as grayscale coverage, the mean of their three samples: the
/// rect program blends one coverage a pixel (no dual-source blending in GLES
/// 3.0 core). The GPU frame's, on its renderer's thread; released with it.</para>
///
/// <para><b>Shape</b> (rules C4, M5): long-lived state the frame refers to,
/// so a <c>sealed</c> class. Its entries are a side table of struct values
/// by glyph node id, as the managed atlas's are (#158): derived values, on no
/// list and linked to nothing; the cells they name are the packer's class
/// nodes.</para>
/// </summary>
internal sealed class GpuAtlas
{
    /// <summary>The page's side, as the design sizes it: 2048 px holds every steady scene's glyphs many times over.</summary>
    public const int PageSide = 2048;

    // The staging area's rows: the largest cell's, at three bytes a pixel.
    public const int StagingStride = ShelfPacker.MaxSide * 3;

    public int Side;                // the page's side, px: PageSide, unless a test asks for a smaller page before the first glyph
    public ShelfPacker? Packer;     // the page's cells; made with the page, null until then
    public Arena Mirror;            // the page's texels on the CPU, Side² bytes, rows Side apart
    public Arena Staging;           // a miss's raster before it is copied into its cell: made at the first miss
    public Arena Dirty;             // PixelRect: the mirror's texels in no upload command yet, a rect a shelf top; made with the page, popped by the frame's uploads
    public GpuAtlasEntry[] Entries = [];   // by GlyphNode.Id of Of's nodes: a side table of derived values (no links, on no list), grown by doubling, never shrunk
    public Fonts? Of;               // whose glyph nodes the entries are of

    // Counted for the tests and the benchmark: glyphs rasterised, entries named
    // by a draw-list entry whose node has since been freed, cells taken from a
    // node, flushes made to free cells.
    public long Misses, Stale, Evictions, FullFlushes;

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
        if (entry.Cell is not null) atlas.Packer!.Free(entry.Cell);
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
        if (atlas.Packer is null) Make(atlas);
        return true;
    }

    /// <summary>
    /// A cell for <paramref name="node"/>'s entry, holding the raster
    /// <see cref="Derive"/> left in the staging area, copied into the mirror;
    /// false when every cell that could make room was drawn since the last
    /// advance, and nothing was changed: the renderer flushes, advances the
    /// packer and asks again, which then finds one.
    /// </summary>
    public static bool CellFor(GpuAtlas atlas, int node, ref GpuAtlasEntry entry)
    {
        var box = entry.Box;
        ShelfCell? cell = atlas.Packer!.CellFromSize(box.Width, box.Height, node);
        // The owners of the cells it took lose them, whether or not it found
        // one: emptying shelves to make room can take cells and still not make
        // enough, and those owners must not keep cells handed out next.
        foreach (int owner in atlas.Packer.Evicted())
        {
            atlas.Entries[owner].Cell = null;
            atlas.Evictions++;
        }
        if (cell is null) return false;
        var at = cell;
        // A row at a time: coverage as it is, subpixel coverage as the mean of its three samples.
        var mirror = atlas.Mirror.Span(atlas.Mirror.BytesSince(0));
        var staging = atlas.Staging.Span(atlas.Staging.BytesSince(0));
        int w = box.Width, side = atlas.Side;
        for (int y = 0; y < box.Height; y++)
        {
            var to = mirror.Slice((at.Y + y) * side + at.X, w);
            var from = staging.Slice(y * StagingStride);
            if (box.Format == GlyphFormat.Subpixel)
                for (int x = 0; x < w; x++) to[x] = (byte)((from[3 * x] + from[3 * x + 1] + from[3 * x + 2] + 1) / 3);
            else from[..w].CopyTo(to);
        }
        // Dirty: joined to the rect of the cell's shelf, found by its top. One
        // rect for the whole page uploaded megabytes a cold frame, most of it
        // texels that had not changed (#164): a shelf's new cells are mostly
        // side by side, so a rect a shelf is close to what changed, in a
        // few uploads. A rect may take in cells between that did not change:
        // the mirror holds their texels too, so uploading them changes nothing.
        var dirty = GpuFrame.All<PixelRect>(atlas.Dirty);
        int k = dirty.Length - 1;
        while (k >= 0 && dirty[k].Top != at.Y) k--;
        if (k < 0) atlas.Dirty.Push<PixelRect>(1)[0] = new PixelRect(at.X, at.Y, at.X + w, at.Y + box.Height);
        else
        {
            var r = dirty[k];
            dirty[k] = new PixelRect(Math.Min(r.Left, at.X), r.Top, Math.Max(r.Right, at.X + w), Math.Max(r.Bottom, at.Y + box.Height));
        }
        (entry.Cell, entry.X, entry.Y) = (cell, (ushort)at.X, (ushort)at.Y);
        return true;
    }

    // The page, at the first glyph that has pixels: its packer and its texels.
    private static void Make(GpuAtlas atlas)
    {
        if (atlas.Side <= 0) atlas.Side = PageSide;
        atlas.Packer = ShelfPacker.Create(atlas.Side, atlas.Side);
        atlas.Mirror = Arena.Create((nuint)(atlas.Side * atlas.Side));
        atlas.Mirror.Push<byte>(atlas.Side * atlas.Side);
        // A rect a distinct top, and a top is a row of the page: never more than Side of them.
        atlas.Dirty = Arena.Create((nuint)(atlas.Side * Unsafe.SizeOf<PixelRect>()));
    }

    /// <summary>
    /// Drops the page and every entry: the next glyph of each node misses and
    /// is rasterised again, into a page made again. Changes nothing but speed.
    /// </summary>
    public static void Drop(GpuAtlas atlas)
    {
        atlas.Packer?.Release();
        atlas.Packer = null;
        atlas.Mirror.Release();
        atlas.Mirror = default;
        atlas.Dirty.Release();
        atlas.Dirty = default;
        Array.Clear(atlas.Entries);
    }

    /// <summary>Frees the page and the staging area: the renderer is done with them.</summary>
    public static void Dispose(GpuAtlas atlas)
    {
        Drop(atlas);
        atlas.Staging.Release();
        atlas.Staging = default;
        atlas.Of = null;
    }
}

/// <summary>
/// A glyph node's entry (<see cref="GpuAtlas.Entries"/>[node id]): what was
/// made from the node at generation <see cref="Gen"/>, its box, and the cell
/// holding its raster with where that is on the page. No cell (null) when it has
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

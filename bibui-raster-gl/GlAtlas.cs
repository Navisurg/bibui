using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Bibui.Gl;
using Bibui.Stdlib;
using Bibui.Text;
using static Bibui.Gl.GlFunctions;

namespace Bibui.Raster.Gl;

/// <summary>
/// The GL renderer's glyph atlas (#144, section 7): one R8 page of
/// <see cref="PageSide"/>² texels on the GPU, cut into cells by
/// <see cref="ShelfPacker"/>, its CPU mirror (the upload staging, an arena of
/// exactly the page), and an entry per glyph node saying which cell holds the
/// node's raster, made for which generation.
///
/// <para><b>Derived, and checked per glyph.</b> The text layer's glyph node is
/// the only truth; an entry is a cache of what was made from one node at one
/// generation. A glyph whose entry has another generation, or whose cell was
/// evicted, is a miss (<see cref="Derive"/>): its old cell is freed, the text
/// layer rasterises the node (<see cref="TextLayer.GlyphRasterInto"/>) into the
/// staging area, and the raster is copied into a cell of the mirror, whose
/// dirty rect then reaches the texture with one upload before the next draw
/// (<see cref="Upload"/>). Dropping the atlas (<see cref="Drop"/>) changes
/// nothing but speed. Nothing flows back: the atlas never writes the glyph
/// table, and the text layer never reads the atlas.</para>
///
/// <para><b>One glyph table.</b> A node index means something only in the
/// <see cref="Fonts"/> it came from: the entries are one Fonts'
/// (<see cref="Of"/>), and a list from another drops them first
/// (<see cref="BindTo"/>).</para>
///
/// <para><b>Full is not a failure.</b> A cell drawn in this frame is drawn by a
/// batch not yet flushed, so the packer never takes it; when every cell that
/// could make room was drawn since the last <see cref="ShelfPacker.Advance"/>,
/// <see cref="CellFor"/> returns false and the renderer flushes, advances and asks
/// again (design step 5). A glyph larger than a cell is not kept: the renderer
/// draws it from a texture of its own each time.</para>
///
/// <para><b>Subpixel nodes</b> (a frame whose text asks for subpixel edges)
/// are drawn as grayscale coverage, the mean of their three samples: the
/// rect program blends one coverage a pixel (no dual-source blending in GLES
/// 3.0 core). The renderer's, on its thread; released with it.</para>
/// </summary>
internal struct GlAtlas
{
    /// <summary>The page's side, as the design sizes it: 2048 px holds every steady scene's glyphs many times over.</summary>
    public const int PageSide = 2048;

    // The staging area's rows: the largest cell's, at three bytes a pixel.
    public const int StagingStride = ShelfPacker.MaxSide * 3;

    public ShelfPacker? Packer;     // the page's cells; made with the page, null until then
    public Arena Mirror;            // the page's texels on the CPU, PageSide² bytes, rows PageSide apart
    public Arena Staging;           // a miss's raster before it is copied into its cell: made at the first miss
    public uint Texture;            // the page on the GPU: R8, made with the page
    public int DirtyX0, DirtyY0, DirtyX1, DirtyY1;   // the mirror's texels not yet uploaded; empty when X1 <= X0
    public GlAtlasEntry[] Entries;  // by GlyphNode.Id of Of's nodes: grown by doubling, never shrunk; null until the first glyph
    public Fonts? Of;               // whose glyph nodes the entries are of

    // Counted for the tests and the benchmark: glyphs rasterised, entries named
    // by a draw-list entry whose node has since been freed, cells taken from a
    // node, flushes made to free cells, uploads.
    public long Misses, Stale, Evictions, FullFlushes, Uploads;

    /// <summary>The atlas is for <paramref name="fonts"/>' glyph nodes from now on: when it held another Fonts' cells, they are dropped first.</summary>
    public static void BindTo(ref GlAtlas atlas, in GlFunctions gl, Fonts fonts)
    {
        if (atlas.Of == fonts) return;
        Drop(ref atlas, gl);
        atlas.Of = fonts;
    }

    /// <summary>The entry of the glyph node whose id is <paramref name="node"/>: the zero entry, which matches no live node, until one is derived.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ref GlAtlasEntry EntryOf(ref GlAtlas atlas, int node)
    {
        if (atlas.Entries is null || node >= atlas.Entries.Length)
            Array.Resize(ref atlas.Entries, Math.Max(node + 1, (atlas.Entries?.Length ?? 512) * 2));
        return ref atlas.Entries[node];
    }

    /// <summary>
    /// Rasterises <paramref name="glyph"/>, whose node is live, into the staging
    /// area, and makes <paramref name="entry"/> the node's at its generation
    /// with its box: what it holds until a cell is found for it
    /// (<see cref="CellFor"/>). The old cell, if any, is freed. Returns whether
    /// the raster is to be kept in a cell: a glyph that has pixels and fits one.
    /// </summary>
    public static bool Derive(ref GlAtlas atlas, in GlFunctions gl, Fonts fonts, GlyphRef glyph, ref GlAtlasEntry entry)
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
        entry = new GlAtlasEntry { Gen = glyph.Gen, Box = box };
        // Nothing to keep, or larger than any cell.
        if (box.Format == GlyphFormat.Empty || !rasterised || box.Width > ShelfPacker.MaxSide || box.Height > ShelfPacker.MaxSide) return false;
        if (atlas.Texture == 0) Make(ref atlas, gl);
        return true;
    }

    /// <summary>
    /// A cell for <paramref name="node"/>'s entry, holding the raster
    /// <see cref="Derive"/> left in the staging area, copied into the mirror;
    /// false when every cell that could make room was drawn since the last
    /// advance, and nothing was changed: the renderer flushes, advances the
    /// packer and asks again, which then finds one.
    /// </summary>
    public static bool CellFor(ref GlAtlas atlas, int node, ref GlAtlasEntry entry)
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
        int w = box.Width;
        for (int y = 0; y < box.Height; y++)
        {
            var to = mirror.Slice((at.Y + y) * PageSide + at.X, w);
            var from = staging.Slice(y * StagingStride);
            if (box.Format == GlyphFormat.Subpixel)
                for (int x = 0; x < w; x++) to[x] = (byte)((from[3 * x] + from[3 * x + 1] + from[3 * x + 2] + 1) / 3);
            else from[..w].CopyTo(to);
        }
        if (atlas.DirtyX1 <= atlas.DirtyX0)
            (atlas.DirtyX0, atlas.DirtyY0, atlas.DirtyX1, atlas.DirtyY1) = (at.X, at.Y, at.X + w, at.Y + box.Height);
        else
        {
            atlas.DirtyX0 = Math.Min(atlas.DirtyX0, at.X);
            atlas.DirtyY0 = Math.Min(atlas.DirtyY0, at.Y);
            atlas.DirtyX1 = Math.Max(atlas.DirtyX1, at.X + w);
            atlas.DirtyY1 = Math.Max(atlas.DirtyY1, at.Y + box.Height);
        }
        (entry.Cell, entry.X, entry.Y) = (cell, (ushort)at.X, (ushort)at.Y);
        return true;
    }

    /// <summary>Uploads the mirror's dirty rect into the page's texture: before a flush's draws. Nothing when nothing changed.</summary>
    public static unsafe void Upload(ref GlAtlas atlas, in GlFunctions gl)
    {
        if (atlas.DirtyX1 <= atlas.DirtyX0 || atlas.Texture == 0) return;
        var mirror = atlas.Mirror.Span(atlas.Mirror.BytesSince(0));
        gl.glBindTexture(GL_TEXTURE_2D, atlas.Texture);
        gl.glPixelStorei(GL_UNPACK_ALIGNMENT, 1);
        gl.glPixelStorei(GL_UNPACK_ROW_LENGTH, PageSide);
        fixed (byte* p = &mirror[atlas.DirtyY0 * PageSide + atlas.DirtyX0])
            gl.glTexSubImage2D(GL_TEXTURE_2D, 0, atlas.DirtyX0, atlas.DirtyY0, atlas.DirtyX1 - atlas.DirtyX0, atlas.DirtyY1 - atlas.DirtyY0, GL_RED, GL_UNSIGNED_BYTE, p);
        gl.glPixelStorei(GL_UNPACK_ROW_LENGTH, 0);
        gl.glPixelStorei(GL_UNPACK_ALIGNMENT, 4);
        atlas.DirtyX0 = atlas.DirtyX1 = 0;
        atlas.Uploads++;
    }

    // The page, at the first glyph that has pixels: its packer, its mirror and its texture.
    private static unsafe void Make(ref GlAtlas atlas, in GlFunctions gl)
    {
        atlas.Packer = ShelfPacker.Create(PageSide, PageSide);
        atlas.Mirror = Arena.Create((nuint)(PageSide * PageSide));
        atlas.Mirror.Push<byte>(PageSide * PageSide);
        uint texture;
        gl.glGenTextures(1, &texture);
        gl.glBindTexture(GL_TEXTURE_2D, texture);
        gl.glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, (int)GL_NEAREST);
        gl.glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MAG_FILTER, (int)GL_NEAREST);
        gl.glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_S, (int)GL_CLAMP_TO_EDGE);
        gl.glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_T, (int)GL_CLAMP_TO_EDGE);
        gl.glTexImage2D(GL_TEXTURE_2D, 0, (int)GL_R8, PageSide, PageSide, 0, GL_RED, GL_UNSIGNED_BYTE, null);
        atlas.Texture = texture;
    }

    /// <summary>
    /// Drops the page and every entry: the next glyph of each node misses and
    /// is rasterised again, into a page made again. Changes nothing but speed.
    /// </summary>
    public static unsafe void Drop(ref GlAtlas atlas, in GlFunctions gl)
    {
        uint texture = atlas.Texture;
        if (texture != 0) gl.glDeleteTextures(1, &texture);
        atlas.Texture = 0;
        atlas.Packer?.Release();
        atlas.Packer = null;
        atlas.Mirror.Release();
        atlas.Mirror = default;
        atlas.DirtyX0 = atlas.DirtyX1 = 0;
        if (atlas.Entries is not null) Array.Clear(atlas.Entries);
    }

    /// <summary>Frees the page, its texture and the staging area: the renderer is done with them.</summary>
    public static void Dispose(ref GlAtlas atlas, in GlFunctions gl)
    {
        Drop(ref atlas, gl);
        atlas.Staging.Release();
        atlas.Staging = default;
        atlas.Of = null;
    }
}

/// <summary>
/// A glyph node's entry (<see cref="GlAtlas.Entries"/>[node id]): what was
/// made from the node at generation <see cref="Gen"/>, its box, and the cell
/// holding its raster with where that is on the page. No cell (null) when it has
/// none: an empty glyph, one larger than a cell, or one whose cell was
/// evicted. <see cref="Touched"/> is the frame that last touched its cell, so
/// a frame touches it once. The zero entry matches no live node, whose
/// generation is never 0.
/// </summary>
internal struct GlAtlasEntry
{
    public uint Gen;
    public ShelfCell? Cell;
    public ushort X, Y;         // the cell's top-left on the page
    public GlyphBox Box;
    public ulong Touched;
}

using System.Runtime.InteropServices;
using Bibui.Stdlib;
using Bibui.Text.FreeType.Native;

namespace Bibui.Text.FreeType;

/// <summary>
/// bibui's text on the system FreeType and HarfBuzz: fonts, strikes (a font at a
/// size) with their advances, metrics and shaping, and glyph nodes (a glyph as
/// it is drawn, TextEngine.Glyphs.cs) with their boxes and rasters. Measuring a
/// text is the text layer's (<see cref="TextLayer"/>); this is what it measures
/// with. Drawing it is a renderer's: Skia from the font's bytes, the managed
/// rasterizer from the rasters glyph nodes are written into its own atlas.
///
/// <para><b>Measuring and drawing.</b> Measuring reproduces SkiaSharp 2.88.8's
/// text exactly: widths are bit-identical to <c>SKPaint.MeasureText</c> with
/// bibui's text paint and metrics equal <c>GetFontMetrics</c>, from linear
/// advances (<see cref="FontStrike"/>). Drawing follows the text policy of
/// #144 (TextEngine.Glyphs.cs): no horizontal hinting, so the rasters are
/// placed at the pens those advances give; light hinting below a device scale
/// of 2; stems darkened at small sizes, for renderers that blend in linear
/// light. The Skia renderer renders its own glyphs and keeps Skia's.</para>
///
/// <para><b>Threads.</b> An engine, and every <see cref="Font"/>, <see cref="FontStrike"/>
/// and scratch buffer it owns, is confined to one thread at a time: FreeType faces
/// and HarfBuzz buffers are not safe to use concurrently. Use one engine per
/// rendering thread. What may be shared:</para>
/// <list type="bullet">
/// <item><see cref="FontData"/>: immutable, across threads and engines.</item>
/// <item><see cref="GlyphRun"/>: a mutable buffer the caller owns; one per thread.</item>
/// </list>
/// <para>Each engine has its own FT_Library, so several engines on several threads
/// are independent.</para>
/// </summary>
public sealed partial class TextEngine : IDisposable
{
    private IntPtr _ftLibrary;
    private readonly Dictionary<FontData, Font> _fonts = new(ReferenceEqualityComparer.Instance);
    private Font? _defaultItalic, _defaultSemiBoldItalic;
    private readonly Dictionary<ulong, List<FontData>> _loadedBytes = new();
    private bool _disposed;

    internal IntPtr HbBuffer { get; }
    internal GlyphRun ScratchRun { get; } = new();

    /// <summary>"freetype 2.14.3, harfbuzz 14.4.0": the versions this process loaded.</summary>
    public string NativeVersions { get; }

    /// <summary>The built-in face for weights below 600: embedded Inter Regular.</summary>
    public Font DefaultRegular { get; }

    /// <summary>The built-in face for weights 600 and up: embedded Inter SemiBold.</summary>
    public Font DefaultSemiBold { get; }

    /// <summary>The built-in italic for weights below 600: embedded Inter Italic, opened the first time it is asked for.</summary>
    public Font DefaultItalic => _defaultItalic ??= Open(FontData.InterItalic, "", 400);

    /// <summary>The built-in italic for weights 600 and up: embedded Inter SemiBold Italic, opened the first time it is asked for.</summary>
    public Font DefaultSemiBoldItalic => _defaultSemiBoldItalic ??= Open(FontData.InterSemiBoldItalic, "", 600);

    public unsafe TextEngine()
    {
        FT.Check(FT.FT_Init_FreeType(out _ftLibrary), "FT_Init_FreeType");
        FT.FT_Library_Version(_ftLibrary, out int maj, out int min, out int pat);
        NativeVersions = $"freetype {maj}.{min}.{pat}, harfbuzz {Marshal.PtrToStringUTF8(HB.hb_version_string())}";
        HbBuffer = HB.hb_buffer_create();
        DefaultRegular = Open(FontData.InterRegular, "", 400);
        DefaultSemiBold = Open(FontData.InterSemiBold, "", 600);
    }

    // ── Fonts ────────────────────────────────────────────────────────────────

    /// <summary>
    /// The font for <paramref name="data"/>, opened once per engine: the same
    /// <see cref="FontData"/> always gives the same <see cref="Font"/> instance, so
    /// fonts can be compared by reference (bibui splits text into runs that way).
    /// </summary>
    public Font Load(FontData data) => Open(data, "", 400);

    /// <summary>
    /// The font for a font file's bytes, opened once per engine: identical bytes
    /// give the same <see cref="Font"/> instance, so a caller that is handed bytes
    /// every time (bibui's FontRegistry) still gets one face per file. Null when
    /// FreeType cannot parse them.
    /// </summary>
    public Font? Load(ReadOnlySpan<byte> fontFile)
    {
        if (fontFile.IsEmpty) return null;
        ulong key = (ulong)fontFile.Length << 32 ^ (ulong)(uint)HashFromBytes(fontFile);
        if (_loadedBytes.TryGetValue(key, out var candidates))
            foreach (var d in candidates)
                if (Same(d, fontFile)) return _fonts[d];
        FontData data = new(fontFile);
        Font font;
        try { font = Load(data); }
        catch (InvalidOperationException) { return null; }
        (candidates ??= _loadedBytes[key] = []).Add(data);
        return font;
    }

    /// <summary>The built-in Inter at <paramref name="weight"/>, upright or <paramref name="italic"/>.</summary>
    internal Font BuiltIn(int weight, bool italic) => italic
        ? weight >= 600 ? DefaultSemiBoldItalic : DefaultItalic
        : weight >= 600 ? DefaultSemiBold : DefaultRegular;

    private Font Open(FontData data, string family, int weight)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_fonts.TryGetValue(data, out var font)) return font;
        font = new Font(this, data, family, weight) { Index = FontCount++ };
        _fonts[data] = font;
        return font;
    }

    // Faces are closed together, by FT_Done_FreeType in Dispose.
    internal unsafe IntPtr OpenFace(FontData data)
    {
        FT.Check(FT.FT_New_Memory_Face(_ftLibrary, data.Pointer, data.Length, 0, out IntPtr face), "FT_New_Memory_Face");
        return face;
    }

    // ── Strikes ──────────────────────────────────────────────────────────────
    //
    // A strike is a node (StrikeNode), a sealed class the engine refers to
    // and hands out by reference in handles. It is found by its font and size
    // on StrikeHeads' chains, lives on the LRU while used, and goes on the free
    // list, its generation counted up, once nobody asked for it in
    // KeepStrikeFrames frames (EndFrame), with the glyph nodes it holds. A new strike takes a freed
    // node, or else a new one: the only allocation, so once the free list
    // covers the working set, strikes come and go allocating nothing. The
    // engine counts frames only when its Fonts ends one; an engine used on its
    // own keeps every strike.

    // How many of its engine's frames a strike is kept unused before it is freed (#144).
    internal const ulong KeepStrikeFrames = 600;

    // How many chains find the live strikes: a power of two near the most a
    // churning size keeps live (KeepStrikeFrames + 1), so chains stay short.
    internal const int StrikeSlots = 1024;

    // A strike's own arena holds an advance per glyph id (a font has at most
    // 65,536), the direct table and the glyph slots, with room for their
    // alignment: exactly that, so a strike costs its font's size and 24 KiB.
    internal const int MaxGlyphs = 65536;
    internal static nuint StrikeArenaBytes(int glyphs)
        => (nuint)(glyphs * sizeof(float) + 256 * System.Runtime.CompilerServices.Unsafe.SizeOf<DirectGlyph>()
                   + GlyphSlotCount * System.Runtime.CompilerServices.Unsafe.SizeOf<GlyphSlot>() + 128);

    internal readonly StrikeNode?[] StrikeHeads = new StrikeNode?[StrikeSlots];   // the live strikes' chains, by StrikeKey
    internal int StrikeLive;                       // strikes on the chains
    internal int StrikeNodeCount;                  // nodes made, live or free: what a churn test bounds
    internal StrikeNode?[] StrikeById = new StrikeNode?[64];   // every node made, by Id ([0] none): grown by doubling, never shrunk
    internal StrikeNode? StrikeFirst, StrikeLast;  // the live strikes, least recently used first
    internal StrikeNode? StrikeFree;               // freed nodes: their generation counted up, their arena kept
    internal ulong Frame;                          // the engine's frame: counted up by EndFrame
    internal int FontCount;                        // fonts opened: the next Font.Index

    /// <summary>
    /// <paramref name="font"/> at <paramref name="sizePx"/> physical px per em:
    /// the strike the engine keeps for them, made when there is none. Kept while
    /// it is asked for; see <see cref="FontStrike"/> for a handle kept longer.
    /// </summary>
    public FontStrike Strike(Font font, float sizePx)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (font.Engine != this) throw new ArgumentException("The font belongs to another engine.", nameof(font));
        if (!(sizePx > 0f) || float.IsInfinity(sizePx))
            throw new ArgumentOutOfRangeException(nameof(sizePx), sizePx, "Size must be positive and finite.");
        return new FontStrike(StrikeFromKey(font, sizePx));
    }

    // The live strike for (font, size), used this frame: found on its chain, or made.
    private StrikeNode StrikeFromKey(Font font, float sizePx)
    {
        ulong key = StrikeKey(font, sizePx);
        StrikeNode? node = Hash.Find<StrikeNode>(StrikeHeads, key);
        if (node is null) return StrikeMake(font, sizePx, key);
        StrikeTouch(this, node);
        return node;
    }

    // A strike's key: its font's index and its size's bits.
    internal static ulong StrikeKey(Font font, float sizePx) => (ulong)(uint)font.Index << 32 | (uint)BitConverter.SingleToInt32Bits(sizePx);

    /// <summary>
    /// The node <paramref name="strike"/> names, used this frame: its own while
    /// its generation is the node's, else the strike made again.
    /// </summary>
    internal StrikeNode StrikeNodeFrom(in FontStrike strike)
    {
        StrikeNode? node = strike.Node;
        if (node is not null && node.Gen == strike.Gen)
        {
            StrikeTouch(this, node);
            return node;
        }
        ObjectDisposedException.ThrowIf(_disposed, this);
        return StrikeFromKey(strike.Font, strike.Size);
    }

    // Marks a live node used this frame: the back of the LRU, once a frame.
    internal static void StrikeTouch(TextEngine e, StrikeNode node)
    {
        if (node.LastFrame == e.Frame) return;   // already at the back this frame
        node.LastFrame = e.Frame;
        Dll.Remove(ref e.StrikeFirst, ref e.StrikeLast, node);
        Dll.PushBack(ref e.StrikeFirst, ref e.StrikeLast, node);
    }

    // A new strike for (font, size) under key: a freed node, or else a new
    // one, made with its FreeType size, metrics and HarfBuzz font, put on its
    // chain and at the back of the LRU.
    private StrikeNode StrikeMake(Font font, float sizePx, ulong key)
    {
        // ---- The node: a freed one keeps its generation and its arena ----

        StrikeNode? n = Sll.Pop(ref StrikeFree);
        if (n is null)
        {
            n = new StrikeNode { Id = ++StrikeNodeCount };
            if (n.Id >= StrikeById.Length) Array.Resize(ref StrikeById, StrikeById.Length * 2);
            StrikeById[n.Id] = n;
        }
        int glyphs = Math.Min(font.GlyphCount, MaxGlyphs);
        if (n.Arena.Capacity < StrikeArenaBytes(glyphs))
        {
            // A new node, or one freed by a font with fewer glyphs: its arena is too small for this one.
            n.Arena.Release();
            n.Arena = Arena.Create(StrikeArenaBytes(glyphs));
        }
        n.Arena.PopTo(0);
        n.Key = key;
        n.LastFrame = Frame;
        n.Font = font;
        n.Size = sizePx;
        n.BitmapScale = 1f;
        n.Advances = n.Arena.PushSlice<float>(glyphs);
        n.Direct = n.Arena.PushSlice<DirectGlyph>(256);
        n.GlyphSlots = n.Arena.PushSlice<GlyphSlot>(GlyphSlotCount);
        n.Arena.Span(n.Advances).Fill(float.NaN);

        // ---- Its FreeType size, active on the font's face ----

        FT.Check(FT.FT_New_Size(font.FtFace, out n.FtSize), "FT_New_Size");
        StrikeActivate(n);
        // SkScalarToFDot6 truncates: (FT_F26Dot6)(size * 64). Rounding instead puts a
        // size off the 1/64 grid (14 px at scale 1.1) one step up, and every advance
        // with it (1.8 px over a paragraph). Metrics below still use the exact size.
        nint size26 = (nint)(sizePx * 64f);
        if (font.IsScalable)
            FT.Check(FT.FT_Set_Char_Size(font.FtFace, size26, size26, 72, 72), "FT_Set_Char_Size");
        else
        {
            // A face with no outlines (CBDT colour emoji) has only the sizes its
            // bitmaps were drawn at, and FreeType refuses any other. The strike
            // takes the smallest at least this size (shrinking keeps it sharp),
            // else the largest, and its glyphs are scaled from it.
            var fixedSizes = font.FixedSizes;
            if (fixedSizes.Length == 0) throw new InvalidOperationException($"{font}: no outlines and no bitmap sizes.");
            int pick = 0;
            for (int i = 1; i < fixedSizes.Length; i++)
            {
                float best = fixedSizes[pick], ppem = fixedSizes[i];
                if (best < sizePx ? ppem > best : ppem >= sizePx && ppem < best) pick = i;
            }
            FT.Check(FT.FT_Select_Size(font.FtFace, pick), "FT_Select_Size");
            n.BitmapScale = sizePx / fixedSizes[pick];
        }

        // ---- Its metrics ----

        if (font.IsScalable)
        {
            // SkScalerContext_FreeType::generateFontMetrics, scalable branch: design
            // units over the em, then times the size, in that order.
            float upem = font.UnitsPerEm;
            float ascent = -(float)font.Ascender / upem;
            float descent = -(float)font.Descender / upem;
            float leading = (float)(font.LineHeight + (font.Descender - font.Ascender)) / upem;
            n.Metrics = new FontMetrics(ascent * sizePx, descent * sizePx, leading * sizePx);
        }
        else
        {
            // A bitmap-only face has no units per em (FreeType leaves it, and the
            // face's ascender and descender, 0): its metrics are the picked
            // size's, 26.6 px, scaled to this size, as Skia's bitmap branch takes them.
            float k = n.BitmapScale / 64f;
            float ascender = FT.Read<nint>(n.FtSize, FT.Size_Ascender) * k;
            float descender = FT.Read<nint>(n.FtSize, FT.Size_Descender) * k;
            float height = FT.Read<nint>(n.FtSize, FT.Size_Height) * k;
            n.Metrics = new FontMetrics(-ascender, -descender, height - (ascender - descender));
        }

        // ---- Its HarfBuzz font ----

        n.HbFont = HB.hb_font_create(font.HbFace);
        // The same truncated 26.6 size FreeType has, in 16.16, so shaped advances agree with linear ones.
        int scale = (int)size26 * 1024;
        HB.hb_font_set_scale(n.HbFont, scale, scale);

        Hash.Insert<StrikeNode>(StrikeHeads, n);
        StrikeLive++;
        Dll.PushBack(ref StrikeFirst, ref StrikeLast, n);
        return n;
    }

    // Frees a live strike: its glyph nodes are freed, its FreeType size and
    // HarfBuzz font are done, it leaves its chain and the LRU, and goes on the
    // free list with its generation counted up and its arena kept.
    private static void StrikeFreeNode(TextEngine e, StrikeNode n)
    {
        GlyphsOfStrikeFree(e, n);
        // FreeType makes another size active when the active one is done: the
        // font's record of it must not match a later FT_Size at the same address.
        if (n.Font.ActiveSize == n.FtSize) n.Font.ActiveSize = 0;
        HB.hb_font_destroy(n.HbFont);
        FT.FT_Done_Size(n.FtSize);
        (n.FtSize, n.HbFont) = (0, 0);
        Hash.Remove<StrikeNode>(e.StrikeHeads, n);
        e.StrikeLive--;
        Dll.Remove(ref e.StrikeFirst, ref e.StrikeLast, n);
        n.Gen++;
        Sll.Push(ref e.StrikeFree, n);
    }

    /// <summary>
    /// The end of the engine's frame, once a frame (<see cref="TextLayer.FontsEndFrame"/>):
    /// the glyph nodes no frame recorded in the last <see cref="KeepGlyphFrames"/>
    /// frames are freed, then the strikes unused in the last
    /// <see cref="KeepStrikeFrames"/>, with the glyph nodes they hold. A node or
    /// strike used this frame is never freed at its end, so nothing the
    /// frame's draw list names goes before it is drawn.
    /// </summary>
    internal static void EndFrame(TextEngine e)
    {
        GlyphsEndFrame(e);
        while (e.StrikeFirst is { } oldest && e.Frame - oldest.LastFrame >= KeepStrikeFrames)
            StrikeFreeNode(e, oldest);
        e.Frame++;
    }

    // Makes a live strike's size the active one on its font's face.
    internal static void StrikeActivate(StrikeNode n)
    {
        var font = n.Font;
        if (font.ActiveSize == n.FtSize) return;
        FT.Check(FT.FT_Activate_Size(n.FtSize), "FT_Activate_Size");
        font.ActiveSize = n.FtSize;
    }

    // Flags for the linear advance: unhinted, so FreeType's fast path (hmtx,
    // scaled, 16.16) gives the same number as linearHoriAdvance after a full
    // hinted load, without running the auto-hinter.
    private const int AdvanceFlags = FT.LOAD_NO_HINTING | FT.LOAD_NO_BITMAP | FT.LOAD_IGNORE_GLOBAL_ADVANCE_WIDTH;

    /// <summary>A live strike's linear advance of <paramref name="glyph"/> in px, loaded the first time it is asked; 0 for a glyph the font has not.</summary>
    internal static float StrikeAdvance(StrikeNode n, uint glyph)
    {
        var advances = n.Arena.Span(n.Advances);
        if (glyph >= (uint)advances.Length) return 0f;
        float a = advances[(int)glyph];
        if (!float.IsNaN(a)) return a;
        a = 0f;
        StrikeActivate(n);
        n.Font.Engine.LoadedGlyph = null;   // FT_Get_Advance may load the glyph into the slot
        if (FT.FT_Get_Advance(n.Font.FtFace, glyph, AdvanceFlags, out nint adv) == 0)
            a = adv / 65536f;
        advances[(int)glyph] = a;
        return a;
    }

    /// <summary>
    /// The char at <paramref name="i"/> the hot loops did not take, in a live
    /// strike: below 256, its direct entry filled; above, its code point (a
    /// surrogate pair is one) looked up the slow way. An unpaired surrogate is
    /// taken as itself, which no font maps, so it draws as .notdef. Its glyph,
    /// its advance, and where the next char starts.
    /// </summary>
    internal static (ushort Glyph, float Advance, int Next) StrikeNext(StrikeNode n, ReadOnlySpan<char> text, int i)
    {
        var font = n.Font;
        char c = text[i];
        if (c < 256)
        {
            uint g = font.GlyphIndex(c);
            var entry = new DirectGlyph { Glyph = (ushort)g, Filled = true, Advance = StrikeAdvance(n, g) };
            n.Arena.Span(n.Direct)[c] = entry;
            return (entry.Glyph, entry.Advance, i + 1);
        }
        int cp = c, next = i + 1;
        if (char.IsHighSurrogate(c) && next < text.Length && char.IsLowSurrogate(text[next]))
            cp = char.ConvertToUtf32(c, text[next++]);
        uint glyph = font.GlyphIndex(cp);
        return ((ushort)glyph, StrikeAdvance(n, glyph), next);
    }

    /// <summary>Shapes <paramref name="text"/> in a live strike into <paramref name="into"/>, which the caller has cleared (<see cref="FontStrike.Shape"/>).</summary>
    internal static unsafe void StrikeShape(TextEngine e, StrikeNode n, ReadOnlySpan<char> text, GlyphRun into)
    {
        if (text.IsEmpty) return;
        IntPtr buffer = e.HbBuffer;
        HB.hb_buffer_clear_contents(buffer);
        fixed (char* p = text)
            HB.hb_buffer_add_utf16(buffer, p, text.Length, 0, text.Length);
        HB.hb_buffer_guess_segment_properties(buffer);

        HB.hb_shape(n.HbFont, buffer, null, 0);

        HB.GlyphInfo* infos = HB.hb_buffer_get_glyph_infos(buffer, out uint count);
        HB.GlyphPosition* pos = HB.hb_buffer_get_glyph_positions(buffer, out _);
        into.Reserve((int)count);
        for (int k = 0; k < count; k++)
        {
            into.Add(infos[k].Codepoint,
                pos[k].XAdvance / 65536f,
                pos[k].XOffset / 65536f,
                -pos[k].YOffset / 65536f);      // HarfBuzz y is up; ours is down
        }
    }

    // ── Lifetime ─────────────────────────────────────────────────────────────

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        // Every node's arena, live or free; the HarfBuzz fonts of the live ones.
        // Their FreeType sizes go with the library, below. Each node's
        // generation is counted up, so a handle or style kept past this is
        // stale and asks the engine again, which throws, rather than reading
        // released memory.
        foreach (StrikeNode n in Sll.Each(StrikeFirst))
        {
            HB.hb_font_destroy(n.HbFont);
            (n.FtSize, n.HbFont) = (0, 0);
            n.Arena.Release();
            n.Gen++;
        }
        foreach (StrikeNode n in Sll.Each(StrikeFree)) n.Arena.Release();
        GlyphsRelease(this);
        StrikeById = [];
        (StrikeFirst, StrikeLast, StrikeFree) = (null, null, null);
        Array.Clear(StrikeHeads);
        StrikeLive = 0;
        foreach (var f in _fonts.Values) f.Destroy();
        _fonts.Clear();
        HB.hb_buffer_destroy(HbBuffer);
        FT.FT_Done_FreeType(_ftLibrary);   // closes every face the engine opened
        _ftLibrary = 0;
    }

    private static int HashFromBytes(ReadOnlySpan<byte> data)
    {
        // Content hash for interning: length plus a sample, cheap even for a large font.
        var h = new HashCode();
        h.AddBytes(data.Length <= 4096 ? data : data[..2048]);
        if (data.Length > 4096) h.AddBytes(data[^2048..]);
        return h.ToHashCode();
    }

    private static unsafe bool Same(FontData d, ReadOnlySpan<byte> bytes)
        => d.Length == bytes.Length && new ReadOnlySpan<byte>(d.Pointer, d.Length).SequenceEqual(bytes);
}

using Bibui.Stdlib;
using Bibui.Text;
using Bibui.Text.FreeType;

/// <summary>
/// The text layer's strikes as nodes (#144, section 7): made when first asked
/// for, kept while used, freed after TextEngine.KeepStrikeFrames frames unused
/// and made again with a new generation, on the same node; and the intrusive
/// hash chains (stdlib's Hash) cluster shapes, wraps and strikes are found by.
/// </summary>
static class StrikeTests
{
    static readonly string Fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", "NotoColorEmoji-subset.ttf");

    // A line with fast-path chars and ones measured the slow way (above 255).
    const string Line = "Strikes, made again: ŵ ŷ Ω";

    public static void Register(Action<string, Action> run)
    {
        run("Strikes: one unused for 600 frames is freed, its generation counted up, and made again with the same numbers", () =>
        {
            using var fonts = new Fonts();
            var engine = fonts.Engine;
            var style = TextLayer.StyleFromFaceSize(fonts, TextLayer.FaceBuiltIn(fonts, 400), 17f);
            float width = TextLayer.WidthFromChars(fonts, Line, style, 1f);
            var first = style.Strike;
            uint glyph = first.Font.GlyphIndex('W');
            float advance = first.Advance(glyph);
            var node = first.Node!;
            Check(engine.StrikeLive == 1 && node.Gen == first.Gen, "one live strike, the style's");

            for (ulong k = 0; k < TextEngine.KeepStrikeFrames; k++) TextLayer.FontsEndFrame(fonts);
            Check(node.Gen == first.Gen, "kept through the frame it was used in and 599 unused ones");
            TextLayer.FontsEndFrame(fonts);
            Check(node.Gen == first.Gen + 1, "freed at the end of its 600th unused frame: its generation counted up");
            Check(engine.StrikeLive == 0 && Hash.Find<StrikeNode>(engine.StrikeHeads, node.Key) is null && engine.StrikeFree == node,
                "off its chain, its node on the free list");
            Check(!TextLayer.GlyphDirect(first, 'S', out _, out _), "a stale handle's fast path takes nothing");

            Check(TextLayer.WidthFromChars(fonts, Line, style, 1f) == width, "measured again in the style: the same width");
            Check(style.Strike.Node == node && style.Strike.Gen == first.Gen + 1, "the style's handle renewed: the freed node, reused, at its new generation");
            Check(style.Strike == first && style.Strike.Metrics == first.Metrics, "naming the same font at the same size, with the same metrics");
            Check(first.Advance(glyph) == advance && style.Strike.Advance(glyph) == advance, "the stale handle and the new one give the same advance");
            Check(TextLayer.GlyphDirect(style.Strike, 'S', out _, out float s) && s > 0f, "the new handle's fast path takes what the walk filled");
        });

        run("Strikes: one used every frame is never freed, nor one only a renderer asks for", () =>
        {
            using var fonts = new Fonts();
            var engine = fonts.Engine;
            var face = TextLayer.FaceBuiltIn(fonts, 400);
            var style = TextLayer.StyleFromFaceSize(fonts, face, 15f);
            TextLayer.WidthFromChars(fonts, Line, style, 1f);
            var measured = style.Strike;
            var drawn = face.Strike(30f);
            for (ulong k = 0; k < 3 * TextEngine.KeepStrikeFrames; k++)
            {
                TextLayer.WidthFromChars(fonts, Line, style, 1f);
                face.Strike(30f).Activate();
                TextLayer.FontsEndFrame(fonts);
            }
            Check(measured.Node!.Gen == measured.Gen && style.Strike.Node == measured.Node && style.Strike.Gen == measured.Gen, "the measured one keeps its node and generation");
            Check(drawn.Node!.Gen == drawn.Gen && face.Strike(30f).Node == drawn.Node && face.Strike(30f).Gen == drawn.Gen, "and so does the drawn one");
        });

        run("Strikes: a new size every frame keeps at most 601 live, on at most 601 nodes", () =>
        {
            // The cold-atlas scene's zoom, run long: before, every size's strike was kept.
            using var fonts = new Fonts();
            var engine = fonts.Engine;
            var face = TextLayer.FaceBuiltIn(fonts, 400);
            int mostLive = 0;
            for (int frame = 0; frame < 2000; frame++)
            {
                var style = TextLayer.StyleFromFaceSize(fonts, face, 9f + frame / 16f);
                TextLayer.WidthFromChars(fonts, Line, style, 1f);
                mostLive = Math.Max(mostLive, engine.StrikeLive);
                TextLayer.FontsEndFrame(fonts);
            }
            int keep = (int)TextEngine.KeepStrikeFrames;
            Check(mostLive == keep + 1, $"the frame's own and the {keep} before it: {mostLive}");
            Check(engine.StrikeLive == keep, $"{keep} after the last frame ended: {engine.StrikeLive}");
            // The frame's own and the keep before it: no node made past those.
            Check(engine.StrikeNodeCount == keep + 1, $"nodes reused: {engine.StrikeNodeCount} made for 2000 sizes");
        });

        run("Strikes: steady frames allocate nothing, nor do strikes freed and made again on their nodes", () =>
        {
            using var fonts = new Fonts();
            var face = TextLayer.FaceBuiltIn(fonts, 400);
            var steady = TextLayer.StyleFromFaceSize(fonts, face, 14f);
            const int sizes = 700;   // more than KeepStrikeFrames: each size is freed before it comes round again
            void Frame(int frame)
            {
                TextLayer.GlyphsBegin(fonts);   // as layout does at a frame's start: the walks' glyphs are the frame's
                TextLayer.WidthFromChars(fonts, Line, steady, 1f);
                TextLayer.LinesFromText(fonts, Line, steady, 1f, 80f, TextWrap.Words);
                var style = TextLayer.StyleFromFaceSize(fonts, face, 9f + frame % sizes / 16f);
                TextLayer.WidthFromChars(fonts, Line, style, 1f);
                TextLayer.LinesFromText(fonts, Line, style, 1f, 80f, TextWrap.Words);
                TextLayer.FontsEndFrame(fonts);
            }
            for (int frame = 0; frame < sizes + 10; frame++) Frame(frame);   // every size's style made
            var renewed = TextLayer.StyleFromFaceSize(fonts, face, 9f);
            uint gen = renewed.Strike.Gen;

            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int frame = sizes + 10; frame < 3 * sizes; frame++) Frame(frame);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Check(renewed.Strike.Gen != gen, "the sizes' strikes were freed and made again");
            Check(allocated == 0, $"{allocated} bytes allocated over {2 * sizes - 10} frames");
        });

        run("Strikes: a handle kept past its engine is stale, and asking it throws rather than reading released memory", () =>
        {
            var fonts = new Fonts();
            var strike = TextLayer.FaceBuiltIn(fonts, 400).Strike(12f);
            fonts.Dispose();
            Check(strike.Node!.Gen != strike.Gen && !TextLayer.GlyphDirect(strike, 'a', out _, out _), "stale once the engine is disposed");
            bool threw = false;
            try { strike.Advance(1); }
            catch (ObjectDisposedException) { threw = true; }
            Check(threw, "asking it throws ObjectDisposedException");
        });

        run("Wraps: a key whose low 64 bits are a kept wrap's is a miss, and the kept wrap's lines stay until it is evicted", () =>
        {
            using var fonts = new Fonts();
            var kept = new WrapKey(new UInt128(1, 42));
            var other = new WrapKey(new UInt128(2, 42));   // the same low 64 bits: the same chain key
            var a = TextLayer.WrapFromKey(fonts, kept, out bool found);
            Check(!found, "the first ask misses");
            a.Lines[0] = new TextLine(0, 3, 4);
            a.Count = 1;
            Check(TextLayer.WrapFromKey(fonts, kept, out found) == a && found, "and the next finds it");

            var b = TextLayer.WrapFromKey(fonts, other, out found);
            Check(!found && b != a, "the other key, under the same 64 bits, misses: a node of its own");
            Check(a.Lines[0] == new TextLine(0, 3, 4) && a.Count == 1, "the kept wrap's lines are untouched this frame");
            Check(Hash.Find<WrapNode>(fonts.WrapHeads, 42) == b && !Hash.Remove<WrapNode>(fonts.WrapHeads, a), "the other's node on the chains under the key, the kept one off them");

            for (ulong k = 0; k <= Fonts.KeepWrapFrames + 1; k++)
            {
                TextLayer.FontsEndFrame(fonts);
                Check(TextLayer.WrapFromKey(fonts, other, out found) == b && found, "the other is asked every frame");
            }
            Check(fonts.WrapFirst == b && fonts.WrapLast == b && fonts.WrapFree == a, "the displaced wrap evicted, to the free list");
            Check(Hash.Find<WrapNode>(fonts.WrapHeads, 42) == b && TextLayer.WrapFromKey(fonts, other, out found) == b && found, "and the key it shared is still the other's");
        });

        run("Cluster shapes: past 1024, the least recently used node is reused, and the chains hold 1024", () =>
        {
            using var fonts = new Fonts();
            fonts.UseClusterFont(FontData.FromFile(Fixture));
            var face = TextLayer.FaceBuiltIn(fonts, 400);
            float Width(float size) => TextLayer.WidthFromChars(fonts, "a👍🏽b", TextLayer.StyleFromFaceSize(fonts, face, size), 1f);
            float first = Width(10f);
            // A cluster's key is its chars and the cluster style's size: one per size.
            for (int k = 1; k <= Fonts.ClusterCapacity + 100; k++) Width(10f + k / 16f);
            int onChains = 0;
            foreach (var head in fonts.ClusterHeads)
                for (var shape = head; shape is not null; shape = shape.HashNext) onChains++;
            Check(fonts.ClusterCount == Fonts.ClusterCapacity && onChains == Fonts.ClusterCapacity,
                $"no more nodes made, each on its chain: {fonts.ClusterCount} nodes, {onChains} on the chains");
            Check(Width(10f) == first, "the first size's shape, recycled, is shaped again to the same width");
        });
    }

    static void Check(bool value, string message)
    {
        if (!value) throw new Exception(message);
    }
}

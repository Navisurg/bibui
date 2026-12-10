// The managed renderer is named here on purpose: the managed renderer's atlas is tested while the renderer exists; it is obsolete (#164).
#pragma warning disable CS0618
using System.Numerics;
using Bibui.Core;
using Bibui.Core.Draw;
using Size = Bibui.Core.Size;
using Bibui.Core.Runtime;
using Bibui.Raster.Managed.Backend;
using Bibui.Text;
using Bibui.Text.FreeType;
using Surface = Bibui.Raster.Managed.Surface;

/// <summary>
/// Glyphs, not runs (#144, sections 7 and 13): the text layer's glyph nodes
/// (made when first recorded, with their box and no pixels, freed after
/// TextEngine.KeepGlyphFrames frames unrecorded or with their strike, their
/// generation counted up), GlyphRasterInto and its refusals, and the managed
/// renderer's atlas, derived from the nodes and checked by generation.
/// </summary>
static class GlyphTests
{
    public static void Register(Action<string, Action> run)
    {
        run("Glyph nodes: one per strike, glyph, phase and edges, found again, with its box and no pixels", () =>
        {
            using var fonts = new Fonts();
            var strike = TextLayer.FaceBuiltIn(fonts, 400).Strike(17f);
            ushort w = (ushort)strike.Font.GlyphIndex('W'), space = (ushort)strike.Font.GlyphIndex(' ');
            var a = TextLayer.GlyphFromStrike(fonts, strike.Node!, w, 2, TextAntialias.Grayscale, GlyphHinting.Light);
            Check(a.Id > 0 && TextLayer.GlyphFromStrike(fonts, strike.Node!, w, 2, TextAntialias.Grayscale, GlyphHinting.Light) == a, "asked again: the same node, the same generation");
            var other = TextLayer.GlyphFromStrike(fonts, strike.Node!, w, 3, TextAntialias.Grayscale, GlyphHinting.Light);
            var lcd = TextLayer.GlyphFromStrike(fonts, strike.Node!, w, 2, TextAntialias.Subpixel, GlyphHinting.Light);
            Check(other.Id != a.Id && lcd.Id != a.Id && lcd.Id != other.Id, "another phase, or other edges, is another node");

            var box = TextLayer.GlyphBoxOf(fonts, a);
            Check(box.Format == GlyphFormat.Coverage && box.Width > 8 && box.Height > 8 && box.Top > 8, $"a W's box: {box}");
            Check(TextLayer.GlyphBoxOf(fonts, lcd).Format == GlyphFormat.Subpixel, "subpixel edges: three samples a pixel");
            var raster = new byte[box.Width * box.Height];
            Check(TextLayer.GlyphRasterInto(fonts, a, raster, box.Width) && raster.Any(b => b == 255), "rasterised into the caller's memory: solid stems");

            var blank = TextLayer.GlyphFromStrike(fonts, strike.Node!, space, 0, TextAntialias.Grayscale, GlyphHinting.Light);
            Check(TextLayer.GlyphBoxOf(fonts, blank) == new GlyphBox(0, 0, 0, 0, GlyphFormat.Empty), "a space has nothing to draw");
            Check(TextLayer.GlyphRasterInto(fonts, blank, default, 0), "and its raster writes nothing, into no memory");

            var node = TextLayer.GlyphNodeOf(fonts, a);
            Check(node.Id == a.Id && node.Glyph == w && node.Phase == 2 && TextLayer.StrikeOfGlyph(fonts, a) == strike, "the node says what it is");
            Check(TextLayer.FaceOfGlyph(fonts, a) == TextLayer.FaceBuiltIn(fonts, 400), "and the face it is set in");
            Check(TextLayer.GlyphFromStrike(fonts, strike.Node!, 65535, 0, TextAntialias.Grayscale, GlyphHinting.Light) == default, "a glyph id past the font's is the nil ref");
        });

        run("Glyph slots: the rest of a frame's asks for a glyph give the node its first ask gave, whichever glyph shares its slot", () =>
        {
            using var fonts = new Fonts();
            var strike = TextLayer.FaceBuiltIn(fonts, 400).Strike(16f).Node!;
            // The zero slot's own values, in the engine's first frame: .notdef at phase 0, grayscale, light.
            var notdef = TextLayer.GlyphFromStrike(fonts, strike, 0, 0, TextAntialias.Grayscale, GlyphHinting.Light);
            Check(notdef.Id > 0 && TextLayer.GlyphNodeOf(fonts, notdef).Glyph == 0, "glyph 0 in frame 0 is a node: an unfilled slot names nothing");

            ushort g = (ushort)strike.Font.GlyphIndex('e'), shares = (ushort)(g ^ 256);   // the same low 8 bits: the same slot
            Check(shares < strike.Font.GlyphCount, "the font has the glyph sharing its slot");
            var a = TextLayer.GlyphFromStrike(fonts, strike, g, 1, TextAntialias.Grayscale, GlyphHinting.Light);
            var b = TextLayer.GlyphFromStrike(fonts, strike, shares, 1, TextAntialias.Grayscale, GlyphHinting.Light);
            var lcd = TextLayer.GlyphFromStrike(fonts, strike, g, 1, TextAntialias.Subpixel, GlyphHinting.Light);
            var unhinted = TextLayer.GlyphFromStrike(fonts, strike, g, 1, TextAntialias.Grayscale, GlyphHinting.None);
            Check(a.Id != b.Id && TextLayer.GlyphNodeOf(fonts, a).Glyph == g && TextLayer.GlyphNodeOf(fonts, b).Glyph == shares, "two glyphs in one slot: a node each");
            Check(lcd.Id != a.Id && unhinted.Id != a.Id && lcd.Id != unhinted.Id, "other edges or hinting in the slot: a node each");
            for (int k = 0; k < 3; k++)
            {
                Check(TextLayer.GlyphFromStrike(fonts, strike, g, 1, TextAntialias.Grayscale, GlyphHinting.Light) == a
                    && TextLayer.GlyphFromStrike(fonts, strike, shares, 1, TextAntialias.Grayscale, GlyphHinting.Light) == b
                    && TextLayer.GlyphFromStrike(fonts, strike, g, 1, TextAntialias.Subpixel, GlyphHinting.Light) == lcd, $"asked in turn, round {k}: the same nodes");
            }
            TextLayer.FontsEndFrame(fonts);
            Check(TextLayer.GlyphFromStrike(fonts, strike, g, 1, TextAntialias.Grayscale, GlyphHinting.Light) == a, "the next frame: the same node, from its chain");
        });

        run("Glyph nodes: one unrecorded for 600 frames is freed, its generation counted up; made again, it has the same box", () =>
        {
            using var fonts = new Fonts();
            var face = TextLayer.FaceBuiltIn(fonts, 400);
            ushort g = (ushort)face.FreeType.GlyphIndex('g');
            var first = TextLayer.GlyphFromStrike(fonts, face.Strike(15f).Node!, g, 1, TextAntialias.Grayscale, GlyphHinting.Light);
            var box = TextLayer.GlyphBoxOf(fonts, first);
            for (ulong k = 0; k < TextEngine.KeepGlyphFrames; k++) TextLayer.FontsEndFrame(fonts);
            Check(TextLayer.GlyphBoxOf(fonts, first) == box, "kept through the frame it was recorded in and 599 unrecorded ones");
            TextLayer.FontsEndFrame(fonts);
            Check(fonts.Engine.GlyphById[first.Id]!.Gen == first.Gen + 1 && TextLayer.GlyphNodeOf(fonts, first).Gen == 0, "freed at the end of its 600th: its generation counted up");
            Check(TextLayer.GlyphBoxOf(fonts, first) == default && !TextLayer.GlyphRasterInto(fonts, first, new byte[4096], 64),
                "its old ref names nothing: no box, no raster");
            Check(fonts.Engine.GlyphFirst is null && fonts.Engine.GlyphFree?.Id == first.Id && fonts.Engine.GlyphLive == 0, "off the LRU and its chain, on the free list");

            var again = TextLayer.GlyphFromStrike(fonts, face.Strike(15f).Node!, g, 1, TextAntialias.Grayscale, GlyphHinting.Light);
            Check(again == new GlyphRef(first.Id, first.Gen + 1), "recorded again: the freed node, at its new generation");
            Check(TextLayer.GlyphBoxOf(fonts, again) == box, "with the same box");
        });

        run("Glyph nodes: one recorded every frame is never freed", () =>
        {
            using var fonts = new Fonts();
            var face = TextLayer.FaceBuiltIn(fonts, 600);
            ushort g = (ushort)face.FreeType.GlyphIndex('k');
            var first = TextLayer.GlyphFromStrike(fonts, face.Strike(21f).Node!, g, 0, TextAntialias.Grayscale, GlyphHinting.Light);
            for (int k = 0; k < 3 * (int)TextEngine.KeepGlyphFrames; k++)
            {
                Check(TextLayer.GlyphFromStrike(fonts, face.Strike(21f).Node!, g, 0, TextAntialias.Grayscale, GlyphHinting.Light) == first, $"frame {k}: the same node and generation");
                TextLayer.FontsEndFrame(fonts);
            }
        });

        run("Glyph nodes: a strike freed frees the nodes it holds, and they are reused", () =>
        {
            // More nodes than a frame frees by age: the strike, freed in the same
            // frame, frees the rest.
            using var fonts = new Fonts();
            var face = TextLayer.FaceBuiltIn(fonts, 400);
            var strike = face.Strike(13f).Node!;
            var refs = new List<GlyphRef>();
            for (int g = 0; g < 1300; g++)
                for (int phase = 0; phase < 4; phase++)
                    refs.Add(TextLayer.GlyphFromStrike(fonts, strike, (ushort)g, phase, TextAntialias.Grayscale, GlyphHinting.Light));
            Check(refs.Count > TextEngine.GlyphsFreedPerFrame, $"{refs.Count} nodes, more than {TextEngine.GlyphsFreedPerFrame} a frame frees");
            for (ulong k = 0; k <= TextEngine.KeepGlyphFrames; k++) TextLayer.FontsEndFrame(fonts);
            Check(refs.All(r => TextLayer.GlyphBoxOf(fonts, r) == default), "every node freed");
            Check(fonts.Engine.GlyphFirst is null && fonts.Engine.GlyphLive == 0 && fonts.Engine.StrikeLive == 0, "no node on the LRU or a chain, no strike live");

            int nodes = fonts.Engine.GlyphNodeCount;
            strike = face.Strike(13f).Node!;
            for (int g = 0; g < 1300; g++)
                for (int phase = 0; phase < 4; phase++)
                    TextLayer.GlyphFromStrike(fonts, strike, (ushort)g, phase, TextAntialias.Grayscale, GlyphHinting.Light);
            Check(fonts.Engine.GlyphNodeCount == nodes && fonts.Engine.GlyphLive == refs.Count, "made again on the freed nodes: none new");
        });

        run("GlyphRasterInto: a stale ref, the nil ref, a short stride or a span one byte short write nothing and return false", () =>
        {
            using var fonts = new Fonts();
            var face = TextLayer.FaceBuiltIn(fonts, 400);
            var glyph = TextLayer.GlyphFromStrike(fonts, face.Strike(16f).Node!, (ushort)face.FreeType.GlyphIndex('Q'), 0, TextAntialias.Subpixel, GlyphHinting.Light);
            var box = TextLayer.GlyphBoxOf(fonts, glyph);
            int row = box.Width * 3, stride = row + 7, exact = (box.Height - 1) * stride + row;
            var memory = new byte[exact + 16];
            void Refused(GlyphRef r, int length, int s, string what)
            {
                memory.AsSpan().Fill(0xAB);
                Check(!TextLayer.GlyphRasterInto(fonts, r, memory.AsSpan(0, length), s), $"{what}: refused");
                Check(memory.All(b => b == 0xAB), $"{what}: nothing written");
            }
            Refused(default, exact, stride, "the nil ref");
            Refused(new GlyphRef(glyph.Id, glyph.Gen + 1), exact, stride, "a generation the node has not reached");
            Refused(glyph, exact, row - 1, "a stride a byte short of a row");
            Refused(glyph, exact - 1, stride, "a span one byte short");
            Refused(new GlyphRef(1 << 30, 0), exact, stride, "an id no node has");
            Check(TextLayer.GlyphNodeOf(fonts, default).Gen == 0 && TextLayer.GlyphNodeOf(fonts, new GlyphRef(glyph.Id, glyph.Gen + 1)).Gen == 0,
                "a ref naming no live node finds the nil node, generation 0");
            Check(TextLayer.GlyphRasterInto(fonts, glyph, memory.AsSpan(0, exact), stride), "the span that fits: written");

            for (ulong k = 0; k <= TextEngine.KeepGlyphFrames; k++) TextLayer.FontsEndFrame(fonts);
            Refused(glyph, exact, stride, "a ref whose node was freed");
        });

        run("Draw list: arrays a frame outgrows move whole to larger arenas, and the next frame starts empty", () =>
        {
            var list = new DrawList();
            for (int i = 0; i < 5000; i++)
            {
                ref var op = ref list.Push(DrawOpKind.Rect);
                op.A = i;
                list.AddPoints([new Vector2(i, -i)]);
            }
            Check(list.Ops.Length == 5000 && list.Points.Length == 5000, "every op and point kept");
            for (int i = 0; i < 5000; i++)
                Check(list.Ops[i].Kind == DrawOpKind.Rect && list.Ops[i].A == i && list.Ops[i].Resource == -1 && list.Points[i] == new Vector2(i, -i),
                    $"op and point {i} moved with their arrays");
            list.Reset();
            Check(list.Ops.IsEmpty && list.Points.IsEmpty && list.GlyphEntries.IsEmpty && list.LookupAt(0) == TextureLookup.None, "a frame starts empty");
            list.Push(DrawOpKind.Clear).Color = Rgba.White;
            Check(list.Ops.Length == 1 && list.Ops[0].Color == Rgba.White && list.Ops[0].A == 0f, "and an op pushed is zeroed, not the last frame's");
        });

        run("Draw list: glyphs recorded one after another are one op; anything between them starts another; none records nothing", () =>
        {
            using var fonts = new Fonts();
            var face = TextLayer.FaceBuiltIn(fonts, 400);
            var glyph = TextLayer.GlyphFromStrike(fonts, face.Strike(14f).Node!, (ushort)face.FreeType.GlyphIndex('a'), 0, TextAntialias.Grayscale, GlyphHinting.Light);
            var list = new DrawList { Fonts = fonts };
            void Text(int glyphs, int used)
            {
                var entries = list.GlyphsReserve(glyphs, out int start);
                for (int i = 0; i < used; i++) entries[i] = new GlyphEntry { Glyph = glyph, Position = new Vector2(i, 0f), Color = Rgba.Black };
                list.GlyphsCommit(start, used);
            }
            list.Push(DrawOpKind.Clear);
            Text(3, 3);
            Text(4, 2);
            Check(list.Ops.Length == 2 && list.Ops[1].Kind == DrawOpKind.Glyphs && (list.Ops[1].Start, list.Ops[1].Count) == (0, 5),
                "two texts with nothing between: one op of their 5 entries");
            Check(list.GlyphEntries.Length == 5, "the 2 reserved and not used given back");
            list.Push(DrawOpKind.PushClip);
            Text(2, 0);
            Check(list.Ops.Length == 3 && list.GlyphEntries.Length == 5, "a text that records nothing pushes no op");
            Text(2, 2);
            Check(list.Ops.Length == 4 && (list.Ops[3].Start, list.Ops[3].Count) == (5, 2), "after a clip, an op of its own");
        });

        run("Managed atlas: pixels are byte-identical with every atlas entry dropped before each frame, and kept", () =>
        {
            (BibuiRuntime, ManagedRenderer, Surface) App(TextAntialias edges)
            {
                var rt = BibuiRuntime.Create();
                rt.Fonts.UseTextAntialias(edges);
                int frame = 0;
                rt.SetBuild(() =>
                {
                    frame++;
                    var page = rt.Column().Sized(Size.Fill, Size.Fill);
                    using (rt.Parent(page))
                    {
                        rt.Text($"Frame {frame}: a counter that changes");
                        rt.Text("Kept text, the same every frame 0123456789", FontSize.Px(11f + frame % 4));
                        rt.Button("b", "A button");
                    }
                    return page;
                }, TestBuild.Window(320, 120));
                return (rt, new ManagedRenderer(), new Surface(320, 120));
            }
            foreach (var edges in new[] { TextAntialias.Grayscale, TextAntialias.Subpixel })
            {
                var (keptRt, kept, keptSurface) = App(edges);
                var (droppedRt, dropped, droppedSurface) = App(edges);
                var a = new uint[320 * 120];
                var b = new uint[320 * 120];
                for (int i = 0; i < 12; i++)
                {
                    keptRt.Step();
                    droppedRt.Step();
                    kept.Draw(keptRt.DrawList, keptSurface);
                    dropped.DropGlyphAtlas();
                    dropped.Draw(droppedRt.DrawList, droppedSurface);
                    keptSurface.CopyTo(a);
                    droppedSurface.CopyTo(b);
                    Check(a.AsSpan().SequenceEqual(b), $"{edges}, frame {i}: the same pixels");
                }
                Check(a.Distinct().Count() > 2, $"{edges}: text was drawn");
                Check(dropped._atlas.Misses > 4 * kept._atlas.Misses, $"{edges}: the dropped atlas rasterised every frame ({dropped._atlas.Misses} against {kept._atlas.Misses})");
                kept.Dispose();
                dropped.Dispose();
            }
        });

        run("Managed atlas: an entry naming a node freed and reused misses and is derived again; its old ref draws nothing", () =>
        {
            using var fonts = new Fonts();
            using var renderer = new ManagedRenderer();
            var surface = new Surface(48, 48);
            var face = TextLayer.FaceBuiltIn(fonts, 400);
            var o = TextLayer.GlyphFromStrike(fonts, face.Strike(30f).Node!, (ushort)face.FreeType.GlyphIndex('O'), 0, TextAntialias.Grayscale, GlyphHinting.Light);
            var oldList = ListOf(fonts, o);
            renderer.Draw(oldList, surface);
            Check(renderer._atlas.Misses == 1 && renderer._atlas.Entries[o.Id].Gen == o.Gen, "the O rasterised into a cell for its generation");

            for (ulong k = 0; k <= TextEngine.KeepGlyphFrames; k++) TextLayer.FontsEndFrame(fonts);
            var i = TextLayer.GlyphFromStrike(fonts, face.Strike(30f).Node!, (ushort)face.FreeType.GlyphIndex('i'), 0, TextAntialias.Grayscale, GlyphHinting.Light);
            Check(i == new GlyphRef(o.Id, o.Gen + 1), "the O's node, freed, now holds an i");

            renderer.Draw(ListOf(fonts, i), surface);
            Check(renderer._atlas.Misses == 2, "the i's entry has the O's generation: a miss");
            CellIsRaster(renderer, fonts, i, "the cell holds the i, not the O");
            var withI = Pixels(surface);

            long stale = renderer._atlas.Stale;
            renderer.Draw(oldList, surface);
            Check(renderer._atlas.Stale == stale + 1 && renderer._atlas.Misses == 2, "the old list's entry is stale: not drawn, and nothing derived");
            Check(Pixels(surface).Distinct().Count() == 1, "the old list draws only its clear: no O from the old cell, no i");
            renderer.Draw(ListOf(fonts, i), surface);
            Check(Pixels(surface).AsSpan().SequenceEqual(withI) && renderer._atlas.Misses == 2, "and the i, drawn again, is a hit");
        });

        run("Managed atlas: 100,000 random steps of glyph nodes freed and reused never draw a wrong glyph", () =>
        {
            using var fonts = new Fonts();
            using var renderer = new ManagedRenderer();
            var surface = new Surface(64, 64);
            var faces = new[] { TextLayer.FaceBuiltIn(fonts, 400), TextLayer.FaceBuiltIn(fonts, 600), fonts.Provider.Face(fonts.Engine.DefaultItalic) };
            float[] sizes = [9f, 12.5f, 14f, 17f, 23.75f, 31f];
            var rng = new Random(144);
            var old = new List<GlyphRef>();
            int checkedCells = 0, staleDrawn = 0, freedAll = 0;
            for (int step = 0; step < 100_000; step++)
            {
                int roll = rng.Next(1000);
                if (roll < 2)
                {
                    // Everything not recorded in the last 600 frames goes: nodes and strikes.
                    for (ulong k = 0; k <= TextEngine.KeepGlyphFrames; k++) TextLayer.FontsEndFrame(fonts);
                    freedAll++;
                }
                else if (roll < 60) TextLayer.FontsEndFrame(fonts);

                if (roll % 97 == 1 && old.Count > 0)
                {
                    // An entry kept from an earlier frame: drawn only while its node is still its glyph's.
                    var kept = old[rng.Next(old.Count)];
                    bool live = TextLayer.GlyphNodeOf(fonts, kept).Gen != 0;
                    renderer.Draw(ListOf(fonts, kept), surface);
                    if (!live)
                    {
                        Check(Pixels(surface).Distinct().Count() == 1, $"step {step}: a stale entry drew something");
                        staleDrawn++;
                    }
                    continue;
                }

                var face = faces[rng.Next(faces.Length)];
                var strike = face.Strike(sizes[rng.Next(sizes.Length)]).Node!;
                var glyph = TextLayer.GlyphFromStrike(fonts, strike, (ushort)rng.Next(1, 400), rng.Next(4),
                    rng.Next(8) == 0 ? TextAntialias.Subpixel : TextAntialias.Grayscale,
                    rng.Next(2) == 0 ? GlyphHinting.Light : GlyphHinting.None);
                renderer.Draw(ListOf(fonts, glyph), surface);
                if (TextLayer.GlyphBoxOf(fonts, glyph).Format != GlyphFormat.Empty)
                {
                    CellIsRaster(renderer, fonts, glyph, $"step {step}");
                    checkedCells++;
                }
                if (old.Count < 64) old.Add(glyph);
                else old[rng.Next(old.Count)] = glyph;
            }
            Check(freedAll > 100 && staleDrawn > 50 && checkedCells > 80_000,
                $"the steps froze and reused nodes often: {freedAll} times everything freed, {staleDrawn} stale entries, {checkedCells} cells checked");
            Check(renderer._atlas.Evictions > 0 || renderer._atlas.Misses > 10_000, $"and the atlas worked: {renderer._atlas.Misses} misses, {renderer._atlas.Evictions} evictions");
        });

        run("Managed atlas: on a full page, cells taken by an ask that finds no room are forgotten before it asks again", () =>
        {
            // A page of 128 px a side holds a few shelves: glyphs of many sizes
            // drawn several at a time fill it, and an ask for a tall class then
            // empties old short shelves, finds the room still too short beside
            // ones drawn this frame, and returns 0. What it evicted must be
            // forgotten, or those entries keep cells handed on to other glyphs.
            using var fonts = new Fonts();
            using var renderer = new ManagedRenderer();
            var surface = new Surface(64, 64);
            renderer.Draw(new DrawList { Fonts = fonts }, surface);   // the atlas is these fonts'
            const int Side = 128;
            var pixels = Bibui.Stdlib.Arena.Create(Side * Side);
            pixels.Push<byte>(Side * Side);
            renderer._atlas.Coverage = new AtlasPage { Packer = Bibui.Stdlib.ShelfPacker.Create(Side, Side), Pixels = pixels, Width = Side, Height = Side, BytesPerPixel = 1 };
            var face = TextLayer.FaceBuiltIn(fonts, 400);
            float[] sizes = [7f, 9f, 11f, 13f, 16f, 20f, 26f, 34f, 44f, 58f];
            var rng = new Random(160);
            var drawn = new List<GlyphRef>();
            long evictions = 0;
            for (int frame = 0; frame < 3000; frame++)
            {
                var list = new DrawList { Fonts = fonts };
                list.Push(DrawOpKind.Clear).Color = Rgba.White;
                int count = rng.Next(1, 5);
                var entries = list.GlyphsReserve(count, out int start);
                for (int i = 0; i < count; i++)
                {
                    var glyph = TextLayer.GlyphFromStrike(fonts, face.Strike(sizes[rng.Next(sizes.Length)]).Node!, (ushort)rng.Next(20, 200), rng.Next(4), TextAntialias.Grayscale, GlyphHinting.Light);
                    entries[i] = new GlyphEntry { Glyph = glyph, Position = new Vector2(10.2f, 50f), Color = Rgba.Black };
                    drawn.Add(glyph);
                }
                list.GlyphsCommit(start, count);
                renderer.Draw(list, surface);
                foreach (var glyph in drawn)
                    if (renderer._atlas.Entries[glyph.Id] is { Cell: not null } entry && entry.Gen == glyph.Gen)
                        CellIsRaster(renderer, fonts, glyph, $"frame {frame}, glyph node {glyph.Id}");
                if (drawn.Count > 400) drawn.RemoveRange(0, 200);
                evictions = renderer._atlas.Evictions;
            }
            Check(evictions > 1000, $"the page was full and evicted often: {evictions} cells taken");
        });

        run("Managed atlas: steady frames record and draw text from the atlas allocating nothing", () =>
        {
            var rt = BibuiRuntime.Create();
            int frame = 0;
            rt.SetBuild(() =>
            {
                frame++;
                var page = rt.Column().Sized(Size.Fill, Size.Fill);
                using (rt.Parent(page))
                {
                    rt.Text("Steady text, recorded glyph by glyph");
                    rt.Text(frame % 2 == 0 ? "even frames" : "odd frames");
                }
                return page;
            }, TestBuild.Window(240, 60));
            using var renderer = new ManagedRenderer();
            var surface = new Surface(240, 60);
            for (int i = 0; i < 20; i++) { rt.Step(); renderer.Draw(rt.DrawList, surface); }
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 200; i++) renderer.Draw(rt.DrawList, surface);
            long drawn = GC.GetAllocatedBytesForCurrentThread() - before;
            Check(drawn == 0, $"drawing the glyphs allocated {drawn} bytes over 200 frames");
        });
    }

    // A list of one glyph entry, its pen at (20.3, 40), in black, on white.
    static DrawList ListOf(Fonts fonts, GlyphRef glyph)
    {
        var list = new DrawList { Fonts = fonts };
        list.Push(DrawOpKind.Clear).Color = Rgba.White;
        var entries = list.GlyphsReserve(1, out int start);
        entries[0] = new GlyphEntry { Glyph = glyph, Position = new Vector2(20.3f, 40f), Color = Rgba.Black };
        list.GlyphsCommit(start, 1);
        return list;
    }

    // The renderer's cell for glyph holds exactly what the text layer rasterises for it now.
    static void CellIsRaster(ManagedRenderer renderer, Fonts fonts, GlyphRef glyph, string what)
    {
        var box = TextLayer.GlyphBoxOf(fonts, glyph);
        if (box.Width > Bibui.Stdlib.ShelfPacker.MaxSide || box.Height > Bibui.Stdlib.ShelfPacker.MaxSide) return;
        var entry = renderer._atlas.Entries[glyph.Id];
        Check(entry.Gen == glyph.Gen && entry.Cell is not null && entry.Box == box, $"{what}: the entry is the node's at its generation, with its box");
        var page = box.Format == GlyphFormat.Subpixel ? renderer._atlas.Subpixel : renderer._atlas.Coverage;
        var cell = entry.Cell!;
        Check(cell.Owner == glyph.Id && cell.Width >= box.Width && cell.Height >= box.Height, $"{what}: the cell is the node's and holds its box");
        int row = box.Width * GlyphBox.BytesPerPixel(box.Format), stride = page.Width * page.BytesPerPixel;
        var expected = new byte[row * box.Height];
        Check(TextLayer.GlyphRasterInto(fonts, glyph, expected, row), $"{what}: rasterised by the test");
        var pixels = GlyphAtlas.Pixels(page);
        Check(entry.Offset == cell.Y * stride + cell.X * page.BytesPerPixel, $"{what}: the entry's offset is its cell's");
        for (int y = 0; y < box.Height; y++)
            Check(pixels.Slice(entry.Offset + y * stride, row).SequenceEqual(expected.AsSpan(y * row, row)),
                $"{what}: row {y} of the cell is the node's raster");
    }

    static uint[] Pixels(Surface surface)
    {
        var pixels = new uint[surface.Width * surface.Height];
        surface.CopyTo(pixels);
        return pixels;
    }

    static void Check(bool value, string message)
    {
        if (!value) throw new Exception(message);
    }
}

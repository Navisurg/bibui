using System.Numerics;
using Bibui.Core;
using Bibui.Core.Draw;
using Bibui.Gl;
using Bibui.Stdlib;
using Bibui.Text;
using Bibui.Text.FreeType;

/// <summary>
/// The GPU frame (#164): the transformation from a draw list to a frame's GPU
/// work, checked as data, with no GL context. What the commands upload is
/// carried out on a CPU copy of the atlas page (<see cref="Page"/>), so a
/// test sees what each draw would sample. The pixels the shaders make are the
/// pixel tests' (<see cref="GlRendererTests"/>).
/// </summary>
internal static unsafe partial class GpuFrameTests
{
    public static void Register(Action<string, Action> run)
    {
        run("GPU frame: an empty list is a target and its clear; ops with no area write nothing", () =>
        {
            var f = new GpuFrame();
            try
            {
                var list = Cleared(new Rgba(10, 20, 30));
                Rect(list, new RectF(10, 10, 10, 30), PaintSpec.Fill(Rgba.White));
                Rect(list, new RectF(float.NaN, 0, 10, 10), PaintSpec.Fill(Rgba.White));
                list.Push(DrawOpKind.Glyphs);
                Build(f, list);
                var commands = GpuFrame.All<GpuCommand>(f.Commands);
                Check(commands.Length == 2 && commands[0].Kind == GpuCommandKind.Target && commands[0].Layer == 0 && (commands[0].W, commands[0].H) == (64, 64),
                    "first the window, at its size");
                Check(commands[1].Kind == GpuCommandKind.Clear && commands[1].Color == new Rgba(10, 20, 30) && commands[1].W == 0, "then its clear, whole");
                Check(GpuFrame.CountOf<GpuBatch>(f.Batches) == 0 && f.Shapes.Pos == 0 && f.Glyphs.Pos == 0, "no batch, no instance");
            }
            finally { GpuFrame.Release(f); }
        });

        run("GPU frame: styled text is one batch, one draw, a palette row per colour", () =>
        {
            using var fonts = new Fonts();
            var f = new GpuFrame();
            try
            {
                var glyphs = GlyphsOf(fonts, "Styled");
                var list = new DrawList { Fonts = fonts };
                list.Push(DrawOpKind.Clear).Color = Rgba.White;
                Rgba[] colors = [Rgba.Black, new Rgba(200, 0, 0), new Rgba(0, 120, 0)];
                // Two runs, a colour per glyph, as styled text records them.
                for (int run = 0; run < 2; run++) AddGlyphs(list, glyphs, i => colors[(i + run) % 3], new Vector2(4, 24 + run * 24));
                Build(f, list);
                Check(GpuFrame.CountOf<GpuBatch>(f.Batches) == 1, $"one batch ({GpuFrame.CountOf<GpuBatch>(f.Batches)})");
                Check(GpuFrame.CountOf<GlyphInstance>(f.Glyphs) == 2 * glyphs.Length, "every glyph an instance");
                Check(Count(f, GpuCommandKind.Draw) == 1, "one draw command");
                var instances = GpuFrame.All<GlyphInstance>(f.Glyphs);
                var palette = new HashSet<ushort>();
                foreach (var g in instances) palette.Add(g.Color);
                Check(palette.Count == 3, $"a palette row per colour ({palette.Count})");
            }
            finally { GpuFrame.Release(f); }
        });

        run("GPU frame: a clip change does not break a batch; the instance names its clip's row", () =>
        {
            var f = new GpuFrame();
            try
            {
                var list = Cleared(Rgba.Black);
                Rect(list, new RectF(2, 2, 20, 20), PaintSpec.Fill(Rgba.White), 3, 3);
                list.Push(DrawOpKind.PushClip).Rect = new RectF(10, 10, 40, 40);
                Rect(list, new RectF(2, 2, 30, 30), PaintSpec.Fill(new Rgba(200, 0, 0)), 3, 3);
                list.Push(DrawOpKind.Pop);
                Rect(list, new RectF(30, 30, 50, 50), PaintSpec.Fill(Rgba.White), 3, 3);
                Build(f, list);
                Check(GpuFrame.CountOf<GpuBatch>(f.Batches) == 1 && GpuFrame.CountOf<ShapeInstance>(f.Shapes) == 3, "three shapes, one batch");
                var s = GpuFrame.All<ShapeInstance>(f.Shapes);
                Check(s[0].Clip == s[2].Clip && s[1].Clip != s[0].Clip, "the clipped one names another row");
                var clip = GpuFrame.All<Vector4>(f.Table)[s[1].Clip];
                Check(clip == new Vector4(10, 10, 40, 40), $"that row is the clip ({clip})");
            }
            finally { GpuFrame.Release(f); }
        });

        run("GPU frame: what overlaps glyphs between two glyph runs starts a new batch; what does not, does not", () =>
        {
            using var fonts = new Fonts();
            var f = new GpuFrame();
            try
            {
                var glyphs = GlyphsOf(fonts, "ab");
                foreach (var (over, want) in ((bool, int)[])[(true, 3), (false, 2)])
                {
                    var list = new DrawList { Fonts = fonts };
                    list.Push(DrawOpKind.Clear).Color = Rgba.White;
                    AddGlyphs(list, glyphs, _ => Rgba.Black, new Vector2(4, 40));
                    Rect(list, over ? new RectF(0, 0, 64, 64) : new RectF(50, 50, 60, 60), PaintSpec.Fill(new Rgba(0, 0, 200, 128)));
                    AddGlyphs(list, glyphs, _ => Rgba.Black, new Vector2(6, 40));
                    Build(f, list);
                    var batches = GpuFrame.All<GpuBatch>(f.Batches);
                    Check(batches.Length == want, $"{(over ? "overlapping" : "apart")}: {batches.Length} batches, wanted {want}");
                    if (over) Check(batches[0].Stream == 1 && batches[1].Stream == 0 && batches[2].Stream == 1, "glyphs, the rect, glyphs: in paint order");
                }
            }
            finally { GpuFrame.Release(f); }
        });

        run("GPU frame: an opacity group is a layer: drawn into its target, composited by a batch that samples it", () =>
        {
            var f = new GpuFrame();
            try
            {
                var list = Cleared(Rgba.Black);
                int start = list.AddFloats([1, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0.4f, 0]);
                ref var push = ref list.Push(DrawOpKind.PushColorMatrix);
                (push.Start, push.Count) = (start, 20);
                Rect(list, new RectF(10, 10, 50, 50), PaintSpec.Fill(Rgba.White), 2, 2);
                list.Push(DrawOpKind.Pop);
                Build(f, list);
                var layers = GpuFrame.All<GpuLayer>(f.Layers);
                Check(layers.Length == 1 && layers[0].Alpha == 102 && (layers[0].W, layers[0].H) == (64, 64), "one layer, at the clip's rect, with its alpha");
                var commands = GpuFrame.All<GpuCommand>(f.Commands);
                int intoLayer = -1, back = -1;
                for (int i = 0; i < commands.Length; i++)
                    if (commands[i].Kind == GpuCommandKind.Target)
                    {
                        if (commands[i].Layer == 1) intoLayer = i;
                        else if (intoLayer >= 0) back = i;
                    }
                Check(intoLayer > 0 && commands[intoLayer + 1].Kind == GpuCommandKind.Clear && commands[intoLayer + 1].Color.A == 0, "into the layer, cleared transparent");
                Check(back > intoLayer, "then back to the window");
                var last = GpuFrame.All<GpuBatch>(f.Batches)[^1];
                Check(last.SlotCount == 1 && (last.Slots[0] & GpuTexture.RefKinds) == GpuTexture.RefLayer, "the composite samples the layer");
            }
            finally { GpuFrame.Release(f); }
        });

        run("GPU frame: a stale generation means an upload; an old ref draws nothing; a hit uploads nothing", () =>
        {
            using var fonts = new Fonts();
            var f = new GpuFrame();
            try
            {
                var face = TextLayer.FaceBuiltIn(fonts, 400);
                var o = TextLayer.GlyphFromStrike(fonts, face.Strike(30f).Node!, (ushort)face.FreeType.GlyphIndex('O'), 0, TextAntialias.Grayscale, GlyphHinting.Light);
                var oldList = ListOf(fonts, o);
                Build(f, oldList);
                Check(f.Atlas.Misses == 1 && Count(f, GpuCommandKind.UploadAtlas) == 1, "the O: a miss, and its cell uploaded");
                var page = new Page(f.Atlas.Side);
                page.Apply(f, (inst, _) => ExpectRaster(fonts, o, inst));

                Build(f, oldList);
                Check(f.Atlas.Misses == 1 && Count(f, GpuCommandKind.UploadAtlas) == 0, "again: a hit, nothing uploaded");

                for (ulong k = 0; k <= TextEngine.KeepGlyphFrames; k++) TextLayer.FontsEndFrame(fonts);
                var i = TextLayer.GlyphFromStrike(fonts, face.Strike(30f).Node!, (ushort)face.FreeType.GlyphIndex('i'), 0, TextAntialias.Grayscale, GlyphHinting.Light);
                Check(i == new GlyphRef(o.Id, o.Gen + 1), "the O's node, freed, now holds an i");

                long stale = f.Atlas.Stale;
                Build(f, oldList);
                Check(f.Atlas.Stale == stale + 1 && f.Glyphs.Pos == 0 && Count(f, GpuCommandKind.UploadAtlas) == 0, "the old ref: stale, no instance, no upload");

                Build(f, ListOf(fonts, i));
                Check(f.Atlas.Misses == 2 && Count(f, GpuCommandKind.UploadAtlas) == 1, "the i: the entry's generation is the O's, so a miss and an upload");
                page.Apply(f, (inst, _) => ExpectRaster(fonts, i, inst));
            }
            finally { GpuFrame.Release(f); }
        });

        run("GPU frame: a full atlas evicts the least recently drawn cells, and every draw samples its glyph's raster", () =>
        {
            using var fonts = new Fonts();
            var f = new GpuFrame();
            try
            {
                // A page of 64 × 64 holds four cells of 32 px: 30 px glyphs fill it at once.
                f.Atlas.Side = 64;
                var face = TextLayer.FaceBuiltIn(fonts, 400);
                var strike = face.Strike(26f).Node!;
                var glyphs = new List<GlyphRef>();
                foreach (char c in "ABCDEFGHJKLMNOPRSTUVWXYZ")
                    glyphs.Add(TextLayer.GlyphFromStrike(fonts, strike, (ushort)face.FreeType.GlyphIndex(c), 0, TextAntialias.Grayscale, GlyphHinting.Light));
                var page = new Page(64);

                // One frame of every glyph: more than the page holds, so it flushes and reuses cells within the frame.
                var all = ListOf(fonts, glyphs.ToArray());
                Build(f, all);
                Check(f.Atlas.FullFlushes > 0 && Count(f, GpuCommandKind.Draw) == f.Atlas.FullFlushes + 1, $"the frame flushed to make room ({f.Atlas.FullFlushes} times)");
                // The draws for room are the first FullFlushes draws; the last draw is the frame's own.
                var commands = GpuFrame.All<GpuCommand>(f.Commands).ToArray();
                int lastForRoom = -1;
                for (int i = 0, draws = 0; i < commands.Length && draws < f.Atlas.FullFlushes; i++)
                    if (commands[i].Kind == GpuCommandKind.Draw && ++draws == f.Atlas.FullFlushes) lastForRoom = i;
                Check(commands.Select((c, i) => (c, i)).All(p => p.c.Kind != GpuCommandKind.UploadAtlas || (p.c.Start != GpuCommand.FromAtlasPage) == (p.i < lastForRoom)),
                    "each upload made before a flush for room keeps its texels: copied out of the page");
                int sampled = page.Apply(f, (inst, n) => ExpectRaster(fonts, glyphs[n], inst));
                Check(sampled == glyphs.Count, $"every glyph drawn from its raster ({sampled})");

                // Those still holding cells (the last drawn among them) are hits in a frame of their own.
                bool Holds(GlyphRef g) => f.Atlas.Entries[g.Id] is { Cell: not null } e && e.Gen == g.Gen;
                var kept = glyphs.Where(Holds).ToArray();
                Check(kept.Length > 0 && Holds(glyphs[^1]), $"the last glyph drawn kept its cell ({kept.Length} kept)");
                long misses = f.Atlas.Misses;
                Build(f, ListOf(fonts, kept));
                Check(f.Atlas.Misses == misses && Count(f, GpuCommandKind.UploadAtlas) == 0, "the glyphs holding cells are hits");
                page.Apply(f, (inst, n) => ExpectRaster(fonts, kept[n], inst));

                // One that lost its cell misses; the cells it takes are reported, and exactly their glyphs lose them.
                var evicted = glyphs.First(g => !Holds(g));
                long evictions = f.Atlas.Evictions;
                var before = glyphs.Where(Holds).ToHashSet();
                Build(f, ListOf(fonts, evicted));
                var lost = before.Where(g => !Holds(g)).ToList();
                Check(f.Atlas.Misses == misses + 1 && Holds(evicted), "a miss that gets a cell");
                Check(lost.Count == f.Atlas.Evictions - evictions, $"the cells taken ({f.Atlas.Evictions - evictions}) are the cells lost ({lost.Count})");
                page.Apply(f, (inst, _) => ExpectRaster(fonts, evicted, inst));
            }
            finally { GpuFrame.Release(f); }
        });

        run("GPU frame: a cold frame uploads the rects of the shelves its new cells are on, not the page between them", () =>
        {
            using var fonts = new Fonts();
            var f = new GpuFrame();
            try
            {
                // Letters at four sizes: many cell classes, so many shelves, spread down the page.
                var face = TextLayer.FaceBuiltIn(fonts, 400);
                var glyphs = new List<GlyphRef>();
                foreach (float px in (float[])[10f, 17f, 26f, 40f])
                    foreach (char c in "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz")
                        glyphs.Add(TextLayer.GlyphFromStrike(fonts, face.Strike(px).Node!, (ushort)face.FreeType.GlyphIndex(c), 0, TextAntialias.Grayscale, GlyphHinting.Light));
                Build(f, ListOf(fonts, glyphs.ToArray()));

                var tops = new HashSet<int>();
                long cells = 0;
                int x0 = int.MaxValue, y0 = int.MaxValue, x1 = 0, y1 = 0;
                foreach (var g in glyphs)
                    if (f.Atlas.Entries[g.Id].Cell is { } cell)
                    {
                        tops.Add(cell.Y);
                        cells += cell.Width * cell.Height;
                        (x0, y0, x1, y1) = (Math.Min(x0, cell.X), Math.Min(y0, cell.Y), Math.Max(x1, cell.X + cell.Width), Math.Max(y1, cell.Y + cell.Height));
                    }
                long uploaded = 0;
                int uploads = 0;
                foreach (var c in GpuFrame.All<GpuCommand>(f.Commands))
                    if (c.Kind == GpuCommandKind.UploadAtlas)
                    {
                        uploads++;
                        uploaded += c.W * c.H;
                        Check(tops.Contains(c.Y), $"an upload starts at a shelf's top ({c.Y})");
                    }
                Check(tops.Count > 4, $"the glyphs took cells on many shelves ({tops.Count})");
                Check(uploads == tops.Count, $"an upload a shelf ({uploads} for {tops.Count})");
                Check(uploaded > 0 && uploaded <= cells, $"no more texels than the cells taken ({uploaded} of {cells})");
                Check(uploaded * 4 < (long)(x1 - x0) * (y1 - y0), $"far fewer than the rect around them all ({uploaded} of {(x1 - x0) * (y1 - y0)})");
                int sampled = new Page(f.Atlas.Side).Apply(f, (inst, n) => ExpectRaster(fonts, LiveInked(fonts, glyphs)[n], inst));
                Check(sampled > 0, "and every draw samples its glyph's raster");
            }
            finally { GpuFrame.Release(f); }
        });

        run("GPU frame: 20,000 random steps of glyph nodes freed and reused never sample a wrong raster", () =>
        {
            using var fonts = new Fonts();
            var f = new GpuFrame();
            try
            {
                f.Atlas.Side = 256;
                var page = new Page(256);
                var faces = new[] { TextLayer.FaceBuiltIn(fonts, 400), TextLayer.FaceBuiltIn(fonts, 600), fonts.Provider.Face(fonts.Engine.DefaultItalic) };
                float[] sizes = [9f, 12.5f, 14f, 17f, 23.75f, 31f];
                var rng = new Random(164);
                var old = new List<GlyphRef>();
                int sampled = 0, stale = 0, freedAll = 0;
                for (int step = 0; step < 20_000; step++)
                {
                    int roll = rng.Next(1000);
                    if (roll < 5)
                    {
                        for (ulong k = 0; k <= TextEngine.KeepGlyphFrames; k++) TextLayer.FontsEndFrame(fonts);
                        freedAll++;
                    }
                    else if (roll < 100) TextLayer.FontsEndFrame(fonts);

                    // A frame of a few glyphs, some kept from earlier frames (which may be stale by now).
                    var drawn = new List<GlyphRef>();
                    int n = 1 + rng.Next(6);
                    for (int g = 0; g < n; g++)
                    {
                        if (old.Count > 0 && rng.Next(4) == 0) drawn.Add(old[rng.Next(old.Count)]);
                        else
                        {
                            var face = faces[rng.Next(faces.Length)];
                            var glyph = TextLayer.GlyphFromStrike(fonts, face.Strike(sizes[rng.Next(sizes.Length)]).Node!, (ushort)rng.Next(1, 400), rng.Next(4),
                                rng.Next(8) == 0 ? TextAntialias.Subpixel : TextAntialias.Grayscale, rng.Next(2) == 0 ? GlyphHinting.Light : GlyphHinting.None);
                            if (glyph == default) continue;
                            drawn.Add(glyph);
                            if (old.Count < 64) old.Add(glyph); else old[rng.Next(old.Count)] = glyph;
                        }
                    }
                    // The instances are the live, inked glyphs, in order.
                    var live = drawn.Where(g => TextLayer.GlyphNodeOf(fonts, g).Gen != 0 && TextLayer.GlyphBoxOf(fonts, g).Format != GlyphFormat.Empty).ToList();
                    stale += drawn.Count(g => TextLayer.GlyphNodeOf(fonts, g).Gen == 0);
                    Build(f, ListOf(fonts, drawn.ToArray()));
                    sampled += page.Apply(f, (inst, k) => ExpectRaster(fonts, live[k], inst));
                }
                Check(freedAll > 50 && stale > 100 && sampled > 40_000, $"the steps freed and reused nodes often: {freedAll} times everything freed, {stale} stale refs, {sampled} glyphs sampled");
            }
            finally { GpuFrame.Release(f); }
        });

        run("GPU frame: a steady frame allocates nothing", () =>
        {
            using var fonts = new Fonts();
            var f = new GpuFrame();
            try
            {
                var list = ListOf(fonts, GlyphsOf(fonts, "Steady text, recorded glyph by glyph"));
                Rect(list, new RectF(2, 2, 40, 20), PaintSpec.Fill(new Rgba(0, 0, 200, 128)), 4, 4);
                var textures = new TextureTable<GpuTexture>();
                for (int i = 0; i < 5; i++) GpuFrame.Build(f, list, 64, 64, textures);
                long before = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < 200; i++) GpuFrame.Build(f, list, 64, 64, textures);
                long drawn = GC.GetAllocatedBytesForCurrentThread() - before;
                Check(drawn == 0, $"building allocated {drawn} bytes over 200 frames");
            }
            finally { GpuFrame.Release(f); }
        });

        // ── Paths (#162): the path pass as data ──────────────────────────────

        run("GPU frame: a path's first frame uploads its fan and covers its cell; the next draws the cell with no command", () =>
        {
            var f = new GpuFrame();
            try
            {
                var square = KeptPath(p => { p.MoveTo(10, 10); p.LineTo(30, 10); p.LineTo(30, 26); p.LineTo(10, 26); p.Close(); });
                var list = Cleared(Rgba.Black);
                PathOp(list, square, PaintSpec.Fill(Rgba.White));
                Build(f, list);
                Check(Count(f, GpuCommandKind.GrowPathVertices) == 1 && Count(f, GpuCommandKind.UploadPathVertices) == 1 && Count(f, GpuCommandKind.CoverPaths) == 1,
                    "the buffer made, the fan uploaded, the cell covered");
                var commands = GpuFrame.All<GpuCommand>(f.Commands).ToArray();
                int upload = Array.FindIndex(commands, c => c.Kind == GpuCommandKind.UploadPathVertices);
                int cover = Array.FindIndex(commands, c => c.Kind == GpuCommandKind.CoverPaths);
                int draw = Array.FindIndex(commands, c => c.Kind == GpuCommandKind.Draw);
                Check(upload < cover && cover < draw, "in that order, before the draw that samples the cell");
                // The fan: a square is two triangles, from its first point, in local px.
                var u = commands[upload];
                var tris = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, Vector2>(f.Bytes.Span(f.Bytes.BytesSince(0)).Slice(u.Start, u.Count * 8)).ToArray();
                Check(u.Count == 6 && tris[0] == new Vector2(10, 10) && tris[3] == new Vector2(10, 10), $"two triangles fanned from the first point ({u.Count} vertices)");
                double area = 0;
                for (int t = 0; t < tris.Length; t += 3) area += Math.Abs((tris[t + 1].X - tris[t].X) * (tris[t + 2].Y - tris[t].Y) - (tris[t + 2].X - tris[t].X) * (tris[t + 1].Y - tris[t].Y)) / 2;
                Check(area == 20 * 16, $"covering the square ({area})");
                var c0 = GpuFrame.All<GpuCover>(f.Covers)[0];
                Check(c0.VertexCount == 6 && c0.Rule == PathFillRule.NonZero && c0.Coverage == 1f && !c0.Transient && (c0.W, c0.H) == (20, 16), "one cover of the fan into a 20 × 16 tile of the page");
                var shapes = GpuFrame.All<ShapeInstance>(f.Shapes).ToArray();
                Check(shapes.Length == 1 && (shapes[0].Kind & 255) == GlShaders.KindPath && (shapes[0].X0, shapes[0].Y0, shapes[0].X1, shapes[0].Y1) == (10f, 10f, 30f, 26f),
                    "one instance of the path kind over the square's device rect");
                var batch = GpuFrame.All<GpuBatch>(f.Batches)[0];
                int slot = (int)(shapes[0].Extra >> 16) & 15;
                Check((batch.Slots[slot] & ~GpuTexture.NearestBit) == GpuTexture.RefPathPage, "sampling the path page, named in the extra word's high half");
                Check((shapes[0].U0, shapes[0].V0) == (c0.X, c0.Y), "at the cell the cover wrote");

                Build(f, list);
                Check(Count(f, GpuCommandKind.UploadPathVertices) == 0 && Count(f, GpuCommandKind.CoverPaths) == 0 && GpuFrame.CountOf<GpuCover>(f.Covers) == 0,
                    "the second frame: no upload and no cover");
                Check(GpuFrame.All<ShapeInstance>(f.Shapes)[0].Equals(shapes[0]), "and the same instance");
            }
            finally { GpuFrame.Release(f); }
        });

        run("GPU frame: a whole-pixel move reuses the cell; a quarter-pixel move covers the next phase's; dropping the cache covers the same again", () =>
        {
            var f = new GpuFrame();
            try
            {
                var icon = KeptPath(p => { p.MoveTo(4, 4); p.LineTo(20, 20); p.MoveTo(20, 4); p.LineTo(4, 20); });
                var stroke = new PaintSpec { Color = Rgba.White, Style = PaintStyle.Stroke, StrokeWidth = 2, StrokeCap = StrokeCap.Round, IsAntialias = true };
                DrawList At(float x, float y)
                {
                    var list = Cleared(Rgba.Black);
                    list.Push(DrawOpKind.PushTransform).Matrix = Matrix3x2.CreateTranslation(x, y);
                    PathOp(list, icon, stroke);
                    list.Push(DrawOpKind.Pop);
                    return list;
                }
                Build(f, At(10, 10));
                var first = GpuFrame.All<GpuCover>(f.Covers)[0];
                long covers = f.Paths.Covers;
                Build(f, At(13, 12));
                Check(f.Paths.Covers == covers && Count(f, GpuCommandKind.CoverPaths) == 0, "moved by whole pixels: no cover");
                Build(f, At(13.25f, 12));
                Check(f.Paths.Covers == covers + 1 && f.Paths.FanMisses == 1, "moved by a quarter pixel: a cover of the same fan");
                Check(GpuFrame.All<GpuCover>(f.Covers)[0].OffsetX - first.OffsetX == 0.25f, "a quarter pixel on in its tile");
                GpuPaths.DropAll(f.Paths);
                Build(f, At(10, 10));
                var again = GpuFrame.All<GpuCover>(f.Covers)[0];
                Check(f.Paths.FanMisses == 2 && again.VertexCount == first.VertexCount && (again.W, again.H, again.OffsetX, again.OffsetY) == (first.W, first.H, first.OffsetX, first.OffsetY),
                    "dropped: the same fan built and covered again");
            }
            finally { GpuFrame.Release(f); }
        });

        run("GPU frame: a path larger than a cell is covered in tiles of the transient texture where visible, and drawn at once", () =>
        {
            var f = new GpuFrame();
            try
            {
                var big = KeptPath(p => { p.MoveTo(20, 20); p.LineTo(660, 20); p.LineTo(660, 540); p.LineTo(20, 540); p.Close(); });
                var list = Cleared(Rgba.Black);
                list.Push(DrawOpKind.PushClip).Rect = new RectF(0, 0, 600, 560);
                PathOp(list, big, PaintSpec.Fill(Rgba.White));
                list.Push(DrawOpKind.Pop);
                Rect(list, new RectF(1, 1, 5, 5), PaintSpec.Fill(Rgba.White));
                GpuFrame.Build(f, list, 700, 560, NoTextures);
                var covers = GpuFrame.All<GpuCover>(f.Covers).ToArray();
                Check(covers.Length == 4 && covers.All(c => c.Transient && c.W <= GpuPaths.TileSide && c.H <= GpuPaths.TileSide && (c.NeedW, c.NeedH) == (580, 520)),
                    $"the visible 580 × 520 in four tiles of at most {GpuPaths.TileSide} ({covers.Length})");
                var shapes = GpuFrame.All<ShapeInstance>(f.Shapes).ToArray();
                Check((shapes[0].X0, shapes[0].X1) == (20f, 600f), "its instance only where it is visible");
                var commands = GpuFrame.All<GpuCommand>(f.Commands).ToArray();
                int cover = Array.FindIndex(commands, c => c.Kind == GpuCommandKind.CoverPaths);
                int next = Array.FindIndex(commands, cover, c => c.Kind == GpuCommandKind.Draw);
                Check(next > cover && commands[next].Count == 1, "drawn alone by the next draw, before anything else may cover the texture again");
                for (int i = cover + 1; i < next; i++) Check(commands[i].Kind is GpuCommandKind.UploadTable or GpuCommandKind.UploadRamp or GpuCommandKind.Clear, $"with only the rows it names, and the target's clear, between ({commands[i].Kind})");
                Check((GpuFrame.All<GpuBatch>(f.Batches)[0].Slots[0] & ~GpuTexture.NearestBit) == GpuTexture.RefPathTransient, "from the transient texture");
            }
            finally { GpuFrame.Release(f); }
        });

        run("GPU frame: paths that draw nothing make no command and no instance; a dashed line and border are paths", () =>
        {
            var f = new GpuFrame();
            try
            {
                var list = Cleared(Rgba.Black);
                PathOp(list, KeptPath(_ => { }), PaintSpec.Fill(Rgba.White));
                PathOp(list, KeptPath(p => p.MoveTo(5, 5)), PaintSpec.Fill(Rgba.White));
                PathOp(list, KeptPath(p => { p.MoveTo(5, 5); p.LineTo(float.NaN, 9); p.LineTo(20, 20); }), PaintSpec.Fill(Rgba.White));
                PathOp(list, KeptPath(p => { p.MoveTo(5, 5); p.LineTo(30, 5); }), PaintSpec.Fill(Rgba.White));
                PathOp(list, KeptPath(p => { p.MoveTo(100, 100); p.LineTo(140, 100); p.LineTo(140, 140); }), PaintSpec.Fill(Rgba.White));
                Build(f, list);
                Check(GpuFrame.CountOf<GpuCover>(f.Covers) == 0 && f.Shapes.Pos == 0 && Count(f, GpuCommandKind.Draw) == 0, "nothing covered or drawn");

                list = Cleared(Rgba.Black);
                ref var line = ref list.Push(DrawOpKind.Line);
                (line.A, line.B, line.C, line.D, line.Paint) = (4, 10.5f, 60, 10.5f, PaintSpec.Stroke(Rgba.White, 1));
                (line.Dashed, line.Dash) = (true, new DashPattern(4, 4));
                ref var rect = ref Rect(list, new RectF(4, 20, 60, 60), PaintSpec.Stroke(Rgba.White, 2), 6, 6);
                (rect.Dashed, rect.Dash) = (true, new DashPattern(8, 4));
                Build(f, list);
                var shapes = GpuFrame.All<ShapeInstance>(f.Shapes).ToArray();
                Check(shapes.Length == 2 && shapes.All(s => (s.Kind & 255) == GlShaders.KindPath) && GpuFrame.CountOf<GpuCover>(f.Covers) == 2, "each a covered path");
            }
            finally { GpuFrame.Release(f); }
        });

        run("GPU frame: fans and cells are reused through their free lists; past its budget the buffer gives up old blocks before it grows", () =>
        {
            var f = new GpuFrame();
            try
            {
                f.Paths.VertexBudget = 4096;
                var rng = new Random(3);
                for (int frame = 0; frame < 300; frame++)
                {
                    var list = Cleared(Rgba.Black);
                    for (int i = 0; i < 12; i++)
                    {
                        float x = rng.Next(0, 150), y = rng.Next(0, 150), size = 20 + rng.Next(0, 60);
                        list.Push(DrawOpKind.PushTransform).Matrix = Matrix3x2.CreateTranslation(x, y);
                        PathOp(list, KeptPath(p => p.AddArc(new RectF(0, 0, size, size * 0.8f), rng.Next(0, 360), 200)),
                            new PaintSpec { Color = Rgba.White, Style = PaintStyle.Stroke, StrokeWidth = 3, StrokeCap = StrokeCap.Round, IsAntialias = true });
                        list.Push(DrawOpKind.Pop);
                    }
                    GpuFrame.Build(f, list, 256, 256, NoTextures);
                }
                var paths = f.Paths;
                Check(paths.FanDrops > 2000 && paths.FanNodes < 200, $"fans dropped ({paths.FanDrops}) and their nodes reused ({paths.FanNodes} made)");
                Check(paths.CellNodes < 400, $"cell nodes reused ({paths.CellNodes} made)");
                Check(paths.VertexCapacity <= 4 * 4096, $"the buffer stays near its budget ({paths.VertexCapacity} vertices, {paths.BufferGrows} growths)");
                Check(Count(f, GpuCommandKind.GrowPathVertices) == 0 || paths.BufferGrows <= 3, "and grows by commands, rarely");
                var empty = Cleared(Rgba.Black);
                for (int i = 0; i < 122; i++) GpuFrame.Build(f, empty, 256, 256, NoTextures);
                Check(paths.FanFirst is null, "unused for 120 frames: every fan dropped");
            }
            finally { GpuFrame.Release(f); }
        });

        run("GPU frame: steady paths build nothing and allocate nothing", () =>
        {
            var f = new GpuFrame();
            try
            {
                var list = Cleared(Rgba.Black);
                var icon = KeptPath(p => { p.MoveTo(4, 4); p.LineTo(20, 20); p.MoveTo(20, 4); p.LineTo(4, 20); p.AddArc(new RectF(2, 2, 22, 22), 0, 360); });
                for (int i = 0; i < 8; i++)
                {
                    list.Push(DrawOpKind.PushTransform).Matrix = Matrix3x2.CreateTranslation(4 + i * 26, 8);
                    PathOp(list, icon, new PaintSpec { Color = Rgba.White, Style = PaintStyle.Stroke, StrokeWidth = 2, StrokeCap = StrokeCap.Round, IsAntialias = true });
                    list.Push(DrawOpKind.Pop);
                }
                ref var dashed = ref list.Push(DrawOpKind.Line);
                (dashed.A, dashed.B, dashed.C, dashed.D, dashed.Paint, dashed.Dashed, dashed.Dash) = (4, 50, 200, 50, PaintSpec.Stroke(Rgba.White, 1), true, new DashPattern(3, 3));
                for (int i = 0; i < 5; i++) GpuFrame.Build(f, list, 256, 64, NoTextures);
                long covers = f.Paths.Covers;
                long before = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < 200; i++) GpuFrame.Build(f, list, 256, 64, NoTextures);
                long drawn = GC.GetAllocatedBytesForCurrentThread() - before;
                Check(f.Paths.Covers == covers, "no cover");
                Check(drawn == 0, $"building allocated {drawn} bytes over 200 frames");
            }
            finally { GpuFrame.Release(f); }
        });
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private static readonly TextureTable<GpuTexture> NoTextures = new();

    static VectorPath KeptPath(Action<VectorPath> build)
    {
        var path = new VectorPath { Kept = true };
        build(path);
        return path;
    }

    // A path op naming a kept path.
    static ref DrawOp PathOp(DrawList list, VectorPath path, PaintSpec paint)
    {
        int resource = list.AddPath(path);
        ref var op = ref list.Push(DrawOpKind.Path);
        (op.Resource, op.Paint) = (resource, paint);
        return ref op;
    }

    static void Build(GpuFrame f, DrawList list) => GpuFrame.Build(f, list, 64, 64, NoTextures);

    // The glyphs that are drawn, in order: live, with pixels.
    static List<GlyphRef> LiveInked(Fonts fonts, List<GlyphRef> glyphs) =>
        glyphs.Where(g => TextLayer.GlyphNodeOf(fonts, g).Gen != 0 && TextLayer.GlyphBoxOf(fonts, g).Format != GlyphFormat.Empty).ToList();

    static int Count(GpuFrame f, GpuCommandKind kind)
    {
        int n = 0;
        foreach (var c in GpuFrame.All<GpuCommand>(f.Commands)) if (c.Kind == kind) n++;
        return n;
    }

    static DrawList Cleared(Rgba color)
    {
        var list = new DrawList();
        list.Push(DrawOpKind.Clear).Color = color;
        return list;
    }

    static ref DrawOp Rect(DrawList list, RectF rect, PaintSpec paint, float rx = 0, float ry = 0)
    {
        ref var op = ref list.Push(DrawOpKind.Rect);
        (op.Rect, op.Paint, op.A, op.B) = (rect, paint, rx, ry);
        return ref op;
    }

    // The glyph nodes of text's letters, at 14 px.
    static GlyphRef[] GlyphsOf(Fonts fonts, string text)
    {
        var face = TextLayer.FaceBuiltIn(fonts, 400);
        var strike = face.Strike(14f).Node!;
        var refs = new List<GlyphRef>();
        foreach (char c in text)
            if (c != ' ') refs.Add(TextLayer.GlyphFromStrike(fonts, strike, (ushort)face.FreeType.GlyphIndex(c), 0, TextAntialias.Grayscale, GlyphHinting.Light));
        return refs.ToArray();
    }

    static void AddGlyphs(DrawList list, GlyphRef[] glyphs, Func<int, Rgba> color, Vector2 pen)
    {
        var entries = list.GlyphsReserve(glyphs.Length, out int start);
        for (int i = 0; i < glyphs.Length; i++) entries[i] = new GlyphEntry { Glyph = glyphs[i], Position = pen + new Vector2(i * 7, 0), Color = color(i) };
        list.GlyphsCommit(start, glyphs.Length);
    }

    // A list of glyph entries, their pens at (20.3, 40), in black, on white.
    static DrawList ListOf(Fonts fonts, params GlyphRef[] glyphs)
    {
        var list = new DrawList { Fonts = fonts };
        list.Push(DrawOpKind.Clear).Color = Rgba.White;
        var entries = list.GlyphsReserve(glyphs.Length, out int start);
        for (int i = 0; i < glyphs.Length; i++) entries[i] = new GlyphEntry { Glyph = glyphs[i], Position = new Vector2(20.3f, 40f), Color = Rgba.Black };
        list.GlyphsCommit(start, glyphs.Length);
        return list;
    }

    // What an instance of glyph samples must be its raster as the text layer
    // makes it now: a subpixel raster as the mean of its samples.
    static byte[] ExpectRaster(Fonts fonts, GlyphRef glyph, GlyphInstance inst)
    {
        var box = TextLayer.GlyphBoxOf(fonts, glyph);
        Check(inst.W == box.Width && inst.H == box.Height, $"the instance has the glyph's size ({inst.W}×{inst.H} against {box.Width}×{box.Height})");
        int bytes = GlyphBox.BytesPerPixel(box.Format), row = box.Width * bytes;
        var raster = new byte[row * box.Height];
        Check(TextLayer.GlyphRasterInto(fonts, glyph, raster, row), "rasterised by the test");
        var expected = new byte[box.Width * box.Height];
        for (int i = 0; i < expected.Length; i++)
            expected[i] = bytes == 3 ? (byte)((raster[3 * i] + raster[3 * i + 1] + raster[3 * i + 2] + 1) / 3) : raster[i];
        return expected;
    }

    /// <summary>
    /// A CPU copy of the atlas page as the GPU would hold it: a frame's atlas
    /// uploads carried out in command order, and at each draw, each glyph
    /// instance's cell compared with what it must sample.
    /// </summary>
    sealed class Page(int side)
    {
        private readonly byte[] _texels = new byte[side * side];

        // Carries out f's commands; returns the glyph instances checked. expected(instance, n) is the n-th drawn glyph's raster.
        public int Apply(GpuFrame f, Func<GlyphInstance, int, byte[]> expected)
        {
            var page = f.Atlas.Mirror.Span(f.Atlas.Mirror.BytesSince(0));
            var bytes = f.Bytes.Span(f.Bytes.BytesSince(0));
            var batches = GpuFrame.All<GpuBatch>(f.Batches).ToArray();
            var glyphs = GpuFrame.All<GlyphInstance>(f.Glyphs).ToArray();
            int n = 0;
            foreach (var c in GpuFrame.All<GpuCommand>(f.Commands).ToArray())
            {
                if (c.Kind == GpuCommandKind.UploadAtlas)
                {
                    for (int y = 0; y < c.H; y++)
                    {
                        var from = c.Start == GpuCommand.FromAtlasPage ? page.Slice((c.Y + y) * c.Stride + c.X, c.W) : bytes.Slice(c.Start + y * c.Stride, c.W);
                        from.CopyTo(_texels.AsSpan((c.Y + y) * side + c.X, c.W));
                    }
                }
                else if (c.Kind == GpuCommandKind.Draw)
                {
                    for (int b = c.First; b < c.First + c.Count; b++)
                    {
                        if (batches[b].Stream != 1) continue;
                        for (int g = batches[b].First; g < batches[b].First + batches[b].Count; g++)
                        {
                            var inst = glyphs[g];
                            var want = expected(inst, n);
                            for (int y = 0; y < inst.H; y++)
                                Check(_texels.AsSpan((inst.AtlasY + y) * side + inst.AtlasX, inst.W).SequenceEqual(want.AsSpan(y * inst.W, inst.W)),
                                    $"glyph {n}: row {y} of its cell, as the draw samples it, is its raster");
                            n++;
                        }
                    }
                }
            }
            return n;
        }
    }

    static void Check(bool value, string message)
    {
        if (!value) throw new Exception(message);
    }
}

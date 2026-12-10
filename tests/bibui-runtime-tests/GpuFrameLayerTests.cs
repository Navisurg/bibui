using System.Numerics;
using Bibui.Core;
using Bibui.Core.Draw;
using Bibui.Gl;

/// <summary>
/// Layers and blur in the GPU frame (#144, section 10; #164), checked as data
/// with no GL context: which layers, targets, copies, blends and blur passes
/// a draw list makes, in which order, and what the composites sample. The
/// pixels they make are the pixel tests' (GlLayerTests.cs).
/// </summary>
internal static unsafe partial class GpuFrameTests
{
    public static void RegisterLayers(Action<string, Action> run)
    {
        run("GPU frame: a blend mode that reads what is under it copies it and replaces; Screen and Plus blend; SrcOver makes no layer", () =>
        {
            var f = new GpuFrame();
            try
            {
                Build(f, Moded(BlendMode.SrcOver));
                Check(GpuFrame.CountOf<GpuLayer>(f.Layers) == 0 && Count(f, GpuCommandKind.Blend) == 0, "SrcOver: no layer, no blend");

                foreach (var mode in (BlendMode[])[BlendMode.Multiply, BlendMode.Overlay, BlendMode.Src])
                {
                    Build(f, Moded(mode));
                    var layers = GpuFrame.All<GpuLayer>(f.Layers);
                    // Src replaces what is under it with the layer, transparent too: its layer is the clip's rect. The others' is what they hold.
                    var rect = mode == BlendMode.Src ? (8, 8, 48, 48) : (15, 15, 34, 34);
                    Check(layers.Length == 2 && (layers[0].X, layers[0].Y, layers[0].W, layers[0].H) == rect, $"{mode}: the group's layer at {rect}, and a copy");
                    Check(layers[1].Target != layers[0].Target, $"{mode}: the copy in a target of its own while the group's is live");
                    var commands = GpuFrame.All<GpuCommand>(f.Commands);
                    int copy = Find(commands, GpuCommandKind.Copy);
                    Check(copy > 0 && commands[copy - 1].Kind == GpuCommandKind.Target && commands[copy - 1].Layer == 2, $"{mode}: the copy goes into the second layer");
                    Check((commands[copy].Layer, commands[copy].X, commands[copy].Y, commands[copy].W, commands[copy].H) == (0, rect.Item1, rect.Item2, rect.Item3, rect.Item4),
                        $"{mode}: of the window, under the group's rect");
                    int blend = Find(commands, GpuCommandKind.Blend);
                    Check(blend > copy && commands[blend].Blend == GpuBlend.Replace, $"{mode}: the composite replaces what is under it");
                    Check(commands[blend + 1].Kind == GpuCommandKind.UploadTable || commands[blend + 1].Kind == GpuCommandKind.Draw, $"{mode}: then its draw");
                    Check(commands[^1].Kind == GpuCommandKind.Blend && commands[^1].Blend == GpuBlend.SrcOver, $"{mode}: and SrcOver again after it");
                    var composite = GpuFrame.All<GpuBatch>(f.Batches)[^1];
                    Check(composite.SlotCount == 2 && composite.Slots[0] == (GpuTexture.RefLayer | 0 | GpuTexture.NearestBit)
                        && composite.Slots[1] == (GpuTexture.RefLayer | 1 | GpuTexture.NearestBit), $"{mode}: the composite samples the group and the copy");
                    Check((GpuFrame.All<ShapeInstance>(f.Shapes)[^1].Extra & 255) == (uint)mode, $"{mode}: its instance names the mode");
                }

                foreach (var (mode, want) in ((BlendMode, GpuBlend)[])[(BlendMode.Screen, GpuBlend.Screen), (BlendMode.Plus, GpuBlend.Plus)])
                {
                    Build(f, Moded(mode));
                    Check(GpuFrame.CountOf<GpuLayer>(f.Layers) == 1 && Count(f, GpuCommandKind.Copy) == 0, $"{mode}: one layer, no copy");
                    var commands = GpuFrame.All<GpuCommand>(f.Commands);
                    int blend = Find(commands, GpuCommandKind.Blend);
                    Check(blend > 0 && commands[blend].Blend == want && commands[^1].Blend == GpuBlend.SrcOver && Count(f, GpuCommandKind.Blend) == 2,
                        $"{mode}: its blend for the composite alone");
                }
            }
            finally { GpuFrame.Release(f); }
        });

        run("GPU frame: a colour matrix is a layer whose composite names its rows, as given (sRGB values); the identity is none; a NaN composites nothing", () =>
        {
            var f = new GpuFrame();
            try
            {
                float[] m = [0, 0, 1, 0, 0, 0, 0.5f, 0, 0, 0.2f, 1, 0, 0, 0, 0, 0, 0, 0, 0.8f, 0.1f];
                Build(f, Matrixed(m));
                Check(GpuFrame.CountOf<GpuLayer>(f.Layers) == 1, "one layer");
                var s = GpuFrame.All<ShapeInstance>(f.Shapes)[^1];
                int row = (int)(s.Extra >> 8);
                Check(row != 0 && (s.Extra & 255) == 0 && s.Color >> 24 == 255, "the composite names a matrix row, SrcOver, at full alpha");
                var table = GpuFrame.All<Vector4>(f.Table);
                for (int r = 0; r < 4; r++)
                    Check(table[row + r] == new Vector4(m[5 * r], m[5 * r + 1], m[5 * r + 2], m[5 * r + 3]), $"row {r}: the matrix's coefficients, unconverted");
                Check(table[row + 4] == new Vector4(m[4], m[9], m[14], m[19]), "then its translations");

                Build(f, Matrixed([1, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 1, 0]));
                Check(GpuFrame.CountOf<GpuLayer>(f.Layers) == 0, "the identity: no layer");

                m[0] = float.NaN;
                Build(f, Matrixed(m));
                Check(GpuFrame.CountOf<GpuLayer>(f.Layers) == 1 && GpuFrame.All<ShapeInstance>(f.Shapes)[^1].Color >> 24 == 0, "a NaN: its layer composites at alpha 0");
            }
            finally { GpuFrame.Release(f); }
        });

        run("GPU frame: a backdrop blur copies the window's region into a layer, blurs it in passes (halved past σ 4), and draws the result", () =>
        {
            var f = new GpuFrame();
            try
            {
                foreach (float sigma in (float[])[0.7f, 2.5f, 6.5f, 11f])
                {
                    var list = Cleared(Rgba.Black);
                    Rect(list, new RectF(80, 0, 160, 64), PaintSpec.Fill(new Rgba(255, 255, 255, 200)));   // translucent: a draw, not a clear
                    Backdrop(list, new PixelRect(0, 0, 160, 64), new RectF(8, 8, 152, 56), sigma);
                    GpuFrame.Build(f, list, 160, 64, NoTextures);
                    var plan = GpuFrame.BlurPlanFor(sigma, 160, 64, f.MaxTextureSize);
                    int halvings = 0;
                    for (float s = sigma; s > 4f; s /= 2) halvings++;
                    Check(plan.Halvings == halvings && plan.Step == 1 << halvings, $"σ {sigma}: {plan.Halvings} halvings, wanted {halvings}");

                    var commands = GpuFrame.All<GpuCommand>(f.Commands);
                    int copy = Find(commands, GpuCommandKind.Copy);
                    Check(copy > 1 && commands[copy - 1].Kind == GpuCommandKind.Clear && commands[copy - 2].Kind == GpuCommandKind.Target && commands[copy - 2].Layer == 1,
                        $"σ {sigma}: a cleared layer");
                    Check((commands[copy].Layer, commands[copy].X, commands[copy].Y, commands[copy].W, commands[copy].H, commands[copy].ToX, commands[copy].ToY)
                        == (0, 0, 0, 160, 64, plan.Pad, plan.Pad), $"σ {sigma}: the window's region copied pad texels in");
                    Check(Find(commands, GpuCommandKind.Draw) < copy, $"σ {sigma}: what came before is drawn before the copy");
                    int upload = Find(commands, GpuCommandKind.UploadTable, copy);
                    int first = Find(commands, GpuCommandKind.Blur);
                    Check(upload > copy && upload < first, $"σ {sigma}: the weights uploaded before the passes");
                    Check(Count(f, GpuCommandKind.Blur) == halvings + 2, $"σ {sigma}: {halvings} halvings and two passes, not {Count(f, GpuCommandKind.Blur)}");
                    for (int i = 0; i < halvings; i++)
                        Check(commands[first + i].Pass == new Vector4(0, 0, 2, 1) && commands[first + i].Count == 0, $"σ {sigma}: pass {i} halves");
                    ref readonly var across = ref commands[first + halvings];
                    ref readonly var down = ref commands[first + halvings + 1];
                    Check((across.Pass.X, across.Pass.Y, down.Pass.X, down.Pass.Y) == (1, 0, 0, 1), $"σ {sigma}: across, then down");
                    Check((across.W, across.H) == (plan.Width / plan.Step, plan.Height / plan.Step), $"σ {sigma}: at the halved extent");
                    Check(across.To == down.Layer && down.To == across.Layer, $"σ {sigma}: each pass from one layer into the other");
                    // The weights: the centre and each pair of taps sum to one.
                    var table = GpuFrame.All<Vector4>(f.Table);
                    int run0 = RunOf(commands, first);
                    float sum = across.Pass.W;
                    for (int k = 0; k < across.Count; k++) sum += 2 * table[run0 + across.First + k].Y;
                    Check(MathF.Abs(sum - 1f) < 1e-5f, $"σ {sigma}: the weights sum to {sum}");
                    Check(commands[first + halvings + 2].Kind == GpuCommandKind.Target && commands[first + halvings + 2].Layer == 0, $"σ {sigma}: then the window again");
                    var result = GpuFrame.All<ShapeInstance>(f.Shapes)[^1];
                    var batch = GpuFrame.All<GpuBatch>(f.Batches)[^1];
                    Check(batch.Slots[0] == (GpuTexture.RefLayer | (uint)(down.To - 1)) && (result.Paint >> 8 & 15) == GlShaders.FormatLayer,
                        $"σ {sigma}: the result, sampled linearly from the last pass's layer");
                    var clip = table[RunOf(commands, commands.Length) + result.Clip];
                    Check(clip == new Vector4(8, 8, 152, 56), $"σ {sigma}: drawn inside the op's rect ({clip})");
                    SamplesWhatItsTargetHolds(f);
                }

                // Past the largest target: the zero plan, and nothing drawn.
                f.MaxTextureSize = 64;
                var big = Cleared(Rgba.Black);
                Backdrop(big, new PixelRect(0, 0, 160, 64), new RectF(8, 8, 152, 56), 3f);
                GpuFrame.Build(f, big, 160, 64, NoTextures);
                Check(Count(f, GpuCommandKind.Blur) == 0 && GpuFrame.CountOf<GpuLayer>(f.Layers) == 0 && f.Shapes.Pos == 0, "past the largest target: nothing");
            }
            finally { GpuFrame.Release(f); }
        });

        run("GPU frame: an image blur draws its texture into a layer, blurs it and draws the result grown by its reach; past the largest target, plainly", () =>
        {
            var f = new GpuFrame();
            try
            {
                var textures = new TextureTable<GpuTexture>();
                var t = textures.Add(new GpuTexture { Name = 7, Format = TextureFormat.RGBA8, Kind = TextureKind.Static, Width = 16, Height = 16 });
                var list = Cleared(Rgba.Black);
                ref var op = ref list.Push(DrawOpKind.Texture);
                (op.Texture, op.Rect, op.Paint, op.ImageBlurSigma) = (t, new RectF(40, 24, 56, 40), new PaintSpec { Color = new Rgba(0, 0, 0, 200) }, 2f);
                GpuFrame.Build(f, list, 128, 64, textures);
                var plan = GpuFrame.BlurPlanFor(2f, 16, 16, f.MaxTextureSize);
                var commands = GpuFrame.All<GpuCommand>(f.Commands);
                Check(commands[2].Kind == GpuCommandKind.Target && commands[2].Layer == 1 && (commands[2].W, commands[2].H) == (plan.Width, plan.Height),
                    "into a layer of the blur's extent");
                var shapes = GpuFrame.All<ShapeInstance>(f.Shapes);
                var batches = GpuFrame.All<GpuBatch>(f.Batches);
                Check(shapes.Length == 2 && (batches[0].Slots[0] & ~GpuTexture.NearestBit) == 7 && (shapes[0].X0, shapes[0].Y0, shapes[0].X1, shapes[0].Y1) == (plan.Pad, plan.Pad, plan.Pad + 16, plan.Pad + 16)
                    && shapes[0].Color >> 24 == 255, "the texture drawn pad texels in, at full alpha");
                Check(Count(f, GpuCommandKind.Blur) == 2, "two passes");
                var result = shapes[1];
                float grow = plan.Pad - plan.Step;
                Check((result.X0, result.Y0, result.X1, result.Y1) == (40 - grow, 24 - grow, 40 - grow + plan.Width - 2 * plan.Step, 24 - grow + plan.Height - 2 * plan.Step)
                    && result.Color >> 24 == 200 && (result.Paint >> 8 & 15) == GlShaders.FormatLayer, "the result over the rect grown by its reach, at the paint's alpha");
                SamplesWhatItsTargetHolds(f);

                f.MaxTextureSize = 16;
                GpuFrame.Build(f, list, 128, 64, textures);
                shapes = GpuFrame.All<ShapeInstance>(f.Shapes);
                Check(Count(f, GpuCommandKind.Blur) == 0 && shapes.Length == 1 && (shapes[0].X0, shapes[0].X1) == (40, 56)
                    && (GpuFrame.All<GpuBatch>(f.Batches)[0].Slots[0] & ~GpuTexture.NearestBit) == 7, "past the largest target: the texture, plainly");
            }
            finally { GpuFrame.Release(f); }
        });

        run("GPU frame: a path's mask blur draws its cell into a layer as coverage, blurs it, and draws the result with the paint over the cell grown by its reach", () =>
        {
            var f = new GpuFrame();
            try
            {
                var square = KeptPath(p => { p.MoveTo(24, 24); p.LineTo(40, 24); p.LineTo(40, 40); p.LineTo(24, 40); p.Close(); });
                foreach (var (sigma, passes) in ((float, int)[])[(2f, 2), (6f, 3)])
                {
                    var list = Cleared(Rgba.Black);
                    PathOp(list, square, PaintSpec.Fill(new Rgba(200, 100, 50, 180))).MaskBlurSigma = sigma;
                    Build(f, list);
                    var plan = GpuFrame.BlurPlanFor(sigma, 16, 16, f.MaxTextureSize);
                    Check(Count(f, GpuCommandKind.CoverPaths) == (sigma == 2f ? 1 : 0), $"σ {sigma}: the cell covered as an unblurred path's is, once; the next frame draws it from the cache");
                    Check(Count(f, GpuCommandKind.Blur) == passes, $"σ {sigma}: {passes} passes ({plan.Halvings} halvings), {Count(f, GpuCommandKind.Blur)} made");
                    var commands = GpuFrame.All<GpuCommand>(f.Commands);
                    int into = Find(commands, GpuCommandKind.Target, 1);
                    Check(into > 0 && commands[into].Layer == 1 && (commands[into].W, commands[into].H) == (plan.Width, plan.Height),
                        $"σ {sigma}: then into a layer of the blur's extent");
                    var shapes = GpuFrame.All<ShapeInstance>(f.Shapes);
                    var batches = GpuFrame.All<GpuBatch>(f.Batches);
                    var coverage = shapes[0];
                    Check(shapes.Length == 2 && (coverage.Kind & 255) == GlShaders.KindImage && (coverage.Paint >> 8 & 15) == GlShaders.FormatA8
                        && batches[0].Slots[0] == (GpuTexture.RefPathPage | GpuTexture.NearestBit)
                        && (coverage.X0, coverage.Y0, coverage.X1, coverage.Y1) == (plan.Pad, plan.Pad, plan.Pad + 16, plan.Pad + 16)
                        && coverage.U1 - coverage.U0 == 16 && coverage.V1 - coverage.V0 == 16 && coverage.Color >> 24 == 255,
                        $"σ {sigma}: the cell's texels, whole, drawn as white coverage pad texels in");
                    var result = shapes[1];
                    uint sampled = batches[^1].Slots[(int)(result.Extra >> 16 & 15)];
                    float grow = plan.Pad - plan.Step;
                    Check((result.Kind & 255) == GlShaders.KindPath && (result.Kind >> 8 & GlShaders.FlagFiltered) != 0 && result.Color == 0xB43264C8u
                        && (result.X0, result.Y0, result.X1, result.Y1) == (24 - grow, 24 - grow, 24 - grow + plan.Width - 2 * plan.Step, 24 - grow + plan.Height - 2 * plan.Step),
                        $"σ {sigma}: the result, read between texels, with the paint's colour, over the cell grown by its reach");
                    Check((sampled & GpuTexture.RefLayer) == GpuTexture.RefLayer && (sampled & GpuTexture.NearestBit) == 0, $"σ {sigma}: sampled from the blur's layer, filtered");
                    SamplesWhatItsTargetHolds(f);
                }

                // A path wholly left of the clip, within the blur's reach of it: still covered, its tail drawn into the clip.
                var clipped = Cleared(Rgba.Black);
                clipped.Push(DrawOpKind.PushClip).Rect = new RectF(44, 0, 64, 64);
                PathOp(clipped, square, PaintSpec.Fill(Rgba.White)).MaskBlurSigma = 3f;
                clipped.Push(DrawOpKind.Pop);
                Build(f, clipped);
                Check(Count(f, GpuCommandKind.Blur) == 2 && GpuFrame.All<ShapeInstance>(f.Shapes)[^1].X1 > 44,
                    "a path 4 px left of the clip blurs into it");
                var far = Cleared(Rgba.Black);
                far.Push(DrawOpKind.PushClip).Rect = new RectF(54, 0, 64, 64);
                PathOp(far, square, PaintSpec.Fill(Rgba.White)).MaskBlurSigma = 3f;
                far.Push(DrawOpKind.Pop);
                Build(f, far);
                Check(Count(f, GpuCommandKind.Blur) == 0 && GpuFrame.CountOf<ShapeInstance>(f.Shapes) == 0, "beyond its reach of the clip: nothing");

                // A dashed line with a mask blur goes the same way.
                var dashed = Cleared(Rgba.Black);
                ref var line = ref dashed.Push(DrawOpKind.Line);
                (line.A, line.B, line.C, line.D, line.Paint, line.MaskBlurSigma) = (4, 32, 60, 32, PaintSpec.Stroke(Rgba.White, 2), 2f);
                (line.Dashed, line.Dash) = (true, new DashPattern(6, 4));
                Build(f, dashed);
                Check(Count(f, GpuCommandKind.Blur) == 2 && (GpuFrame.All<ShapeInstance>(f.Shapes)[^1].Kind >> 8 & GlShaders.FlagFiltered) != 0, "a dashed line's cell blurred");

                // Past the largest texture, the zero plan: the cell, sharp.
                var sharp = Cleared(Rgba.Black);
                PathOp(sharp, square, PaintSpec.Fill(Rgba.White)).MaskBlurSigma = 2f;
                f.MaxTextureSize = 16;
                Build(f, sharp);
                var only = GpuFrame.All<ShapeInstance>(f.Shapes);
                Check(Count(f, GpuCommandKind.Blur) == 0 && only.Length == 1 && (only[0].Kind >> 8 & GlShaders.FlagFiltered) == 0 && (only[0].X0, only[0].X1) == (24, 40),
                    "past the largest texture: the cell, sharp");
            }
            finally { GpuFrame.Release(f); }
        });

        run("GPU frame: layers share a target when their lifetimes do not overlap; every draw samples the layer its target holds", () =>
        {
            var f = new GpuFrame();
            try
            {
                var siblings = Cleared(Rgba.Black);
                for (int i = 0; i < 10; i++)
                {
                    Opacity(siblings, 100);
                    Rect(siblings, new RectF(i * 6, 0, i * 6 + 4, 8), PaintSpec.Fill(Rgba.White));
                    siblings.Push(DrawOpKind.Pop);
                }
                Build(f, siblings);
                Check(GpuFrame.CountOf<GpuLayer>(f.Layers) == 10 && GpuFrame.CountOf<GpuTarget>(f.Targets) == 1, $"ten sibling layers, {GpuFrame.CountOf<GpuTarget>(f.Targets)} target");
                SamplesWhatItsTargetHolds(f);

                var nested = Cleared(Rgba.Black);
                for (int i = 0; i < 3; i++) Opacity(nested, 100);
                Rect(nested, new RectF(0, 0, 8, 8), PaintSpec.Fill(Rgba.White));
                for (int i = 0; i < 3; i++) nested.Push(DrawOpKind.Pop);
                Build(f, nested);
                Check(GpuFrame.CountOf<GpuTarget>(f.Targets) == 3, "three nested layers, three targets");
                SamplesWhatItsTargetHolds(f);

                var every = EveryEffect(out var textures);
                GpuFrame.Build(f, every, 128, 96, textures);
                // Six for the layers and the backdrop and image blurs; the blurred path's source is a size of its own (128 × 64).
                Check(GpuFrame.CountOf<GpuTarget>(f.Targets) <= 7, $"a frame of every effect in {GpuFrame.CountOf<GpuTarget>(f.Targets)} targets");
                SamplesWhatItsTargetHolds(f);
            }
            finally { GpuFrame.Release(f); }
        });

        run("GPU frame: a group's layer is the bounds of what it holds, within its clip, and its target is their size; Src and a matrix that adds alpha keep the clip's", () =>
        {
            var f = new GpuFrame();
            try
            {
                var white = PaintSpec.Fill(new Rgba(255, 255, 255, 200));

                // A small group in a large window: its layer, its target and its composite are its content's, not the window's.
                var small = Cleared(Rgba.Black);
                Opacity(small, 128);
                Rect(small, new RectF(1000, 700, 1300, 900), white);
                small.Push(DrawOpKind.Pop);
                GpuFrame.Build(f, small, 2560, 1600, NoTextures);
                Check(LayerRect(f, 1) == (999, 699, 302, 202), $"the rect and its antialiased edge: {LayerRect(f, 1)}");
                Check(TargetSize(f, 1) == (512, 256), $"a target of its size, not the window's 4096 × 2048: {TargetSize(f, 1)}");
                var commands = GpuFrame.All<GpuCommand>(f.Commands);
                int into = Find(commands, GpuCommandKind.Target, 1);
                Check(commands[into].Layer == 1 && (commands[into].X, commands[into].Y, commands[into].W, commands[into].H) == (999, 699, 302, 202), "drawn into at that rect");
                var composite = GpuFrame.All<ShapeInstance>(f.Shapes)[^1];
                Check((composite.X0, composite.Y0, composite.X1, composite.Y1) == (999, 699, 1301, 901), "composited over that rect alone");

                // An opaque rect is a clear of its rect: the layer is that rect, and the clear moves into it.
                var cleared = Cleared(Rgba.Black);
                Opacity(cleared, 128);
                Rect(cleared, new RectF(1000, 700, 1300, 900), PaintSpec.Fill(Rgba.White));
                cleared.Push(DrawOpKind.Pop);
                GpuFrame.Build(f, cleared, 2560, 1600, NoTextures);
                commands = GpuFrame.All<GpuCommand>(f.Commands);
                int clear = Find(commands, GpuCommandKind.Clear, Find(commands, GpuCommandKind.Target, 1) + 2);
                Check(LayerRect(f, 1) == (1000, 700, 300, 200), $"a cleared rect: {LayerRect(f, 1)}");
                Check(clear > 0 && (commands[clear].X, commands[clear].Y, commands[clear].W, commands[clear].H) == (0, 0, 300, 200) && commands[clear].Color.A == 255,
                    "the clear at the layer's top left");

                // Cut by the clip; grown by a shadow's reach, three sigmas.
                var cut = Cleared(Rgba.Black);
                cut.Push(DrawOpKind.PushClip).Rect = new RectF(100, 100, 400, 400);
                Opacity(cut, 128);
                Rect(cut, new RectF(50, 200, 300, 300), white).MaskBlurSigma = 4f;
                cut.Push(DrawOpKind.Pop);
                cut.Push(DrawOpKind.Pop);
                GpuFrame.Build(f, cut, 512, 512, NoTextures);
                Check(LayerRect(f, 1) == (100, 187, 213, 126), $"a shadow's reach, inside the clip: {LayerRect(f, 1)}");

                // A clear of the whole layer fills the clip's rect; a group that holds nothing is a pixel.
                var filled = Cleared(Rgba.Black);
                filled.Push(DrawOpKind.PushClip).Rect = new RectF(8, 4, 40, 60);
                Opacity(filled, 128);
                filled.Push(DrawOpKind.Clear).Color = new Rgba(200, 0, 0);
                filled.Push(DrawOpKind.Pop);
                Opacity(filled, 128);
                filled.Push(DrawOpKind.Pop);
                filled.Push(DrawOpKind.Pop);
                Build(f, filled);
                Check(LayerRect(f, 1) == (8, 4, 32, 56), $"a clear: the clip's rect, {LayerRect(f, 1)}");
                Check(LayerRect(f, 2) == (8, 4, 1, 1), $"nothing: a pixel, {LayerRect(f, 2)}");

                // What makes something of transparent keeps the clip's rect: Src, and a matrix that adds alpha. One that does not, does not.
                foreach (var (name, open, clipRect) in ((string, Action<DrawList>, bool)[])
                [
                    ("Src", l => l.Push(DrawOpKind.PushBlendMode).Blend = BlendMode.Src, true),
                    ("a matrix adding alpha", l => Matrix(l, [1, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 1, 0.1f]), true),
                    ("a matrix adding colour, not alpha", l => Matrix(l, [1, 0, 0, 0, 0.5f, 0, 1, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 1, 0]), false),
                    ("Multiply", l => l.Push(DrawOpKind.PushBlendMode).Blend = BlendMode.Multiply, false),
                ])
                {
                    var list = Cleared(Rgba.Black);
                    list.Push(DrawOpKind.PushClip).Rect = new RectF(8, 8, 56, 56);
                    open(list);
                    Rect(list, new RectF(16, 16, 48, 48), white);
                    list.Push(DrawOpKind.Pop);
                    list.Push(DrawOpKind.Pop);
                    Build(f, list);
                    var want = clipRect ? (8, 8, 48, 48) : (15, 15, 34, 34);
                    Check(LayerRect(f, 1) == want, $"{name}: {LayerRect(f, 1)}, wanted {want}");
                }

                // Nested: the outer holds the inner's composite; the inner Multiply's copy reads the outer at the outer's rect.
                var nested = Cleared(Rgba.Black);
                Opacity(nested, 128);
                Rect(nested, new RectF(300, 200, 400, 260), white);
                nested.Push(DrawOpKind.PushBlendMode).Blend = BlendMode.Multiply;
                Rect(nested, new RectF(380, 240, 420, 300), white);
                nested.Push(DrawOpKind.Pop);
                nested.Push(DrawOpKind.Pop);
                GpuFrame.Build(f, nested, 1024, 512, NoTextures);
                Check(LayerRect(f, 2) == (379, 239, 42, 62), $"the inner: {LayerRect(f, 2)}");
                Check(LayerRect(f, 1) == (299, 199, 122, 102), $"the outer holds both: {LayerRect(f, 1)}");
                commands = GpuFrame.All<GpuCommand>(f.Commands);
                var copy = commands[Find(commands, GpuCommandKind.Copy)];
                Check((copy.Layer, copy.X, copy.Y, copy.W, copy.H) == (1, 379 - 299, 239 - 199, 42, 62), $"the copy reads the outer under the inner: ({copy.X}, {copy.Y})");
                SamplesWhatItsTargetHolds(f);

                // A group takes no target that another layer held while it was open: not its inner group's, nor its backdrop blur's.
                var holds = Cleared(Rgba.Black);
                Opacity(holds, 128);   // sized as the blur's source and its inner group: 64 × 64 and 128 × 128
                Rect(holds, new RectF(0, 0, 100, 100), white);
                Opacity(holds, 128);
                Rect(holds, new RectF(10, 10, 40, 40), white);
                holds.Push(DrawOpKind.Pop);
                Backdrop(holds, new PixelRect(0, 0, 100, 100), new RectF(10, 10, 90, 90), 2f);
                holds.Push(DrawOpKind.Pop);
                Opacity(holds, 128);   // a sibling after it: any target given back is free to it
                Rect(holds, new RectF(10, 10, 40, 40), white);
                holds.Push(DrawOpKind.Pop);
                GpuFrame.Build(f, holds, 256, 256, NoTextures);
                // Layers: the outer, the inner, the blur's two, the sibling.
                var layers = GpuFrame.All<GpuLayer>(f.Layers);
                Check(layers.Length == 5, $"five layers, {layers.Length}");
                for (int i = 1; i < 4; i++) Check(layers[i].Target != layers[0].Target, $"the outer group's target is not layer {i + 1}'s");
                Check(layers[4].Target == layers[1].Target, "the sibling takes the inner group's, given back before it opened");
                Check(GpuFrame.CountOf<GpuTarget>(f.Targets) == 4, $"four targets: the inner group's, the blur's two, the outer's; {GpuFrame.CountOf<GpuTarget>(f.Targets)}");
                SamplesWhatItsTargetHolds(f);
            }
            finally { GpuFrame.Release(f); }
        });

        run("GPU frame: a backdrop blur's result is drawn over its clip, cut in whole texels of the result, each pixel sampling the texel it did", () =>
        {
            var f = new GpuFrame();
            try
            {
                var list = Cleared(Rgba.Black);
                Rect(list, new RectF(0, 0, 800, 600), PaintSpec.Fill(new Rgba(255, 255, 255, 200)));
                Backdrop(list, new PixelRect(100, 100, 740, 500), new RectF(140, 140, 700, 460), 20f);
                GpuFrame.Build(f, list, 800, 600, NoTextures);
                var plan = GpuFrame.BlurPlanFor(20f, 640, 400, f.MaxTextureSize);
                int step = plan.Step;
                var s = GpuFrame.All<ShapeInstance>(f.Shapes)[^1];
                float ex0 = 100 - plan.Pad + step, ey0 = 100 - plan.Pad + step;
                Check(step == 8 && s.X0 <= 140 && s.X0 > 140 - step && s.Y0 <= 140 && s.Y0 > 140 - step && s.X1 >= 700 && s.X1 < 700 + step && s.Y1 >= 460 && s.Y1 < 460 + step,
                    $"the quad within a texel of the clip: ({s.X0}, {s.Y0}) to ({s.X1}, {s.Y1})");
                // The same map from px to texels as the whole extent's: texel 1 at ex0, Step px a texel; rows bottom up.
                Check(s.U0 == 1 + (s.X0 - ex0) / step && s.U1 - s.U0 == (s.X1 - s.X0) / step, $"across: u {s.U0} to {s.U1}");
                Check(s.V0 == plan.Height / step - 1 - (s.Y0 - ey0) / step && s.V0 - s.V1 == (s.Y1 - s.Y0) / step, $"down: v {s.V0} to {s.V1}");
            }
            finally { GpuFrame.Release(f); }
        });

        run("GPU frame: a steady frame of every layer and blur allocates nothing", () =>
        {
            var f = new GpuFrame();
            try
            {
                var list = EveryEffect(out var textures);
                for (int i = 0; i < 5; i++) GpuFrame.Build(f, list, 128, 96, textures);
                long before = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < 200; i++) GpuFrame.Build(f, list, 128, 96, textures);
                long drawn = GC.GetAllocatedBytesForCurrentThread() - before;
                Check(drawn == 0, $"building allocated {drawn} bytes over 200 frames");
            }
            finally { GpuFrame.Release(f); }
        });
    }

    // ── Helpers for layers ───────────────────────────────────────────────────

    // Walks the commands as the submit would, keeping which layer each target
    // holds (the last written into it), and checks that every draw, copy and
    // pass reads a layer its target still holds: a target is reused only
    // after the reads of the layer it held before.
    static void SamplesWhatItsTargetHolds(GpuFrame f)
    {
        var layers = GpuFrame.All<GpuLayer>(f.Layers);
        var batches = GpuFrame.All<GpuBatch>(f.Batches);
        var holds = new int[GpuFrame.CountOf<GpuTarget>(f.Targets)];
        int current = 0;
        foreach (var c in GpuFrame.All<GpuCommand>(f.Commands))
        {
            switch (c.Kind)
            {
                case GpuCommandKind.Target:
                    current = c.Layer;
                    if (current != 0) holds[layers[current - 1].Target] = current;
                    break;
                case GpuCommandKind.Copy:
                    if (c.Layer != 0) Check(holds[layers[c.Layer - 1].Target] == c.Layer, $"a copy reads layer {c.Layer}, gone from its target");
                    break;
                case GpuCommandKind.Blur:
                    Check(holds[layers[c.Layer - 1].Target] == c.Layer, $"a pass reads layer {c.Layer}, gone from its target");
                    Check(layers[c.To - 1].Target != layers[c.Layer - 1].Target, "a pass reads and writes one target");
                    holds[layers[c.To - 1].Target] = c.To;
                    break;
                case GpuCommandKind.Draw:
                    foreach (var b in batches.Slice(c.First, c.Count))
                        for (int i = 0; i < b.SlotCount; i++)
                        {
                            uint slot = b.Slots[i] & ~GpuTexture.NearestBit;
                            if ((slot & GpuTexture.RefKinds) != GpuTexture.RefLayer) continue;
                            int layer = (int)(slot & ~GpuTexture.RefKinds) + 1;
                            Check(holds[layers[layer - 1].Target] == layer, $"a draw samples layer {layer}, gone from its target");
                            Check(current == 0 || layers[current - 1].Target != layers[layer - 1].Target, "a draw samples the target it draws into");
                        }
                    break;
            }
        }
    }

    static (int, int, int, int) LayerRect(GpuFrame f, int layer)
    {
        var l = GpuFrame.All<GpuLayer>(f.Layers)[layer - 1];
        return (l.X, l.Y, l.W, l.H);
    }

    static (int, int) TargetSize(GpuFrame f, int layer)
    {
        var t = GpuFrame.All<GpuTarget>(f.Targets)[GpuFrame.All<GpuLayer>(f.Layers)[layer - 1].Target];
        return (t.Width, t.Height);
    }

    // The first command of the kind at or after from; -1 for none.
    static int Find(ReadOnlySpan<GpuCommand> commands, GpuCommandKind kind, int from = 0)
    {
        for (int i = from; i < commands.Length; i++) if (commands[i].Kind == kind) return i;
        return -1;
    }

    // The first row of the table run that command i reads: the latest UploadTable before it.
    static int RunOf(ReadOnlySpan<GpuCommand> commands, int i)
    {
        for (int k = i - 1; k >= 0; k--) if (commands[k].Kind == GpuCommandKind.UploadTable) return commands[k].Start;
        return 0;
    }

    static DrawList Moded(BlendMode mode)
    {
        var list = Cleared(new Rgba(200, 120, 40));
        list.Push(DrawOpKind.PushClip).Rect = new RectF(8, 8, 56, 56);
        list.Push(DrawOpKind.PushBlendMode).Blend = mode;
        Rect(list, new RectF(16, 16, 48, 48), PaintSpec.Fill(new Rgba(90, 200, 150, 160)));
        list.Push(DrawOpKind.Pop);
        list.Push(DrawOpKind.Pop);
        return list;
    }

    static DrawList Matrixed(float[] m)
    {
        var list = Cleared(new Rgba(30, 60, 90));
        Matrix(list, m);
        Rect(list, new RectF(16, 16, 48, 48), PaintSpec.Fill(new Rgba(200, 100, 50, 200)));
        list.Push(DrawOpKind.Pop);
        return list;
    }

    // Two backdrop blurs (one halved twice), an opacity group holding an
    // Overlay layer holding a matrix layer, and an image blur.
    static readonly VectorPath BlurredPath = KeptPath(p => { p.MoveTo(20, 70); p.CubicTo(40, 50, 60, 90, 100, 70); });

    static DrawList EveryEffect(out TextureTable<GpuTexture> textures)
    {
        textures = new TextureTable<GpuTexture>();
        var t = textures.Add(new GpuTexture { Name = 7, Format = TextureFormat.RGBA8, Kind = TextureKind.Static, Width = 8, Height = 8 });
        var list = Cleared(new Rgba(20, 40, 60));
        Rect(list, new RectF(10, 10, 60, 60), PaintSpec.Fill(new Rgba(200, 80, 40)));
        Backdrop(list, new PixelRect(0, 0, 80, 80), new RectF(20, 20, 70, 70), 3f);
        Backdrop(list, new PixelRect(40, 20, 128, 96), new RectF(50, 30, 120, 90), 17f);
        Opacity(list, 128);
        list.Push(DrawOpKind.PushBlendMode).Blend = BlendMode.Overlay;
        Rect(list, new RectF(30, 30, 90, 70), PaintSpec.Fill(new Rgba(90, 200, 150, 160)));
        Matrix(list, [0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 1, 0]);
        Rect(list, new RectF(40, 40, 80, 80), PaintSpec.Fill(new Rgba(250, 250, 10)));
        list.Push(DrawOpKind.Pop);
        list.Push(DrawOpKind.Pop);
        list.Push(DrawOpKind.Pop);
        ref var op = ref list.Push(DrawOpKind.Texture);
        (op.Texture, op.Rect, op.Paint, op.ImageBlurSigma) = (t, new RectF(90, 10, 110, 30), new PaintSpec { Color = Rgba.Black }, 2f);
        PathOp(list, BlurredPath, PaintSpec.Stroke(Rgba.White, 2)).MaskBlurSigma = 5f;
        return list;
    }

    static void Backdrop(DrawList list, PixelRect region, RectF rect, float sigma)
    {
        ref var op = ref list.Push(DrawOpKind.BackdropBlur);
        (op.Region, op.Rect, op.A) = (region, rect, sigma);
    }

    static void Matrix(DrawList list, float[] m)
    {
        int start = list.AddFloats(m);
        ref var op = ref list.Push(DrawOpKind.PushColorMatrix);
        (op.Start, op.Count) = (start, 20);
    }

    static void Opacity(DrawList list, byte alpha) => Matrix(list, [1, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, alpha / 255f, 0]);
}

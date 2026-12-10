using System.Numerics;
using Bibui.Core.Draw;

namespace Bibui.Gl;

// Layers and blur in the GPU frame (#144, section 10; #164): a group
// composited at an alpha, through a colour matrix or by a blend mode; a
// backdrop blur and an image blur as passes of the blur program. All of it is
// data: layers, the targets that hold them, commands (Target, Clear, Copy,
// Blur, Blend, Draw) and the frame table's rows (matrices and the blur's
// weights). Everything composites in sRGB values, premultiplied, as the rest
// of the frame does (#164: linear light for text only); a blur sums them.
internal sealed unsafe partial class GpuFrame
{
    // A blur halves its source until the Gaussian left is at most this, in texels: at most 12 taps either side.
    private const float MaxPassSigma = 4f;

    // ── Layers and their targets ─────────────────────────────────────────────

    // A layer standing for the device rect, held by a target of its size
    // taken now. Its index + 1 comes back. What is drawn before is flushed
    // first, so no draw not yet in a command samples the target's last layer.
    private int NewLayer(int x, int y, int w, int h)
    {
        Flush();
        IssueClear();
        int target = TakeTarget(w, h, _givenBack);
        ref var l = ref Layers.Push<GpuLayer>(1)[0];
        (l.X, l.Y, l.W, l.H, l.Target) = (x, y, w, h, target);
        return CountOf<GpuLayer>(Layers);
    }

    // A free target of the size rounded up to powers of two from 64 (the
    // submit's pool keeps targets by that size), given back by the time
    // _givenBack was since, or else a new one. Its index. A group's layer
    // takes its target at its pop, so it passes the count at its push: a
    // target given back after that held another layer while the group's
    // commands wrote into it.
    private int TakeTarget(int width, int height, int since)
    {
        int w = (int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(width, 64));
        int h = (int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(height, 64));
        var targets = All<GpuTarget>(Targets);
        int prev = 0;
        for (int t = _freeTarget; t != 0; t = targets[t - 1].NextFree)
        {
            ref var g = ref targets[t - 1];
            if (g.Width == w && g.Height == h && g.GivenBack <= since)
            {
                if (prev == 0) _freeTarget = g.NextFree;
                else targets[prev - 1].NextFree = g.NextFree;
                g.NextFree = 0;
                return t - 1;
            }
            prev = t;
        }
        ref var fresh = ref Targets.Push<GpuTarget>(1)[0];
        (fresh.Width, fresh.Height) = (w, h);
        return CountOf<GpuTarget>(Targets) - 1;
    }

    // The layer's last use is written: its target may hold another layer.
    private void GiveBack(int layer)
    {
        int target = All<GpuLayer>(Layers)[layer - 1].Target;
        ref var t = ref All<GpuTarget>(Targets)[target];
        (t.NextFree, t.GivenBack) = (_freeTarget, ++_givenBack);
        _freeTarget = target + 1;
    }

    // What is written from here on goes into the layer, whose rect is its view.
    private void TargetOf(int layer)
    {
        var l = All<GpuLayer>(Layers)[layer - 1];
        ref var c = ref Command(GpuCommandKind.Target);
        (c.Layer, c.X, c.Y, c.W, c.H) = (layer, l.X, l.Y, l.W, l.H);
    }

    // A group's layer, standing for the clip's device rect while it is open:
    // what is drawn to its pop goes into it, composited at the pop at the
    // alpha, through the colour matrix at matrix in the list's floats (-1:
    // none), by the mode. Its rect and its target are decided at the pop
    // (Fit), when what it holds is known.
    private void OpenLayer(byte alpha, BlendMode mode, int matrix)
    {
        var (fx, fy, fw, fh) = FramebufferRect();
        int x0 = Math.Max(fx, (int)MathF.Floor(_state.ClipX0)), y0 = Math.Max(fy, (int)MathF.Floor(_state.ClipY0));
        int x1 = Math.Min(fx + fw, (int)MathF.Ceiling(_state.ClipX1)), y1 = Math.Min(fy + fh, (int)MathF.Ceiling(_state.ClipY1));
        Flush();
        IssueClear();
        ref var l = ref Layers.Push<GpuLayer>(1)[0];
        (l.X, l.Y, l.W, l.H) = (x0, y0, Math.Max(1, x1 - x0), Math.Max(1, y1 - y0));
        (l.Alpha, l.Mode, l.HasMatrix, l.MatrixStart) = (alpha, mode, matrix >= 0, Math.Max(matrix, 0));
        (l.Opened, l.FirstCommand) = (_givenBack, CountOf<GpuCommand>(Commands));
        _state.Layer = CountOf<GpuLayer>(Layers);
        Target();
        Command(GpuCommandKind.Clear).Color = default;   // the whole layer, transparent
    }

    // A group's rect, now that what it holds is written: the bounds of what
    // its commands drew into it (their batches' bounds, which hold each
    // draw's antialiasing and blur reach, and the rects they filled with a
    // colour), in whole pixels, inside the rect it stood for while open.
    // Outside them the layer is transparent, which its composite leaves as
    // it was, unless the group's mode or matrix makes something of
    // transparent: Src replaces what is under it, and a matrix that adds
    // alpha makes it visible; those keep the open rect. The commands that
    // named the open rect are moved to the new one, and the layer takes a
    // target of its size that no layer used while it was open.
    private void Fit(int layer)
    {
        ref var l = ref All<GpuLayer>(Layers)[layer - 1];
        var commands = All<GpuCommand>(Commands)[l.FirstCommand..];
        int x0 = l.X, y0 = l.Y, x1 = l.X + l.W, y1 = l.Y + l.H;
        bool fromTransparent = l.Mode == BlendMode.Src || (l.HasMatrix && _list.Floats[l.MatrixStart + 19] > 0f);
        if (!fromTransparent)
        {
            // ---- the bounds of what is drawn into it ----
            float bx0 = float.MaxValue, by0 = float.MaxValue, bx1 = float.MinValue, by1 = float.MinValue;
            var batches = All<GpuBatch>(Batches);
            int into = 0;
            foreach (ref readonly var c in commands)
            {
                if (c.Kind == GpuCommandKind.Target) { into = c.Layer; continue; }
                if (into != layer) continue;
                if (c.Kind == GpuCommandKind.Draw)
                    foreach (ref readonly var b in batches.Slice(c.First, c.Count)) Union(b.X0, b.Y0, b.X1, b.Y1);
                else if (c.Kind == GpuCommandKind.Clear && c.Color.A != 0)
                {
                    if (c.W == 0) Union(x0, y0, x1, y1);
                    else Union(x0 + c.X, y0 + c.Y, x0 + c.X + c.W, y0 + c.Y + c.H);
                }
                else if (c.Kind == GpuCommandKind.Copy) Union(x0 + c.ToX, y0 + c.ToY, x0 + c.ToX + c.W, y0 + c.ToY + c.H);
            }
            (bx0, by0, bx1, by1) = (MathF.Max(bx0, x0), MathF.Max(by0, y0), MathF.Min(bx1, x1), MathF.Min(by1, y1));
            // Nothing drawn into it: a pixel of transparent at its corner.
            (x0, y0, x1, y1) = bx1 > bx0 && by1 > by0
                ? ((int)MathF.Floor(bx0), (int)MathF.Floor(by0), (int)MathF.Ceiling(bx1), (int)MathF.Ceiling(by1))
                : (x0, y0, x0 + 1, y0 + 1);

            void Union(float ux0, float uy0, float ux1, float uy1)
            {
                (bx0, by0) = (MathF.Min(bx0, ux0), MathF.Min(by0, uy0));
                (bx1, by1) = (MathF.Max(bx1, ux1), MathF.Max(by1, uy1));
            }
        }

        // ---- the commands that named the open rect ----
        int dx = x0 - l.X, dy = y0 - l.Y;
        if (dx != 0 || dy != 0 || x1 - x0 != l.W || y1 - y0 != l.H)
        {
            int into = 0;
            foreach (ref var c in commands)
            {
                if (c.Kind == GpuCommandKind.Target)
                {
                    into = c.Layer;
                    if (into == layer) (c.X, c.Y, c.W, c.H) = (x0, y0, x1 - x0, y1 - y0);
                }
                else if (c.Kind == GpuCommandKind.Clear && into == layer && c.W > 0) (c.X, c.Y) = (c.X - dx, c.Y - dy);
                else if (c.Kind == GpuCommandKind.Copy)
                {
                    if (c.Layer == layer) (c.X, c.Y) = (c.X - dx, c.Y - dy);
                    if (into == layer) (c.ToX, c.ToY) = (c.ToX - dx, c.ToY - dy);
                }
            }
        }
        (l.X, l.Y, l.W, l.H) = (x0, y0, x1 - x0, y1 - y0);
        l.Target = TakeTarget(l.W, l.H, l.Opened);
    }

    // Draws what the layer holds into the target below it, through the clip
    // below it: at its alpha and through its matrix, batched as SrcOver; by
    // another mode drawn alone with that mode's blend, from a copy of what is
    // under it when the mode reads it. Its target is then free again.
    private void CloseLayer(int layer)
    {
        Flush();
        IssueClear();
        Fit(layer);
        var l = All<GpuLayer>(Layers)[layer - 1];
        int under = 0;
        if (Replaces(l.Mode))
        {
            // What is under the layer, in the target below it, copied into a layer of its own.
            var (fx, fy, _, _) = FramebufferRect();
            under = NewLayer(l.X, l.Y, l.W, l.H);
            TargetOf(under);
            ref var copy = ref Command(GpuCommandKind.Copy);
            (copy.Layer, copy.X, copy.Y, copy.W, copy.H) = (_state.Layer, l.X - fx, l.Y - fy, l.W, l.H);
        }
        Target();
        if (TableFull(6)) TableReset();   // the matrix's rows and the clip's, in one run
        ushort matrix = l.HasMatrix ? MatrixRows(_list.Floats.Slice(l.MatrixStart, 20)) : (ushort)0;
        ushort clip = ClipRow();
        var blend = BlendOf(l.Mode);
        if (blend != GpuBlend.SrcOver) Command(GpuCommandKind.Blend).Blend = blend;
        Image(l.X, l.Y, l.X + l.W, l.Y + l.H, GpuTexture.RefLayer | (uint)(layer - 1) | GpuTexture.NearestBit,
            under == 0 ? 0 : GpuTexture.RefLayer | (uint)(under - 1) | GpuTexture.NearestBit,
            0, l.H, l.W, 0, clip, l.Alpha, (uint)l.Mode | (uint)matrix << 8);
        if (blend != GpuBlend.SrcOver)
        {
            Flush();
            Command(GpuCommandKind.Blend).Blend = GpuBlend.SrcOver;
        }
        GiveBack(layer);
        if (under != 0) GiveBack(under);
    }

    // The modes the rect program computes from a copy of what is under the
    // layer: Multiply's s·(1 − da) term and Overlay need the destination, and
    // Src replaces it, transparent included, through a clip's partial edge.
    // Screen and Plus are exact in fixed-function blending.
    private static bool Replaces(BlendMode mode) => mode is BlendMode.Multiply or BlendMode.Overlay or BlendMode.Src;

    private static GpuBlend BlendOf(BlendMode mode) => mode switch
    {
        BlendMode.SrcOver => GpuBlend.SrcOver,
        BlendMode.Screen => GpuBlend.Screen,
        BlendMode.Plus => GpuBlend.Plus,
        _ => GpuBlend.Replace,
    };

    // A colour matrix's 20 floats as five rows of the frame table: the r, g,
    // b and a rows' four coefficients each, then the four translations.
    private ushort MatrixRows(ReadOnlySpan<float> m)
    {
        ushort row = NewRows(5);
        for (int r = 0; r < 4; r++) Row((ushort)(row + r)) = new Vector4(m[5 * r], m[5 * r + 1], m[5 * r + 2], m[5 * r + 3]);
        Row((ushort)(row + 4)) = new Vector4(m[4], m[9], m[14], m[19]);
        return row;
    }

    private static bool Finite(ReadOnlySpan<float> m)
    {
        foreach (float f in m) if (!float.IsFinite(f)) return false;
        return true;
    }

    // An image instance of a layer (premultiplied, in sRGB values) over a
    // device rect, untransformed, its texels (u0, v0) at the top left to
    // (u1, v1); under, a second layer, is what is under it for a mode that
    // reads it. Extra holds the mode and the matrix's row.
    private void Image(float x0, float y0, float x1, float y1, uint texture, uint under, int u0, int v0, int u1, int v1,
        ushort clip, byte alpha, uint extra)
    {
        ref var batch = ref ShapeBatch(x0, y0, x1, y1, texture, under, out int slot, out int underSlot);
        ref var s = ref NewShape(ref batch);
        (s.X0, s.Y0, s.X1, s.Y1) = (x0, y0, x1, y1);
        s.Color = (uint)alpha << 24;
        s.Kind = (ushort)(GlShaders.KindImage | ((texture & GpuTexture.NearestBit) != 0 ? GlShaders.FlagNearest : 0) << 8);
        s.Clip = clip;
        s.Paint = (ushort)(slot | underSlot << 4 | GlShaders.FormatLayer << 8);
        (s.U0, s.V0, s.U1, s.V1) = ((ushort)u0, (ushort)v0, (ushort)u1, (ushort)v1);
        s.Extra = extra;
    }

    // ── Blur ─────────────────────────────────────────────────────────────────

    /// <summary>
    /// How a source of width × height texels is blurred by sigma texels: the
    /// zero plan (draw it plainly) for no sigma, or for an extent past the
    /// largest target. The box filters of the halvings add their own
    /// variance, (Step² − 1)/12, so the Gaussian after them is that much
    /// narrower: the whole is the sigma asked for.
    /// </summary>
    internal static BlurPlan BlurPlanFor(float sigma, int width, int height, int maxSize)
    {
        if (!(sigma > 0f) || !float.IsFinite(sigma) || width <= 0 || height <= 0) return default;
        sigma = MathF.Min(sigma, 532f);   // as the shadows cap it
        var p = new BlurPlan { Step = 1 };
        while (sigma / p.Step > MaxPassSigma) (p.Halvings, p.Step) = (p.Halvings + 1, p.Step * 2);
        // The reach of the Gaussian, and of the box and the outer texel of the halved result.
        p.Pad = RoundUp((int)MathF.Ceiling(3f * sigma) + 2 * p.Step, p.Step);
        p.Width = RoundUp(width + 2 * p.Pad, p.Step);
        p.Height = RoundUp(height + 2 * p.Pad, p.Step);
        float box = (p.Step * p.Step - 1) / 12f;
        p.Sigma = MathF.Sqrt(MathF.Max(sigma * sigma - box, 0f)) / p.Step;
        if (p.Width > maxSize || p.Height > maxSize) return default;
        return p;

        static int RoundUp(int v, int step) => (v + step - 1) / step * step;
    }

    // The Gaussian's weights for a pass, as rows of the frame table: each
    // texel's share of the Gaussian over its width (so a step's blur is the
    // Gaussian's CDF at every pixel), to three sigmas, summing to 1; then each
    // pair of neighbours either side as one linear fetch between them, an
    // (offset, weight) row. The centre tap's weight comes back.
    private float WeightRows(float sigma, out ushort first, out int count)
    {
        int reach = Math.Max(1, (int)MathF.Ceiling(3f * sigma));
        count = (reach + 1) / 2;
        first = NewRows(count);
        float total = Share(0, sigma);
        for (int i = 1; i <= reach; i++) total += 2f * Share(i, sigma);
        for (int k = 0; k < count; k++)
        {
            int i = 2 * k + 1;
            float a = Share(i, sigma), b = i + 1 <= reach ? Share(i + 1, sigma) : 0f;
            Row((ushort)(first + k)) = new Vector4((i * a + (i + 1) * b) / (a + b), (a + b) / total, 0f, 0f);
        }
        return Share(0, sigma) / total;

        static float Share(int i, float sigma) => (float)(Cdf((i + 0.5) / sigma) - Cdf((i - 0.5) / sigma));
    }

    // The standard normal's CDF, through erf to 1.5e-7 (Abramowitz and Stegun 7.1.26).
    private static double Cdf(double x)
    {
        double z = Math.Abs(x) / Math.Sqrt(2);
        double t = 1 / (1 + 0.3275911 * z);
        double erf = 1 - ((((1.061405429 * t - 1.453152027) * t + 1.421413741) * t - 0.284496736) * t + 0.254829592) * t * Math.Exp(-z * z);
        return 0.5 * (1 + (x < 0 ? -erf : erf));
    }

    /// <summary>
    /// Blurs the plan's extent of layer <paramref name="source"/> (the source
    /// inside it, nothing around it): halved by a box, then across and down,
    /// each pass from one layer into another. The layer holding the result
    /// comes back (index + 1), its extent over <see cref="BlurPlan.Step"/> in
    /// its first texels; the other is given back. Leaves no target drawn into:
    /// the caller writes a Target command next.
    /// </summary>
    private int Blur(int source, in BlurPlan plan)
    {
        float centre = WeightRows(plan.Sigma, out ushort first, out int count);
        int w = plan.Width, h = plan.Height;
        int other = NewLayer(0, 0, plan.Halvings > 0 ? w / 2 : w, plan.Halvings > 0 ? h / 2 : h);
        Uploads();   // the weights' rows, before the passes read them
        int from = source;
        for (int i = 0; i < plan.Halvings; i++)
        {
            Pass(from, other, w, h, new Vector4(0f, 0f, 2f, 1f), 0, 0);
            (from, other, w, h) = (other, from, w / 2, h / 2);
        }
        Pass(from, other, w, h, new Vector4(1f, 0f, 1f, centre), first, count);
        (from, other) = (other, from);
        Pass(from, other, w, h, new Vector4(0f, 1f, 1f, centre), first, count);
        (from, other) = (other, from);
        GiveBack(other);
        return from;
    }

    // One pass of the blur program from layer from's w × h texels into layer to.
    private void Pass(int from, int to, int w, int h, Vector4 pass, ushort first, int count)
    {
        ref var c = ref Command(GpuCommandKind.Blur);
        (c.Layer, c.To, c.W, c.H, c.Pass, c.First, c.Count) = (from, to, w, h, pass, first, count);
    }

    /// <summary>
    /// A backdrop blur (#144, section 10): what the window's framebuffer
    /// holds in the op's region (device px), blurred by sigma (A, scaled by
    /// the transform), drawn back moved by the transform's translation, inside
    /// the op's rect (snapped to whole pixels, an aliased clip) and the clip,
    /// SrcOver. What is drawn before it is drawn first. Beyond the region the
    /// source is transparent, as on the other renderers; inside a layer it
    /// still reads the window, as theirs read the surface.
    /// </summary>
    private void BackdropBlur(in DrawOp op)
    {
        var region = op.Region;
        int x0 = Math.Max(region.Left, 0), y0 = Math.Max(region.Top, 0);
        int x1 = Math.Min(region.Right, Width), y1 = Math.Min(region.Bottom, Height);
        if (x1 <= x0 || y1 <= y0) return;
        var plan = BlurPlanFor(op.A * _state.Scale, x1 - x0, y1 - y0, MaxTextureSize);
        if (plan.Step == 0) return;
        var r = op.Rect;
        var (cx0, cy0, cx1, cy1) = DeviceBounds(r.Left, r.Top, r.Right, r.Bottom, 0f);
        if (!float.IsFinite(cx0 + cy0 + cx1 + cy1)) return;
        cx0 = MathF.Max(MathF.Round(cx0), _state.ClipX0);
        cy0 = MathF.Max(MathF.Round(cy0), _state.ClipY0);
        cx1 = MathF.Min(MathF.Round(cx1), _state.ClipX1);
        cy1 = MathF.Min(MathF.Round(cy1), _state.ClipY1);
        // The result covers the extent less the halved result's outer texel, at the region's place moved by the translation.
        int dx = (int)MathF.Round(_state.Matrix.M31), dy = (int)MathF.Round(_state.Matrix.M32);
        int ex0 = x0 - plan.Pad + plan.Step + dx, ey0 = y0 - plan.Pad + plan.Step + dy;
        int ex1 = ex0 + plan.Width - 2 * plan.Step, ey1 = ey0 + plan.Height - 2 * plan.Step;
        if (MathF.Max(cx0, ex0) >= MathF.Min(cx1, ex1) || MathF.Max(cy0, ey0) >= MathF.Min(cy1, ey1)) return;

        // The region, pad texels in from the extent's top left, with nothing around it.
        int source = NewLayer(0, 0, plan.Width, plan.Height);
        TargetOf(source);
        Command(GpuCommandKind.Clear).Color = default;
        ref var copy = ref Command(GpuCommandKind.Copy);
        (copy.Layer, copy.X, copy.Y, copy.W, copy.H, copy.ToX, copy.ToY) = (0, x0, y0, x1 - x0, y1 - y0, plan.Pad, plan.Pad);
        int result = Blur(source, plan);
        Target();
        if (TableFull(1)) TableReset();
        ushort clip = NewRows(1);
        Row(clip) = new Vector4(cx0, cy0, cx1, cy1);
        // Only what the clip shows is drawn: the extent cut to it in whole
        // texels of the result, Step px each, so every pixel samples the
        // texel it did. A target's rows are bottom up.
        int rw = plan.Width / plan.Step, rh = plan.Height / plan.Step, step = plan.Step;
        int left = Math.Max(0, (int)MathF.Floor((cx0 - ex0) / step)), top = Math.Max(0, (int)MathF.Floor((cy0 - ey0) / step));
        int right = Math.Max(0, (int)MathF.Floor((ex1 - cx1) / step)), bottom = Math.Max(0, (int)MathF.Floor((ey1 - cy1) / step));
        Image(ex0 + left * step, ey0 + top * step, ex1 - right * step, ey1 - bottom * step, GpuTexture.RefLayer | (uint)(result - 1), 0,
            1 + left, rh - 1 - top, rw - 1 - right, 1 + bottom, clip, 255, 0);
        GiveBack(result);
    }

    /// <summary>
    /// A blur's source drawn from a texture (#144, section 10): its width ×
    /// height texels from (u0, v0), with the format's look (or through its
    /// table), into a layer, pad texels in from its top left, at one texel a
    /// texel and full alpha, then blurred. An image blur draws a whole
    /// texture; a path's mask blur its coverage cell, from the path page or
    /// the transient texture as A8 (white, its coverage as alpha). The layer
    /// holding the result comes back (index + 1), laid out as
    /// <see cref="Blur"/> says; the target drawn into before is drawn into
    /// again.
    /// </summary>
    private int BlurredTexture(in BlurPlan plan, int kind, uint source, uint table, int format, uint extra, int u0, int v0, int width, int height)
    {
        int target = NewLayer(0, 0, plan.Width, plan.Height);
        TargetOf(target);
        Command(GpuCommandKind.Clear).Color = default;
        float x0 = plan.Pad, y0 = plan.Pad;
        ref var batch = ref ShapeBatch(x0, y0, x0 + width, y0 + height, source, table, out int slot, out int tableSlot);
        ref var s = ref NewShape(ref batch);
        (s.X0, s.Y0, s.X1, s.Y1) = (x0, y0, x0 + width, y0 + height);
        s.Color = 0xFF000000u;   // full alpha: the paint's is applied where the result is drawn
        s.Kind = (ushort)kind;
        s.Paint = (ushort)(slot | tableSlot << 4 | format << 8);
        (s.U0, s.V0, s.U1, s.V1) = ((ushort)u0, (ushort)v0, (ushort)(u0 + width), (ushort)(v0 + height));
        s.Extra = extra;
        Flush();
        int result = Blur(target, plan);
        Target();
        return result;
    }
}

/// <summary>
/// How a blur of sigma is drawn (#144, section 10): halved
/// <see cref="Halvings"/> times by a box, so the Gaussian left is at most 4
/// texels, then blurred across and down. The source sits <see cref="Pad"/>
/// texels inside an extent of <see cref="Width"/> × <see cref="Height"/>
/// (multiples of <see cref="Step"/>) with nothing around it, so the blur
/// spreads into transparency, never past the extent. A value, made by
/// <see cref="GpuFrame.BlurPlanFor"/>; the zero plan
/// blurs nothing.
/// </summary>
internal struct BlurPlan
{
    public int Halvings;
    public int Step;                // 2^Halvings: source texels per texel of the blurred result
    public int Pad;                 // texels around the source: its reach, a multiple of Step
    public int Width, Height;       // the extent, in source texels
    public float Sigma;             // the Gaussian's sigma at the halved size, in its texels
}

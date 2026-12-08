using System.Numerics;
using Bibui.Core;
using Bibui.Core.Draw;
using Bibui.Stdlib;
using static Bibui.Gl.GlFunctions;

namespace Bibui.Raster.Gl;

// Layers and blur (#144, section 10): what a layer is composited with, and the
// blur program's passes for backdrop blur and image blur. Every target here is
// the renderer's pool's (GlRenderer.TakeTarget), RGBA8 sRGB, holding linear
// premultiplied colour; every weight and matrix is rows of the frame table.
public sealed unsafe partial class GlRenderer
{
    // The blur program and the vertex array its quad is drawn with (it reads no attribute): made by Make, deleted by Dispose.
    private uint _blurProgram, _blurArray;
    private int _blurPass, _blurTaps;               // u_pass and u_taps

    // A blur halves its source until the Gaussian left is at most this, in texels: at most 12 taps either side.
    private const float MaxPassSigma = 4f;

    private void MakeBlur(string version)
    {
        uint vs = Shader(GL_VERTEX_SHADER, version + GlShaders.Blur + "\n" + GlShaders.BlurVertex);
        uint fs = Shader(GL_FRAGMENT_SHADER, version + GlShaders.Blur + "\n" + GlShaders.BlurFragment);
        uint p = _gl.glCreateProgram();
        _gl.glAttachShader(p, vs);
        _gl.glAttachShader(p, fs);
        _gl.glLinkProgram(p);
        _gl.glDeleteShader(vs);
        _gl.glDeleteShader(fs);
        int ok;
        _gl.glGetProgramiv(p, GL_LINK_STATUS, &ok);
        if (ok == 0)
        {
            string log = Log(p, program: true);
            _gl.glDeleteProgram(p);
            throw new InvalidOperationException($"The GL renderer's blur program did not link: {log}");
        }
        _blurProgram = p;
        _gl.glUseProgram(p);
        _gl.glUniform1i(Uniform(p, "u_source\0"u8), 1);
        fixed (byte* block = "FrameTable\0"u8)
        {
            uint index = _gl.glGetUniformBlockIndex(p, block);
            if (index != GL_INVALID_INDEX) _gl.glUniformBlockBinding(p, index, 0);
        }
        _blurPass = Uniform(p, "u_pass\0"u8);
        _blurTaps = Uniform(p, "u_taps\0"u8);
        _gl.glUseProgram(0);
        uint a;
        _gl.glGenVertexArrays(1, &a);
        _blurArray = a;
    }

    private void DisposeBlur()
    {
        if (_blurProgram != 0) _gl.glDeleteProgram(_blurProgram);
        uint array = _blurArray;
        if (array != 0) _gl.glDeleteVertexArrays(1, &array);
        (_blurProgram, _blurArray) = (0, 0);
    }

    // ── Layers ───────────────────────────────────────────────────────────────

    // The modes the rect program computes from a copy of what is under the
    // layer: Multiply's s·(1 − da) term and Overlay need the destination, and
    // Src replaces it, transparent included, through a clip's partial edge.
    // Screen and Plus are exact in fixed-function blending (CloseLayer).
    private static bool Replaces(BlendMode mode) => mode is BlendMode.Multiply or BlendMode.Overlay or BlendMode.Src;

    // A colour matrix's 20 floats as five rows of the frame table: the r, g,
    // b and a rows' four coefficients each, then the four translations.
    private ushort MatrixRows(ReadOnlySpan<float> m)
    {
        ushort row = TableRows(5);
        var table = FrameList<Vector4>.Span(_table);
        for (int r = 0; r < 4; r++) table[row + r] = new Vector4(m[5 * r], m[5 * r + 1], m[5 * r + 2], m[5 * r + 3]);
        table[row + 4] = new Vector4(m[4], m[9], m[14], m[19]);
        return row;
    }

    // A matrix with no number in it composites nothing: dropped once, at the op (C6).
    private static bool Finite(ReadOnlySpan<float> m)
    {
        foreach (float f in m) if (!float.IsFinite(f)) return false;
        return true;
    }

    // An image instance of a target (linear, premultiplied colour) over a
    // device rect, untransformed, its texels (u0, v0) at the top left to
    // (u1, v1); under, a second target, is what is under it for a mode that
    // reads it. Extra holds the mode and the matrix's row.
    private void Image(float x0, float y0, float x1, float y1, uint texture, uint under, int u0, int v0, int u1, int v1,
        ushort clip, byte alpha, uint extra)
    {
        ref var batch = ref ShapeBatch(x0, y0, x1, y1, texture, under, out int slot, out int underSlot);
        var s = NewShape(ref batch);
        (s->X0, s->Y0, s->X1, s->Y1) = (x0, y0, x1, y1);
        s->Rx = s->Ry = s->Stroke = s->Soft = default;
        s->Color = (uint)alpha << 24;
        s->Kind = (ushort)(GlShaders.KindImage | ((texture & NearestBit) != 0 ? GlShaders.FlagNearest : 0) << 8);
        s->Clip = clip;
        s->Paint = (ushort)(slot | underSlot << 4 | GlShaders.FormatLayer << 8);
        s->Transform = 0;
        (s->U0, s->V0, s->U1, s->V1) = ((ushort)u0, (ushort)v0, (ushort)u1, (ushort)v1);
        s->Extra = extra;
    }

    // Copies the device rect (x, y, w, h) of a framebuffer covering the
    // device rect from into target t at (tx, ty), rows as GL keeps them
    // (bottom up), then binds the framebuffer drawn into now again.
    private void CopyFramebuffer(uint framebuffer, (int X, int Y, int W, int H) from, int x, int y, int w, int h, int t, int tx, int ty)
    {
        int gx = x - from.X, gy = from.H - (y - from.Y) - h;
        _gl.glBindFramebuffer(GL_READ_FRAMEBUFFER, framebuffer);
        _gl.glBindFramebuffer(GL_DRAW_FRAMEBUFFER, FrameList<RenderTarget>.Span(_targets)[t].Framebuffer);
        _gl.glBlitFramebuffer(gx, gy, gx + w, gy + h, tx, ty, tx + w, ty + h, GL_COLOR_BUFFER_BIT, GL_NEAREST);
        _gl.glBindFramebuffer(GL_FRAMEBUFFER, CurrentFramebuffer());
    }

    // A target back in the pool before the frame ends, its last use this frame.
    private void GiveBack(int t)
    {
        var targets = FrameList<RenderTarget>.Span(_targets);
        Dll.Remove(targets, ref _usedFirst, ref _usedLast, t);
        targets[t].LastFrame = _frame;
        Dll.PushBack(targets, ref _pooledFirst, ref _pooledLast, t);
    }

    private void ClearTarget(int t)
    {
        _gl.glBindFramebuffer(GL_FRAMEBUFFER, FrameList<RenderTarget>.Span(_targets)[t].Framebuffer);
        _gl.glClearColor(0f, 0f, 0f, 0f);
        _gl.glClear(GL_COLOR_BUFFER_BIT);
    }

    // ── Blur ─────────────────────────────────────────────────────────────────

    /// <summary>
    /// How a source of width × height texels is blurred by sigma texels: the
    /// zero plan (draw it plainly) for no sigma, or for an extent past the
    /// context's largest texture. The box filters of the halvings add their
    /// own variance, (Step² − 1)/12, so the Gaussian after them is that much
    /// narrower: the whole is the sigma asked for.
    /// </summary>
    private BlurPlan BlurPlanFor(float sigma, int width, int height)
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
        if (p.Width > _maxTextureSize || p.Height > _maxTextureSize) return default;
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
        first = TableRows(count);
        var table = FrameList<Vector4>.Span(_table);
        float total = Share(0, sigma);
        for (int i = 1; i <= reach; i++) total += 2f * Share(i, sigma);
        for (int k = 0; k < count; k++)
        {
            int i = 2 * k + 1;
            float a = Share(i, sigma), b = i + 1 <= reach ? Share(i + 1, sigma) : 0f;
            table[first + k] = new Vector4((i * a + (i + 1) * b) / (a + b), (a + b) / total, 0f, 0f);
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
    /// Blurs the plan's extent of target <paramref name="source"/> (the source
    /// inside it, nothing around it): halved by a box, then across and down,
    /// each pass from one target into another. Its result's target comes back,
    /// in use, the extent over <see cref="BlurPlan.Step"/> in its first texels;
    /// the other is given back. Called after a flush; binds no framebuffer
    /// again (the caller does).
    /// </summary>
    private int Blur(int source, in BlurPlan plan)
    {
        float centre = WeightRows(plan.Sigma, out ushort first, out int count);
        UploadTable();
        int w = plan.Width, h = plan.Height;
        int other = TakeTarget(plan.Halvings > 0 ? w / 2 : w, plan.Halvings > 0 ? h / 2 : h);
        _gl.glDisable(GL_BLEND);
        _gl.glUseProgram(_blurProgram);
        _gl.glBindVertexArray(_blurArray);
        _gl.glBindBufferBase(GL_UNIFORM_BUFFER, 0, _tableBuffer);
        _gl.glActiveTexture(GL_TEXTURE0 + 1);
        _gl.glBindSampler(1, _linear);
        int from = source;
        for (int i = 0; i < plan.Halvings; i++)
        {
            Pass(from, other, w, h, w / 2, h / 2, 0f, 0f, 2f, 1f, 0, 0);
            (from, other, w, h) = (other, from, w / 2, h / 2);
        }
        Pass(from, other, w, h, w, h, 1f, 0f, 1f, centre, first, count);
        (from, other) = (other, from);
        Pass(from, other, w, h, w, h, 0f, 1f, 1f, centre, first, count);
        (from, other) = (other, from);
        _gl.glEnable(GL_BLEND);
        GiveBack(other);
        return from;
    }

    // One pass of the blur program from target from's w × h texels into target to's dw × dh.
    private void Pass(int from, int to, int w, int h, int dw, int dh, float dx, float dy, float scale, float centre, int first, int count)
    {
        var targets = FrameList<RenderTarget>.Span(_targets);
        _gl.glBindFramebuffer(GL_FRAMEBUFFER, targets[to].Framebuffer);
        _gl.glViewport(0, 0, dw, dh);
        _gl.glBindTexture(GL_TEXTURE_2D, targets[from].Texture);
        _gl.glUniform4f(_blurPass, dx, dy, scale, centre);
        _gl.glUniform4f(_blurTaps, first, count, w, h);
        _gl.glDrawArraysInstanced(GL_TRIANGLE_STRIP, 0, 4, 1);
        Draws++;
        BlurPasses++;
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
        int x1 = Math.Min(region.Right, _target.Width), y1 = Math.Min(region.Bottom, _target.Height);
        if (x1 <= x0 || y1 <= y0) return;
        var plan = BlurPlanFor(op.A * _state.Scale, x1 - x0, y1 - y0);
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

        Flush();
        IssueClear();
        int source = TakeTarget(plan.Width, plan.Height);
        ClearTarget(source);
        // The region at pad texels in from the extent's top left; a target's rows are bottom up.
        CopyFramebuffer(_target.Framebuffer, (0, 0, _target.Width, _target.Height), x0, y0, x1 - x0, y1 - y0,
            source, plan.Pad, plan.Height - plan.Pad - (y1 - y0));
        int result = Blur(source, plan);
        BindFramebuffer();
        if (TableFull(1)) TableReset();
        ushort clip = TableRows(1);
        FrameList<Vector4>.Span(_table)[clip] = new Vector4(cx0, cy0, cx1, cy1);
        int rw = plan.Width / plan.Step, rh = plan.Height / plan.Step;
        Image(ex0, ey0, ex1, ey1, FrameList<RenderTarget>.Span(_targets)[result].Texture, 0, 1, rh - 1, rw - 1, 1, clip, 255, 0);
        GiveBack(result);
    }

    /// <summary>
    /// An image blur's source (#144, section 10): the texture drawn with its
    /// look (or through its table) into a pooled target, pad texels in from
    /// its top left, at one texel a texel and full alpha, then blurred. The
    /// result's target comes back in use, laid out as <see cref="Blur"/>
    /// says; the framebuffer drawn into before is bound again.
    /// </summary>
    private int BlurredTexture(in BlurPlan plan, int kind, uint source, uint table, int format, uint extra, int width, int height)
    {
        Flush();
        IssueClear();
        int target = TakeTarget(plan.Width, plan.Height);
        ClearTarget(target);
        // Drawn into as a framebuffer of the extent's device size; the clear left it bound.
        _gl.glViewport(0, 0, plan.Width, plan.Height);
        _view = new Vector4(0, 0, plan.Width, plan.Height);
        _viewGen++;
        float x0 = plan.Pad, y0 = plan.Pad;
        ref var batch = ref ShapeBatch(x0, y0, x0 + width, y0 + height, source, table, out int slot, out int tableSlot);
        var s = NewShape(ref batch);
        (s->X0, s->Y0, s->X1, s->Y1) = (x0, y0, x0 + width, y0 + height);
        s->Rx = s->Ry = s->Stroke = s->Soft = default;
        s->Color = 0xFF000000u;
        s->Kind = (ushort)kind;
        s->Clip = 0;
        s->Paint = (ushort)(slot | tableSlot << 4 | format << 8);
        s->Transform = 0;
        (s->U0, s->V0, s->U1, s->V1) = (0, 0, (ushort)width, (ushort)height);
        s->Extra = extra;
        Flush();
        int result = Blur(target, plan);
        BindFramebuffer();
        return result;
    }
}

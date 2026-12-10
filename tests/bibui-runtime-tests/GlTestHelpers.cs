using Bibui.Core;
using Bibui.Core.Draw;
using Bibui.Gl;

/// <summary>
/// What the GL renderer's pixel tests share (#164): the context and framebuffer
/// with no window (<see cref="GlHarness"/>, opened or reported missing), a
/// cleared list and a rect, reading coverage back, the Gaussian's CDF, and
/// <see cref="Check"/>. Compiled into the runtime tests and into
/// tests/gl-pixel-tests, as GlHarness.cs is: shared, not copied.
/// </summary>
static partial class GlRendererTests
{
    static GlHarness? Open(int width, int height)
    {
        var h = GlHarness.Open(width, height);
        if (h is null) Console.WriteLine("         (no EGL with OpenGL ES 3 on this machine: not run)");
        return h;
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

    // A pixel's coverage of white over black: everything but text blends in sRGB values.
    static double Coverage(byte[] rgba, int width, int x, int y) => rgba[(y * width + x) * 4] / 255.0;

    // A byte's step: what reading back can be off by.
    internal static double Quantum(double v) => 1.0 / 255;

    static bool AllAre(byte[] rgba, byte r, byte g, byte b)
    {
        for (int i = 0; i < rgba.Length; i += 4)
            if (rgba[i] != r || rgba[i + 1] != g || rgba[i + 2] != b) return false;
        return true;
    }

    static bool Is(byte[] rgba, int width, int x, int y, byte r, byte g, byte b) => Near(rgba, width, x, y, r, g, b, 0);

    static bool Near(byte[] rgba, int width, int x, int y, int r, int g, int b, int tolerance)
    {
        int i = (y * width + x) * 4;
        return Math.Abs(rgba[i] - r) <= tolerance && Math.Abs(rgba[i + 1] - g) <= tolerance && Math.Abs(rgba[i + 2] - b) <= tolerance;
    }

    // The share of pixel (x, y) inside the rounded rect, by 32 × 32 samples.
    static double RoundedRectArea(int px, int py, float x0, float y0, float x1, float y1, float radius)
    {
        radius = Math.Min(radius, Math.Min(x1 - x0, y1 - y0) / 2);
        int inside = 0;
        for (int sy = 0; sy < 32; sy++)
            for (int sx = 0; sx < 32; sx++)
            {
                float x = px + (sx + 0.5f) / 32, y = py + (sy + 0.5f) / 32;
                if (x < x0 || x > x1 || y < y0 || y > y1) continue;
                float cx = Math.Clamp(x, x0 + radius, x1 - radius), cy = Math.Clamp(y, y0 + radius, y1 - radius);
                if ((x - cx) * (x - cx) + (y - cy) * (y - cy) <= radius * radius) inside++;
            }
        return inside / 1024.0;
    }

    // erf, to 1.5e-7 (Abramowitz and Stegun 7.1.26).
    static double Erf(double x)
    {
        double s = Math.Sign(x);
        x = Math.Abs(x);
        double t = 1 / (1 + 0.3275911 * x);
        double y = 1 - ((((1.061405429 * t - 1.453152027) * t + 1.421413741) * t - 0.284496736) * t + 0.254829592) * t * Math.Exp(-x * x);
        return s * y;
    }

    static void Check(bool value, string message)
    {
        if (!value) throw new Exception(message);
    }

    // The standard normal's CDF.
    internal static double Cdf(double x) => 0.5 * (1 + Erf(x / Math.Sqrt(2)));
}

// Canvas.DrawA8 blends a glyph in linear light (#144's text policy), as an sRGB
// framebuffer does. The reference is the sRGB transfer in doubles: decode,
// blend, encode.
using Bibui.Raster.Managed;

static class LinearBlendTests
{
    static void Assert(bool cond, string msg)
    {
        if (!cond) throw new Exception(msg);
    }

    static double Decode(uint v) { double c = v / 255.0; return c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4); }
    static double Encode(double l) => 255.0 * (l <= 0.0031308 ? l * 12.92 : 1.055 * Math.Pow(l, 1 / 2.4) - 0.055);

    // Every 8-bit value comes back from linear light as itself: a channel a
    // glyph does not cover is left as it was, and one it covers wholly is the colour.
    public static void SrgbRoundTripsEveryValue()
    {
        for (int v = 0; v < 256; v++)
        {
            int back = Srgb.FromLinear[(Srgb.ToLinear[v] * 255 + 128) >> 8];
            Assert(back == v, $"{v} came back as {back}");
        }
    }

    // Random colours, coverages and opaque grounds, in both pixel orders: each
    // channel is within 1.25 levels of the blend done in doubles (linear light
    // is 12 bits, as the design's 4096-entry table has it: among the darkest
    // values a linear step is most of a level, and it is rounded twice), and
    // the pixel stays opaque.
    public static void DrawA8BlendsOpaquePixelsInLinearLight()
    {
        var rng = new Random(11);
        for (int trial = 0; trial < 20000; trial++)
        {
            uint dst = 0xFF000000 | (uint)rng.Next(0x1000000);
            uint color = (uint)rng.Next(1, 256) << 24 | (uint)rng.Next(0x1000000);
            byte k = (byte)rng.Next(1, 256);
            var order = rng.Next(2) == 1 ? PixelOrder.Rgba8888 : PixelOrder.Bgra8888;
            var s = new Surface(1, 1, order);
            var c = new Canvas(s);
            c.Clear(dst);
            c.DrawA8([k], 1, 1, 0, 0, color);
            uint got = s.GetPixelArgb(0, 0);
            Assert(got >> 24 == 255, $"trial {trial}: {got:X8} is not opaque");
            double a = (color >> 24) / 255.0 * k / 255.0;
            for (int shift = 0; shift < 24; shift += 8)
            {
                double want = Encode(Decode(color >> shift & 0xFF) * a + Decode(dst >> shift & 0xFF) * (1 - a));
                uint have = got >> shift & 0xFF;
                Assert(Math.Abs(have - want) <= 1.25, $"trial {trial}: {color:X8} at {k} over {dst:X8}, channel {shift / 8}: {have}, want {want:0.00}");
            }
        }
    }

    // The same coverage is the same light on either ground: white over black and
    // black over white at coverage k sum to one in linear light, which a blend
    // in sRGB values (white at 50% over black is 128, 22% of the light) does not.
    public static void DarkAndLightGroundsGetTheSameWeight()
    {
        for (int k = 1; k < 255; k++)
        {
            var light = new Surface(1, 1);
            var lc = new Canvas(light);
            lc.Clear(0xFFFFFFFF);
            lc.DrawA8([(byte)k], 1, 1, 0, 0, 0xFF000000);
            var dark = new Surface(1, 1);
            var dc = new Canvas(dark);
            dc.Clear(0xFF000000);
            dc.DrawA8([(byte)k], 1, 1, 0, 0, 0xFFFFFFFF);
            double sum = Decode(light.GetPixelArgb(0, 0) & 0xFF) + Decode(dark.GetPixelArgb(0, 0) & 0xFF);
            Assert(Math.Abs(sum - 1) < 0.01, $"coverage {k}: the two grounds sum to {sum:0.000} in linear light");
        }
    }

    // Full coverage of an opaque colour is the colour; no coverage leaves the pixel.
    public static void FullAndNoCoverage()
    {
        var s = new Surface(2, 1);
        var c = new Canvas(s);
        c.Clear(0xFF336699);
        c.DrawA8([255, 0], 2, 1, 0, 0, 0xFFC08040);
        Assert(s.GetPixelArgb(0, 0) == 0xFFC08040, $"full: {s.GetPixelArgb(0, 0):X8}");
        Assert(s.GetPixelArgb(1, 0) == 0xFF336699, $"none: {s.GetPixelArgb(1, 0):X8}");
    }

    // Over a pixel that is not opaque the glyph blends in sRGB values, premultiplied:
    // the layer is composited again later, in sRGB values.
    public static void TranslucentPixelsBlendInSrgbValues()
    {
        var s = new Surface(1, 1);
        var c = new Canvas(s);
        c.Clear(0x00000000);
        c.DrawA8([128], 1, 1, 0, 0, 0xFFFFFFFF);
        uint px = s.GetPixel(0, 0);
        Assert(px == 0x80808080, $"white at 128 over transparent: {px:X8}, the premultiplied 50% white");
    }
}

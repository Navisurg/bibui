namespace BibuiBench;

/// <summary>
/// Two pictures of one size compared: SSIM over their luma, and how many
/// colour channels differ at all and by how much at most. RGBA8, rows
/// <c>stride</c> bytes apart. The gallery's diff (Tools.Diff) and
/// tests/gl-pixel-tests use it; the latter compiles this file in.
/// </summary>
internal static class Compare
{
    /// <summary>
    /// SSIM: the mean over 8×8 windows of the luma, with the usual constants.
    /// 1 is the same picture.
    /// </summary>
    public static double Ssim(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, int width, int height, int stride)
    {
        var la = Luma(a, width, height, stride);
        var lb = Luma(b, width, height, stride);
        const double C1 = 6.5025, C2 = 58.5225;   // (0.01·255)², (0.03·255)²
        double total = 0;
        int windows = 0;
        for (int y0 = 0; y0 + 8 <= height; y0 += 8)
            for (int x0 = 0; x0 + 8 <= width; x0 += 8)
            {
                double ma = 0, mb = 0, va = 0, vb = 0, cov = 0;
                for (int y = y0; y < y0 + 8; y++) for (int x = x0; x < x0 + 8; x++) { ma += la[y * width + x]; mb += lb[y * width + x]; }
                ma /= 64; mb /= 64;
                for (int y = y0; y < y0 + 8; y++)
                    for (int x = x0; x < x0 + 8; x++)
                    {
                        double da = la[y * width + x] - ma, db = lb[y * width + x] - mb;
                        va += da * da; vb += db * db; cov += da * db;
                    }
                va /= 63; vb /= 63; cov /= 63;
                total += (2 * ma * mb + C1) * (2 * cov + C2) / ((ma * ma + mb * mb + C1) * (va + vb + C2));
                windows++;
            }
        return windows == 0 ? 1 : total / windows;
    }

    /// <summary>The share of colour channels (alpha left out) that differ at all, 0 to 1, and the largest difference: SSIM forgives what is small.</summary>
    public static (double Share, int Most) Differing(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        int differ = 0, most = 0;
        for (int i = 0; i < a.Length; i++)
        {
            int d = Math.Abs(a[i] - b[i]);
            if (d > most) most = d;
            if (d != 0 && (i & 3) != 3) differ++;
        }
        return (a.Length == 0 ? 0 : (double)differ / (a.Length / 4 * 3), most);
    }

    private static float[] Luma(ReadOnlySpan<byte> p, int width, int height, int stride)
    {
        var l = new float[width * height];
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                int i = y * stride + x * 4;
                l[y * width + x] = 0.299f * p[i] + 0.587f * p[i + 1] + 0.114f * p[i + 2];
            }
        return l;
    }
}

using System.Diagnostics;
using System.Globalization;
using Bibui.Core.Draw;
using Bibui.Text;

namespace BibuiBench;

/// <summary>
/// A glyph cell as an atlas would key it: the face, the size in device px, the
/// glyph, and the quarter-pixel x phase it lands on.
/// </summary>
internal readonly record struct CellKey(int Face, float Size, ushort Glyph, byte Phase);

/// <summary>
/// One scene's per-frame measures: an array per measure, one slot per measured
/// frame, made before the first frame. Times are Stopwatch ticks, GPU time ns.
/// <see cref="Frames"/> is the arrays' length until a run that stops on time
/// (unpaced) sets it to the frames it measured; the rest of each array is unused.
/// The two sets are the cells drawn so far and this frame's; made with room
/// for a scene's cells, they grow outside the timed steps if a scene has more.
/// Area sums the cells' rasters, each with a pixel of padding, as first seen.
/// </summary>
internal sealed class Measures(int frames)
{
    public int Frames = frames;
    public readonly long[] Wait = new long[frames], Build = new long[frames], Draw = new long[frames],
        Present = new long[frames], Swap = new long[frames], Cpu = new long[frames], Interval = new long[frames],
        Alloc = new long[frames], Gpu = new long[frames], Glyphs = new long[frames], Runs = new long[frames],
        NewCells = new long[frames], FrameCells = new long[frames];
    public readonly HashSet<CellKey> Seen = new(1 << 16), FrameSeen = new(1 << 12);
    public long Area;
    public long WallTicks, RssWarmKiB, RssEndKiB, HwmKiB;
    public int Gc0, Gcs;
}

/// <summary>Which glyph cells a frame draws, from its draw list, as a renderer with an unbounded atlas would see them.</summary>
internal static class Glyphs
{
    /// <summary>
    /// A frame's glyph entries, the runs a renderer that groups them by strike
    /// and colour draws (as the Skia renderer does), and the cells: each
    /// entry's face, device size, glyph and phase, from its glyph node.
    /// </summary>
    public static void Count(DrawList list, Measures m, int frame)
    {
        m.FrameSeen.Clear();
        long glyphs = 0, runs = 0, misses = 0;
        if (list.Fonts is not { } fonts) return;
        foreach (ref readonly var op in list.Ops)
        {
            if (op.Kind != DrawOpKind.Glyphs) continue;
            var entries = list.GlyphEntries.Slice(op.Start, op.Count);
            glyphs += entries.Length;
            for (int g = 0; g < entries.Length; g++)
            {
                var e = entries[g];
                var node = TextLayer.GlyphNodeOf(fonts, e.Glyph);
                if (g == 0 || node.Strike != TextLayer.GlyphNodeOf(fonts, entries[g - 1].Glyph).Strike || e.Color != entries[g - 1].Color) runs++;
                var key = new CellKey(TextLayer.FaceOfGlyph(fonts, e.Glyph)!.Id, TextLayer.StrikeOfGlyph(fonts, e.Glyph).Size, node.Glyph, node.Phase);
                m.FrameSeen.Add(key);
                if (!m.Seen.Add(key)) continue;
                misses++;
                var box = TextLayer.GlyphBoxOf(fonts, e.Glyph);
                if (box.Format != GlyphFormat.Empty) m.Area += (box.Width + 1L) * (box.Height + 1L);
            }
        }
        (m.Glyphs[frame], m.Runs[frame], m.NewCells[frame], m.FrameCells[frame]) = (glyphs, runs, misses, m.FrameSeen.Count);
    }
}

/// <summary>A run's results: one row per scene and measure, printed as text and written as CSV for <see cref="Compare"/>.</summary>
internal sealed class Report(HostKind host)
{
    private readonly record struct Row(string Scene, string Metric, string Unit, double Median, double P95, double P99, double Mean, double Max);
    private readonly List<Row> _rows = [];

    /// <summary>
    /// A scene's rows. <paramref name="glyphCells"/>: the glyph and cell counts
    /// were taken (the windowed run takes them between frames; the unpaced run
    /// does not, as they would idle the GPU between frames).
    /// </summary>
    public void Add(SceneKind scene, Measures m, Host h, bool glyphCells = true)
    {
        string s = scene.ToString();
        double ms = 1000.0 / Stopwatch.Frequency;
        long[] F(long[] a) => a.Length == m.Frames ? a : a[..m.Frames];
        Series(s, "cpu", "ms", F(m.Cpu), ms);
        Series(s, "build", "ms", F(m.Build), ms);
        Series(s, "draw", "ms", F(m.Draw), ms);
        Series(s, "present", "ms", F(m.Present), ms);
        Series(s, "swap", "ms", F(m.Swap), ms);
        Series(s, "wait", "ms", F(m.Wait), ms);
        Series(s, "interval", "ms", F(m.Interval), ms);
        Series(s, "gpu", "ms", F(m.Gpu), 1e-6);
        Series(s, "alloc", "bytes", F(m.Alloc), 1);
        double wall = m.WallTicks / (double)Stopwatch.Frequency;
        Scalar(s, "wall", "s", wall);
        Scalar(s, "fps", "1/s", m.Frames / wall);
        if (glyphCells)
        {
            Series(s, "glyphs", "count", F(m.Glyphs), 1);
            Series(s, "runs", "count", F(m.Runs), 1);
            Series(s, "cells_new", "count", F(m.NewCells), 1);
            Series(s, "cells_frame", "count", F(m.FrameCells), 1);
            long glyphs = 0, misses = 0;
            for (int i = 0; i < m.Frames; i++) { glyphs += m.Glyphs[i]; misses += m.NewCells[i]; }
            Scalar(s, "hit_rate", "%", glyphs == 0 ? 0 : 100.0 * (glyphs - misses) / glyphs);
            Scalar(s, "cells_total", "count", m.Seen.Count);
            Scalar(s, "cells_area", "kpx", m.Area / 1000.0);
        }
        Scalar(s, "rss_warm", "MiB", m.RssWarmKiB / 1024.0);
        Scalar(s, "rss_end", "MiB", m.RssEndKiB / 1024.0);
        Scalar(s, "rss_peak", "MiB", m.HwmKiB / 1024.0);
        Scalar(s, "gc0", "count", m.Gcs);
        Console.WriteLine($"  {s}: {m.Frames} frames, {wall:0.0} s, cpu p50 {Pct(F(m.Cpu), 50) * ms:0.000} ms, gpu p50 {Pct(F(m.Gpu), 50) * 1e-6:0.000} ms");
    }

    public void Scalar(string scene, string metric, string unit, double v) => _rows.Add(new(scene, metric, unit, v, v, v, v, v));

    private void Series(string scene, string metric, string unit, long[] values, double scale)
    {
        double sum = 0, max = 0;
        foreach (long v in values) { sum += v; max = Math.Max(max, v); }
        _rows.Add(new(scene, metric, unit, Pct(values, 50) * scale, Pct(values, 95) * scale, Pct(values, 99) * scale,
            values.Length == 0 ? 0 : sum / values.Length * scale, max * scale));
    }

    // The nearest-rank percentile of a copy.
    private static double Pct(long[] values, int p)
    {
        if (values.Length == 0) return 0;
        var sorted = (long[])values.Clone();
        Array.Sort(sorted);
        return sorted[Math.Clamp((int)Math.Ceiling(p / 100.0 * sorted.Length) - 1, 0, sorted.Length - 1)];
    }

    /// <summary>
    /// The unpaced run's summary, a line a scene: frames drawn, frames a
    /// second, CPU and GPU ms per frame (p50, p95), bytes allocated per frame
    /// (p50, mean), and the text drawn in MB/s where the scene streams text.
    /// </summary>
    public void PrintUnpaced()
    {
        Console.WriteLine($"{"scene",-11} {"frames",8} {"fps",8} {"cpu p50",8} {"cpu p95",8} {"gpu p50",8} {"gpu p95",8} {"alloc p50",9} {"mean",8} {"text MB/s",9}");
        string scene = "";
        double frames = 0, fps = 0, cpu = 0, cpu95 = 0, gpu = 0, gpu95 = 0, alloc = 0, allocMean = 0, text = -1;
        foreach (var r in _rows)
        {
            if (r.Scene != scene)
            {
                if (scene.Length > 0) Line();
                (scene, text) = (r.Scene, -1);
            }
            switch (r.Metric)
            {
                case "frames": frames = r.Median; break;
                case "fps": fps = r.Median; break;
                case "cpu": (cpu, cpu95) = (r.Median, r.P95); break;
                case "gpu": (gpu, gpu95) = (r.Median, r.P95); break;
                case "alloc": (alloc, allocMean) = (r.Median, r.Mean); break;
                case "text": text = r.Median; break;
            }
        }
        if (scene.Length > 0) Line();

        void Line() => Console.WriteLine($"{scene,-11} {frames,8:0} {fps,8:0} {cpu,8:0.000} {cpu95,8:0.000} {gpu,8:0.000} {gpu95,8:0.000} {alloc,9:0} {allocMean,8:0} {(text < 0 ? "" : text.ToString("0.0", CultureInfo.InvariantCulture)),9}");
    }

    public void Print()
    {
        Console.WriteLine($"{"scene",-11} {"metric",-12} {"unit",-6} {"median",10} {"p95",10} {"p99",10} {"mean",10} {"max",10}");
        foreach (var r in _rows)
            Console.WriteLine($"{r.Scene,-11} {r.Metric,-12} {r.Unit,-6} {r.Median,10:0.###} {r.P95,10:0.###} {r.P99,10:0.###} {r.Mean,10:0.###} {r.Max,10:0.###}");
    }

    public void WriteCsv(string path)
    {
        using var w = new StreamWriter(path);
        w.WriteLine("host,scene,metric,unit,median,p95,p99,mean,max");
        foreach (var r in _rows)
            w.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{host},{r.Scene},{r.Metric},{r.Unit},{r.Median:0.######},{r.P95:0.######},{r.P99:0.######},{r.Mean:0.######},{r.Max:0.######}"));
    }

    /// <summary>Each measure of <paramref name="newer"/> against <paramref name="baseline"/>: the median and p95, and their change in percent.</summary>
    public static int Compare(string baseline, string newer)
    {
        var a = Read(baseline);
        Console.WriteLine($"{"scene",-11} {"metric",-12} {"unit",-6} {"base p50",10} {"new p50",10} {"Δ p50",8} {"base p95",10} {"new p95",10} {"Δ p95",8}");
        foreach (var (key, n) in Read(newer))
        {
            if (!a.TryGetValue(key, out var b)) continue;
            Console.WriteLine($"{key.Scene,-11} {key.Metric,-12} {n.Unit,-6} {b.Median,10:0.###} {n.Median,10:0.###} {Change(b.Median, n.Median),8} {b.P95,10:0.###} {n.P95,10:0.###} {Change(b.P95, n.P95),8}");
        }
        return 0;
    }

    private static string Change(double from, double to) => from == 0 ? (to == 0 ? "0%" : "new") : $"{(to - from) / from * 100:+0.0;-0.0;0}%";

    private static Dictionary<(string Scene, string Metric), Row> Read(string path)
    {
        var rows = new Dictionary<(string, string), Row>();
        bool header = true;
        foreach (var line in File.ReadLines(path))
        {
            if (header) { header = false; continue; }
            var f = line.Split(',');
            double D(int i) => double.Parse(f[i], CultureInfo.InvariantCulture);
            rows[(f[1], f[2])] = new Row(f[1], f[2], f[3], D(4), D(5), D(6), D(7), D(8));
        }
        return rows;
    }
}

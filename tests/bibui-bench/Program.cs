// bibui-bench: bibui's own benchmark runner (#144). Text scenes in a real
// window, timed frame by frame; the component gallery's pages read back from the
// window; #112's quality measures. No benchmark library.
//
//   bibui-bench run --host wayland|silk|wayland-managed|silkgl [--scene a,b] [--frames N] [--warmup N] [--mb N] [--out DIR]
//   bibui-bench compare BASE.csv NEW.csv
//   bibui-bench gallery --host wayland|silk|wayland-managed --out DIR   every gallery page, read back from the window
//   bibui-bench diff DIR_A DIR_B [--threshold 0.98]          SSIM per page between two gallery runs
//   bibui-bench quality --host wayland|silk|wayland-managed --out DIR  #112's pairs and stems, dark and light
//
// Hosts: wayland is Bibui.App.Wayland (the GL renderer); silk is Bibui.App.SilkSkiaGl;
// wayland-managed is the managed rasterizer on the Wayland window, what Bibui.App.Wayland
// was before the GL renderer; silkgl is the GL renderer on Silk's GL 3.3 context.
//   bibui-bench policy --out DIR                             the same, for text policies drawn on the CPU
//
// The window floats at --width x --height logical px (default 1280x800) on
// an empty Hyprland workspace that a monitor shows; a Wayland window draws
// only while its workspace is shown. Release builds only: dotnet run -c Release --project tests/bibui-bench -- ...

using System.Diagnostics;
using BibuiBench;
using Bibui.Core.Runtime;
using Bibui.Core.Theming;

var opt = Options.Parse(args);
switch (opt.Command)
{
    case "run": return Run(opt);
    case "compare": return Report.Compare(opt.Positional[0], opt.Positional[1]);
    case "gallery": return Tools.Gallery(opt);
    case "diff": return Tools.Diff(opt.Positional[0], opt.Positional[1], opt.Threshold);
    case "quality": return Tools.Quality(opt);
    case "policy": return Policy.Write(opt.Out);
    default: Console.Error.WriteLine("usage: bibui-bench run|compare|gallery|diff|quality|policy (see Program.cs)"); return 2;
}

static int Run(Options opt)
{
    var data = BenchData.Make(opt.StreamMb << 20);
    var runtime = BibuiRuntime.Create();
    runtime.SetTheme(ThemeRegistry.Load("bibui-dark"));
    using var host = Host.Open(opt.Host, runtime, opt.Width, opt.Height);
    if (!Tools.Settle(host, opt.Width, opt.Height)) return 1;
    var report = new Report(opt.Host);
    Console.WriteLine($"host {opt.Host}, framebuffer {host.Frame().Width}x{host.Frame().Height} at scale {host.Frame().Scale}, load {File.ReadAllText("/proc/loadavg").Trim()}");
    foreach (var scene in opt.Scenes)
    {
        int frames = Scenes.FramesFor(scene, data, opt.Frames, opt.Warmup);
        var m = new Measures(frames);
        if (!Measure(host, scene, data, opt.Warmup, m)) return 1;
        report.Add(scene, m, host);
    }
    report.Print();
    Directory.CreateDirectory(opt.Out);
    string csv = Path.Combine(opt.Out, $"{opt.Host}.csv");
    report.WriteCsv(csv);
    Console.WriteLine($"wrote {csv}");
    return 0;
}

// One scene: warm-up frames, then the measured ones. The measured loop reads
// timestamps and counters into the arrays Measures made, and allocates nothing
// itself; what it measures (build, draw, present) may.
static bool Measure(Host host, SceneKind scene, BenchData data, int warmup, Measures m)
{
    var r = host.Runtime;
    long start = 0, last = 0;
    for (int i = -warmup; i < m.Frames; i++)
    {
        if (host.IsClosing()) { Console.Error.WriteLine("window closed early"); return false; }
        if (i == 0)
        {
            GC.Collect();
            m.RssWarmKiB = Tools.StatusKiB("VmRSS:");
            m.Gc0 = GC.CollectionCount(0);
            start = last = Stopwatch.GetTimestamp();
        }
        long t0 = Stopwatch.GetTimestamp(), a0 = GC.GetAllocatedBytesForCurrentThread();
        r.RequestFrame();
        var events = host.Events();
        r.ConsumeFrame();
        long t1 = Stopwatch.GetTimestamp();
        r.BeginBuild(host.Frame(), events);
        Scenes.Build(scene, r, data, i + warmup);
        r.EndBuild();
        long t2 = Stopwatch.GetTimestamp();
        host.BeginDraw();
        long done = host.GlCalls.Begin(i + warmup, out long gpuNs);
        host.Draw();
        long t3 = Stopwatch.GetTimestamp();
        host.Present();
        host.GlCalls.End();
        long t4 = Stopwatch.GetTimestamp();
        host.Swap();
        long t5 = Stopwatch.GetTimestamp(), a5 = GC.GetAllocatedBytesForCurrentThread();
        if (done - warmup >= 0) m.Gpu[done - warmup] = gpuNs;
        if (i < 0) continue;
        m.Wait[i] = t1 - t0; m.Build[i] = t2 - t1; m.Draw[i] = t3 - t2; m.Present[i] = t4 - t3; m.Swap[i] = t5 - t4;
        m.Cpu[i] = (t2 - t1) + (t5 - t2);
        m.Interval[i] = t0 - last; last = t0;
        m.Alloc[i] = a5 - a0;
        // Outside the timed steps: which glyph cells the frame draws (Glyphs.cs).
        Glyphs.Count(r.DrawList, m, i);
    }
    m.WallTicks = Stopwatch.GetTimestamp() - start;
    for (long f = m.Frames + warmup - BenchGl.Ring; f < m.Frames + warmup; f++)
        if (f - warmup >= 0 && host.GlCalls.Drain(f) is var ns and >= 0) m.Gpu[f - warmup] = ns;
    m.Gcs = GC.CollectionCount(0) - m.Gc0;
    m.RssEndKiB = Tools.StatusKiB("VmRSS:");
    m.HwmKiB = Tools.StatusKiB("VmHWM:");
    return true;
}

/// <summary>The command line: a command, its positional arguments, and --name value options.</summary>
internal sealed class Options
{
    public string Command = "";
    public List<string> Positional = [];
    public HostKind Host = HostKind.Wayland;
    public SceneKind[] Scenes = Enum.GetValues<SceneKind>();
    public int Frames = 1200, Warmup = 120, StreamMb = 20, Width = 1280, Height = 800;
    public string Out = "bench-out";
    public double Threshold = 0.98;

    public static Options Parse(string[] args)
    {
        var o = new Options { Command = args.Length > 0 ? args[0] : "" };
        for (int i = 1; i < args.Length; i++)
        {
            string a = args[i];
            if (!a.StartsWith("--")) { o.Positional.Add(a); continue; }
            string v = i + 1 < args.Length ? args[++i] : "";
            switch (a)
            {
                case "--host": o.Host = v switch { "silk" => HostKind.SilkSkiaGl, "wayland-managed" => HostKind.WaylandManaged, "silkgl" => HostKind.SilkGl, _ => HostKind.Wayland }; break;
                case "--scene": o.Scenes = Array.ConvertAll(v.Split(','), s => Enum.Parse<SceneKind>(s, ignoreCase: true)); break;
                case "--frames": o.Frames = int.Parse(v); break;
                case "--warmup": o.Warmup = int.Parse(v); break;
                case "--mb": o.StreamMb = int.Parse(v); break;
                case "--width": o.Width = int.Parse(v); break;
                case "--height": o.Height = int.Parse(v); break;
                case "--out": o.Out = v; break;
                case "--threshold": o.Threshold = double.Parse(v, System.Globalization.CultureInfo.InvariantCulture); break;
            }
        }
        return o;
    }
}

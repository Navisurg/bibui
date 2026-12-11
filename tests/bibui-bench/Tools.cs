using System.Diagnostics;

namespace BibuiBench;

/// <summary>
/// What the runner does besides timing: placing the window and reading /proc.
/// </summary>
internal static class Tools
{
    /// <summary>Draws plain frames until the window is placed and has held its size for 30 frames; false if it closed or took over 15 s.</summary>
    public static bool Settle(Host host, int width, int height)
    {
        var clock = Stopwatch.StartNew();
        bool placed = false;
        int steady = 0, lastW = 0, lastH = 0;
        while (!host.IsClosing() && clock.Elapsed.TotalSeconds < 15)
        {
            if (!placed) placed = Host.Place(width, height);
            var r = host.Runtime;
            r.RequestFrame();
            var events = host.Events();
            r.ConsumeFrame();
            r.BeginBuild(host.Frame(), events);
            r.EndBuild();
            host.BeginDraw();
            host.Draw();
            host.Swap();
            var f = host.Frame();
            steady = f.Width == lastW && f.Height == lastH && placed && MathF.Abs(f.Width / f.Scale - width) < 2 ? steady + 1 : 0;
            (lastW, lastH) = (f.Width, f.Height);
            if (steady >= 30) return true;
        }
        Console.Error.WriteLine($"the window did not settle at {width}x{height}: {lastW}x{lastH} (a paced Wayland window draws only while workspace 11 is shown; for numbers, use run --unpaced)");
        return false;
    }

    /// <summary>A line of /proc/self/status in kB (VmRSS:, VmHWM:).</summary>
    public static long StatusKiB(string field)
    {
        foreach (var line in File.ReadLines("/proc/self/status"))
            if (line.StartsWith(field)) return long.Parse(line[field.Length..].Trim().Split(' ')[0]);
        return 0;
    }
}

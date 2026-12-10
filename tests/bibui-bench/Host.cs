// The managed renderer is named here on purpose: the wayland-managed host measures the managed renderer, obsolete (#164), against the others while it exists.
#pragma warning disable CS0618
using System.Diagnostics;
using System.Text.Json;
using Bibui.Core.Runtime;
using Bibui.Core.Runtime.Platform;
using Bibui.Gl;
using Bibui.Platform.Wayland;
using Bibui.Raster.Managed.Backend;
using Bibui.Raster.Skia;
using Bibui.Text;

namespace BibuiBench;

/// <summary>The stacks the runner measures: the GL renderer, and the two it is compared with.</summary>
internal enum HostKind
{
    /// <summary>Bibui.App.Wayland: the GL renderer on the Wayland window's OpenGL ES 3.0 context, sRGB.</summary>
    Wayland,
    /// <summary>Bibui.App.SilkSkiaGl: a GLFW window drawn by Skia on its GL context.</summary>
    SilkSkiaGl,
    /// <summary>
    /// What Bibui.App.Wayland was before the GL renderer (#141): the managed
    /// rasterizer on the CPU, its frame uploaded and blitted through EGL on a
    /// desktop GL 3.3 context. No package any more; here as the baseline the
    /// GL renderer replaced.
    /// </summary>
    WaylandManaged,
    /// <summary>
    /// The GL renderer on a Silk window's desktop GL 3.3 core context: no
    /// package yet, here to time it on Skia's host, as the design compares
    /// them. The window's framebuffer is not sRGB-capable, so it blends in
    /// sRGB values there: its times count, its pixels do not.
    /// </summary>
    SilkGl,
}

/// <summary>
/// One window and the renderer on it, as the Bibui.App package of its kind puts
/// them together, with the frame's present split into the steps the runner
/// times: the renderer's draw, the present (the managed frame's upload and
/// blit; nothing for Skia, which flushes in its draw) and the swap. The fields
/// a kind does not use stay null. Made once per run; the window's thread only.
/// </summary>
internal sealed class Host : IDisposable
{
    public HostKind Kind;
    public BibuiRuntime Runtime = null!;
    // The window's GL framebuffer: what timer queries and the readback run on.
    public GlTarget Gl = null!;
    public BenchGl GlCalls;

    // Wayland: the window, and the GL renderer on its context.
    public WaylandWindow? Wayland;
    public GlRenderer? GlRenderer;
    // WaylandManaged: the Wayland window (above), the frame's CPU memory shown through GL, and the managed renderer drawing into it.
    public GlCpuFramebuffer? Shown;
    public ManagedRenderer? Managed;
    // Silk: the window, and Skia or the GL renderer (above) on its context.
    public SilkWindow? Silk;
    public SkiaGlRenderer? Skia;

    public static Host Open(HostKind kind, BibuiRuntime runtime, int width, int height)
    {
        var host = new Host { Kind = kind, Runtime = runtime };
        Fontconfig.UseColorEmoji(runtime.Fonts);
        var options = new PlatformWindowOptions("bibui-bench", width, height);
        if (kind == HostKind.Wayland)
        {
            host.Wayland = WaylandWindow.Open(options, new WaylandHostOptions { AppId = "bibui-bench" });
            runtime.OS = host.Wayland.OS;
            host.Gl = host.Wayland.Gl;
            host.GlRenderer = new GlRenderer(host.Gl);
        }
        else if (kind == HostKind.WaylandManaged)
        {
            host.Wayland = WaylandWindow.Open(options, new WaylandHostOptions { AppId = "bibui-bench" });
            runtime.OS = host.Wayland.OS;
            host.Gl = host.Wayland.Gl;
            host.Shown = new GlCpuFramebuffer(host.Gl);
            host.Managed = new ManagedRenderer(host.Shown.Cpu);
        }
        else
        {
            host.Silk = SilkWindow.Open(SilkGl.Options(options));
            runtime.OS = host.Silk.OS;
            host.Gl = SilkGl.Target(host.Silk);
            if (kind == HostKind.SilkGl) host.GlRenderer = new GlRenderer(host.Gl);
            else host.Skia = new SkiaGlRenderer(host.Gl);
        }
        host.GlCalls = BenchGl.FromTarget(host.Gl);
        // The gallery's texture page makes its textures on the renderer that draws it.
        (global::DemoTexture.SkiaGl, global::DemoTexture.SkiaCpu, global::DemoTexture.Managed, global::DemoTexture.Gl) = (host.Skia, null, host.Managed, host.GlRenderer);
        return host;
    }

    public WindowFrame Frame() => Wayland?.Frame ?? Silk!.Frame;
    public bool IsClosing() => Wayland?.IsClosing ?? Silk!.IsClosing;

    /// <summary>The window's events. On Wayland this returns once the compositor is ready for a frame: the pacing wait.</summary>
    public List<WindowEvent> Events() => Wayland is { } w ? w.GetEvents(wait: false) : Silk!.GetEvents(wait: false);

    public void BeginDraw()
    {
        if (Wayland is { } w) { WaylandWindow.BeginDraw(w); Shown?.BeginDraw(); }
        else SilkGl.BeginDraw(Silk!, Gl);
    }

    public void Draw()
    {
        if (Managed is { } m) m.Draw(Runtime.DrawList);
        else if (GlRenderer is { } g) g.Draw(Runtime.DrawList);
        else Skia!.Draw(Runtime.DrawList);
    }

    public void Present() => Shown?.EndDraw();

    public void Swap()
    {
        if (Wayland is { } w) WaylandWindow.EndDraw(w);
        else SilkGl.EndDraw(Silk!);
    }

    public void Dispose()
    {
        Runtime.OS = default;
        GlCalls.Dispose();
        Managed?.Dispose();
        Shown?.Dispose();
        GlRenderer?.Dispose();
        Skia?.Dispose();
        Wayland?.Dispose();
        Silk?.Dispose();
    }

    // ── Placement ────────────────────────────────────────────────────────────
    // Runs are comparable only at one size in one place: the window floats at a
    // fixed size on an empty Hyprland workspace that a monitor shows. Empty, so
    // the window never lands among the user's windows; shown, because a Wayland
    // window draws only while its workspace is shown. Called between frames
    // until it is placed; it allocates, so only before the measured frames.

    /// <summary>Floats the window at <paramref name="width"/>×<paramref name="height"/> logical px on an empty, shown workspace, once the compositor lists it; false until then. Exits the process if no shown workspace is empty.</summary>
    public static bool Place(int width, int height)
    {
        using var clients = JsonDocument.Parse(Run("hyprctl", "clients -j"));
        string window = "";
        foreach (var c in clients.RootElement.EnumerateArray())
            if (c.GetProperty("pid").GetInt32() == Environment.ProcessId)
                window = $"address:{c.GetProperty("address").GetString()}";
        if (window.Length == 0) return false;

        int workspace = 0;
        using var monitors = JsonDocument.Parse(Run("hyprctl", "monitors -j"));
        foreach (var m in monitors.RootElement.EnumerateArray())
        {
            int shown = m.GetProperty("activeWorkspace").GetProperty("id").GetInt32();
            int others = 0;
            foreach (var c in clients.RootElement.EnumerateArray())
                if (c.GetProperty("pid").GetInt32() != Environment.ProcessId
                    && c.GetProperty("workspace").GetProperty("id").GetInt32() == shown) others++;
            if (others == 0) { workspace = shown; break; }
        }
        if (workspace == 0)
        {
            Console.Error.WriteLine("no monitor shows an empty workspace: switch one monitor to an empty workspace and run again");
            Environment.Exit(2);
        }

        Run("hyprctl", $"dispatch 'hl.dsp.window.move({{ workspace = \"{workspace}\", follow = false, window = \"{window}\" }})'");
        Run("hyprctl", $"dispatch 'hl.dsp.window.float({{ action = \"enable\", window = \"{window}\" }})'");
        Run("hyprctl", $"dispatch 'hl.dsp.window.resize({{ x = {width}, y = {height}, window = \"{window}\" }})'");
        return true;
    }

    private static string Run(string file, string args)
    {
        var start = new ProcessStartInfo("sh", ["-c", $"{file} {args}"]) { RedirectStandardOutput = true, RedirectStandardError = true };
        using var p = Process.Start(start)!;
        string output = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        return output;
    }
}

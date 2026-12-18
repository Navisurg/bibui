using System.Diagnostics;
using System.Text.Json;
using Bibui.Core.Runtime;
using Bibui.Core.Runtime.Platform;
using Bibui.Gl;
using Bibui.Platform.Wayland;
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
/// times: the renderer's draw and the swap. The fields
/// a kind does not use stay null. Made once per run; the window's thread only.
///
/// <para>Or, for <c>run --unpaced</c> (<see cref="OpenOffscreen"/>), no window:
/// the kind's renderer on a surfaceless EGL context on the machine's GPU,
/// drawing into a framebuffer of the bench's own. Nothing paces it, and
/// nothing is swapped or shown.</para>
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
    // Silk: the window, and Skia or the GL renderer (above) on its context.
    public SilkWindow? Silk;
    public SkiaGlRenderer? Skia;
    // Offscreen (unpaced): the surfaceless context, the framebuffer's GL names (framebuffer, colour, depth-stencil), and the fixed frame it stands for.
    public EglContext Egl;
    public uint[] Offscreen = [0, 0, 0];
    public WindowFrame Fixed;
    private static readonly List<WindowEvent> NoEvents = [];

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
        else
        {
            host.Silk = SilkWindow.Open(SilkGl.Options(options));
            runtime.OS = host.Silk.OS;
            host.Gl = SilkGl.Target(host.Silk);
            // Interval 0: on Wayland, GLFW hangs a hidden window's vsynced swap.
            host.Silk.Native.GLContext!.SwapInterval(0);
            if (kind == HostKind.SilkGl) host.GlRenderer = new GlRenderer(host.Gl);
            else host.Skia = new SkiaGlRenderer(host.Gl);
        }
        host.GlCalls = BenchGl.FromTarget(host.Gl);
        return host;
    }

    /// <summary>
    /// No window (<c>run --unpaced</c>): <paramref name="kind"/>'s renderer on
    /// a surfaceless EGL context, on the machine's GPU (Mesa's render node; not
    /// llvmpipe unless <c>LIBGL_ALWAYS_SOFTWARE</c> says so), drawing into an
    /// RGBA8 framebuffer of <paramref name="width"/> × <paramref name="height"/>
    /// device px with an 8-bit stencil, as a window's. The runtime is given a
    /// frame of that size at <paramref name="scale"/>, 120 Hz, and no events. Throws at
    /// this entry, saying what is missing, when EGL cannot make the context.
    /// </summary>
    public static Host OpenOffscreen(HostKind kind, BibuiRuntime runtime, int width, int height, float scale)
    {
        // 120 Hz: what the runtime's animations step by, as on the panel the windowed runs used; nothing paces the frames.
        var host = new Host { Kind = kind, Runtime = runtime, Fixed = new WindowFrame(width, height, scale, 120f) };
        Fontconfig.UseColorEmoji(runtime.Fonts);
        if (!EglContext.IsAvailable) throw new InvalidOperationException("libEGL does not load");
        host.Egl = EglContext.Open(EglContext.PlatformSurfaceless, 0, EglContext.SurfacelessPlatform, window: false);
        EglContext.MakeCurrent(host.Egl, 0);
        host.Gl = new GlTarget { GetProcAddress = EglContext.Loader(), Width = width, Height = height, StencilBits = EglContext.StencilBits };
        host.GlCalls = BenchGl.FromTarget(host.Gl);
        host.Gl.Framebuffer = host.GlCalls.MakeFramebuffer(width, height, host.Offscreen);
        if (host.Gl.Framebuffer == 0)
        {
            host.Dispose();
            throw new InvalidOperationException($"GL made no complete {width}x{height} RGBA8 framebuffer with a depth-stencil");
        }
        if (kind == HostKind.Wayland) host.GlRenderer = new GlRenderer(host.Gl);
        else if (kind == HostKind.SilkSkiaGl) host.Skia = new SkiaGlRenderer(host.Gl);
        return host;
    }

    public WindowFrame Frame() => Wayland is { } w ? w.Frame : Silk is { } s ? s.Frame : Fixed;
    public bool IsClosing() => Wayland?.IsClosing ?? Silk?.IsClosing ?? false;

    /// <summary>The window's events. On Wayland this returns once the compositor is ready for a frame: the pacing wait. Offscreen, none.</summary>
    public List<WindowEvent> Events()
    {
        while (Wayland is { } w && !w.ReadyForFrame && !w.IsClosing) w.GetEvents(wait: true);
        return Wayland?.GetEvents(wait: false) ?? Silk?.GetEvents(wait: false) ?? NoEvents;
    }

    public void BeginDraw()
    {
        if (Wayland is { } w) WaylandWindow.BeginDraw(w);
        else if (Silk is { } s) SilkGl.BeginDraw(s, Gl);
    }

    public void Draw()
    {
        if (GlRenderer is { } g) g.Draw(Runtime.DrawList);
        else Skia!.Draw(Runtime.DrawList);
    }

    public void Swap()
    {
        if (Wayland is { } w) w.Swap();
        else Silk?.Swap();
    }

    public void Dispose()
    {
        Runtime.OS = default;
        GlCalls.DeleteFramebuffer(Offscreen);
        GlCalls.Dispose();
        GlRenderer?.Dispose();
        Skia?.Dispose();
        Wayland?.Dispose();
        Silk?.Dispose();
        EglContext.Destroy(ref Egl);
    }

    // ── Placement ────────────────────────────────────────────────────────────
    // A windowed run is for looking at a scene, not for numbers: its timing
    // depends on the compositor's pacing, the GPU's clocks between paced
    // frames, and whether its workspace is shown. Numbers come from
    // run --unpaced, which opens no window (#164). The window floats at a fixed
    // size on Hyprland workspace 11, kept for test windows: never a workspace
    // the user is on, never workspace 1, never the special workspace (the
    // user's scratchpad), and never a search for an empty shown one. While no
    // monitor shows 11, the Silk host still draws; the paced Wayland host does
    // not (a hidden window gets no frame callbacks), so show 11 to look at it.
    // Called between frames until it is placed; it allocates, so only before
    // the measured frames.

    /// <summary>Floats the window at <paramref name="width"/>×<paramref name="height"/> logical px on workspace 11, once the compositor lists it; false until then.</summary>
    public static bool Place(int width, int height)
    {
        using var clients = JsonDocument.Parse(Run("hyprctl", "clients -j"));
        foreach (var c in clients.RootElement.EnumerateArray())
        {
            if (c.GetProperty("pid").GetInt32() != Environment.ProcessId) continue;
            string window = $"address:{c.GetProperty("address").GetString()}";
            Run("hyprctl", $"dispatch 'hl.dsp.window.move({{ workspace = \"11\", follow = false, window = \"{window}\" }})'");
            Run("hyprctl", $"dispatch 'hl.dsp.window.float({{ action = \"enable\", window = \"{window}\" }})'");
            Run("hyprctl", $"dispatch 'hl.dsp.window.resize({{ x = {width}, y = {height}, window = \"{window}\" }})'");
            return true;
        }
        return false;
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

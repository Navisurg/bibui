using Bibui.Core.Draw;
using Bibui.Gl;
using Bibui.Raster.Skia;
using Bibui.Core.Runtime;
using Bibui.Core.Runtime.Platform;
using Bibui.Text;

namespace Bibui.App;

// A Silk window, drawn by Skia into memory on the CPU, which GlCpuFramebuffer
// shows on the window's GL framebuffer.
public sealed partial class BibuiApp
{
    // Silk runs on Linux, Windows and macOS; only Linux has the emoji font set up yet (fontconfig's).
    private static partial void SetUpText(Fonts fonts)
    {
        if (OperatingSystem.IsLinux()) Fontconfig.UseColorEmoji(fonts);
    }

    // The window's GL framebuffer, which _shown draws to.
    private GlTarget _gl = null!;
    private GlCpuFramebuffer _shown = null!;

    private static partial SilkWindow OpenWindow(BibuiRuntime runtime, PlatformWindowOptions window, BibuiAppOptions options)
    {
        var opened = SilkWindow.Open(SilkGl.Options(window));
        runtime.OS = opened.OS;
        return opened;
    }

    private partial SkiaCpuRenderer MakeRenderer()
    {
        _gl = SilkGl.Target(Window);
        _shown = new GlCpuFramebuffer(_gl);
        return new SkiaCpuRenderer(_shown.Cpu);
    }

    public partial void Present()
    {
        SilkGl.BeginDraw(Window, _gl);
        _shown.BeginDraw();
        Renderer.Draw(Runtime.DrawList);
        _shown.EndDraw();
        SilkGl.EndDraw(Window);
        // The Silk window swaps without waiting for the display, so the frame
        // sleeps out its time at the refresh rate, standing in for a vsync.
        Runtime.SleepUntilNextFrame();
    }

    // Silk shows each frame as it swaps it: none waits.
    private partial bool FrameWaits() => false;

    // The app's own renderer, so screenshots hold its textures.
    private partial DrawToPixels ScreenshotDraw() => Renderer.Draw;

    private partial void DisposeRenderer()
    {
        // The window goes next: nothing may wake it after.
        Runtime.OS = default;
        Renderer.Dispose();
        _shown.Dispose();
    }
}

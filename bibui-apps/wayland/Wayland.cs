// The managed renderer is named here on purpose: Bibui.App.Wayland draws through the managed renderer until it switches to the GL renderer (#163); the renderer is obsolete (#164).
#pragma warning disable CS0618
using Bibui.Core.Draw;
using Bibui.Gl;
using Bibui.Platform.Wayland;
using Bibui.Raster.Managed.Backend;
using Bibui.Core.Runtime;
using Bibui.Core.Runtime.Platform;
using Bibui.Text;

namespace Bibui.App;

// A native Wayland window, presented through EGL: the managed rasterizer draws the frame on the CPU, and
// GlCpuFramebuffer shows it on the window's GL framebuffer as one texture.
public sealed partial class BibuiApp
{
    // On Linux, the system's colour emoji font is fontconfig's.
    private static partial void SetUpText(Fonts fonts) => Fontconfig.UseColorEmoji(fonts);

    // The frame's memory, shown on the window's GL framebuffer. Made after the window, disposed before it.
    private GlCpuFramebuffer _shown = null!;

    private static partial WaylandWindow OpenWindow(BibuiRuntime runtime, PlatformWindowOptions window, BibuiAppOptions options)
    {
        var opened = WaylandWindow.Open(window, new WaylandHostOptions { AppId = options.AppId, MinWidth = options.MinWidth, MinHeight = options.MinHeight });
        runtime.OS = opened.OS;
        return opened;
    }

    private partial ManagedRenderer MakeRenderer()
    {
        _shown = new GlCpuFramebuffer(Window.Gl);
        return new ManagedRenderer(_shown.Cpu);
    }

    public partial void Present()
    {
        WaylandWindow.BeginDraw(Window);
        _shown.BeginDraw();
        Renderer.Draw(Runtime.DrawList);
        _shown.EndDraw();
        WaylandWindow.EndDraw(Window);
    }

    // The app's own renderer, so screenshots hold its textures.
    private partial DrawToPixels ScreenshotDraw() => Renderer.Draw;

    private partial void DisposeRenderer()
    {
        // The window goes next: nothing may wake it after. The texture goes while its context is still there.
        Runtime.OS = default;
        Renderer.Dispose();
        _shown.Dispose();
    }
}

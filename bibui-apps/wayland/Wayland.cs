using Bibui.Core.Draw;
using Bibui.Gl;
using Bibui.Platform.Wayland;
using Bibui.Core.Runtime;
using Bibui.Core.Runtime.Platform;
using Bibui.Text;

namespace Bibui.App;

// A native Wayland window on OpenGL ES 3.0, drawn on the GPU by the GL renderer.
public sealed partial class BibuiApp
{
    // On Linux, the system's colour emoji font is fontconfig's.
    private static partial void SetUpText(Fonts fonts) => Fontconfig.UseColorEmoji(fonts);

    // What reads a frame back out of the window's framebuffer: made the first time a frame is read.
    private GlFramebufferReader? _read;

    private static partial WaylandWindow OpenWindow(BibuiRuntime runtime, PlatformWindowOptions window, BibuiAppOptions options)
    {
        var opened = WaylandWindow.Open(window, new WaylandHostOptions
        {
            AppId = options.AppId, MinWidth = options.MinWidth, MinHeight = options.MinHeight,
        });
        runtime.OS = opened.OS;
        return opened;
    }

    private partial GlRenderer MakeRenderer() => new(Window.Gl);

    private partial void DrawFrame()
    {
        WaylandWindow.BeginDraw(Window);
        Renderer.Draw(Runtime.DrawList);
    }

    // Before the swap: after it the back buffer's pixels are undefined.
    private partial bool ReadFrame(RasterPixels into) => (_read ??= new GlFramebufferReader(Window.Gl)).Read(into);

    private partial void PresentFrame() => WaylandWindow.EndDraw(Window);

    private partial void DisposeRenderer()
    {
        // The window goes next: nothing may wake it after. The GL objects go while their context is still there.
        Runtime.OS = default;
        Renderer.Dispose();
    }
}

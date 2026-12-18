// The managed renderer is named here on purpose: GL draws into the window, not into memory, so the test server's screenshots are drawn by a managed renderer, obsolete (#164), until a GL readback replaces it.
#pragma warning disable CS0618
using Bibui.Core.Draw;
using Bibui.Gl;
using Bibui.Platform.Wayland;
using Bibui.Raster.Managed.Backend;
using Bibui.Core.Runtime;
using Bibui.Core.Runtime.Platform;
using Bibui.Text;

namespace Bibui.App;

// A native Wayland window on OpenGL ES 3.0, drawn on the GPU by the GL renderer.
public sealed partial class BibuiApp
{
    // On Linux, the system's colour emoji font is fontconfig's.
    private static partial void SetUpText(Fonts fonts) => Fontconfig.UseColorEmoji(fonts);

    // Test-server screenshots: GL draws into the window, not into memory, so a
    // managed renderer of its own draws them. Textures made on Renderer are not in it.
    private ManagedRenderer? _screenshots;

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

    // Nothing holds the loop on Wayland: a resize asks for a frame (the
    // window's refresh), and the frame is the app's loop's alone.
    public partial Action? Frame { get => field; set => field = value; }

    private partial void Draw()
    {
        WaylandWindow.BeginDraw(Window);
        Renderer.Draw(Runtime.DrawList);
    }

    private partial DrawToPixels ScreenshotDraw() => (_screenshots ??= new ManagedRenderer()).Draw;

    private partial void DisposeRenderer()
    {
        // The window goes next: nothing may wake it after. The GL objects go while their context is still there.
        Runtime.OS = default;
        Renderer.Dispose();
        _screenshots?.Dispose();
    }
}

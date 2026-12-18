// The managed renderer is named here on purpose: Bibui.App.SilkManaged is the managed renderer on a Silk window, kept while the renderer is (#164).
#pragma warning disable CS0618
using Bibui.Core.Draw;
using Bibui.Gl;
using Bibui.Raster.Managed.Backend;
using Bibui.Core.Runtime;
using Bibui.Core.Runtime.Platform;
using Bibui.Text;

namespace Bibui.App;

// A Silk window, drawn by the managed rasterizer (no native drawing library) into memory, which GlCpuFramebuffer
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

    private partial ManagedRenderer MakeRenderer()
    {
        _gl = SilkGl.Target(Window);
        _shown = new GlCpuFramebuffer(_gl);
        return new ManagedRenderer(_shown.Cpu);
    }

    // Silk's resize holds the loop on Windows and macOS: the window draws the frame.
    public partial Action? Frame
    {
        get => field;
        set { field = value; Window.OnRefresh = value ?? Runtime.RequestFrame; }
    }

    private partial void Draw()
    {
        SilkGl.BeginDraw(Window, _gl);
        _shown.BeginDraw();
        Renderer.Draw(Runtime.DrawList);
        _shown.EndDraw();
    }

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

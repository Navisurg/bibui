namespace Bibui.Core.Draw;

/// <summary>
/// CPU memory a platform presents: the memory a GL window uploads and shows
/// (<c>GlCpuFramebuffer</c>), or the browser's canvas memory. The platform owns it and points it at this frame's
/// memory before the frame is drawn; a renderer bound to it reads it on every
/// draw, on the loop's thread.
/// </summary>
public sealed class CpuTarget
{
    /// <summary>This frame's memory: BGRA8888 premultiplied. The platform's.</summary>
    public RasterPixels Pixels;
}

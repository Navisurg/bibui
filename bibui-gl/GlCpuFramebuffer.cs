using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Bibui.Core.Draw;
using Bibui.Stdlib;
using static Bibui.Gl.GlFunctions;

namespace Bibui.Gl;

/// <summary>
/// CPU memory shown on a GL framebuffer: what a renderer that draws on the CPU
/// (<c>ManagedRenderer</c>, <c>SkiaCpuRenderer</c>) draws a GL window's frames
/// into. A GL user like a GPU renderer is, and in its place: the app draws one
/// or the other into the framebuffer each frame, never both.
/// <code>
/// using var shown = new GlCpuFramebuffer(window.Gl);   // or SilkGl.Target(window)
/// using var managed = new ManagedRenderer(shown.Cpu);
/// // each frame, after the build:
/// WaylandWindow.BeginDraw(window);    // (SilkGl.BeginDraw: the context current, the target its size now)
/// shown.BeginDraw();                  // the memory at the framebuffer's size now
/// managed.Draw(runtime.DrawList);
/// shown.EndDraw();                    // upload, blit onto the framebuffer
/// window.Swap();                     // when the screen asked for a frame
/// </code>
/// <para>The memory is uploaded into a BGRA8 texture (<see cref="GlTextures"/>)
/// and copied onto the framebuffer with one blit, flipped: memory rows run
/// top-down, GL's bottom-up. On the thread where the context is current.</para>
///
/// <para><b>Who owns what.</b> The memory, the texture and the read framebuffer
/// are this object's, for one size at a time: a size change releases all
/// three and makes them again. The memory is one arena of exactly the frame's
/// bytes (rule M4); the GC never sees it. A steady frame makes and frees
/// nothing: it uploads the same memory into the same texture.</para>
///
/// <para><b>What it costs.</b> Every frame, the whole frame is copied from this
/// memory into the texture by the driver, on the CPU: about 0.96 ms at
/// 2832×1700 (19 MB) on amdgpu with Mesa 26.2, measured for #141. Before the
/// Wayland window presented through EGL, the compositor made that copy out of
/// a <c>wl_shm</c> buffer. It lasts until #144's renderer draws with GL
/// itself and nothing is drawn on the CPU.</para>
/// </summary>
public sealed unsafe class GlCpuFramebuffer : IDisposable
{
    /// <summary>Memory shown on <paramref name="target"/>'s framebuffer; nothing is made until <see cref="BeginDraw"/>.</summary>
    public GlCpuFramebuffer(GlTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        _target = target;
        _gl = GlFunctions.FromTarget(target);
    }

    private readonly GlTarget _target;
    private readonly GlFunctions _gl;

    /// <summary>
    /// The memory a CPU renderer draws into: BGRA8888 premultiplied, the
    /// framebuffer's size as of the last <see cref="BeginDraw"/>. Its pixels are
    /// pointed at that memory; bind the renderer to it once.
    /// </summary>
    public CpuTarget Cpu { get; } = new();

    // The memory and the slice of it the frame is; the texture it is uploaded
    // into; the read framebuffer that texture is attached to for the blit; the
    // size all three are. Remade when the framebuffer's size changes.
    private Arena _memory;
    private ArenaSlice<byte> _pixels;
    private uint _texture, _readFramebuffer;
    private int _width, _height;

    /// <summary>
    /// Sizes the memory to the framebuffer's size now: call it once a frame,
    /// after the window has taken this frame's resize and before the renderer
    /// draws. The pixels are kept while the size holds.
    /// </summary>
    public void BeginDraw()
    {
        int w = _target.Width, h = _target.Height;
        if (w == _width && h == _height && _pixels.Count > 0) return;
        if (_texture != 0) GlTextures.Delete(_gl, _texture);
        (_width, _height, _texture) = (w, h, 0);
        int bytes = Math.Max(1, w) * Math.Max(1, h) * 4;
        _memory.Release();
        _memory = Arena.Create((nuint)bytes);
        _pixels = _memory.PushSlice<byte>(bytes);
        nint at = (nint)Unsafe.AsPointer(ref MemoryMarshal.GetReference(_memory.Span(_pixels)));
        Cpu.Pixels = new RasterPixels(at, Math.Max(1, w), Math.Max(1, h), Math.Max(1, w) * 4);
        if (w <= 0 || h <= 0) return;   // minimised (GLFW reports 0; the Wayland window never does): nothing to show
        _texture = GlTextures.Create(_gl, TextureFormat.BGRA8, w, h);
        uint framebuffer = _readFramebuffer;
        if (framebuffer == 0) _gl.glGenFramebuffers(1, &framebuffer);
        _readFramebuffer = framebuffer;
        _gl.glBindFramebuffer(GL_READ_FRAMEBUFFER, _readFramebuffer);
        _gl.glFramebufferTexture2D(GL_READ_FRAMEBUFFER, GL_COLOR_ATTACHMENT0, GL_TEXTURE_2D, _texture, 0);
        _gl.glBindFramebuffer(GL_READ_FRAMEBUFFER, 0);
    }

    /// <summary>Uploads the memory and copies it onto the framebuffer, for the swap that follows.</summary>
    public void EndDraw()
    {
        if (_texture == 0) return;
        GlTextures.Upload(_gl, _texture, TextureFormat.BGRA8, _width, _height, _memory.Span(_pixels), _width * 4);
        _gl.glBindFramebuffer(GL_READ_FRAMEBUFFER, _readFramebuffer);
        _gl.glBindFramebuffer(GL_DRAW_FRAMEBUFFER, _target.Framebuffer);
        _gl.glBlitFramebuffer(0, 0, _width, _height, 0, _height, _width, 0, GL_COLOR_BUFFER_BIT, GL_NEAREST);
        _gl.glBindFramebuffer(GL_FRAMEBUFFER, _target.Framebuffer);
    }

    /// <summary>Deletes the texture and the read framebuffer, and frees the memory: before the window's GL context goes.</summary>
    public void Dispose()
    {
        uint framebuffer = _readFramebuffer;
        if (framebuffer != 0) _gl.glDeleteFramebuffers(1, &framebuffer);
        if (_texture != 0) GlTextures.Delete(_gl, _texture);
        (_readFramebuffer, _texture) = (0, 0);
        _memory.Release();
        (_memory, _pixels) = (default, default);
        Cpu.Pixels = default;
    }
}

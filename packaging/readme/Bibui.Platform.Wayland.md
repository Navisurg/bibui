# Bibui.Platform.Wayland

A window for bibui on raw Wayland: libwayland-client, an xdg-shell toplevel,
frames presented on the GPU through EGL and OpenGL and paced by the
compositor's frame callbacks. No GLFW, no Silk.NET, no SkiaSharp. Linux only.

```csharp
using var window = WaylandWindow.Open(new PlatformWindowOptions("My app", 960, 640),
    new WaylandHostOptions { AppId = "my-app" });
using var shown = new GlCpuFramebuffer(window.Gl);     // Bibui.Gl
using var managed = new ManagedRenderer(shown.Cpu);    // Bibui.Raster.Managed.Backend
```

Most apps take it through `Bibui.App.Wayland`, which runs the loop. Written
out ([as for any window](https://github.com/Navisurg/bibui/blob/main/docs/app-packages.md#writing-the-loop-yourself)),
the Wayland window paces it: with a frame owed, `GetEvents(wait: false)`
returns once the compositor has answered the last frame's callback, as vsync
would, and answers the compositor meanwhile. The swap interval is 0, so the
swap itself never waits. A hidden window draws nothing and still answers the
compositor's pings; what was asked meanwhile is one frame when it is shown. `window.Frame` is the framebuffer's size, the scale and
the output's refresh rate.

`window.Gl` is the window's GL framebuffer (a `GlTarget`): between
`WaylandWindow.BeginDraw` and `EndDraw` a renderer on it draws there. A
renderer that draws on the CPU draws into a `GlCpuFramebuffer`'s memory, which
is shown on it as one texture. `WaylandHostOptions.Gl` chooses the context:
desktop OpenGL 3.3 core on a linear surface (the default), or OpenGL ES 3.0
on an sRGB surface (`GlContextKind.Gles30Srgb`), which `Bibui.Raster.Gl`'s
`GlRenderer` draws on. `WaylandWindow.IsSupported` says whether this
session can open a window. With `Bibui.Raster.Managed.Backend` this is bibui's
Native AOT route. It needs `libwayland-client`, `libwayland-egl`, `libEGL`
(EGL 1.5 with `EGL_KHR_platform_wayland`, and desktop OpenGL 3.3 or OpenGL ES 3.0, as Mesa has)
and `libxkbcommon` at run time.

Part of bibui, a code-first native UI library for .NET:
<https://github.com/Navisurg/bibui>. Licensed under Apache-2.0.

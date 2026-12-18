# Bibui.Platform.Wayland

A window for bibui on raw Wayland: libwayland-client, an xdg-shell toplevel,
frames presented on the GPU through EGL and OpenGL and paced by the
compositor's frame callbacks. No GLFW, no Silk.NET, no SkiaSharp. Linux only.

```csharp
using var window = WaylandWindow.Open(new PlatformWindowOptions("My app", 960, 640),
    new WaylandHostOptions { AppId = "my-app" });
using var renderer = new GlRenderer(window.Gl);        // Bibui.Gl
```

Most apps take it through `Bibui.App.Wayland`, which runs the loop. Written
out ([as for any window](https://github.com/Navisurg/bibui/blob/main/docs/app-packages.md#writing-the-loop-yourself)),
the Wayland window paces it: `window.ReadyForFrame` is true once the
compositor has answered the last frame's callback, as vsync would, or while a
configure waits to be acked, and a waiting `GetEvents(wait: true)` returns on
that callback and answers the compositor meanwhile. The swap interval is 0, so
the swap itself never waits. A hidden window is never ready: only requests
from other threads build, and it still answers the compositor's pings.
`window.Frame` is the framebuffer's size, the scale and the output's refresh
rate.

`window.Gl` is the window's GL framebuffer (a `GlTarget`): between
`WaylandWindow.BeginDraw` and `window.Swap()` a renderer on it draws there. A
renderer that draws on the CPU draws into a `GlCpuFramebuffer`'s memory, which
is shown on it as one texture. The context is OpenGL ES 3.0, the one kind
the window's EGL makes, which `Bibui.Gl`'s `GlRenderer` draws on. `WaylandWindow.IsSupported` says whether this
session can open a window. With the GL renderer (`Bibui.Gl`) this is bibui's
Native AOT route (`Bibui.App.Wayland`). It needs `libwayland-client`, `libwayland-egl`, `libEGL`
(EGL 1.5 with `EGL_KHR_platform_wayland`, and OpenGL ES 3.0, as Mesa has)
and `libxkbcommon` at run time.

Part of bibui, a code-first native UI library for .NET:
<https://github.com/Navisurg/bibui>. Licensed under Apache-2.0.

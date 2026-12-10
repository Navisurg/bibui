# Bibui.Gl

Bibui's GL layer: everything bibui does with OpenGL, in one package.

- **`GlRenderer`** draws bibui's `DrawList` with OpenGL ES 3.0 itself, on a
  window's GL context: no Skia. It is bound to the window's `GlTarget` and
  draws a frame with one broad instanced shader: rectangles, rounded
  rectangles, borders and shadows (a blurred rounded rectangle in closed
  form), lines, points, gradients, textures and texture lookups, glyphs,
  clips, transforms and opacity layers, in a few draw calls. It blends in
  linear light on an sRGB framebuffer.
- **`GlTarget`**, the GL framebuffer a platform presents. `Bibui.Platform.Wayland`
  (`window.Gl`) and `Bibui.Platform.Silk` (`SilkGl.Target(window)`) make one;
  `GlRenderer` and `Bibui.Raster.Skia`'s `SkiaGlRenderer` draw into it.
- **`GlTextures`**, the GL texture calls a renderer on that context makes its
  textures with, and **`GlCpuFramebuffer`**, CPU memory a CPU renderer draws
  into, shown on the framebuffer as one texture.
- **`EglContext`**, an EGL display, config and context (desktop OpenGL 3.3
  core, or OpenGL ES 3.0 with an sRGB window surface: `GlContextKind`), which
  a platform's window presents with and a test draws with when it has no
  window.

```csharp
using var window = WaylandWindow.Open(new PlatformWindowOptions("My app", 960, 640),
    new WaylandHostOptions { Gl = GlContextKind.Gles30Srgb });
using var renderer = new GlRenderer(window.Gl);
// each frame, after the build:
WaylandWindow.BeginDraw(window);
renderer.Draw(runtime.DrawList);
WaylandWindow.EndDraw(window);
```

Text is drawn as it is measured: each glyph the text layer records is a glyph
node, rasterised once by the text layer (FreeType) into the renderer's atlas
and checked by its generation on every use. Textures are made, updated and
released with `CreateTexture`, `UpdateTexture` and `ReleaseTexture`, as on
every bibui renderer.

Not yet drawn: vector paths (icons) and backdrop and image blur; blend modes
other than SrcOver composite as SrcOver, and a colour matrix that is not an
opacity draws its group without it. Most apps take it through
`Bibui.App.WaylandGl`.

It has its own GL and EGL bindings, written from Khronos' `GL/glcorearb.h`,
`GLES3/gl3.h` and `EGL/egl.h` for only the functions bibui calls, and loads
GL's through the loader the platform gives (`eglGetProcAddress`,
`glfwGetProcAddress`). It needs a GL context of OpenGL ES 3.0 (or desktop
OpenGL 3.3 core) at run time. No window and no third-party package of its own.

Part of bibui, a code-first native UI library for .NET:
<https://github.com/Navisurg/bibui>. Licensed under Apache-2.0.

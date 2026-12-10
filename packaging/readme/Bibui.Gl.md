# Bibui.Gl

Bibui's GL layer: everything bibui does with OpenGL, in one package.

- **`GlRenderer`** draws bibui's `DrawList` with OpenGL ES 3.0 itself, on a
  window's GL context: no Skia. It is bound to the window's `GlTarget` and
  draws a frame with one broad instanced shader: rectangles, rounded
  rectangles, borders and shadows (a blurred rounded rectangle in closed
  form), lines, points, gradients, textures and texture lookups, glyphs,
  clips, transforms and opacity layers, in a few draw calls. It blends in
  sRGB values, as browsers and Skia do (alpha, fades, gradients, layers);
  text alone blends in linear light, through a coverage correction from its
  colour in the text shader.
- **`GlTarget`**, the GL framebuffer a platform presents. `Bibui.Platform.Wayland`
  (`window.Gl`) and `Bibui.Platform.Silk` (`SilkGl.Target(window)`) make one;
  `GlRenderer` and `Bibui.Raster.Skia`'s `SkiaGlRenderer` draw into it.
- **`GlTextures`**, the GL texture calls a renderer on that context makes its
  textures with, and **`GlCpuFramebuffer`**, CPU memory a CPU renderer draws
  into, shown on the framebuffer as one texture.

```csharp
using var window = WaylandWindow.Open(new PlatformWindowOptions("My app", 960, 640), new WaylandHostOptions());
using var renderer = new GlRenderer(window.Gl);
// each frame, after the build:
WaylandWindow.BeginDraw(window);
renderer.Draw(runtime.DrawList);
WaylandWindow.EndDraw(window);
```

Text is drawn as it is measured: each glyph the text layer records is a glyph
node, rasterised once by the text layer (FreeType) into the renderer's atlas
and checked by its generation on every use. Vector paths (icons, charts,
dashed strokes) are drawn by stencil-then-cover into cells of coverage, kept
on the GPU, so an unchanged icon costs what a glyph does; their polygons come
from core's path geometry. Textures are made, updated and released with
`CreateTexture`, `UpdateTexture` and `ReleaseTexture`, as on every bibui
renderer.

Not yet drawn: backdrop and image blur, and a path's mask blur; blend modes
other than SrcOver composite as SrcOver, and a colour matrix that is not an
opacity draws its group without it. Most apps take it through
`Bibui.App.WaylandGl`.

It has its own GL bindings, written from Khronos' `GL/glcorearb.h` and
`GLES3/gl3.h` for only the functions bibui calls, and loads them through the
loader of the context the platform made current (`eglGetProcAddress`,
`glfwGetProcAddress`): it knows no EGL, WGL or GLFW. It needs a GL context of OpenGL ES 3.0 (or desktop
OpenGL 3.3 core) at run time. No window and no third-party package of its own.

Part of bibui, a code-first native UI library for .NET:
<https://github.com/Navisurg/bibui>. Licensed under Apache-2.0.

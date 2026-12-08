# Bibui.Raster.Gl

Draws bibui's `DrawList` with OpenGL ES 3.0 itself, on a window's GL context:
no Skia. `GlRenderer` is bound to the window's `GlTarget` (`Bibui.Gl`) and
draws a frame with one broad instanced shader: rectangles, rounded
rectangles, borders and shadows (a blurred rounded rectangle in closed form),
lines, points, gradients, textures and texture lookups, glyphs, clips,
transforms, in a few draw calls. Layers (opacity, colour matrices and every
blend mode) and blur (backdrop, image, and a path's mask blur) draw into
pooled targets, the blur by a separable Gaussian program of its own. It blends
in linear light on an sRGB framebuffer.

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
node, rasterised once by the text layer (FreeType) into this renderer's atlas
and checked by its generation on every use. Vector paths (icons, charts,
dashed strokes) are drawn by stencil-then-cover into cells of coverage, kept
on the GPU, so an unchanged icon costs what a glyph does. Textures are made,
updated and released with `CreateTexture`, `UpdateTexture` and
`ReleaseTexture`, as on every bibui renderer.

Most apps take it through `Bibui.App.Wayland`. It needs a GL context of
OpenGL ES 3.0 (or desktop OpenGL 3.3 core) at run time.

Part of bibui, a code-first native UI library for .NET:
<https://github.com/Navisurg/bibui>. Licensed under Apache-2.0.

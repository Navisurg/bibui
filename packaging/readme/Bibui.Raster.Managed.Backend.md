# Bibui.Raster.Managed.Backend

**Obsolete.** The managed renderer is obsolete: use the GL renderer
(`Bibui.Raster.Gl`'s `GlRenderer`). It is kept, without damage tracking, until
it is removed; a later CPU renderer would follow the GL renderer's frame.

bibui's renderer with no SkiaSharp: `ManagedRenderer` draws a frame's
`DrawList` (shapes, clips, layers, textures) through the managed rasterizer
(`Bibui.Raster.Managed`), and text from an atlas of its own: each glyph
node the draw list names is rasterised by bibui's own text engine
(`Bibui.Text`) into a cell, checked by the node's generation every time it is
drawn, and blended through `Bibui.Glyphs`' gamma table.

```csharp
using Bibui.Raster.Managed.Backend;

var managed = new ManagedRenderer();
runtime.EndBuild();
managed.Draw(runtime.DrawList, pixels);   // RasterPixels: BGRA8888 premultiplied, yours
```

A host takes `managed.Draw` as its `DrawToPixels`; each frame is drawn whole.
`CreateTexture(format, kind, width, height, pixels)`, `UpdateTexture` and
`ReleaseTexture` make the textures a custom draw callback draws: RGBA8, R8,
RG8 or A8, Static or Stream (one texture a video's frames overwrite).

With `Bibui.Platform.Wayland` this is bibui's Native AOT route: an app that
ships no libSkiaSharp. It needs FreeType and HarfBuzz on the machine.

Part of bibui, a code-first native UI library for .NET:
<https://github.com/Navisurg/bibui>. Licensed under Apache-2.0.

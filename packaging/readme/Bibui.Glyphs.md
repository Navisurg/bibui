# Bibui.Glyphs

The gamma table a rasterizer that draws text itself blends glyph coverage
with (`MaskGamma`): the coverage remapped by the text colour's luminance, as
Skia's mask gamma does, so an 8-bit sRGB blend approximates one in linear
light. The glyphs' coverage itself is the text layer's: `Bibui.Text` rasterises
a glyph node into the renderer's memory (`TextLayer.GlyphRasterInto`).

The managed rasterizer (`Bibui.Raster.Managed.Backend`) blends its text with
it:

```csharp
using Bibui.Glyphs;

var table = MaskGamma.Table(r, g, b);
canvas.DrawA8(coverage, width, height, stride, x, y, argb, table);
```

Static and immutable: safe from any thread.

Part of bibui, a code-first native UI library for .NET:
<https://github.com/Navisurg/bibui>. Licensed under Apache-2.0.

# A GL renderer with a few broad shaders (#144): the design

**Status: ready for the maintainer's approval.** The review's answers are
in; section 15 lists them.

The design for #144, agreed before the code. It answers the issue's questions
and the maintainer's additions to them, with the numbers the benchmark
(`tests/bibui-bench`) measured on the two baselines. Nothing in it is built
yet; the last section says what each pull request after this one contains.

Contents:

1. [Summary of the decisions](#1-summary-of-the-decisions)
2. [The baselines, and the targets](#2-the-baselines-and-the-targets)
3. [The renderer's place](#3-the-renderers-place)
4. [The draw list, op by op](#4-the-draw-list-op-by-op)
5. [The rectangle shader and its instances](#5-the-rectangle-shader-and-its-instances)
6. [Text: from shaped glyphs to pixels](#6-text-from-shaped-glyphs-to-pixels)
7. [Glyph identity and the atlas](#7-glyph-identity-and-the-atlas)
8. [The text policy](#8-the-text-policy)
9. [Paths](#9-paths)
10. [Blur, layers and textures](#10-blur-layers-and-textures)
11. [OpenGL ES 3.0, the context, and other hosts](#11-opengl-es-30-the-context-and-other-hosts)
12. [Memory and ownership](#12-memory-and-ownership)
13. [Tests](#13-tests)
14. [The pull requests, in order](#14-the-pull-requests-in-order)
15. [Decisions](#15-decisions)

## 1. Summary of the decisions

| Question | Decision |
|---|---|
| Where it lives | In the GL layer, `bibui-gl` (`Bibui.Gl`, `GlRenderer`): designed as a renderer project of its own, `bibui-raster-gl`, and merged with the GL bindings into one layer by #164. Beside the managed and Skia renderers, drawing a `DrawList` into a `GlTarget`. Usable by any host that gives it a GL context: Wayland first, then Silk. |
| Shaders | Three shaders. **Rect** (one source, compiled for its two instance layouts): one instanced SDF shader for rectangles, rounded rectangles, borders, lines, soft edges (shadows), gradients, textures, texture lookups, glyph cells and path coverage cells. **Blur**: one separable Gaussian pass, run twice. **Stencil**: the path module's fan, writing only the stencil. |
| Text | Glyphs are drawn by the rect shader from atlas cells. Each glyph costs one array index, one generation compare and one 16-byte instance written into a mapped buffer. All text of a frame is one instanced draw per atlas page, whatever its styles, unless something drawn between overlaps it. |
| Glyph identity | **A node per drawn glyph** (decided): the text layer gives each (face, size, glyph id, quarter-pixel phase) a node with its identity, metrics and a generation (no pixels), the single source of truth for sizing and drawing. The draw list carries one entry per glyph (node, generation, device position, colour) and no longer knows runs; `Text` holds glyphs, not runs. Strikes stay as the place a font at a size lives. Each renderer's atlas cell is derived from the node (rasterised by the text layer's `GlyphRasterInto` into the renderer's memory) and checked against its generation per glyph (section 7). |
| Atlas | One R8 page of 2048×2048 (4 MiB), made at the first glyph; an RGBA8 page for colour glyphs, made at the first colour glyph. Shelves of fixed cell classes; an LRU per class, and of whole shelves to change a shelf's class. Full means evict, never fail. No shrinking; a second page only if the benchmark shows one thrashing. One upload per page per frame. |
| Text policy | As the issue decided, for every renderer: unhinted x at quarter pixels, the baseline on a whole device pixel, light (vertical-only) hinting below 2× and none from 2×, linear blending (an sRGB framebuffer on the GPU, sRGB tables on the CPU), no mask-gamma table, and ⅛ px of stem darkening at 14 device px and below, tapering to none at 24 px (section 8). |
| Paths | Stencil-then-cover into a coverage cell, behind one function whose input is the draw list's path (verbs, points, fill rule, stroke, transform) and whose output is a coverage cell drawn like a glyph. Flattened fans are kept on the GPU keyed by the path and its flattening scale. |
| Blur | Separable Gaussian on a downsampled copy, two passes. Shadows (mask blur on a rounded rect) need no pass: the rect shader evaluates a blurred rounded rectangle in closed form. |
| GL | OpenGL ES 3.0 and GLSL ES 3.00 on EGL (`EGL_OPENGL_ES_API`). The same shaders run on a desktop GL 3.3 core context (Silk, macOS) with a version line swapped. |
| Per-frame memory | Instances in mapped GL buffers, orphaned each frame. Everything else per frame on one frame arena popped at the frame's end. Glyph nodes, atlas cells and path fans are nodes on arenas with free lists. No managed allocation in a steady frame. |
| Caches per run | None. Nothing is kept per run of text; the text layer's strikes, glyph nodes and caches, and the atlas, are all there is. |
| Order of work | Nine pull requests after this one: stdlib's hash table; strikes as nodes; stdlib's `ShelfPacker`; glyphs, not runs (glyph nodes, the draw list and `Text` redesigned, the managed renderer's CPU atlas); the text policy in every renderer; the GL renderer's core; paths; blur and layers; the switch of `Bibui.App.Wayland`. Each is gated by the benchmark: no regression beyond noise against both baselines, each on its own host (section 14). |

## 2. The baselines, and the targets

Measured with `bibui-bench run` (`tests/bibui-bench`, added by this PR) on
this machine: a Ryzen AI 9 365 with its Radeon 880M, Mesa 26.2.5, Hyprland
0.56.2, Linux 7.2, .NET SDK 10.0.113, Release, JIT. The window floated at
1280×800 logical px on workspace 1 (shown), on a 2880×1800 panel at scale 2,
120 Hz: a **2560×1600 framebuffer on both stacks**. Three runs per stack,
alternating; each cell below is the median of the three runs' figures, and
"spread" is the range of the three CPU medians over their median. The load
average was 1.6–2.6 (the maintainer's session was running).

- **Managed on EGL** is `Bibui.App.Wayland` as #141 left it: the managed
  rasterizer draws on the CPU, `GlCpuFramebuffer` uploads and blits the frame.
- **Skia GL on Silk** is `Bibui.App.SilkSkiaGl`.

Each frame is timed in steps: **build** (`BeginBuild` to `EndBuild`: the
scene's build, layout with the text layer, and recording the draw list),
**draw** (the renderer's `Draw`: the managed raster, or Skia's recording and
flush), **present** (the managed frame's upload and blit; nothing on Skia),
**swap**, and **CPU** = build + draw + present + swap. The wait for the
compositor is not in CPU. **GPU** is `GL_TIME_ELAPSED` around draw and present.
All times in ms.

| Scene | Stack | CPU p50 | p95 | p99 | build p50 | draw p50 | present p50 | swap p50 | GPU p50 | GPU p95 | CPU p50 spread |
|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Throughput | managed on EGL | 2.675 | 4.359 | 5.008 | 0.043 | 1.711 | 0.802 | 0.094 | 0.456 | 0.567 | 2% |
| Throughput | Skia GL on Silk | 0.237 | 0.590 | 0.834 | 0.013 | 0.199 | 0.000 | 0.022 | 0.091 | 0.106 | 5% |
| LongLine | managed on EGL | 4.500 | 6.041 | 8.747 | 0.068 | 3.578 | 0.751 | 0.083 | 0.604 | 0.634 | 2% |
| LongLine | Skia GL on Silk | 0.192 | 0.620 | 0.959 | 0.026 | 0.139 | 0.000 | 0.024 | 0.173 | 0.201 | 2% |
| ShortLines | managed on EGL | 2.769 | 4.394 | 5.078 | 0.176 | 1.682 | 0.792 | 0.096 | 0.451 | 0.537 | 7% |
| ShortLines | Skia GL on Silk | 0.385 | 0.809 | 1.716 | 0.061 | 0.299 | 0.000 | 0.022 | 0.092 | 0.199 | 1% |
| Styled | managed on EGL | 2.830 | 3.901 | 4.950 | 0.488 | 1.335 | 0.801 | 0.095 | 0.451 | 0.528 | 6% |
| Styled | Skia GL on Silk | 1.536 | 1.806 | 2.300 | 0.291 | 1.218 | 0.000 | 0.024 | 0.182 | 0.193 | 1% |
| Unicode | managed on EGL | 3.645 | 4.491 | 7.118 | 0.063 | 2.730 | 0.749 | 0.079 | 0.486 | 0.580 | 4% |
| Unicode | Skia GL on Silk | 0.187 | 0.633 | 0.884 | 0.027 | 0.138 | 0.000 | 0.025 | 0.090 | 0.132 | 1% |
| Changing | managed on EGL | 2.594 | 4.317 | 4.906 | 0.041 | 1.632 | 0.813 | 0.097 | 0.455 | 0.540 | 1% |
| Changing | Skia GL on Silk | 0.100 | 0.163 | 0.861 | 0.009 | 0.059 | 0.000 | 0.023 | 0.089 | 0.101 | 15% |
| ColdAtlas | managed on EGL | 4.250 | 5.890 | 7.140 | 0.058 | 3.282 | 0.807 | 0.100 | 0.485 | 0.579 | 3% |
| ColdAtlas | Skia GL on Silk | 1.501 | 1.945 | 2.463 | 0.010 | 1.457 | 0.000 | 0.030 | 0.093 | 0.162 | 1% |

Counts per frame, allocation, memory and pace. "New cells" counts the
(strike, glyph, quarter-pixel phase) cells a frame draws that no earlier
measured frame drew, as an atlas would; its max is the first measured frame,
which is what a cold atlas would upload for that scene.

| Scene | Stack | glyphs/frame | runs/frame | new cells/frame (p50, max) | cells/frame | alloc B/frame (p50, max) | GC0 | RSS end MiB | frames | wall s | fps |
|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Throughput | managed on EGL | 2282 | 40 | 0, 243 | 235 | 3136, 5272 | 3 | 264 | 9062 | 75.52 | 120 |
| Throughput | Skia GL on Silk | 2282 | 40 | 0, 243 | 235 | 6184, 8472 | 6 | 306 | 9062 | 3.15 | 2879 |
| LongLine | managed on EGL | 11941 | 60 | 0, 256 | 256 | 392, 392 | 0 | 265 | 1200 | 10.00 | 120 |
| LongLine | Skia GL on Silk | 11941 | 60 | 0, 256 | 256 | 392, 392 | 0 | 309 | 1200 | 0.43 | 2771 |
| ShortLines | managed on EGL | 1797 | 384 | 0, 117 | 117 | 392, 392 | 0 | 225 | 1200 | 10.00 | 120 |
| ShortLines | Skia GL on Silk | 1797 | 384 | 0, 117 | 117 | 392, 392 | 0 | 269 | 1200 | 0.56 | 2161 |
| Styled | managed on EGL | 1520 | 1520 | 0, 116 | 116 | 528, 528 | 0 | 227 | 1200 | 10.00 | 120 |
| Styled | Skia GL on Silk | 1520 | 1520 | 0, 116 | 116 | 528, 528 | 0 | 270 | 1200 | 1.92 | 626 |
| Unicode | managed on EGL | 1640 | 155 | 0, 140 | 140 | 392, 392 | 0 | 228 | 1200 | 10.00 | 120 |
| Unicode | Skia GL on Silk | 1640 | 155 | 0, 140 | 140 | 392, 392 | 0 | 282 | 1200 | 0.29 | 4132 |
| Changing | managed on EGL | 2078 | 37 | 0, 242 | 242 | 392, 392 | 0 | 228 | 1200 | 10.00 | 120 |
| Changing | Skia GL on Silk | 2078 | 37 | 0, 242 | 242 | 472, 472 | 0 | 283 | 1200 | 0.17 | 6894 |
| ColdAtlas | managed on EGL | 768 | 12 | 177, 190 | 177 | 172768, 304464 | 7 | 279 | 300 | 2.50 | 120 |
| ColdAtlas | Skia GL on Silk | 768 | 12 | 177, 190 | 177 | 15448, 43136 | 0 | 305 | 300 | 0.47 | 639 |

**What they say:**
- **The text layer is not where the time is.** Build is 0.01–0.06 ms on Skia's
  host for every scene but the styled one (0.29 ms, a field of 1,520 runs);
  the renderer's draw is 4 to 145 times more. On the managed stack, the CPU
  raster (1.3–3.6 ms) and the upload (0.75–0.81 ms) are nearly all of the frame.
- **Skia is fast where its blob cache hits** (steady text: 0.06–0.30 ms of
  draw) and slow where it cannot batch: the styled scene costs 1.22 ms of
  draw for 1,520 glyphs, one `DrawText` per character, and a cold atlas
  1.46 ms.
- **The managed stack's GPU time is the upload and blit of a 16 MB frame**
  (0.45–0.60 ms whatever the scene); Skia's GPU time is 0.09–0.18 ms.
- **Allocation:** 392 bytes a steady frame on both, from outside the
  renderers (the platform and runtime); the throughput scene allocates 3–6 KB a
  frame (the text layer's and, on Skia, the blob cache's) and the cold scene
  15–170 KB.
- **Pace:** the Wayland window is paced by the compositor at 120 Hz, so its wall
  time for the throughput scene (20 M chars, 9,062 frames) is 75.5 s; Silk is
  not paced (swap interval 0) and shows it in 3.2 s. The CPU times are the
  comparable figure. A paced loop lets the CPU idle between frames, which
  makes the same work measure slower than in an unpaced one (build: 0.04–0.07 ms
  on Wayland against 0.01–0.03 ms on Silk for identical work). So the GL
  renderer is to be compared with the managed stack on Wayland, and with Skia
  on Silk on a GL 3.3 context (section 11), each on its own host.
- **Run-to-run spread** is 1–7% of the CPU median (15% on Skia's changing
  scene, whose median is 0.1 ms), so **a regression threshold under about 10%
  of the median cannot be held** on this machine with the maintainer's session
  running.

**Quality, the same on both stacks** (`bibui-bench quality`: #112's measures
read back from each window, section 8): stem of `l` 1.62 px on dark and 1.06 px
on light (1.27 and 1.38–1.39 px in linear light), 10 and 4 of 48 pairs
touching (7 and 7 in linear light).

**The gallery comparison, the noise floor** (`bibui-bench gallery` on each
stack, then `diff`): 78 pages (every page and open state) at 2560×1600.
- Managed on EGL against Skia GL on Silk: SSIM mean 1.0000, median 1.0000,
  **minimum 0.9990** (Texture); no page under 0.98. **0.57% of colour channels
  differ** on average, at most 1.87% (Texture), by up to 68 levels (antialiased
  edges of gradients, strokes and the texture page's scaling).
- Each stack against a second run of itself: every page identical (SSIM 1, no
  channel differs). The pages are deterministic, so any difference is the
  renderer's.
- SSIM over 8×8 windows forgives text and edge differences; the share of
  differing channels shows them. A threshold of SSIM 0.98 flags nothing between
  the baselines; the GL renderer's text policy will move the text pages by
  more than these (by design), so the PR that compares it says which pages
  moved and why.

### The targets

For the GL renderer's first PR (section 14, PR 7), per scene, on the same
machine at the same size. "Renderer CPU" is draw + present: what the renderer
does, not the text layer's build, which this design does not change.

| Scene | Managed on EGL: renderer CPU | Skia GL on Silk: renderer CPU | **GL renderer target** | Why |
|---|---:|---:|---:|---|
| Throughput | 2.51 | 0.20 | **≤ 0.10** | 2,300 glyphs × (1.5 ns lookup + a 16-byte write) + 40 runs; the cells are all warm after the first page |
| LongLine | 4.33 | 0.14 | **≤ 0.10** | 12,000 glyphs, 60 runs, one draw |
| ShortLines | 2.47 | 0.30 | **≤ 0.10** | 384 runs: the per-run work is a compare and a bounds union |
| Styled | 2.14 | 1.22 | **≤ 0.15** | 1,520 runs of one glyph, one draw call instead of 1,520 |
| Unicode | 3.48 | 0.14 | **≤ 0.10** | colour glyphs from their own page, no other cost |
| Changing | 2.45 | 0.06 | **≤ 0.05** | Skia's blob cache makes steady text nearly free; writing 2,100 instances again is ~15 µs |
| ColdAtlas | 4.09 | 1.46 | **≤ 1.2** | rasterising 177 glyphs with FreeType dominates on any renderer; the masks go straight into the page, one upload |
| GPU, every scene | 0.45–0.60 | 0.09–0.18 | **≤ Skia's** | one instanced draw per page, no 16 MB upload |

And for the whole frame on Wayland: **at least 10 times less CPU than the
managed stack in every steady scene**, with the same 392 bytes of allocation
(none from the renderer).

These are what the GL renderer aims at. What every implementation PR must hold
(decided) is weaker and applies to all of them: no scene slower than either
baseline, each on its own host, beyond the run-to-run noise above (section 14).


## 3. The renderer's place

**A renderer of its own** (since #164, in the GL layer `bibui-gl` with the GL
bindings, rather than a project of its own; what follows is the design as
reviewed). `bibui-raster-gl` sits beside `bibui-raster-managed`
and `bibui-raster-skia`. It depends on `bibui-gl` (the GL functions and the
target), `bibui-raster-managed/src` (flattening and stroking, section 9), `bibui-text`
and `bibui-stdlib`. It meets core at the `DrawList`, as the other renderers do,
and takes a `GlTarget`, as `SkiaGlRenderer` does. A host that has a GL context
can use it:

- `Bibui.App.Wayland` switches to it from the managed renderer and
  `GlCpuFramebuffer` (the issue's goal; #141's first step goes).
- A Silk host on a GL 3.3 core context can use it too (section 11), so
  `silk-skia-gl` can go later, when the gallery comparison says it may.

**The managed renderer stays,** as the renderer that needs no GPU (tests,
headless screenshots, the test server), not as a pixel reference. What the two
share is data and code, not pixels: the glyph nodes and `GlyphRasterInto`
(the text layer's, section 7), the atlas packing (`ShelfPacker` in
`bibui-stdlib`), and path flattening and stroking (`Bibui.Raster.Managed`).
The tests of the GL renderer check what each hard case should show (section
13), never equality with the managed renderer.

**Layers (rule A1).** Nothing in core or the text layer knows the GL
renderer. The renderer reads the draw list, and reads (never writes) the text
layer's glyph table through it (section 7).

## 4. The draw list, op by op

**Where the draw list's data lives** (decided after the review, #144; done in
PR 5). The draw list is append-only, written in order, read in order and
thrown away whole each frame, so its data stays contiguous arrays, not
intrusive lists. Each array (the ops, points, path verbs, floats, colours,
glyph entries and texture lookups) is pushed on an arena of its own that only
the draw list pushes onto, so the array is one run of pushes, handed to
renderers as a span; every arena is popped to its start when the next frame
starts recording (rule M4). An array that a frame outgrows moves to an arena
twice the size, once, and a frame recorded after the largest allocates
nothing; with #146 (virtual memory) it will grow in place instead. Only the
kept paths an op names stay a managed list: they are references to
`VectorPath` objects. A `ref` to an op is good until the next op is pushed.

What Skia does for bibui today, op by op (`SkiaOps.Draw`), and what does it in
this renderer. "Rect" is the rect program (section 5); "batch" means the op
becomes instances in the current batch, with no draw call of its own.

| Op | Skia today | This renderer | Program |
|---|---|---|---|
| `Clear` | `canvas.Clear` | `glClearColor` + `glClear` of colour and stencil, before the frame's first batch. | none |
| `PushClip` | `Save` + `ClipRect` | The clip stack is CPU data: each push intersects the rect, mapped through the current transform, with the one below. An axis-aligned clip (every clip bibui records today) is a **clip index** in each instance: a row of the frame's clip table (rect, and corner radii for later). A clip change never breaks a batch. A clip under a rotation becomes a stencil clip (the path module's fan for its quad), which does break it. | Rect (batch) |
| `PushTransform` | `Save` + concat | The transform stack is CPU data. A translation and a uniform scale (nearly all of bibui's) are folded into each instance's coordinates on the CPU. A rotation or skew sets a **transform index** in the instance: a row of the frame's transform table. Text is never rotated (as today: the managed renderer does not draw rotated glyphs; that stays). | Rect (batch) |
| `PushBlendMode` | `Save`, or `SaveLayer` with a blend paint | `SrcOver`: nothing. Otherwise a layer: an offscreen RGBA16F (or RGBA8 sRGB) texture from the render-target pool, at the group's device bounds; drawn into; composited at `Pop`. `Multiply`, `Screen`, `Plus`, `Src` by fixed-function blend; `Overlay` by the rect program sampling a copy of what is under it. | Rect |
| `PushColorMatrix` | `Save`, an opacity layer, or a matrix layer | Identity: nothing. Opacity: a layer composited with that alpha. A matrix: a layer composited through the 4×5 matrix (a rect-program mode, the matrix in the frame's uniform block). | Rect |
| `Pop` | `Restore` | Pops the clip or transform; for a layer, flushes the batches drawn into it and composites it. | Rect |
| `Rect` | `DrawRoundRect(rect, A, B, paint)` | One instance: rect, radii, fill or stroke (border) width, colour or gradient row, mask blur as softness. A dashed stroke goes to the path module. | Rect (batch) |
| `Line` | `DrawLine` | One instance of the segment kind: the SDF of a capsule or a butt/square-capped segment from (A, B) to (C, D) with the stroke width. Dashed: the path module. | Rect (batch) |
| `Path` | `DrawPath(SKPath, paint)`, the `SKPath` kept by id or content | The path module (section 9): a coverage cell, then one instance that draws it with the paint. | Stencil, then Rect |
| `Points` | `DrawPoints` | Points: a rect or circle instance each (round caps are a circle); Lines: a segment instance per pair; Polygon: a segment instance per pair of neighbours, as the managed renderer draws them today. | Rect (batch) |
| `Texture` | `DrawImage`; a runtime shader for a lookup | One instance of the image kind: the texture's handle picks a texture unit, which may break a batch (up to 8 textures share one batch). Formats draw their default look through `GL_TEXTURE_SWIZZLE_*` (R8 grey, A8 white with alpha, BGRA8 swizzled). A lookup samples the source then the table texture, exactly as the SkSL does, in the rect program's lookup mode. An image blur first blurs the texture into a pooled target (Blur), then draws that. | Rect (Blur first if blurred) |
| `BackdropBlur` | `surface.Snapshot` + an image blur | The region is copied out of the framebuffer (`glBlitFramebuffer` into a pooled texture), blurred (Blur), and drawn back as an image instance clipped to the rect. Flushes the batches before it, which it reads. | Blur, Rect |
| `Glyphs` | Since PR 5: consecutive entries of one strike and colour grouped into a positioned `SKTextBlob`, kept across frames under a hash of its glyphs and positions | Redesigned (section 7): a range of `DrawList.GlyphEntries` (node, generation, device position, colour), not a run, extended across consecutive texts. One 16-byte instance per glyph, from the node's atlas cell. No cache per run. | Rect (batch) |

**Gradients** (a paint's `Shading`) are a row of a per-frame ramp texture:
256 texels of sRGB-encoded RGBA8, built on the CPU from the colours and stops
exactly as today (linear, clamped, interpolated in sRGB, unpremultiplied, as
Skia does), uploaded once a frame. The instance holds the row and the
gradient's geometry (start and end, or centre and radius). Sampling an
`SRGB8_ALPHA8` ramp gives linear colour for the blend.

**Batches and order.** A batch is a run of instances that share a program,
the textures bound and the blend state. Paint order is kept: a new instance
may join an earlier batch of its kind only if nothing issued after that batch
overlaps the new instance's bounds. The check is per op (a run of glyphs, a
rect), against at most the last 8 batches, each with its bounds as one
rectangle. A UI's background rects, text and icons rarely overlap each other's
later batches, so a frame is a few batches. When a check is unsure, it starts
a new batch: a new batch is only slower, never wrong.

## 5. The rectangle shader and its instances

**One vertex shader, one fragment shader, a kind per instance.** The vertex
shader expands each instance to a quad (4 vertices from `gl_VertexID`, no
vertex buffer for the quad), grown by the soft edge and one pixel for
antialiasing, and passes the local coordinates to the fragment shader. The
fragment shader computes:

1. **coverage** from the kind: a rounded rectangle's SDF (corner radii, and an
   inner SDF for a border), a segment's SDF, an atlas cell's mask (a glyph, or
   a path's coverage), or 1 for an image; a soft edge (mask blur sigma)
   replaces the 1-pixel ramp with the closed-form blur of a rounded rectangle
   (Gaussian along each axis via `erf`, with the corners approximated as the
   blurred box intersected with the rounded SDF: the usual approximation, close
   to Skia's for bibui's shadows);
2. **clip coverage**: the instance's clip row (an axis-aligned rect today,
   with radii room for rounded clips later), as a 1-pixel antialiased
   coverage, so a clip at a fractional position is soft as Skia's is;
3. **colour** from the paint: the instance's colour, a gradient row sampled
   at the gradient's t, an image sample, or an image through a lookup table;
4. the output: premultiplied linear colour times coverage, blended with
   `ONE, ONE_MINUS_SRC_ALPHA` into the sRGB framebuffer.

The kind is a `flat` integer, so a batch that mixes kinds branches per
instance, uniformly across each quad's fragments.

**Two instance layouts, two streams.** A shape needs float coordinates; a
glyph does not. So shapes and glyphs are two instance buffers, and each batch
is of one stream. The rect shader is one source compiled twice, with the
vertex stage reading one layout or the other (`#define GLYPH_STREAM`); the
fragment stage is the same:

*Shape instance, 48 bytes:*

| Bytes | Field | Type | Notes |
|---|---|---|---|
| 0–15 | `rect` (x0, y0, x1, y1) | 4 × f32 | device px after a folded translation and scale; a segment's ends for the segment kind |
| 16–19 | `radii` (rx, ry) | 2 × f16 | the op's A, B |
| 20–23 | `stroke`, `soft` | 2 × f16 | border or line width; mask blur sigma |
| 24–27 | `color` | RGBA8 | sRGB, straight alpha; linearised in the shader |
| 28–29 | `kind` and flags | u16 | rect, segment, image, lookup, coverage cell; cap style |
| 30–31 | `clip` | u16 | row of the frame's clip table (0: none) |
| 32–33 | `paint` | u16 | gradient row, or texture slot and lookup table slot |
| 34–35 | `transform` | u16 | row of the frame's transform table (0: none) |
| 36–47 | `uv` (u0, v0, u1, v1), and gradient geometry index | 4 × u16 + u32 | texels in the bound texture or page |

*Glyph instance, 16 bytes:*

| Bytes | Field | Type | Notes |
|---|---|---|---|
| 0–3 | `x`, `y` | 2 × i16 | the cell's top-left in whole device px: the pen's integer part plus the cell's bearing. The quarter-pixel phase is in the cell, not the instance. |
| 4–7 | `ax`, `ay` | 2 × u16 | the cell's top-left in its page |
| 8–9 | `w`, `h` | 2 × u8 | the cell's size: a glyph cell is at most 255 px a side; a larger glyph (a huge size) is drawn as a shape instance of the coverage-cell kind |
| 10–11 | `color` | u16 | row of the frame's palette (a texture of RGBA8 sRGB colours, deduplicated per frame) |
| 12–13 | `clip` | u16 | row of the frame's clip table |
| 14 | `flags` | u8 | colour glyph (sample the RGBA page, ignore the palette's RGB) |
| 15 | `page` | u8 | which page of its format |

The palette makes the glyph instance 16 bytes, as asked. A frame's colours are
few (the styled scene, a colour per character, has 6); each glyph entry's
colour is compared with the last one's, and only a change looks the palette
up, through a 64-entry direct-mapped table of the frame's colours. Positions fit i16 for any framebuffer up to 32767 px.

**What the shader assumes, and the zero cases (robustness).**
- An instance with zero area (a 0-width rect, a glyph with an empty mask) is not
  written: the CPU skips it, as the managed renderer skips empty masks.
- A rect with `x1 < x0` is sorted on the CPU (as `Rect.Sorted()` does today).
- Radii are clamped to half the rect's side on the CPU; negative radii are 0.
- The clip and transform rows 0 are "none", and the tables' row 0 is the whole
  target and the identity, so a zeroed instance draws plainly.
- A palette or clip table beyond 65535 rows in one frame flushes the batches
  and starts the tables again (not a failure; a frame with that many clips is
  rare).
- `NaN` or infinite coordinates are dropped on the CPU at the op, once (C6).

## 6. Text: from shaped glyphs to pixels

The benchmark shows where text's time goes today (section 2): on Skia GL a
steady text frame costs the CPU 0.1–0.4 ms, of which the text layer's part
(build, which includes layout and recording) is a tenth; on the managed
renderer nearly all of it is the CPU raster and the upload. The text layer
already caches shapes and line breaks. **So the gain is in the path from
shaped glyphs to pixels**, and the design spends its effort there:

```
text ──(text layer: shaping runs of one style; cluster shapes, line breaks)──▶ glyphs + pen positions, on the Text node
glyphs ──(recording: device position, phase, the glyph's node)──▶ one draw-list entry per glyph: node, generation, position, colour
entry ──(the atlas entry for the node: one index, a generation compare)──▶ one 16-byte instance in a mapped buffer
instances ──(the rect program, one draw per page)──▶ pixels
```

**Per glyph, on the CPU, in a steady frame (the renderer):**
1. Read the entry: node index, generation, device position, colour.
2. `e = Atlas.Entries[node]`; if the index is past the array's end, or
   `e.Gen != gen`, or `e.Cell == 0`, it is a miss (section 7).
3. Write 16 bytes: the cell's page position and size, the integer position
   (`floor(x + 1/8)` plus the node's bearing), the palette row and the clip row.

No hashing, no dictionary, no object, no run, no branch on style: every glyph
stands alone. The quarter-pixel phase is not computed here: it is part of the
node, chosen when the glyph was recorded (section 7). The palette row is found
through a 64-entry direct-mapped table of the frame's colours, keyed by the
colour itself: a compare per glyph, a lookup only when the colour changes.

**How cheap is that?** 2.5 ns per glyph for the lookup and the generation
compare, 30 µs for the 12,000-glyph scene (section 7 has the measurement).
The rest is writing 16 bytes.

**Streaming the instances.** GLES 3.0 has `glMapBufferRange`. Each stream is
one buffer object:
- At the frame's start it is orphaned and mapped whole with
  `GL_MAP_WRITE_BIT | GL_MAP_INVALIDATE_BUFFER_BIT`: the driver gives fresh
  memory if the GPU still reads last frame's, so there is no stall and no
  fence.
- Instances are written straight into the mapping, in order.
- At a flush point (a layer, a path's stencil pass, a backdrop blur, the end of
  the frame) the buffer is unmapped, the batches so far are drawn, and the
  rest of the buffer is mapped again with `GL_MAP_INVALIDATE_RANGE_BIT |
  GL_MAP_UNSYNCHRONIZED_BIT` from the first unused byte: within a frame the
  buffer is append-only, so nothing the GPU will read is written again.
- Its size is the largest frame's so far, rounded up to a power of two. A frame
  that runs out flushes, orphans a buffer twice the size, and goes on. Growing is
  not a failure path, and a steady frame never grows it (M5).

A ring of three buffers with fences would also work on GLES 3.0
(`glFenceSync` is core). Orphaning is chosen because it needs no fences and
no ring bookkeeping, and Mesa implements it without a copy. The benchmark
(`gpu` and `present`) will show if it stalls; if it does, the ring is the
fallback, behind the same writer.

**On the GPU,** all glyphs on one page in one batch are one
`glDrawArraysInstanced(GL_TRIANGLE_STRIP, 0, 4, n)`. A colour change, a weight
change (another node) or another clip changes only instance fields. **The
styled scene (a colour and a weight change on every character) is therefore one
draw call**, where the Skia renderer makes 1,520 `DrawText` calls and the
managed renderer blends 1,520 runs one by one.

**What is kept between frames:** the text layer's caches (cluster shapes, line
breaks, strikes and glyph nodes) and the atlas. Nothing per run of text, nothing keyed
by a hash of glyphs. A collision cannot draw another run's glyphs, because
nothing is looked up by hash at draw time.

## 7. Glyph identity and the atlas

### What exists today

| Cache | Where | Keyed by | Holds | Evicted |
|---|---|---|---|---|
| Strikes | `TextEngine._strikes` | (font, size bits) | a `FontStrike`: FT_Size, HarfBuzz font, metrics, `float[] _advances` (one per glyph id of the font, NaN until loaded), `Direct[256]` (char → glyph, advance) | never |
| Cluster shapes | `Fonts.ClusterSlots` → `Fonts.Clusters` | 64-bit hash of a cluster's chars and style | glyph ids (≤ 8), points, advance; an LRU ring | LRU, 1024 slots |
| Wraps | `Fonts.Wraps` | text hash, style, width | lines | after 60 frames unasked |
| Glyph masks (managed) | `ManagedRenderer._glyphs` | strike → (glyph, antialias, phase) | a `GlyphMask` class with its own `byte[]` | never |
| Text blobs (Skia) | `SkiaOps._blobs` | 64-bit hash of face, size and glyph ids | an `SKTextBlob` | touch-evicted |

Two things stand out. Layout already looks glyphs up by (strike, glyph id)
in a direct array (`_advances`, and `Direct` for chars below 256), never by
hash. And the managed renderer's masks are kept forever, one managed array
each.

### The decision: a node per drawn glyph

Decided in the review of this design (#144, "Decided after the design
review"): **the drawing side works on individual glyphs.** Every glyph drawn has
a node in the text layer, keyed by (face, size, glyph id, quarter-pixel
phase), holding its identity and metrics and a generation, **not its pixels**
(decided: the text layer keeps no masks). The node is the single source of
truth; the draw list carries it per glyph; the renderer's atlas cell
is derived from it and checked against its generation per glyph. Of the other
shapes measured (below), only the per-strike table was faster, by a
nanosecond a glyph; it is not taken: the simplicity of glyphs that each stand
alone is worth more than that.

| Shape | ns per glyph | 12,000 glyphs | Draw list per glyph | Generation compared |
|---|---:|---:|---:|---|
| The renderer's `Dictionary` keyed by a record struct | 4.4–4.8 | 53–58 µs | 10 bytes and a run op | none: the key must cover every input (S4) |
| The renderer's open-addressing table, packed 64-bit key | 2.4 | 29 µs | 10 bytes and a run op | none |
| **A node per glyph, its generation in the draw list (decided)** | **2.5** | **30 µs** | **20 bytes, no run** | **per glyph** |
| A table per strike indexed by glyph id, the strike's generation per run | 1.5 | 18 µs | 10 bytes and a run op | per run |

### The text layer: strikes and glyph nodes

**Strikes stay, as the place a font at a size lives.** A strike holds what is
shared by every glyph at that size: the FreeType size, the HarfBuzz font, the
line metrics, `Direct[256]` (char to glyph id and advance, layout's fast path)
and the advance of each glyph id (`float[] _advances` today). Shaping and
measuring go through strikes, as today. Strikes become nodes on an arena, with
a generation and an LRU, instead of objects kept forever in a dictionary.

**Glyph nodes are what is drawn.** One per (strike, glyph id, phase), on an
arena of the text layer's, reused through a free list:

```
struct GlyphNode               // Fonts.Glyphs[index]; index 0 is nil, never drawn
{
    int Next, Prev;            // the nodes' LRU while used; the free list (Next) while free
    uint Gen;                  // counted up each time the node is freed (S6)
    int Strike;                // its strike node: the face and the size
    ushort Glyph;              // the font's glyph id
    byte Phase;                // 0..3: the x offset, in quarter pixels, it is rasterised at
    byte Format;               // GlyphFormat: Empty (nothing to draw), Coverage (A8), Color (premultiplied BGRA)
    float Advance;             // the strike's advance for the glyph: copied once, it never changes
    short Left, Top;           // the raster's top-left from the integer pen and the baseline
    ushort Width, Height;      // the raster's size in px; 0 for an empty glyph (a space)
    ulong LastFrame;           // the frame that last recorded it
}
```

- **Found without hashing.** Each strike has a table from (glyph id, phase) to
  node index, in blocks of 256 glyph ids made as glyphs are first drawn (a
  font of 65,000 glyphs does not cost a full table per size):
  `node = strike.NodeBlocks[glyph >> 8][(glyph & 255) * 4 + phase]`, 0 when it
  has none yet.
- **Made when it is first recorded, without its pixels.** Making a node loads
  the glyph with the text policy's flags, darkening and phase (section 8) and
  reads its raster's box from the outline's control box (what
  `FT_Render_Glyph` would cover: the box in 26.6, floored and ceiled to whole
  pixels) or, for a colour bitmap, the bitmap's size scaled to the strike. So
  `Left`, `Top`, `Width`, `Height` and `Format` are known before anyone
  rasterises it. Nothing is rendered and nothing is kept but the numbers.
- **Freed after 600 frames unrecorded.** Recording a node moves it to the front
  of the LRU (once a frame: it compares `LastFrame` first). At `FontsEndFrame`,
  after the frame's draw list has been drawn, nodes at the back unrecorded for
  600 frames are freed, a bounded number a frame, and their `Gen` is counted
  up. A strike unused for 600
  frames is freed with all its nodes. So a node never changes meaning within
  a frame, and in an app with a few fixed sizes nothing is ever freed.
- **Sizing and drawing agree by construction.** Layout measures with the
  strike's advances; a node's advance is the same number, copied at its
  making, and its phase is a quarter-pixel offset of that same pen. The four
  phases of a glyph are four nodes, because they rasterise to four different
  coverages.

**Rasterising is a transformation the text layer offers** (decided). It stays
in the text layer because it is FreeType (the face, its size and its one
glyph slot are the text layer's), and it writes only memory the caller gives:

```
public readonly record struct GlyphRef(int Node, uint Gen);   // what a draw-list entry names

/// The node's raster box and format: what a caller sizes its memory by.
/// Default (Width 0, Format Empty) for a stale or nil ref.
public static GlyphBox GlyphBoxOf(Fonts fonts, GlyphRef glyph);
public readonly record struct GlyphBox(short Left, short Top, ushort Width, ushort Height, GlyphFormat Format);

/// Writes the glyph's raster into `into`, row by row, `stride` bytes apart:
/// Width × Height bytes of coverage for Coverage, Width × Height × 4 bytes of
/// premultiplied BGRA for Color, rendered with the text policy's flags,
/// stem darkening and the node's phase. Returns false, and writes nothing,
/// when the ref's generation is not the node's or `into` is too small.
public static bool GlyphRasterInto(Fonts fonts, GlyphRef glyph, Span<byte> into, int stride);
```

- **A caller learns the size** from the node, before it rasterises: through
  `GlyphBoxOf`, or the same fields in the read-only glyph table the draw list
  hands over. It reserves `Width × Height × bytes-per-pixel` in its own memory
  (an atlas cell, a staging area) and passes that span.
- It is called on the text layer's thread, the loop's, as every text-layer
  call is: FreeType's face and slot are not shared across threads.
- It loads the glyph a second time (once to make the node, once to
  rasterise). The load is the cheaper half of FreeType's work; the cold-atlas
  scene, where it matters most, will show the cost in the benchmark.
- Today's `GlyphMasks` rendering (load flags, phase translation, colour
  bitmaps scaled to the strike, #123's colour work) moves from `bibui-glyphs`
  into this function; `MaskGamma` goes (section 8), and `bibui-glyphs` with
  them.
- **Rule T1** ("the text layer draws nothing") needs no rewording, only a
  note: the text layer still draws nothing and holds no pixels; writing one
  glyph's coverage into the caller's memory is a transformation of its data,
  like measuring.

**Cluster shapes keep glyph ids,** as now. They are keyed by the style, not a
strike node, and glyph ids do not go stale.

### The `Text` node and the draw list

**Shaping keeps runs; nothing after it does.** HarfBuzz shapes a run of one
font and style, so the text layer's walk (today `RunsFromChars` →
`RunsWalk`) still goes run by run inside. What it hands out is glyphs:

```
struct TextGlyph               // Fonts.FrameGlyphs: the frame's glyphs, a slice per text
{
    int Strike;                // the strike it is set in (its style's, or the cluster face's)
    ushort Glyph;
    float PenX, PenY;          // from the text's start, physical px, y down (HarfBuzz offsets)
}
```

- `TextLayer.GlyphsFromChars(fonts, chars, style)` returns a `GlyphSpan` (a slice
  of the frame's glyphs, with the frame it was made in), replacing
  `RunsFromChars`/`RunHandle`/`TextRun`. Its width is the last pen plus the
  last advance, as `WidthOfRuns` computes today.
- **`Text` holds a `GlyphSpan`** (today `Text.Runs`), made by layout when it
  measures the text and reused by recording in the same frame, as the runs are
  today. A style change inside a text is just another strike on some glyphs.

**The draw list carries one entry per glyph.** `DrawOpKind.Glyphs` stays only as
a place in paint order: its range names entries, not a run. Consecutive glyph
draws with nothing between them extend the same op, so a paragraph, a styled
field or a whole page of labels is one op.

```
struct GlyphEntry              // DrawList.GlyphEntries: 20 bytes
{
    int Node;                  // the glyph node
    uint Gen;                  // its generation when recorded
    Vector2 Position;          // the pen, device px: the transform is already applied
    Rgba Color;
}
```

- **Positions are in device pixels.** The node's phase must be chosen where the
  glyph is recorded, so recording applies the current translation and uniform
  scale (which the recorder already emits as ops, and now also keeps as one
  matrix on a stack), picks the strike at the device size, and the phase from
  the device x. A glyph under a rotation or skew is not drawn, as the managed
  renderer does not draw it today. Clips still come from the op stream.
- The glyph table is handed to renderers with the draw list, as a read-only
  view (`DrawList.GlyphTable`: the nodes, for their boxes and formats), with the
  `Fonts` it came from for `GlyphRasterInto`, as faces and paths are handed
  over today. Renderers read it; only the text layer writes it.

**Who reads runs today, and what changes for each:**

| Reader | Today | After |
|---|---|---|
| Layout (`BibuiRuntime` measuring a `Text`) | `RunsFromChars`, `WidthOfRuns` | `GlyphsFromChars`, the span's width |
| Recording (`DrawContext.DrawTextTop`, `DrawText`, `DrawGlyphCentered`) | `DrawRuns` pushes a `Glyphs` op per run | walks the span: per glyph the device position, phase, node (made on first use) and an entry |
| The text layer's own widths and wraps (`WidthFromChars`, `LinesFromText`, word widths) | `WidthOfRuns(RunsFromChars(...))` | the span's width; the fast paths (`GlyphDirect`) are unchanged |
| The managed renderer | per run: the strike from face and size, `GlyphMasks.PlacedFromGlyphs`, a mask dictionary, `MaskGamma` | per entry: the node's cell in its own CPU atlas (rasterised into it on first use, checked by generation), placed at `floor(x + 1/8) + Left`, `floor(y + 0.5) − Top`, blended in linear light (section 8). Its mask dictionary goes |
| The managed renderer's damage tracking (`DamageFrame`) | hashes a `Glyphs` op's face, size, glyphs and positions | hashes its entries (node, generation, position, colour) |
| The Skia renderer, while it remains | a blob per run, cached by a hash of face, size and glyphs | groups consecutive entries of one strike and colour into a positioned run per frame, its glyph ids and face from the nodes; its blob cache keeps working with positions now in its key. Skia renders its own masks, so its pixels are as today's |
| Hit testing, the caret and selection | do not read runs: they measure chars (`ScanCluster`, `WidthFromChars`, `CharAtX`, `StyledText.Measure`) | unchanged |

### The renderer's atlas entry: derived, checked per glyph

```
struct AtlasEntry              // Atlas.Entries[node index]: grown lazily, by doubling
{
    uint Gen;                  // the node generation the cell below was made for
    int Cell;                  // the atlas cell; 0: none
}
```

**It is derived, and cannot disagree unnoticed** (S1):
- The glyph node is the only truth. An entry is a cache of the cell made from
  one node at one generation. **Every glyph compares** the generation in its
  draw-list entry with the atlas entry's. A mismatch, an index past the array's
  end, or a 0 cell is a miss, which **derives again**: the old cell is freed, a
  cell of the node's box is taken, the text layer rasterises the node into it
  (`GlyphRasterInto`), and `Gen` is set. It never means
  "draw what is there".
- **Dropping every atlas entry changes nothing but speed** (S4): the next frame
  misses on every glyph and draws the same pixels.
- **Nothing flows back:** the renderer never writes the glyph table, and the
  text layer never reads the atlas.
- **The renderer never sees a node freed within a frame:** nodes are freed at
  `FontsEndFrame`, after the frame is drawn. A draw list held past its frame
  breaks S5 already; if one is drawn anyway, its generations no longer match
  and its glyphs miss, rather than draw another glyph.

**Every renderer has its own atlas** (decided), derived from the glyph
nodes in this one way:
- **The GL renderer:** a GPU atlas. A miss rasterises into the page's CPU
  staging (the renderer's), and each page uploads its dirty rows once a frame.
- **The managed renderer:** a CPU atlas in the same shape (pages, shelves, an
  LRU, cell nodes on a free list), its pages on arenas, replacing its mask
  dictionary. It draws a glyph by blending from its cell, with the page's
  stride.
- Each checks the node's generation on every use. Dropping either atlas
  changes nothing but speed (S4): the glyphs are rasterised again.

**What is shared, and what stays separate:**
- *Shared:* the glyph node, the one record every renderer draws from (Skia from
  its glyph id); `GlyphRasterInto`; the node, arena, free-list and hash-table
  shapes (`bibui-stdlib`; the hash table for what is found by hash: cluster
  shapes, wraps and strikes by style key, never glyphs); and **the atlas
  packing**, below.
- *Separate:* each renderer's pixels, pages and GPU objects. The text layer holds
  no pixels and no GPU data (A2); renderers hold no metrics and write nothing of
  the text layer's (A1, A4). Data crosses through the draw list; pixels cross
  only into memory a renderer owns.

**The packing, shared as plain data, in `bibui-stdlib`.** Both atlases need
the same allocator: pages cut into shelves of fixed cell classes, cell nodes on
a free list, an LRU per class and of shelves, and the eviction steps below. It
knows nothing of pixels, glyphs or GL: it hands out a cell's page, x, y and
class, and says which cell it evicted (and the owner index the caller stored
in it, here the node), so the caller clears its entry. That is a data structure
any layer may use, so it lives at the bottom, in `bibui-stdlib`
(`ShelfPacker`), beside the arena and the lists, with two callers: the managed
renderer's CPU atlas and the GL renderer's GPU atlas (E6). Putting it in
`bibui-text` would give the text layer a concern that is not text (A2), and in
one renderer would make the other depend on it.

### The atlas

Sized from the benchmark's cells (section 2's `cells_*` rows: the area is the
masks' with a pixel of padding, at 2× on this machine):

| Scene | distinct cells | their area (kpx, 1 px padding) | hit rate |
|---|---:|---:|---:|
| Throughput | 256 | 63 | 100.00% |
| LongLine | 256 | 63 | 100.00% |
| ShortLines | 117 | 28 | 99.99% |
| Styled | 116 | 23 | 99.99% |
| Unicode | 140 | 266 | 99.99% |
| Changing | 279 | 87 | 99.99% |
| ColdAtlas | 53186 | 46636 | 76.92% |


The steady scenes draw 116–279 distinct cells, 23–266 kpx with padding (the
Unicode scene's emoji are the large ones, and are colour). A 2048×2048 page is
4,194 kpx: 15 times the largest steady scene. The cold-atlas scene draws
53,000 cells over 300 sizes (46.6 Mpx): more than any page holds, so it
evicts by design, while each of its frames needs only ~180 cells.

**Layout.**
- **One R8 page, 2048×2048 (4 MiB)**, made at the frame that draws the first
  glyph (on the GL renderer, with a CPU staging page of the same size on an
  arena, touched only where cells are; on the managed renderer the CPU page is
  the atlas). One page holds every steady scene's cells 65 times over.
- **An RGBA8 page, 1024×1024 (4 MiB),** for colour glyphs (CBDT bitmaps, COLR
  layers), made at the first colour glyph. Emoji at text size are ~40×40 px at
  2×, so one page holds over 600 of them. Paying only when used follows E2.
- **Shelves of fixed cell classes.** A page is cut into horizontal shelves as
  needed. A shelf takes one class, a cell size rounded up: widths and heights
  in steps of 4 px to 32, of 8 to 64, of 16 to 128, of 32 to 255. All cells of
  a shelf are one size, so a freed cell is exactly reusable and nothing
  fragments. The waste of rounding up is at most a quarter of a cell's area
  at text sizes, which the generous page pays for.
- **Cells are nodes** (`AtlasCell`: page, x, y, class, LRU links, the frame
  it was last drawn), on an arena with a free list, in a list per class: free
  cells, and used cells in LRU order. Drawing a cell moves it to the front of
  its class's LRU: a doubly linked list unlink and push, two writes, per glyph
  that is not already at the front (a frame touches each cell once at most:
  the touch compares the cell's frame with the current one first).

**Full is not a failure** (M5):
1. A class with a free cell uses it.
2. Else a new shelf for the class, if the page has room.
3. Else the class's least recently used cell, if it was not drawn this frame.
   The cell holds its node index, so eviction clears exactly that atlas
   entry's `Cell`.
4. Else the shelf whose newest cell is oldest, if not drawn this frame, is
   emptied (its cells evicted as in 3) and given to this class.
5. Else every cell on the page is in this frame. The batches so far are drawn
   (a flush), the frame's mark is advanced, and step 3 runs again. Only a frame
   that draws more than a page of distinct glyphs (the cold-atlas scene's
   worst frame uses 2% of one) gets here.

**No shrinking.** A page is never made smaller. A second page of a format is
made only if the benchmark shows one page evicting cells drawn in the last
few frames in a steady scene; none of the scenes does.

**Uploads, once per page per frame (GL).** A miss rasterises the node into the
page's staging (`GlyphRasterInto` with the page's stride) and widens the
page's dirty row band. The staging is the renderer's; the node stays the
truth. Before the frame's first draw, each page with a
dirty band uploads it with one `glTexSubImage2D` (`GL_UNPACK_ROW_LENGTH` is
the page's width, core in GLES 3.0). A steady frame uploads nothing.

**Glyphs too large for a cell** (over 255 px a side, at huge sizes) are not
cached in the atlas (decided): each time one is drawn, it is rasterised into
a pooled staging area and uploaded into a pooled texture (GL), or blended
straight from a scratch arena (managed), and drawn. The benchmark has
none.

## 8. The text policy

Decided in the issue, stem darkening included (#144, "Text policy (decided)"), for every renderer; here is how it is implemented, and the pictures it was decided from.

1. **x: unhinted, at quarter pixels.** The advances are HarfBuzz's and
   FreeType's linear ones, as layout uses today (unchanged), so what is
   measured is what is drawn. A glyph lands at `floor(x + 1/8)` with its phase
   `0..3` moved into the outline (`FT_Outline_Translate`) before rendering, as
   today. The phase is part of the glyph node (section 7).
2. **y: the baseline on a whole device pixel.** `floor(y + 0.5)` of the
   baseline in device px, as today, whatever the box's origin at a fractional
   scale.
3. **Hinting: light below 2×, none from 2×.** `FT_LOAD_TARGET_LIGHT` (vertical
   only) instead of today's `FT_LOAD_TARGET_NORMAL | FT_LOAD_FORCE_AUTOHINT`.
   The line is a device scale of 2: at 2× the pictures with light hinting
   and with none are the same by both measures (stem 2.47 px, no pair touching),
   and unhinted keeps the designer's shapes. It is a load flag chosen per
   strike's scale, so it costs nothing.
4. **Linear blending** (revised by #164: **linear light for text only**; the
   rest of this item is the design as reviewed). The GL renderer has no sRGB
   framebuffer, surface or texture: everything blends in sRGB values, as
   browsers and Skia do, gradients interpolate in sRGB values, and text gets
   its linear-light look from a coverage correction per colour in the text
   shader, so the result equals a linear blend over an opaque ground of the
   opposite lightness. As reviewed: the window surface is made with
   `EGL_GL_COLORSPACE = EGL_GL_COLORSPACE_SRGB` (core in EGL 1.5), so the
   framebuffer is sRGB: the GPU decodes on read and encodes on write, and
   blending happens in linear light. Colours enter the shader as sRGB and
   are linearised there (the palette and ramps are `SRGB8_ALPHA8` textures, so
   the sampler does it). The mask's coverage is used as it is. **The
   mask-gamma table and its contrast go**, from every renderer (below).
5. **Stem darkening: ⅛ px at 14 device px and below, tapering to none at
   24 px** (decided). The node's outline is widened on x only with
   `FT_Outline_EmboldenXY(outline, strength, 0)` before it is rendered, by
   `strength = 8/64 px` at 14 px and below, `8/64 · (24 − size) / 10` between
   14 and 24 px, and 0 above: one number per strike, applied when a node's
   node is loaded and rasterised, the same for every colour, so both themes stay equal in
   linear light. It is milder than Adobe's curve in FreeType's CFF engine
   (0.4 px on a stem of 0.5 px or less, 0.275 px on a 1 px stem, none from
   2.333 px), which FreeType's documentation pairs with linear blending as this
   policy does; FreeType's autohinter has the same idea, experimental and off
   by default; macOS dilates by the text's colour instead, which this policy
   does not do. It is tuned from `bibui-bench quality`.

**The pictures.** #112's measures, redone with `bibui-bench policy` on the CPU:
the quality line as bibui's text layer lays it out (Inter 400, 14 device px,
bibui-dark and bibui-light), each glyph loaded and rendered by FreeType with
each policy's flags, placed as the policy places it, and blended as it blends.
Variant A reproduces today's text (below).

"Stem" is the coverage summed across the `l`'s advance on a row at 0.6 em.
"Touching" is #112's test: a pair of letters with no column under 25%
coverage between them on every row of the x-height band. Each is measured two
ways: in **sRGB values** (how the pixels are stored, close to how bright they
look) and in **linear light** (where a linear blend keeps the mask's own
coverage; the issue's "physically").

| Variant | Hinting | Blend | Darkening | Dark: stem (sRGB / linear) | Dark: touching (sRGB / linear) | Light: stem (sRGB / linear) | Light: touching (sRGB / linear) |
|---|---|---|---|---:|---:|---:|---:|
| **A: today** | full, autohinter | mask gamma | none | 1.62 / 1.27 px | 10 / 7 of 48 | 1.06 / 1.38 px | 4 / 7 of 48 |
| B | light | mask gamma | none | 1.61 / 1.26 | 11 / 1 | 0.98 / 1.39 | 0 / 4 |
| **C: the policy** | light | linear | none | 1.60 / 1.24 | 11 / 1 | 0.85 / 1.24 | 0 / 1 |
| D | light | linear | ⅛ px | 1.70 / 1.36 | 13 / 4 | 0.95 / 1.36 | 0 / 4 |
| E | light | linear | ¼ px | 1.82 / 1.49 | 18 / 4 | 1.08 / 1.49 | 0 / 4 |
| F | none | linear | none | 1.60 / 1.24 | 11 / 0 | 0.85 / 1.24 | 0 / 0 |
| G: 28 px (2×) | light | linear | none | 2.88 / 2.47 | 0 / 0 | 2.15 / 2.47 | 0 / 0 |
| H: 28 px (2×) | none | linear | none | 2.88 / 2.47 | 0 / 0 | 2.15 / 2.47 | 0 / 0 |

The windows agree with A: `bibui-bench quality` on both baselines measures
1.62 / 1.27 px and 10 / 7 pairs on dark, 1.06 / 1.38–1.39 px and 4 / 7 on light,
so the CPU drawing above is today's text.

Dark theme, 3×, top to bottom A to F:

![The quality line on bibui-dark: A to F](gl-renderer/sheet-bibui-dark.png)

Light theme:

![The quality line on bibui-light: A to F](gl-renderer/sheet-bibui-light.png)

**What the pictures say:**
- **Light hinting with linear blending (C) fixes the touching:** 1 pair of 48
  touches in linear light on either theme, against 7 today. In sRGB values the
  dark theme still counts 11, because light-on-dark fringes are bright in
  sRGB values even when their coverage is low; the pictures show the gaps.
- **Linear blending makes the weight equal physically** (1.24 px on both
  themes, against 1.27 and 1.38 today) **but not as stored:** dark-on-light
  gets thinner (0.85 px in sRGB values, against 1.06 today) and light-on-dark
  stays as it was (1.60 against 1.62). On the light theme, C looks lighter
  than today; that is the "thin" the issue's point 4 expected.
- **Darkening by ⅛ px (D)** brings the light theme back near today's weight
  (0.95) and leaves the dark theme a little heavier (1.70), with 4 pairs
  touching in linear light on each. **By ¼ px (E)** matches today's light weight
  (1.08) but makes the dark theme heavier than today (1.82) and its pairs touch
  more (18 in sRGB values).
- At 2× (G, H), nothing touches and hinting makes no difference.
- At 14 px, no hinting (F) measures the same as light hinting (C), with 0
  pairs touching instead of 1. Light hinting's gain, sharp x-heights and
  baselines, is not something these two measures see; the decided policy keeps
  it below 2×.

**Decided: D**, ⅛ px of horizontal darkening at 14 device px and below,
tapering to none at 24 px (item 5 above). It brings the light theme back near
today's weight without making light text on dark bold.

**Every renderer follows the policy** (decided). Both atlases are filled by
the text layer's `GlyphRasterInto`, so the managed renderer draws the same
coverage as the GL renderer, and it moves to linear blending on the CPU: per covered pixel it decodes the
destination through a 256-entry sRGB-to-linear table, blends, and encodes
through a 4096-entry linear-to-sRGB table, the cost the benchmark's managed
scenes then show. `MaskGamma` goes. The Skia renderer, while it remains,
renders its own masks and keeps its own blending; it is the one exception,
and goes with `silk-skia-gl`. The fixtures are re-recorded.

## 9. Paths

**The boundary.** All of path drawing is one function of the renderer's path
module:

```
CoverageCell PathCoverage(ref PathModule m, in PathInput input)

struct PathInput
{
    ReadOnlySpan<PathVerb> Verbs;  ReadOnlySpan<float> Args;   // as the draw list carries them
    int KeptId;                 // VectorPath.Id, or -1 for a payload path (keyed by its content)
    FillRule Rule;              // non-zero or even-odd
    StrokeSpec Stroke;          // width, cap, join, miter, dash; width 0: a fill
    Matrix2x2 Linear;           // the transform's linear part: what flattening depends on
    Vector2 Subpixel;           // the translation's fraction, in quarter pixels
}
```

Its output is an atlas cell of coverage (R8, the glyph page or a page of its
own), which the rect program draws with the op's paint, exactly as it draws a
glyph. The rest of the renderer knows only that a path became a coverage cell.
Swapping the method (CPU masks from the managed rasterizer, or another GPU
technique) changes this one function.

**Stencil-then-cover, inside it:**
1. **Flatten** on the CPU: curves to line segments at a tolerance of ¼ device
   pixel under `Linear`. Strokes are expanded to polygons first, with the
   managed rasterizer's stroker (`Bibui.Raster.Managed`'s `PathStroker`,
   `Dasher`), which already matches the fixtures.
2. **Fan:** each contour becomes a triangle fan from its first point.
3. **Stencil:** the fan is drawn into a 4× multisampled R8 coverage target
   (a renderbuffer from the pool, at the cell's size, with an 8-bit stencil),
   colour writes off: even-odd with `GL_INVERT`, non-zero with
   `GL_INCR_WRAP`/`GL_DECR_WRAP` by facing (two-sided stencil, GLES 3.0 core).
4. **Cover:** one quad over the bounds, writing 1 where the stencil is not 0 and
   zeroing the stencil. Antialiasing is the 4× multisampling.
5. **Resolve** the target into the cell with `glBlitFramebuffer`.

**Why into a cell, not onto the window:** the window's framebuffer stays
single-sampled (4× multisampling 2560×1600 would cost 4 times its memory and
bandwidth on every frame for the few paths a UI has), a path batches with
everything else once it is a cell, and **an unchanged path at the same scale
and subpixel offset is not drawn again at all**: icons, which are most of
bibui's paths, become cells like glyphs.

**The cache, keyed by the path and its flattening scale:**
- **Key:** (`KeptId`, or the 128-bit content hash of a payload path as today)
  + the linear transform's scale, quantised to 1/64 + the stroke's
  parameters. Curves flatten to a tolerance in device pixels, so the scale is
  part of the key; a translation is not. The subpixel offset keys the coverage
  cell, not the fan.
- **Holds:** the fan's vertices, in one shared vertex buffer of the module's
  (a range in it, from a free list of power-of-two blocks), and the coverage
  cells made from it (per subpixel offset, as a glyph's per phase).
- **Dropped** when no frame has drawn it for 120 frames (an LRU walked at the
  frame's end, nodes on a free list, M4/M5), or when the vertex buffer needs
  its block and it is the oldest.
- **A path that changes every frame** (a payload path with new content, an
  animated chart) misses every frame, flattens and stencils once per frame,
  and its old entry ages out.

## 10. Blur, layers and textures

**Blur (its own program, two passes).** A separable Gaussian: a horizontal
pass into a pooled target, then a vertical pass, each sampling between texels
to take two taps per fetch (linear sampling), with up to 32 weights from a
uniform array. For sigma over 4 px the source is first halved (repeatedly, a
box filter per halving) so the kernel stays within 32 taps, and the result is
drawn back scaled up; the error is within what bibui's backdrop and image blurs
show. Edges are transparent beyond the source, as the managed renderer's
`ImageBlur` is.
- **Backdrop blur:** the region is copied out with `glBlitFramebuffer` (it
  must be flushed first), blurred, and drawn back clipped. Bibui's `Region`
  is in device pixels already.
- **Image blur** on a texture op: the texture is blurred into a pooled target
  grown by the blur's reach, then drawn.
- **Mask blur** (shadows) on a rounded rect: no pass; the closed form in the
  rect program. On a path: the coverage cell is blurred into a cell grown by
  3 sigma.

**Layers** (blend modes other than SrcOver, colour matrices, opacity): a pooled
RGBA8 render target holding sRGB values (#164) at the group's clipped device bounds; batches are
flushed into it; at `Pop` it is drawn as an image instance with the mode's
blend state or the matrix. Targets are pooled by size class (power-of-two
sides) and reused; a target unused for 120 frames is freed.

**Textures** made by the app (`CreateTexture`, `UpdateTexture`,
`ReleaseTexture`, the same calls as the other renderers): a `TextureTable` of
GL textures, as `SkiaGlRenderer` keeps; the app owns each texture's lifetime.
A Stream texture's update is `glTexSubImage2D` into the same texture.

## 11. OpenGL ES 3.0, the context, and other hosts

**The context switch (from #141's desktop GL 3.3 core).**
- `EglWindow` binds `EGL_OPENGL_ES_API`, chooses a config with
  `EGL_RENDERABLE_TYPE = EGL_OPENGL_ES3_BIT` and an 8-bit stencil, makes a
  context with `EGL_CONTEXT_MAJOR_VERSION 3`, and makes the window surface with
  `EGL_GL_COLORSPACE = EGL_GL_COLORSPACE_SRGB`. Start-up checks the client API
  list for `OpenGL_ES` instead of `OpenGL`.
- `GlFunctions` loads the GLES 3.0 functions it binds (the names are the same
  as desktop GL's for everything the renderer uses).
- **What changes:**
  - GLES has no `GL_FRAMEBUFFER_SRGB` switch: an sRGB surface always encodes on
    write. So the issue's `GL_FRAMEBUFFER_SRGB` becomes the surface's colour
    space; on a desktop GL context (Silk) it is `glEnable(GL_FRAMEBUFFER_SRGB)`
    on an sRGB-capable default framebuffer.
  - `GlCpuFramebuffer` (the managed renderer's route) must not be blitted onto
    an sRGB surface as linear data, or its frame would be encoded twice: its
    texture becomes `GL_SRGB8_ALPHA8`, so the blit decodes and encodes back
    to the same bytes. It stays, for the managed renderer on a GL window.
  - Timer queries are `EXT_disjoint_timer_query` (Mesa has it); the benchmark
    loads both names.
  - Textures: `BGRA8` uploads go through `GL_EXT_texture_format_BGRA8888` where
    present, else a swizzle (GLES 3.0 core).
- **WebGL 2** is GLES 3.0: the same shaders would run in the browser platform
  later.

**Silk.** GLFW can make a GLES 3.0 context on Linux (EGL) and on Windows (where
drivers offer `WGL_EXT_create_context_es2_profile`, or through ANGLE), but not
on macOS. The renderer's shaders are written to GLSL ES 3.00, which differs
from GLSL 3.30 core only in its version line and precision qualifiers, and it
uses only functions both have. So the renderer runs on a **desktop GL 3.3 core
context** too, with `#version 330 core` swapped in at compile time: that is
what Silk already opens (`SilkGl.Options`). On macOS, GL 3.3 core is Apple's
deprecated 4.1, which works today; Metal is out of scope.

**Moving `EglWindow`'s generic part to `bibui-gl`: yes.** The renderer's tests
need a GLES 3.0 context without a window (section 13), as the Wayland tests
need one today. The generic part (load libEGL, initialise a display, choose a
config, make a context, make it current; the 17 EGL functions in `Egl.cs`)
moves to `bibui-gl` as `EglContext`, used by `EglWindow` (with a Wayland
display and a window surface) and by the tests (with
`EGL_PLATFORM_SURFACELESS_MESA`). Two callers, so it follows E6. The
Wayland-only parts (`wl_egl_window`, the platform display) stay in the
platform.

## 12. Memory and ownership

Every per-frame buffer and GL object, with its owner and lifetime. "Renderer"
is the `GlRenderer`; all of it on the thread whose context is current.

| What | Owner | Lifetime | Memory |
|---|---|---|---|
| Shape and glyph instance buffers (2 GL buffers) | renderer | its life; orphaned each frame; grown, never shrunk | GPU, mapped while written |
| Frame tables: clips, transforms, palette, gradient ramps (CPU) | renderer | one frame | the frame arena, popped at the frame's end |
| Frame tables (GPU): a uniform block for clips and transforms, a palette texture, a ramp texture | renderer | its life; rewritten each frame | GPU |
| Batch list (program, textures, first instance, count, bounds) | renderer | one frame | the frame arena |
| Clip and transform stacks | renderer | one frame | the frame arena |
| Atlas pages (R8; RGBA8 when needed) | renderer: the texture, and its CPU mirror (upload staging) | the renderer's life | mirror: an arena of exactly the page; texture: GPU |
| Atlas cells | atlas | until evicted, then on the free list | an arena of `AtlasCell` nodes |
| Atlas entries (per glyph node) | renderer | grown with the glyph table, never shrunk; an entry is re-derived when its node's generation changes | one array of `AtlasEntry`, doubled |
| Glyph nodes (identity and metrics, no pixels) | text layer (`Fonts`) | from first recorded until unrecorded for 600 frames, or their strike is freed | an arena of `GlyphNode`, free list |
| The managed renderer's CPU atlas: pages, cell nodes, entries per glyph node | managed renderer | its life; cells until evicted; an entry re-derived when its node's generation changes | pages on arenas (one per page); cells via `ShelfPacker`, class nodes reused through free lists; entries one array, doubled |
| Strike nodes | text layer (`Fonts`) | from first use until unused 600 frames | an arena of `StrikeNode`, free list; the per-glyph advances and node tables on arenas per strike |
| The frame's glyphs (`TextGlyph`) | text layer | one frame | an array grown, never shrunk, reset each frame |
| The draw list's arrays: ops, points, verbs, floats, colours, glyph entries (`GlyphEntry`), lookups | core's draw list | one frame | an arena each, only the draw list pushing onto it, popped to its start as a frame starts recording; moved to one twice the size when a frame outgrows it (section 4) |
| Path fans | path module | until unused 120 frames | one GPU vertex buffer in power-of-two blocks; nodes on an arena |
| Multisampled coverage target (paths) | path module | the renderer's life; grown to the largest path | GPU renderbuffers |
| Render-target pool (layers, blur) | renderer | until unused 120 frames | GPU textures and framebuffers, nodes on a free list |
| App textures | the app (`CreateTexture`/`ReleaseTexture`) | as the app says | GPU |
| Programs, vertex array object | renderer | its life | GPU |

The frame arena is the renderer's, reserved at 64 MiB of address space and
touched only as far as a frame needs; it is popped to its start when a frame
ends. No managed object is made in a steady frame (M1): the benchmark's
`alloc` row checks it, as it does for the baselines today (392 bytes a frame
on both, from outside the renderer).

## 13. Tests

**Without a window, on a real GL.** A surfaceless EGL GLES 3.0 context
(`EglContext`, section 11) and a framebuffer of the test's own, read back with
`glReadPixels`, as `wayland-tests` does for `GlCpuFramebuffer` today. Mesa's
software rasterizer (llvmpipe) runs them in CI.

**The hard cases, each checked by what it should show** (not against another
renderer):

| Case | Works when |
|---|---|
| #112's letter pairs | Touching in linear light at most 4 of 48 on each theme at 14 px, as the decided policy (D) draws them on the CPU; today 7 |
| Stem widths | The `l`'s stem in linear light within 0.05 px between bibui-dark and bibui-light |
| Hairlines and 1 px borders at fractional positions | A 1 px border at x + 0.0, 0.25, 0.5, 0.75 sums to 1.0 ± 0.02 coverage across its columns on every row |
| Small and large corner radii | Coverage at the corner arc matches the analytic circle within 1/32; radius 0 draws a sharp corner; radius larger than half the side is clamped |
| Clipping, nested and rounded | Nothing outside the intersection of nested clips; a clip at a fractional edge has one partial column |
| Blur at edges | A blurred box's profile matches the Gaussian's CDF within 2/255; transparent beyond the source |
| Colour glyphs | An emoji between two lines of text covers the box Skia's does within 2 px (#123's test), in colour |
| Text at small sizes and fractional scales | At 1.25 and 1.5, every baseline lands on a whole device pixel; glyph positions agree with the text layer's measured widths to the quarter pixel |
| Very large textures | A texture larger than `GL_MAX_TEXTURE_SIZE` is refused at `CreateTexture` (a sentinel handle, drawn as nothing) |
| A resize while drawing | Frames at alternating sizes draw whole, with no GL error, and every buffer is the size of its frame |

**Robustness, argued from the code:**
- **Zero and empty:** an empty draw list draws only the clear; a `Glyphs` op
  with no glyphs, a 0-area rect and an empty path write no instance; the zero
  `GlTarget` (no loader) makes a renderer that draws nothing, as `GlFunctions`'
  zero table does today.
- **Generations** (the maintainer's three tests):
  - pixels are byte-identical with every atlas entry dropped between frames,
    and kept;
  - 100,000 random steps of glyph nodes (and strikes) being freed and their
    nodes reused for other glyphs, faces, sizes and phases, drawing after each,
    never draw a wrong glyph: every drawn cell is checked against
    `GlyphRasterInto` of what its node holds now, into memory of the test's;
  - a draw list entry holding a freed and reused node's index with its old
    generation misses and re-derives (counted), and never draws the old cell;
  - the same three on the managed renderer's CPU atlas;
  - `GlyphRasterInto` with a stale ref, or a span one byte short, writes
    nothing and returns false.
- **The atlas when full:** a scene with more distinct glyphs than a page holds
  (the cold-atlas scene, run long) draws every frame correctly, with evictions
  counted and no flush in a steady frame.
- **Ownership:** every GL object is made in one place and deleted in one
  (`Dispose`), listed in section 12; a test makes and disposes a renderer
  1,000 times on one context and checks GL's object names are reused.

**The component gallery, every page, against Skia GL on Silk.**
`bibui-bench gallery --host <host>` draws each of the 78 pages (and open
states) in the window and reads the framebuffer back before the swap;
`bibui-bench diff` reports SSIM per page and the share of channels that differ,
and flags pages under a threshold. The baselines' own comparison is in section
2: that is the noise floor. The GL renderer's pages are compared with Skia GL's
the same way; differences in text are expected (#112).

**The pixel fixtures** may be re-recorded from this renderer once the set above
is accepted, as the issue says.

## 14. The pull requests, in order

Each is one change (AGENTS.md step 5), and each runs `bibui-bench` before and
after on this machine, so no step makes text slower.

1. **This one:** the benchmark (`tests/bibui-bench`), the baselines, this
   design. The gallery's shell is moved into `GalleryShell.cs` so the
   benchmark can draw its pages; the gallery is otherwise unchanged.
2. **`bibui-stdlib`: a hash table of node indices** on an arena: open
   addressing, a 64-bit key to an `int` node, linear probing, tombstones
   rebuilt on growth. Its callers come in 3: the text layer's cluster shapes
   (today a `Dictionary<ulong, int>`), its wraps (a `Dictionary<WrapKey,
   WrapNode>` and a `List` of stale keys) and its strikes by style key (today
   `TextEngine._strikes`). Not used for glyphs (they need none).
3. **`bibui-text`: strikes as nodes.** `StrikeNode`s on an arena with
   generations and an LRU that frees a strike unused for 600 frames (new:
   today strikes live forever, which the cold-atlas scene shows growing);
   cluster shapes, wraps and the strike lookup on stdlib's table. Nothing
   outside the text layer changes, and no pixel.
4. **`bibui-stdlib`: `ShelfPacker`**, the atlas allocator as plain data
   (shelves of cell classes, cell nodes on a free list, LRUs, eviction
   returning the owner index). Its callers come in 5 (the managed renderer's
   CPU atlas) and 7 (the GL renderer's).
5. **Glyphs, not runs** (`bibui-text`, `bibui-core`, the managed and Skia
   renderers): the redesign of section 7, with today's text policy so pixels do
   not move.
   - The text layer: `GlyphNode`s (identity and metrics, no pixels), made when
     first recorded, freed after 600 frames unrecorded, with generations; the
     per-strike node tables; `GlyphBoxOf` and `GlyphRasterInto`, with
     `GlyphMasks`' rendering moved here from `bibui-glyphs` (today's load flags
     and placement); `GlyphsFromChars`/`GlyphSpan` in place of
     `RunsFromChars`/`RunHandle`/`TextRun`.
   - Core: `Text` holds a `GlyphSpan`; recording keeps the transform and writes
     one `GlyphEntry` per glyph in device pixels; the `Glyphs` op is a range of
     entries, extended across consecutive texts; the draw list hands renderers
     the glyph table.
   - The managed renderer: its CPU atlas on `ShelfPacker`, rasterised into by
     the text layer, checked by generation (still blended through `MaskGamma`,
     until PR 6); its mask dictionary goes; damage tracking hashes entries.
     The Skia renderer groups entries into positioned runs.
   - Tests: the generation tests of section 13 on the managed renderer;
     `GlyphRasterInto`'s refusals; layout and the text layer's tests unchanged
     in what they measure.
   - Gate: fixtures unchanged, and the benchmark shows no regression beyond
     noise in any scene on either baseline (build and draw both: build now
     makes the entries the renderers used to make from runs).
6. **The text policy, in every renderer:** light hinting below 2×, none from
   2×, ⅛ px stem darkening tapering to 24 px, in `GlyphRasterInto` and the
   node's box; the managed renderer blends in linear light; `MaskGamma` goes,
   and `bibui-glyphs` with it (its package retired, a breaking change in
   `CHANGELOG.md`). Fixtures re-recorded; #112's pictures and `bibui-bench
   quality` on both themes in the PR. Gate: the managed renderer's draw no
   slower than noise allows, after linear blending's cost.
7. **`bibui-raster-gl`: the renderer's core** (rects, lines, points, glyphs,
   textures, clips, transforms, opacity layers), and the GLES 3.0 context
   (`EglContext` in `bibui-gl`, `EglWindow` on it, the sRGB surface). A
   `Bibui.App.WaylandGl` package (or a property on the Wayland package) to run
   it; `Bibui.App.Wayland` unchanged. The hard cases above for what it
   draws, the generation tests on the GL renderer's atlas (on `ShelfPacker`), the gallery comparison for the pages it can
   draw, and the benchmark against the targets in section 2.
8. **Paths:** the path module (stencil-then-cover into cells), its cache.
9. **Blur and the other layers:** blend modes, colour matrices, backdrop and
   image blur.
10. **The switch:** `Bibui.App.Wayland` draws with the GL renderer; the gallery
   comparison over every page; `docs/performance.md` updated from the
   benchmark. Then, separately, a Silk host on the GL renderer, and
   `silk-skia-gl`'s future.

**The gate for every implementation PR** (decided): `bibui-bench run` against
both baselines, each on its own host, three runs alternating, at the same
size; no scene slower than its baseline beyond the measured run-to-run noise
(1–7% of the CPU median on this machine). PRs 2–6 compare with the branch they
start from; PRs 7–10 also with the targets of section 2.

## 15. Decisions

**Status: ready for the maintainer's approval.** Every question this design
left open has been answered in the review, and the issue (#144) records each
answer as the spec, with its reasons ("Text policy (decided)" item 4 and
"Decided after the design review (#154)"). This document follows them:

1. **Stem darkening:** ⅛ px at 14 device px and below, tapering to none at
   24 px, the same for every colour (section 8).
2. **Glyph identity:** a node per drawn glyph, (face, size, glyph id, phase),
   checked by generation per glyph; the draw list carries one entry per glyph
   and no runs; `Text` holds glyphs, not runs (section 7).
3. **Strikes and glyph nodes** unused for 600 frames are freed and reused
   (section 7).
4. **The managed renderer** moves to linear blending; `MaskGamma` goes
   (section 8).
5. **No regression beyond noise:** each implementation PR is gated by the
   benchmark against both baselines, each on its own host; the noise is 1–7%
   of the CPU median (section 14).
6. **Glyphs over 255 px a side** are drawn without being cached in the atlas
   (section 7).
7. **The text layer keeps no masks.** A glyph node holds identity and metrics;
   rasterising is the text layer's `GlyphRasterInto`, into memory the caller
   gives; each renderer owns its own atlas (the GL renderer a GPU atlas, the
   managed renderer a CPU atlas), sharing the packing (`ShelfPacker`,
   `bibui-stdlib`) (section 7).

## Appendix: how the numbers were made

**The runner** (`tests/bibui-bench`, Release):

```
# Hyprland workspace 1 shown for the window runs (a Wayland window draws only while shown)
dotnet build tests/bibui-bench -c Release
B=tests/bibui-bench/bin/Release/net10.0/bibui-bench.dll
for n in 1 2 3; do for h in wayland silk; do dotnet $B run --host $h --out bench/run$n; done; done
dotnet $B compare bench/run1/Wayland.csv bench/run2/Wayland.csv    # change of every measure, in percent
dotnet $B quality --host wayland --out bench/quality               # and --host silk
dotnet $B gallery --host wayland --out bench/gallery-wayland       # and --host silk
dotnet $B diff bench/gallery-wayland bench/gallery-silk
dotnet $B policy --out bench/policy                                # section 8's pictures, no window
```

Defaults: 120 warm-up and 1,200 measured frames per scene, 300 for the cold
atlas, and the throughput scene until its 20 M chars are shown; a
1280×800 window.

**The quality line** is not #112's sentence (which the issue does not give):
"Inline fenced code keeps the caret visible while scrolling smoothly", 48 letter
pairs with "fenced" and "caret" among them and four `l`s, in Inter 400 at 14
device px. Its "touching" uses #112's definition, with the rows of the x-height
band as the rows the letters share; the numbers for today's text (10 of 48 on
dark, 4 on light) are near #112's (13 of 50, 2 of 50) but not the same test.

**The lookup micro-benchmark** (section 7), a console program outside the
repository: 12,000 glyphs a frame from 3 strikes, 100 glyph ids and 4 phases,
1,194 cells, all hits; the median of 400 frames after 50 warm-up frames, run
twice. Its node variant keeps a cell per phase inside a node per (strike,
glyph); the decided node is per phase, with one cell, which is the same reads
less one index.

<details><summary>Its source</summary>

```csharp
using System.Diagnostics;
using System.Runtime.CompilerServices;
// Per-glyph cell lookup, five shapes, over a glyph stream like the bench's LongLine scene:
// 12,000 glyphs a frame from ~100 distinct glyph ids, 3 strikes, 4 x phases; all hits (a steady frame).
const int Glyphs = 12_000, Frames = 400;
var rng = new Random(1);
var strike = new int[Glyphs]; var glyph = new ushort[Glyphs]; var phase = new byte[Glyphs]; var node = new int[Glyphs]; var gen = new uint[Glyphs];
for (int i = 0; i < Glyphs; i++) { strike[i] = rng.Next(3) == 0 ? rng.Next(1,3) : 0; glyph[i] = (ushort)(30 + rng.Next(100)); phase[i] = (byte)rng.Next(4); }
// node index per (strike, glyph), as the text layer would hand it over
var nodeOf = new int[3 * 4096]; int nextNode = 1;
for (int i = 0; i < Glyphs; i++) { ref int n = ref nodeOf[strike[i] * 4096 + glyph[i]]; if (n == 0) n = nextNode++; node[i] = n; gen[i] = 1; }

var dictStruct = new Dictionary<Key, int>(); var dictLong = new Dictionary<ulong, int>();
var open = new Open(1 << 12);
var direct = new int[3][]; for (int s = 0; s < 3; s++) direct[s] = new int[2600 * 4];
var entries = new Entry[nextNode + 1];
int cells = 1;
for (int i = 0; i < Glyphs; i++)
{
    var k = new Key(strike[i], glyph[i], phase[i]); ulong p = Pack(strike[i], glyph[i], phase[i]);
    if (!dictStruct.ContainsKey(k)) { dictStruct[k] = cells; dictLong[p] = cells; open.Add(p, cells); direct[strike[i]][glyph[i] * 4 + phase[i]] = cells; entries[node[i]].Gen = 1; entries[node[i]].Cell(phase[i]) = cells; cells++; }
}
Console.WriteLine($"{cells - 1} cells, {nextNode - 1} glyph nodes");
var instances = new ulong[Glyphs * 2];
Time("Dictionary<record struct key>", () => { for (int i = 0; i < Glyphs; i++) { dictStruct.TryGetValue(new Key(strike[i], glyph[i], phase[i]), out int c); instances[i] = (ulong)c; } });
Time("Dictionary<ulong packed key>", () => { for (int i = 0; i < Glyphs; i++) { dictLong.TryGetValue(Pack(strike[i], glyph[i], phase[i]), out int c); instances[i] = (ulong)c; } });
Time("open addressing, ulong key", () => { for (int i = 0; i < Glyphs; i++) instances[i] = (ulong)open.Get(Pack(strike[i], glyph[i], phase[i])); });
Time("per-strike direct table", () => { for (int i = 0; i < Glyphs; i++) instances[i] = (ulong)direct[strike[i]][glyph[i] * 4 + phase[i]]; });
Time("node index + generation", () => { for (int i = 0; i < Glyphs; i++) { ref var e = ref entries[node[i]]; int c = e.Gen == gen[i] ? e.Cell(phase[i]) : 0; instances[i] = (ulong)c; } });

void Time(string name, Action frame)
{
    for (int f = 0; f < 50; f++) frame();
    var t = new long[Frames];
    for (int f = 0; f < Frames; f++) { long a = Stopwatch.GetTimestamp(); frame(); t[f] = Stopwatch.GetTimestamp() - a; }
    Array.Sort(t);
    Console.WriteLine($"{name,-32} median {t[Frames / 2] * 1e9 / Stopwatch.Frequency / Glyphs,6:0.00} ns/glyph, {t[Frames / 2] * 1e6 / Stopwatch.Frequency,7:0.0} µs/frame");
}
static ulong Pack(int s, ushort g, byte p) => (ulong)s << 32 | (ulong)g << 2 | p;
record struct Key(int Strike, ushort Glyph, byte Phase);
struct Entry { public uint Gen; public Cells Cells; [System.Diagnostics.CodeAnalysis.UnscopedRef] public ref int Cell(int p) => ref Cells[p]; }
[InlineArray(4)] struct Cells { int _c; }
sealed class Open(int size)
{
    readonly ulong[] _keys = new ulong[size]; readonly int[] _values = new int[size]; readonly int _mask = size - 1;
    static int H(ulong k, int mask) => (int)((k * 0x9E3779B97F4A7C15UL) >> 40) & mask;
    public void Add(ulong key, int v) { int i = H(key + 1, _mask); while (_keys[i] != 0) i = (i + 1) & _mask; _keys[i] = key + 1; _values[i] = v; }
    public int Get(ulong key) { ulong k = key + 1; int i = H(k, _mask); while (true) { ulong s = _keys[i]; if (s == k) return _values[i]; if (s == 0) return 0; i = (i + 1) & _mask; } }
}
```

</details>
